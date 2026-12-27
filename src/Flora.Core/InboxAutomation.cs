using System.Security.Cryptography;
using System.Text.Json;

namespace Flora;

/// Independent from the live meeting's notes engine. Pending work contains only IDs and digests.
/// A provider change, a withdrawn grant or an edited transcript must never widen the authorized scope.
public sealed class InboxAutomation
{
    private sealed record Pending(string Id, string Digest, bool Failed = false);
    private sealed record State(bool Notify, bool Voices, string? Target, HashSet<string> Excluded, List<Pending> Jobs);
    private readonly object gate = new();
    private readonly string file;
    private State state = new(false, false, null, [], []);
    private CancellationTokenSource generation = new();
    private string? active;
    public event Action? ActivityChanged;
    public bool Active(string id) { lock (gate) return active == id; }
    public bool Notify { get { lock (gate) return state.Notify; } }
    public bool Voices { get { lock (gate) return state.Voices; } }
    public string? Target { get { lock (gate) return state.Target; } }
    /// Fallback template ID used when an inbox session does not carry an explicit TemplateId.
    public string? DefaultTemplateId { get; set; }
    public bool InvalidFile { get; private set; }

    public InboxAutomation(string folder)
    {
        file = Path.Combine(folder, "automation.json");
        try
        {
            if (File.Exists(file))
            {
                var saved = JsonSerializer.Deserialize<State>(File.ReadAllBytes(file));
                if (saved?.Excluded == null || saved.Jobs == null || saved.Jobs.Any(j =>
                    j == null || !Guid.TryParseExact(j.Id, "N", out _) || j.Digest?.Length != 64))
                    throw new InvalidDataException();
                state = saved;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            InvalidFile = true;
        }
    }

    private void Save(State next)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using (var stream = File.Create(file + ".tmp"))
        {
            JsonSerializer.Serialize(stream, next);
            stream.Flush(true);
        }
        File.Move(file + ".tmp", file, true);
        state = next;
        InvalidFile = false;
    }

    public void SetNotify(bool enabled) { lock (gate) Save(state with { Notify = enabled }); }
    public void SetVoices(bool enabled) { lock (gate) Save(state with { Voices = enabled }); }

    public void Authorize(string? target, IEnumerable<InboxItem> existing)
    {
        lock (gate)
        {
            // Re-enabling is a fresh grant. Do not upload the old backlog or retry prior failures.
            Save(state with { Target = target, Excluded = target == null ? [] : existing.Select(i => i.Id).ToHashSet(), Jobs = [] });
            generation.Cancel();
            generation.Dispose();
            generation = new();
        }
    }

    public enum NotesState { Pending, Working, Failed }

    public NotesState? Status(string id)
    {
        lock (gate)
        {
            if (active == id) return NotesState.Working;
            return state.Jobs.FirstOrDefault(j => j.Id == id) switch
            {
                null => null, { Failed: true } => NotesState.Failed, _ => NotesState.Pending
            };
        }
    }

    internal static string Digest(Session s) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            s.TemplateId, s.StartedAt, Lines = s.Lines.Select(l => new { l.Id, l.Src, l.T, l.Speaker, l.Voice })
        }, Json.Options)));

    public void Enqueue(string id, Session imported)
    {
        lock (gate)
        {
            if (state.Target == null || state.Excluded.Contains(id) || active == id) return;
            var previous = state.Jobs.FirstOrDefault(j => j.Id == id);
            if (previous?.Failed == true) return;
            // Called exclusively for a freshly decoded, unpublished recording. Re-encoding
            // after an interrupted archive can produce new line IDs under the same receipt.
            var pending = new Pending(id, Digest(imported));
            if (previous == pending) return;
            Save(state with { Jobs = [.. state.Jobs.Where(j => j.Id != id), pending] });
        }
    }

    internal static NoteTemplate ResolveTemplate(string? sessionTemplateId, string? fallbackTemplateId = null,
        IEnumerable<NoteTemplate>? customTemplates = null)
    {
        var id = !string.IsNullOrWhiteSpace(sessionTemplateId) ? sessionTemplateId.Trim()
            : !string.IsNullOrWhiteSpace(fallbackTemplateId) ? fallbackTemplateId.Trim()
            : null;
        if (string.IsNullOrEmpty(id)) return NoteTemplates.BuiltIn[0];
        var builtIn = NoteTemplates.BuiltIn.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
        if (builtIn != null) return builtIn;
        var mine = customTemplates ?? NoteTemplates.LoadMine();
        return NoteTemplates.Find(id, mine);
    }

    public Task<bool> RunNextAsync(SessionStore store, AiClient ai, Func<string, bool> available,
        Func<string> language, CancellationToken stop) =>
        RunNextAsync(store, ai, available, language, stop, resolveTemplate: null);

    public async Task<bool> RunNextAsync(SessionStore store, AiClient ai, Func<string, bool> available,
        Func<string> language, CancellationToken stop, Func<string?, NoteTemplate>? resolveTemplate)
    {
        Pending job;
        string approved;
        CancellationTokenSource run;
        Pending[] candidates;
        lock (gate)
        {
            if (active != null || state.Target == null) return false;
            candidates = state.Jobs.Where(j => !j.Failed).ToArray();
        }
        var selected = candidates.FirstOrDefault(j => available(j.Id));
        if (selected == null) return false;
        lock (gate)
        {
            if (active != null || state.Target == null ||
                state.Jobs.FirstOrDefault(j => j.Id == selected.Id && !j.Failed) is not { } next) return false;
            job = next;
            active = job.Id;
            approved = state.Target;
            run = CancellationTokenSource.CreateLinkedTokenSource(stop, generation.Token);
        }
        var success = false;
        try
        {
            var ct = run.Token;
            ct.ThrowIfCancellationRequested();
            ActivityChanged?.Invoke();
            var s = store.InboxTranscript(job.Id);
            if (s == null || s.Notes != null || !available(job.Id)) { success = true; return true; }
            if (s.EndedAt == null || s.Lines.Count == 0 || Digest(s) != job.Digest || !ai.Usable ||
                AiClient.TargetId(ai.Current) != approved) return true;
            var lang = language();
            var template = resolveTemplate != null
                ? (resolveTemplate(s.TemplateId) ?? NoteTemplates.BuiltIn[0])
                : ResolveTemplate(s.TemplateId, DefaultTemplateId);
            // No voice names, personal scratchpad, screenshots, file names or glossary.
            var notes = await NotesBatch.Generate(s.Lines, lang, null, template, s.StartedAt,
                prompt =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (!available(job.Id)) throw new OperationCanceledException();
                    return ai.Chat(prompt, $"Update the notes. Write them in {lang}.", AiClient.Priority.Notes,
                        json: true, timeout: TimeSpan.FromSeconds(180), ct: ct, approvedTarget: approved,
                        reasoning: AiClient.ReasoningHint.Medium);
                }).ConfigureAwait(false);
            notes.Final = true;
            notes.UpdatedAt = DateTime.UtcNow;
            notes.Covered = s.Lines.Count;
            var isAvailable = available(job.Id);
            var targetMatches = AiClient.TargetId(ai.Current) == approved;
            bool shouldInstall;
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                shouldInstall = isAvailable && targetMatches && state.Target == approved;
            }
            if (shouldInstall)
                success = store.InstallInboxNotes(job.Id, job.Digest, notes, ct);
        }
        catch (Exception ex) { Log.Debug($"inbox notes: {ex.GetType().Name}"); }
        finally
        {
            try
            {
                lock (gate)
                {
                    active = null;
                    var cancelled = run.IsCancellationRequested;
                    run.Dispose();
                    if (!cancelled && state.Jobs.Contains(job))
                    {
                        var jobs = state.Jobs.ToList();
                        jobs.Remove(job);
                        if (!success) jobs.Add(job with { Failed = true });
                        // A journal failure must not turn a failed AI request into a tight retry loop.
                        var next = state with { Jobs = jobs };
                        try { Save(next); }
                        catch { state = next; throw; }
                    }
                }
            }
            finally { ActivityChanged?.Invoke(); }
        }
        return true;
    }

    public void Stop() { lock (gate) generation.Cancel(); }
}

public sealed partial class SessionStore
{
    // Snapshot normally shares individual line objects. Here an edit during a long AI pass
    // must not enter a later request after the digest has already been checked.
    internal Session? InboxTranscript(string id)
    {
        lock (gate)
        {
            if (Get(id) is not { } source) return null;
            return new Session
            {
                Id = id, StartedAt = source.StartedAt, EndedAt = source.EndedAt, Notes = source.Notes,
                TemplateId = source.TemplateId,
                Lines = source.Lines.Select(l => new TranscriptLine
                {
                    Id = l.Id, Src = l.Src, T = l.T, Speaker = l.Speaker, Voice = l.Voice
                }).ToList()
            };
        }
    }

    internal bool InstallInboxNotes(string id, string digest, MeetingNotes notes, CancellationToken ct = default)
    {
        lock (saveGate)
        lock (gate)
        {
            if (ct.IsCancellationRequested) return false;
            var session = Get(id);
            if (session == null || session.EndedAt == null || session.Notes != null ||
                InboxAutomation.Digest(session) != digest) return false;
            string path = Path.Combine(Folder(id), "session.json");
            var updated = Snapshot(id)!;
            updated.Notes = notes;
            updated.TemplateId = notes.TemplateId;
            var tmp = path + ".notes.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(updated, Json.Options));
            if (ct.IsCancellationRequested)
            {
                try { File.Delete(tmp); } catch { }
                return false;
            }
            File.Move(tmp, path, true);
            session.Notes = notes;
            session.TemplateId = notes.TemplateId;
            dirty.Remove(id);
        }
        Changed?.Invoke();
        return true;
    }
}

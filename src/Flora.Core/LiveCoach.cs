namespace Flora;

/// One controller per desktop. Its owner serializes calls and continuations on the UI dispatcher.
/// Only an explicit enable binds a live session to the currently displayed AI destination.
public sealed class LiveCoach
{
    private readonly Func<string, string, CancellationToken, Task<string>> send;
    private readonly Func<string, string, CancellationToken, Task<string>> sendCompact;
    private readonly Func<string> language;
    private readonly Func<long> now;
    private readonly TimeSpan timeout;
    private string? session, target;
    private string service = "";
    private bool enabled, paused, invalid, pending, automaticInFlight;
    private long firstChange, lastChange, nextManual, limitedUntil;
    private long? lastRequest;
    public Func<int> AutomaticIntervalSeconds { get; init; } = () => 10;
    private CoachTranscript? lastBatch, queuedRefresh;
    private RefreshFeedback feedback;
    private CoachTranscript input = CoachTranscript.Empty;
    private CoachBrief? brief;
    private CoachProgress? progress;
    private ProjectNote[] context = [];
    private CommitmentCue? commitment;
    private CoachState state;
    private CancellationTokenSource? active;
    public event Action? Changed;
    public event Action<string, CoachBrief>? BriefReady;
    public Func<IReadOnlyList<ProjectNote>, bool>? CheckContext { get; init; }
    public void RecheckContext()
    {
        if (context.Length > 0 && CheckContext?.Invoke(context) == false) Disable();
    }
    public CoachView View { get; private set; } = new(CoachState.Inactive, false, "");

    public LiveCoach(AiClient ai, Func<string> language)
        : this(
            (prompt, approved, ct) => ai.ChatStructured(prompt, "Return the requested JSON only.",
                AiClient.Priority.Interactive, AiJsonSchemas.CoachBrief, timeout: TimeSpan.FromSeconds(12), ct: ct, approvedTarget: approved),
            language,
            () => Environment.TickCount64,
            TimeSpan.FromSeconds(15),
            (prompt, approved, ct) => ai.ChatStructured(prompt, "Return the requested JSON only.",
                AiClient.Priority.Interactive, AiJsonSchemas.CoachProgress, timeout: TimeSpan.FromSeconds(12), ct: ct, approvedTarget: approved)) { }

    internal LiveCoach(Func<string, string, CancellationToken, Task<string>> send, Func<string> language,
        Func<long> now, TimeSpan timeout, Func<string, string, CancellationToken, Task<string>>? sendCompact = null)
    {
        this.send = send;
        this.sendCompact = sendCompact ?? send;
        this.language = language;
        this.now = now;
        this.timeout = timeout;
    }

    public void Context(string? sessionId, bool isPaused, string? targetId, string display, bool invalidKey)
    {
        if (session != sessionId || target != targetId || invalidKey)
        {
            Reset();
            session = sessionId;
            target = targetId;
        }
        service = display;
        invalid = invalidKey;
        if (isPaused && !paused)
        {
            pending |= automaticInFlight;
            Abort();
            state = brief == null ? CoachState.Listening : CoachState.Ready;
        }
        paused = isPaused;
        Publish();
    }

    public void Enable(IReadOnlyList<ProjectNote>? history = null)
    {
        if (enabled || paused || invalid || session == null || target == null) return;
        var selection = history?.ToArray() ?? [];
        if (!ProjectContext.IsValid(selection) ||
            (selection.Length > 0 && CheckContext?.Invoke(selection) == false)) return;
        context = selection;
        enabled = true;
        state = CoachState.Listening;
        Publish();
    }

    public void Disable()
    {
        Reset();
        Publish();
    }

    private void Abort()
    {
        var old = active;
        active = null;
        automaticInFlight = false;
        lastBatch = queuedRefresh = null;
        feedback = RefreshFeedback.None;
        old?.Cancel();
    }

    private void Reset()
    {
        Abort();
        enabled = pending = false;
        context = [];
        commitment = null;
        brief = null;
        progress = null;
        input = CoachTranscript.Empty;
        lastRequest = null;
        nextManual = limitedUntil = 0;
    }

    private void Publish()
    {
        var time = now();
        var retry = (int)Math.Clamp((limitedUntil - time + 999) / 1000, 0, 30);
        if (feedback == RefreshFeedback.Recent && time >= nextManual) feedback = RefreshFeedback.None;
        if (active == null && time >= nextManual) lastBatch = null;
        var shown = session == null ? CoachState.Inactive : paused ? CoachState.Paused :
            invalid ? CoachState.InvalidKey : target == null ? CoachState.NoService : !enabled ? CoachState.Off :
            retry > 0 ? CoachState.RateLimited : active != null ? CoachState.Thinking : pending ? CoachState.Pending :
            state == CoachState.RateLimited ? CoachState.Listening : state;
        var view = new CoachView(shown, enabled, service, brief,
            enabled && !paused && active == null && input.LastOther != null && time >= nextManual, paused ? null : commitment, context.Length)
        {
            LocalOnly = enabled && !paused && input.Lines.Length > 0 && input.LastOther == null,
            RetrySeconds = retry,
            Feedback = queuedRefresh != null ? RefreshFeedback.Queued : feedback
        };
        if (view == View) return;
        View = view;
        Changed?.Invoke();
    }

    public void Observe(CoachTranscript transcript)
    {
        if (!enabled || paused || (transcript.Lines.SequenceEqual(input.Lines) && transcript.All.SequenceEqual(input.All))) return;
        var before = input;
        input = transcript;
        commitment = CoachReview.Commitment(transcript);
        feedback = RefreshFeedback.None;
        var last = input.LastOther;
        bool revised = !input.Extends(before);
        if (revised)
        {
            Abort();
            progress = null;
            brief = null;
            state = CoachState.Listening;
        }
        else if (before == CoachTranscript.Empty && input.Restore() is { } restored)
        {
            progress = restored;
            brief = restored.Result;
        }
        if (input.Lines.Length == 0)
        {
            Abort();
            pending = false;
            state = CoachState.Listening;
            Publish();
            return;
        }

        // A rolling focus survives its citation scrolling out of the live reply window.
        if (brief != null && brief.Checkpoint == null && !input.ContainsSource(brief))
        {
            brief = progress?.Result;
            state = CoachState.Listening;
        }
        if (last == null)
        {
            // A local-only summary stays visible on ordinary appends, but local speech
            // never starts an automatic request or enables a suggested reply.
            pending = false;
            state = CoachState.Listening;
        }
        else if (revised || last != before.LastOther ||
            input.Lines.Any(l => !l.Mine && !before.Lines.Any(old => old.Id == l.Id)))
        {
            var time = now();
            if (!pending) firstChange = time;
            pending = true;
            lastChange = time;
        }
        Publish();
    }

    public async Task TickAsync(bool manual = false, bool prioritizeReply = true)
    {
        Publish();
        var time = now();
        if (!enabled || paused || target == null || time < limitedUntil) return;
        bool refresh = manual && !prioritizeReply;
        if (refresh)
        {
            if (input.Lines.Length == 0)
            {
                feedback = RefreshFeedback.NoSpeech;
                Publish();
                return;
            }
            if (active != null)
            {
                // Keep a single snapshot from the last click, never speech heard
                // after it. The original request still finishes and is archived normally.
                if (input != lastBatch) queuedRefresh = input;
                else feedback = RefreshFeedback.InProgress;
                Publish();
                return;
            }
            if (time < nextManual && input == lastBatch)
            {
                feedback = RefreshFeedback.Recent;
                Publish();
                return;
            }
        }
        else
        {
            if (active != null || input.LastOther == null) return;
            if (manual && time < nextManual) return;
            if (!manual)
            {
                var interval = Math.Clamp(AutomaticIntervalSeconds(), 5, 60) * 1000;
                if (!pending || (lastRequest is long sent && time - sent < interval) ||
                    (time - lastChange < 1500 && time - firstChange < Math.Min(12000, interval + 2000))) return;
            }
        }
        var batch = input;
        while (true)
        {
            RecheckContext();
            if (!enabled || paused || target == null || active != null) return;
            time = now();
            var background = context;
            var meeting = session;
            var destination = target;
            // A fast reply can double as the first summary only if it sees every line.
            // Otherwise leave pending backfill for the normal automatic update.
            bool asking = manual && prioritizeReply;
            bool replyOnly = asking && (!pending || progress != null || !batch.Lines.SequenceEqual(batch.All));
            var parts = replyOnly ? null : CoachTranscript.Parts(batch.Uncovered(progress));
            if (parts is { Count: 0 })
            {
                pending = input.LastOther != batch.LastOther;
                brief = progress?.Result;
                state = CoachState.Ready;
                feedback = RefreshFeedback.UpToDate;
                Publish();
                return;
            }
            using var request = new CancellationTokenSource();
            active = request;
            automaticInFlight = !manual;
            lastBatch = batch;
            feedback = RefreshFeedback.None;
            if (!replyOnly) pending = input.LastOther != batch.LastOther;
            lastRequest = time;
            nextManual = time + 1800;
            Publish();
            CoachState result;
            CoachBrief? answer = null;
            try
            {
                async Task<string> SendPart(string prompt, Func<string, string, CancellationToken, Task<string>> sender)
                {
                    RecheckContext();
                    request.Token.ThrowIfCancellationRequested();
                    request.CancelAfter(timeout);
                    var response = await sender(prompt, destination, request.Token).WaitAsync(request.Token);
                    request.Token.ThrowIfCancellationRequested();
                    return response;
                }
                var lang = language();
                var focus = progress?.Result.Focus;
                while (parts is { Count: > 1 })
                {
                    var condensed = CoachTranscript.ReadCompact(await SendPart(batch.CompactPrompt(lang, focus, parts.Pop()), sendCompact));
                    if (condensed.Length > 0) focus = condensed;
                }
                var delta = parts?.Pop();
                bool summarizeLocal = refresh && delta is { Length: > 0 } && delta[^1].Mine;
                var raw = await SendPart(batch.Prompt(lang, asking, background, summarizeLocal, delta, focus), send);
                answer = batch.Parse(raw, background, summarizeLocal, delta);
                if (answer != null && !replyOnly)
                    answer = answer with { Checkpoint = CoachCheckpoint.Of(batch.All) };
                else if (answer != null && progress != null)
                    answer = answer with { Focus = progress.Result.Focus };
                result = answer == null ? CoachState.NoEvidence : CoachState.Ready;
            }
            catch (OperationCanceledException) { result = CoachState.Timeout; }
            catch (AiException ex)
            {
                result = ex.Failure switch
                {
                    AiFailure.InvalidKey or AiFailure.NoKey or AiFailure.Forbidden => CoachState.InvalidKey,
                    AiFailure.Timeout => CoachState.Timeout,
                    AiFailure.RateLimited => CoachState.RateLimited,
                    _ => CoachState.Failed
                };
            }
            catch (Exception) { result = CoachState.Failed; }

            if (active != request) return;
            RecheckContext();
            if (active != request) return;
            active = null;
            automaticInFlight = false;
            feedback = RefreshFeedback.None;
            if (result == CoachState.InvalidKey)
            {
                Reset();
                invalid = true;
            }
            if (result == CoachState.RateLimited)
                nextManual = limitedUntil = now() + 30000;
            // A long-running request may have outlived its evidence even if later speech only appended.
            if (answer != null && replyOnly && !input.ContainsSource(answer))
            {
                answer = null;
                result = CoachState.Listening;
            }
            var followup = queuedRefresh;
            queuedRefresh = null;
            state = result;
            if (answer != null && session != null)
            {
                if (answer.Checkpoint != null) progress = new(batch.All, answer);
                brief = answer;
                BriefReady?.Invoke(session, answer);
            }
            if (followup == null || !enabled || paused || session != meeting || target != destination ||
                result is CoachState.InvalidKey or CoachState.RateLimited ||
                !input.Extends(followup))
            {
                Publish();
                return;
            }
            // Drain the newest click here so only one AI call and one timeout are live.
            batch = followup;
            manual = refresh = true;
            prioritizeReply = false;
        }
    }
}

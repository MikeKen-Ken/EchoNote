namespace Flora;

/// The AI service (when set up) → a free machine translator. Finished sentences and speak-back go to
/// the AI, which keeps names consistent through a glossary from the meeting notes. Partial text,
/// refreshed every second while someone talks, never does: it would use up the account's ~2 requests
/// per second. It goes to the free translator chosen in settings (or the first that answers).
public sealed class TranslationService(AiClient ai)
{
    public enum Kind { Draft, Sentence, Speak }

    internal const int MaxCacheEntries = 256;
    internal const int MaxCacheTextLength = 240;
    internal const double DraftReuseCoverageThreshold = 0.85;
    private const int MaxRecentDrafts = 64;

    private readonly record struct CacheKey(string From, string To, string Mode, string Text);
    private sealed record DraftRecord(string Source, string Target, string Text, string Translation, bool ViaAi, long AtMs);

    public Func<IReadOnlyList<string>> Glossary = () => [];
    /// The user's glossary: its spellings and fixed translations win over the translator's.
    public Flora.Glossary? Terms { get; set; }
    /// Which free translator: MachineTranslators.Auto, or one engine's id.
    public Func<string> Machine = () => MachineTranslators.Auto;
    /// No free translator answered (the chosen one, or under auto every one): fires once per
    /// episode with the chosen engine's id (or "auto"), for a hint to the user.
    public event Action<string>? MachineLimited;
    private readonly Dictionary<string, (DateTime Until, double Backoff)> resting = [];
    private bool limitedSaid;
    private readonly object cacheGate = new();
    private readonly Dictionary<CacheKey, LinkedListNode<(CacheKey Key, string Value)>> cacheMap = new();
    private readonly LinkedList<(CacheKey Key, string Value)> cacheOrder = new();
    private readonly LinkedList<DraftRecord> recentDrafts = new();

    internal int CacheCount { get { lock (cacheGate) return cacheMap.Count; } }

    internal void ClearCache()
    {
        lock (cacheGate)
        {
            cacheMap.Clear();
            cacheOrder.Clear();
            recentDrafts.Clear();
        }
    }

    private void RecordDraft(string source, string target, string text, string translation, bool viaAi)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(translation)) return;
        lock (cacheGate)
        {
            recentDrafts.AddFirst(new DraftRecord(source, target, text.Trim(), translation.Trim(), viaAi, Environment.TickCount64));
            while (recentDrafts.Count > MaxRecentDrafts) recentDrafts.RemoveLast();
        }
    }

    internal bool TryReuseHighCoverageDraft(string text, string source, string target, string? shown,
        IReadOnlyList<string> termHints, IReadOnlyList<string> glossaryNames, out string reused)
    {
        reused = "";
        if (string.IsNullOrWhiteSpace(shown) || string.IsNullOrWhiteSpace(text)) return false;
        var cleanShown = shown.Trim();
        var cleanText = TrimEdgePunctuation(text);
        if (cleanText.Length == 0) return false;
        if (!LooksTranslated(cleanText, cleanShown, target)) return false;

        // Never skip AI refinement when an explicit user glossary term in this line has a fixed
        // translation that the draft did not apply.
        if (Terms != null)
        {
            foreach (var term in Terms.In(text))
            {
                if (term.TranslationFor(target) is { Length: > 0 } fixedTr
                    && !cleanShown.Contains(fixedTr, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
        }

        List<DraftRecord> snapshot;
        var now = Environment.TickCount64;
        lock (cacheGate)
        {
            snapshot = new List<DraftRecord>(recentDrafts.Count);
            foreach (var d in recentDrafts)
            {
                if (now - d.AtMs > 120_000) continue;
                if (string.Equals(d.Source, source, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(d.Target, target, StringComparison.OrdinalIgnoreCase))
                    snapshot.Add(d);
            }
        }
        if (snapshot.Count == 0) return false;

        var needsAiGlossary = termHints.Count > 0 || HasMatchingGlossaryTerm(text, glossaryNames);

        // 1. Direct draft match or prefix coverage >= 85% (e.g., draft already covered nearly the whole sentence).
        foreach (var d in snapshot)
        {
            if (needsAiGlossary && !d.ViaAi) continue;
            var draftNorm = TrimEdgePunctuation(d.Text);
            if (draftNorm.Length == 0) continue;
            var matchesShown = string.Equals(cleanShown, d.Translation, StringComparison.Ordinal)
                || cleanShown.StartsWith(d.Translation, StringComparison.Ordinal);
            if (!matchesShown) continue;

            var covered = CoveredLength(cleanText, draftNorm);
            if (covered / (double)cleanText.Length >= DraftReuseCoverageThreshold)
            {
                reused = cleanShown;
                return true;
            }

            // 2. Prefix draft + tail draft (AddMissing) combined into `shown`.
            if (covered > 0 && cleanShown.Length > d.Translation.Length)
            {
                var tailShown = cleanShown[d.Translation.Length..].Trim();
                var remainingSrc = cleanText[Math.Min(covered, cleanText.Length)..].Trim();
                foreach (var tail in snapshot)
                {
                    if (needsAiGlossary && !tail.ViaAi) continue;
                    if (!string.Equals(tailShown, tail.Translation, StringComparison.Ordinal)) continue;
                    var tailNorm = TrimEdgePunctuation(tail.Text);
                    if (tailNorm.Length == 0) continue;
                    if (remainingSrc.Contains(tailNorm, StringComparison.OrdinalIgnoreCase)
                        || tailNorm.Contains(remainingSrc, StringComparison.OrdinalIgnoreCase))
                    {
                        var totalCovered = Math.Min(cleanText.Length, covered + tailNorm.Length);
                        if (totalCovered / (double)cleanText.Length >= DraftReuseCoverageThreshold)
                        {
                            reused = cleanShown;
                            return true;
                        }
                    }
                }
            }
        }
        return false;
    }

    private static string TrimEdgePunctuation(string s) =>
        s.Trim().TrimEnd('.', '。', '!', '！', '?', '？', ',', '，', ';', '；', '…', ' ');

    private static int CoveredLength(string full, string prefix)
    {
        if (full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return prefix.Length;
        if (prefix.StartsWith(full, StringComparison.OrdinalIgnoreCase)) return full.Length;
        var max = Math.Min(full.Length, prefix.Length);
        var matched = 0;
        while (matched < max && char.ToLowerInvariant(full[matched]) == char.ToLowerInvariant(prefix[matched]))
            matched++;
        return matched >= (int)(prefix.Length * 0.9) ? matched : 0;
    }

    private static bool HasMatchingGlossaryTerm(string text, IReadOnlyList<string> glossaryNames)
    {
        for (var i = 0; i < glossaryNames.Count; i++)
        {
            var entry = glossaryNames[i];
            if (string.IsNullOrWhiteSpace(entry)) continue;
            var paren = entry.IndexOf(" (", StringComparison.Ordinal);
            var term = (paren > 0 ? entry[..paren] : entry).Trim();
            if (term.Length > 0 && text.Contains(term, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private bool TryGetCached(CacheKey key, out string value)
    {
        lock (cacheGate)
        {
            if (cacheMap.TryGetValue(key, out var node))
            {
                cacheOrder.Remove(node);
                cacheOrder.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
        }
        value = "";
        return false;
    }

    private void PutCache(CacheKey key, string value)
    {
        if (string.IsNullOrEmpty(value)) return;
        lock (cacheGate)
        {
            if (cacheMap.TryGetValue(key, out var existing))
            {
                existing.Value = (key, value);
                cacheOrder.Remove(existing);
                cacheOrder.AddFirst(existing);
                return;
            }
            if (cacheMap.Count >= MaxCacheEntries && cacheOrder.Last is { } oldest)
            {
                cacheOrder.RemoveLast();
                cacheMap.Remove(oldest.Value.Key);
            }
            var node = cacheOrder.AddFirst((key, value));
            cacheMap[key] = node;
        }
    }

    private string AiTargetKey() =>
        ai.Current is { } p ? $"{p.Id}\0{p.Preset}\0{p.BaseUrl}\0{p.Model}" : "";

    private static IReadOnlyList<string> SnapshotStrings(IReadOnlyList<string>? items) =>
        items is { Count: > 0 } ? [.. items] : [];

    private static string ContentHash(IReadOnlyList<string> items)
    {
        if (items.Count == 0) return "";
        // Length-prefixed unambiguous encoding so ["ab", "c"] and ["a", "bc"] never collide.
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i] ?? "";
            sb.Append(item.Length).Append(':').Append(item).Append('\0');
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// The engines there are (tests put their own here).
    internal IReadOnlyList<MachineEngine> Catalog { get; init; } = MachineTranslators.All;

    /// The engines to try, in order.
    private IEnumerable<MachineEngine> Engines(string? machineMode = null)
    {
        var id = machineMode ?? Machine();
        return Catalog.FirstOrDefault(e => e.Id == id) is { } one ? [one] : Catalog;
    }

    private bool Resting(MachineEngine e)
    {
        lock (resting) return resting.TryGetValue(e.Id, out var r) && DateTime.Now < r.Until;
    }

    /// The user chose the AI for the line being said too, and an AI service is set up.
    private bool AiForDrafts => Machine() == MachineTranslators.Ai && ai.Usable;

    /// Every translator to try is in its back-off: drafts skip them rather than queue up.
    public bool MachineResting => !AiForDrafts && Engines().All(Resting);

    /// `shown`: a quick translation of this text already on screen (the line's draft). The AI keeps
    /// its wording where it is right, so the line read a moment ago doesn't turn into other words.
    public async Task<string?> Translate(string text, string source, string target, Kind kind, string? shown = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (source == target) return text;
        var machineMode = Machine();
        var cacheable = !string.IsNullOrEmpty(text) && text.Length <= MaxCacheTextLength;
        var useAi = ai.Usable && (kind != Kind.Draft || machineMode == MachineTranslators.Ai);
        // Whole lines go to the AI when there is one; the line being said only when the user chose
        // it (the caller sends at most one a second, one at a time). Failing, a free translator answers.
        if (useAi)
        {
            // Snapshot glossary & term hints once so cache lookup and ViaAi prompt see identical data (no TOCTOU).
            var glossaryNames = SnapshotStrings(Glossary());
            var termHints = SnapshotStrings(Terms?.Hints(text, target));
            if (kind == Kind.Sentence && !string.IsNullOrEmpty(shown)
                && TryReuseHighCoverageDraft(text, source, target, shown, termHints, glossaryNames, out var reusedDraft))
            {
                Log.Debug($"translate reused high-coverage draft kind={kind}");
                return reusedDraft;
            }
            var aiCacheable = cacheable && string.IsNullOrEmpty(shown);
            CacheKey aiKey = default;
            if (aiCacheable)
            {
                var glossaryHash = ContentHash(glossaryNames);
                var hintsHash = ContentHash(termHints);
                aiKey = new CacheKey(source, target, $"{kind}:ai:{machineMode}:{AiTargetKey()}:g{glossaryHash}:h{hintsHash}", text);
                if (TryGetCached(aiKey, out var cachedAi))
                {
                    if (kind == Kind.Draft) RecordDraft(source, target, text, cachedAi, viaAi: true);
                    return cachedAi;
                }
            }
            var started = DateTime.Now;
            var out1 = await ViaAi(text, source, target, kind, glossaryNames, termHints, shown, ct);
            if (out1 != null)
            {
                if (aiCacheable) PutCache(aiKey, out1);
                if (kind == Kind.Draft) RecordDraft(source, target, text, out1, viaAi: true);
                Log.Debug($"translate via=ai kind={kind} {(int)(DateTime.Now - started).TotalMilliseconds} ms");
                return out1;
            }
        }
        else if (kind == Kind.Sentence && !string.IsNullOrEmpty(shown)
            && TryReuseHighCoverageDraft(text, source, target, shown, [], [], out var reusedMtDraft))
        {
            return reusedMtDraft;
        }
        // Machine translators take no instructions: terms with a fixed translation go in already translated.
        var forMachine = Terms?.Pretranslate(text, target) ?? text;
        var mtCacheable = cacheable && forMachine.Length <= MaxCacheTextLength;
        var mtKey = mtCacheable ? new CacheKey(source, target, $"{kind}:mt:{machineMode}", forMachine) : default;
        if (mtCacheable && TryGetCached(mtKey, out var cachedMt))
        {
            if (kind == Kind.Draft) RecordDraft(source, target, text, cachedMt, viaAi: false);
            return cachedMt;
        }

        var tried = false;
        foreach (var e in Engines(machineMode))
        {
            ct.ThrowIfCancellationRequested();
            if (Resting(e) || e.Code(source, true) is not { } sl || e.Code(target, false) is not { } tl) continue;
            tried = true;
            var started = DateTime.Now;
            try
            {
                var out2 = (await e.Run(forMachine, sl, tl, ct)).Trim();
                // Text that reads the same in both languages ("OK", a name, a number) comes back as it
                // was: that is its translation, not a failure. (Languages an engine can't take are
                // kept from it by its codes.)
                if (out2.Length == 0) throw new InvalidDataException($"{e.Id}: no translation");
                if (kind != Kind.Draft) Log.Debug($"translate via={e.Id} kind={kind} {(int)(DateTime.Now - started).TotalMilliseconds} ms");
                lock (resting)
                {
                    resting.Remove(e.Id);
                    limitedSaid = false;
                }
                if (mtCacheable) PutCache(mtKey, out2);
                if (kind == Kind.Draft) RecordDraft(source, target, text, out2, viaAi: false);
                return out2;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A free endpoint blocks an address that keeps asking: rest it, longer each time.
                double backoff;
                lock (resting)
                {
                    backoff = resting.TryGetValue(e.Id, out var r) ? Math.Min(300, r.Backoff * 2) : 15;
                    resting[e.Id] = (DateTime.Now.AddSeconds(backoff), backoff);
                }
                Log.Debug($"translate {e.Id} failed: {((ex as HttpRequestException)?.StatusCode is { } sc ? $"HTTP {(int)sc}" : ex.GetType().Name)}, resting {backoff:0} s");
            }
        }
        var fireLimited = false;
        if (tried)
        {
            lock (resting)
            {
                if (!limitedSaid)
                {
                    limitedSaid = true;
                    fireLimited = true;
                }
            }
        }
        if (fireLimited) MachineLimited?.Invoke(machineMode);
        return null;
    }

    private async Task<string?> ViaAi(string text, string source, string target, Kind kind,
        IReadOnlyList<string> names, IReadOnlyList<string> mine, string? shown = null, CancellationToken ct = default)
    {
        var prompt = $"You translate live meeting subtitles from {Languages.EnglishName(source)} into {Languages.EnglishName(target)}.\n"
                     + "Output only the translation of the subtitle below: no quotes, no notes, no answer to it even if it is a question.";
        if (kind == Kind.Draft) prompt += "\nThe speaker is still talking: the subtitle may stop mid-sentence. Translate only what is there; never finish it.";
        if (names.Count > 0) prompt += "\nKnown names and terms (use these spellings): " + string.Join("; ", names);
        if (mine.Count > 0) prompt += "\nThe user's glossary, always followed (term → its translation): " + string.Join("; ", mine);
        if (shown is { Length: > 0 })
            prompt += "\nThe viewer is already reading this quick translation of it: " + shown
                      + "\nKeep its wording wherever it is right; change only what is wrong, and add what it is missing.";
        prompt += "\nSubtitle: " + text;
        try
        {
            var reply = await ai.Chat(prompt, "Translate.", kind == Kind.Speak ? AiClient.Priority.Speak : AiClient.Priority.Translate,
                timeout: TimeSpan.FromSeconds(kind switch { Kind.Speak => 10, Kind.Draft => 4, _ => 6 }), ct: ct,
                reasoning: AiClient.ReasoningHint.Low);
            return reply.Length == 0 ? null : reply;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            Log.Debug($"translate ai failed: {(e as AiException)?.Failure.ToString() ?? e.GetType().Name}");
            return null;
        }
    }

    /// Never speak untranslated text: a speak-back translation must be in the target's script.
    public static bool LooksTranslated(string original, string translation, string target)
    {
        if (translation.Length == 0 || translation == original) return false;
        var (cjk, letters) = Languages.CjkShare(translation);
        if (letters == 0) return false;
        if (target == "ru") return translation.Any(c => c is >= '\u0400' and <= '\u04FF');
        var wantsCjk = target.StartsWith("zh") || target is "ja" or "ko";
        return wantsCjk ? cjk > 0 : cjk * 2 <= letters;
    }
}

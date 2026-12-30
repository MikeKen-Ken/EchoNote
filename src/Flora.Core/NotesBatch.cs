using System.Text;

namespace Flora;

/// Bounded map/reduce over original evidence ids. Nothing is persisted until the root succeeds.
internal static class NotesBatch
{
    /// Hard char ceiling for leaf transcript prompts; token budget also splits CJK-heavy transcripts earlier.
    internal const int MaxPromptChars = 24000;
    /// Estimated token ceiling per leaf request to equalize CJK vs Latin prompt sizes.
    internal const int MaxChunkTokens = 10000;
    /// Preceding turns carried as read-only reference context across adjacent transcript chunks.
    internal const int OverlapLines = 5;
    private const int MaxOverlapLineChars = 600;
    private const int MaxOverlapTotalChars = 1500;
    /// Merge node safety budget so very long multi-hour meetings never exceed context limits.
    internal const int MaxMergeInputChars = 48000;
    internal const int MaxMergeInputTokens = 28000;
    /// Tries per request. DeepSeek (deepseek-flash) now and then writes a long reply with a bracket
    /// out of place: one part in about fifteen in tests, right again when asked anew (issue #4).
    private const int Attempts = 3;
    private const string Merge = "\nOrdered partial notes (JSON), earliest first. Merge these into full meeting notes. Preserve original L evidence ids and seconds from the original meeting start, never rebase times. Preserve decisions, owners, deadlines and every template section.\n";
    private const string OverlapHeader = "[context_only — prior turns for reference only; do not re-extract facts already covered]\n";
    private const string OverlapFooter = "\n[new_turns]\n";

    /// Fast, zero-allocation token estimator: ~0.75 tok/char for CJK, ~0.5 for other non-ASCII, ~0.25 for ASCII.
    internal static int EstimateTokens(string? text) => string.IsNullOrEmpty(text) ? 0 : EstimateTokens(text.AsSpan());

    internal static int EstimateTokens(ReadOnlySpan<char> span)
    {
        if (span.Length == 0) return 0;
        long quarters = 0;
        for (var i = 0; i < span.Length; i++)
        {
            var c = span[i];
            quarters += c >= 0x2E80 ? 3 : c >= 128 ? 2 : 1;
        }
        return (int)((quarters + 3) / 4);
    }

    private static int FitLength(string source, int offset, int maxChars, int maxTokens)
    {
        var charCap = Math.Min(maxChars, source.Length - offset);
        if (charCap <= 0) return 0;
        long maxQuarters = (long)Math.Max(1, maxTokens) * 4;
        long quarters = 0;
        var count = 0;
        while (count < charCap)
        {
            var c = source[offset + count];
            var q = c >= 0x2E80 ? 3 : c >= 128 ? 2 : 1;
            if (count > 0 && quarters + q > maxQuarters) break;
            quarters += q;
            count++;
        }
        if (count > 1 && offset + count < source.Length && char.IsHighSurrogate(source[offset + count - 1])) count--;
        return Math.Max(1, count);
    }

    private static async Task DelayRetryAsync(CancellationToken token, Func<Exception?> rootFailure)
    {
        try { await Task.Delay(250, token).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw rootFailure() ?? new AiException(AiFailure.Parse); }
    }

    internal static async Task<MeetingNotes> Generate(IReadOnlyList<TranscriptLine> lines, string language,
        IReadOnlyDictionary<int, string>? names, NoteTemplate template, DateTime start, Func<string, Task<string>> chat, Func<string, Task<string>>? finalChat = null,
        int from = 0, MeetingNotes? previous = null, IReadOnlyList<int>? changed = null)
    {
        var skeleton = NotesPrompt.Build(new MeetingNotes(), lines, from, language, true, names, template, start, "");
        var capacity = MaxPromptChars - skeleton.Length - Merge.Length;
        var tokenCapacity = Math.Max(1024, MaxChunkTokens - EstimateTokens(skeleton) - EstimateTokens(Merge));
        if (capacity < 256) throw new AiException(AiFailure.Parse);
        var numbers = SpeakerLabels.Numbers(lines);
        var chunks = new List<string>();
        var buffer = new StringBuilder();
        var bufferTokens = 0;
        // Oversized prior notes are reduced as notes, never by replaying covered transcript lines.
        if (previous != null)
        {
            const string label = "Earlier meeting notes (JSON excerpt, not new speech). Preserve decisions, timing and commitments.\n";
            var prior = NotesPrompt.Compact(previous, template);
            var labelTokens = EstimateTokens(label);
            for (int pos = 0; pos < prior.Length;)
            {
                var length = FitLength(prior, pos, capacity - label.Length, Math.Max(64, tokenCapacity - labelTokens));
                chunks.Add(label + prior.Substring(pos, length));
                pos += length;
            }
        }
        var recentComplete = new Queue<string>(OverlapLines + 1);
        var hasTranscriptChunk = false;

        void FlushBuffer()
        {
            if (buffer.Length == 0) return;
            chunks.Add(buffer.ToString(0, buffer.Length - 1));
            buffer.Clear();
            bufferTokens = 0;
            hasTranscriptChunk = true;
        }

        void SeedOverlapIfEligible(int incomingLineLength)
        {
            if (!hasTranscriptChunk || recentComplete.Count == 0 || incomingLineLength > MaxOverlapLineChars) return;
            var overlapBody = string.Join("\n", recentComplete);
            var overlapBlock = OverlapHeader + overlapBody + OverlapFooter;
            var overlapTokens = EstimateTokens(overlapBlock);
            if (overlapBlock.Length <= Math.Min(MaxOverlapTotalChars, capacity / 5)
                && overlapTokens <= tokenCapacity / 5)
            {
                buffer.Append(overlapBlock);
                bufferTokens += overlapTokens;
            }
        }

        foreach (var i in changed ?? Enumerable.Range(from, lines.Count - from).ToArray())
        {
            var line = lines[i];
            var who = line.Speaker == "me" ? "你" : numbers.TryGetValue(line.Id, out var n)
                ? names != null && names.TryGetValue(n, out var name) ? name : $"发言人{n}"
                : numbers.Count == 0 ? "对方" : "未识别";
            var prefix = $"[L{i + 1} {TranscriptExport.Clock(line.T)} {who}] ";
            var prefixTokens = EstimateTokens(prefix);
            if (prefix.Length + 2 >= capacity || prefixTokens + 2 >= tokenCapacity) throw new AiException(AiFailure.Parse);
            // Keep a turn and its evidence together whenever it fits in an empty chunk.
            var size = prefix.Length + line.Src.Length + 1;
            var lineTokens = prefixTokens + EstimateTokens(line.Src) + 1;
            if (buffer.Length != 0 && size <= capacity && lineTokens <= tokenCapacity
                && (buffer.Length + size > capacity || bufferTokens + lineTokens > tokenCapacity))
            {
                FlushBuffer();
                SeedOverlapIfEligible(size);
            }
            else if (buffer.Length == 0)
            {
                SeedOverlapIfEligible(size);
            }
            var offset = 0;
            var wasSplit = false;
            while (true)
            {
                var room = capacity - buffer.Length - prefix.Length - 1;
                var tokenRoom = tokenCapacity - bufferTokens - prefixTokens - 1;
                if (room < 2 || tokenRoom < 2)
                {
                    FlushBuffer();
                    continue;
                }
                var count = FitLength(line.Src, offset, room, tokenRoom);
                buffer.Append(prefix).Append(line.Src, offset, count).Append('\n');
                bufferTokens += prefixTokens + EstimateTokens(line.Src.AsSpan(offset, count)) + 1;
                offset += count;
                if (offset < line.Src.Length)
                {
                    wasSplit = true;
                    FlushBuffer();
                }
                if (offset >= line.Src.Length) break;
            }
            if (!wasSplit && size <= MaxOverlapLineChars)
            {
                recentComplete.Enqueue(prefix + line.Src);
                while (recentComplete.Count > OverlapLines) recentComplete.Dequeue();
            }
            else
            {
                recentComplete.Clear();
            }
        }
        if (buffer.Length > 0) FlushBuffer();
        var times = lines.Select(l => l.T).ToList();
        Exception? rootFailure = null;
        using var batchCts = new CancellationTokenSource();
        async Task<(string Raw, MeetingNotes Notes)> Request(string prompt, bool root, bool merge)
        {
            // A merge holds two parts' notes, bounded by MaxMergeInputChars/MaxMergeInputTokens.
            if (!merge && prompt.Length > MaxPromptChars) throw new AiException(AiFailure.Parse);
            for (var attempt = 0; attempt < Attempts; attempt++)
            {
                // Another part failed for good: the notes cannot be made, stop asking.
                if (Volatile.Read(ref rootFailure) is { } prior) throw prior;
                var last = attempt == Attempts - 1;
                try
                {
                    var raw = await (root ? finalChat ?? chat : chat)(prompt);
                    var parsed = NotesPrompt.Parse(raw, times, lines[0].T, template);
                    if (parsed != null && NotesPrompt.Written(parsed, language)) return (raw, parsed);
                    // Why, without the content: not notes JSON, or in another language.
                    Log.Debug($"notes: {(root ? "final" : "part")} reply not used ({raw.Length} chars, " +
                              $"{(parsed == null ? "not notes JSON" : "not in " + language)}, attempt {attempt + 1})");
                }
                catch (AiException e) when (!last && e.Failure is AiFailure.Timeout or AiFailure.Network or AiFailure.Parse) { }
                if (!last) await DelayRetryAsync(batchCts.Token, () => Volatile.Read(ref rootFailure));
            }
            throw new AiException(AiFailure.Parse);
        }
        async Task<List<(string Raw, MeetingNotes Notes)>> Run(IReadOnlyList<string> inputs, bool merge, bool root)
        {
            var results = new (string Raw, MeetingNotes Notes)[inputs.Count];
            // Fixed workers bound both active requests and task allocation for very long meetings.
            var index = -1;
            await Task.WhenAll(Enumerable.Range(0, Math.Min(2, inputs.Count)).Select(async _ =>
            {
                int i;
                while (Volatile.Read(ref rootFailure) == null && (i = Interlocked.Increment(ref index)) < inputs.Count)
                {
                    var prompt = NotesPrompt.Build(new MeetingNotes(), lines, from, language, true, names, template, start,
                        merge ? Merge + inputs[i] : inputs[i]);
                    try { results[i] = await Request(prompt, root, merge); }
                    catch (Exception ex) { Interlocked.CompareExchange(ref rootFailure, ex, null); batchCts.Cancel(); throw; }
                }
            }));
            return results.ToList();
        }

        string BuildMergeGroup(List<(string Raw, MeetingNotes Notes)> pair)
        {
            var combined = string.Join("\n", pair.Select(part => part.Raw));
            if (combined.Length <= MaxMergeInputChars && EstimateTokens(combined) <= MaxMergeInputTokens)
                return combined;
            // Compact verbose child JSON when merging deep trees so super-long meetings stay within budget;
            // local NoteRetention.Apply still preserves every child detail right after merge.
            var compacted = pair.Select(part => NotesPrompt.Compact(part.Notes, template)).ToList();
            var compactJoined = string.Join("\n", compacted);
            if (compactJoined.Length <= MaxMergeInputChars && EstimateTokens(compactJoined) <= MaxMergeInputTokens)
                return compactJoined;
            var perPartChars = Math.Max(2048, (MaxMergeInputChars - 16) / Math.Max(1, compacted.Count));
            var perPartTokens = Math.Max(1024, MaxMergeInputTokens / Math.Max(1, compacted.Count));
            return string.Join("\n", compacted.Select(c =>
            {
                var fit = FitLength(c, 0, perPartChars, perPartTokens);
                return fit < c.Length ? c[..fit] : c;
            }));
        }

        var eligible = (changed ?? Enumerable.Range(from, lines.Count - from).ToArray()).ToHashSet();
        var level = await Run(chunks, false, chunks.Count == 1);
        while (level.Count > 1)
        {
            var groups = new List<string>();
            for (var i = 0; i < level.Count; i += 2)
                groups.Add(BuildMergeGroup(level.Skip(i).Take(2).ToList()));
            var parents = await Run(groups, true, groups.Count == 1);
            // A reduction may omit a child's details. Retain them locally without resending
            // an ever-growing transcript or accepting a partial response as a checkpoint.
            for (var i = level.Count - 1; i >= 0; --i)
            {
                var parent = parents[i / 2].Notes;
                var child = level[i].Notes;
                parent.Revisions.AddRange(child.Revisions);
                NoteRetention.Apply(child, parent, lines, eligible);
            }
            level = parents;
        }
        return level[0].Notes;
    }
}

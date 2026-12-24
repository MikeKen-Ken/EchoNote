using System.Text;

namespace Flora;

/// Bounded map/reduce over original evidence ids. Nothing is persisted until the root succeeds.
internal static class NotesBatch
{
    /// The transcript's share of a request is bounded by this; merge requests are not (see `Request`).
    internal const int MaxPromptChars = 24000;
    /// Tries per request. DeepSeek (deepseek-flash) now and then writes a long reply with a bracket
    /// out of place: one part in about fifteen in tests, right again when asked anew (issue #4).
    private const int Attempts = 3;
    private const string Merge = "\nOrdered partial notes (JSON), earliest first. Merge these into full meeting notes. Preserve original L evidence ids and seconds from the original meeting start, never rebase times. Preserve decisions, owners, deadlines and every template section.\n";

    internal static async Task<MeetingNotes> Generate(IReadOnlyList<TranscriptLine> lines, string language,
        IReadOnlyDictionary<int, string>? names, NoteTemplate template, DateTime start, Func<string, Task<string>> chat, Func<string, Task<string>>? finalChat = null,
        int from = 0, MeetingNotes? previous = null, IReadOnlyList<int>? changed = null)
    {
        var skeleton = NotesPrompt.Build(new MeetingNotes(), lines, from, language, true, names, template, start, "");
        var capacity = MaxPromptChars - skeleton.Length - Merge.Length;
        if (capacity < 256) throw new AiException(AiFailure.Parse);
        var numbers = SpeakerLabels.Numbers(lines);
        var chunks = new List<string>();
        var buffer = new StringBuilder();
        // Oversized prior notes are reduced as notes, never by replaying covered transcript lines.
        if (previous != null)
        {
            const string label = "Earlier meeting notes (JSON excerpt, not new speech). Preserve decisions, timing and commitments.\n";
            var prior = NotesPrompt.Compact(previous, template);
            for (int pos = 0; pos < prior.Length;)
            {
                var length = Math.Min(prior.Length - pos, capacity - label.Length);
                if (length > 1 && pos + length < prior.Length && char.IsHighSurrogate(prior[pos + length - 1])) length--;
                chunks.Add(label + prior.Substring(pos, length));
                pos += length;
            }
        }
        foreach (var i in changed ?? Enumerable.Range(from, lines.Count - from).ToArray())
        {
            var line = lines[i];
            var who = line.Speaker == "me" ? "你" : numbers.TryGetValue(line.Id, out var n)
                ? names != null && names.TryGetValue(n, out var name) ? name : $"发言人{n}"
                : numbers.Count == 0 ? "对方" : "未识别";
            var prefix = $"[L{i + 1} {TranscriptExport.Clock(line.T)} {who}] ";
            if (prefix.Length + 2 >= capacity) throw new AiException(AiFailure.Parse);
            // Keep a turn and its evidence together whenever it fits in an empty chunk.
            var size = prefix.Length + line.Src.Length + 1;
            if (buffer.Length != 0 && size <= capacity && buffer.Length + size > capacity)
            {
                chunks.Add(buffer.ToString(0, buffer.Length - 1));
                buffer.Clear();
            }
            var offset = 0;
            while (true)
            {
                var room = capacity - buffer.Length - prefix.Length - 1;
                if (room < 2)
                {
                    chunks.Add(buffer.ToString(0, buffer.Length - 1));
                    buffer.Clear();
                    continue;
                }
                var count = Math.Min(room, line.Src.Length - offset);
                // Keep UTF-16 surrogate pairs intact across requests.
                if (count > 1 && offset + count < line.Src.Length && char.IsHighSurrogate(line.Src[offset + count - 1])) count--;
                buffer.Append(prefix).Append(line.Src, offset, count).Append('\n');
                offset += count;
                if (offset < line.Src.Length)
                {
                    chunks.Add(buffer.ToString(0, buffer.Length - 1));
                    buffer.Clear();
                }
                if (offset >= line.Src.Length) break;
            }
        }
        if (buffer.Length > 0) chunks.Add(buffer.ToString(0, buffer.Length - 1));
        var times = lines.Select(l => l.T).ToList();
        var failed = 0;
        async Task<(string Raw, MeetingNotes Notes)> Request(string prompt, bool root, bool merge)
        {
            // A merge holds two parts' notes, as long as they came.
            if (!merge && prompt.Length > MaxPromptChars) throw new AiException(AiFailure.Parse);
            for (var attempt = 0; attempt < Attempts; attempt++)
            {
                // Another part failed for good: the notes cannot be made, stop asking.
                if (Volatile.Read(ref failed) != 0) throw new AiException(AiFailure.Parse);
                var last = attempt == Attempts - 1;
                try
                {
                    var raw = await (root ? finalChat ?? chat : chat)(prompt);
                    var parsed = NotesPrompt.Parse(raw, times, lines[0].T, template);
                    if (parsed != null && NotesPrompt.Written(parsed, language))
                    {
                        return (raw, parsed);
                    }
                    // Why, without the content: not notes JSON, or in another language.
                    Log.Debug($"notes: {(root ? "final" : "part")} reply not used ({raw.Length} chars, " +
                              $"{(parsed == null ? "not notes JSON" : "not in " + language)}, attempt {attempt + 1})");
                }
                catch (AiException e) when (!last && e.Failure is AiFailure.Timeout or AiFailure.Network or AiFailure.Parse) { }
                if (!last) await Task.Delay(250);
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
                while (Volatile.Read(ref failed) == 0 && (i = Interlocked.Increment(ref index)) < inputs.Count)
                {
                    var prompt = NotesPrompt.Build(new MeetingNotes(), lines, from, language, true, names, template, start,
                        merge ? Merge + inputs[i] : inputs[i]);
                    try { results[i] = await Request(prompt, root, merge); }
                    catch
                    {
                        Volatile.Write(ref failed, 1);
                        throw;
                    }
                }
            }));
            return results.ToList();
        }
        var eligible = (changed ?? Enumerable.Range(from, lines.Count - from).ToArray()).ToHashSet();
        var level = await Run(chunks, false, chunks.Count == 1);
        while (level.Count > 1)
        {
            var groups = new List<string>();
            for (var i = 0; i < level.Count; i += 2)
                groups.Add(string.Join("\n", level.Skip(i).Take(2).Select(part => part.Raw)));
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

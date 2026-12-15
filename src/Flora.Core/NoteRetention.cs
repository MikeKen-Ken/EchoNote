namespace Flora;

internal sealed record NoteRevision(string Section, string Kind, string Before, string After, int Line, string Quote);

/// The model supplies the current overview and new facts. Existing facts belong to the local record.
/// Only patch the fresh response. A failed or stale request must leave the previous snapshot intact.
internal static class NoteRetention
{
    internal const string History = "$revisionHistory";

    internal static bool Apply(MeetingNotes prior, MeetingNotes next, IReadOnlyList<TranscriptLine> lines,
        IReadOnlyCollection<int> changed)
    {
        var revisions = next.Revisions.ToLookup(r => (r.Section, r.Before));
        var history = prior.Parts().Concat(next.Parts()).Where(s => s.Key == History)
            .SelectMany(s => s.Items).DistinctBy(item => (item.Text, item.T)).ToList();
        var previousCount = history.Count;
        var allowed = changed as HashSet<int> ?? changed.ToHashSet();

        // Seconds are not unique: the two audio channels may share a timestamp.
        NoteRevision? Revision(string section, string before)
        {
            var matches = revisions[(section, before)].Distinct().ToArray();
            if (matches.Length != 1) return null;
            var edit = matches[0];
            if (!allowed.Contains(edit.Line) || edit.Quote.Length == 0 ||
                !lines[edit.Line].Src.Contains(edit.Quote, StringComparison.Ordinal)) return null;
            return edit.Kind switch
            {
                "cancel" when edit.After.Length == 0 => edit,
                "replace" or "merge" when edit.After.Length > 0 => edit,
                _ => null
            };
        }

        void Record(NoteRevision edit, string description, string? replacement)
        {
            var target = replacement ?? Localization.L.T("已取消");
            history.Add(new NoteItem { Text = $"{description} → {target} · 「{edit.Quote}」", T = lines[edit.Line].T, Support = 1 });
        }

        static string Describe(NoteItem item) => string.Join(" · ",
            new[] { item.Text, item.Owner, item.Due }.Where(x => !string.IsNullOrEmpty(x)));

        next.Title ??= prior.Title;
        if (next.Summary.Length == 0) next.Summary = prior.Summary;
        next.Sections ??= next.Parts().ToList();
        foreach (var part in prior.Parts().Where(p => p.Key != History))
        {
            var target = next.Sections.FirstOrDefault(p => p.Key == part.Key);
            if (target == null)
            {
                if (part.Items.Count > 0)
                    next.Sections.Add(new() { Key = part.Key, Title = part.Title, Style = part.Style, Items = [.. part.Items] });
                continue;
            }
            var existing = part.Items.ToLookup(i => i.Text);
            var incoming = target.Items.ToLookup(i => i.Text);
            var retained = new List<NoteItem>();
            var removed = new HashSet<string>();
            var replacements = new HashSet<NoteItem>();
            foreach (var item in part.Items)
            {
                if (existing[item.Text].Count() == 1 && Revision(part.Key, item.Text) is { } edit)
                {
                    var candidates = incoming[edit.After].Where(i => i.Sources.Contains(edit.Line + 1) &&
                        (i.Text, i.Owner, i.Due) != (item.Text, item.Owner, item.Due)).ToList();
                    if (edit.Kind == "cancel" || candidates.Count == 1)
                    {
                        var replacement = candidates.FirstOrDefault();
                        if (replacement != null)
                        {
                            replacements.Add(replacement);
                            if (item.Text == replacement.Text && item.Owner == replacement.Owner)
                                replacement.Done ??= item.Done;
                        }
                        removed.Add(item.Text);
                        Record(edit, Describe(item), replacement == null ? null : Describe(replacement));
                        continue;
                    }
                }
                retained.Add(item);
            }
            var keys = retained.Select(i => (i.Text, i.Owner, i.Due)).ToHashSet();
            foreach (var item in target.Items)
            {
                if (removed.Contains(item.Text) && !replacements.Contains(item) &&
                    (item.Sources.Count == 0 || existing[item.Text].Any(i => (i.Owner, i.Due) == (item.Owner, item.Due)))) continue;
                // A model can echo an old structured item as a bare string.
                if (item.Owner == null && item.Due == null && item.Sources.Count == 0 &&
                    existing.Contains(item.Text) && !replacements.Contains(item)) continue;
                if (keys.Add((item.Text, item.Owner, item.Due))) retained.Add(item);
            }
            target.Items = retained;
        }
        next.Sections.RemoveAll(s => s.Key == History);
        next.Conclusions = next.Sections.FirstOrDefault(s => s.Key == "conclusions")?.Items ?? [];
        next.Todos = next.Sections.FirstOrDefault(s => s.Key == "todos")?.Items ?? [];

        var oldPoints = prior.Topics.SelectMany(t => t.Points).ToLookup(p => p);
        var priorTitles = prior.Topics.ToLookup(t => t.Title);
        var incomingTopics = next.Topics.ToLookup(t => t.Title);
        var used = new HashSet<NoteTopic>();
        var combined = new List<NoteTopic>();
        foreach (var old in prior.Topics)
        {
            var candidates = incomingTopics[old.Title].Where(t => !used.Contains(t)).ToArray();
            var update = candidates.FirstOrDefault(t => t.Start == old.Start);
            if (update == null && candidates.Length == 1 && priorTitles[old.Title].Count() == 1)
                update = candidates[0];
            if (update != null) used.Add(update);
            var topic = new NoteTopic { Title = old.Title, Start = old.Start, Summary = old.Summary,
                Fishbone = CombineFishbone(old.Fishbone, update?.Fishbone) };
            if (update is { Summary.Length: > 0 }) topic.Summary = update.Summary;
            var times = new List<double?>();
            var removedPoints = new HashSet<string>();
            for (var i = 0; i < old.Points.Count; i++)
            {
                var point = old.Points[i];
                if (oldPoints[point].Count() == 1 && Revision("topics", point) is { } edit &&
                    (edit.Kind == "cancel" || (update != null && point != edit.After &&
                     update.Points.Where((p, j) => p == edit.After && update.PointSources.ElementAtOrDefault(j)?.Contains(edit.Line + 1) == true).Count() == 1)))
                {
                    Record(edit, point, edit.Kind == "cancel" ? null : edit.After);
                    removedPoints.Add(point);
                    continue;
                }
                topic.Points.Add(point);
                times.Add(old.PointTime(i));
                topic.PointSources.Add(old.PointSources.ElementAtOrDefault(i) ?? []);
            }
            if (update != null)
            {
                var seen = topic.Points.ToHashSet();
                seen.UnionWith(removedPoints);
                for (var i = 0; i < update.Points.Count; i++)
                    if (seen.Add(update.Points[i]))
                    {
                        topic.Points.Add(update.Points[i]);
                        times.Add(update.PointTime(i));
                        topic.PointSources.Add(update.PointSources.ElementAtOrDefault(i) ?? []);
                    }
            }
            topic.PointTimes = times.Any(t => t != null) ? times : null;
            combined.Add(topic);
        }
        next.Topics = combined.Concat(next.Topics.Where(t => !used.Contains(t))).OrderBy(t => t.Start).ToList();
        if (history.Count > 0)
            next.Sections.Add(new() { Key = History, Title = "变更记录", Style = "dot", Items = history });

        next.Terms = prior.Terms.Concat(next.Terms).GroupBy(t => t.Name).Select(group => new NoteTerm
        {
            Name = group.Key,
            Note = JoinDistinct(group.Select(t => t.Note)),
            Heard = group.SelectMany(t => t.Heard).Distinct().ToList()
        }).ToList();
        return history.Count > previousCount;
    }

    // Previously combined descriptions can be echoed alongside one of their components.
    private static string JoinDistinct(IEnumerable<string> descriptions) =>
        string.Join(" / ", descriptions.SelectMany(s => s.Split(" / ", StringSplitOptions.RemoveEmptyEntries)).Distinct());

    private static Fishbone? CombineFishbone(Fishbone? old, Fishbone? update)
    {
        if (old == null || update == null) return old ?? update;
        return new Fishbone
        {
            Question = JoinDistinct([old.Question, update.Question]),
            Branches = old.Branches.Concat(update.Branches).DistinctBy(b => (b.Label, b.Detail)).ToList()
        };
    }
}

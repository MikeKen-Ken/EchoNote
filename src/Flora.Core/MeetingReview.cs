using System.Text.RegularExpressions;

namespace Flora;

public sealed record CommitmentCandidate(ConversationLine Line, string Owner, string Due, LinkedAction? Action, bool Ambiguous = false);
public sealed record ReviewChange(ConversationLine Before, ConversationLine After);
public sealed record SavedHighlight(string Meeting, string Title, DateTime Started, CoachEntry Entry, bool Favorite = true);

// Deliberately local. A suggestion is never added to a todo list until the user confirms it.
// Chat text is resolved from the currently linked export and is not cached on disk.
public sealed record MeetingReview(IReadOnlyList<CommitmentCandidate> Promises, IReadOnlyList<ReviewChange> Changes)
{
    private const RegexOptions Flags = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;
    private static readonly Regex Date = new(
        @"(?<![\d.a-z])(?:(?:20\d\d\.(?:1[0-2]|0?[1-9])\.|(?:20\d\d[-/年]\s*)?(?:1[0-2]|0?[1-9])\s*[-/月]\s*)(?:3[01]|[12]\d|0?[1-9])(?!\d)(?:\s*[日号號])?|(?:3[01]|[12]\d|0?[1-9])\s*[日号號])|(?:这|這|本|下下|下)(?:周|週|星期)[一二三四五六日天末]?|(?:周|週|星期)[一二三四五六日天末]|今天|今日|明天|明日|后天|後天|今晚|明晚|月底|本月底|下月底|本月|下月|本季度|\b(?:tomorrow|today|(?:next )?(?:monday|tuesday|wednesday|thursday|friday|saturday|sunday|week|month))\b", Flags);
    private static readonly Regex Quantity = new(@"\d+(?:[.,]\d+)?\s*(?:mb|gb|tb|kb|万元|万|元|萬|美元|%|天|周|小时|小時|分钟|分鐘|秒|人|个|個|份|次|张|条|條|页|頁|台)", Flags | RegexOptions.NonBacktracking);
    private static readonly Regex Uncertain = new(
        @"[?？吗嗎]|是否|能否|可否|要不要|先别|假如|如果|假设|假設|也许|可能|考虑|考慮|待定|未定|暂定|建議|建议|不确定|不確定|还没|還沒|争取|爭取|尽量|盡量|他说|她说|他說|她說|听说|听到|据说|例如|听起来|无法保证|还不确定|不保证|未确定|再看看|先看看|不能确定|无法确认|没决定|\b(?:if|maybe|try|might|please|could|would|said|probably|consider)\b", Flags);
    private static readonly Regex NoPromise = new(@"不(?:会|會|能|负责|提交|上线|上線|交付|提供|支持|给|給|安排|确认|完成)|没有答应|拒绝|尚未|(?:完成|交付|安排|提交|上线|发送|实现|提供|做|给)不了|已(?:经|經)?(?:提交|交付|完成|上线|上線|提供|发送|修复|确认|安排|发出)|(?:提交|交付|完成|发送|发出|修复|上线)了|暂停|取消|不再|没说|转述|未承诺|[“「]|\b(?:won’t|never|no longer)\b", Flags);
    private static readonly Regex Intent = new(
        @"^(?:好[的啊]?[，,、 ]*)?(?:我(?:们|們)?|由我|包在我身上|保证|保證|承诺|承諾|\b(?:i|we)\b)|お約束します|対応します|약속합니다|하겠습니다", Flags);
    private static readonly Regex Collective = new(@"^(?:好[的啊]?[，,、 ]*)?(?:我[们們]|由我[们們]|\bwe\b)", Flags);
    private static readonly Regex Unchanged = new(
        @"(?:不|没|未|无需|不要|不用|不必|不再|没有|無需|不會|不会|不能|并非)\s*(?:改|变更|變更|调|調|取消|移除|推迟|延期|提前|延后|撤销|下线|更正)|不变|不變|照旧|保持原定|\b(?:unchanged|no change|not (?:cancel|chang)|do not)\b", Flags);
    private static readonly Regex Revision = new(
        @"改为|改為|改成|调整为|調整為|改到|改期|推迟|推遲|延期|延后|提前到|取消|移除|下线|下線|不再|更正|变更|變更|以此为准|\b(?:instead|changed? to|rescheduled?|remove|cancel(?:led)?)\b", Flags);
    private static readonly Regex Fact = new(
        @"上线|上線|交付|提交|截止|完成|发布|發布|部署|验收|驗收|测试|測試|交接|付款|开会|開會|排期|预算|預算|费用|費用|价格|報價|报价|限额|上限|下限|限制|支持|支援|新增|保留|增加|需求|需要|必须|必須|约定|確認|确认|\b(?:ship|release|launch|deliver|deadline|support|limit|budget|add)\b", Flags);
    private static readonly Regex Filler = new(
        @"我们|我們|你们|那个|这个|現在|现在|之前|之后|项目|項目|产品|功能|模块|模組|方案|版本|时间|以后|还是|确定|计划|原定|原来|正式|一个|关于|可以|本次|原本|已经|安排|预计|按照|这边|这次|的话|目前|默认|要求|阶段|日期|原有|最终|希望|周末|上午|下午|晚上", Flags);
    private static readonly Regex EnglishFiller = new(
        @"\b(?:the|this|that|will|must|should|would|with|from|into|plan|before|after|project|feature|next|please|need|scheduled|schedule|have|are|for|and)\b", Flags);
    private static readonly Regex[] Removals = [Date, Quantity, Revision, Fact, Filler, EnglishFiller];
    private static readonly Regex Terms = new(@"[\p{IsCJKUnifiedIdeographs}]{2,}|[a-z][a-z0-9_-]{2,}", Flags);
    private static readonly Regex Release = new(@"上线|上線|发布|發布|部署|\b(?:release|launch)\b", Flags);
    private static readonly Regex Delivery = new(@"交付|提交|交接|\b(?:ship|deliver)\b", Flags);
    private static readonly Regex Check = new(@"测试|測試|验收|驗收|\b(?:test|review)\b", Flags);
    private static readonly Regex Negative = new(@"取消|移除|不再|下线|下線|\b(?:remove|cancel(?:led)?)\b", Flags);

    public static IReadOnlyList<SavedHighlight> Highlights(SessionStore store, bool all, CancellationToken ct, out bool incomplete)
    {
        incomplete = false;
        var saved = new List<SavedHighlight>();
        foreach (var session in store.All)
        {
            ct.ThrowIfCancellationRequested();
            // A meeting with no favorites need not deserialize its entire local journal.
            if (!all && !File.Exists(Path.Combine(store.Folder(session.Id), "coach-favorites.json"))) continue;
            var history = store.GetCoachHistory(session.Id, retryPartial: true);
            incomplete |= history.Partial || history.Pending;
            foreach (var entry in history.Entries.Reverse())
            {
                ct.ThrowIfCancellationRequested();
                var favorite = history.Favorites.Contains(entry.Id);
                if (all || favorite) saved.Add(new(session.Id, session.DisplayTitle, session.StartedAt, entry, favorite));
            }
        }
        return saved;
    }

    public static MeetingReview Load(SessionStore store, string? active, string? group,
        IReadOnlyList<WeChatMessage> messages, IReadOnlyDictionary<string, ConversationMark> marks,
        ResearchData research, SpeakerDisplayMode mode, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (group != null && !store.Groups.Any(g => g.Id == group)) return new([], []);
        var rows = new List<ConversationLine>();
        var onlyDate = new HashSet<string>();
        foreach (var s in store.All)
        {
            ct.ThrowIfCancellationRequested();
            if (group != null ? store.GroupOf(s.Id) != group : active != s.Id) continue;
            if (store.Snapshot(s.Id, freezeLines: true) is { } snap)
                foreach (var row in ConversationLine.Meeting(snap, mode))
                {
                    ct.ThrowIfCancellationRequested();
                    if (row.Entry.Kind == EvidenceKind.Quote) rows.Add(row);
                }
        }
        var hasMovesIntoGroup = group != null && research.ChatProjects.ContainsValue(group);
        foreach (var m in messages)
        {
            ct.ThrowIfCancellationRequested();
            if (group == null ? m.ConversationId != active :
                !hasMovesIntoGroup && marks.GetValueOrDefault(m.ConversationId)?.Group != group) continue;
            // Hash the source only when a message can contribute. Always resolve saved links,
            // even when their wording does not match today's language rules.
            if (research.Actions.Length == 0 && !CouldContribute(m.Text)) continue;
            var entry = Evidence.From(m);
            // An explicit empty assignment removes a particular message from the thread's project.
            if (group != null && (research.ChatProjects.GetValueOrDefault(entry.Key) ??
                marks.GetValueOrDefault(m.ConversationId)?.Group) != group) continue;
            if (m.Time.Length <= 10) onlyDate.Add(entry.Key);
            rows.Add(new(entry, m.Sender));
        }
        return Analyze(rows, onlyDate, research.Actions, ct);
    }

    // Saved research references predate transcript IDs. If two voices say the same words
    // at the same time, that reference alone cannot safely identify a follow-up's owner.
    public static bool Confirmable(ConversationLine line, Func<string, Session?> snapshot, SpeakerDisplayMode mode)
    {
        if (line.Chat) return true; // Chat evidence is revalidated against the linked export by the caller.
        if (line.Entry.Meeting is not { } id || snapshot(id) is not { } s) return false;
        var matches = ConversationLine.Meeting(s, mode).Where(r => r.Entry.Key == line.Entry.Key).Take(2).ToArray();
        return matches.Length == 1 && matches[0] == line;
    }

    private static bool CouldContribute(string raw)
    {
        var text = raw.Trim();
        return text.Length is > 0 and <= 600 && !Uncertain.IsMatch(text) &&
            (Intent.IsMatch(text) || Revision.IsMatch(text) || Fact.IsMatch(text));
    }

    private static MeetingReview Analyze(List<ConversationLine> rows, HashSet<string> dateOnly,
        LinkedAction[] saved, CancellationToken ct)
    {
        var promises = new List<CommitmentCandidate>();
        var changes = new List<ReviewChange>();
        var linked = new Dictionary<string, LinkedAction>();
        foreach (var action in saved)
            foreach (var key in action.Sources) linked.TryAdd(key, action);
        var seenActions = new HashSet<string>();
        var last = new Dictionary<(string Term, int Milestone), FactRow>();
        var seenQuotes = new HashSet<string>();
        var ambiguous = new HashSet<string>();
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (!row.Chat && !seenQuotes.Add(row.Entry.Key)) ambiguous.Add(row.Entry.Key);
        }
        foreach (var row in rows.OrderBy(r => r.When))
        {
            ct.ThrowIfCancellationRequested();
            var text = row.Text.Trim();
            if (text.Length == 0) continue;
            var action = linked.GetValueOrDefault(row.Entry.Key);
            bool duplicate = ambiguous.Contains(row.Entry.Key) ||
                action?.QuoteLineId is { } anchor && anchor != row.LineId;
            if (!duplicate && action != null)
            {
                if (seenActions.Add(action.Id) && action.Sources.Length == 1)
                    promises.Add(new(row, action.Owner, action.Due, action));
            }
            else if (text.Length <= 600 && Intent.IsMatch(text) && !Uncertain.IsMatch(text) && !NoPromise.IsMatch(text) && !Unchanged.IsMatch(text) && CoachReview.IsCommitment(text))
            {
                var owner = (row.Named || row.Chat) && !Collective.IsMatch(text) ? row.Speaker : "";
                promises.Add(new(row, owner, RevisedValue(Date, text), null, duplicate));
            }

            // No strong claim of chronology for undated messages, questions or unanchored changes.
            if (row.When == null || text.Length > 600 || Uncertain.IsMatch(text) || Unchanged.IsMatch(text)) continue;
            var revision = Revision.IsMatch(text);
            if (!revision && !Fact.IsMatch(text)) continue;
            var date = RevisedValue(Date, text);
            var amount = RevisedValue(Quantity, text).Replace(" ", "").ToLowerInvariant();
            var current = new FactRow(row, dateOnly.Contains(row.Entry.Key), date, amount, Negative.IsMatch(text));
            var terms = Subjects(text);
            if (terms.Length == 0) continue;
            // Keep releases, hand-offs and tests separate. A generic cancellation can
            // still refer to the last mention of a subject regardless of milestone.
            int kind = Release.IsMatch(text) ? 1 : Delivery.IsMatch(text) ? 2 : Check.IsMatch(text) ? 3 : 0;
            var prior = terms.Select(term => last.GetValueOrDefault((term, kind == 0 ? -1 : kind)) ??
                    last.GetValueOrDefault((term, 0))).Where(x => x != null)
                .GroupBy(x => x!).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key.Row.When).FirstOrDefault();
            if (prior != null && prior.Key.Row.When < row.When &&
                (!(current.DateOnly || prior.Key.DateOnly) || prior.Key.Row.When.Value.Date < row.When.Value.Date) &&
                prior.Key.Row.Text != row.Text && prior.Count() * 2 >= Math.Max(terms.Length, prior.Key.TermCount) &&
                (current.Negative != prior.Key.Negative || QuantityChanged(current.Amount, prior.Key.Amount) ||
                    Different(current.Date, prior.Key.Date) ||
                    revision && !current.Negative && date == "" && amount == ""))
                changes.Add(new(prior.Key.Row, row));
            current.TermCount = terms.Length;
            foreach (var term in terms) last[(term, kind)] = last[(term, -1)] = current;
        }
        promises.Reverse();
        changes.Reverse();
        return new(promises, changes);
    }

    private sealed record FactRow(ConversationLine Row, bool DateOnly, string Date, string Amount, bool Negative)
    {
        public int TermCount { get; set; }
    }

    private static string RevisedValue(Regex field, string text)
    {
        var first = field.Match(text);
        if (!first.Success) return "";
        var change = Revision.Match(text, first.Index + first.Length);
        return change.Success && field.Match(text, change.Index + change.Length) is { Success: true } after
            ? after.Value : first.Value;
    }

    private static bool QuantityChanged(string a, string b)
    {
        static string Unit(string s) => s.TrimStart("0123456789.,".ToCharArray());
        return Different(a, b) && Unit(a) == Unit(b);
    }

    private static bool Different(string a, string b) => a.Length > 0 && b.Length > 0 &&
        !string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string[] Subjects(string text)
    {
        string clean = text.ToLowerInvariant();
        foreach (var re in Removals) clean = re.Replace(clean, " ");
        var terms = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Terms.Matches(clean))
        {
            var word = m.Value;
            if (word[0] <= 'z') terms.Add(word);
            else for (int i = 1; i < word.Length; i++) terms.Add(word.Substring(i - 1, 2));
        }
        return terms.ToArray();
    }
}

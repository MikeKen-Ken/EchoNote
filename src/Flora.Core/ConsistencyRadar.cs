using System.Globalization;
using System.Text.RegularExpressions;
using Flora.Localization;
using Flora.Search;

namespace Flora;

public sealed record RadarAlert(
    string Id,
    string CurrentQuote,
    double CurrentAt,
    string PriorSessionId,
    string PriorSessionTitle,
    double? PriorAt,
    string PriorQuote,
    string ConflictReason)
{
    public string? LineId { get; init; }
    public string? PriorGroupId { get; init; }
    public DateTime DetectedAtUtc { get; init; } = DateTime.UtcNow;
}

/// 100% local, zero-egress in-meeting consistency radar. Evaluates finalized transcript lines
/// strictly against the user's explicitly authorized group/memory scope (zero cross-group leakage,
/// zero UserNotes, zero ProjectNote.Customer).
public sealed class ConsistencyRadar
{
    private const int MaxAlerts = 100;
    private const RegexOptions Flags = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking;

    private static readonly Regex CueSignalRegex = new(
        @"\d|预算|报价|费用|价格|成本|上限|人数|并发|延迟|超时|上线|交付|截止|排期|时间|日期|下周|本周|月底|年底|Q[1-4]|周[一二三四五六日天]|月\d|必须|禁止|不能|不可|不支持|离线|本地|云端|联网|承诺|保证|budget|cost|price|quote|cap|deadline|due|launch|deliver|ship|must|cannot|can't|won't|forbid|offline|online|cloud|sla|latency|promise|guarantee",
        Flags);

    private static readonly Regex NumericRegex = new(
        @"(?<cur>[$¥€£])?\s*(?<num>\d{1,3}(?:,\d{3})+|\d+(?:\.\d+)?)\s*(?<unit>万|w|千|k|百万|m|%|％|元|美元|usd|rmb|天|日|周|个?月|年|ms|s|秒|小时|h|人|台|次)?",
        Flags);

    private static readonly Regex IsoDateRegex = new(@"\b(20\d{2}[-/]\d{1,2}[-/]\d{1,2})\b", Flags);
    private static readonly Regex CjkDateRegex = new(@"(\d{1,2}月\d{1,2}[日号]?|下?周[一二三四五六日天]|Q[1-4]|月底|年底)", Flags);

    private static readonly Regex NegativePolarityRegex = new(
        @"不能|不可|禁止|拒绝|不支持|不提供|不做|不接受|取消|暂不|不连|离线|仅本地|never|cannot|can't|won't|disallow|forbid|without|offline",
        Flags);

    private static readonly Regex PositivePolarityRegex = new(
        @"必须|一定要|务必|支持|提供|允许|开启|上线|接入|联网|云端|在线|must|require|support|allow|enable|online|cloud",
        Flags);

    private static readonly HashSet<string> MetricTopicTokens = new(StringComparer.Ordinal)
    {
        "预算", "报价", "费用", "价格", "成本", "上限", "人数", "人天", "工期", "周期", "延迟", "超时",
        "并发", "可用", "交付", "上线", "截止", "排期", "名额", "折扣", "人数",
        "budget", "cost", "price", "quote", "cap", "headcount", "latency", "timeout", "sla", "deadline", "due", "launch",
    };

    private static readonly HashSet<string> StopTokens = new(StringComparer.Ordinal)
    {
        "我们", "你们", "他们", "这个", "那个", "一个", "可以", "需要", "已经", "现在", "还是", "或者", "因为", "所以",
        "如果", "就是", "以及", "关于", "目前", "确认", "一下", "这边", "那边", "然后", "应该", "可能",
        "the", "and", "for", "with", "that", "this", "will", "from", "have", "are", "was", "not",
    };

    private readonly record struct NumericSignal(double Value, string Raw, string UnitFamily);

    private sealed record ScopeFact(
        string PriorId,
        string PriorSessionId,
        string PriorSessionTitle,
        string? GroupId,
        double? PriorAt,
        string Quote,
        HashSet<string> TopicTokens,
        List<NumericSignal> Numbers,
        List<string> Dates,
        int Polarity);

    private readonly object gate = new();
    private readonly List<ScopeFact> scopeFacts = [];
    private readonly List<RadarAlert> alerts = [];
    private readonly HashSet<string> evaluatedLineIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> emittedAlertKeys = new(StringComparer.Ordinal);
    private string? activeGroupId;

    public event Action<RadarAlert>? AlertRaised;
    public event Action? AlertsChanged;

    public string? ActiveGroupId
    {
        get { lock (gate) return activeGroupId; }
    }

    public IReadOnlyList<RadarAlert> Alerts
    {
        get { lock (gate) return alerts.ToArray(); }
    }

    public int ScopeFactCount
    {
        get { lock (gate) return scopeFacts.Count; }
    }

    /// Configures the strictly authorized scope. Passing null/empty groupId and empty approvedContext
    /// fails closed with 0 scope facts (zero cross-group leakage).
    public void ConfigureScope(
        string? groupId,
        IReadOnlyList<ProjectNote>? approvedContext,
        IReadOnlyList<Session>? authorizedSessions = null,
        IReadOnlySet<string>? allowedSessionIds = null,
        Func<string, string?>? sessionGroupLookup = null)
    {
        var normalizedGroup = string.IsNullOrWhiteSpace(groupId) ? null : groupId.Trim();
        var nextFacts = new List<ScopeFact>();

        if (approvedContext != null && normalizedGroup != null)
        {
            foreach (var note in approvedContext)
            {
                if (!string.Equals(note.GroupId, normalizedGroup, StringComparison.Ordinal)) continue;
                var fact = BuildFact(
                    priorId: $"mem:{note.Id}",
                    priorSessionId: $"memory:{note.Id}",
                    priorSessionTitle: string.IsNullOrWhiteSpace(note.Source) ? L.T("项目记忆") : note.Source,
                    groupId: normalizedGroup,
                    priorAt: null,
                    quote: note.Text);
                if (fact != null) nextFacts.Add(fact);
            }
        }

        if (authorizedSessions != null && normalizedGroup != null)
        {
            foreach (var s in authorizedSessions)
            {
                if (string.IsNullOrWhiteSpace(s.Id)) continue;
                if (allowedSessionIds != null && !allowedSessionIds.Contains(s.Id)) continue;
                if (sessionGroupLookup != null &&
                    !string.Equals(sessionGroupLookup(s.Id), normalizedGroup, StringComparison.Ordinal))
                    continue;

                AddSessionFacts(s, normalizedGroup, nextFacts);
            }
        }

        lock (gate)
        {
            activeGroupId = normalizedGroup;
            scopeFacts.Clear();
            scopeFacts.AddRange(nextFacts);
        }
    }

    public void Clear()
    {
        bool hadAlerts;
        lock (gate)
        {
            activeGroupId = null;
            scopeFacts.Clear();
            evaluatedLineIds.Clear();
            emittedAlertKeys.Clear();
            hadAlerts = alerts.Count > 0;
            alerts.Clear();
        }
        if (hadAlerts) AlertsChanged?.Invoke();
    }

    public bool DismissAlert(string alertId)
    {
        if (string.IsNullOrWhiteSpace(alertId)) return false;
        bool removed;
        lock (gate)
        {
            var idx = alerts.FindIndex(a => string.Equals(a.Id, alertId, StringComparison.Ordinal));
            if (idx < 0) return false;
            alerts.RemoveAt(idx);
            removed = true;
        }
        if (removed) AlertsChanged?.Invoke();
        return removed;
    }

    public IReadOnlyList<RadarAlert> EvaluateSessionLines(Session? session)
    {
        if (session == null) return [];
        var newlyRaised = new List<RadarAlert>();
        foreach (var line in session.Lines)
        {
            var hits = EvaluateLine(line);
            if (hits.Count > 0) newlyRaised.AddRange(hits);
        }
        return newlyRaised;
    }

    public IReadOnlyList<RadarAlert> EvaluateLine(TranscriptLine line)
    {
        if (line == null || string.IsNullOrWhiteSpace(line.Src)) return [];
        var text = line.Src.Trim();
        if (text.Length < 4 || !CueSignalRegex.IsMatch(text)) return [];

        ScopeFact[] snapshot;
        string? group;
        lock (gate)
        {
            if (scopeFacts.Count == 0 || activeGroupId == null) return [];
            if (!string.IsNullOrEmpty(line.Id) && !evaluatedLineIds.Add(line.Id)) return [];
            snapshot = scopeFacts.ToArray();
            group = activeGroupId;
        }

        var curTokens = ExtractTopicTokens(text);
        var curNumbers = ExtractNumbers(text);
        var curDates = ExtractDates(text);
        var curPolarity = DetectPolarity(text);
        if (curNumbers.Count == 0 && curDates.Count == 0 && curPolarity == 0 && !CoachReview.IsCommitment(text))
            return [];

        var raised = new List<RadarAlert>();
        foreach (var fact in snapshot)
        {
            if (!SharesTopic(curTokens, fact.TopicTokens, curNumbers.Count > 0 && fact.Numbers.Count > 0, curDates.Count > 0 && fact.Dates.Count > 0))
                continue;

            var reason = DetectConflictReason(text, curNumbers, curDates, curPolarity, fact);
            if (reason == null) continue;

            var alertKey = $"{line.Id ?? text}|{fact.PriorId}|{fact.Quote}";
            var alert = new RadarAlert(
                Id: Guid.NewGuid().ToString("N")[..12],
                CurrentQuote: text,
                CurrentAt: line.T,
                PriorSessionId: fact.PriorSessionId,
                PriorSessionTitle: fact.PriorSessionTitle,
                PriorAt: fact.PriorAt,
                PriorQuote: fact.Quote,
                ConflictReason: reason)
            {
                LineId = line.Id,
                PriorGroupId = group,
            };

            bool added = false;
            lock (gate)
            {
                if (emittedAlertKeys.Add(alertKey))
                {
                    if (alerts.Count >= MaxAlerts) alerts.RemoveAt(0);
                    alerts.Add(alert);
                    added = true;
                }
            }
            if (added) raised.Add(alert);
        }

        if (raised.Count > 0)
        {
            foreach (var alert in raised) AlertRaised?.Invoke(alert);
            AlertsChanged?.Invoke();
        }
        return raised;
    }

    private static void AddSessionFacts(Session s, string groupId, List<ScopeFact> output)
    {
        var title = s.DisplayTitle;
        for (var i = 0; i < s.Lines.Count; i++)
        {
            var line = s.Lines[i];
            if (string.IsNullOrWhiteSpace(line.Src)) continue;
            var fact = BuildFact($"line:{s.Id}:{line.Id}", s.Id, title, groupId, line.T, line.Src);
            if (fact != null) output.Add(fact);
        }

        if (s.Notes is { IsEmpty: false } n)
        {
            foreach (var part in n.Parts())
            {
                foreach (var item in part.Items)
                {
                    if (string.IsNullOrWhiteSpace(item.Text)) continue;
                    var fact = BuildFact($"note:{s.Id}:{part.Key}:{item.Text}", s.Id, title, groupId, item.T, item.Text);
                    if (fact != null) output.Add(fact);
                }
            }
        }
    }

    private static ScopeFact? BuildFact(
        string priorId,
        string priorSessionId,
        string priorSessionTitle,
        string groupId,
        double? priorAt,
        string quote)
    {
        var clean = (quote ?? "").Trim();
        if (clean.Length < 4 || !CueSignalRegex.IsMatch(clean)) return null;

        var numbers = ExtractNumbers(clean);
        var dates = ExtractDates(clean);
        var polarity = DetectPolarity(clean);
        if (numbers.Count == 0 && dates.Count == 0 && polarity == 0 && !CoachReview.IsCommitment(clean))
            return null;

        var tokens = ExtractTopicTokens(clean);
        if (tokens.Count == 0) return null;

        return new ScopeFact(priorId, priorSessionId, priorSessionTitle, groupId, priorAt, clean, tokens, numbers, dates, polarity);
    }

    private static string? DetectConflictReason(
        string curText,
        List<NumericSignal> curNumbers,
        List<string> curDates,
        int curPolarity,
        ScopeFact fact)
    {
        // 1. Numeric / budget / metric contradiction in the same unit family
        if (curNumbers.Count > 0 && fact.Numbers.Count > 0)
        {
            foreach (var cn in curNumbers)
            {
                foreach (var pn in fact.Numbers)
                {
                    if (!UnitFamiliesCompatible(cn.UnitFamily, pn.UnitFamily)) continue;
                    if (Math.Abs(cn.Value - pn.Value) > Math.Max(0.01, Math.Abs(pn.Value) * 0.001))
                        return L.F("数值/预算口径冲突：此前为「{0}」，本场提到「{1}」", pn.Raw, cn.Raw);
                }
            }
        }

        // 2. Date / deadline / milestone contradiction
        if (curDates.Count > 0 && fact.Dates.Count > 0)
        {
            foreach (var cd in curDates)
            {
                if (fact.Dates.All(pd => !string.Equals(pd, cd, StringComparison.OrdinalIgnoreCase)))
                {
                    return L.F("日期/排期口径冲突：此前为「{0}」，本场提到「{1}」", fact.Dates[0], cd);
                }
            }
        }

        // 3. Constraint / commitment polarity contradiction
        if (curPolarity != 0 && fact.Polarity != 0 && curPolarity != fact.Polarity)
        {
            if (curText.Length > 0 && fact.Quote.Length > 0)
                return L.T("约束/承诺口径冲突：与已授权历史约定存在反向表述");
        }

        return null;
    }

    private static bool SharesTopic(HashSet<string> cur, HashSet<string> prior, bool bothHaveNumbers, bool bothHaveDates)
    {
        var overlap = 0;
        var hasMetricOverlap = false;
        foreach (var tok in cur)
        {
            if (!prior.Contains(tok)) continue;
            overlap++;
            if (MetricTopicTokens.Contains(tok)) hasMetricOverlap = true;
        }
        if (hasMetricOverlap && overlap >= 1) return true;
        if ((bothHaveNumbers || bothHaveDates) && overlap >= 2) return true;
        return overlap >= 3;
    }

    private static HashSet<string> ExtractTopicTokens(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tok in HybridSearchEngine.TokenizeUnique(text))
        {
            if (tok.Length < 2 || StopTokens.Contains(tok)) continue;
            if (tok.All(char.IsDigit)) continue;
            set.Add(tok);
        }
        return set;
    }

    private static List<NumericSignal> ExtractNumbers(string text)
    {
        var list = new List<NumericSignal>();
        foreach (Match m in NumericRegex.Matches(text))
        {
            var rawNum = m.Groups["num"].Value.Replace(",", "");
            if (!double.TryParse(rawNum, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
                continue;
            var cur = m.Groups["cur"].Value;
            var unit = m.Groups["unit"].Value.ToLowerInvariant();
            if (string.IsNullOrEmpty(cur) && string.IsNullOrEmpty(unit))
                continue;

            var multiplier = unit switch
            {
                "万" or "w" => 10_000.0,
                "千" or "k" => 1_000.0,
                "百万" or "m" => 1_000_000.0,
                _ => 1.0,
            };
            var family = (!string.IsNullOrEmpty(cur) || unit is "万" or "w" or "千" or "k" or "百万" or "m" or "元" or "美元" or "usd" or "rmb")
                ? "amount"
                : unit is "%" or "％" ? "percent"
                : unit is "ms" or "s" or "秒" or "小时" or "h" ? "duration"
                : unit is "天" or "日" or "周" or "月" or "个月" or "年" ? "calendar_span"
                : "count";

            var scaled = family == "duration" && unit == "ms" ? num / 1000.0
                : family == "duration" && unit is "小时" or "h" ? num * 3600.0
                : family == "calendar_span" && unit == "周" ? num * 7.0
                : family == "calendar_span" && unit is "月" or "个月" ? num * 30.0
                : family == "calendar_span" && unit == "年" ? num * 365.0
                : num * multiplier;

            list.Add(new NumericSignal(scaled, m.Value.Trim(), family));
        }
        return list;
    }

    private static bool UnitFamiliesCompatible(string a, string b) =>
        string.Equals(a, b, StringComparison.Ordinal);

    private static List<string> ExtractDates(string text)
    {
        var list = new List<string>();
        foreach (Match m in IsoDateRegex.Matches(text))
            list.Add(m.Value.Trim());
        foreach (Match m in CjkDateRegex.Matches(text))
            list.Add(m.Value.Trim());
        return list;
    }

    private static int DetectPolarity(string text)
    {
        var neg = NegativePolarityRegex.IsMatch(text);
        var pos = PositivePolarityRegex.IsMatch(text);
        if (neg && !pos) return -1;
        if (pos && !neg) return 1;
        if (neg && pos)
        {
            // Check which occurs more strongly (offline/cannot usually overrides generic "must")
            return text.Contains("不能", StringComparison.Ordinal) ||
                   text.Contains("禁止", StringComparison.Ordinal) ||
                   text.Contains("不支持", StringComparison.Ordinal) ||
                   text.Contains("离线", StringComparison.Ordinal) ||
                   text.Contains("cannot", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("offline", StringComparison.OrdinalIgnoreCase)
                ? -1
                : 0;
        }
        return 0;
    }
}

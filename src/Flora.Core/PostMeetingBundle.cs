using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;
using Flora.Localization;

namespace Flora;

public sealed record PostMeetingTodoItem(
    string Id,
    string Text,
    string? Owner,
    string? Due,
    double? At,
    string EvidenceKey,
    string? QuoteLineId = null,
    bool AlreadyConfirmed = false);

public sealed record PostMeetingTermItem(
    string Id,
    string Name,
    string Note,
    IReadOnlyList<string> Heard);

public sealed record PostMeetingMemoryItem(
    string Id,
    MemoryKind Kind,
    string Text,
    string Source,
    double? At);

public sealed record PostMeetingCloseoutBundle(
    string SessionId,
    string SessionTitle,
    string? GroupId,
    string? GroupName,
    IReadOnlyList<PostMeetingTodoItem> Todos,
    IReadOnlyList<PostMeetingTermItem> Terms,
    IReadOnlyList<PostMeetingMemoryItem> Memories,
    bool CanAuthorizeMcp,
    bool AlreadyAuthorizedMcp,
    string IdeMcpPrompt)
{
    public bool HasActionableItems =>
        Todos.Any(t => !t.AlreadyConfirmed)
        || Terms.Count > 0
        || Memories.Count > 0
        || (CanAuthorizeMcp && !AlreadyAuthorizedMcp);
}

public sealed record PostMeetingConfirmSelection(
    IReadOnlySet<string> SelectedTodoIds,
    IReadOnlySet<string> SelectedTermIds,
    IReadOnlySet<string> SelectedMemoryIds,
    bool AuthorizeMcp,
    string? TargetGroupId = null);

public sealed record PostMeetingConfirmResult(
    int AddedTodos,
    int AddedTerms,
    int AddedMemories,
    bool AuthorizedMcp,
    string? TargetGroupId);

/// Builds a strictly local, fail-closed post-meeting closeout proposal and commits selected items
/// to TodoCenter (ResearchBook), Glossary, ProjectMemory, and meeting-access.json ONLY upon explicit confirmation.
public static class PostMeetingBundle
{
    private static readonly Regex ConstraintSignal = new(
        @"不能|不可|禁止|必须|务必|限制|约束|离线|本地|预算|截止|上限|底线|must|cannot|can't|forbid|constraint|limit|offline|budget|deadline",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    public static PostMeetingCloseoutBundle Build(
        SessionStore store,
        Session session,
        Glossary glossary,
        ProjectMemory? projectMemory = null,
        MeetingAccess? meetingAccess = null,
        ResearchBook? researchBook = null,
        IReadOnlySet<string>? dismissedTerms = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(glossary);

        var groupId = store.GroupOf(session.Id);
        var groupName = groupId != null
            ? store.Groups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.Ordinal))?.Name
            : null;

        var existingActionKeys = ReadExistingActionSourceKeys(researchBook);
        var todos = ExtractTodos(session, existingActionKeys);
        var terms = ExtractTerms(session, glossary, dismissedTerms ?? FrozenSet<string>.Empty);
        var memories = ExtractMemories(session, groupId, projectMemory);

        var canAuthMcp = session.EndedAt.HasValue && MeetingAccess.Valid(session.Id);
        var alreadyAuthMcp = false;
        if (canAuthMcp && meetingAccess != null)
        {
            try
            {
                alreadyAuthMcp = meetingAccess.Allowed().Contains(session.Id, StringComparer.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                alreadyAuthMcp = false;
            }
        }

        var prompt = BuildIdeMcpPrompt(session.Id, session.DisplayTitle, groupName);
        return new PostMeetingCloseoutBundle(
            session.Id,
            session.DisplayTitle,
            groupId,
            groupName,
            todos,
            terms,
            memories,
            canAuthMcp,
            alreadyAuthMcp,
            prompt);
    }

    public static PostMeetingConfirmResult Confirm(
        PostMeetingCloseoutBundle bundle,
        PostMeetingConfirmSelection selection,
        SessionStore store,
        Glossary glossary,
        ProjectMemory? projectMemory = null,
        MeetingAccess? meetingAccess = null,
        ResearchBook? researchBook = null)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(glossary);

        var addedTodos = CommitTodos(bundle, selection.SelectedTodoIds, researchBook);
        var addedTerms = CommitTerms(bundle, selection.SelectedTermIds, glossary);

        var effectiveGroupId = !string.IsNullOrWhiteSpace(selection.TargetGroupId)
            ? selection.TargetGroupId.Trim()
            : bundle.GroupId;
        var addedMemories = CommitMemories(bundle, selection.SelectedMemoryIds, effectiveGroupId, store, projectMemory);
        var authorizedMcp = CommitMcpAuthorization(bundle, selection.AuthorizeMcp, meetingAccess);

        return new PostMeetingConfirmResult(addedTodos, addedTerms, addedMemories, authorizedMcp, effectiveGroupId);
    }

    public static string BuildIdeMcpPrompt(string sessionId, string sessionTitle, string? groupName = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"请通过 EchoNote Meeting MCP 只读工具读取本场会议「{sessionTitle}」（meetingId: `{sessionId}`）的工程上下文，然后按需求推进开发与自测：");
        sb.AppendLine($"1. 调用 `get_dev_spec(meetingId: \"{sessionId}\")` 获取本场开发规格、需求范围、验收条件与待确认项。");
        if (!string.IsNullOrWhiteSpace(groupName))
            sb.AppendLine($"2. 调用 `get_action_items(group: \"{groupName}\", status: \"open\")` 与 `get_decision_diff(topic: \"核心变更\", group: \"{groupName}\")` 核对项目最新口径与历史修订。");
        else
            sb.AppendLine("2. 调用 `get_action_items(status: \"open\")` 核对当前待办与负责人。");
        sb.AppendLine("3. 在修改代码前列出受影响模块与验证计划，严格遵循会议已确认约束。");
        return sb.ToString().TrimEnd();
    }

    private static HashSet<string> ReadExistingActionSourceKeys(ResearchBook? researchBook)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (researchBook == null) return keys;
        try
        {
            var data = researchBook.Read();
            foreach (var action in data.Actions)
            {
                foreach (var src in action.Sources)
                    if (!string.IsNullOrWhiteSpace(src)) keys.Add(src);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Ignore unreadable research store during proposal generation.
        }
        return keys;
    }

    private static List<PostMeetingTodoItem> ExtractTodos(Session session, HashSet<string> existingActionKeys)
    {
        var list = new List<PostMeetingTodoItem>();
        var seenText = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var started = session.StartedAt.ToLocalTime();
        var maxSec = (DateTime.MaxValue - started).TotalSeconds;

        void TryAddNoteTodo(NoteItem item)
        {
            var clean = (item.Text ?? "").Trim();
            if (clean.Length == 0 || !seenText.Add(clean)) return;
            double? t = item.T is >= 0 and <= int.MaxValue && item.T < maxSec ? item.T : null;
            var key = Evidence.Hash(session.Id, EvidenceKind.Task, t <= 31536000 ? t : null, clean);
            list.Add(new PostMeetingTodoItem(
                Id: $"todo:{list.Count}:{key[..Math.Min(8, key.Length)]}",
                Text: clean,
                Owner: string.IsNullOrWhiteSpace(item.Owner) ? null : item.Owner.Trim(),
                Due: string.IsNullOrWhiteSpace(item.Due) ? null : item.Due.Trim(),
                At: t,
                EvidenceKey: key,
                AlreadyConfirmed: existingActionKeys.Contains(key)));
        }

        if (session.Notes != null)
        {
            if (session.Notes.Sections is { Count: > 0 } sections)
            {
                foreach (var sec in sections)
                    if (TodoCenter.IsTodoSection(sec))
                        foreach (var item in sec.Items) TryAddNoteTodo(item);
            }
            foreach (var item in session.Notes.Todos) TryAddNoteTodo(item);
        }

        // Supplement locally with explicit commitment lines when not already covered by extracted note todos
        for (var i = 0; i < session.Lines.Count && list.Count < 16; i++)
        {
            var line = session.Lines[i];
            var src = (line.Src ?? "").Trim();
            if (src.Length < 4 || !CoachReview.IsCommitment(src)) continue;
            if (!seenText.Add(src)) continue;
            double? t = line.T is >= 0 and <= int.MaxValue && line.T < maxSec ? line.T : null;
            var key = Evidence.Hash(session.Id, EvidenceKind.Quote, t <= 31536000 ? t : null, src);
            list.Add(new PostMeetingTodoItem(
                Id: $"quote:{line.Id}",
                Text: src.Length > 160 ? src[..159] + "…" : src,
                Owner: string.Equals(line.Speaker, "me", StringComparison.OrdinalIgnoreCase) ? L.T("我") : null,
                Due: null,
                At: t,
                EvidenceKey: key,
                QuoteLineId: line.Id,
                AlreadyConfirmed: existingActionKeys.Contains(key)));
        }

        return list;
    }

    private static List<PostMeetingTermItem> ExtractTerms(
        Session session,
        Glossary glossary,
        IReadOnlySet<string> dismissedTerms)
    {
        var candidates = GlossaryCandidates.Collect([session], glossary, dismissedTerms);
        var list = new List<PostMeetingTermItem>(candidates.Count);
        for (var i = 0; i < candidates.Count && list.Count < 16; i++)
        {
            var c = candidates[i];
            list.Add(new PostMeetingTermItem($"term:{i}:{c.Name}", c.Name, c.Note, c.Heard));
        }
        return list;
    }

    private static List<PostMeetingMemoryItem> ExtractMemories(
        Session session,
        string? groupId,
        ProjectMemory? projectMemory)
    {
        if (session.Notes is not { IsEmpty: false } notes)
            return [];

        var existingTexts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(groupId) && projectMemory != null)
        {
            try
            {
                foreach (var n in projectMemory.Read(groupId))
                    existingTexts.Add(n.Text.Trim());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Ignore read failure during proposal extraction.
            }
        }

        var list = new List<PostMeetingMemoryItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stamp = session.StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

        void Consider(string rawText, MemoryKind defaultKind, double? at)
        {
            if (list.Count >= 8) return;
            var clean = (rawText ?? "").Trim();
            if (clean.Length == 0) return;
            if (clean.Length > 400) clean = clean[..399] + "…";
            if (existingTexts.Contains(clean) || !seen.Add(clean)) return;

            var kind = ConstraintSignal.IsMatch(clean) ? MemoryKind.Constraint : defaultKind;
            var clock = at is >= 0 and <= 31536000 ? $" · {TranscriptExport.Clock(at.Value)}" : "";
            var source = $"{L.T("会后收口")}{clock} · {stamp} · {session.DisplayTitle}";
            if (source.Length > 180) source = source[..180];

            list.Add(new PostMeetingMemoryItem($"mem:{list.Count}", kind, clean, source, at));
        }

        if (notes.Sections is { Count: > 0 } sections)
        {
            foreach (var sec in sections)
            {
                if (TodoCenter.IsTodoSection(sec)) continue;
                var kind = string.Equals(sec.Key, "conclusions", StringComparison.OrdinalIgnoreCase)
                    ? MemoryKind.Decision
                    : MemoryKind.Requirement;
                if (string.Equals(sec.Key, "conclusions", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(sec.Style, "check", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var item in sec.Items) Consider(item.Text, kind, item.T);
                }
            }
        }
        foreach (var c in notes.Conclusions)
            Consider(c.Text, MemoryKind.Decision, c.T);

        return list;
    }

    private static int CommitTodos(
        PostMeetingCloseoutBundle bundle,
        IReadOnlySet<string> selectedTodoIds,
        ResearchBook? researchBook)
    {
        if (researchBook == null || selectedTodoIds.Count == 0) return 0;
        var existingKeys = ReadExistingActionSourceKeys(researchBook);
        var added = 0;
        foreach (var item in bundle.Todos)
        {
            if (!selectedTodoIds.Contains(item.Id)) continue;
            if (item.AlreadyConfirmed || existingKeys.Contains(item.EvidenceKey)) continue;
            try
            {
                researchBook.Confirm(
                    id: null,
                    title: item.Text,
                    owner: item.Owner ?? "",
                    due: item.Due ?? "",
                    state: ActionState.Open,
                    keys: [item.EvidenceKey],
                    now: DateTime.UtcNow,
                    quoteLineId: item.QuoteLineId);
                existingKeys.Add(item.EvidenceKey);
                added++;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
            {
                Log.Debug($"post-meeting: todo confirm skipped ({ex.GetType().Name})");
            }
        }
        return added;
    }

    private static int CommitTerms(
        PostMeetingCloseoutBundle bundle,
        IReadOnlySet<string> selectedTermIds,
        Glossary glossary)
    {
        if (selectedTermIds.Count == 0) return 0;
        var added = 0;
        foreach (var term in bundle.Terms)
        {
            if (!selectedTermIds.Contains(term.Id)) continue;
            glossary.Learn(term.Name, term.Heard, term.Note);
            added++;
        }
        return added;
    }

    private static int CommitMemories(
        PostMeetingCloseoutBundle bundle,
        IReadOnlySet<string> selectedMemoryIds,
        string? groupId,
        SessionStore store,
        ProjectMemory? projectMemory)
    {
        if (projectMemory == null || selectedMemoryIds.Count == 0 || string.IsNullOrWhiteSpace(groupId))
            return 0;
        if (!store.Groups.Any(g => string.Equals(g.Id, groupId, StringComparison.Ordinal)))
            return 0;

        var added = 0;
        foreach (var mem in bundle.Memories)
        {
            if (!selectedMemoryIds.Contains(mem.Id)) continue;
            try
            {
                projectMemory.Save(groupId, mem.Kind, mem.Text, mem.Source, customer: "");
                added++;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or InvalidDataException)
            {
                Log.Debug($"post-meeting: memory save skipped ({ex.GetType().Name})");
            }
        }
        return added;
    }

    private static bool CommitMcpAuthorization(
        PostMeetingCloseoutBundle bundle,
        bool authorizeMcp,
        MeetingAccess? meetingAccess)
    {
        if (!authorizeMcp || !bundle.CanAuthorizeMcp || meetingAccess == null)
            return false;
        try
        {
            var current = meetingAccess.Allowed().ToHashSet(StringComparer.Ordinal);
            if (current.Contains(bundle.SessionId)) return false;
            current.Add(bundle.SessionId);
            meetingAccess.Save(current);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            Log.Debug($"post-meeting: mcp authorize failed ({ex.GetType().Name})");
            return false;
        }
    }
}

using System.Windows;
using Flora.App.ViewModels;
using Flora.Localization;

namespace Flora.App;

public partial class MainWindow
{
    private void Records_Click(object sender, RoutedEventArgs e) => ShowLibrary();
    private void Actions_Click(object sender, RoutedEventArgs e) { followupReturnToLive = false; OpenActionsTab(ActionsTodosSubTab.Todos); }
    private void Knowledge_Click(object sender, RoutedEventArgs e) { followupReturnToLive = false; OpenKnowledgeTab(KnowledgeReviewSubTab.ProjectMemory); }
    private void Sources_Click(object sender, RoutedEventArgs e) { followupReturnToLive = false; OpenSourcesTab(SourcesImportSubTab.Inbox); }
    private void CommandPalette_Click(object sender, RoutedEventArgs e) => CommandPalette.Open();

    internal void OpenActionsTab(ActionsTodosSubTab tab)
    {
        SwitchWorkspace(WorkspaceKind.Actions);
        ActionsWorkspace.SelectTab(tab);
    }

    internal void OpenFollowupPromises(string? quoteSeed = null)
    {
        followupReturnToLive = RecordsWorkspace.IsLiveVisible;
        SwitchWorkspace(WorkspaceKind.Actions);
        ActionsWorkspace.SelectTab(ActionsTodosSubTab.Followup, activeId: ActiveId, groupId: ActiveId is { } id ? GroupFor(id) : null, promiseQuote: quoteSeed);
    }

    internal void OpenConfirmedActionsFor(Evidence entry)
    {
        SwitchWorkspace(WorkspaceKind.Actions);
        ActionsWorkspace.OpenConfirmedActionsFor(entry);
    }

    internal void OpenKnowledgeTab(KnowledgeReviewSubTab tab)
    {
        SwitchWorkspace(WorkspaceKind.Knowledge);
        KnowledgeWorkspace.SelectTab(tab);
    }

    internal void OpenProjectMemoryForUpdate(ProjectNote prior, string proposedText, string proposedSource, string? difference)
    {
        SwitchWorkspace(WorkspaceKind.Knowledge);
        KnowledgeWorkspace.OpenMemoryForUpdate(prior, proposedText, proposedSource, difference);
    }

    internal void OpenProjectMemoryForDraft(string? groupId, MemoryKind kind, string text, string source, string? banner = null)
    {
        SwitchWorkspace(WorkspaceKind.Knowledge);
        KnowledgeWorkspace.OpenMemoryForDraft(groupId, kind, text, source, banner);
    }

    internal void OpenGlossary()
    {
        SwitchWorkspace(WorkspaceKind.Knowledge);
        KnowledgeWorkspace.SelectTab(KnowledgeReviewSubTab.Glossary);
    }

    internal void OpenTemplates(string? selectId = null)
    {
        SwitchWorkspace(WorkspaceKind.Knowledge);
        KnowledgeWorkspace.SelectTab(KnowledgeReviewSubTab.Templates, templateId: selectId);
    }

    internal void OpenSourcesTab(SourcesImportSubTab tab)
    {
        SwitchWorkspace(WorkspaceKind.Sources);
        SourcesWorkspace.SelectTab(tab);
    }

    internal void OpenInbox() => OpenSourcesTab(SourcesImportSubTab.Inbox);
    internal void OpenWeChat() => OpenSourcesTab(SourcesImportSubTab.WeChatSource);
    internal void ShowExportToast(string message, string? folderTargetPath = null) => RecordsWorkspace.ShowExportToast(message, folderTargetPath);

    private void ExecutePaletteCommand(string actionId)
    {
        switch (actionId)
        {
            case "toggle-listen": TriggerListenFromWorkspace(); break;
            case "copy-md": ShowLibrary(); RecordsWorkspace.CopyMarkdownToClipboard(); break;
            case "new-group": if (PromptCreateGroup() is { } g) { expandedGroups[ProjectKey(g.Id)] = true; RefreshList(); } break;
            case "workspace-records": ShowLibrary(); break;
            case "workspace-actions": OpenActionsTab(ActionsTodosSubTab.Todos); break;
            case "workspace-knowledge": OpenKnowledgeTab(KnowledgeReviewSubTab.ProjectMemory); break;
            case "workspace-sources": OpenSourcesTab(SourcesImportSubTab.Inbox); break;
            case "toggle-theme": Theme_Click(this, new RoutedEventArgs()); break;
        }
    }

    private void ShowDetail(string id) { selected = id; ShowLibrary(); RecordsWorkspace.ShowDetail(id); }
    private void LeaveMeeting() { selected = null; RecordsWorkspace.LeaveMeeting(); }
    private void LeaveChat() => RecordsWorkspace.LeaveChat();
    internal bool OpenAt(string id, double seconds, string? exactText = null, string? lineId = null) { ShowLibrary(); return RecordsWorkspace.OpenAt(id, seconds, exactText, lineId); }
    internal string? ReplayStoppedHighlight(string id, CoachEntry entry) { ShowLibrary(); return RecordsWorkspace.ReplayStoppedHighlight(id, entry); }
    internal bool OpenSavedHighlight(SavedHighlight highlight) => ReplayStoppedHighlight(highlight.Meeting, highlight.Entry) == null;
    internal void SelectSessionFromPalette(string id) { if (IsChat(id)) TrySelectThread(id); else OpenSearchMeeting(id, ""); }
    internal void FocusSidebarSearch() { if (sidebarCollapsed) ToggleSidebar(); SearchBox.Focus(); SearchBox.SelectAll(); }
    internal void TriggerListenFromWorkspace() => Listen_Click(this, new RoutedEventArgs());
    internal async Task ResumeSessionAsync(string sessionId) { if (!model.IsListening) await ((App)Application.Current).ResumeMeeting(sessionId); }

    internal bool TrySelectThread(string conversationId)
    {
        if (!threads.TryGetValue(conversationId, out _)) return false;
        ShowLibrary();
        ResetConversationFilters();
        if (!MatchesArchiveScope(conversationId)) AllScope.IsChecked = true;
        SearchBox.Clear();
        RefreshList(conversationId);
        foreach (var g in treeGroups.Where(g => g.Children.Any(c => c.Id == conversationId))) g.IsExpanded = true;
        return chatId == conversationId;
    }

    internal static string DisplayTitle(Session session) =>
        (!string.IsNullOrWhiteSpace(session.Title) && (!session.Title.StartsWith("会议 ") || string.IsNullOrWhiteSpace(session.Notes?.Title)))
            ? session.DisplayTitle : session.Notes?.Title ?? session.DisplayTitle;

    internal static string Minutes(Session s) => Minutes((s.EndedAt?.ToUniversalTime() ?? DateTime.UtcNow) - s.StartedAt.ToUniversalTime());

    internal static string Minutes(TimeSpan duration)
    {
        var m = Math.Max(0, (int)Math.Round(duration.TotalMinutes));
        return m < 60 ? L.F("{0} 分钟", m) : L.F("{0} 小时 {1} 分", m / 60, m % 60);
    }

    internal static string NotesCacheKey(MeetingNotes? notes)
    {
        if (notes == null || notes.IsEmpty) return "";
        ulong h = 14695981039346656037UL;
        void Add(long v) { unchecked { h ^= (ulong)v; h *= 1099511628211UL; } }
        void AddStr(string? value) { if (string.IsNullOrEmpty(value)) { Add(0); return; } Add(value.Length); foreach (var ch in value) Add(ch); }
        void AddItems(List<NoteItem>? list)
        {
            if (list == null) { Add(-1); return; }
            Add(list.Count);
            foreach (var item in list) { AddStr(item.Text); AddStr(item.Owner); AddStr(item.Due); Add(item.Done == true ? 1 : 0); Add(item.T.HasValue ? (long)Math.Round(item.T.Value * 1000) : long.MinValue); }
        }
        AddStr(notes.Title); AddStr(notes.Summary); AddItems(notes.Conclusions); AddItems(notes.Todos);
        if (notes.Topics != null) { Add(notes.Topics.Count); foreach (var t in notes.Topics) { AddStr(t.Title); foreach (var p in t.Points) AddStr(p); } }
        if (notes.Sections != null) { Add(notes.Sections.Count); foreach (var sec in notes.Sections) { AddStr(sec.Key); AddStr(sec.Title); AddItems(sec.Items); } }
        if (notes.Terms != null) { Add(notes.Terms.Count); foreach (var g in notes.Terms) { AddStr(g.Name); AddStr(g.Note); } }
        return h.ToString("X");
    }

    internal SessionGroup? PromptCreateGroup(string? meetingId = null)
    {
        SessionGroup? created = null;
        var ok = Dialog.Prompt(this, L.T("新建分组"), L.T("给一组同项目、同客户或同主题的会议建一个分组："), "", confirmText: L.T("创建"),
            validate: text =>
            {
                try { created = model.Store.CreateGroup(text); if (meetingId != null) model.Store.MoveToGroup(meetingId, created.Id); return null; }
                catch (ArgumentException ex) { return ex.Message; }
                catch { return L.T("无法保存分组，请检查数据目录权限。"); }
            });
        return ok != null ? created : null;
    }

    internal bool PromptRenameGroup(SessionGroup group) =>
        Dialog.Prompt(this, L.T("重命名分组"), L.T("输入新的分组名称："), group.Name, confirmText: L.T("保存"),
            validate: text =>
            {
                try { model.Store.RenameGroup(group.Id, text); return null; }
                catch (ArgumentException ex) { return ex.Message; }
                catch { return L.T("无法保存分组，请检查数据目录权限。"); }
            }) != null;
}

using Flora.Localization;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Flora.App;

public partial class MainWindow
{
    private int archiveScope;
    private readonly Dictionary<string, bool> expandedGroups = [];
    private List<SessionGroupNode> treeGroups = [];
    private string treeQuery = "";
    private int treeScope;
    private bool mergeMode;
    private readonly HashSet<string> mergeCheckedIds = new(StringComparer.Ordinal);

    private void SyncRowCheckState(IEnumerable<SessionRow> rows)
    {
        var live = model.Store.LiveId;
        foreach (var row in rows)
        {
            var canCheck = mergeMode && !IsChat(row.Id) && row.Id != live;
            row.CheckVisibility = canCheck ? Visibility.Visible : Visibility.Collapsed;
            row.IsChecked = canCheck && mergeCheckedIds.Contains(row.Id);
        }
        UpdateMergeBar();
    }

    private void UpdateMergeBar()
    {
        if (MergeBar == null) return;
        // Drop any checked ids that were deleted or became live.
        mergeCheckedIds.RemoveWhere(id => id == model.Store.LiveId || model.Store.Get(id) == null);
        MergeBar.Visibility = mergeMode ? Visibility.Visible : Visibility.Collapsed;
        UiText.Set(MergeCountText, "Text", () => L.F("已选 {0} 场", mergeCheckedIds.Count));
        MergeConfirmBtn.IsEnabled = mergeCheckedIds.Count >= 2;
        if (MergeModeBtn != null)
            MergeModeBtn.Foreground = mergeMode ? Theme.Primary : Theme.Grey;
    }

    private void SetMergeMode(bool enabled, string? precheckId = null)
    {
        mergeMode = enabled;
        mergeCheckedIds.Clear();
        if (enabled && !string.IsNullOrEmpty(precheckId) && precheckId != model.Store.LiveId)
            mergeCheckedIds.Add(precheckId);
        SyncRowCheckState(treeGroups.SelectMany(g => g.Children));
    }

    private void MergeMode_Click(object sender, RoutedEventArgs e) => SetMergeMode(!mergeMode);

    private void CancelMergeMode_Click(object sender, RoutedEventArgs e) => SetMergeMode(false);

    private void RowCheck_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb || cb.DataContext is not SessionRow row) return;
        if (cb.IsChecked == true && !IsChat(row.Id) && row.Id != model.Store.LiveId)
            mergeCheckedIds.Add(row.Id);
        else
            mergeCheckedIds.Remove(row.Id);
        UpdateMergeBar();
        e.Handled = true;
    }

    private void MergeSelected_Click(object sender, RoutedEventArgs e) => ExecuteMergeChecked();

    private void ExecuteMergeChecked()
    {
        var ids = mergeCheckedIds.Where(id => id != model.Store.LiveId && model.Store.Get(id) != null).ToList();
        if (ids.Count < 2) return;
        try
        {
            var preview = model.Store.ComputeMergePreview(ids);
            var choice = MergeSessionsWindow.Ask(this, preview, hasAiKey: model.Ai.HasKey);
            if (choice == null) return;
            var merged = model.Store.MergeSessions(ids, choice.Title);
            todoBadgeDirty = true;
            SetMergeMode(false);
            OpenSearchMeeting(merged.Id, "");
            if (choice.GenerateNotes && model.Ai.HasKey && merged.Lines.Count > 0)
            {
                RecordsWorkspace.TriggerGenerateNotes(merged.Id);
                model.Say(L.F("已合并 {0} 场会议，正在生成完整 AI 纪要…", ids.Count));
            }
            else
            {
                ShowDetail(merged.Id);
                RecordsWorkspace.ScrollNotesToTop();
                model.Say(L.F("已合并 {0} 场会议，可点击「生成纪要」整理完整纪要", ids.Count));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            RecordsWorkspace.ShowLibraryError(L.T("合并失败，请检查所选会议状态后重试。"));
        }
    }

    // Tree keys are local to the sidebar. Source defaults never become projects or sync metadata.
    private const string MeetingBucket = "source:meeting", ChatBucket = "source:wechat";
    private static string ProjectKey(string id) => "project:" + id;
    private static string DefaultTitleFor(string id) => IsChat(id) ? L.T("微信聊天") : L.T("录音与会议");

    private List<SessionGroupNode> ConversationGroups(IReadOnlyList<SessionRow> rows)
    {
        var projects = model.Store.Groups;
        var known = projects.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var children = new Dictionary<string, List<SessionRow>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            bool chat = IsChat(row.Id);
            var project = chat ? Mark(row.Id).Group : model.Store.GroupOf(row.Id);
            var key = project != null && known.Contains(project) ? ProjectKey(project)
                : chat ? ChatBucket : MeetingBucket;
            if (!children.TryGetValue(key, out var list)) children[key] = list = [];
            list.Add(row);
        }
        var nodes = new List<SessionGroupNode>();
        if (OriginFilter.SelectedIndex != 2)
            nodes.Add(new(MeetingBucket, L.T("录音与会议"), children.GetValueOrDefault(MeetingBucket) ?? []) { IsSource = true });
        if (OriginFilter.SelectedIndex != 1)
            nodes.Add(new(ChatBucket, L.T("微信聊天"), children.GetValueOrDefault(ChatBucket) ?? []) { IsSource = true });
        foreach (var project in projects)
        {
            var key = ProjectKey(project.Id);
            nodes.Add(new(key, project.Name, children.GetValueOrDefault(key) ?? [])
                { ExportFolder = model.Store.GroupExportFolder(project.Id) });
        }
        return nodes;
    }

    private void RefreshMeetingTree(IReadOnlyList<SessionRow> rows, string query)
    {
        var next = ConversationGroups(rows);
        bool changedSearch = query != treeQuery || archiveScope != treeScope;
        if (changedSearch || !UpdateMeetingTree(next))
        {
            // An empty result during a search must not collapse a source when the search clears.
            if (treeQuery.Length == 0)
                foreach (var group in treeGroups) expandedGroups[group.Id] = group.IsExpanded;
            foreach (var node in next)
                node.IsExpanded = query.Length > 0
                    ? node.Count > 0 : expandedGroups.GetValueOrDefault(node.Id, true);
            treeGroups = next;
            treeQuery = query;
            treeScope = archiveScope;
            SessionList.ItemsSource = treeGroups;
        }
        SyncRowCheckState(treeGroups.SelectMany(g => g.Children));
    }

    // Keep the current scroll position and selection while titles and counts change.
    private bool UpdateMeetingTree(IReadOnlyList<SessionGroupNode> next)
    {
        if (next.Count != treeGroups.Count) return false;
        for (int i = 0; i < next.Count; i++)
        {
            var before = treeGroups[i];
            var after = next[i];
            if (before.Id != after.Id || before.Title != after.Title || before.Count != after.Count ||
                before.ExportFolder != after.ExportFolder) return false;
            for (int j = 0; j < after.Count; j++)
                if (before.Children[j].Id != after.Children[j].Id ||
                    before.Children[j].Archived != after.Children[j].Archived) return false;
        }
        for (int i = 0; i < next.Count; i++)
            for (int j = 0; j < next[i].Count; j++)
            {
                treeGroups[i].Children[j].Title = next[i].Children[j].Title;
                treeGroups[i].Children[j].Meta = next[i].Children[j].Meta;
            }
        return true;
    }

    private bool MatchesArchiveScope(string id)
    {
        var archived = Archived(id);
        return archiveScope == 1 || (archiveScope == 2 ? archived : !archived);
    }

    private bool InLibraryScope(Session session) => MatchesArchiveScope(session.Id);

    internal string LibraryMeta(string id, bool includeArchive = true)
    {
        var groupId = model.Store.GroupOf(id);
        var group = model.Store.Groups.FirstOrDefault(g => g.Id == groupId);
        return (group == null ? "" : " · " + group.Name) + (includeArchive && model.Store.IsArchived(id) ? " · " + L.T("已归档") : "");
    }

    internal bool MatchesLibraryScopeAndQuery(Session session, string query) =>
        InLibraryScope(session) && (SessionSearch.Matches(session, query) || DisplayTitle(session).Contains(query, StringComparison.OrdinalIgnoreCase));

    internal IReadOnlyList<string> VisibleIds() =>
        treeGroups.SelectMany(g => g.Children).Select(r => r.Id).ToList();

    internal void RefreshList(string? selectId = null)
    {
        if (refreshingList || libraryClosed) return;
        refreshingList = true;
        try
        {
            listShown = DateTime.UtcNow;
            listPending = false;
            listTimer.Stop();
            if (liveOnlyPending && !treeDirty)
            {
                liveOnlyPending = false;
                if (model.LiveSessionId is { } liveId && model.Store.GetSummary(liveId) is { } liveSummary
                    && RecordsWorkspace.TryHandleLiveFastUpdate(liveId, liveSummary, selected ?? ""))
                {
                    if (todoBadgeDirty) UpdateTodoBadge();
                    return;
                }
            }
            liveOnlyPending = false;
            var query = SearchBox.Text.Trim();
            if (query.Length > 0 && !HasCachedAsyncSearch(query))
            {
                if (todoBadgeDirty) UpdateTodoBadge();
                if (selectId == null) StartAsyncConversationSearch(query);
                else StartAsyncConversationSearchWithSelect(query, selectId);
                return;
            }
            var rows = ConversationRows(query);
            RefreshMeetingTree(rows, query);
            treeDirty = false;
            lastSessionCount = model.Store.All.Count;
            UpdateTodoBadge();

            var targetId = selectId ?? ActiveId;
            SessionRow? targetRow = null;
            foreach (var group in treeGroups)
            {
                foreach (var row in group.Children)
                {
                    var hit = targetId != null && row.Id == targetId && targetRow == null;
                    row.IsSelected = hit;
                    if (hit) targetRow = row;
                }
            }
            if (targetRow == null && rows.Count > 0)
            {
                var first = rows[0];
                first.IsSelected = true;
                targetRow = first;
            }
            if (targetRow == null)
            {
                RenderLibraryEmpty(query);
                RenderActions();
                return;
            }
            if (selectId != null || targetRow.Id != ActiveId)
                ShowRow(targetRow.Id);
            else if (selected != null && model.Store.GetSummary(selected) is { } selSummary)
            {
                if (RecordsWorkspace.DidSelectedChange(selected, selSummary, out var notesChanged) || notesChanged)
                    ShowDetail(selected);
                else
                    RenderActions();
            }
            else if (chatId != null)
                ShowRow(chatId);
        }
        finally { refreshingList = false; }
    }

    private void Session_Selected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (refreshingList || e.NewValue is not SessionRow row) return;
        ShowRow(row.Id);
    }

    private void RenderLibraryEmpty(string query)
    {
        var isWeChatOnly = OriginFilter.SelectedIndex == 2;
        var showWelcomeCta = model.Store.All.Count == 0
            && string.IsNullOrWhiteSpace(query)
            && !isWeChatOnly
            && FavoriteOnly.IsChecked != true
            && archiveScope != 2
            && (OriginFilter.SelectedIndex == 1 || threads.Count == 0);
        RecordsWorkspace.ShowEmptyLibrary(showWelcomeCta, isWeChatOnly, linkedFolder == null);
    }

    private void LibraryScope_Checked(object sender, RoutedEventArgs e)
    {
        if (SessionList == null || sender is not RadioButton { Tag: string value }) return;
        if (activeWorkspace != WorkspaceKind.Records) ShowLibrary();
        archiveScope = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
        searchTimer.Stop();
        RefreshList();
    }

    private void RefreshSelectedDetails()
    {
        if (selected == null) return;
        if (!RecordsWorkspace.IsDetailVisible)
        {
            if (!IsChat(selected)) detailDirty = true;
            return;
        }
        var session = model.Store.Get(selected);
        var query = SearchBox.Text.Trim();
        if (session != null && MatchesLibraryScopeAndQuery(session, query))
            ShowDetail(session.Id);
        else RefreshList();
    }

    private void LibraryAction(Action action)
    {
        try
        {
            action();
            RecordsWorkspace.ShowLibraryError(null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            RecordsWorkspace.ShowLibraryError(e is IOException or UnauthorizedAccessException
                ? L.T("保存失败，请检查数据目录的写入权限后重试。") : L.T("会议或分组已变更，请重新选择。"));
        }
    }

    private void NewGroup_Click(object sender, RoutedEventArgs e) => OpenNewGroup(null);

    private void OpenNewGroup(string? meetingId)
    {
        if (PromptCreateGroup(meetingId) is not { } created) return;
        expandedGroups[ProjectKey(created.Id)] = true;
        RefreshList();
    }

    private void TreeMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { TemplatedParent: TreeViewItem item }) return;
        OpenTreeMenu(item, (FrameworkElement)sender);
        e.Handled = true;
    }

    private void TreeMenu_Opening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not TreeViewItem item) return;
        e.Handled = true;
        OpenTreeMenu(item, item);
    }

    private void OpenTreeMenu(TreeViewItem item, FrameworkElement target)
    {
        if (item.ContextMenu is not { } menu) return;
        menu.Items.Clear();
        if (item.DataContext is SessionRow row)
        {
            if (IsChat(row.Id))
            {
                if (!threads.ContainsKey(row.Id)) return;
                row.IsSelected = true;
                ShowRow(row.Id);
                RecordsWorkspace.PopulateChatMenu(menu, ToggleFavoriteActive, BeginEditTags, ToggleArchiveActive, OpenMoveGroupMenu, target);
                menu.PlacementTarget = target;
                menu.IsOpen = true;
                return;
            }
            if (model.Store.Get(row.Id) is not { } session) return;
            row.IsSelected = true;
            ShowDetail(row.Id);
            PopulateMeetingMenu(menu, session);
        }
        else if (item.DataContext is SessionGroupNode { IsSource: false } group) PopulateGroupMenu(menu, group);
        else return;
        menu.PlacementTarget = target;
        menu.IsOpen = true;
    }

    internal bool GroupInUse(string id)
    {
        // The linked directory can be offline or belong to another account.
        try
        {
            return model.Store.GroupHasMeetings(id) || shelf.Read().Values.Any(mark => mark.Group == id)
                || new ResearchBook(Paths.Roaming).Read().ChatProjects.ContainsValue(id);
        }
        catch { return true; }
    }

    private void PopulateGroupMenu(ContextMenu menu, SessionGroupNode node)
    {
        var group = model.Store.Groups.FirstOrDefault(g => ProjectKey(g.Id) == node.Id);
        var rename = UiText.Bind(new MenuItem { IsEnabled = group != null }, ("Header", () => L.T("重命名分组")));
        rename.Click += (_, _) =>
        {
            menu.IsOpen = false;
            if (group != null && PromptRenameGroup(group)) RefreshList();
        };
        menu.Items.Add(rename);
        if (group != null) AddGroupExportActions(menu, group);
        var occupied = group != null && GroupInUse(group.Id);
        var delete = UiText.Bind(new MenuItem { IsEnabled = group != null && !occupied },
            ("Header", () => L.T("删除分组")), ("ToolTip", () => occupied ? L.T("请先移出分组里的对话（含归档）。") : L.T("删除分组")));
        System.Windows.Controls.ToolTipService.SetShowOnDisabled(delete, true);
        delete.Click += (_, _) =>
        {
            menu.IsOpen = false;
            if (group == null) return;
            if (Dialog.Confirm(this, L.T("删除分组"), L.F("删除分组「{0}」？", group.Name), L.T("删除"), danger: true))
                LibraryAction(() =>
                {
                    if (GroupInUse(group.Id)) { ShowNotice("请先移出分组里的对话（含归档）。"); return; }
                    model.Store.DeleteGroup(group.Id);
                });
        };
        menu.Items.Add(delete);
    }

    private void PopulateMeetingMenu(ContextMenu menu, Session session)
    {
        var id = session.Id;
        var isLive = id == model.Store.LiveId;
        if (!isLive)
        {
            if (mergeMode && mergeCheckedIds.Count >= 2 && mergeCheckedIds.Contains(id))
            {
                var count = mergeCheckedIds.Count;
                var mergeNow = UiText.Bind(new MenuItem { FontWeight = FontWeights.SemiBold, Foreground = Theme.Primary },
                    ("Header", () => L.F("合并已选的 {0} 场会议…", count)));
                mergeNow.Click += (_, _) => { menu.IsOpen = false; ExecuteMergeChecked(); };
                menu.Items.Add(mergeNow);
            }
            else
            {
                var startMerge = UiText.Bind(new MenuItem(), ("Header", () => L.T("选择并合并会议…")));
                startMerge.Click += (_, _) =>
                {
                    menu.IsOpen = false;
                    if (!mergeMode) SetMergeMode(true, precheckId: id);
                    else
                    {
                        mergeCheckedIds.Add(id);
                        SyncRowCheckState(treeGroups.SelectMany(g => g.Children));
                    }
                };
                menu.Items.Add(startMerge);
            }
            if (!model.IsListening)
            {
                var resumeItem = UiText.Bind(new MenuItem(), ("Header", () => L.T("继续此会议")));
                resumeItem.Click += (_, _) => { menu.IsOpen = false; _ = ResumeSessionAsync(id); };
                menu.Items.Add(resumeItem);
            }
            menu.Items.Add(new Separator());
        }
        var currentGroup = model.Store.GroupOf(id);
        var move = UiText.Bind(new MenuItem(), ("Header", () => L.T("移动到分组")));
        void AddGroup(string? groupId, string label)
        {
            var item = new MenuItem { Header = new TextBlock { Text = label, MaxWidth = 230, TextTrimming = TextTrimming.CharacterEllipsis },
                ToolTip = label, IsCheckable = true,
                IsChecked = currentGroup == groupId, MaxWidth = 300 };
            item.Click += (_, _) => MoveConversation(id, groupId);
            move.Items.Add(item);
        }
        var create = UiText.Bind(new MenuItem(), ("Header", () => "＋ " + L.T("新建分组")));
        create.Click += (_, _) => { menu.IsOpen = false; OpenNewGroup(id); };
        move.Items.Add(create);
        move.Items.Add(new Separator());
        AddGroup(null, DefaultTitleFor(id));
        foreach (var group in model.Store.Groups) AddGroup(group.Id, group.Name);
        menu.Items.Add(move);
        menu.Items.Add(new Separator());
        var archived = Archived(id);
        var archive = UiText.Bind(new MenuItem { IsEnabled = id != model.Store.LiveId },
            ("Header", () => archived ? L.T("恢复") : L.T("归档")));
        archive.Click += (_, _) => LibraryAction(() =>
        {
            model.Store.SetArchived(id, !archived);
            todoBadgeDirty = true;
            treeDirty = true;
            RefreshTodoBadge();
        });
        menu.Items.Add(archive);
        menu.Items.Add(new Separator());
        var delete = UiText.Bind(new MenuItem { IsEnabled = id != model.Store.LiveId,
            Foreground = Theme.Danger },
            ("Header", () => L.T("删除")));
        delete.Click += (_, _) => { menu.IsOpen = false; DeleteSession(id); };
        menu.Items.Add(delete);
    }

    private void DeleteSession(string id)
    {
        if (id == model.Store.LiveId || model.Store.Get(id) is not { } session) return;
        if (!Dialog.Confirm(this, L.F("删除「{0}」？", session.DisplayTitle), L.T("逐字稿和纪要会一起删掉，删除后无法恢复。"), L.T("删除"), danger: true)) return;
        LibraryAction(() =>
        {
            model.Store.Delete(id);
            todoBadgeDirty = true;
            treeDirty = true;
            if (selected == id) LeaveMeeting();
            RefreshList();
        });
    }
}

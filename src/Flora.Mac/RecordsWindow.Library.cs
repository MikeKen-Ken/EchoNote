using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Flora.Localization;

namespace Flora.Mac;

/// The sidebar: groups, the archive, merging (the Windows app's MainWindow.Library and .GroupExport).
public partial class RecordsWindow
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
            var canCheck = mergeMode && row.Id != live;
            row.CheckVisible = canCheck;
            row.IsChecked = canCheck && mergeCheckedIds.Contains(row.Id);
        }
        UpdateMergeBar();
    }

    private void UpdateMergeBar()
    {
        // Drop any checked ids that were deleted or became live.
        mergeCheckedIds.RemoveWhere(id => id == model.Store.LiveId || model.Store.Get(id) == null);
        MergeBar.IsVisible = mergeMode;
        var count = mergeCheckedIds.Count;
        UiText.Set(MergeCountText, TextBlock.TextProperty, () => L.F("已选 {0} 场", count));
        MergeConfirmBtn.IsEnabled = count >= 2;
        MergeModeBtn.Foreground = mergeMode ? Palette.Primary : Palette.Grey;
    }

    private void SetMergeMode(bool enabled, string? precheckId = null)
    {
        mergeMode = enabled;
        mergeCheckedIds.Clear();
        if (enabled && !string.IsNullOrEmpty(precheckId) && precheckId != model.Store.LiveId) mergeCheckedIds.Add(precheckId);
        SyncRowCheckState(treeGroups.SelectMany(g => g.Children));
    }

    private void MergeMode_Click(object? sender, RoutedEventArgs e) => SetMergeMode(!mergeMode);

    private void CancelMergeMode_Click(object? sender, RoutedEventArgs e) => SetMergeMode(false);

    private void RowCheck_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: SessionRow row } cb) return;
        if (cb.IsChecked == true && row.Id != model.Store.LiveId) mergeCheckedIds.Add(row.Id);
        else mergeCheckedIds.Remove(row.Id);
        UpdateMergeBar();
        e.Handled = true;
    }

    private void MergeSelected_Click(object? sender, RoutedEventArgs e) => _ = MergeChecked();

    private async Task MergeChecked()
    {
        var ids = mergeCheckedIds.Where(id => id != model.Store.LiveId && model.Store.Get(id) != null).ToList();
        if (ids.Count < 2) return;
        try
        {
            var preview = model.Store.ComputeMergePreview(ids);
            if (await MergeSessionsWindow.Ask(this, preview, model.Ai.HasKey) is not { } choice) return;
            var merged = model.Store.MergeSessions(ids, choice.Title);
            SetMergeMode(false);
            selected = merged.Id;
            RefreshList();
            if (choice.GenerateNotes && model.Ai.HasKey && merged.Lines.Count > 0)
            {
                StartGenerateNotes(merged.Id);
                model.Say(L.F("已合并 {0} 场会议，正在生成完整 AI 纪要…", ids.Count));
            }
            else
            {
                ShowDetail(merged.Id, keepTab: false);
                ShowTab(true);
                model.Say(L.F("已合并 {0} 场会议，可点击「生成纪要」整理完整纪要", ids.Count));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            UiText.Set(LibraryError, TextBlock.TextProperty, () => L.T("合并失败，请检查所选会议状态后重试。"));
            LibraryError.IsVisible = true;
        }
    }

    private List<SessionGroup> AllGroups()
    {
        var groups = new List<SessionGroup> { new("", L.T("未分组")) };
        groups.AddRange(model.Store.Groups);
        return groups;
    }

    private void BuildMeetingTree(IReadOnlyList<SessionRow> rows, string query)
    {
        foreach (var group in treeGroups) expandedGroups[group.Id] = group.IsExpanded;
        var byGroup = rows.GroupBy(r => model.Store.GroupOf(r.Id) ?? "").ToDictionary(g => g.Key, g => g.ToList());
        treeGroups = AllGroups().Select(group =>
        {
            var children = byGroup.GetValueOrDefault(group.Id) ?? [];
            return new SessionGroupNode(group.Id, group.Name, children)
            {
                ExportFolder = model.Store.GroupExportFolder(group.Id),
                IsExpanded = query.Length > 0 && (query != treeQuery || archiveScope != treeScope)
                    ? children.Count > 0 : expandedGroups.GetValueOrDefault(group.Id, true),
            };
        }).ToList();
        treeQuery = query;
        treeScope = archiveScope;
        SessionList.ItemsSource = treeGroups;
        SyncRowCheckState(treeGroups.SelectMany(g => g.Children));
    }

    /// The same groups holding the same meetings in the same order, under the same search: the rows on
    /// show take the new titles and counts, and true. Otherwise false, for a new tree.
    private bool UpdateMeetingTree(IReadOnlyList<SessionRow> rows, string query)
    {
        if (query != treeQuery || archiveScope != treeScope) return false;
        var byGroup = rows.GroupBy(r => model.Store.GroupOf(r.Id) ?? "").ToDictionary(g => g.Key, g => g.ToList());
        var groups = AllGroups();
        if (groups.Count != treeGroups.Count) return false;
        for (var i = 0; i < groups.Count; i++)
        {
            var node = treeGroups[i];
            var children = byGroup.GetValueOrDefault(groups[i].Id) ?? [];
            if (node.Id != groups[i].Id || node.Title != groups[i].Name || node.Children.Count != children.Count
                || node.ExportFolder != model.Store.GroupExportFolder(node.Id)) return false;
            for (var j = 0; j < children.Count; j++)
                if (node.Children[j].Id != children[j].Id || node.Children[j].Archived != children[j].Archived) return false;
        }
        for (var i = 0; i < groups.Count; i++)
        {
            var children = byGroup.GetValueOrDefault(groups[i].Id) ?? [];
            for (var j = 0; j < children.Count; j++)
            {
                treeGroups[i].Children[j].Title = children[j].Title;
                treeGroups[i].Children[j].Meta = children[j].Meta;
            }
        }
        SyncRowCheckState(treeGroups.SelectMany(g => g.Children));
        return true;
    }

    private bool InLibraryScope(Session session)
    {
        var archived = model.Store.IsArchived(session.Id);
        return archiveScope == 1 || (archiveScope == 2 ? archived : !archived);
    }

    private string LibraryMeta(string id)
    {
        var groupId = model.Store.GroupOf(id);
        var group = model.Store.Groups.FirstOrDefault(g => g.Id == groupId);
        return (group == null ? "" : " · " + group.Name) + (model.Store.IsArchived(id) ? " · " + L.T("已归档") : "");
    }

    private void RenderLibraryEmpty(string query)
    {
        UiText.Set(EmptyTitle, TextBlock.TextProperty, () => query.Length > 0 ? L.T("没有匹配的会议")
            : archiveScope == 2 ? L.T("暂无已归档会议") : L.T("还没有会议记录"));
        UiText.Set(EmptyHint, TextBlock.TextProperty, () => query.Length > 0 || archiveScope != 0
            ? L.T("试试其他关键词，或调整分组与归档范围。")
            : L.T("点左上角「开始收听」，或点菜单栏里的拾声图标。会议里听到的内容会整理在这里。"));
    }

    private void LibraryScope_Checked(object? sender, RoutedEventArgs e)
    {
        if (SessionList == null || sender is not RadioButton { IsChecked: true, Tag: string value }) return;
        archiveScope = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
        searchTimer.Stop();
        RefreshList();
    }

    private void RefreshSelectedDetails()
    {
        if (selected == null) return;
        var session = model.Store.Get(selected);
        var query = (SearchBox.Text ?? "").Trim();
        if (session != null && InLibraryScope(session) && (SessionSearch.Matches(session, query)
            || DisplayTitle(session).Contains(query, StringComparison.OrdinalIgnoreCase)))
            ShowDetail(session.Id, keepTab: true);
        else RefreshList();
    }

    private void LibraryAction(Action action)
    {
        try
        {
            action();
            LibraryError.IsVisible = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            UiText.Set(LibraryError, TextBlock.TextProperty, () => e is IOException or UnauthorizedAccessException
                ? L.T("保存失败，请检查数据目录的写入权限后重试。") : L.T("会议或分组已变更，请重新选择。"));
            LibraryError.IsVisible = true;
        }
    }

    private void NewGroup_Click(object? sender, RoutedEventArgs e) => _ = OpenNewGroup(null);

    private async Task OpenNewGroup(string? meetingId)
    {
        if (await GroupNameWindow.Ask(this, model.Store, meetingId) is not { } created) return;
        if (meetingId == null) expandedGroups[created.Id] = true;
        RefreshList();
    }

    // MARK: The ⋯ menu and right-click

    private void TreeMenu_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.FindAncestorOfType<TreeViewItem>() is not { } item) return;
        e.Handled = true;
        OpenTreeMenu(item.DataContext, button);
    }

    private void Tree_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if ((e.Source as Avalonia.Visual)?.FindAncestorOfType<TreeViewItem>(includeSelf: true) is not { } item) return;
        e.Handled = true;
        OpenTreeMenu(item.DataContext, item);
    }

    private void OpenTreeMenu(object? node, Control target)
    {
        var menu = new ContextMenu();
        if (node is SessionRow row)
        {
            if (model.Store.Get(row.Id) is not { } session) return;
            row.IsSelected = true;
            ShowDetail(row.Id, keepTab: false);
            MeetingMenu(menu, session);
        }
        else if (node is SessionGroupNode group) GroupMenu(menu, group);
        else return;
        menu.Open(target);
    }

    private static MenuItem Item(string header, Action click, bool enabled = true)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled };
        item.Click += (_, _) => click();
        return item;
    }

    private void GroupMenu(ContextMenu menu, SessionGroupNode node)
    {
        var group = model.Store.Groups.FirstOrDefault(g => g.Id == node.Id);
        menu.Items.Add(Item(L.T("重命名分组"), () => { if (group != null) _ = GroupNameWindow.Ask(this, model.Store, editGroup: group); }, group != null));
        if (group != null)
        {
            var folder = model.Store.GroupExportFolder(group.Id);
            menu.Items.Add(Item(L.T("绑定导出文件夹…"), () => _ = BindExportFolder(group, folder)));
            menu.Items.Add(Item(L.T("取消绑定"), () => LibraryAction(() => model.Store.SetGroupExportFolder(group.Id, null)), folder != null));
        }
        var occupied = group != null && model.Store.GroupHasMeetings(group.Id);
        var delete = Item(L.T("删除分组"), async () =>
        {
            if (group != null && await Dialog.Confirm(this, L.T("删除分组"), L.F("删除分组「{0}」？", group.Name), L.T("删除"), danger: true))
                LibraryAction(() => model.Store.DeleteGroup(group.Id));
        }, group != null && !occupied);
        if (occupied) ToolTip.SetTip(delete, L.T("请先移出或删除分组内的会议（含归档）。"));
        menu.Items.Add(delete);
    }

    private async Task BindExportFolder(SessionGroup group, string? current)
    {
        var options = new FolderPickerOpenOptions { Title = L.T("绑定导出文件夹…"), AllowMultiple = false };
        if (current != null && Directory.Exists(current)) options.SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(current);
        var picked = await StorageProvider.OpenFolderPickerAsync(options);
        if (picked.Count > 0 && picked[0].TryGetLocalPath() is { } path) LibraryAction(() => model.Store.SetGroupExportFolder(group.Id, path));
    }

    private void MeetingMenu(ContextMenu menu, Session session)
    {
        var id = session.Id;
        var isLive = id == model.Store.LiveId;
        if (!isLive)
        {
            if (mergeMode && mergeCheckedIds.Count >= 2 && mergeCheckedIds.Contains(id))
            {
                var merge = Item(L.F("合并已选的 {0} 场会议…", mergeCheckedIds.Count), () => _ = MergeChecked());
                merge.FontWeight = FontWeight.SemiBold;
                merge.Foreground = Palette.Primary;
                menu.Items.Add(merge);
            }
            else
            {
                menu.Items.Add(Item(L.T("选择并合并会议…"), () =>
                {
                    if (!mergeMode) SetMergeMode(true, precheckId: id);
                    else
                    {
                        mergeCheckedIds.Add(id);
                        SyncRowCheckState(treeGroups.SelectMany(g => g.Children));
                    }
                }));
            }
            if (!model.IsListening) menu.Items.Add(Item(L.T("继续此会议"), () => _ = ResumeSessionAsync(id)));
            menu.Items.Add(new Separator());
        }
        var currentGroup = model.Store.GroupOf(id);
        var move = new MenuItem { Header = L.T("移动到分组") };
        move.Items.Add(Item("＋ " + L.T("新建分组"), () => _ = OpenNewGroup(id)));
        move.Items.Add(new Separator());
        void AddGroup(string? groupId, string label)
        {
            var item = new MenuItem
            {
                Header = new TextBlock { Text = label, MaxWidth = 230, TextTrimming = TextTrimming.CharacterEllipsis },
                ToggleType = MenuItemToggleType.CheckBox, IsChecked = currentGroup == groupId,
            };
            ToolTip.SetTip(item, label);
            item.Click += (_, _) => LibraryAction(() => model.Store.MoveToGroup(id, groupId));
            move.Items.Add(item);
        }
        AddGroup(null, L.T("未分组"));
        foreach (var group in model.Store.Groups) AddGroup(group.Id, group.Name);
        menu.Items.Add(move);
        menu.Items.Add(new Separator());
        var archived = model.Store.IsArchived(id);
        menu.Items.Add(Item(archived ? L.T("恢复") : L.T("归档"), () => LibraryAction(() => model.Store.SetArchived(id, !archived)), !isLive));
        menu.Items.Add(new Separator());
        var delete = Item(L.T("删除"), () => DeleteSession(id), !isLive);
        delete.Foreground = Palette.Danger;
        menu.Items.Add(delete);
    }
}

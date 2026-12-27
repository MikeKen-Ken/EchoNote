using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Flora.Localization;

namespace Flora.App.Workspaces.Settings;

/// Meeting MCP & Project Memory read-only authorization panel (moved from ResearchWindow Tab 3 into Settings Category 5).
public partial class SettingsMcpPanel : UserControl
{
    public sealed class Permission : INotifyPropertyChanged
    {
        private bool granted;
        public required string Id { get; init; }
        public required string Name { get; init; }
        public string? GroupId { get; init; }
        public bool Granted
        {
            get => granted;
            set
            {
                if (granted == value) return;
                granted = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Granted)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed record McpGroupOption(string? Id, string Name, bool IsAll, bool IsUngrouped);

    private readonly MeetingAccess access = new(Paths.Roaming);
    private readonly ProjectMemoryAccess memoryAccess = new(Paths.Roaming);
    private AppModel? model;
    private List<Permission> allMeetingPermissions = [];
    private List<Permission> allMemoryPermissions = [];
    private bool bindingMcpGroups;
    private bool permissionsLoaded;

    public SettingsMcpPanel() => InitializeComponent();

    public void Bind(AppModel appModel)
    {
        model = appModel;
        Command.Text = $"\"{Environment.ProcessPath}\" --meeting-mcp --data \"{Paths.Roaming}\"";
        LoadPermissions();
    }

    public void LoadPermissions()
    {
        if (model == null) return;
        try
        {
            var store = model.Store;
            var grants = access.Allowed().ToHashSet(StringComparer.Ordinal);
            var memoryGrants = memoryAccess.Allowed().ToHashSet(StringComparer.Ordinal);
            var (orgGroups, orgSessions) = store.ExportOrganizationSnapshot();
            var groupNames = orgGroups.ToDictionary(g => g.Id, g => g.Name, StringComparer.Ordinal);

            allMeetingPermissions = store.All
                .Where(s => s.EndedAt.HasValue && MeetingAccess.Valid(s.Id))
                .Select(s =>
                {
                    var gid = orgSessions.GetValueOrDefault(s.Id).GroupId;
                    var gName = gid != null && groupNames.TryGetValue(gid, out var gn) ? gn : null;
                    var display = gName != null ? $"{s.StartedAt.ToLocalTime():g}   [{gName}] {s.DisplayTitle}" : $"{s.StartedAt.ToLocalTime():g}   {s.DisplayTitle}";
                    return new Permission { Id = s.Id, Name = display, GroupId = gid, Granted = grants.Contains(s.Id) };
                })
                .ToList();

            var prev = McpGroupPicker.SelectedItem as McpGroupOption;
            var options = new List<McpGroupOption> { new(null, L.T("全部分组"), true, false) };
            foreach (var g in orgGroups) options.Add(new(g.Id, g.Name, false, false));
            if (allMeetingPermissions.Any(p => p.GroupId == null)) options.Add(new(null, L.T("未分组"), false, true));

            bindingMcpGroups = true;
            McpGroupPicker.ItemsSource = options;
            McpGroupPicker.SelectedItem = options.FirstOrDefault(o => prev != null && o.IsAll == prev.IsAll && o.IsUngrouped == prev.IsUngrouped && string.Equals(o.Id, prev.Id, StringComparison.Ordinal)) ?? options[0];
            bindingMcpGroups = false;
            ApplyMcpGroupFilter();

            var memItems = new List<Permission>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var g in orgGroups)
                if (ProjectMemoryAccess.Valid(g.Id) && seen.Add(g.Id))
                    memItems.Add(new Permission { Id = g.Id, Name = g.Name, GroupId = g.Id, Granted = memoryGrants.Contains(g.Id) });
            foreach (var extraId in memoryGrants)
                if (seen.Add(extraId))
                    memItems.Add(new Permission { Id = extraId, Name = L.F("已移除的分组 · {0}", extraId[..Math.Min(8, extraId.Length)]), GroupId = extraId, Granted = true });

            allMemoryPermissions = memItems;
            MemoryGroups.ItemsSource = allMemoryPermissions;
            MemoryGroupsEmpty.Visibility = allMemoryPermissions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            permissionsLoaded = true;
            SaveGrantBtn.IsEnabled = true;
        }
        catch
        {
            permissionsLoaded = false;
            SaveGrantBtn.IsEnabled = false;
            allMeetingPermissions = [];
            allMemoryPermissions = [];
            Meetings.ItemsSource = null;
            MemoryGroups.ItemsSource = null;
            CheckGroupBtn.IsEnabled = UncheckGroupBtn.IsEnabled = false;
            McpNoticeText.Text = L.T("无法读取本机记录，请刷新。");
        }
    }

    private void McpGroup_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!bindingMcpGroups && IsInitialized) ApplyMcpGroupFilter();
    }

    private void ApplyMcpGroupFilter()
    {
        var sel = McpGroupPicker.SelectedItem as McpGroupOption;
        var isAll = sel == null || sel.IsAll;
        var visible = isAll ? allMeetingPermissions
            : sel!.IsUngrouped ? allMeetingPermissions.Where(p => p.GroupId == null).ToList()
            : allMeetingPermissions.Where(p => string.Equals(p.GroupId, sel.Id, StringComparison.Ordinal)).ToList();
        Meetings.ItemsSource = visible;
        CheckGroupBtn.IsEnabled = UncheckGroupBtn.IsEnabled = visible.Count > 0;
        CheckGroupBtn.Content = L.T(isAll ? "全部勾选" : "勾选本组");
        UncheckGroupBtn.Content = L.T(isAll ? "全部取消" : "取消本组");
    }

    private void CheckMcpGroup_Click(object sender, RoutedEventArgs e) => SetCurrentGroupGranted(true);
    private void UncheckMcpGroup_Click(object sender, RoutedEventArgs e) => SetCurrentGroupGranted(false);

    private void SetCurrentGroupGranted(bool granted)
    {
        if (Meetings.ItemsSource is not IEnumerable<Permission> visible) return;
        foreach (var item in visible) item.Granted = granted;
        McpNoticeText.Text = L.T(granted ? "已勾选，请点「保存授权」生效。" : "已取消勾选，请点「保存授权」生效。");
    }

    private void CopyMcpConfig_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) { McpNoticeText.Text = L.T("无法获取当前程序路径。"); return; }
            Clipboard.SetDataObject(MeetingMcp.BuildClientConfigJson(exe, Paths.Roaming), true);
            McpNoticeText.Text = L.T("已复制 mcp.json 配置，可直接粘贴到客户端 MCP 设置。");
        }
        catch { McpNoticeText.Text = L.T("复制失败，请手动复制上方命令。"); }
    }

    private void Grant_Click(object sender, RoutedEventArgs e)
    {
        if (!permissionsLoaded) return;
        var ids = allMeetingPermissions.Where(m => m.Granted).Select(m => m.Id).ToArray();
        var memIds = allMemoryPermissions.Where(g => g.Granted).Select(g => g.Id).ToArray();
        if ((ids.Length > 0 || memIds.Length > 0) && !Dialog.Confirm(Window.GetWindow(this), L.T("保存授权"),
            L.F("允许 MCP 只读查询所选的 {0} 场会议和 {1} 个项目记忆分组（不含客户名、微信和个人备注）？", ids.Length, memIds.Length)))
            return;
        SavePermissions(ids, memIds);
    }

    private void Revoke_Click(object sender, RoutedEventArgs e) => SavePermissions([], []);

    internal void SavePermissions(string[] ids) => SavePermissions(ids, null);

    internal void SavePermissions(string[] ids, string[]? memoryGroupIds)
    {
        var saved = false;
        try
        {
            access.Save(ids);
            if (memoryGroupIds != null) memoryAccess.Save(memoryGroupIds);
            saved = true;
        }
        catch { McpNoticeText.Text = L.T("无法保存设置，请检查磁盘空间和权限。"); }
        finally
        {
            LoadPermissions();
            if (saved && permissionsLoaded) McpNoticeText.Text = L.T("已保存");
        }
    }
}

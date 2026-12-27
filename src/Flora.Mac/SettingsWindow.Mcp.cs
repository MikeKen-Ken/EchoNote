using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Flora.Localization;

namespace Flora.Mac;

/// Meeting MCP read-only authorization panel inside Integration & Sync Settings.
public sealed partial class SettingsWindow
{
    private sealed class McpPermissionRow : INotifyPropertyChanged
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

    private sealed record McpGroupChoice(string? Id, string Name, bool IsAll, bool IsUngrouped)
    {
        public override string ToString() => Name;
    }

    private readonly MeetingAccess mcpAccess = new(Paths.Roaming);
    private readonly ProjectMemoryAccess mcpMemoryAccess = new(Paths.Roaming);
    private List<McpPermissionRow> mcpMeetings = [];
    private List<McpPermissionRow> mcpMemories = [];
    private ComboBox? mcpGroupBox;
    private ItemsControl? mcpMeetingList, mcpMemoryList;
    private TextBlock? mcpMemoryEmpty, mcpFeedback;
    private Button? mcpCheckGroupBtn, mcpUncheckGroupBtn, mcpSaveBtn;
    private bool bindingMcp;

    private Control BuildMcpSection()
    {
        mcpGroupBox = new ComboBox { MinWidth = 180, MaxDropDownHeight = 320 };
        mcpGroupBox.SelectionChanged += (_, _) => { if (!bindingMcp && !loading) ApplyMcpFilter(); };

        mcpCheckGroupBtn = Btn(L.T("勾选本组"), null, () => SetCurrentMcpGroup(true));
        mcpUncheckGroupBtn = Btn(L.T("取消本组"), "ghost", () => SetCurrentMcpGroup(false));
        var copyBtn = Btn(L.T("复制 mcp.json"), "ghost", () => _ = CopyMcpConfigAsync());
        mcpSaveBtn = Btn(L.T("保存授权"), "primary", () => _ = SaveMcpPermissionsAsync());
        var revokeBtn = Btn(MacL10n.T("全部取消"), "ghost", () => _ = RevokeMcpPermissionsAsync());

        mcpMeetingList = new ItemsControl
        {
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<McpPermissionRow>((row, _) =>
            {
                var cb = new CheckBox { Content = row.Name, FontSize = 12.5, Margin = new Thickness(0, 2) };
                cb.Bind(CheckBox.IsCheckedProperty, new Avalonia.Data.Binding(nameof(McpPermissionRow.Granted)) { Source = row, Mode = Avalonia.Data.BindingMode.TwoWay });
                return cb;
            }),
        };

        mcpMemoryList = new ItemsControl
        {
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<McpPermissionRow>((row, _) =>
            {
                var cb = new CheckBox { Content = row.Name, FontSize = 12.5, Margin = new Thickness(0, 2) };
                cb.Bind(CheckBox.IsCheckedProperty, new Avalonia.Data.Binding(nameof(McpPermissionRow.Granted)) { Source = row, Mode = Avalonia.Data.BindingMode.TwoWay });
                return cb;
            }),
        };

        mcpMemoryEmpty = Helper(MacL10n.T("还没有项目分组"));
        mcpFeedback = new TextBlock { FontSize = 12, Foreground = Palette.Muted, TextWrapping = TextWrapping.Wrap, IsVisible = false };

        var toolbar = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Margin = new Thickness(0, 6, 0, 8) };
        toolbar.Children.Add(mcpGroupBox);
        toolbar.Children.Add(mcpCheckGroupBtn);
        toolbar.Children.Add(mcpUncheckGroupBtn);
        toolbar.Children.Add(copyBtn);

        var actions = new DockPanel { Margin = new Thickness(0, 10, 0, 0), LastChildFill = false };
        DockPanel.SetDock(mcpSaveBtn, Dock.Right);
        DockPanel.SetDock(revokeBtn, Dock.Left);
        actions.Children.Add(revokeBtn);
        actions.Children.Add(mcpSaveBtn);

        LoadMcpPermissions();

        return Panel(
            Overline(L.T("会议 MCP 授权")),
            Helper(MacL10n.T("允许客户端 MCP 只读查询已授权的会议与项目记忆（不含客户名、微信与个人随手记）。")),
            toolbar,
            new Border
            {
                Background = Palette.Ground, BorderBrush = Palette.Line, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8), MaxHeight = 190,
                Child = new ScrollViewer { Content = mcpMeetingList },
            },
            new TextBlock { Text = L.T("项目记忆"), FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = Palette.Muted, Margin = new Thickness(0, 10, 0, 4) },
            new Border
            {
                Background = Palette.Ground, BorderBrush = Palette.Line, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8), MaxHeight = 130,
                Child = new ScrollViewer { Content = new StackPanel { Children = { mcpMemoryList, mcpMemoryEmpty } } },
            },
            actions,
            mcpFeedback,
            Helper(MacL10n.T("可在本机其他 AI 编程工具中通过 MCP 只读检索已授权会议。")));
    }

    private void LoadMcpPermissions()
    {
        if (mcpGroupBox == null || mcpMeetingList == null || mcpMemoryList == null) return;
        try
        {
            var grants = mcpAccess.Allowed().ToHashSet(StringComparer.Ordinal);
            var memGrants = mcpMemoryAccess.Allowed().ToHashSet(StringComparer.Ordinal);
            var (orgGroups, orgSessions) = model.Store.ExportOrganizationSnapshot();
            var groupNames = orgGroups.ToDictionary(g => g.Id, g => g.Name, StringComparer.Ordinal);

            mcpMeetings = model.Store.All
                .Where(s => s.EndedAt.HasValue && MeetingAccess.Valid(s.Id))
                .Select(s =>
                {
                    var gid = orgSessions.GetValueOrDefault(s.Id).GroupId;
                    var gName = gid != null && groupNames.TryGetValue(gid, out var gn) ? gn : null;
                    var label = gName != null
                        ? $"{s.StartedAt.ToLocalTime():g}  [{gName}] {s.DisplayTitle}"
                        : $"{s.StartedAt.ToLocalTime():g}  {s.DisplayTitle}";
                    return new McpPermissionRow { Id = s.Id, Name = label, GroupId = gid, Granted = grants.Contains(s.Id) };
                })
                .ToList();

            var options = new List<McpGroupChoice> { new(null, L.T("全部分组"), IsAll: true, IsUngrouped: false) };
            foreach (var g in orgGroups)
                options.Add(new McpGroupChoice(g.Id, g.Name, IsAll: false, IsUngrouped: false));
            if (mcpMeetings.Any(p => p.GroupId == null))
                options.Add(new McpGroupChoice(null, L.T("未分组"), IsAll: false, IsUngrouped: true));

            bindingMcp = true;
            mcpGroupBox.ItemsSource = options;
            mcpGroupBox.SelectedIndex = 0;
            bindingMcp = false;
            ApplyMcpFilter();

            mcpMemories = orgGroups
                .Where(g => ProjectMemoryAccess.Valid(g.Id))
                .Select(g => new McpPermissionRow { Id = g.Id, Name = g.Name, GroupId = g.Id, Granted = memGrants.Contains(g.Id) })
                .ToList();
            mcpMemoryList.ItemsSource = mcpMemories;
            if (mcpMemoryEmpty != null) mcpMemoryEmpty.IsVisible = mcpMemories.Count == 0;
            if (mcpSaveBtn != null) mcpSaveBtn.IsEnabled = true;
        }
        catch
        {
            if (mcpSaveBtn != null) mcpSaveBtn.IsEnabled = false;
        }
    }

    private void ApplyMcpFilter()
    {
        if (mcpGroupBox == null || mcpMeetingList == null) return;
        var chosen = mcpGroupBox.SelectedItem as McpGroupChoice;
        var isAll = chosen == null || chosen.IsAll;
        var visible = isAll ? mcpMeetings
            : chosen!.IsUngrouped ? mcpMeetings.Where(m => m.GroupId == null).ToList()
            : mcpMeetings.Where(m => string.Equals(m.GroupId, chosen.Id, StringComparison.Ordinal)).ToList();
        mcpMeetingList.ItemsSource = visible;
        var has = visible.Count > 0;
        if (mcpCheckGroupBtn != null)
        {
            mcpCheckGroupBtn.IsEnabled = has;
            mcpCheckGroupBtn.Content = isAll ? MacL10n.T("全部勾选") : L.T("勾选本组");
        }
        if (mcpUncheckGroupBtn != null)
        {
            mcpUncheckGroupBtn.IsEnabled = has;
            mcpUncheckGroupBtn.Content = isAll ? MacL10n.T("全部取消") : L.T("取消本组");
        }
    }

    private void SetCurrentMcpGroup(bool granted)
    {
        if (mcpMeetingList?.ItemsSource is not IEnumerable<McpPermissionRow> rows) return;
        foreach (var r in rows) r.Granted = granted;
    }

    private async Task CopyMcpConfigAsync()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || Clipboard is not { } cb) return;
        var json = MeetingMcp.BuildClientConfigJson(exe, Paths.Roaming);
        await cb.SetTextAsync(json);
        ShowMcpFeedback(MacL10n.T("已复制 mcp.json 配置。"), Palette.OnAir);
    }

    private async Task SaveMcpPermissionsAsync()
    {
        var ids = mcpMeetings.Where(m => m.Granted).Select(m => m.Id).ToArray();
        var memIds = mcpMemories.Where(m => m.Granted).Select(m => m.Id).ToArray();
        if ((ids.Length > 0 || memIds.Length > 0) && !await Dialog.Confirm(this, L.T("保存授权"),
            L.F("允许 MCP 只读查询所选的 {0} 场会议和 {1} 个项目记忆分组（不含客户名、微信和个人备注）？", ids.Length, memIds.Length)))
            return;
        mcpAccess.Save(ids);
        mcpMemoryAccess.Save(memIds);
        ShowMcpFeedback(MacL10n.T("已保存 MCP 授权。"), Palette.OnAir);
    }

    private Task RevokeMcpPermissionsAsync()
    {
        mcpAccess.Save([]);
        mcpMemoryAccess.Save([]);
        LoadMcpPermissions();
        ShowMcpFeedback(MacL10n.T("已取消全部授权。"), Palette.Muted);
        return Task.CompletedTask;
    }

    private void ShowMcpFeedback(string msg, IBrush brush)
    {
        if (mcpFeedback == null) return;
        mcpFeedback.Text = msg;
        mcpFeedback.Foreground = brush;
        mcpFeedback.IsVisible = true;
    }
}

using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Flora.Localization;

namespace Flora.Mac;

/// Every meeting's to-dos in one list: tick them off, filter by owner and group, jump to the meeting,
/// export to a calendar file (.ics).
public sealed class TodoCenterWindow : Window
{
    private static IBrush WarnBack => Palette.WarnBg;
    private static IBrush WarnLine => Palette.WarnBorder;
    private static IBrush WarnInk => Palette.WarnText;
    private static IBrush DoneBack => Palette.FieldBg;

    private readonly MacAppModel model;
    private readonly Action<string> jump;
    private readonly TextBlock stats = new() { FontSize = 12, Foreground = Palette.Grey, Margin = new Thickness(0, 2, 0, 0) };
    private readonly Button exportAll;
    private readonly ComboBox ownerBox = new() { Width = 126, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly ComboBox groupBox = new() { Width = 126, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox searchBox;
    private readonly StackPanel listPanel = new() { Margin = new Thickness(20, 14, 20, 20) };
    private int status; // 0 pending, 1 all, 2 done
    private bool filling;
    private List<TodoEntry> shown = [];

    public TodoCenterWindow() : this(null!, _ => { }) { }

    public TodoCenterWindow(MacAppModel model, Action<string> jumpToSession)
    {
        this.model = model;
        jump = jumpToSession;
        UiText.Set(this, TitleProperty, () => L.T("待办中心"));
        Width = 760;
        Height = 680;
        MinWidth = 560;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Palette.Ground;
        Foreground = Palette.Ink;
        Icon = Icons.Window();
        var root = new DockPanel();
        var top = new DockPanel();
        exportAll = UiText.Bind(new Button { Padding = new Thickness(14, 7), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center },
            (ContentControl.ContentProperty, () => L.T("导出日历 (.ics)")));
        exportAll.Classes.Add("primary");
        exportAll.Click += (_, _) => _ = Export(shown, "EchoNote-Todos.ics");
        DockPanel.SetDock(exportAll, Dock.Right);
        top.Children.Add(exportAll);
        var badge = Badges.Soft("✓", 36, 17);
        badge.Margin = new Thickness(0, 0, 12, 0);
        DockPanel.SetDock(badge, Dock.Left);
        top.Children.Add(badge);
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(UiText.Bind(new TextBlock { FontSize = 16.5, FontWeight = FontWeight.SemiBold }, (TextBlock.TextProperty, () => L.T("全局待办中心"))));
        titles.Children.Add(stats);
        top.Children.Add(titles);

        var filters = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        var seg = new StackPanel { Orientation = Orientation.Horizontal };
        void Seg(string label, int mode)
        {
            var rb = UiText.Bind(new RadioButton { GroupName = "todoFilter", IsChecked = mode == 0, Padding = new Thickness(10, 4) }, (ContentControl.ContentProperty, () => L.T(label)));
            rb.Classes.Add("tab");
            rb.IsCheckedChanged += (_, _) => { if (rb.IsChecked == true) { status = mode; Render(); } };
            seg.Children.Add(rb);
        }
        Seg("待完成", 0);
        Seg("全部", 1);
        Seg("已完成", 2);
        var segBox = new Border { Background = Palette.SurfaceAlt, CornerRadius = new CornerRadius(8), Padding = new Thickness(2), Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center, Child = seg };
        DockPanel.SetDock(segBox, Dock.Left);
        filters.Children.Add(segBox);
        ownerBox.SelectionChanged += (_, _) => { if (!filling) Render(); };
        groupBox.SelectionChanged += (_, _) => { if (!filling) Render(); };
        DockPanel.SetDock(ownerBox, Dock.Left);
        DockPanel.SetDock(groupBox, Dock.Left);
        filters.Children.Add(ownerBox);
        filters.Children.Add(groupBox);
        searchBox = UiText.Bind(new TextBox { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center }, (TextBox.PlaceholderTextProperty, () => L.T("搜索待办或会议…")));
        searchBox.TextChanged += (_, _) => Render();
        filters.Children.Add(searchBox);
        var head = new StackPanel { Children = { top, filters } };
        var bar = Badges.Bar(head, top: true);
        bar.Padding = new Thickness(22, 16, 22, 14);
        root.Children.Add(bar);
        root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = listPanel });
        Content = root;
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        if (model == null) return;
        model.FollowCaptureSetting(this);
        model.Store.Changed += OnStoreChanged;
        Closed += (_, _) => model.Store.Changed -= OnStoreChanged;
        Rebuild();
    }

    private void OnStoreChanged() => Dispatcher.UIThread.Post(Rebuild);

    private sealed record Choice(string Tag, string Label)
    {
        public override string ToString() => Label;
    }

    private void Rebuild()
    {
        var all = TodoCenter.Collect(model.Store);
        var owner = (ownerBox.SelectedItem as Choice)?.Tag ?? "";
        var group = (groupBox.SelectedItem as Choice)?.Tag ?? "";
        filling = true;
        var owners = new List<Choice> { new("", L.T("全部负责人")) };
        owners.AddRange(all.Select(x => x.Owner).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.CurrentCultureIgnoreCase).OrderBy(x => x).Select(o => new Choice(o!, o!)));
        ownerBox.ItemsSource = owners;
        ownerBox.SelectedItem = owners.FirstOrDefault(c => c.Tag == owner) ?? owners[0];
        var groups = new List<Choice> { new("", L.T("全部分组")) };
        groups.AddRange(model.Store.Groups.Select(g => new Choice(g.Id, g.Name)));
        groupBox.ItemsSource = groups;
        groupBox.SelectedItem = groups.FirstOrDefault(c => c.Tag == group) ?? groups[0];
        filling = false;
        Render(all);
    }

    private void Render(List<TodoEntry>? preloaded = null)
    {
        if (model == null) return;
        var all = preloaded ?? TodoCenter.Collect(model.Store);
        stats.Text = L.F("共 {0} 项待办 · {1} 项待完成 · {2} 项已完成", all.Count, all.Count(x => !x.Done), all.Count(x => x.Done));
        var owner = (ownerBox.SelectedItem as Choice)?.Tag ?? "";
        var group = (groupBox.SelectedItem as Choice)?.Tag ?? "";
        var query = (searchBox.Text ?? "").Trim();
        shown = all.Where(t =>
            !(status == 0 && t.Done) && !(status == 2 && !t.Done)
            && (owner.Length == 0 || string.Equals(t.Owner, owner, StringComparison.CurrentCultureIgnoreCase))
            && (group.Length == 0 || string.Equals(t.GroupId, group, StringComparison.Ordinal))
            && (query.Length == 0 || t.Text.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || t.SessionTitle.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || t.Owner?.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true)).ToList();
        exportAll.IsEnabled = shown.Count > 0;
        listPanel.Children.Clear();
        if (shown.Count == 0)
        {
            listPanel.Children.Add(Badges.EmptyCard(all.Count == 0 ? L.T("暂无会议待办事项") : L.T("当前筛选条件下没有待办"),
                all.Count == 0 ? L.T("生成会议纪要后，AI 提炼的待办事项会自动汇总到这里。") : L.T("试试切换上方筛选条件或清空搜索关键词。")));
            return;
        }
        foreach (var item in shown) listPanel.Children.Add(Card(item));
    }

    private Border Card(TodoEntry item)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        var check = new CheckBox { IsChecked = item.Done, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 8, 0), Cursor = new Cursor(StandardCursorType.Hand) };
        check.Click += (_, _) => model.Store.ToggleTodoDone(item.SessionId, item.Text, item.Owner, item.Due);
        grid.Children.Add(check);
        var center = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        center.Children.Add(new SelectableTextBlock
        {
            Text = item.Text, FontSize = 13.5, FontWeight = item.Done ? FontWeight.Normal : FontWeight.Medium, Foreground = item.Done ? Palette.Grey2 : Palette.Ink,
            TextWrapping = TextWrapping.Wrap, TextDecorations = item.Done ? TextDecorations.Strikethrough : null, LineHeight = 20,
        });
        var meta = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        if (!string.IsNullOrWhiteSpace(item.Owner)) meta.Children.Add(Badges.Pill(item.Owner, Palette.PrimarySoft, Palette.Primary, null));
        if (!string.IsNullOrWhiteSpace(item.Due))
        {
            var urgent = !item.Done && item.DueDate.HasValue && item.DueDate.Value.Date <= DateTime.Today.AddDays(1);
            meta.Children.Add(Badges.Pill($"◷ {item.Due}", urgent ? WarnBack : Palette.Ground, urgent ? WarnInk : Palette.Grey, urgent ? WarnLine : Badges.Subtle));
        }
        if (!string.IsNullOrWhiteSpace(item.GroupName)) meta.Children.Add(Badges.Pill(item.GroupName, Palette.Ground, Palette.Grey, Badges.Subtle));
        var link = new TextBlock { Text = $"{item.SessionTitle} ↗", FontSize = 11.5, Foreground = Palette.Primary, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 2, 6, 2), Cursor = new Cursor(StandardCursorType.Hand) };
        ToolTip.SetTip(link, L.T("跳转到原会议查看详情"));
        link.PointerReleased += (_, _) => jump(item.SessionId);
        meta.Children.Add(link);
        center.Children.Add(meta);
        Grid.SetColumn(center, 1);
        grid.Children.Add(center);
        var ics = new Button { Content = ".ics", FontSize = 11.5, Padding = new Thickness(8, 3), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        ics.Classes.Add("ghost");
        ToolTip.SetTip(ics, L.T("将此待办导出为日历提醒 (.ics)"));
        ics.Click += (_, _) => _ = Export([item], $"EchoNote-Todo-{DateTime.Now:yyyyMMdd}.ics");
        Grid.SetColumn(ics, 2);
        grid.Children.Add(ics);
        var card = Badges.Card(grid, item.Done ? DoneBack : null);
        card.Padding = new Thickness(14, 11, 12, 11);
        return card;
    }

    private async Task Export(IReadOnlyList<TodoEntry> entries, string name)
    {
        if (entries.Count == 0) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = name, DefaultExtension = "ics",
            FileTypeChoices = [new FilePickerFileType(L.T("日历文件")) { Patterns = ["*.ics"] }],
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        try
        {
            await File.WriteAllTextAsync(path, TodoCenter.ExportIcs(entries, L.T("拾声会议待办")), new UTF8Encoding(false));
            model.Say(L.F("已导出 {0} 项待办到日历文件", entries.Count));
            MacWindows.Reveal(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"todo-ics: export failed ({ex.GetType().Name})");
            await Dialog.Tell(this, L.T("导出失败"), L.T("请检查文件是否正被占用，以及保存位置是否可写。"));
        }
    }
}

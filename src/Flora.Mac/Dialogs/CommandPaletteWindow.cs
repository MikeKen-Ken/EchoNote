using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Flora.Localization;

namespace Flora.Mac;

/// Global ⌘K command palette: unified search over meetings, settings categories, and quick actions.
public sealed class CommandPaletteWindow : CardWindow<bool>
{
    private sealed record PaletteItem(string Category, string Title, string Subtitle, Action Execute);

    private readonly MacAppModel model;
    private readonly RecordsWindow? records;
    private readonly LivePanel? livePanel;
    private readonly TextBox queryBox;
    private readonly ListBox resultsList;
    private readonly TextBlock emptyLabel;
    private readonly List<PaletteItem> allItems = [];
    private List<PaletteItem> filtered = [];

    public static void OpenPalette(Window? owner, MacAppModel model, RecordsWindow? records = null, LivePanel? livePanel = null)
    {
        var palette = new CommandPaletteWindow(model, records, livePanel);
        if (owner is { IsVisible: true } and not FloatingWindow) _ = palette.Ask(owner);
        else _ = palette.Ask(null);
    }

    private CommandPaletteWindow(MacAppModel model, RecordsWindow? records, LivePanel? livePanel)
    {
        this.model = model;
        this.records = records;
        this.livePanel = livePanel;
        model.FollowCaptureSetting(this);
        UiText.Set(this, TitleProperty, () => MacL10n.T("命令面板"));

        var body = new StackPanel { Width = 540 };
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var kbd = new Border
        {
            Background = Palette.SurfaceAlt, CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = "Esc", FontSize = 11, Foreground = Palette.Muted },
        };
        DockPanel.SetDock(kbd, Dock.Right);
        head.Children.Add(kbd);
        head.Children.Add(new TextBlock { Text = MacL10n.T("命令面板"), FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = Palette.Ink });
        body.Children.Add(head);

        queryBox = new TextBox
        {
            PlaceholderText = MacL10n.T("搜索会议、设置或快捷操作…"),
            FontSize = 13.5,
            Margin = new Thickness(0, 0, 0, 10),
        };
        queryBox.TextChanged += (_, _) => Filter();
        body.Children.Add(queryBox);

        resultsList = new ListBox
        {
            MaxHeight = 340,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<PaletteItem>((item, _) =>
            {
                var badge = new Border
                {
                    Background = Palette.PrimarySoft, CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 2),
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0),
                    Child = new TextBlock { Text = item.Category, FontSize = 10.5, FontWeight = FontWeight.SemiBold, Foreground = Palette.Primary },
                };
                DockPanel.SetDock(badge, Dock.Right);
                var textStack = new StackPanel();
                textStack.Children.Add(new TextBlock { Text = item.Title, FontSize = 13, FontWeight = FontWeight.Medium, Foreground = Palette.Ink, TextTrimming = TextTrimming.CharacterEllipsis });
                if (!string.IsNullOrWhiteSpace(item.Subtitle))
                    textStack.Children.Add(new TextBlock { Text = item.Subtitle, FontSize = 11.5, Foreground = Palette.Faint, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) });
                return new DockPanel { Margin = new Thickness(4, 3), Children = { badge, textStack } };
            }),
        };
        resultsList.DoubleTapped += (_, _) => RunSelected();
        body.Children.Add(resultsList);

        emptyLabel = new TextBlock
        {
            Text = MacL10n.T("未找到匹配结果"),
            FontSize = 12.5,
            Foreground = Palette.Faint,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 20, 0, 14),
            IsVisible = false,
        };
        body.Children.Add(emptyLabel);

        BuildItems();
        Filter();
        SetBody(body, 18);

        AddHandler(KeyDownEvent, OnPaletteKeyDown, RoutingStrategies.Tunnel);
        Opened += (_, _) =>
        {
            if (TryGetPlatformHandle() is { HandleDescriptor: "NSWindow" })
            {
                MacWindows.ActivateApp();
                Activate();
                Deactivated += (_, _) => { if (IsVisible) Finish(false); };
            }
            Dispatcher.UIThread.Post(() => queryBox.Focus(), DispatcherPriority.Loaded);
        };
    }

    private void OnPaletteKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && filtered.Count > 0)
        {
            e.Handled = true;
            resultsList.SelectedIndex = (resultsList.SelectedIndex + 1) % filtered.Count;
        }
        else if (e.Key == Key.Up && filtered.Count > 0)
        {
            e.Handled = true;
            resultsList.SelectedIndex = resultsList.SelectedIndex <= 0 ? filtered.Count - 1 : resultsList.SelectedIndex - 1;
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            RunSelected();
        }
    }

    private void BuildItems()
    {
        var act = MacL10n.T("快捷操作");
        allItems.Add(new(act, model.IsListening ? L.T("结束本场会议") : L.T("开始收听"), "", () => _ = App.Instance.ToggleListening()));
        allItems.Add(new(act, MacL10n.T("切换翻译字幕"), model.Settings.TranslationOn ? L.T("已开启") : MacL10n.T("暂未开启"), () => model.SetTranslation(!model.Settings.TranslationOn)));
        if (records != null)
        {
            allItems.Add(new(act, MacL10n.T("一键复制 Markdown 纪要"), "⌘⇧C", () => _ = records.CopyMarkdownSummaryAsync()));
            allItems.Add(new(act, MacL10n.T("切换侧边栏"), "⌘B", () => records.ToggleSidebar()));
        }
        if (livePanel != null && model.IsListening)
            allItems.Add(new(act, MacL10n.T("展开/收起 AI 参谋"), "⌘B", () => livePanel.ToggleCoachDrawer()));
        allItems.Add(new(act, MacL10n.T("打开待办中心"), "", App.Instance.OpenTodos));
        allItems.Add(new(act, MacL10n.T("打开词库"), "", App.Instance.OpenGlossary));
        allItems.Add(new(act, MacL10n.T("打开纪要模板"), "", () => App.Instance.OpenTemplates()));

        var setCat = L.T("设置");
        (int Tab, string Name)[] settingsTabs =
        [
            (SettingsWindow.SpeechGlossary, MacL10n.T("语音与词库")),
            (SettingsWindow.Subtitles, L.T("字幕与翻译")),
            (SettingsWindow.Meetings, L.T("会议与纪要")),
            (SettingsWindow.Speakers, L.T("发言人与声纹")),
            (SettingsWindow.IntegrationSync, MacL10n.T("集成与云同步")),
            (SettingsWindow.General, L.T("通用")),
        ];
        foreach (var (tab, name) in settingsTabs)
        {
            var captured = tab;
            allItems.Add(new(setCat, $"{MacL10n.T("打开设置")} · {name}", "", () => App.Instance.OpenSettings(captured)));
        }

        var recCat = L.T("会议记录");
        foreach (var s in model.Store.All.Take(40))
        {
            var id = s.Id;
            allItems.Add(new(recCat, s.DisplayTitle, s.StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), () => App.Instance.OpenRecords(id, s.Notes is { IsEmpty: false })));
        }
    }

    private void Filter()
    {
        var q = (queryBox.Text ?? "").Trim();
        filtered = q.Length == 0
            ? allItems.Take(16).ToList()
            : allItems.Where(i =>
                i.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                || i.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase)
                || i.Category.Contains(q, StringComparison.OrdinalIgnoreCase)).Take(20).ToList();
        resultsList.ItemsSource = filtered;
        resultsList.IsVisible = filtered.Count > 0;
        emptyLabel.IsVisible = filtered.Count == 0;
        if (filtered.Count > 0) resultsList.SelectedIndex = 0;
    }

    private void RunSelected()
    {
        if (resultsList.SelectedItem is not PaletteItem item) return;
        Finish(true);
        Dispatcher.UIThread.Post(item.Execute);
    }
}

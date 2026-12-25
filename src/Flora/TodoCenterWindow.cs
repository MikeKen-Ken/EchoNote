using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Flora.Localization;
using Microsoft.Win32;

namespace Flora.App;

/// Global cross-meeting action item dashboard with completion checkboxes, owner/group filtering,
/// one-click jump back to the source meeting, and RFC 5545 (.ics) calendar export.
public sealed class TodoCenterWindow : Window
{
    private static Brush BgGround => Theme.Ground;
    private static Brush BorderSubtle => Theme.Line;
    private static Brush WarnBg => Theme.WarnBg;
    private static Brush WarnBorder => Theme.WarnBorder;
    private static Brush WarnInk => Theme.WarnText;
    private static Brush DoneBg => Theme.FieldBg;

    private readonly AppModel model;
    private readonly Action<string> onJumpSession;

    private readonly TextBlock statsText;
    private readonly Button exportAllBtn;
    private readonly ComboBox ownerBox;
    private readonly ComboBox groupBox;
    private readonly TextBox searchBox;
    private readonly TextBlock searchHint;
    private readonly StackPanel listPanel = new() { Margin = new Thickness(20, 14, 20, 20) };

    private int filterStatus; // 0 = pending, 1 = all, 2 = done
    private bool suppressFilter;
    private List<TodoEntry> currentFiltered = [];
    internal event Action? TodoToggled;

    public TodoCenterWindow(AppModel model, Action<string> onJumpSession)
    {
        this.model = model;
        this.onJumpSession = onJumpSession;

        Title = L.T("待办中心");
        Width = 760;
        Height = 680;
        MinWidth = 560;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = BgGround;
        Foreground = Theme.Ink;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");

        var root = new DockPanel();

        // 1. Elevated White Header Bar
        var headerBar = new Border
        {
            Background = Theme.Surface,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(22, 16, 22, 14),
        };
        var headerStack = new StackPanel();

        var topDock = new DockPanel();
        exportAllBtn = new Button
        {
            Content = L.T("导出日历 (.ics)"),
            Style = (Style)Application.Current.FindResource("PrimaryBtn"),
            Padding = new Thickness(14, 7, 14, 7),
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
        };
        exportAllBtn.Click += (_, _) => ExportEntries(currentFiltered, "EchoNote-Todos.ics");
        DockPanel.SetDock(exportAllBtn, Dock.Right);
        topDock.Children.Add(exportAllBtn);

        var leftHead = new DockPanel();
        var badge = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = Theme.PrimarySoft,
            Child = new TextBlock
            {
                Text = "✓",
                FontSize = 17,
                FontWeight = FontWeights.Bold,
                Foreground = Theme.Primary,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        DockPanel.SetDock(badge, Dock.Left);
        leftHead.Children.Add(badge);

        var titleCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titleCol.Children.Add(new TextBlock
        {
            Text = L.T("全局待办中心"),
            FontSize = 16.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Theme.Ink,
        });
        statsText = new TextBlock
        {
            FontSize = 12,
            Foreground = Theme.Grey,
            Margin = new Thickness(0, 2, 0, 0),
        };
        titleCol.Children.Add(statsText);
        leftHead.Children.Add(titleCol);
        topDock.Children.Add(leftHead);
        headerStack.Children.Add(topDock);

        // Filter row: status segmented pill + owner dropdown + group dropdown + search
        var filterDock = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };

        var segBorder = new Border
        {
            Background = BgGround,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(2),
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var segStack = new StackPanel { Orientation = Orientation.Horizontal };
        void AddSeg(string labelKey, int mode, bool isChecked)
        {
            var rb = new RadioButton
            {
                Content = L.T(labelKey),
                GroupName = "todoFilter",
                Style = (Style)Application.Current.FindResource("Seg"),
                IsChecked = isChecked,
                Padding = new Thickness(10, 4, 10, 4),
            };
            rb.Checked += (_, _) => { filterStatus = mode; RenderList(); };
            segStack.Children.Add(rb);
        }
        AddSeg("待完成", 0, true);
        AddSeg("全部", 1, false);
        AddSeg("已完成", 2, false);
        segBorder.Child = segStack;
        DockPanel.SetDock(segBorder, Dock.Left);
        filterDock.Children.Add(segBorder);

        ownerBox = new ComboBox { Width = 126, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        ownerBox.SelectionChanged += (_, _) => { if (!suppressFilter) RenderList(); };
        DockPanel.SetDock(ownerBox, Dock.Left);
        filterDock.Children.Add(ownerBox);

        groupBox = new ComboBox { Width = 126, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        groupBox.SelectionChanged += (_, _) => { if (!suppressFilter) RenderList(); };
        DockPanel.SetDock(groupBox, Dock.Left);
        filterDock.Children.Add(groupBox);

        var searchWrap = new Grid { VerticalAlignment = VerticalAlignment.Center };
        searchBox = new TextBox
        {
            Style = (Style)Application.Current.FindResource("Field"),
            Padding = new Thickness(10, 5, 10, 5),
            FontSize = 12.5,
        };
        searchHint = new TextBlock
        {
            Text = L.T("搜索待办或会议…"),
            Foreground = Theme.Grey2,
            FontSize = 12.5,
            Margin = new Thickness(11, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        searchBox.TextChanged += (_, _) =>
        {
            searchHint.Visibility = string.IsNullOrEmpty(searchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            RenderList();
        };
        searchWrap.Children.Add(searchBox);
        searchWrap.Children.Add(searchHint);
        filterDock.Children.Add(searchWrap);

        headerStack.Children.Add(filterDock);
        headerBar.Child = headerStack;
        DockPanel.SetDock(headerBar, Dock.Top);
        root.Children.Add(headerBar);

        // 2. Scrollable Todo Card List
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = listPanel,
        };
        root.Children.Add(scroll);

        Content = root;
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        model.Store.Changed += OnStoreChanged;
        Closed += (_, _) => model.Store.Changed -= OnStoreChanged;

        RebuildFiltersAndRender();
    }

    private void OnStoreChanged() => Dispatcher.BeginInvoke(RebuildFiltersAndRender);

    private void RebuildFiltersAndRender()
    {
        var all = TodoCenter.Collect(model.Store);
        var prevOwner = (ownerBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var prevGroup = (groupBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

        suppressFilter = true;
        ownerBox.Items.Clear();
        ownerBox.Items.Add(new ComboBoxItem { Content = L.T("全部负责人"), Tag = "" });
        foreach (var o in all.Select(x => x.Owner).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.CurrentCultureIgnoreCase).OrderBy(x => x))
            ownerBox.Items.Add(new ComboBoxItem { Content = o!, Tag = o! });
        SelectByTag(ownerBox, prevOwner);

        groupBox.Items.Clear();
        groupBox.Items.Add(new ComboBoxItem { Content = L.T("全部分组"), Tag = "" });
        foreach (var g in model.Store.Groups)
            groupBox.Items.Add(new ComboBoxItem { Content = g.Name, Tag = g.Id });
        SelectByTag(groupBox, prevGroup);
        suppressFilter = false;

        RenderList(all);
    }

    private static void SelectByTag(ComboBox box, string tag)
    {
        for (var i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is ComboBoxItem item && string.Equals(item.Tag as string, tag, StringComparison.Ordinal))
            {
                box.SelectedIndex = i;
                return;
            }
        }
        box.SelectedIndex = 0;
    }

    private void RenderList(List<TodoEntry>? preloaded = null)
    {
        var all = preloaded ?? TodoCenter.Collect(model.Store);
        var pendingTotal = all.Count(x => !x.Done);
        var doneTotal = all.Count(x => x.Done);
        statsText.Text = L.F("共 {0} 项待办 · {1} 项待完成 · {2} 项已完成", all.Count, pendingTotal, doneTotal);

        var ownerFilter = (ownerBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var groupFilter = (groupBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var query = (searchBox.Text ?? "").Trim();

        var filtered = all.Where(t =>
        {
            if (filterStatus == 0 && t.Done) return false;
            if (filterStatus == 2 && !t.Done) return false;
            if (ownerFilter.Length > 0 && !string.Equals(t.Owner, ownerFilter, StringComparison.CurrentCultureIgnoreCase)) return false;
            if (groupFilter.Length > 0 && !string.Equals(t.GroupId, groupFilter, StringComparison.Ordinal)) return false;
            if (query.Length > 0
                && !t.Text.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                && !t.SessionTitle.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                && !(t.Owner?.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true))
                return false;
            return true;
        }).ToList();

        currentFiltered = filtered;
        exportAllBtn.IsEnabled = filtered.Count > 0;

        listPanel.Children.Clear();
        if (filtered.Count == 0)
        {
            listPanel.Children.Add(new Border
            {
                Background = Theme.Surface,
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(24, 38, 24, 38),
                Margin = new Thickness(0, 12, 0, 0),
                Child = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = all.Count == 0 ? L.T("暂无会议待办事项") : L.T("当前筛选条件下没有待办"),
                            FontSize = 15,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = Theme.Ink,
                            HorizontalAlignment = HorizontalAlignment.Center,
                        },
                        new TextBlock
                        {
                            Text = all.Count == 0
                                ? L.T("生成会议纪要后，AI 提炼的待办事项会自动汇总到这里。")
                                : L.T("试试切换上方筛选条件或清空搜索关键词。"),
                            FontSize = 12.5,
                            Foreground = Theme.Grey,
                            Margin = new Thickness(0, 6, 0, 0),
                            HorizontalAlignment = HorizontalAlignment.Center,
                        },
                    },
                },
            });
            return;
        }

        foreach (var item in filtered)
            listPanel.Children.Add(BuildTodoCard(item));
    }

    private Border BuildTodoCard(TodoEntry item)
    {
        var card = new Border
        {
            Background = item.Done ? DoneBg : Theme.Surface,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 11, 12, 11),
            Margin = new Thickness(0, 0, 0, 8),
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var check = new CheckBox
        {
            IsChecked = item.Done,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 3, 12, 0),
            Cursor = Cursors.Hand,
        };
        check.Click += (_, _) =>
        {
            model.Store.ToggleTodoDone(item.SessionId, item.Text, item.Owner, item.Due);
            TodoToggled?.Invoke();
        };
        Grid.SetColumn(check, 0);
        grid.Children.Add(check);

        var center = new StackPanel();
        var titleBlock = new TextBlock
        {
            Text = item.Text,
            FontSize = 13.5,
            FontWeight = item.Done ? FontWeights.Normal : FontWeights.Medium,
            Foreground = item.Done ? Theme.Grey2 : Theme.Ink,
            TextWrapping = TextWrapping.Wrap,
            TextDecorations = item.Done ? TextDecorations.Strikethrough : null,
            LineHeight = 20,
        };
        center.Children.Add(titleBlock);

        var metaRow = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        if (!string.IsNullOrWhiteSpace(item.Owner))
        {
            metaRow.Children.Add(MakePill(item.Owner, Theme.PrimarySoft, Theme.Primary, null));
        }
        if (!string.IsNullOrWhiteSpace(item.Due))
        {
            var urgent = !item.Done && item.DueDate.HasValue && item.DueDate.Value.Date <= DateTime.Today.AddDays(1);
            metaRow.Children.Add(MakePill(
                $"◷ {item.Due}",
                urgent ? WarnBg : BgGround,
                urgent ? WarnInk : Theme.Grey,
                urgent ? WarnBorder : BorderSubtle));
        }
        if (!string.IsNullOrWhiteSpace(item.GroupName))
        {
            metaRow.Children.Add(MakePill(item.GroupName, BgGround, Theme.Grey, BorderSubtle));
        }

        // Clickable source meeting chip
        var sessionLink = new TextBlock
        {
            Text = $"{item.SessionTitle} ↗",
            FontSize = 11.5,
            Foreground = Theme.Primary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 2, 6, 2),
            Cursor = Cursors.Hand,
            ToolTip = L.T("跳转到原会议查看详情"),
        };
        sessionLink.MouseLeftButtonUp += (_, _) =>
        {
            onJumpSession(item.SessionId);
            Owner?.Activate();
        };
        metaRow.Children.Add(sessionLink);

        center.Children.Add(metaRow);
        Grid.SetColumn(center, 1);
        grid.Children.Add(center);

        var icsBtn = new Button
        {
            Content = ".ics",
            Style = (Style)Application.Current.FindResource("GhostBtn"),
            FontSize = 11.5,
            Padding = new Thickness(8, 3, 8, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            Cursor = Cursors.Hand,
            ToolTip = L.T("将此待办导出为日历提醒 (.ics)"),
        };
        icsBtn.Click += (_, _) => ExportEntries([item], $"EchoNote-Todo-{DateTime.Now:yyyyMMdd}.ics");
        Grid.SetColumn(icsBtn, 2);
        grid.Children.Add(icsBtn);

        card.Child = grid;
        return card;
    }

    private static Border MakePill(string text, Brush bg, Brush fg, Brush? border) => new()
    {
        Background = bg,
        BorderBrush = border ?? Brushes.Transparent,
        BorderThickness = new Thickness(border == null ? 0 : 1),
        CornerRadius = new CornerRadius(7),
        Padding = new Thickness(7, 2, 7, 2),
        Margin = new Thickness(0, 0, 6, 3),
        Child = new TextBlock { Text = text, FontSize = 11, Foreground = fg, FontWeight = FontWeights.Medium },
    };

    private void ExportEntries(IReadOnlyList<TodoEntry> entries, string defaultName)
    {
        if (entries.Count == 0) return;
        var dlg = new SaveFileDialog
        {
            FileName = defaultName,
            Filter = L.T("日历文件") + " (*.ics)|*.ics",
            DefaultExt = ".ics",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dlg.FileName, TodoCenter.ExportIcs(entries, L.T("拾声会议待办")), new UTF8Encoding(false));
            model.Say(L.F("已导出 {0} 项待办到日历文件", entries.Count));
            Native.Open(Path.GetDirectoryName(dlg.FileName)!);
        }
        catch (Exception ex)
        {
            Log.Debug($"todo-ics: export failed ({ex.GetType().Name})");
            Dialog.Confirm(this, L.T("导出失败"), L.T("请检查文件是否正被占用，以及保存位置是否可写。"), L.T("确定"));
        }
    }
}

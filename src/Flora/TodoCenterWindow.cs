using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Flora.Localization;
using Microsoft.Win32;

namespace Flora.App;

/// Global cross-meeting action item dashboard combining cloud-synced meeting-note suggestions
/// with local-only confirmed cross-source commitments, with completion toggles, source/owner/group
/// filtering, one-click promotion/jump, and RFC 5545 (.ics) calendar export.
public sealed class TodoCenterWindow : Window
{
    private static Brush BgGround => Theme.Ground;
    private static Brush BorderSubtle => Theme.Line;
    private static Brush WarnBg => Theme.WarnBg;
    private static Brush WarnBorder => Theme.WarnBorder;
    private static Brush WarnInk => Theme.WarnText;
    private static Brush DoneBg => Theme.FieldBg;
    private static Brush ConfirmedBg => Theme.OnAirSoft;
    private static Brush ConfirmedBorder => Theme.OnAirBorder;
    private static Brush ConfirmedInk => Theme.OnAirText;
    private static Brush NoteBg => Theme.SurfaceAlt;

    private readonly AppModel model;
    private readonly Action<string> onJumpSession;
    private readonly ResearchBook book = new(Paths.Roaming);
    private readonly DispatcherTimer searchDebounce;

    private readonly TextBlock statsText;
    private readonly Button exportAllBtn;
    private readonly ComboBox sourceBox;
    private readonly ComboBox ownerBox;
    private readonly ComboBox groupBox;
    private readonly TextBox searchBox;
    private readonly TextBlock searchHint;
    private readonly StackPanel listPanel = new() { Margin = new Thickness(20, 14, 20, 20) };

    private int filterStatus; // 0 = pending, 1 = all, 2 = done
    private bool suppressFilter;
    private bool closed;
    private bool hasLoaded;
    private int loadVersion;
    private List<TodoEntry> cachedAll = [];
    private Dictionary<string, LinkedAction> renderedActions = new(StringComparer.Ordinal);
    private List<TodoEntry> currentFiltered = [];
    internal event Action? TodoToggled;

    public TodoCenterWindow(AppModel model, Action<string> onJumpSession)
    {
        this.model = model;
        this.onJumpSession = onJumpSession;
        model.FollowCaptureSetting(this);

        Title = L.T("待办中心");
        Width = 820;
        Height = 680;
        MinWidth = 640;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = BgGround;
        Foreground = Theme.Ink;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");

        searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        searchDebounce.Tick += (_, _) =>
        {
            searchDebounce.Stop();
            if (!closed) RenderList();
        };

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
        exportAllBtn.Click += (_, _) =>
        {
            if (searchDebounce.IsEnabled)
            {
                searchDebounce.Stop();
                RenderList();
            }
            ExportEntries(currentFiltered, "EchoNote-Todos.ics");
        };
        DockPanel.SetDock(exportAllBtn, Dock.Right);
        topDock.Children.Add(exportAllBtn);

        var leftHead = new DockPanel();
        var badge = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(8),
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

        // Filter row: status segmented pill + source dropdown + owner dropdown + group dropdown + debounced search
        var filterDock = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };

        var segBorder = new Border
        {
            Background = BgGround,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(2),
            Margin = new Thickness(0, 0, 8, 0),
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

        sourceBox = new ComboBox { Width = 104, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        sourceBox.Items.Add(new ComboBoxItem { Content = L.T("全部来源"), Tag = "" });
        sourceBox.Items.Add(new ComboBoxItem { Content = L.T("已确认承诺"), Tag = "confirmed" });
        sourceBox.Items.Add(new ComboBoxItem { Content = L.T("纪要建议"), Tag = "note" });
        sourceBox.SelectedIndex = 0;
        sourceBox.SelectionChanged += (_, _) => { if (!suppressFilter) RenderList(); };
        DockPanel.SetDock(sourceBox, Dock.Left);
        filterDock.Children.Add(sourceBox);

        ownerBox = new ComboBox { Width = 108, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        ownerBox.SelectionChanged += (_, _) => { if (!suppressFilter) RenderList(); };
        DockPanel.SetDock(ownerBox, Dock.Left);
        filterDock.Children.Add(ownerBox);

        groupBox = new ComboBox { Width = 108, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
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
            searchDebounce.Stop();
            searchDebounce.Start();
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
        Closed += (_, _) =>
        {
            closed = true;
            searchDebounce.Stop();
            model.Store.Changed -= OnStoreChanged;
        };

        RebuildFiltersAndRender();
    }

    private void OnStoreChanged() => Dispatcher.BeginInvoke(() =>
    {
        if (!closed) RebuildFiltersAndRender();
    });

    private void RebuildFiltersAndRender()
    {
        var version = ++loadVersion;
        if (!hasLoaded)
        {
            statsText.Text = L.T("正在加载待办…");
            exportAllBtn.IsEnabled = false;
        }
        _ = LoadAndRenderAsync(version);
    }

    private async Task LoadAndRenderAsync(int version)
    {
        List<TodoEntry> all;
        Dictionary<string, LinkedAction> actions;
        try
        {
            (all, actions) = await Task.Run(() =>
            {
                var collected = TodoCenter.CollectUnified(model.Store, book, includeArchived: false, out var snapshot);
                return (collected, snapshot);
            });
        }
        catch (Exception ex)
        {
            Log.Debug($"todo-center: load failed ({ex.GetType().Name})");
            return;
        }

        if (closed || version != loadVersion) return;

        hasLoaded = true;
        cachedAll = all;
        renderedActions = actions;

        var prevOwner = (ownerBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var prevGroup = (groupBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

        suppressFilter = true;
        ownerBox.Items.Clear();
        ownerBox.Items.Add(new ComboBoxItem { Content = L.T("全部负责人"), Tag = "" });
        foreach (var o in cachedAll.Select(x => x.Owner).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.CurrentCultureIgnoreCase).OrderBy(x => x))
            ownerBox.Items.Add(new ComboBoxItem { Content = o!, Tag = o! });
        SelectByTag(ownerBox, prevOwner);

        groupBox.Items.Clear();
        groupBox.Items.Add(new ComboBoxItem { Content = L.T("全部分组"), Tag = "" });
        foreach (var g in model.Store.Groups)
            groupBox.Items.Add(new ComboBoxItem { Content = g.Name, Tag = g.Id });
        SelectByTag(groupBox, prevGroup);
        suppressFilter = false;

        RenderList();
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

    private void RenderList()
    {
        if (!hasLoaded) return;
        var all = cachedAll;
        var pendingTotal = all.Count(x => !x.Done);
        var doneTotal = all.Count(x => x.Done);
        var confirmedTotal = all.Count(x => x.SourceKind == TodoSourceKind.ConfirmedCommitment);
        statsText.Text = confirmedTotal > 0
            ? L.F("共 {0} 项待办 · {1} 项待完成 · {2} 项已完成 · {3} 项已确认承诺", all.Count, pendingTotal, doneTotal, confirmedTotal)
            : L.F("共 {0} 项待办 · {1} 项待完成 · {2} 项已完成", all.Count, pendingTotal, doneTotal);

        var sourceFilter = (sourceBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var ownerFilter = (ownerBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var groupFilter = (groupBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var query = (searchBox.Text ?? "").Trim();

        var filtered = all.Where(t =>
        {
            if (filterStatus == 0 && t.Done) return false;
            if (filterStatus == 2 && !t.Done) return false;
            if (sourceFilter == "confirmed" && t.SourceKind != TodoSourceKind.ConfirmedCommitment) return false;
            if (sourceFilter == "note" && t.SourceKind != TodoSourceKind.MeetingNote) return false;
            if (ownerFilter.Length > 0 && !string.Equals(t.Owner, ownerFilter, StringComparison.CurrentCultureIgnoreCase)) return false;
            if (groupFilter.Length > 0 && !string.Equals(t.GroupId, groupFilter, StringComparison.Ordinal)) return false;
            if (query.Length > 0
                && !t.Text.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                && !t.SessionTitle.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                && !t.GroupName.Contains(query, StringComparison.CurrentCultureIgnoreCase)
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
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(24, 38, 24, 38),
                Margin = new Thickness(0, 12, 0, 0),
                Child = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = all.Count == 0 ? L.T("暂无待办事项") : L.T("当前筛选条件下没有待办"),
                            FontSize = 15,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = Theme.Ink,
                            HorizontalAlignment = HorizontalAlignment.Center,
                        },
                        new TextBlock
                        {
                            Text = all.Count == 0
                                ? L.T("生成会议纪要或确认跨源承诺后，待办事项会自动汇总到这里。")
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
            if (item.SourceKind == TodoSourceKind.ConfirmedCommitment)
            {
                ToggleCommitmentDone(item, check);
            }
            else
            {
                model.Store.ToggleTodoDone(item.SessionId, item.Text, item.Owner, item.Due);
                TodoToggled?.Invoke();
            }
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
        if (item.SourceKind == TodoSourceKind.ConfirmedCommitment)
        {
            var badgeText = item.SourceCount > 1
                ? L.F("已确认承诺 · 跨源 ({0})", item.SourceCount)
                : L.T("已确认承诺 · 跨源");
            metaRow.Children.Add(MakePill(badgeText, ConfirmedBg, ConfirmedInk, ConfirmedBorder));
            if (item.ActionState == ActionState.Changed)
                metaRow.Children.Add(MakePill(L.T("已变更"), WarnBg, WarnInk, WarnBorder));
        }
        else
        {
            metaRow.Children.Add(MakePill(L.T("纪要建议 · AI 推断"), NoteBg, Theme.Grey, BorderSubtle));
        }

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

        // Clickable source chip: jump to source meeting when present, otherwise open Research & Review.
        if (!string.IsNullOrWhiteSpace(item.SessionId))
        {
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
        }
        else
        {
            var researchLink = new TextBlock
            {
                Text = $"{item.SessionTitle} · {L.T("研究复盘")} ↗",
                FontSize = 11.5,
                Foreground = Theme.Primary,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 2, 6, 2),
                Cursor = Cursors.Hand,
                ToolTip = L.T("打开「研究与复盘」查看跨源承诺与原始来源"),
            };
            researchLink.MouseLeftButtonUp += (_, _) => OpenResearchForCommitment();
            metaRow.Children.Add(researchLink);
        }

        center.Children.Add(metaRow);
        Grid.SetColumn(center, 1);
        grid.Children.Add(center);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };
        if (item.SourceKind == TodoSourceKind.MeetingNote)
        {
            var promoteBtn = new Button
            {
                Content = L.T("转为确认承诺"),
                Style = (Style)Application.Current.FindResource("GhostBtn"),
                FontSize = 11.5,
                Padding = new Thickness(8, 3, 8, 3),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0),
                Cursor = Cursors.Hand,
                ToolTip = L.T("将此 AI 纪要建议显式确认为本机承诺（仅存本机，不进入云同步）"),
            };
            promoteBtn.Click += (_, _) => PromoteNoteTodo(item);
            actions.Children.Add(promoteBtn);
        }

        var icsBtn = new Button
        {
            Content = ".ics",
            Style = (Style)Application.Current.FindResource("GhostBtn"),
            FontSize = 11.5,
            Padding = new Thickness(8, 3, 8, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
            ToolTip = L.T("将此待办导出为日历提醒 (.ics)"),
        };
        icsBtn.Click += (_, _) => ExportEntries([item], $"EchoNote-Todo-{DateTime.Now:yyyyMMdd}.ics");
        actions.Children.Add(icsBtn);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        card.Child = grid;
        return card;
    }

    private void ToggleCommitmentDone(TodoEntry item, CheckBox check)
    {
        if (string.IsNullOrEmpty(item.LinkedActionId)
            || !renderedActions.TryGetValue(item.LinkedActionId, out var rendered))
        {
            check.IsChecked = item.Done;
            model.Say(L.T("该确认承诺已在其他窗口更新，已刷新最新状态"));
            RebuildFiltersAndRender();
            return;
        }
        try
        {
            var nextState = rendered.State == ActionState.Done ? ActionState.Open : ActionState.Done;
            book.Confirm(
                rendered.Id,
                rendered.Title,
                rendered.Owner,
                rendered.Due,
                nextState,
                rendered.Sources,
                DateTime.UtcNow,
                rendered.QuoteLineId,
                expected: rendered);
            NotifyExternalChanged();
            TodoToggled?.Invoke();
            RebuildFiltersAndRender();
        }
        catch (StaleActionException)
        {
            model.Say(L.T("该确认承诺已在其他窗口更新，已刷新最新状态"));
            RebuildFiltersAndRender();
        }
        catch (Exception ex)
        {
            Log.Debug($"todo-center: commitment toggle failed ({ex.GetType().Name})");
            check.IsChecked = item.Done;
            Dialog.Confirm(this, L.T("保存失败"), L.T("无法更新本机承诺状态，请检查磁盘空间与权限后重试。"), L.T("确定"));
        }
    }

    private void PromoteNoteTodo(TodoEntry item)
    {
        var ok = Dialog.Confirm(
            this,
            L.T("转为确认承诺？"),
            L.F("「{0}」将写入本机跨源承诺台账并关联原会议来源；该记录仅保存在本机，不进入云同步。", item.Text),
            L.T("确认转换"));
        if (!ok) return;

        var saved = TodoCenter.PromoteToCommitment(model.Store, book, item, out var error);
        if (saved == null)
        {
            Dialog.Confirm(this, L.T("无法转为确认承诺"), error ?? L.T("未能找到可追溯的原始来源。"), L.T("确定"));
            return;
        }

        model.Say(L.T("已转为确认承诺"));
        NotifyExternalChanged();
        TodoToggled?.Invoke();
        RebuildFiltersAndRender();
    }

    private void OpenResearchForCommitment()
    {
        var main = Owner as MainWindow
            ?? Application.Current?.Windows.OfType<MainWindow>().FirstOrDefault();
        if (main != null)
            ResearchWindow.OpenLibrary(main);
        else
            model.Say(L.T("请在主窗口「研究与复盘」中查看该跨源承诺的原始来源"));
    }

    private static void NotifyExternalChanged()
    {
        if (Application.Current == null) return;
        foreach (var window in Application.Current.Windows.OfType<MainWindow>())
            window.Followup.SourceChanged();
        foreach (var window in Application.Current.Windows.OfType<ResearchWindow>())
            window.NotifyExternalActionChange();
    }

    private static Border MakePill(string text, Brush bg, Brush fg, Brush? border) => new()
    {
        Background = bg,
        BorderBrush = border ?? Brushes.Transparent,
        BorderThickness = new Thickness(border == null ? 0 : 1),
        CornerRadius = new CornerRadius(8),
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

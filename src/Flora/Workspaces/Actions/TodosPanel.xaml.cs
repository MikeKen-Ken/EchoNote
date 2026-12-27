using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Flora.App.ViewModels;
using Flora.Localization;
using Microsoft.Win32;

namespace Flora.App.Workspaces.Actions;

/// Unified cross-meeting todo dashboard inside ActionsTodosWorkspace (replaces TodoCenterWindow).
public partial class TodosPanel : UserControl
{
    private readonly ResearchBook book = new(Paths.Roaming);
    private readonly DispatcherTimer searchDebounce = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private AppModel? model;
    private Action<string>? onJumpSession;
    private Action? onOpenConfirmedEditor;
    private Action<string, string>? onExportedWithFolder;
    private bool suppressFilter;
    private bool hasLoaded;
    private int loadVersion;
    private List<TodoEntry> cachedAll = [];
    private Dictionary<string, LinkedAction> renderedActions = new(StringComparer.Ordinal);
    private List<TodoEntry> currentFiltered = [];
    private bool hooked;

    public event Action? TodoToggled;

    public TodosPanel()
    {
        InitializeComponent();
        SourceBox.Items.Add(new ComboBoxItem { Content = L.T("全部来源"), Tag = "" });
        SourceBox.Items.Add(new ComboBoxItem { Content = L.T("已确认承诺"), Tag = "confirmed" });
        SourceBox.Items.Add(new ComboBoxItem { Content = L.T("纪要建议"), Tag = "note" });
        SourceBox.SelectedIndex = 0;

        searchDebounce.Tick += (_, _) =>
        {
            searchDebounce.Stop();
            RenderList();
        };
        Unloaded += (_, _) =>
        {
            searchDebounce.Stop();
            if (hooked && model != null)
            {
                hooked = false;
                model.Store.Changed -= OnStoreChanged;
            }
        };
    }

    public void Bind(AppModel appModel, Action<string> jumpSession, Action openConfirmedEditor, Action<string, string>? exportedToast = null)
    {
        model = appModel;
        onJumpSession = jumpSession;
        onOpenConfirmedEditor = openConfirmedEditor;
        onExportedWithFolder = exportedToast;
        if (!hooked)
        {
            hooked = true;
            model.Store.Changed += OnStoreChanged;
        }
        Refresh();
    }

    public void Refresh()
    {
        if (model == null) return;
        var version = ++loadVersion;
        if (!hasLoaded)
        {
            StatsText.Text = L.T("正在加载待办…");
            ExportAllBtn.IsEnabled = false;
        }
        _ = WorkspaceViewModelBase.SafeRunAsync(() => LoadAndRenderAsync(version));
    }

    private void OnStoreChanged() => Dispatcher.BeginInvoke(Refresh);
    private void StatusFilter_Changed(object sender, RoutedEventArgs e) { if (IsLoaded) RenderList(); }
    private void Filter_Changed(object sender, SelectionChangedEventArgs e) { if (!suppressFilter && IsLoaded) RenderList(); }
    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        searchDebounce.Stop();
        searchDebounce.Start();
    }

    private void ExportAll_Click(object sender, RoutedEventArgs e)
    {
        if (searchDebounce.IsEnabled) { searchDebounce.Stop(); RenderList(); }
        ExportEntries(currentFiltered, "EchoNote-Todos.ics");
    }

    private async Task LoadAndRenderAsync(int version)
    {
        if (model == null) return;
        var (all, actions) = await Task.Run(() =>
        {
            var collected = TodoCenter.CollectUnified(model.Store, book, includeArchived: false, out var snapshot);
            return (collected, snapshot);
        });
        if (version != loadVersion) return;

        hasLoaded = true;
        cachedAll = all;
        renderedActions = actions;
        var prevOwner = (OwnerBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var prevGroup = (GroupBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

        suppressFilter = true;
        OwnerBox.Items.Clear();
        OwnerBox.Items.Add(new ComboBoxItem { Content = L.T("全部负责人"), Tag = "" });
        foreach (var o in cachedAll.Select(x => x.Owner).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.CurrentCultureIgnoreCase).OrderBy(x => x))
            OwnerBox.Items.Add(new ComboBoxItem { Content = o!, Tag = o! });
        SelectByTag(OwnerBox, prevOwner);

        GroupBox.Items.Clear();
        GroupBox.Items.Add(new ComboBoxItem { Content = L.T("全部分组"), Tag = "" });
        foreach (var g in model.Store.Groups)
            GroupBox.Items.Add(new ComboBoxItem { Content = g.Name, Tag = g.Id });
        SelectByTag(GroupBox, prevGroup);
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

    private int FilterStatusMode => FilterAll.IsChecked == true ? 1 : FilterDone.IsChecked == true ? 2 : 0;

    private void RenderList()
    {
        if (!hasLoaded || model == null) return;
        var all = cachedAll;
        var pendingTotal = all.Count(x => !x.Done);
        var doneTotal = all.Count(x => x.Done);
        var confirmedTotal = all.Count(x => x.SourceKind == TodoSourceKind.ConfirmedCommitment);
        StatsText.Text = confirmedTotal > 0
            ? L.F("共 {0} 项待办 · {1} 项待完成 · {2} 项已完成 · {3} 项已确认承诺", all.Count, pendingTotal, doneTotal, confirmedTotal)
            : L.F("共 {0} 项待办 · {1} 项待完成 · {2} 项已完成", all.Count, pendingTotal, doneTotal);

        var sourceFilter = (SourceBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var ownerFilter = (OwnerBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var groupFilter = (GroupBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var query = (SearchBox.Text ?? "").Trim();
        var statusMode = FilterStatusMode;

        var filtered = all.Where(t =>
        {
            if (statusMode == 0 && t.Done) return false;
            if (statusMode == 2 && !t.Done) return false;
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
        ExportAllBtn.IsEnabled = filtered.Count > 0;
        ListPanel.Children.Clear();

        if (filtered.Count == 0)
        {
            ListPanel.Children.Add(new Border
            {
                Background = Theme.Surface,
                BorderBrush = Theme.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(24, 34, 24, 34),
                Child = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        new TextBlock { Text = all.Count == 0 ? L.T("暂无待办事项") : L.T("当前筛选条件下没有待办"), FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Theme.Ink, HorizontalAlignment = HorizontalAlignment.Center },
                        new TextBlock { Text = all.Count == 0 ? L.T("生成会议纪要或确认跨源承诺后，待办事项会自动汇总到这里。") : L.T("试试切换上方筛选条件或清空搜索关键词。"), FontSize = 12.5, Foreground = Theme.Grey, Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Center },
                    },
                },
            });
            return;
        }

        foreach (var item in filtered)
            ListPanel.Children.Add(BuildTodoCard(item));
    }

    private Border BuildTodoCard(TodoEntry item)
    {
        var card = new Border
        {
            Background = item.Done ? Theme.FieldBg : Theme.Surface,
            BorderBrush = Theme.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 11, 12, 11),
            Margin = new Thickness(0, 0, 0, 8),
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var check = new CheckBox { IsChecked = item.Done, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 3, 12, 0), Cursor = Cursors.Hand };
        check.Click += (_, _) =>
        {
            if (item.SourceKind == TodoSourceKind.ConfirmedCommitment) ToggleCommitmentDone(item, check);
            else { model?.Store.ToggleTodoDone(item.SessionId, item.Text, item.Owner, item.Due); TodoToggled?.Invoke(); }
        };
        Grid.SetColumn(check, 0);
        grid.Children.Add(check);

        var center = new StackPanel();
        center.Children.Add(new TextBlock
        {
            Text = item.Text,
            FontSize = 13.5,
            FontWeight = item.Done ? FontWeights.Normal : FontWeights.Medium,
            Foreground = item.Done ? Theme.Grey2 : Theme.Ink,
            TextWrapping = TextWrapping.Wrap,
            TextDecorations = item.Done ? TextDecorations.Strikethrough : null,
        });

        var metaRow = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        if (item.SourceKind == TodoSourceKind.ConfirmedCommitment)
        {
            var badge = item.SourceCount > 1 ? L.F("已确认承诺 · 跨源 ({0})", item.SourceCount) : L.T("已确认承诺 · 跨源");
            metaRow.Children.Add(MakePill(badge, Theme.OnAirSoft, Theme.OnAirText, Theme.OnAirBorder));
            if (item.ActionState == ActionState.Changed)
                metaRow.Children.Add(MakePill(L.T("已变更"), Theme.WarnBg, Theme.WarnText, Theme.WarnBorder));
        }
        else
        {
            metaRow.Children.Add(MakePill(L.T("纪要建议 · AI 推断"), Theme.SurfaceAlt, Theme.Grey, Theme.Line));
        }
        if (!string.IsNullOrWhiteSpace(item.Owner)) metaRow.Children.Add(MakePill(item.Owner, Theme.PrimarySoft, Theme.Primary, null));
        if (!string.IsNullOrWhiteSpace(item.Due))
        {
            var urgent = !item.Done && item.DueDate.HasValue && item.DueDate.Value.Date <= DateTime.Today.AddDays(1);
            metaRow.Children.Add(MakePill(item.Due, urgent ? Theme.WarnBg : Theme.Ground, urgent ? Theme.WarnText : Theme.Grey, urgent ? Theme.WarnBorder : Theme.Line));
        }
        if (!string.IsNullOrWhiteSpace(item.GroupName)) metaRow.Children.Add(MakePill(item.GroupName, Theme.Ground, Theme.Grey, Theme.Line));

        var sourceLink = new TextBlock
        {
            Text = !string.IsNullOrWhiteSpace(item.SessionId) ? $"{item.SessionTitle} ↗" : $"{item.SessionTitle} · {L.T("来源编辑器")} ↗",
            FontSize = 11.5,
            Foreground = Theme.Primary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 2, 6, 2),
            Cursor = Cursors.Hand,
        };
        sourceLink.MouseLeftButtonUp += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(item.SessionId)) onJumpSession?.Invoke(item.SessionId);
            else onOpenConfirmedEditor?.Invoke();
        };
        metaRow.Children.Add(sourceLink);
        center.Children.Add(metaRow);
        Grid.SetColumn(center, 1);
        grid.Children.Add(center);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        if (item.SourceKind == TodoSourceKind.MeetingNote)
        {
            var promote = new Button { Content = L.T("转为确认承诺"), Style = (Style)Application.Current.FindResource("GhostBtn"), FontSize = 11.5, Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 4, 0) };
            promote.Click += (_, _) => PromoteNoteTodo(item);
            actions.Children.Add(promote);
        }
        var ics = new Button { Content = ".ics", Style = (Style)Application.Current.FindResource("GhostBtn"), FontSize = 11.5, Padding = new Thickness(8, 3, 8, 3) };
        ics.Click += (_, _) => ExportEntries([item], $"EchoNote-Todo-{DateTime.Now:yyyyMMdd}.ics");
        actions.Children.Add(ics);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        card.Child = grid;
        return card;
    }

    private void ToggleCommitmentDone(TodoEntry item, CheckBox check)
    {
        if (model == null || string.IsNullOrEmpty(item.LinkedActionId) || !renderedActions.TryGetValue(item.LinkedActionId, out var rendered))
        {
            check.IsChecked = item.Done;
            model?.Say(L.T("该确认承诺已在其他窗口更新，已刷新最新状态"));
            Refresh();
            return;
        }
        try
        {
            var nextState = rendered.State == ActionState.Done ? ActionState.Open : ActionState.Done;
            book.Confirm(rendered.Id, rendered.Title, rendered.Owner, rendered.Due, nextState, rendered.Sources, DateTime.UtcNow, rendered.QuoteLineId, expected: rendered);
            TodoToggled?.Invoke();
            Refresh();
        }
        catch (StaleActionException) { model.Say(L.T("该确认承诺已在其他窗口更新，已刷新最新状态")); Refresh(); }
        catch { check.IsChecked = item.Done; Dialog.Warn(Window.GetWindow(this), L.T("保存失败"), L.T("无法更新本机承诺状态，请检查磁盘空间与权限后重试。")); }
    }

    private void PromoteNoteTodo(TodoEntry item)
    {
        if (model == null) return;
        if (!Dialog.Confirm(Window.GetWindow(this), L.T("转为确认承诺？"),
            L.F("「{0}」将写入本机跨源承诺台账并关联原会议来源；该记录仅保存在本机，不进入云同步。", item.Text), L.T("确认转换"))) return;
        var saved = TodoCenter.PromoteToCommitment(model.Store, book, item, out var error);
        if (saved == null) { Dialog.Warn(Window.GetWindow(this), L.T("无法转为确认承诺"), error ?? L.T("未能找到可追溯的原始来源。")); return; }
        model.Say(L.T("已转为确认承诺"));
        TodoToggled?.Invoke();
        Refresh();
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
        if (model == null || entries.Count == 0) return;
        var dlg = new SaveFileDialog { FileName = defaultName, Filter = L.T("日历文件") + " (*.ics)|*.ics", DefaultExt = ".ics" };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            MainWindow.WriteTextFile(dlg.FileName, TodoCenter.ExportIcs(entries, L.T("拾声会议待办")), new UTF8Encoding(false));
            var msg = L.F("已导出 {0} 项待办到日历文件", entries.Count);
            model.Say(msg);
            onExportedWithFolder?.Invoke(msg, dlg.FileName);
        }
        catch { Dialog.Warn(Window.GetWindow(this), L.T("导出失败"), L.T("请检查文件是否正被占用，以及保存位置是否可写。")); }
    }
}

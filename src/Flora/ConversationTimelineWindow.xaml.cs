using System.Windows;
using System.Windows.Controls;
using Flora.Localization;

namespace Flora.App;

public partial class MainWindow
{
    private ConversationTimelineWindow? timelineWindow;
    private string? timelineActiveId;

    internal ConversationTimelineWindow? Timeline()
    {
        if (ActiveId is not { } id) return null;
        var visible = treeGroups.SelectMany(g => g.Children).Select(r => r.Id).ToHashSet();
        return new ConversationTimelineWindow(this, model, id, GroupFor(id), visible);
    }

    private void Timeline_Click(object sender, RoutedEventArgs e)
    {
        if (libraryClosed) return;
        var activeId = ActiveId;
        if (activeId == null) return;
        if (timelineWindow is { IsLoaded: true })
        {
            if (string.Equals(timelineActiveId, activeId, StringComparison.Ordinal))
            {
                if (timelineWindow.WindowState == WindowState.Minimized) timelineWindow.WindowState = WindowState.Normal;
                timelineWindow.Activate();
                return;
            }
            if (timelineWindow.WindowState == WindowState.Minimized) timelineWindow.WindowState = WindowState.Normal;
            timelineWindow.Close();
            if (timelineWindow != null)
            {
                BringToFront(timelineWindow);
                return;
            }
        }
        if (Timeline() is not { } window) return;
        timelineWindow = window;
        timelineActiveId = activeId;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(timelineWindow, window))
            {
                timelineWindow = null;
                timelineActiveId = null;
            }
        };
        window.Show();
    }
}

public partial class ConversationTimelineWindow : Window
{
    private readonly MainWindow library;
    private readonly AppModel model;
    private readonly string active;
    private readonly string? project;
    private readonly HashSet<string> visible;
    private CancellationTokenSource? loading, pending;
    private ProjectMemoryWindow? rememberWindow;
    private bool closed;
    private int revision;
    private ConversationLine[] lines = [];
    internal Task Ready { get; private set; } = Task.CompletedTask;

    private sealed record Row(ConversationLine Line)
    {
        public string Text => Line.Text;
        public string Label
        {
            get
            {
                var e = Line.Entry;
                var kind = L.T(e.Kind switch
                {
                    EvidenceKind.Quote => "会议原话", EvidenceKind.Task => "待办 · 纪要推断",
                    EvidenceKind.Decision => "决定 · 纪要推断", _ => "微信"
                });
                var at = e.LocalTime?.ToString("yyyy-MM-dd HH:mm:ss") ?? L.T("日期不详");
                return Line.Chat ? $"{kind} · {(e.LocalTime == null ? at + " · " : "")}{e.Source}"
                    : string.Join(" · ", new[] { kind, at, e.Source, Line.Speaker }.Where(x => x.Length > 0));
            }
        }
    }

    internal ConversationTimelineWindow(MainWindow main, AppModel model, string active, string? project, HashSet<string> visible)
    {
        this.model = model;
        this.active = active;
        this.project = project;
        this.visible = visible;
        library = main;
        InitializeComponent();
        Owner = main;
        Icon = Icons.Mark(64, false);
        model.FollowCaptureSetting(this);
        ProjectScope.IsEnabled = project != null;
        library.ConversationSourceChanged += Changed;
        model.Ai.Changed += ServiceChanged;
        Closed += (_, _) =>
        {
            closed = true;
            library.ConversationSourceChanged -= Changed;
            model.Ai.Changed -= ServiceChanged;
            loading?.Cancel();
            pending?.Cancel();
        };
        Ready = ReloadAsync();
    }

    private void ServiceChanged() => Dispatcher.BeginInvoke(() =>
    {
        if (closed) return;
        if (pending != null && Target != approved) pending.Cancel();
        UpdateActions();
    });
    private string? Target => model.Ai.Usable ? AiClient.TargetId(model.Ai.Current) : null;
    private string? approved;
    private void Tell(string key) => UiText.Set(Status, "Text", () => L.T(key));

    private void Changed()
    {
        if (closed) return;
        Ready = ReloadAsync();
    }
    private void Reload_Click(object sender, RoutedEventArgs e) => Changed();
    private void Scope_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Items != null) Changed();
    }
    private void Keywords_Changed(object sender, TextChangedEventArgs e)
    {
        if (Items != null) ApplySearch();
    }

    private async Task ReloadAsync()
    {
        loading?.Cancel();
        using var run = loading = new CancellationTokenSource();
        var scope = Scope.SelectedIndex;
        var messages = library.ChatMessages;
        var group = model.Store.Groups.FirstOrDefault(g => g.Id == project);
        Headline.Text = scope switch
        {
            1 => group?.Name ?? L.T("来源不可用"),
            2 => L.T("列表中的对话"),
            _ => model.Store.Get(active)?.DisplayTitle ?? messages.FirstOrDefault(m => m.ConversationId == active)?.Chat ?? L.T("来源不可用")
        };
        lines = [];
        ApplySearch();
        Tell("正在搜索…");
        var ct = run.Token;
        try
        {
            var result = await Task.Run(() =>
            {
                var rows = new List<ConversationLine>();
                bool Include(string id, string? assigned) => scope switch
                {
                    1 => group != null && group.Id == assigned,
                    2 => visible.Contains(id),
                    _ => id == active
                };
                foreach (var session in model.Store.All)
                {
                    ct.ThrowIfCancellationRequested();
                    if (Include(session.Id, model.Store.GroupOf(session.Id)) && model.Store.Snapshot(session.Id) is { } copy)
                        rows.AddRange(ConversationLine.Meeting(copy, model.Settings.SpeakerDisplay));
                }
                var overrides = scope == 1 ? new ResearchBook(Paths.Roaming).Read().ChatProjects : null;
                var marks = scope == 1 ? new ConversationShelf(Paths.Roaming).Read() : null;
                foreach (var m in messages)
                {
                    ct.ThrowIfCancellationRequested();
                    if (scope != 1 && !Include(m.ConversationId, null)) continue;
                    var entry = Evidence.From(m);
                    var assigned = overrides?.GetValueOrDefault(entry.Key) ?? marks?.GetValueOrDefault(m.ConversationId)?.Group;
                    if (Include(m.ConversationId, assigned)) rows.Add(new(entry, m.Sender));
                }
                return ConversationTimeline.Arrange(rows);
            }, ct);
            if (closed || loading != run || ct.IsCancellationRequested) return;
            lines = result;
            ApplySearch();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch { if (!closed && loading == run) Tell("无法读取本机记录，请刷新。"); }
        finally
        {
            if (loading == run) { loading = null; if (!closed) UpdateActions(); }
        }
    }

    private void ApplySearch()
    {
        ResetAnswer();
        var term = Keywords.Text.Trim();
        Hint.Visibility = term.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Items.ItemsSource = lines.Where(r => term.Length == 0 || r.Matches(term)).Select(x => new Row(x)).ToArray();
        UpdateActions();
        Tell(Items.Items.Count == 0 ? "没有匹配的对话" : "按时间排列，日期不详的记录列在末尾。");
    }

    private void ResetAnswer()
    {
        revision++;
        pending?.Cancel();
        Points.Children.Clear();
        Answers.Visibility = Visibility.Collapsed;
    }
    private void Selected_Changed(object sender, SelectionChangedEventArgs e)
    {
        ResetAnswer();
        UpdateActions();
        if (loading == null) Tell("按住 Ctrl 或 Shift 可多选，最多 80 条、共 24000 字。");
    }
    private void Question_Changed(object sender, TextChangedEventArgs e)
    {
        if (Status == null) return;
        ResetAnswer();
        UpdateActions();
    }

    private ConversationLine[] Chosen() => Items.SelectedItems.Count > ConversationTimeline.Limit ? [] :
        Items.SelectedItems.Cast<Row>().OrderBy(x => x.Line.When == null).ThenBy(x => x.Line.When).Select(r => r.Line).ToArray();

    private void UpdateActions()
    {
        int count = Items.SelectedItems.Count;
        CountText.Text = L.F("已选 {0} / {1} 条", count, Items.Items.Count);
        bool ready = loading == null && pending == null;
        PickAll.IsEnabled = ready && Items.Items.Count is > 0 and <= ConversationTimeline.Limit;
        Remember.IsEnabled = Open.IsEnabled = ready && count == 1;
        Ask.IsEnabled = ready && count != 0 && !string.IsNullOrWhiteSpace(Question.Text);
        Cancel.Visibility = pending == null ? Visibility.Collapsed : Visibility.Visible;
        Items.IsEnabled = Question.IsEnabled = Keywords.IsEnabled = Scope.IsEnabled = pending == null;
    }

    private void PickAll_Click(object sender, RoutedEventArgs e) { if (PickAll.IsEnabled) Items.SelectAll(); }
    private void Clear_Click(object sender, RoutedEventArgs e) => Items.UnselectAll();
    private void Cancel_Click(object sender, RoutedEventArgs e) => pending?.Cancel();

    private bool Current(IEnumerable<ConversationLine> rows)
    {
        // Changed() invalidates the cached chat selection. Sending also reads a fresh export below.
        if (ConversationTimeline.MeetingsCurrent(rows, model.Store.Snapshot, model.Settings.SpeakerDisplay)) return true;
        ResetAnswer();
        Tell("无法读取本机记录，请刷新。");
        return false;
    }

    private void OpenLine(ConversationLine line)
    {
        if (!Current([line])) return;
        if (!library.OpenLine(line)) { Tell("来源不可用"); return; }
        Close();
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (Open.IsEnabled && Items.SelectedItem is Row row) OpenLine(row.Line);
    }

    private void Remember_Click(object sender, RoutedEventArgs e)
    {
        if (Items.SelectedItem is not Row row || !Current([row.Line])) return;
        var entry = row.Line.Entry;
        string? id = entry.Meeting != null ? model.Store.GroupOf(entry.Meeting) :
            library.ProjectForMessage(entry);
        if (rememberWindow is { IsLoaded: true })
        {
            if (rememberWindow.WindowState == WindowState.Minimized) rememberWindow.WindowState = WindowState.Normal;
            rememberWindow.Close();
            if (rememberWindow != null)
            {
                if (rememberWindow.WindowState == WindowState.Minimized) rememberWindow.WindowState = WindowState.Normal;
                rememberWindow.Activate();
                return;
            }
        }
        var window = new ProjectMemoryWindow(model, id, entry) { Owner = this };
        rememberWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(rememberWindow, window)) rememberWindow = null;
        };
        window.Show();
    }

    private async void Ask_Click(object sender, RoutedEventArgs e)
    {
        if (!Ask.IsEnabled || pending != null) return;
        var selected = Chosen();
        if (!ConversationTimeline.Fits(selected)) { Tell("按住 Ctrl 或 Shift 可多选，最多 80 条、共 24000 字。"); return; }
        if (Target is not { } target) { Tell("请先在「设置 › AI 服务」中配置模型并测试连接。"); return; }
        int version = revision;
        string query = Question.Text.Trim();
        var service = model.Ai.Current!;
        if (!Uri.TryCreate(service.BaseUrl, UriKind.Absolute, out var url)) { Tell("来源不可用"); return; }
        var confirm = L.F("将问题和选中的 {0} 条记录发送至 {1}（{2}）？可能产生费用。", selected.Length, url.Host, service.Model);
        if (!Dialog.Confirm(this, Title, confirm, L.T("发送"), defaultCancel: true) || closed || version != revision || Target != target) return;
        ResetAnswer();
        version = revision;
        approved = target;
        using var run = pending = new CancellationTokenSource();
        UpdateActions();
        Tell("正在生成，关闭窗口将停止请求。");
        try
        {
            if (selected.Any(r => r.Chat))
            {
                var source = ((App)Application.Current).SearchPreference;
                var valid = await Task.Run(() => ConversationTimeline.ChatsCurrent(selected, source, run.Token), run.Token);
                if (closed || version != revision) return;
                if (run.IsCancellationRequested || Target != target) { Tell("已取消。"); return; }
                if (!valid)
                {
                    Items.UnselectAll();
                    Tell("无法读取本机记录，请刷新。");
                    return;
                }
            }
            if (!Current(selected)) return;
            var result = await ConversationTimeline.Ask(model.Ai, target, selected, query, model.Notes.Language(), run.Token);
            if (closed || version != revision) return;
            if (run.IsCancellationRequested || Target != target) { Tell("已取消。"); return; }
            if (!Current(selected)) return;
            RenderAnswer(result, selected);
        }
        catch
        {
            if (closed || version != revision) return;
            Tell(run.IsCancellationRequested || Target != target ? "已取消。" : "分析失败，请检查 AI 服务后重试。");
        }
        finally
        {
            pending = null;
            approved = null;
            if (!closed) UpdateActions();
        }
    }

    internal void RenderAnswer(CitedPoint[] result, ConversationLine[] selected)
    {
        Points.Children.Clear();
        foreach (var point in result)
        {
            var panel = new WrapPanel();
            Points.Children.Add(new TextBlock { Text = point.Text, TextWrapping = TextWrapping.Wrap });
            foreach (int index in point.Lines)
            {
                var row = selected[index - 1];
                var button = new Button { Content = L.T("查看来源") + " " + index, ToolTip = new Row(row).Label };
                button.Click += (_, _) => OpenLine(row);
                panel.Children.Add(button);
            }
            Points.Children.Add(panel);
        }
        Answers.Visibility = result.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Tell(result.Length == 0 ? "所选资料不足以回答。" : "AI 建议仅供参考，请核对原话。");
    }
}

using System.Windows;
using System.Windows.Controls;
using Flora.App.ViewModels;
using Flora.Localization;

namespace Flora.App.Workspaces.Inspector;

public partial class TimelineTracePanel : UserControl
{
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
                    EvidenceKind.Quote => "会议原话",
                    EvidenceKind.Task => "待办 · 纪要推断",
                    EvidenceKind.Decision => "决定 · 纪要推断",
                    _ => "微信",
                });
                var at = e.LocalTime?.ToString("yyyy-MM-dd HH:mm:ss") ?? L.T("日期不详");
                return Line.Chat ? $"{kind} · {(e.LocalTime == null ? at + " · " : "")}{e.Source}"
                    : string.Join(" · ", new[] { kind, at, e.Source, Line.Speaker }.Where(x => x.Length > 0));
            }
        }
    }

    private AppModel? model;
    private string? activeId;
    private string? projectId;
    private HashSet<string> visibleIds = [];
    private Func<IReadOnlyList<WeChatMessage>>? getMessages;
    private Func<ConversationLine, bool>? onOpenLine;
    private Action<Evidence, string?>? onRemember;
    private CancellationTokenSource? loading;
    private CancellationTokenSource? pending;
    private ConversationLine[] lines = [];
    private int revision;
    private bool disposed;

    public TimelineTracePanel()
    {
        InitializeComponent();
        Loaded += (_, _) => disposed = false;
        Unloaded += (_, _) => { disposed = true; loading?.Cancel(); pending?.Cancel(); };
    }

    public void Bind(
        AppModel appModel,
        string? active,
        string? project,
        HashSet<string> visible,
        Func<IReadOnlyList<WeChatMessage>> chatMessagesProvider,
        Func<ConversationLine, bool> openLine,
        Action<Evidence, string?> rememberMemory)
    {
        model = appModel;
        activeId = active;
        projectId = project;
        visibleIds = visible;
        getMessages = chatMessagesProvider;
        onOpenLine = openLine;
        onRemember = rememberMemory;
        ProjectScope.IsEnabled = projectId != null;
        if (projectId == null && Scope.SelectedIndex == 1) Scope.SelectedIndex = 0;
        _ = WorkspaceViewModelBase.SafeRunAsync(ReloadAsync);
    }

    private void Tell(string key) => Status.Text = L.T(key);
    private void Reload_Click(object sender, RoutedEventArgs e) => _ = WorkspaceViewModelBase.SafeRunAsync(ReloadAsync);
    private void Scope_Changed(object sender, SelectionChangedEventArgs e) { if (IsLoaded && model != null) _ = WorkspaceViewModelBase.SafeRunAsync(ReloadAsync); }
    private void Keywords_Changed(object sender, TextChangedEventArgs e) { if (IsLoaded) ApplySearch(); }
    private void Selected_Changed(object sender, SelectionChangedEventArgs e) { ResetAnswer(); UpdateActions(); }
    private void Question_Changed(object sender, TextChangedEventArgs e) { if (IsLoaded) { ResetAnswer(); UpdateActions(); } }
    private void PickAll_Click(object sender, RoutedEventArgs e) { if (PickAll.IsEnabled) Items.SelectAll(); }
    private void Clear_Click(object sender, RoutedEventArgs e) => Items.UnselectAll();
    private void Cancel_Click(object sender, RoutedEventArgs e) => pending?.Cancel();

    private async Task ReloadAsync()
    {
        if (model == null || string.IsNullOrEmpty(activeId)) return;
        loading?.Cancel();
        using var run = loading = new CancellationTokenSource();
        var ct = run.Token;
        var scope = Scope.SelectedIndex;
        var messages = getMessages?.Invoke() ?? [];
        var group = model.Store.Groups.FirstOrDefault(g => g.Id == projectId);
        Headline.Text = scope switch
        {
            1 => group?.Name ?? L.T("来源不可用"),
            2 => L.T("列表中的对话"),
            _ => model.Store.Get(activeId)?.DisplayTitle ?? messages.FirstOrDefault(m => m.ConversationId == activeId)?.Chat ?? L.T("来源不可用"),
        };
        Tell("正在搜索…");
        try
        {
            var result = await Task.Run(() =>
            {
                var rows = new List<ConversationLine>();
                bool Include(string id, string? assigned) => scope switch
                {
                    1 => group != null && group.Id == assigned,
                    2 => visibleIds.Contains(id),
                    _ => id == activeId,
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
            if (disposed || loading != run || ct.IsCancellationRequested) return;
            lines = result;
            ApplySearch();
        }
        catch (OperationCanceledException) { }
        catch { Tell("无法读取本机记录，请刷新。"); }
        finally { if (loading == run) { loading = null; UpdateActions(); } }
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

    private ConversationLine[] Chosen() => Items.SelectedItems.Count > ConversationTimeline.Limit ? [] :
        Items.SelectedItems.Cast<Row>().OrderBy(x => x.Line.When == null).ThenBy(x => x.Line.When).Select(r => r.Line).ToArray();

    private void UpdateActions()
    {
        var count = Items.SelectedItems.Count;
        CountText.Text = L.F("已选 {0} / {1} 条", count, Items.Items.Count);
        var ready = loading == null && pending == null;
        PickAll.IsEnabled = ready && Items.Items.Count is > 0 and <= ConversationTimeline.Limit;
        RememberBtn.IsEnabled = OpenBtn.IsEnabled = ready && count == 1;
        AskBtn.IsEnabled = ready && count != 0 && !string.IsNullOrWhiteSpace(Question.Text);
        CancelBtn.Visibility = pending == null ? Visibility.Collapsed : Visibility.Visible;
        Items.IsEnabled = Question.IsEnabled = Keywords.IsEnabled = Scope.IsEnabled = pending == null;
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (Items.SelectedItem is Row row && onOpenLine != null && !onOpenLine(row.Line))
            Tell("来源不可用");
    }

    private void Remember_Click(object sender, RoutedEventArgs e)
    {
        if (model == null || Items.SelectedItem is not Row row) return;
        var entry = row.Line.Entry;
        var gid = entry.Meeting != null ? model.Store.GroupOf(entry.Meeting) : projectId;
        onRemember?.Invoke(entry, gid);
    }

    private void Ask_Click(object sender, RoutedEventArgs e) => _ = WorkspaceViewModelBase.SafeRunAsync(AskAsync);

    private async Task AskAsync()
    {
        if (model == null || !AskBtn.IsEnabled || pending != null) return;
        var selected = Chosen();
        if (!ConversationTimeline.Fits(selected)) { Tell("按住 Ctrl 或 Shift 可多选，最多 80 条、共 24000 字。"); return; }
        var target = model.Ai.Usable ? AiClient.TargetId(model.Ai.Current) : null;
        if (target == null) { Tell("请先在「设置 › AI 服务」中配置模型并测试连接。"); return; }
        var service = model.Ai.Current!;
        if (!Uri.TryCreate(service.BaseUrl, UriKind.Absolute, out var url)) { Tell("来源不可用"); return; }
        var confirm = L.F("将问题和选中的 {0} 条记录发送至 {1}（{2}）？可能产生费用。", selected.Length, url.Host, service.Model);
        if (!Dialog.Confirm(Window.GetWindow(this), L.T("时间线与追问"), confirm, L.T("发送"), defaultCancel: true)) return;

        ResetAnswer();
        var version = revision;
        var query = Question.Text.Trim();
        using var run = pending = new CancellationTokenSource();
        UpdateActions();
        Tell("正在生成，请稍候…");
        try
        {
            if (selected.Any(r => r.Chat))
            {
                var pref = ((App)Application.Current).SearchPreference;
                var valid = await Task.Run(() => ConversationTimeline.ChatsCurrent(selected, pref, run.Token), run.Token);
                if (!valid || version != revision) { Tell("无法读取本机记录，请刷新。"); return; }
            }
            if (!ConversationTimeline.MeetingsCurrent(selected, model.Store.Snapshot, model.Settings.SpeakerDisplay))
            {
                Tell("无法读取本机记录，请刷新。");
                return;
            }
            var result = await ConversationTimeline.Ask(model.Ai, target, selected, query, model.Notes.Language(), run.Token);
            if (version != revision || run.IsCancellationRequested) return;
            Points.Children.Clear();
            foreach (var point in result)
            {
                var panel = new WrapPanel { Margin = new Thickness(0, 4, 0, 6) };
                Points.Children.Add(new TextBlock { Text = point.Text, TextWrapping = TextWrapping.Wrap, FontSize = 12.5 });
                foreach (var idx in point.Lines)
                {
                    var row = selected[idx - 1];
                    var btn = new Button { Content = L.T("查看来源") + " " + idx, Style = (Style)Application.Current.FindResource("GhostBtn"), FontSize = 11.5, Padding = new Thickness(6, 2, 6, 2) };
                    btn.Click += (_, _) => onOpenLine?.Invoke(row);
                    panel.Children.Add(btn);
                }
                Points.Children.Add(panel);
            }
            Answers.Visibility = result.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            Tell(result.Length == 0 ? "所选资料不足以回答。" : "AI 建议仅供参考，请核对原话。");
        }
        catch (OperationCanceledException) { Tell("已取消。"); }
        catch { Tell("分析失败，请检查 AI 服务后重试。"); }
        finally { pending = null; UpdateActions(); }
    }
}

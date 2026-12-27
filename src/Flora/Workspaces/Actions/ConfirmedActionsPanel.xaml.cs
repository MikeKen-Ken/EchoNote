using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Flora.App.ViewModels;
using Flora.Localization;

namespace Flora.App.Workspaces.Actions;

/// Unified cross-source evidence search and 4-field confirmed action editor (absorbs ResearchWindow Tab 1).
public partial class ConfirmedActionsPanel : UserControl
{
    internal sealed class Row(string label, string detail, string key)
    {
        public Evidence? Source { get; init; }
        public string Key => key;
        public string Label => Source == null ? label : FormatLabel(Source);
        public string Detail => Source == null ? detail : Evidence.Excerpt(Source.Text, detail);
    }

    private readonly ResearchBook book = new(Paths.Roaming);
    private AppModel? model;
    private Func<IReadOnlyList<WeChatMessage>>? getMessages;
    private Func<bool>? isChatAvailable;
    private Func<Evidence, bool>? onOpenEvidence;
    private Action<Evidence, string?>? onRemember;
    private Action? onDataChanged;
    private ResearchData data = new([], new());
    private Dictionary<string, Evidence> index = [];
    private Dictionary<string, string?> groups = [];
    private IReadOnlyDictionary<string, ConversationMark> threadMarks = new Dictionary<string, ConversationMark>();
    private readonly List<string> sources = [];
    private LinkedAction? editingVersion;
    private string? editing => editingVersion?.Id;
    private bool binding;
    private CancellationTokenSource? pending;

    public ConfirmedActionsPanel()
    {
        InitializeComponent();
        Unloaded += (_, _) => pending?.Cancel();
    }

    public void Bind(
        AppModel appModel,
        Func<IReadOnlyList<WeChatMessage>> messagesProvider,
        Func<bool> chatAvailableProvider,
        Func<Evidence, bool> openEvidence,
        Action<Evidence, string?> rememberMemory,
        Action dataChanged)
    {
        model = appModel;
        getMessages = messagesProvider;
        isChatAvailable = chatAvailableProvider;
        onOpenEvidence = openEvidence;
        onRemember = rememberMemory;
        onDataChanged = dataChanged;
        BindGroups(Group);
        Refresh();
    }

    public void Refresh()
    {
        if (model == null) return;
        BindGroups(Group);
        _ = WorkspaceViewModelBase.SafeRunAsync(ReloadAsync);
    }

    private string? Group => (ProjectBox.SelectedItem as SessionGroup)?.Id;
    private bool Scoped => FilterCheck.IsChecked == true && Group != null;
    private string? GroupFor(Evidence e) => e.Meeting != null ? groups.GetValueOrDefault(e.Meeting)
        : data.ChatProjects.TryGetValue(e.Key, out var manual) ? manual
        : e.ConversationId != null ? threadMarks.GetValueOrDefault(e.ConversationId)?.Group : null;
    private bool InScope(Evidence e) => !Scoped || GroupFor(e) == Group;

    private static string FormatLabel(Evidence e)
    {
        var kind = L.T(e.Kind switch
        {
            EvidenceKind.Decision => "决定 · 纪要推断",
            EvidenceKind.Task => "待办 · 纪要推断",
            EvidenceKind.Revision => "微信 · 可能修订",
            EvidenceKind.Message => "微信原文",
            _ => "会议原话",
        });
        if (e.Meeting == null) return $"{kind} · {e.Source}";
        var stamp = e.Seconds is double t ? " · " + TimeSpan.FromSeconds(Math.Floor(t)).ToString("g") : "";
        return $"{kind} · {e.LocalTime:yyyy-MM-dd HH:mm} · {e.Source}{stamp}";
    }

    private void BindGroups(string? id)
    {
        if (model == null) return;
        binding = true;
        ProjectBox.ItemsSource = model.Store.Groups;
        ProjectBox.SelectedItem = model.Store.Groups.FirstOrDefault(g => g.Id == id) ?? model.Store.Groups.FirstOrDefault();
        FilterCheck.IsEnabled = Group != null;
        if (Group == null) FilterCheck.IsChecked = false;
        binding = false;
    }

    private async Task ReloadAsync()
    {
        if (model == null) return;
        pending?.Cancel();
        using var run = pending = new CancellationTokenSource();
        var token = run.Token;
        var rows = getMessages?.Invoke() ?? [];
        Coverage.Text = L.T("正在搜索…");
        try
        {
            var result = await Task.Run(() =>
            {
                var entries = new Dictionary<string, Evidence>();
                var duplicates = new HashSet<string>();
                foreach (var s in model.Store.All)
                {
                    token.ThrowIfCancellationRequested();
                    if (model.Store.Snapshot(s.Id) is not { } session) continue;
                    foreach (var entry in Evidence.From(session))
                    {
                        if (entry.Kind == EvidenceKind.Quote && entries.ContainsKey(entry.Key)) duplicates.Add(entry.Key);
                        entries[entry.Key] = entry;
                    }
                }
                foreach (var m in rows)
                {
                    token.ThrowIfCancellationRequested();
                    var entry = Evidence.From(m);
                    entries[entry.Key] = entry;
                }
                foreach (var dup in duplicates) entries.Remove(dup);
                return entries;
            }, token);
            if (token.IsCancellationRequested) return;
            index = result;
            data = book.Read();
            threadMarks = new ConversationShelf(Paths.Roaming).Read();
            Render();
        }
        catch (OperationCanceledException) { }
        catch { Coverage.Text = L.T("无法读取本机记录，请刷新。"); }
        finally { if (pending == run) pending = null; }
    }

    private void Render()
    {
        if (model == null) return;
        groups = model.Store.ExportOrganizationSnapshot().Sessions.ToDictionary(x => x.Key, x => x.Value.GroupId);
        var term = Query.Text.Trim();
        var hits = index.Values.Where(e => InScope(e) && e.Matches(term)).ToArray();
        var chats = hits.Count(x => x.Meeting == null);
        var avail = isChatAvailable?.Invoke() == true;
        Coverage.Text = L.F("会议摘录 {0} · 微信 {1}", hits.Length - chats, chats) + (!avail ? " · " + L.T("微信来源不可用") : "");
        Findings.ItemsSource = hits.OrderByDescending(x => x.LocalTime).Select(x => new Row("", term, x.Key) { Source = x }).ToList();
        BindSources();
        Saved.ItemsSource = data.Actions.Where(a => !Scoped || a.Sources.Any(k => index.TryGetValue(k, out var e) && InScope(e)))
            .Select(a => new Row(string.Join(" · ", new[] { L.T(a.State switch { ActionState.Done => "已完成", ActionState.Changed => "已变更", _ => "待处理" }), a.Owner, a.Due }.Where(x => x.Length > 0)), a.Title, a.Id))
            .ToArray();
    }

    private void BindSources() => Citations.ItemsSource = sources.Select(k =>
        index.TryGetValue(k, out var x) ? new Row("", "", x.Key) { Source = x } : new Row(L.T("来源不可用"), "#" + k[..Math.Min(10, k.Length)], k)).ToList();

    private void Tell(string key) => Notice.Text = L.T(key);
    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();
    private void Search_Click(object sender, RoutedEventArgs e) => Render();
    private void Query_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) Render(); }
    private void Project_Changed(object sender, SelectionChangedEventArgs e) { if (!binding) Render(); }
    private void Filter_Click(object sender, RoutedEventArgs e) => Render();

    private void NewGroup_Click(object sender, RoutedEventArgs e)
    {
        if (model == null) return;
        var name = Dialog.Prompt(Window.GetWindow(this), L.T("新建分组"), L.T("分组名称"), placeholder: L.T("例如：项目周会、客户沟通"), confirmText: L.T("创建分组"),
            validate: val => val.Length == 0 ? L.T("请输入分组名称") : model.Store.Groups.Any(g => string.Equals(g.Name, val, StringComparison.OrdinalIgnoreCase)) ? L.T("分组名称已存在") : null);
        if (name == null) return;
        var created = model.Store.CreateGroup(name);
        BindGroups(created.Id);
        Render();
    }

    private IEnumerable<Evidence> Selected() => Findings.SelectedItems.Cast<Row>().Select(x => index[x.Key]);
    private void Assign_Click(object sender, RoutedEventArgs e) => SetGroup(Group, false);
    private void Unassign_Click(object sender, RoutedEventArgs e) => SetGroup(null, true);

    private void SetGroup(string? group, bool remove)
    {
        if (model == null) return;
        if (group == null && !remove) { Tell("请先新建或选择分组。"); return; }
        var sel = Selected().ToList();
        var meetings = sel.Where(x => x.Meeting != null).Select(x => x.Meeting!).Distinct().ToArray();
        if (sel.Count == 0) { Tell("请先选择来源。"); return; }
        if (meetings.Length > 1 || (meetings.Length == 1 && sel.Any(e => e.Meeting == null))) { Tell("每次选择一场会议或多条微信消息。"); return; }
        if (Change(() => { if (meetings.Length == 1) model.Store.MoveToGroup(meetings[0], group); else book.LinkMessages(sel, group); }) && meetings.Length == 1)
            _ = model.TryAutoExportAsync(meetings[0], quiet: true);
    }

    private bool Change(Action action)
    {
        try
        {
            action();
            data = book.Read();
            Render();
            onDataChanged?.Invoke();
            Tell("已保存");
            return true;
        }
        catch (StaleActionException) { ReloadAction.Visibility = Visibility.Visible; Tell("其他窗口已修改或删除这条待办。你的草稿尚未保存。"); }
        catch (InvalidOperationException) { Tell("来源已在其他待办中，或记录已变更。"); }
        catch { Tell("无法保存设置，请检查磁盘空间和权限。"); }
        return false;
    }

    private void NewAction_Click(object sender, RoutedEventArgs e) { Saved.SelectedItem = null; SetEditor(null); }
    private void EditAction_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Saved.SelectedItem is Row row && editing != row.Key) SetEditor(data.Actions.Single(a => a.Id == row.Key));
    }
    private void ReloadAction_Click(object sender, RoutedEventArgs e)
    {
        data = book.Read();
        SetEditor(data.Actions.FirstOrDefault(a => a.Id == editing));
        Render();
    }

    private void SetEditor(LinkedAction? a)
    {
        sources.Clear();
        if (a != null) sources.AddRange(a.Sources);
        editingVersion = a;
        ReloadAction.Visibility = Visibility.Collapsed;
        Subject.Text = a?.Title ?? "";
        Person.Text = a?.Owner ?? "";
        Deadline.Text = a?.Due ?? "";
        StateBox.SelectedIndex = (int)(a?.State ?? ActionState.Open);
        BindSources();
    }

    private void AddSources_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected().ToArray();
        if (sel.Length == 0) { Tell("请先选择来源。"); return; }
        if (sources.Count == 0 && editing == null && Subject.Text.Length == 0)
        {
            var first = sel.FirstOrDefault(x => x.Kind == EvidenceKind.Task) ?? sel[0];
            Subject.Text = Evidence.Excerpt(first.Text, "", 160);
            if (sel.Length == 1)
            {
                if (Person.Text.Length == 0) Person.Text = first.Owner ?? "";
                if (Deadline.Text.Length == 0) Deadline.Text = first.Due ?? "";
                if (first.Done) StateBox.SelectedIndex = 2;
            }
        }
        foreach (var x in sel) if (!sources.Contains(x.Key)) sources.Add(x.Key);
        BindSources();
    }

    private void Detach_Click(object sender, RoutedEventArgs e)
    {
        if (Citations.SelectedItem is Row item) { sources.Remove(item.Key); BindSources(); }
    }

    private void ConfirmAction_Click(object sender, RoutedEventArgs e)
    {
        if (sources.Count == 0 || string.IsNullOrWhiteSpace(Subject.Text)) { Tell("请填写待办内容并加入来源。"); return; }
        var existing = editingVersion;
        LinkedAction? saved = null;
        if (Change(() => saved = book.Confirm(editing, Subject.Text, Person.Text, Deadline.Text,
            (ActionState)StateBox.SelectedIndex, sources, DateTime.UtcNow,
            sources.Count == 1 ? index.GetValueOrDefault(sources[0])?.QuoteLineId : null, expected: existing)))
            SetEditor(saved);
    }

    private void RemoveAction_Click(object sender, RoutedEventArgs e)
    {
        if (editing != null && Dialog.Confirm(Window.GetWindow(this), L.T("删除待办"), Subject.Text, L.T("删除"), true))
            if (Change(() => book.Remove(editing, editingVersion))) SetEditor(null);
    }

    private void ViewSource_Click(object sender, RoutedEventArgs e) => View(Findings);
    private void ViewCitation_Click(object sender, RoutedEventArgs e) => View(Citations);
    private void View(ListBox list)
    {
        if (list.SelectedItem is Row row && index.TryGetValue(row.Key, out var entry))
            if (onOpenEvidence?.Invoke(entry) != true) Tell("来源不可用");
    }

    public void RememberSource_Click(object sender, RoutedEventArgs e)
    {
        if (Findings.SelectedItem is Row row && index.TryGetValue(row.Key, out var entry))
            onRemember?.Invoke(entry, GroupFor(entry) ?? (Scoped ? Group : null));
        else Tell("请选择一条来源。");
    }

    internal void StartFromEvidence(Evidence seed)
    {
        editingVersion = null;
        index[seed.Key] = seed;
        sources.Clear();
        sources.Add(seed.Key);
        Subject.Text = Evidence.Excerpt(seed.Text, "", 160);
        Person.Text = seed.Owner ?? "";
        Deadline.Text = seed.Due ?? "";
        StateBox.SelectedIndex = seed.Done ? 2 : 0;
        BindSources();
    }
}

using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Flora.Localization;

namespace Flora.App;

public partial class ResearchWindow : Window
{
    // Virtualized lists may hold a large export. Format only the rows that come on screen.
    internal sealed class Row(string label, string detail, string key)
    {
        public Evidence? Source { get; init; }
        public string Key => key;
        public bool Legacy { get; init; }
        public string Label => Source == null ? label : (Legacy ? L.T("恢复旧关联") + " · " : "") + ResearchWindow.Label(Source);
        public string Detail => Source == null ? detail : Evidence.Excerpt(Source.Text, detail);
    }
    internal sealed class Permission : INotifyPropertyChanged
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
    private readonly SessionStore store = App.Model.Store;
    private readonly ResearchBook book = new(Paths.Roaming);
    private readonly MeetingAccess access = new(Paths.Roaming);
    private readonly ProjectMemoryAccess memoryAccess = new(Paths.Roaming);
    private List<Permission> allMeetingPermissions = [];
    private List<Permission> allMemoryPermissions = [];
    private bool bindingMcpGroups, permissionsLoaded;
    private ResearchData data = new([], new());
    private IReadOnlyList<WeChatMessage> messages = [];
    private bool available, closed, binding;
    private LinkedAction? editingVersion;
    private string? editing => editingVersion?.Id;
    private readonly List<string> sources = [];
    private Dictionary<string, Evidence> index = [];
    private Dictionary<string, string?> groups = [];
    private CancellationTokenSource? pending;
    internal Task Ready { get; private set; } = Task.CompletedTask;
    private string? Group => (Project.SelectedItem as SessionGroup)?.Id;
    private bool Scoped => Filter.IsChecked == true && Group != null;
    private IReadOnlyDictionary<string, ConversationMark> threadMarks = new Dictionary<string, ConversationMark>();
    private string? GroupFor(Evidence e) => e.Meeting != null ? groups.GetValueOrDefault(e.Meeting)
        : data.ChatProjects.TryGetValue(e.Key, out var manual) ? manual
        : e.ConversationId != null ? threadMarks.GetValueOrDefault(e.ConversationId)?.Group : null;
    private bool InScope(Evidence e) => !Scoped || GroupFor(e) == Group;
    private Evidence? attachAfterLoad;
    private Evidence? suggestedSubject;
    private void DropSuggestion()
    {
        if (suggestedSubject is not { } draft) return;
        suggestedSubject = null;
        if (Subject.Text == Evidence.Excerpt(draft.Text, "", 160)) Subject.Clear();
        sources.Remove(draft.Key);
        BindSources();
    }

    internal static void OpenLibrary(MainWindow owner, Evidence? entry = null)
    {
        var window = owner.OwnedWindows.OfType<ResearchWindow>().FirstOrDefault();
        if (window == null)
        {
            window = new ResearchWindow { Owner = owner, ShowActivated = owner.ShowActivated };
            if (!owner.ShowActivated)
            {
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = owner.Left;
                window.Top = owner.Top;
            }
            void RefreshSource()
            {
                if (window.closed) return;
                window.BindGroups(window.Group);
                window.LoadSource(owner.ChatMessages, owner.ChatSourceAvailable);
            }
            owner.ConversationSourceChanged += RefreshSource;
            window.Closed += (_, _) => owner.ConversationSourceChanged -= RefreshSource;
            window.Show();
        }
        else
        {
            window.WindowState = WindowState.Normal;
            if (owner.ShowActivated) window.Activate();
        }
        if (entry != null)
        {
            window.Tabs.SelectedIndex = 0;
            window.Filter.IsChecked = false;
            window.Query.Clear();
            window.attachAfterLoad = entry;
        }
        window.BindGroups(window.Group);
        window.LoadSource(owner.ChatMessages, owner.ChatSourceAvailable);
    }

    internal static void OpenFor(WeChatWindow owner, IReadOnlyList<WeChatMessage> rows, string term, bool linked)
    {
        if (owner.OwnedWindows.OfType<ResearchWindow>().FirstOrDefault() is { } existing)
        {
            existing.WindowState = WindowState.Normal;
            existing.Query.Text = term;
            existing.LoadSource(rows, linked);
            existing.Activate();
            return;
        }
        var window = new ResearchWindow { Owner = owner, ShowActivated = owner.ShowActivated };
        if (!owner.ShowActivated)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = owner.Left;
            window.Top = owner.Top;
        }
        owner.SourceChanged += window.LoadSource;
        window.Closed += (_, _) => owner.SourceChanged -= window.LoadSource;
        window.Query.Text = term;
        window.Show();
        window.LoadSource(rows, linked);
    }

    private ResearchWindow()
    {
        InitializeComponent();
        if (Application.Current is App && App.Model is { } appModel) appModel.FollowCaptureSetting(this);
        Icon = Icons.Mark(64, false);
        Day.SelectedDate = DateTime.Today;
        Command.Text = $"\"{Environment.ProcessPath}\" --meeting-mcp --data \"{Paths.Roaming}\"";
        BindGroups(null);
        LoadPermissions();
        L.Changed += Render;
        Closed += (_, _) => { closed = true; pending?.Cancel(); L.Changed -= Render; };
    }

    private void LoadSource(IReadOnlyList<WeChatMessage> rows, bool linked)
    {
        // Only the untouched preview belongs to the old source. Preserve manual text and saved actions.
        if (suggestedSubject is { } draft && !rows.Any(m => m.ConversationId == draft.ConversationId
            && m.Text == draft.Text && Evidence.From(m).Key == draft.Key)) DropSuggestion();
        messages = rows;
        available = linked;
        if (!closed) Ready = Reload();
    }

    private async Task Reload()
    {
        pending?.Cancel();
        using var run = pending = new CancellationTokenSource();
        var token = run.Token;
        var rows = messages;
        index.Clear();
        Findings.ItemsSource = null;
        Report.ItemsSource = null;
        Period.Text = "";
        BindSources();
        Coverage.Text = L.T("正在搜索…");
        try
        {
            var result = await Task.Run(() =>
            {
                var entries = new Dictionary<string, Evidence>();
                var duplicates = new HashSet<string>();
                foreach (var s in store.All)
                {
                    token.ThrowIfCancellationRequested();
                    if (store.Snapshot(s.Id) is not { } session) continue;
                    foreach (var entry in Evidence.From(session))
                    {
                        if (entry.Kind == EvidenceKind.Quote && entries.ContainsKey(entry.Key)) duplicates.Add(entry.Key);
                        entries[entry.Key] = entry;
                    }
                }
                foreach (var message in rows)
                {
                    token.ThrowIfCancellationRequested();
                    var entry = Evidence.From(message);
                    entries[entry.Key] = entry;
                }
                foreach (var duplicate in duplicates) entries.Remove(duplicate);
                return entries;
            }, token);
            if (closed || token.IsCancellationRequested) return;
            index = result;
            data = book.Read();
            foreach (var action in data.Actions)
                if (action is { QuoteLineId: { } id, Sources: [var key] } && index.TryGetValue(key, out var e)
                    && id != e.QuoteLineId) index.Remove(key);
            threadMarks = new ConversationShelf(Paths.Roaming).Read();
            Render();
            if (attachAfterLoad is { } original)
            {
                attachAfterLoad = null;
                if (!index.TryGetValue(original.Key, out var current) || current.Text != original.Text)
                {
                    Tell("来源不可用");
                    return;
                }
                var picked = Findings.Items.Cast<Row>().FirstOrDefault(x => x.Key == current.Key);
                if (picked == null) { Tell("来源不可用"); return; }
                Findings.SelectedItem = picked;
                Findings.ScrollIntoView(picked);
                if (editing == null && sources.Count == 0 && Subject.Text.Length == 0 &&
                    Person.Text.Length == 0 && Deadline.Text.Length == 0 && State.SelectedIndex <= 0)
                    AddSources(this, new RoutedEventArgs());
                else Tell("已选中来源，请核对当前待办后点「加入待办」。");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch { if (!closed && !token.IsCancellationRequested) Coverage.Text = L.T("无法读取本机记录，请刷新。"); }
        finally { if (pending == run) pending = null; }
    }

    private static string Label(Evidence e)
    {
        string kind = L.T(e.Kind switch
        {
            EvidenceKind.Decision => "决定 · 纪要推断", EvidenceKind.Task => "待办 · 纪要推断",
            EvidenceKind.Revision => "微信 · 可能修订", EvidenceKind.Message => "微信原文", _ => "会议原话"
        });
        if (e.Meeting == null) return $"{kind}   {e.Source}";
        var stamp = e.Seconds is double t ? "   " + TimeSpan.FromSeconds(Math.Floor(t)).ToString("g") : "";
        return $"{kind}   {e.LocalTime:yyyy-MM-dd HH:mm}   {e.Source}{stamp}";
    }
    private static Row RowFor(Evidence e, string term = "") => new("", term, e.Key) { Source = e };
    private static Row ActionRow(LinkedAction a) => new(string.Join(" · ", new[]
        { L.T(a.State switch { ActionState.Done => "已完成", ActionState.Changed => "已变更", _ => "待处理" }),
          a.Owner, a.Due }.Where(x => x.Length > 0)), a.Title, a.Id);

    private void Render()
    {
        if (closed || !IsInitialized) return;
        groups = store.ExportOrganizationSnapshot().Sessions.ToDictionary(x => x.Key, x => x.Value.GroupId);
        var oldKeys = data.Actions.SelectMany(a => a.Sources).Concat(data.ChatProjects.Keys).ToHashSet();
        ReconnectBtn.Visibility = index.Values.Any(e => e.LegacyKey != null && oldKeys.Contains(e.LegacyKey))
            ? Visibility.Visible : Visibility.Collapsed;
        var term = Query.Text.Trim();
        var hits = index.Values.Where(e => InScope(e) && e.Matches(term)).ToArray();
        int chats = hits.Count(x => x.Meeting == null);
        Coverage.Text = L.F("会议摘录 {0} · 微信 {1}", hits.Length - chats, chats)
            + (!available ? "   " + L.T("微信来源不可用") : chats == 0 ? "   " + L.T("没有匹配的微信消息") : "")
            + (hits.Length == chats ? "   " + L.T("没有匹配的会议") : "");
        Findings.ItemsSource = hits.OrderByDescending(x => x.LocalTime).Select(x => new Row("", term, x.Key)
            { Source = x, Legacy = x.LegacyKey != null && oldKeys.Contains(x.LegacyKey) }).ToList();
        BindSources();
        Saved.ItemsSource = data.Actions.Where(a => !Scoped || a.Sources.Any(k => index.TryGetValue(k, out var e) && InScope(e)))
            .Select(ActionRow).ToArray();
        Saved.SelectedItem = Saved.Items.Cast<Row>().FirstOrDefault(row => row.Key == editing);
        Report.ItemsSource = null;
        Period.Text = "";
        RefreshMcpGroupPickerLabels();
    }

    internal void NotifyExternalActionChange()
    {
        void Refresh()
        {
            if (closed || !IsInitialized) return;
            try
            {
                data = book.Read();
                Render();
            }
            catch { Tell("无法读取本机记录，请刷新。"); }
        }
        if (Dispatcher.CheckAccess()) Refresh();
        else Dispatcher.BeginInvoke(Refresh);
    }

    private void BindGroups(string? id)
    {
        binding = true;
        Project.ItemsSource = store.Groups;
        Project.SelectedItem = store.Groups.FirstOrDefault(g => g.Id == id) ?? store.Groups.FirstOrDefault();
        Filter.IsEnabled = Group != null;
        if (Group == null) Filter.IsChecked = false;
        binding = false;
    }

    private void ProjectChanged(object sender, SelectionChangedEventArgs e) { if (!binding) Render(); }
    private void FilterClick(object sender, RoutedEventArgs e) => Render();
    private void SearchClick(object sender, RoutedEventArgs e) => Render();
    private void QueryKey(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) Render(); }
    private void RefreshClick(object sender, RoutedEventArgs e)
    {
        BindGroups(Group);
        LoadPermissions();
        Ready = Reload();
    }

    private void NewGroup(object sender, RoutedEventArgs e)
    {
        var dialog = new GroupNameWindow(store) { Owner = this };
        dialog.ShowDialog();
        if (dialog.Created is { } group) { BindGroups(group.Id); LoadPermissions(); Render(); }
    }

    private void Assign(object sender, RoutedEventArgs e) => SetGroup(Group, false);
    private void Unassign(object sender, RoutedEventArgs e) => SetGroup(null, true);
    private IEnumerable<Evidence> Selected() => Findings.SelectedItems.Cast<Row>().Select(x => index[x.Key]);

    private void SetGroup(string? group, bool remove)
    {
        if (group == null && !remove) { Tell("请先新建或选择分组。"); return; }
        var selected = Selected().ToList();
        var meetings = selected.Where(x => x.Meeting != null).Select(x => x.Meeting!).Distinct().ToArray();
        if (selected.Count == 0) { Tell("请先选择来源。"); return; }
        if (meetings.Length > 1 || meetings.Length == 1 && selected.Any(e => e.Meeting == null))
        { Tell("每次选择一场会议或多条微信消息。"); return; }
        if (meetings.Length == 1 && !Dialog.Confirm(this, L.T("更改整场会议的分组？"),
            store.Get(meetings[0])?.DisplayTitle + " → " + (remove ? L.T("移出项目") : ((SessionGroup)Project.SelectedItem).Name))) return;
        if (Change(() =>
        {
            if (meetings.Length == 1) store.MoveToGroup(meetings[0], group);
            else book.LinkMessages(selected, group);
        }) && meetings.Length == 1)
        {
            _ = App.Model.TryAutoExportAsync(meetings[0], quiet: true);
            LoadPermissions();
        }
    }

    private void Tell(string key) => UiText.Set(Notice, "Text", () => L.T(key));
    private bool Change(Action action)
    {
        try
        {
            action();
            foreach (var window in Application.Current.Windows.OfType<MainWindow>())
                window.Followup.SourceChanged();
            data = book.Read();
            Render();
            Tell("已保存");
            return true;
        }
        catch (StaleActionException)
        {
            ReloadAction.Visibility = Visibility.Visible;
            Tell("其他窗口已修改或删除这条待办。你的草稿尚未保存。");
        }
        catch (InvalidOperationException) { Tell("来源已在其他待办中，或记录已变更。"); }
        catch { Tell("无法保存设置，请检查磁盘空间和权限。"); }
        return false;
    }

    private void BindSources() => Citations.ItemsSource = sources.Select(k =>
        index.TryGetValue(k, out var x) ? RowFor(x) : new Row(L.T("来源不可用"), "#" + k[..Math.Min(10,k.Length)], k)).ToList();

    private void NewAction(object sender, RoutedEventArgs e)
    {
        Saved.SelectedItem = null;
        SetEditor(null);
    }
    private void EditAction(object sender, SelectionChangedEventArgs e)
    {
        if (Saved.SelectedItem is Row row && editing != row.Key) SetEditor(data.Actions.Single(a => a.Id == row.Key));
    }
    private void ReloadAction_Click(object sender, RoutedEventArgs e)
    {
        try { data = book.Read(); }
        catch { Tell("无法读取本机记录，请刷新。"); return; }
        SetEditor(data.Actions.FirstOrDefault(a => a.Id == editing));
        Render();
        Tell(editing == null ? "这条待办已删除。" : "已载入最新待办。");
    }

    private void SetEditor(LinkedAction? a)
    {
        suggestedSubject = null;
        sources.Clear();
        if (a != null) sources.AddRange(a.Sources);
        editingVersion = a;
        if (ReloadAction.Visibility == Visibility.Visible)
        {
            ReloadAction.Visibility = Visibility.Collapsed;
            Notice.Text = "";
        }
        Subject.Text = a?.Title ?? "";
        Person.Text = a?.Owner ?? "";
        Deadline.Text = a?.Due ?? "";
        State.SelectedIndex = (int)(a?.State ?? ActionState.Open);
        BindSources();
    }

    private void AddSources(object sender, RoutedEventArgs e)
    {
        var selected = Selected().ToArray();
        if (selected.Length == 0) { Tell("请先选择来源。"); return; }
        if (sources.Count == 0 && editing == null && Subject.Text.Length == 0)
        {
            var first = selected.FirstOrDefault(e => e.Kind == EvidenceKind.Task) ?? selected[0];
            if (first.Meeting == null) suggestedSubject = first;
            Subject.Text = Evidence.Excerpt(first.Text, "", 160);
            if (selected.Length == 1)
            {
                if (Person.Text.Length == 0) Person.Text = first.Owner ?? "";
                if (Deadline.Text.Length == 0) Deadline.Text = first.Due ?? "";
                if (first.Done) State.SelectedIndex = 2;
            }
        }
        foreach (var x in selected)
            if (!sources.Contains(x.Key)) sources.Add(x.Key);
        BindSources();
        Tell("请核对待办信息后确认保存。");
    }

    private void Detach(object sender, RoutedEventArgs e)
    {
        if (Citations.SelectedItem is not Row item) return;
        if (item.Key == suggestedSubject?.Key) DropSuggestion();
        else { sources.Remove(item.Key); BindSources(); }
    }

    private void ConfirmAction(object sender, RoutedEventArgs e)
    {
        if (sources.Count == 0 || string.IsNullOrWhiteSpace(Subject.Text)) { Tell("请填写待办内容并加入来源。"); return; }
        var existing = editingVersion;
        if (sources.Any(k => !index.ContainsKey(k) && existing?.Sources.Contains(k) != true))
        {
            Tell("来源不可用");
            return;
        }
        LinkedAction? saved = null;
        if (Change(() => saved = book.Confirm(editing, Subject.Text, Person.Text, Deadline.Text,
            (ActionState)State.SelectedIndex, sources, DateTime.UtcNow,
            sources.Count == 1 ? index.GetValueOrDefault(sources[0])?.QuoteLineId : null, expected: existing)))
        {
            SetEditor(saved);
            Saved.SelectedItem = Saved.Items.Cast<Row>().FirstOrDefault(row => row.Key == editing);
        }
    }

    private void RemoveAction(object sender, RoutedEventArgs e)
    {
        if (editing == null || !Dialog.Confirm(this, L.T("删除待办"), Subject.Text, "删除", true)) return;
        if (Change(() => book.Remove(editing, editingVersion))) SetEditor(null);
    }

    private void Reconnect_Click(object sender, RoutedEventArgs e)
    {
        if (Findings.SelectedItems.Count != 1 || Selected().Single() is not { LegacyKey: { } old } entry ||
            (!data.Actions.Any(a => a.Sources.Contains(old)) && !data.ChatProjects.ContainsKey(old)))
        {
            Tell("请选择一条有旧版关联的微信消息。");
            return;
        }
        if (!Dialog.Confirm(this, L.T("恢复旧关联"), L.T("旧版本没有记录导出目录。确定将这条消息关联到旧待办和项目？"))) return;
        if (Change(() => book.Reconnect(entry)))
        {
            if (editingVersion is { } version && version.Sources.Contains(old))
                editingVersion = version with { Sources = version.Sources.Select(k => k == old ? entry.Key : k).Order().ToArray() };
            for (int i = 0; i < sources.Count; i++) if (sources[i] == old) sources[i] = entry.Key;
            BindSources();
        }
    }

    private void ViewSource(object sender, RoutedEventArgs e) => View(Findings);
    private void RememberSource(object sender, RoutedEventArgs e)
    {
        if (MemoryDraft() is not { } draft) return;
        draft.ShowDialog();
        BindGroups(Group);
    }

    internal ProjectMemoryWindow? MemoryDraft()
    {
        if (Findings.SelectedItems.Count != 1 || Findings.SelectedItem is not Row row ||
            !index.TryGetValue(row.Key, out var entry))
        {
            Tell("请选择一条来源。");
            return null;
        }
        string? origin = GroupFor(entry);
        return new ProjectMemoryWindow(App.Model, origin ?? (Scoped ? Group : null), entry) { Owner = this };
    }
    private void ViewCitation(object sender, RoutedEventArgs e) => View(Citations);
    private void ViewReport(object sender, RoutedEventArgs e)
    {
        if (Report.SelectedItem is Row row && data.Actions.FirstOrDefault(a => a.Id == row.Key) is { } saved)
        {
            Tabs.SelectedIndex = 0;
            Saved.SelectedItem = Saved.Items.Cast<Row>().FirstOrDefault(item => item.Key == saved.Id);
            SetEditor(saved);
        }
        else View(Report);
    }

    private void View(ListBox list)
    {
        if (list.SelectedItem is not Row row || !index.TryGetValue(row.Key, out var entry)) { Tell("来源不可用"); return; }
        if (entry.Meeting != null || Owner is MainWindow)
        {
            var original = editingVersion;
            if ((Subject.Text != (original?.Title ?? "") || Person.Text != (original?.Owner ?? "") ||
                Deadline.Text != (original?.Due ?? "") || State.SelectedIndex != (int)(original?.State ?? 0)
                || !sources.SequenceEqual(original?.Sources ?? [])) &&
                !Dialog.Confirm(this, L.T("放弃未保存的更改？"), L.T(entry.Meeting != null ? "打开会议" : "查看来源"))) return;
        }
        if (entry.Meeting != null)
        {
            var opened = ((App)Application.Current).OpenEvidence(entry);
            if (!opened) Tell("来源不可用");
            else { var owner = Owner; Close(); if (owner is WeChatWindow) owner.Close(); }
            return;
        }
        if (Owner is MainWindow main && main.OpenLine(new ConversationLine(entry, ""))) { Close(); return; }
        var text = new TextBox { Text = entry.Text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(16), Style = (Style)FindResource("Field") };
        new Window { Owner = this, Title = Label(entry), Content = text, Width = 540, Height = 380,
            Background = Theme.Ground, WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
    }

    private void Daily(object sender, RoutedEventArgs e) => MakeReport(false);
    private void Weekly(object sender, RoutedEventArgs e) => MakeReport(true);
    internal void MakeReport(bool week)
    {
        var (start, end) = ResearchBook.Period(Day.SelectedDate ?? DateTime.Today, week);
        var entries = index.Values.Where(InScope).ToArray();
        var items = entries.Where(e => e.LocalTime >= start && e.LocalTime < end).OrderBy(e => e.LocalTime).ToList();
        var tasks = ResearchBook.Review(data.Actions, start, end, items.Select(x => x.Key).ToHashSet(),
            Scoped ? entries.Select(x => x.Key).ToHashSet() : null);
        var recorded = tasks.SelectMany(a => a.Sources).ToHashSet();
        var changes = items.Where(e => e.Kind == EvidenceKind.Revision).ToArray();
        var summary = items.Where(e => e.Kind is EvidenceKind.Task or EvidenceKind.Decision && !recorded.Contains(e.Key));
        Period.Text = $"{start:d} – {end.AddTicks(-1):d}   " + (Scoped ? ((SessionGroup)Project.SelectedItem).Name : L.T("全部项目"))
            + "   " + L.F("待办 {0} · 已完成 {1} · 可能修订 {2}", tasks.Length, tasks.Count(a => a.State == ActionState.Done), changes.Length)
            + (!available ? "   " + L.T("微信来源不可用") : "");
        Report.ItemsSource = tasks.Select(ActionRow).Concat(summary.Select(e => RowFor(e)))
            .Concat(changes.Where(e => !recorded.Contains(e.Key)).Select(e => RowFor(e)))
            .Concat(items.Where(e => e.Kind is EvidenceKind.Quote or EvidenceKind.Message && !recorded.Contains(e.Key))
                .GroupBy(e => e.Meeting ?? e.Key).Select(g => RowFor(g.First()))).ToArray();
    }

    private void LoadPermissions()
    {
        try
        {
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
                    var display = gName != null
                        ? $"{s.StartedAt.ToLocalTime():g}   [{gName}] {s.DisplayTitle}"
                        : $"{s.StartedAt.ToLocalTime():g}   {s.DisplayTitle}";
                    return new Permission { Id = s.Id, Name = display, GroupId = gid, Granted = grants.Contains(s.Id) };
                })
                .ToList();

            var prevOption = McpGroupPicker.SelectedItem as McpGroupOption;
            var options = new List<McpGroupOption>
            {
                new(null, L.T("全部分组"), IsAll: true, IsUngrouped: false)
            };
            foreach (var g in orgGroups)
                options.Add(new McpGroupOption(g.Id, g.Name, IsAll: false, IsUngrouped: false));
            if (allMeetingPermissions.Any(p => p.GroupId == null))
                options.Add(new McpGroupOption(null, L.T("未分组"), IsAll: false, IsUngrouped: true));

            bindingMcpGroups = true;
            McpGroupPicker.ItemsSource = options;
            McpGroupPicker.SelectedItem = options.FirstOrDefault(o =>
                prevOption != null && o.IsAll == prevOption.IsAll && o.IsUngrouped == prevOption.IsUngrouped &&
                string.Equals(o.Id, prevOption.Id, StringComparison.Ordinal))
                ?? options[0];
            bindingMcpGroups = false;
            ApplyMcpGroupFilter();

            var memItems = new List<Permission>();
            var seenGroupIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var g in orgGroups)
            {
                if (!ProjectMemoryAccess.Valid(g.Id) || !seenGroupIds.Add(g.Id)) continue;
                memItems.Add(new Permission { Id = g.Id, Name = g.Name, GroupId = g.Id, Granted = memoryGrants.Contains(g.Id) });
            }
            foreach (var extraId in memoryGrants)
            {
                if (!seenGroupIds.Add(extraId)) continue;
                var removedLabel = L.F("已移除的分组 · {0}", extraId[..Math.Min(8, extraId.Length)]);
                memItems.Add(new Permission { Id = extraId, Name = removedLabel, GroupId = extraId, Granted = true });
            }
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
            MemoryGroupsEmpty.Visibility = Visibility.Collapsed;
            CheckGroupBtn.IsEnabled = false;
            UncheckGroupBtn.IsEnabled = false;
            Tell("无法读取本机记录，请刷新。");
        }
    }

    private void RefreshMcpGroupPickerLabels()
    {
        if (McpGroupPicker.ItemsSource is not IEnumerable<McpGroupOption> existing) return;
        var prev = McpGroupPicker.SelectedItem as McpGroupOption;
        var refreshed = existing.Select(o => o.IsAll ? o with { Name = L.T("全部分组") }
            : o.IsUngrouped ? o with { Name = L.T("未分组") }
            : o).ToList();
        if (refreshed.Count == 0) return;
        bindingMcpGroups = true;
        McpGroupPicker.ItemsSource = refreshed;
        McpGroupPicker.SelectedItem = refreshed.FirstOrDefault(o =>
            prev != null && o.IsAll == prev.IsAll && o.IsUngrouped == prev.IsUngrouped &&
            string.Equals(o.Id, prev.Id, StringComparison.Ordinal))
            ?? refreshed[0];
        bindingMcpGroups = false;
    }

    private void McpGroupChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!bindingMcpGroups && IsInitialized) ApplyMcpGroupFilter();
    }

    private void ApplyMcpGroupFilter()
    {
        var selected = McpGroupPicker.SelectedItem as McpGroupOption;
        var isAll = selected == null || selected.IsAll;
        List<Permission> visible;
        if (isAll)
            visible = allMeetingPermissions;
        else if (selected!.IsUngrouped)
            visible = allMeetingPermissions.Where(p => p.GroupId == null).ToList();
        else
            visible = allMeetingPermissions.Where(p => string.Equals(p.GroupId, selected.Id, StringComparison.Ordinal)).ToList();
        Meetings.ItemsSource = visible;
        var hasItems = visible.Count > 0;
        CheckGroupBtn.IsEnabled = hasItems;
        UncheckGroupBtn.IsEnabled = hasItems;
        UpdateMcpBatchButtonLabels(isAll);
    }

    private void UpdateMcpBatchButtonLabels(bool isAll)
    {
        UiText.Set(CheckGroupBtn, "Content", () => L.T(isAll ? "全部勾选" : "勾选本组"));
        UiText.Set(UncheckGroupBtn, "Content", () => L.T(isAll ? "全部取消" : "取消本组"));
    }

    private void SetCurrentMcpGroupGranted(bool granted)
    {
        if (Meetings.ItemsSource is not IEnumerable<Permission> visible) return;
        int changed = 0;
        foreach (var item in visible)
        {
            if (item.Granted != granted)
            {
                item.Granted = granted;
                changed++;
            }
        }
        if (changed > 0)
        {
            var isAll = McpGroupPicker.SelectedItem is not McpGroupOption opt || opt.IsAll;
            Tell(isAll
                ? (granted ? "已勾选全部会议，请点「保存授权」生效。" : "已取消全部会议，请点「保存授权」生效。")
                : (granted ? "已勾选本组会议，请点「保存授权」生效。" : "已取消本组会议，请点「保存授权」生效。"));
        }
    }

    private void CheckMcpGroup(object sender, RoutedEventArgs e) => SetCurrentMcpGroupGranted(true);
    private void UncheckMcpGroup(object sender, RoutedEventArgs e) => SetCurrentMcpGroupGranted(false);

    private void CopyMcpConfig(object sender, RoutedEventArgs e)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) { Tell("无法获取当前程序路径。"); return; }
            var json = MeetingMcp.BuildClientConfigJson(exe, Paths.Roaming);
            Clipboard.SetDataObject(json, true);
            Tell("已复制 mcp.json 配置，可直接粘贴到客户端 MCP 设置。");
        }
        catch { Tell("复制失败，请手动复制上方命令。"); }
    }

    private void Grant(object sender, RoutedEventArgs e)
    {
        if (!permissionsLoaded) return;
        var ids = allMeetingPermissions.Where(m => m.Granted).Select(m => m.Id).ToArray();
        var memoryIds = allMemoryPermissions.Where(g => g.Granted).Select(g => g.Id).ToArray();
        if ((ids.Length > 0 || memoryIds.Length > 0) && !Dialog.Confirm(this, L.T("保存授权"),
            L.F("允许 MCP 只读查询所选的 {0} 场会议和 {1} 个项目记忆分组（不含客户名、微信和个人备注）？", ids.Length, memoryIds.Length)))
            return;
        SavePermissions(ids, memoryIds);
    }
    private void Revoke(object sender, RoutedEventArgs e) => SavePermissions([], []);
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
        catch { Tell("无法保存设置，请检查磁盘空间和权限。"); }
        finally
        {
            LoadPermissions();
            if (saved && permissionsLoaded) Tell("已保存");
        }
    }
}

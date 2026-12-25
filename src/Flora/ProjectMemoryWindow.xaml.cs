using System.Windows;
using System.Windows.Controls;
using Flora.Localization;

namespace Flora.App;

public partial class ProjectMemoryWindow : Window
{
    private sealed record CustomerOption(string? Value, string Label);

    private readonly SessionStore store;
    private readonly ProjectMemory memory = new(Paths.Roaming);
    private SessionGroup? group;
    private ProjectNote[] allNotes = [];
    private ProjectNote? editing;
    private bool binding, readable;

    internal ProjectMemoryWindow(AppModel model, string? groupId = null, Evidence? seed = null)
        : this(model, groupId, chooseFirst: seed == null && groupId == null)
    {
        if (seed != null && readable && (GroupExists || group == null))
        {
            Category.SelectedIndex = seed.Kind == EvidenceKind.Decision ? (int)MemoryKind.Decision : 0;
            Body.Text = ClipExcerpt(seed.Text, 400);
            var kind = L.T(seed.Kind switch
            {
                EvidenceKind.Decision => "决定 · 纪要推断", EvidenceKind.Task => "待办 · 纪要推断",
                EvidenceKind.Revision => "微信 · 可能修订", EvidenceKind.Message => "微信原文", _ => "会议原话"
            });
            string time = seed.Meeting == null ? "" : $"{seed.LocalTime:yyyy-MM-dd HH:mm:ss} · ";
            Origin.Text = ClipExcerpt($"{kind} · {time}{seed.Source}", 180);
            if (GroupExists) Tell("已填入来源摘录，请核对后保存。");
        }
    }

    private ProjectMemoryWindow(AppModel model, string? groupId, bool chooseFirst)
    {
        store = model.Store;
        InitializeComponent();
        model.FollowCaptureSetting(this);
        Icon = Icons.Mark(64, false);
        Reload(groupId, chooseFirst: chooseFirst);
        Closing += (_, e) => e.Cancel = !CanLeave();
    }

    internal static ProjectMemoryWindow ForUpdate(AppModel model, ProjectNote prior, string proposedText,
        string proposedSource, string? diffSummary = null)
    {
        ArgumentNullException.ThrowIfNull(prior);
        var window = new ProjectMemoryWindow(model, prior.GroupId, chooseFirst: false);
        window.ApplyUpdateDraft(prior, proposedText, proposedSource, diffSummary);
        return window;
    }

    internal static ProjectMemoryWindow ForDraft(AppModel model, string? groupId, MemoryKind kind,
        string text, string source, string? banner = null)
    {
        var window = new ProjectMemoryWindow(model, groupId, chooseFirst: false);
        window.ApplyDraft(kind, text, source, banner);
        return window;
    }

    internal static string[] DistinctCustomers(IEnumerable<ProjectNote> notes) =>
        notes.Select(n => n.Customer.Trim())
            .Where(c => c.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(c => c, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(c => c, StringComparer.Ordinal)
            .ToArray();

    internal static bool MatchesFilter(ProjectNote note, string? customer, string? query)
    {
        if (!string.IsNullOrEmpty(customer) && !string.Equals(note.Customer, customer, StringComparison.Ordinal))
            return false;
        var q = (query ?? "").Trim();
        if (q.Length == 0) return true;
        return note.Text.Contains(q, StringComparison.OrdinalIgnoreCase)
            || note.Source.Contains(q, StringComparison.OrdinalIgnoreCase)
            || note.Customer.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    internal static ProjectNote[] FilterNotes(IEnumerable<ProjectNote> notes, string? customer, string? query) =>
        notes.Where(n => MatchesFilter(n, customer, query)).ToArray();

    // Excerpt appends an ellipsis beyond the requested length.
    private static string ClipExcerpt(string text, int limit) =>
        text.Length <= limit ? text : Evidence.Excerpt(text, "", limit - 1);

    private string? SelectedCustomer => (CustomerFilter.SelectedItem as CustomerOption)?.Value;
    private bool GroupExists => group != null && store.Groups.Any(g => g.Id == group.Id);

    private void Tell(string message) => UiText.Set(Notice, "Text", () => L.T(message));

    private void ShowDiffHint(string title, string? summary, string? priorText)
    {
        UiText.Set(DiffTitle, "Text", () => L.T(title));
        var cleanSummary = (summary ?? "").Trim();
        DiffSummary.Text = cleanSummary;
        DiffSummary.Visibility = cleanSummary.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var cleanPrior = (priorText ?? "").Trim();
        DiffPrior.Text = cleanPrior;
        DiffPriorLabel.Visibility = DiffPrior.Visibility = cleanPrior.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        DiffHint.Visibility = Visibility.Visible;
    }

    private void ClearDiffHint()
    {
        DiffHint.Visibility = Visibility.Collapsed;
        DiffSummary.Text = DiffPrior.Text = "";
        DiffSummary.Visibility = DiffPriorLabel.Visibility = DiffPrior.Visibility = Visibility.Collapsed;
    }

    private void ApplyUpdateDraft(ProjectNote prior, string proposedText, string proposedSource, string? diffSummary)
    {
        if (!readable) return;
        var latest = allNotes.FirstOrDefault(n => n.Id == prior.Id);
        if (!GroupExists)
        {
            if (latest != null)
            {
                binding = true;
                Entries.SelectedItem = latest;
                binding = false;
                Edit(latest);
                Entries.ScrollIntoView(latest);
            }
            Tell(group != null
                ? "分组已移除。这里仅能查看或删除已有记忆。"
                : "所属分组已移除，请先新建或选择分组。");
            return;
        }
        var text = (proposedText ?? "").Trim();
        var source = (proposedSource ?? "").Trim();
        if (latest != null)
        {
            binding = true;
            Entries.SelectedItem = latest;
            binding = false;
            Edit(latest);
            if (text.Length > 0) Body.Text = ClipExcerpt(text, 400);
            if (source.Length > 0) Origin.Text = ClipExcerpt(source, 180);
            ShowDiffHint("检测到项目变更 · 请核对原记录后点击「确认保存」", diffSummary, latest.Text);
            Entries.ScrollIntoView(latest);
            Tell("已预填变更草稿，请核对后点击「确认保存」。");
            return;
        }

        binding = true;
        Entries.SelectedItem = null;
        binding = false;
        Edit(null);
        Category.SelectedIndex = Enum.IsDefined(prior.Kind) ? (int)prior.Kind : (int)MemoryKind.Requirement;
        CustomerBox.Text = ClipExcerpt(prior.Customer.Trim(), 80);
        Body.Text = ClipExcerpt(text.Length > 0 ? text : prior.Text.Trim(), 400);
        Origin.Text = ClipExcerpt(source.Length > 0 ? source : prior.Source.Trim(), 180);
        ShowDiffHint("原项目记忆已删除 · 已自动切换为新建模式", diffSummary, prior.Text);
        Tell("原记录已删除，已降级为新建记忆草稿，请核对后点击「确认保存」。");
    }

    private void ApplyDraft(MemoryKind kind, string text, string source, string? banner)
    {
        if (!readable) return;
        if (group != null && !GroupExists)
        {
            Tell("分组已移除。这里仅能查看或删除已有记忆。");
            return;
        }
        binding = true;
        Entries.SelectedItem = null;
        binding = false;
        Edit(null);
        Category.SelectedIndex = Enum.IsDefined(kind) ? (int)kind : (int)MemoryKind.Requirement;
        Body.Text = ClipExcerpt((text ?? "").Trim(), 400);
        Origin.Text = ClipExcerpt((source ?? "").Trim(), 180);
        if (!string.IsNullOrWhiteSpace(banner))
            ShowDiffHint("预填记忆草稿 · 请核对后点击「确认保存」", banner, priorText: null);
        if (GroupExists)
            Tell("已填入草稿内容，请核对后点击「确认保存」。");
    }

    private bool Dirty => Body.Text.Trim() != (editing?.Text ?? "") || Origin.Text.Trim() != (editing?.Source ?? "") ||
        CustomerBox.Text.Trim() != (editing?.Customer ?? "") || (editing != null && Category.SelectedIndex != (int)editing.Kind);

    private bool CanLeave() => !Dirty || Dialog.Confirm(this, L.T("放弃未保存的修改？"),
        L.T("此操作会清空当前草稿。"), L.T("放弃修改"), danger: true);

    private void Reload(string? groupId, bool chooseFirst = false, bool keepDraft = false)
    {
        binding = true;
        var groups = store.Groups.ToList();
        try
        {
            foreach (string missing in memory.GroupIds().Except(groups.Select(g => g.Id)).ToArray())
                groups.Add(new SessionGroup(missing, L.F("已移除的分组 · {0}", missing[..Math.Min(8, missing.Length)])));
        }
        catch { Tell("无法读取本机记录，请刷新。"); }
        Project.ItemsSource = groups;
        var previousGroupId = group?.Id;
        group = groups.Find(g => g.Id == groupId) ?? (chooseFirst ? store.Groups.FirstOrDefault() : null);
        Project.SelectedItem = group;
        binding = false;
        LoadNotes(keepDraft: keepDraft, resetFilters: previousGroupId != group?.Id);
    }

    private void BindCustomers(string? preferredCustomer)
    {
        var options = new List<CustomerOption> { new(null, L.T("全部客户")) };
        foreach (var c in DistinctCustomers(allNotes))
            options.Add(new(c, c));
        CustomerFilter.ItemsSource = options;
        CustomerFilter.SelectedItem = options.FirstOrDefault(o => o.Value == preferredCustomer) ?? options[0];
    }

    private void ApplyFilter(string? selectId = null, bool preserveEditing = false)
    {
        var customer = SelectedCustomer;
        var query = MemoryQuery.Text;
        var filtered = FilterNotes(allNotes, customer, query);
        binding = true;
        Entries.ItemsSource = filtered;
        var targetId = selectId ?? (preserveEditing ? editing?.Id : (Entries.SelectedItem as ProjectNote)?.Id);
        Entries.SelectedItem = targetId == null ? null : filtered.FirstOrDefault(n => n.Id == targetId);
        binding = false;
        var filtering = !string.IsNullOrEmpty(customer) || !string.IsNullOrWhiteSpace(query);
        Empty.Visibility = filtered.Length == 0 && readable && group != null ? Visibility.Visible : Visibility.Collapsed;
        var hasNotes = allNotes.Length > 0;
        UiText.Set(Empty, "Text", () => hasNotes ? L.T("没有匹配的记忆。") : L.T("此分组还没有记忆。"));
        var shown = filtered.Length;
        var total = allNotes.Length;
        UiText.Set(CountLabel, "Text", () => filtering ? L.F("{0} / {1} 条记忆", shown, total) : L.F("{0} 条记忆", total));
    }

    private void LoadNotes(string? id = null, bool keepDraft = false, bool resetFilters = false)
    {
        ProjectNote[] rows = [];
        try
        {
            if (group != null) rows = memory.Read(group.Id);
            readable = true;
        }
        catch { readable = false; }
        allNotes = rows;
        var exists = group != null && store.Groups.Any(g => g.Id == group.Id);
        binding = true;
        if (resetFilters) MemoryQuery.Clear();
        BindCustomers(resetFilters ? null : SelectedCustomer);
        if (id != null && allNotes.FirstOrDefault(n => n.Id == id) is { } target)
        {
            if (!string.IsNullOrEmpty(SelectedCustomer) && !string.Equals(target.Customer, SelectedCustomer, StringComparison.Ordinal))
                CustomerFilter.SelectedIndex = 0;
            if (!MatchesFilter(target, SelectedCustomer, MemoryQuery.Text))
                MemoryQuery.Clear();
        }
        binding = false;
        ApplyFilter(selectId: id, preserveEditing: keepDraft);
        CustomerFilter.IsEnabled = MemoryQuery.IsEnabled = readable && group != null;
        SaveNote.IsEnabled = NewNote.IsEnabled = exists && readable;
        Editor.IsEnabled = readable && (exists || group == null);
        if (!keepDraft) Edit(Entries.SelectedItem as ProjectNote);
        else DeleteNote.IsEnabled = editing != null;
        if (!readable) Tell("无法读取本机记录，请刷新。");
        else if (group == null) Tell("请先新建或选择分组。");
        else if (!exists) Tell("分组已移除。这里仅能查看或删除已有记忆。");
        else
        {
            var name = group.Name;
            UiText.Set(Notice, "Text", () => L.F("当前分组 · {0}", name));
        }
    }

    private void Edit(ProjectNote? note)
    {
        editing = note;
        ClearDiffHint();
        Category.SelectedIndex = (int)(note?.Kind ?? MemoryKind.Requirement);
        Body.Text = note?.Text ?? "";
        Origin.Text = note?.Source ?? "";
        CustomerBox.Text = note?.Customer ?? "";
        DeleteNote.IsEnabled = note != null;
        UiText.Set(Mode, "Text", () => note == null ? L.T("新建记忆") :
            L.F("上次更新 · {0}", note.UpdatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm")));
        Form.ScrollToTop();
    }

    private void ProjectChanged(object sender, SelectionChangedEventArgs e)
    {
        if (binding || !IsInitialized) return;
        var selected = Project.SelectedItem as SessionGroup;
        // A new draft needs a destination. A saved memory can never be moved by changing the filter.
        bool keepDraft = editing == null && Dirty && selected != null && store.Groups.Any(g => g.Id == selected.Id);
        if (!keepDraft && !CanLeave())
        {
            binding = true;
            Project.SelectedItem = group;
            binding = false;
            return;
        }
        group = selected;
        LoadNotes(keepDraft: keepDraft, resetFilters: true);
    }

    private void CustomerFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (binding || !IsInitialized) return;
        ApplyFilter(preserveEditing: true);
    }

    private void MemoryQueryChanged(object sender, TextChangedEventArgs e)
    {
        if (binding || !IsInitialized) return;
        ApplyFilter(preserveEditing: true);
    }

    private void EntryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (binding || !IsInitialized) return;
        if (!CanLeave())
        {
            binding = true;
            Entries.SelectedItem = (Entries.ItemsSource as IEnumerable<ProjectNote>)?.FirstOrDefault(n => n.Id == editing?.Id);
            binding = false;
            return;
        }
        Edit(Entries.SelectedItem as ProjectNote);
    }

    private void AddGroupClick(object sender, RoutedEventArgs e)
    {
        if (editing != null && !CanLeave()) return;
        var dialog = new GroupNameWindow(store) { Owner = this };
        dialog.ShowDialog();
        if (dialog.Created is { } created) Reload(created.Id, keepDraft: editing == null);
    }

    private void RefreshClick(object sender, RoutedEventArgs e)
    {
        if (CanLeave()) Reload(group?.Id);
    }

    private void NewClick(object sender, RoutedEventArgs e)
    {
        if (!CanLeave()) return;
        binding = true;
        Entries.SelectedItem = null;
        binding = false;
        Edit(null);
        Body.Focus();
    }

    private void SaveClick(object sender, RoutedEventArgs e)
    {
        if (!readable || group == null || !store.Groups.Contains(group)) { Tell("请先新建或选择分组。"); return; }
        if (string.IsNullOrWhiteSpace(Body.Text)) { Tell("请填写记忆内容。"); return; }
        try
        {
            var saved = memory.Save(group.Id, (MemoryKind)Category.SelectedIndex, Body.Text, Origin.Text, editing, CustomerBox.Text);
            LoadNotes(saved.Id);
            if (readable)
            {
                Entries.ScrollIntoView(saved);
                Tell("已保存");
            }
        }
        catch (InvalidOperationException) { Tell("记录已变化或重复，请核对后刷新。"); }
        catch { Tell("无法保存设置，请检查磁盘空间和权限。"); }
    }

    private void DeleteClick(object sender, RoutedEventArgs e)
    {
        if (editing == null || !Dialog.Confirm(this, L.T("删除这条项目记忆？"),
            L.T("仅删除本机记忆副本，原始来源不受影响。"), L.T("删除记忆"), danger: true)) return;
        try
        {
            memory.Remove(editing);
            Reload(group?.Id);
        }
        catch (InvalidOperationException) { Tell("记录已变化或重复，请核对后刷新。"); }
        catch { Tell("无法保存设置，请检查磁盘空间和权限。"); }
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();
}

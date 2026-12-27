using System.Windows;
using System.Windows.Controls;
using Flora.Localization;

namespace Flora.App.Workspaces.Knowledge;

/// Project Memory CRUD panel inside KnowledgeReviewWorkspace (replaces ProjectMemoryWindow).
public partial class ProjectMemoryPanel : UserControl
{
    private sealed record CustomerOption(string? Value, string Label);

    private readonly ProjectMemory memory = new(Paths.Roaming);
    private AppModel? model;
    private SessionGroup? group;
    private ProjectNote[] allNotes = [];
    private ProjectNote? editing;
    private bool binding;
    private bool readable;

    public ProjectMemoryPanel() => InitializeComponent();

    public void Bind(AppModel appModel, string? groupId = null, Evidence? seed = null)
    {
        model = appModel;
        Reload(groupId, chooseFirst: seed == null && groupId == null);
        if (seed != null && readable && (GroupExists || group == null))
        {
            CategoryBox.SelectedIndex = seed.Kind == EvidenceKind.Decision ? (int)MemoryKind.Decision : 0;
            BodyBox.Text = ClipExcerpt(seed.Text, 400);
            var kind = L.T(seed.Kind switch
            {
                EvidenceKind.Decision => "决定 · 纪要推断",
                EvidenceKind.Task => "待办 · 纪要推断",
                EvidenceKind.Revision => "微信 · 可能修订",
                EvidenceKind.Message => "微信原文",
                _ => "会议原话",
            });
            var time = seed.Meeting == null ? "" : $"{seed.LocalTime:yyyy-MM-dd HH:mm:ss} · ";
            OriginBox.Text = ClipExcerpt($"{kind} · {time}{seed.Source}", 180);
            if (GroupExists) Tell("已填入来源摘录，请核对后保存。");
        }
    }

    public void OpenForUpdate(AppModel appModel, ProjectNote prior, string proposedText, string proposedSource, string? diffSummary = null)
    {
        model = appModel;
        Reload(prior.GroupId, chooseFirst: false);
        if (!readable) return;
        var latest = allNotes.FirstOrDefault(n => n.Id == prior.Id);
        if (!GroupExists)
        {
            if (latest != null) { SelectEntry(latest); Edit(latest); }
            Tell("分组已移除。这里仅能查看或删除已有记忆。");
            return;
        }
        var text = (proposedText ?? "").Trim();
        var src = (proposedSource ?? "").Trim();
        if (latest != null)
        {
            SelectEntry(latest);
            Edit(latest);
            if (text.Length > 0) BodyBox.Text = ClipExcerpt(text, 400);
            if (src.Length > 0) OriginBox.Text = ClipExcerpt(src, 180);
            ShowDiffHint("检测到项目变更 · 请核对原记录后点击「确认保存」", diffSummary, latest.Text);
            Tell("已预填变更草稿，请核对后点击「确认保存」。");
            return;
        }
        SelectEntry(null);
        Edit(null);
        CategoryBox.SelectedIndex = Enum.IsDefined(prior.Kind) ? (int)prior.Kind : (int)MemoryKind.Requirement;
        CustomerBox.Text = ClipExcerpt(prior.Customer.Trim(), 80);
        BodyBox.Text = ClipExcerpt(text.Length > 0 ? text : prior.Text.Trim(), 400);
        OriginBox.Text = ClipExcerpt(src.Length > 0 ? src : prior.Source.Trim(), 180);
        ShowDiffHint("原项目记忆已删除 · 已自动切换为新建模式", diffSummary, prior.Text);
    }

    public void OpenForDraft(AppModel appModel, string? groupId, MemoryKind kind, string text, string source, string? banner = null)
    {
        model = appModel;
        Reload(groupId, chooseFirst: false);
        if (!readable) return;
        SelectEntry(null);
        Edit(null);
        CategoryBox.SelectedIndex = Enum.IsDefined(kind) ? (int)kind : (int)MemoryKind.Requirement;
        BodyBox.Text = ClipExcerpt((text ?? "").Trim(), 400);
        OriginBox.Text = ClipExcerpt((source ?? "").Trim(), 180);
        if (!string.IsNullOrWhiteSpace(banner))
            ShowDiffHint("预填记忆草稿 · 请核对后点击「确认保存」", banner, null);
    }

    private void SelectEntry(ProjectNote? note)
    {
        binding = true;
        Entries.SelectedItem = note;
        binding = false;
        if (note != null) Entries.ScrollIntoView(note);
    }

    private static string ClipExcerpt(string text, int limit) =>
        text.Length <= limit ? text : Evidence.Excerpt(text, "", limit - 1);

    private string? SelectedCustomer => (CustomerFilter.SelectedItem as CustomerOption)?.Value;
    private bool GroupExists => model != null && group != null && model.Store.Groups.Any(g => g.Id == group.Id);
    private void Tell(string key) => Notice.Text = L.T(key);

    private void ShowDiffHint(string title, string? summary, string? priorText)
    {
        DiffTitle.Text = L.T(title);
        DiffSummary.Text = (summary ?? "").Trim();
        DiffSummary.Visibility = DiffSummary.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        DiffPrior.Text = (priorText ?? "").Trim();
        DiffPriorLabel.Visibility = DiffPrior.Visibility = DiffPrior.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        DiffHint.Visibility = Visibility.Visible;
    }

    private void ClearDiffHint()
    {
        DiffHint.Visibility = Visibility.Collapsed;
        DiffSummary.Text = DiffPrior.Text = "";
    }

    private void Reload(string? groupId, bool chooseFirst = false, bool keepDraft = false)
    {
        if (model == null) return;
        binding = true;
        var groups = model.Store.Groups.ToList();
        try
        {
            foreach (var missing in memory.GroupIds().Except(groups.Select(g => g.Id)).ToArray())
                groups.Add(new SessionGroup(missing, L.F("已移除的分组 · {0}", missing[..Math.Min(8, missing.Length)])));
        }
        catch { Tell("无法读取本机记录，请刷新。"); }
        ProjectBox.ItemsSource = groups;
        var prevId = group?.Id;
        group = groups.Find(g => g.Id == groupId) ?? (chooseFirst ? model.Store.Groups.FirstOrDefault() : null);
        ProjectBox.SelectedItem = group;
        binding = false;
        LoadNotes(keepDraft: keepDraft, resetFilters: prevId != group?.Id);
    }

    private void BindCustomers(string? preferred)
    {
        var opts = new List<CustomerOption> { new(null, L.T("全部客户")) };
        foreach (var c in allNotes.Select(n => n.Customer.Trim()).Where(c => c.Length > 0).Distinct(StringComparer.Ordinal).OrderBy(c => c))
            opts.Add(new(c, c));
        CustomerFilter.ItemsSource = opts;
        CustomerFilter.SelectedItem = opts.FirstOrDefault(o => o.Value == preferred) ?? opts[0];
    }

    private void ApplyFilter(string? selectId = null, bool preserveEditing = false)
    {
        var customer = SelectedCustomer;
        var q = (MemoryQuery.Text ?? "").Trim();
        var filtered = allNotes.Where(n =>
            (string.IsNullOrEmpty(customer) || string.Equals(n.Customer, customer, StringComparison.Ordinal)) &&
            (q.Length == 0 || n.Text.Contains(q, StringComparison.OrdinalIgnoreCase) || n.Source.Contains(q, StringComparison.OrdinalIgnoreCase) || n.Customer.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        binding = true;
        Entries.ItemsSource = filtered;
        var targetId = selectId ?? (preserveEditing ? editing?.Id : (Entries.SelectedItem as ProjectNote)?.Id);
        Entries.SelectedItem = targetId == null ? null : filtered.FirstOrDefault(n => n.Id == targetId);
        binding = false;
        Empty.Visibility = filtered.Length == 0 && readable && group != null ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = allNotes.Length > 0 ? L.T("没有匹配的记忆。") : L.T("此分组还没有记忆。");
        CountLabel.Text = filtered.Length == allNotes.Length ? L.F("{0} 条记忆", allNotes.Length) : L.F("{0} / {1} 条记忆", filtered.Length, allNotes.Length);
    }

    private void LoadNotes(string? id = null, bool keepDraft = false, bool resetFilters = false)
    {
        if (model == null) return;
        ProjectNote[] rows = [];
        try { if (group != null) rows = memory.Read(group.Id); readable = true; }
        catch { readable = false; }
        allNotes = rows;
        var exists = GroupExists;
        binding = true;
        if (resetFilters) MemoryQuery.Clear();
        BindCustomers(resetFilters ? null : SelectedCustomer);
        binding = false;
        ApplyFilter(selectId: id, preserveEditing: keepDraft);
        CustomerFilter.IsEnabled = MemoryQuery.IsEnabled = readable && group != null;
        SaveBtn.IsEnabled = NewNoteBtn.IsEnabled = exists && readable;
        EditorCard.IsEnabled = readable && (exists || group == null);
        if (!keepDraft) Edit(Entries.SelectedItem as ProjectNote);
        else DeleteBtn.IsEnabled = editing != null;
        Tell(!readable ? "无法读取本机记录，请刷新。" : group == null ? "请先新建或选择分组。" : !exists ? "分组已移除。这里仅能查看或删除已有记忆。" : L.F("当前分组 · {0}", group.Name));
    }

    private void Edit(ProjectNote? note)
    {
        editing = note;
        ClearDiffHint();
        CategoryBox.SelectedIndex = (int)(note?.Kind ?? MemoryKind.Requirement);
        BodyBox.Text = note?.Text ?? "";
        OriginBox.Text = note?.Source ?? "";
        CustomerBox.Text = note?.Customer ?? "";
        DeleteBtn.IsEnabled = note != null;
        ModeText.Text = note == null ? L.T("新建记忆") : L.F("上次更新 · {0}", note.UpdatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
        FormScroll.ScrollToTop();
    }

    private void Project_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (binding || !IsLoaded) return;
        group = ProjectBox.SelectedItem as SessionGroup;
        LoadNotes(resetFilters: true);
    }

    private void CustomerFilter_Changed(object sender, SelectionChangedEventArgs e) { if (!binding && IsLoaded) ApplyFilter(preserveEditing: true); }
    private void MemoryQuery_Changed(object sender, TextChangedEventArgs e) { if (!binding && IsLoaded) ApplyFilter(preserveEditing: true); }
    private void Entry_Changed(object sender, SelectionChangedEventArgs e) { if (!binding && IsLoaded) Edit(Entries.SelectedItem as ProjectNote); }
    private void Refresh_Click(object sender, RoutedEventArgs e) => Reload(group?.Id);
    private void New_Click(object sender, RoutedEventArgs e) { SelectEntry(null); Edit(null); BodyBox.Focus(); }

    private void AddGroup_Click(object sender, RoutedEventArgs e)
    {
        if (model == null) return;
        var name = Dialog.Prompt(Window.GetWindow(this), L.T("新建分组"), L.T("分组名称"), placeholder: L.T("例如：项目周会、客户沟通"), confirmText: L.T("创建分组"),
            validate: v => v.Length == 0 ? L.T("请输入分组名称") : model.Store.Groups.Any(g => string.Equals(g.Name, v, StringComparison.OrdinalIgnoreCase)) ? L.T("分组名称已存在") : null);
        if (name == null) return;
        var created = model.Store.CreateGroup(name);
        Reload(created.Id, keepDraft: editing == null);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (model == null || !readable || group == null || !model.Store.Groups.Contains(group)) { Tell("请先新建或选择分组。"); return; }
        if (string.IsNullOrWhiteSpace(BodyBox.Text)) { Tell("请填写记忆内容。"); return; }
        try
        {
            var saved = memory.Save(group.Id, (MemoryKind)CategoryBox.SelectedIndex, BodyBox.Text, OriginBox.Text, editing, CustomerBox.Text);
            LoadNotes(saved.Id);
            Tell("已保存");
        }
        catch { Tell("保存失败，请检查数据目录权限或是否重复。"); }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (editing == null || !Dialog.Confirm(Window.GetWindow(this), L.T("删除这条项目记忆？"), L.T("仅删除本机记忆副本，原始来源不受影响。"), L.T("删除记忆"), danger: true)) return;
        try { memory.Remove(editing); Reload(group?.Id); }
        catch { Tell("删除失败，请刷新后重试。"); }
    }
}

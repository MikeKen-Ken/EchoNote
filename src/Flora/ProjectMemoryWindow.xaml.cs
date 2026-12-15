using System.Windows;
using System.Windows.Controls;
using Flora.Localization;

namespace Flora.App;

public partial class ProjectMemoryWindow : Window
{
    private readonly SessionStore store;
    private readonly ProjectMemory memory = new(Paths.Roaming);
    private SessionGroup? group;
    private ProjectNote? editing;
    private bool binding, readable;

    internal ProjectMemoryWindow(AppModel model, string? groupId = null, Evidence? seed = null)
    {
        store = model.Store;
        InitializeComponent();
        model.FollowCaptureSetting(this);
        Icon = Icons.Mark(64, false);
        Reload(groupId, chooseFirst: seed == null && groupId == null);
        if (seed != null)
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
            if (readable && group != null) Tell("已填入来源摘录，请核对后保存。");
        }
        Closing += (_, e) => e.Cancel = !CanLeave();
    }

    // Excerpt appends an ellipsis beyond the requested length.
    private static string ClipExcerpt(string text, int limit) =>
        text.Length <= limit ? text : Evidence.Excerpt(text, "", limit - 1);

    private void Tell(string message) => UiText.Set(Notice, "Text", () => L.T(message));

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
        group = groups.Find(g => g.Id == groupId) ?? (chooseFirst ? store.Groups.FirstOrDefault() : null);
        Project.SelectedItem = group;
        binding = false;
        LoadNotes(keepDraft: keepDraft);
    }

    private void LoadNotes(string? id = null, bool keepDraft = false)
    {
        ProjectNote[] rows = [];
        try
        {
            if (group != null) rows = memory.Read(group.Id);
            readable = true;
        }
        catch { readable = false; }
        var exists = group != null && store.Groups.Any(g => g.Id == group.Id);
        binding = true;
        Entries.ItemsSource = rows;
        Entries.SelectedItem = rows.FirstOrDefault(n => n.Id == id);
        binding = false;
        Empty.Visibility = rows.Length == 0 && readable && group != null ? Visibility.Visible : Visibility.Collapsed;
        UiText.Set(CountLabel, "Text", () => L.F("{0} 条记忆", rows.Length));
        SaveNote.IsEnabled = NewNote.IsEnabled = exists && readable;
        Editor.IsEnabled = readable && (exists || group == null);
        if (!keepDraft) Edit(Entries.SelectedItem as ProjectNote);
        else DeleteNote.IsEnabled = false;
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
        LoadNotes(keepDraft: keepDraft);
    }

    private void EntryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (binding || !IsInitialized) return;
        if (!CanLeave())
        {
            binding = true;
            Entries.SelectedItem = editing;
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

using Flora.Localization;
using System.Windows;
using System.Windows.Controls;

namespace Flora.App;

public partial class ProjectContextPicker : Window
{
    private readonly AppModel model;
    private readonly ProjectMemory memory = new(Paths.Roaming);
    private sealed record Row(string Label, ProjectNote Note);
    public ProjectNote[] Selected { get; private set; } = [];
    private string? GroupId => Groups.SelectedValue as string;

    public ProjectContextPicker(AppModel model, string? groupId = null)
    {
        this.model = model;
        InitializeComponent();
        model.FollowCaptureSetting(this);
        Bind(groupId);
    }

    private void Bind(string? id)
    {
        var groups = model.Store.Groups;
        Groups.ItemsSource = groups;
        Groups.SelectedItem = groups.FirstOrDefault(g => g.Id == id) ?? groups.FirstOrDefault();
        LoadRows();
    }

    private void GroupChanged(object sender, SelectionChangedEventArgs e) => LoadRows();

    private void LoadRows()
    {
        Entries.ItemsSource = null;
        try
        {
            var notes = GroupId is { } group ? memory.Read(group) : [];
            Entries.ItemsSource = notes.Select(n => new Row(string.Join(" · ", new[]
            {
                L.T(n.Kind switch { MemoryKind.Decision => "决定", MemoryKind.Preference => "客户偏好",
                    MemoryKind.Constraint => "约束", _ => "需求" }),
                n.Customer, n.UpdatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
            }.Where(t => t.Length > 0)), n)).ToArray();
            ShowCount();
        }
        catch
        {
            Choose.IsEnabled = false;
            UiText.Set(Status, "Text", () => L.T("项目记忆读取失败，请检查本地文件。"));
        }
    }

    private void ShowCount()
    {
        int count = Entries.SelectedItems.Count;
        Choose.IsEnabled = count is > 0 and <= ProjectContext.Limit;
        bool empty = Entries.Items.Count == 0;
        UiText.Set(Status, "Text", () => empty ? L.T("还没有记录。请先在「管理项目记忆」中添加。")
            : L.F("已选 {0} / {1} 条。再次点击可取消选择。", count, ProjectContext.Limit));
    }

    private void SelectionChangedHandler(object sender, SelectionChangedEventArgs e) => ShowCount();

    private void Manage_Click(object sender, RoutedEventArgs e)
    {
        var id = GroupId;
        var panel = new Workspaces.Knowledge.ProjectMemoryPanel();
        panel.Bind(model, id);
        var host = new DetachedHostWindow(model, L.T("项目记忆"), panel, isPrivacySensitive: true) { Owner = this };
        host.ShowDialog();
        Bind(id);
    }

    internal bool TakeSelection()
    {
        var notes = Entries.SelectedItems.Cast<Row>().Select(row => row.Note).ToArray();
        if (notes.Length == 0 || notes.Any(n => n.GroupId != GroupId)) return false;
        if (!ProjectContext.IsCurrent(memory, model.Store, notes))
        {
            LoadRows();
            UiText.Set(Status, "Text", () => L.T("项目资料已变更，请重新选择。"));
            return false;
        }
        Selected = notes;
        return true;
    }

    private void Choose_Click(object sender, RoutedEventArgs e)
    {
        if (TakeSelection()) DialogResult = true;
    }
}

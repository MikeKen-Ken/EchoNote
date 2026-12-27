using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Flora.Localization;

namespace Flora.App.Workspaces.Knowledge;

/// Daily / Weekly cross-meeting & WeChat review report (absorbs ResearchWindow Tab 2).
public partial class ReviewReportPanel : UserControl
{
    public sealed record ReportRow(string Label, string Detail, Evidence? Source);

    private readonly ResearchBook book = new(Paths.Roaming);
    private AppModel? model;
    private Func<IReadOnlyList<WeChatMessage>>? getMessages;
    private Func<Evidence, bool>? onOpenEvidence;

    public ReviewReportPanel()
    {
        InitializeComponent();
        DayPicker.SelectedDate = DateTime.Today;
    }

    public void Bind(AppModel appModel, Func<IReadOnlyList<WeChatMessage>> messagesProvider, Func<Evidence, bool> openEvidence)
    {
        model = appModel;
        getMessages = messagesProvider;
        onOpenEvidence = openEvidence;
        GroupFilterBox.ItemsSource = appModel.Store.Groups;
        if (GroupFilterBox.SelectedItem == null && appModel.Store.Groups.Count > 0)
            GroupFilterBox.SelectedIndex = 0;
    }

    private void Daily_Click(object sender, RoutedEventArgs e) => BuildReport(week: false);
    private void Weekly_Click(object sender, RoutedEventArgs e) => BuildReport(week: true);

    private void BuildReport(bool week)
    {
        if (model == null) return;
        var (start, end) = ResearchBook.Period(DayPicker.SelectedDate ?? DateTime.Today, week);
        var scoped = ScopedCheck.IsChecked == true && GroupFilterBox.SelectedItem is SessionGroup;
        var group = GroupFilterBox.SelectedItem as SessionGroup;
        var data = book.Read();
        var marks = new ConversationShelf(Paths.Roaming).Read();
        var groups = model.Store.ExportOrganizationSnapshot().Sessions.ToDictionary(x => x.Key, x => x.Value.GroupId);

        var entries = new List<Evidence>();
        foreach (var s in model.Store.All)
        {
            if (scoped && groups.GetValueOrDefault(s.Id) != group!.Id) continue;
            if (model.Store.Snapshot(s.Id) is { } snap)
                entries.AddRange(Evidence.From(snap));
        }
        foreach (var m in getMessages?.Invoke() ?? [])
        {
            var e = Evidence.From(m);
            var g = data.ChatProjects.GetValueOrDefault(e.Key) ?? marks.GetValueOrDefault(m.ConversationId)?.Group;
            if (!scoped || g == group!.Id) entries.Add(e);
        }

        var items = entries.Where(e => e.LocalTime >= start && e.LocalTime < end).OrderBy(e => e.LocalTime).ToList();
        var tasks = ResearchBook.Review(data.Actions, start, end, items.Select(x => x.Key).ToHashSet(),
            scoped ? entries.Select(x => x.Key).ToHashSet() : null);
        var recorded = tasks.SelectMany(a => a.Sources).ToHashSet();
        var changes = items.Where(e => e.Kind == EvidenceKind.Revision).ToArray();
        var summary = items.Where(e => e.Kind is EvidenceKind.Task or EvidenceKind.Decision && !recorded.Contains(e.Key));

        PeriodText.Text = $"{start:d} – {end.AddTicks(-1):d}   " + (scoped ? group!.Name : L.T("全部项目"))
            + "   " + L.F("待办 {0} · 已完成 {1} · 可能修订 {2}", tasks.Length, tasks.Count(a => a.State == ActionState.Done), changes.Length);

        var rows = new List<ReportRow>();
        foreach (var a in tasks)
            rows.Add(new ReportRow(L.T(a.State switch { ActionState.Done => "已完成", ActionState.Changed => "已变更", _ => "待处理" }) + (a.Owner.Length > 0 ? $" · {a.Owner}" : ""), a.Title, null));
        foreach (var e in summary.Concat(changes.Where(c => !recorded.Contains(c.Key))))
            rows.Add(new ReportRow($"{e.LocalTime:yyyy-MM-dd HH:mm} · {e.Source}", e.Text, e));
        ReportList.ItemsSource = rows;
    }

    private void Report_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ReportList.SelectedItem is ReportRow { Source: { } entry })
            onOpenEvidence?.Invoke(entry);
    }
}

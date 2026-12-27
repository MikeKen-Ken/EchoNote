using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Flora.Localization;

namespace Flora.App.Workspaces.Proactive;

public partial class ConsistencyRadarCard : UserControl
{
    public sealed class AlertVM
    {
        public required RadarAlert Alert { get; init; }
        public string Id => Alert.Id;
        public string ConflictReason => Alert.ConflictReason;
        public string CurrentLine => L.F("本场 {0}：{1}", TranscriptExport.Clock(Alert.CurrentAt), Alert.CurrentQuote);
        public string PriorSourceLine => Alert.PriorAt is { } at
            ? L.F("历史对照 · {0} ({1})", Alert.PriorSessionTitle, TranscriptExport.Clock(at))
            : L.F("历史对照 · {0}", Alert.PriorSessionTitle);
        public string PriorQuote => Alert.PriorQuote;
    }

    private readonly ObservableCollection<AlertVM> alerts = [];
    private AppModel? model;

    public bool HasAlerts => alerts.Count > 0;

    public ConsistencyRadarCard()
    {
        InitializeComponent();
        AlertList.ItemsSource = alerts;
    }

    public void Bind(AppModel appModel) => model = appModel;

    public void SetAlerts(IReadOnlyList<RadarAlert> items)
    {
        alerts.Clear();
        foreach (var item in items)
            alerts.Add(new AlertVM { Alert = item });
        HeaderTitle.Text = alerts.Count > 0
            ? L.F("口径冲突雷达 ({0})", alerts.Count)
            : L.T("口径冲突雷达");
    }

    private void DismissAlert_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            model?.ConsistencyRadar.DismissAlert(id);
    }
}

using Flora.Localization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Flora.App;

public partial class SpeakerTimelineView : UserControl
{
    private Session? session;
    private IReadOnlyList<LineVM> lines = [];
    private int? revision;
    internal Func<string, string, double, bool>? Locate { get; set; }
    private sealed record Choice(SpeechTurn Turn, string Label);

    public SpeakerTimelineView() => InitializeComponent();

    internal void Show(Session? meeting, IReadOnlyList<LineVM> items)
    {
        if (session?.Id != meeting?.Id)
        {
            Timeline.IsExpanded = false;
            ClearChart();
        }
        session = meeting;
        lines = items;
        Visibility = meeting != null && items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (Timeline.IsExpanded) Refresh();
    }

    private void Expanded(object sender, RoutedEventArgs e) => Refresh();
    private void Collapsed(object sender, RoutedEventArgs e) => ClearChart();
    private void ClearChart()
    {
        revision = null;
        Lanes.Children.Clear();
        Turns.ItemsSource = null;
        Error.Visibility = Visibility.Collapsed;
    }

    private void Refresh()
    {
        if (session == null) return;
        var hash = new HashCode();
        hash.Add(L.Language);
        foreach (var line in session.Lines)
        {
            hash.Add(line.Id); hash.Add(line.T); hash.Add(line.End); hash.Add(line.Src);
            hash.Add(line.Voice); hash.Add(line.Speaker); hash.Add(line.ViaMicrophone);
        }
        foreach (var vm in lines) hash.Add(vm.Who);
        int next = hash.ToHashCode();
        if (next == revision) return;
        var previous = (Turns.SelectedItem as Choice)?.Turn.Id;
        ClearChart();
        revision = next;
        var tracks = SpeakerTimeline.Build(session);
        var lookup = lines.ToDictionary(vm => vm.Id);
        var choices = tracks.SelectMany(t => t.Turns).Where(t => lookup.ContainsKey(t.Id)).OrderBy(t => t.Start)
            .Select(t => new Choice(t, $"{TranscriptExport.Clock(t.Start)}  {lookup[t.Id].Who}  {Evidence.Excerpt(lookup[t.Id].Src, "", 72)}")).ToArray();
        Turns.ItemsSource = choices;
        Turns.SelectedIndex = choices.Length == 0 ? -1 : Math.Max(0, Array.FindIndex(choices, x => x.Turn.Id == previous));
        Go.IsEnabled = choices.Length > 0;
        double duration = Math.Max(1, choices.Select(c => c.Turn.End ?? c.Turn.Start).DefaultIfEmpty().Max());
        Until.Text = TranscriptExport.Clock(duration);
        var byId = choices.ToDictionary(x => x.Turn.Id);
        foreach (var track in tracks)
        {
            if (!lookup.TryGetValue(track.Turns[0].Id, out var speaker)) continue;
            var name = track.Key == "unknown" ? L.T("未区分的声音") : speaker.Who;
            var time = track.Seconds <= 0 ? L.T("时长未知") : track.HasMissingEnds
                ? L.F("已知 {0}", TranscriptExport.Clock(track.Seconds)) : TranscriptExport.Clock(track.Seconds);
            var label = new TextBlock { FontSize = 12, Margin = new Thickness(0, 5, 0, 2), Foreground = Theme.Ink,
                TextTrimming = TextTrimming.CharacterEllipsis };
            UiText.Set(label, "Text", () => L.F("{0} · {1} 句 · {2}", name, track.Turns.Length, time));
            Lanes.Children.Add(label);
            Lanes.Children.Add(BuildBar(track, duration, speaker.WhoBrush, byId));
        }
    }

    // A fixed number of time bins keeps long recordings bounded. Clicking a bin jumps to
    // its first overlapping utterance. The picker still contains every individual turn.
    private Grid BuildBar(SpeakerTrack track, double duration, Brush color, Dictionary<string, Choice> choices)
    {
        const int count = 36;
        var bins = new Choice?[count];
        int Bin(double t) => Math.Clamp((int)(t / duration * count), 0, count - 1);
        foreach (var turn in track.Turns)
        {
            if (!choices.TryGetValue(turn.Id, out var choice)) continue;
            var last = turn.End == null ? Bin(turn.Start) : Bin(Math.BitDecrement(turn.End.Value));
            for (int n = Bin(turn.Start); n <= last; n++) bins[n] ??= choice;
        }
        var bar = new Grid { Height = 20 };
        bar.SetResourceReference(BackgroundProperty, "FieldBg");
        for (var n = 0; n < count; n++) bar.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < count; i++)
        {
            if (bins[i] is not { } item) continue;
            int from = i;
            while (i + 1 < count && bins[i + 1] == item) i++;
            var segment = new Button { Style = null, Padding = new Thickness(0), BorderThickness = new Thickness(0),
                Background = color, MinWidth = 0, MinHeight = 0, ToolTip = item.Label, Cursor = System.Windows.Input.Cursors.Hand };
            System.Windows.Automation.AutomationProperties.SetName(segment, item.Label);
            Grid.SetColumn(segment, from);
            Grid.SetColumnSpan(segment, i - from + 1);
            segment.Click += (_, _) => { Turns.SelectedItem = item; Jump(item); };
            bar.Children.Add(segment);
        }
        return bar;
    }

    private void Go_Click(object sender, RoutedEventArgs e)
    {
        if (Turns.SelectedItem is Choice item) Jump(item);
    }

    private void Jump(Choice item)
    {
        var ok = session != null && Locate?.Invoke(session.Id, item.Turn.Id, item.Turn.Start) == true;
        Error.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
    }
}

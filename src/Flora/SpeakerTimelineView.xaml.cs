using Flora.Localization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Flora.App;

public partial class SpeakerTimelineView : UserControl
{
    internal const int MinBinCount = 60;
    internal const int MaxBinCount = 96;

    private Session? session;
    private IReadOnlyList<LineVM> lines = [];
    private int? revision;
    private double playheadSeconds = -1;
    private double timelineDuration = 1;
    private static readonly ControlTemplate PillSegmentTemplate = BuildPillSegmentTemplate();
    internal Func<string, string, double, bool>? Locate { get; set; }
    private sealed record Choice(SpeechTurn Turn, string Label);

    public SpeakerTimelineView() => InitializeComponent();

    internal static int ComputeBinCount(double durationSeconds) =>
        Math.Clamp((int)Math.Ceiling(Math.Max(1.0, durationSeconds) / 20.0), MinBinCount, MaxBinCount);

    internal void Show(Session? meeting, IReadOnlyList<LineVM> items)
    {
        if (session?.Id != meeting?.Id)
        {
            Timeline.IsExpanded = false;
            playheadSeconds = -1;
            ClearChart();
        }
        session = meeting;
        lines = items;
        Visibility = meeting != null && items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (Timeline.IsExpanded) Refresh();
    }

    internal void SetPlayhead(double positionSeconds, double totalDurationSeconds)
    {
        playheadSeconds = positionSeconds >= 0 && double.IsFinite(positionSeconds) ? positionSeconds : -1;
        if (totalDurationSeconds > 0 && double.IsFinite(totalDurationSeconds))
            timelineDuration = Math.Max(timelineDuration, totalDurationSeconds);
        UpdatePlayhead();
    }

    private void Expanded(object sender, RoutedEventArgs e) => Refresh();
    private void Collapsed(object sender, RoutedEventArgs e) => ClearChart();

    private void ClearChart()
    {
        revision = null;
        TickRuler.Children.Clear();
        TickRuler.ColumnDefinitions.Clear();
        Lanes.Children.Clear();
        Turns.ItemsSource = null;
        Error.Visibility = Visibility.Collapsed;
        PlayheadLine.Visibility = Visibility.Collapsed;
    }

    private void TimelineChartHost_SizeChanged(object sender, SizeChangedEventArgs e) => UpdatePlayhead();

    private void UpdatePlayhead()
    {
        if (!Timeline.IsExpanded || playheadSeconds < 0 || Lanes.Children.Count == 0 || TimelineChartHost.ActualWidth <= 0)
        {
            PlayheadLine.Visibility = Visibility.Collapsed;
            return;
        }
        var ratio = Math.Clamp(playheadSeconds / Math.Max(1.0, timelineDuration), 0.0, 1.0);
        var x = Math.Clamp(ratio * (TimelineChartHost.ActualWidth - PlayheadLine.Width), 0.0, Math.Max(0.0, TimelineChartHost.ActualWidth - PlayheadLine.Width));
        PlayheadLine.Height = Math.Max(0, TimelineChartHost.ActualHeight);
        Canvas.SetLeft(PlayheadLine, x);
        Canvas.SetTop(PlayheadLine, 0);
        PlayheadLine.Visibility = Visibility.Visible;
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
        timelineDuration = duration;
        Until.Text = TranscriptExport.Clock(duration);
        BuildTicks(duration);
        var byId = choices.ToDictionary(x => x.Turn.Id);
        var binCount = ComputeBinCount(duration);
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
            Lanes.Children.Add(BuildBar(track, duration, binCount, speaker.WhoBrush, byId));
        }
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(UpdatePlayhead));
    }

    private void BuildTicks(double duration)
    {
        TickRuler.Children.Clear();
        TickRuler.ColumnDefinitions.Clear();
        var stepSec = duration <= 120 ? 30.0 : duration <= 600 ? 60.0 : duration <= 1800 ? 300.0 : 600.0;
        var steps = Math.Max(2, Math.Min(12, (int)Math.Ceiling(duration / stepSec)));
        for (var i = 0; i < steps; i++)
        {
            TickRuler.ColumnDefinitions.Add(new ColumnDefinition());
            var tick = new Border
            {
                Width = 1,
                Height = i == 0 ? 7 : 4,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
            };
            tick.SetResourceReference(Border.BackgroundProperty, "Line");
            Grid.SetColumn(tick, i);
            TickRuler.Children.Add(tick);
        }
        var endTick = new Border { Width = 1, Height = 7, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
        endTick.SetResourceReference(Border.BackgroundProperty, "Line");
        Grid.SetColumn(endTick, steps - 1);
        TickRuler.Children.Add(endTick);
    }

    // Light track groove + 60–96 bounded interactive pill buttons with hover tooltip, keyboard Tab navigation & AutomationProperties.Name.
    private Grid BuildBar(SpeakerTrack track, double duration, int count, Brush color, Dictionary<string, Choice> choices)
    {
        var bins = new Choice?[count];
        int Bin(double t) => Math.Clamp((int)(t / duration * count), 0, count - 1);
        foreach (var turn in track.Turns)
        {
            if (!choices.TryGetValue(turn.Id, out var choice)) continue;
            var last = turn.End == null ? Bin(turn.Start) : Bin(Math.BitDecrement(turn.End.Value));
            for (int n = Bin(turn.Start); n <= last; n++) bins[n] ??= choice;
        }
        var host = new Grid { Height = 20 };
        var groove = new Border
        {
            Height = 6,
            CornerRadius = new CornerRadius(999),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        groove.SetResourceReference(Border.BackgroundProperty, "SurfaceAlt");
        host.Children.Add(groove);

        var bar = new Grid { Height = 14, VerticalAlignment = VerticalAlignment.Center };
        for (var n = 0; n < count; n++) bar.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < count; i++)
        {
            if (bins[i] is not { } item) continue;
            int from = i;
            while (i + 1 < count && bins[i + 1] == item) i++;
            var segment = new Button
            {
                Template = PillSegmentTemplate,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                Background = color,
                MinWidth = 0,
                MinHeight = 0,
                Margin = new Thickness(0.5, 0, 0.5, 0),
                IsTabStop = true,
                Focusable = true,
                ToolTip = item.Label,
                Cursor = Cursors.Hand,
            };
            AutomationProperties.SetName(segment, item.Label);
            Grid.SetColumn(segment, from);
            Grid.SetColumnSpan(segment, i - from + 1);
            segment.Click += (_, _) => { Turns.SelectedItem = item; Jump(item); };
            bar.Children.Add(segment);
        }
        host.Children.Add(bar);
        return host;
    }

    private static ControlTemplate BuildPillSegmentTemplate()
    {
        var template = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.Name = "pill";
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(999));
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
        bd.SetValue(Border.BorderBrushProperty, new DynamicResourceExtension("InkStrong"));
        bd.SetValue(Border.BorderThicknessProperty, new Thickness(0));
        template.VisualTree = bd;

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.84, "pill"));
        template.Triggers.Add(hover);

        var focused = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
        focused.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(1), "pill"));
        template.Triggers.Add(focused);

        template.Seal();
        return template;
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

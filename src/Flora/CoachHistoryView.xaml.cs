using Flora.Localization;
using System.Windows;
using System.Windows.Controls;

namespace Flora.App;

public partial class CoachHistoryView : UserControl
{
    private SessionStore? store;
    private string? id;
    private CoachHistory history = CoachHistory.Empty;
    private CoachEntryActions? current;
    private CoachEntry? brief;
    private bool replay;
    internal bool CanReplay => replay && id != null && store?.LiveId == null;
    internal Func<string, CoachEntry, bool, string?>? Open { get; set; }
    internal bool IsFavorite(string key) => history.Favorites.Contains(key);
    internal bool SetFavorite(string key, bool saved) => id != null && store?.SetCoachFavorite(id, key, saved) == true;
    internal string? Navigate(CoachEntry entry, bool play) =>
        id != null && history.Entries.Any(e => e.Id == entry.Id) && Open != null
            ? Open(id, entry, play) : "原话已删除或无法唯一定位。";

    internal void ShowLive(CoachEntryActions buttons, CoachBrief? result)
    {
        current = buttons;
        brief = result == null ? null : CoachEntry.From(result);
        BindLive();
    }

    private void BindLive() => current?.Bind(this, brief == null ? null : history.Entries.LastOrDefault(brief.SameContent));

    internal void AllowReplay(bool enabled)
    {
        if (replay == enabled) return;
        replay = enabled;
        Actions.Bind(this, (Entries.SelectedItem as Choice)?.Entry);
        BindLive();
    }

    internal bool SelectEntry(string key)
    {
        Reload();
        if (!history.Entries.Any(e => e.Id == key)) return false;
        Details.IsExpanded = true;
        Entries.SelectedItem = Entries.Items.OfType<Choice>().FirstOrDefault(c => c.Entry.Id == key);
        return Entries.SelectedItem != null;
    }

    private sealed record Choice(CoachEntry Entry)
    {
        public string Label => $"{TranscriptExport.Clock(Entry.At)}  {Entry.Focus}";
    }

    public CoachHistoryView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (store != null) store.CoachHistoryChanged += HistoryChanged;
            Reload();
        };
        Unloaded += (_, _) => { if (store != null) store.CoachHistoryChanged -= HistoryChanged; };
    }

    internal void ShowFor(SessionStore source, string? meeting)
    {
        if (store == source && id == meeting) return;
        if (IsLoaded && store != null) store.CoachHistoryChanged -= HistoryChanged;
        store = source;
        id = meeting;
        if (IsLoaded) store.CoachHistoryChanged += HistoryChanged;
        brief = null;
        replay = false;
        BindLive();
        Details.IsExpanded = false;
        Entries.ItemsSource = null;
        SaveMemoryBtn.Visibility = Visibility.Collapsed;
        history = CoachHistory.Empty;
        Visibility = Visibility.Collapsed;
        Reload();
    }

    private void HistoryChanged(string meeting)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => HistoryChanged(meeting)); return; }
        if (meeting == id) Reload();
    }

    private void Reload()
    {
        var next = id != null && store != null ? store.GetCoachHistory(id) : CoachHistory.Empty;
        if (ReferenceEquals(history, next)) return;
        var sameItems = history.Entries.SequenceEqual(next.Entries);
        history = next;
        Visibility = history.Entries.Count > 0 || history.Partial ? Visibility.Visible : Visibility.Collapsed;
        SaveWarning.Visibility = history.Pending || history.Partial ? Visibility.Visible : Visibility.Collapsed;
        Retry.Visibility = history.Pending || history.Partial ? Visibility.Visible : Visibility.Collapsed;
        UiText.Set(WarningText, "Text", () => history.Pending
            ? L.T("重点尚未写入磁盘，退出前请重试。") : L.T("部分重点记录未能读取。"));
        var last = history.Entries.LastOrDefault();
        Details.Visibility = last == null ? Visibility.Collapsed : Visibility.Visible;
        UiText.Set(Heading, "Text", () => L.F("重点记录 · {0} 条", history.Entries.Count));
        Latest.Text = last == null ? "" : new Choice(last).Label;
        Latest.ToolTip = last?.Focus;
        BindLive();
        if (!Details.IsExpanded) return;
        if (!sameItems) Populate();
        // A favorite-only update does not raise ComboBox.SelectionChanged.
        Actions.Bind(this, (Entries.SelectedItem as Choice)?.Entry);
    }

    private void Populate()
    {
        // New results must not move the item the user is reading.
        var prior = Entries.SelectedItem as Choice;
        var items = history.Entries.Reverse().Select(e => new Choice(e)).ToArray();
        Entries.ItemsSource = items;
        Entries.SelectedIndex = Math.Max(0, Array.FindIndex(items, c => c.Entry.Id == prior?.Entry.Id));
    }

    private void Details_Expanded(object sender, RoutedEventArgs e)
    {
        Latest.Visibility = Visibility.Collapsed;
        Populate();
        // On a short, stacked window the picker can fill the entire viewport.
        // Scroll on explicit expansion only, never when another analysis arrives.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (Details.IsExpanded && Actions.IsVisible) Actions.BringIntoView();
        });
    }

    private void Details_Collapsed(object sender, RoutedEventArgs e)
    {
        Latest.Visibility = Visibility.Visible;
        Entries.ItemsSource = null;
        SaveMemoryBtn.Visibility = Visibility.Collapsed;
    }

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (id != null) store?.RetryCoachHistory(id);
    }

    internal static string SourceLabel(bool mine, bool room, string time) =>
        mine ? L.F("我方原话 · {0}", time) : room ? L.F("现场原话 · {0}", time) : L.F("对方原话 · {0}", time);

    private void Chosen(object sender, SelectionChangedEventArgs e)
    {
        Fields.Children.Clear();
        var selected = Entries.SelectedItem as Choice;
        Actions.Bind(this, selected?.Entry);
        SaveMemoryBtn.Visibility = selected == null ? Visibility.Collapsed : Visibility.Visible;
        if (selected == null) return;
        var b = selected.Entry;
        Add(() => L.T("当前重点"), b.Focus);
        Add(() => b.FromMe ? L.T("下一步建议") : L.T("建议这样说"), b.Reply);
        Add(() => L.T("可能的诉求 · AI 推测"), b.Need);
        Add(() => L.T("需要留意"), b.Risk);
        Add(() => L.T("可以追问"), b.Question);
        Add(() => L.T("需求拆解"), b.Scope);
        Add(() => L.T("提到的验收条件"), b.Acceptance);
        Add(() => L.T("还需问清"), b.Missing);
        Add(() => L.T("可能有变更 · 待确认"), b.Difference);
        var time = TranscriptExport.Clock(b.At);
        Add(() => SourceLabel(b.FromMe, b.Room, time), b.Quote);
        void Add(Func<string> label, string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            var title = new TextBlock { FontWeight = FontWeights.SemiBold, FontSize = 12, Margin = new Thickness(0, 8, 0, 3), Foreground = Theme.Primary };
            UiText.Set(title, "Text", label);
            Fields.Children.Add(title);
            Fields.Children.Add(new SelectableText { Text = text, Foreground = Theme.Ink, FontSize = 14, IsReadOnly = true,
                BorderThickness = new Thickness(0), Background = System.Windows.Media.Brushes.Transparent, Padding = new Thickness(0) });
        }
    }

    private void SaveMemory_Click(object sender, RoutedEventArgs e)
    {
        if (App.Model is not { } appModel || id is not { } meetingId || Entries.SelectedItem is not Choice selected) return;
        var entry = selected.Entry;
        var activeStore = store ?? appModel.Store;
        var groupId = activeStore.GroupOf(meetingId);
        var session = activeStore.Get(meetingId);
        var title = session != null ? MainWindow.DisplayTitle(session) : "";
        var clock = TranscriptExport.Clock(entry.At);
        var summary = !string.IsNullOrWhiteSpace(entry.Difference) ? entry.Difference.Trim() : entry.Focus.Trim();
        var quote = entry.Quote.Trim();
        var draftText = string.IsNullOrWhiteSpace(quote) || string.Equals(summary, quote, StringComparison.Ordinal)
            ? summary
            : $"{summary}\n{L.T("原话")}：{quote}";
        var source = string.Join(" · ", new[]
        {
            L.T("重点记录"),
            session?.StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
            title,
            clock
        }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var kind = !string.IsNullOrWhiteSpace(entry.Difference) ? MemoryKind.Decision : MemoryKind.Requirement;
        var banner = !string.IsNullOrWhiteSpace(entry.Difference)
            ? L.F("来自重点记录的变更提示（{0}），请核对后点击「确认保存」。", clock)
            : L.F("来自会议重点记录（{0}），请核对后点击「确认保存」。", clock);
        var dialog = ProjectMemoryWindow.ForDraft(appModel, groupId, kind, draftText, source, banner);
        dialog.Owner = Window.GetWindow(this);
        dialog.ShowDialog();
    }
}

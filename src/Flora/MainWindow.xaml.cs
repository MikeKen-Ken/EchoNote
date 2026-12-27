using Flora.Localization;
using Flora.Sync;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace Flora.App;

/// The meeting records: every meeting with its notes and bilingual transcript. Rename, write the
/// notes again, export to Markdown, delete.
public partial class MainWindow : Window
{
    private readonly AppModel model;
    private readonly LineVMCollection lines = [];
    private readonly ICollectionView linesView;
    private readonly LineTimeList lineTimes;
    private string? selected;
    private bool refreshingList;
    private int searchRevision;
    /// A search hit: in the notes, a range of one of their text boxes; in the transcript (whose lines are
    /// only made while in view), the line, which of its two texts, and which hit in that text.
    private sealed record SearchMatch(SelectableText? Box, System.Windows.Documents.TextRange? Range, int Line = -1, bool InDst = false, int Nth = 0)
    {
        public bool Notes => Box != null;
    }
    private sealed class LineTimeList(ObservableCollection<LineVM> items) : IReadOnlyList<double>
    {
        public double this[int index] => items[index].T;
        public int Count => items.Count;
        public IEnumerator<double> GetEnumerator()
        {
            for (var i = 0; i < items.Count; i++) yield return items[i].T;
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
    private readonly List<SearchMatch> searchMatches = [];
    /// What the transcript's lines highlight as they come into view.
    private string highlighted = "";
    private int searchIndex = -1;
    private string appliedQuery = "";
    private string? appliedSession;
    private readonly System.Windows.Threading.DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly System.Windows.Threading.DispatcherTimer inMeetingSearchTimer = new() { Interval = TimeSpan.FromMilliseconds(140) };
    /// While a meeting runs the store changes several times a second (each line, each translation).
    /// Redrawing the list and the details for each kept the window busy most of the time and every
    /// click waited (issue #1): the list follows at most once a second, and not while minimised.
    private readonly System.Windows.Threading.DispatcherTimer listTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTime listShown;
    private bool listPending;
    /// What the notes on show were built from: unchanged, they aren't built again.
    private string? notesKey;
    private string? snapshotsKey;
    private string? snapshotsSessionId;
    private int snapshotsLoadVersion;
    private string? waitingNotesSessionId;
    private int glossaryRevision;
    private bool treeDirty = true;
    private bool liveOnlyPending;
    private bool todoBadgeDirty = true;
    private int todoBadgeVersion;
    private bool detailDirty;
    private int lastSessionCount;
    private string? lastLiveDetailSessionId;
    private long lastLiveDetailVersion = -1;
    private int lastLiveDetailLineCount = -1;
    private string? lastSelectedDetailSessionId;
    private long lastSelectedDetailVersion = -1;
    private long lastSelectedDetailNotesVersion = -1;
    private (string Current, SpeakerDisplayMode DefaultMode, string Language)? speakerDisplayBoxKey;
    private (SpeakerDisplayMode DefaultMode, string Language)? speakerDisplayItemsKey;
    private string? templateBoxItemsKey;
    private string? templateBoxSelectedId;
    private readonly Dictionary<(string SessionId, string SnapId, string FileName, DateTime MtimeUtc), System.Windows.Media.Imaging.BitmapSource?> snapshotCache = [];
    private readonly LocalAudioPlayer audioPlayer = new();
    private readonly SemaphoreSlim audioLoadGate = new(1, 1);
    private int audioLoadVersion;
    private string? audioSectionSessionId;
    private readonly System.Windows.Threading.DispatcherTimer audioTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private string? currentAudioPath;
    private bool draggingAudioSlider;
    private bool lineFilterStarredOnly;
    private string? lineFilterSpeaker;
    private string? lineSpeakerFilterKey;
    private bool fillingLineSpeakerFilter;
    private LineVM? editingLine;
    private bool editingLineNeedsInitialFocus;
    private string? playingLineId;
    private string? pendingPlayLineId;
    private double pendingPlayLineTargetT;
    private const double DefaultSidebarWidth = 268;
    private const double MinSidebarWidth = 200;
    private const double MaxSidebarWidth = 460;
    private bool sidebarCollapsed;
    private double savedSidebarWidth = DefaultSidebarWidth;
    private bool followupReturnToLive;
    private SnapshotLightboxWindow? lightboxWindow;
    private ScratchpadWindow? scratchpadWindow;
    private string? scratchpadSessionId;
    private bool manualSyncInFlight;
    private int dragOverlayGen;
    private bool dropping;
    private static readonly HashSet<string> SupportedDropMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".mp3", ".m4a", ".mp4", ".wma", ".aac", ".flac", ".wmv", ".avi", ".mov", ".mkv", ".webm",
    };
    private static readonly HashSet<string> SupportedInboxMediaExtensions = new(
        RecordingInbox.Formats.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(f => f.TrimStart('*')),
        StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> SupportedDropImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg",
    };
    private const long MaxDropImageBytes = 25L * 1024 * 1024;

    public MainWindow(AppModel model)
    {
        this.model = model;
        InitializeComponent();
        lineTimes = new LineTimeList(lines);
        linesView = CollectionViewSource.GetDefaultView(lines);
        linesView.Filter = FilterTranscriptLine;
        SourceInitialized += (_, _) => Native.InstallMeetingFocusHook(this);
        model.FollowCaptureSetting(this, RefreshCapture);
        if (model.Inbox != null)
        {
            model.Inbox.Queue.MediaReceived += MediaReceived;
            Closed += (_, _) => model.Inbox.Queue.MediaReceived -= MediaReceived;
        }
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); RefreshList(); };
        inMeetingSearchTimer.Tick += (_, _) => { inMeetingSearchTimer.Stop(); QueueSearch(); };
        listTimer.Tick += (_, _) => { listTimer.Stop(); RefreshList(); };
        audioTimer.Tick += (_, _) => RefreshAudioBar();
        audioPlayer.StateChanged += () => Dispatcher.BeginInvoke(RefreshAudioBar);
        Closed += (_, _) => { searchTimer.Stop(); inMeetingSearchTimer.Stop(); listTimer.Stop(); audioTimer.Stop(); audioPlayer.Dispose(); Theme.Changed -= OnThemeChanged; };
        Deactivated += (_, _) => HideDropOverlay();
        PreviewKeyDown += MainWindow_PreviewKeyDown;
        StateChanged += (_, _) => { if (WindowState != WindowState.Minimized && listPending) RefreshList(); };
        UiText.Set(this, "Title", () => L.F("{0} · 对话记录", L.T("拾声 · EchoNote")));
        Icon = Icons.Mark(64, false);
        Logo.Source = Icons.Mark(52, false);
        AppName.Text = Brand.Name;
        // Roomy by default, but never bigger than the screen it opens on.
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, area.Width * 0.92);
        Height = Math.Min(Height, area.Height * 0.92);
        LinesList.ItemsSource = linesView;
        savedSidebarWidth = AppSettings.ClampSidebarWidth(model.Settings.SidebarWidth);
        if (model.Settings.SidebarCollapsed)
        {
            sidebarCollapsed = true;
            SidebarPanel.Visibility = Visibility.Collapsed;
            SidebarCol.MinWidth = 0;
            SidebarCol.Width = new GridLength(0);
            SidebarSplitter.Visibility = Visibility.Collapsed;
            SidebarSplitterCol.Width = new GridLength(0);
        }
        else
        {
            SidebarCol.Width = new GridLength(savedSidebarWidth);
        }
        RecordPanes.SetSplitRatio(model.Settings.RecordSplitRatio);
        RecordPanes.SplitRatioChanged += ratio =>
        {
            model.Settings.RecordSplitRatio = AppSettings.ClampSplitRatio(ratio);
            model.SaveSettings();
        };
        audioPlayer.PlaybackRate = (float)AppSettings.ClampPlaybackRate(model.Settings.AudioPlaybackRate);
        UpdateAudioSpeedButton();
        SizeChanged += (_, _) => ClampSidebarToWindowWidth();
        AudioReplayBar.SizeChanged += (_, _) => UpdateAudioBarCompactLayout();
        FocusHistory.Open = OpenHighlight;
        SpeechTimeline.Locate = LocateTurn;
        PropertyChangedEventManager.AddHandler(L.Instance, LanguageChanged, "Item[]");
        Theme.Changed += OnThemeChanged;
        model.Store.Changed += StoreUpdated;
        model.StateChanged += StateUpdated;
        model.DisplaySettingsChanged += DisplaySettingsUpdated;
        model.Sync.Changed += SyncUpdated;
        model.NotesChanged += OnNotesChanged;
        // 加入词库 buttons in the notes show what the glossary knows.
        model.Glossary.Changed += GlossaryUpdated;
        Closed += (_, _) =>
        {
            model.Store.Changed -= StoreUpdated;
            model.StateChanged -= StateUpdated;
            model.DisplaySettingsChanged -= DisplaySettingsUpdated;
            model.Sync.Changed -= SyncUpdated;
            model.Glossary.Changed -= GlossaryUpdated;
            model.NotesChanged -= OnNotesChanged;
            PropertyChangedEventManager.RemoveHandler(L.Instance, LanguageChanged, "Item[]");
            lightboxWindow?.Close();
            scratchpadWindow?.Close();
        };
        Detail.SizeChanged += (_, e) =>
        {
            DetailHeader.MaxHeight = e.NewSize.Height * .34;
            UpdateDetailHeaderCompactLayout(e.NewSize.Width);
        };
        Detail.IsVisibleChanged += (_, _) =>
        {
            if (Detail.IsVisible) return;
            CancelInlineEdit();
            if (Detail.Visibility != Visibility.Visible)
            {
                CloseInMeetingSearch(refresh: false);
                ResetLineFilter(refreshView: false);
            }
        };
        SessionList.PreviewMouseLeftButtonDown += (_, _) => ShowLibrary();
        SessionList.PreviewMouseRightButtonDown += (_, _) => ShowLibrary();
        // Restoring keyboard focus on activation must not navigate away from a live meeting.
        SearchBox.PreviewMouseLeftButtonDown += (_, _) => ShowLibrary();
        SearchBox.PreviewTextInput += (_, _) => ShowLibrary();
        SessionList.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Up or Key.Down or Key.Home or Key.End or Key.Enter or Key.PageDown or Key.PageUp)
                ShowLibrary();
        };
        ConversationSourceChanged += Followup.SourceChanged;
        Closed += (_, _) =>
        {
            ConversationSourceChanged -= Followup.SourceChanged;
            Followup.Leave();
        };
        SetupConversations();
        Refresh();
    }

    private void StoreUpdated() => Dispatcher.BeginInvoke(() => { InvalidateAsyncSearch(); RequestList(liveOnly: true); });
    private void StateUpdated() => Dispatcher.BeginInvoke(() =>
    {
        if (libraryClosed) return;
        RenderSyncStatusBadge();
        RefreshSelectedDetails();
    });
    private void DisplaySettingsUpdated() => Dispatcher.BeginInvoke(() => { SyncQuickTextSizeSlider(); if (selected != null) ShowDetail(selected); });
    private void SyncUpdated() => Dispatcher.BeginInvoke(() =>
    {
        if (libraryClosed) return;
        RenderSyncStatusBadge();
        todoBadgeDirty = true;
        if (model.Sync.Status.State == SyncState.Succeeded)
            RefreshTodoBadge();
    });
    private void GlossaryUpdated() => Dispatcher.BeginInvoke(() => { glossaryRevision++; RefreshSelectedDetails(); });

    private void OnThemeChanged() => Dispatcher.BeginInvoke(() =>
    {
        RenderThemeButton();
        RenderSyncStatusBadge();
        notesKey = null;
        snapshotsKey = null;
        if (selected != null) ShowDetail(selected);
    });

    private void LanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        cachedChatRows = null;
        InvalidateAsyncSearch();
        snapshotsKey = null;
        treeDirty = true;
        Followup.LanguageChanged();
        Refresh();
    }

    public void Refresh()
    {
        treeDirty = true;
        InvalidateAsyncSearch();
        AppName.Text = Brand.Name;
        UiText.Set(ListenBtn, "Content", () => model.IsListening ? L.T("● 收听中 · 点击结束") : L.T("开始收听"));
        ListenBtn.Style = (Style)FindResource(model.IsListening ? "OnAirBtn" : "PrimaryBtn");
        if (model.IsListening && audioPlayer.IsPlaying) audioPlayer.Pause();
        if (model.IsListening)
        {
            pendingPlayLineId = null;
            ClearPlayingLine();
        }
        AudioReplayBar.IsEnabled = !model.IsListening;
        FocusHistory.AllowReplay(currentAudioPath != null && !model.IsListening);
        LiveBtn.Visibility = model.IsListening ? Visibility.Visible : Visibility.Collapsed;
        TranslateOn.IsChecked = model.Settings.TranslationOn;
        RenderThemeButton();
        RenderSidebarToggleButton();
        RenderSyncStatusBadge();
        RequestList();
    }

    internal static double ComputeEffectiveMaxSidebarWidth(double windowWidth)
    {
        if (!double.IsFinite(windowWidth) || windowWidth <= 0) return MaxSidebarWidth;
        return Math.Clamp(windowWidth - 52 - 4 - 340, MinSidebarWidth, MaxSidebarWidth);
    }

    private void ClampSidebarToWindowWidth()
    {
        if (SidebarCol == null || sidebarCollapsed || ActualWidth <= 0) return;
        var max = ComputeEffectiveMaxSidebarWidth(ActualWidth);
        SidebarCol.MaxWidth = max;
        if (SidebarCol.ActualWidth > max + 0.5 || (SidebarCol.Width.IsAbsolute && SidebarCol.Width.Value > max + 0.5))
            SidebarCol.Width = new GridLength(max);
    }

    private void UpdateAudioBarCompactLayout()
    {
        if (AudioDeleteBtn == null || AudioReplayBar == null || AudioReplayBar.ActualWidth <= 0) return;
        AudioDeleteBtn.Visibility = AudioReplayBar.ActualWidth < 540 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateDetailHeaderCompactLayout(double width)
    {
        if (width <= 0) return;
        var compact = width < 520;
        if (SpeakerDisplayBox != null) SpeakerDisplayBox.Width = compact ? 124 : 148;
        if (TemplateBox != null) TemplateBox.Width = compact ? 132 : 168;
    }

    private void SidebarSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (SidebarCol == null || sidebarCollapsed) return;
        var current = SidebarCol.ActualWidth > 0 ? SidebarCol.ActualWidth : SidebarCol.Width.Value;
        savedSidebarWidth = AppSettings.ClampSidebarWidth(current);
        model.Settings.SidebarWidth = savedSidebarWidth;
        model.SaveSettings();
    }

    private void SidebarToggle_Click(object sender, RoutedEventArgs e) => ToggleSidebar();

    private void ToggleSidebar()
    {
        if (SidebarCol == null || SidebarSplitterCol == null || SidebarPanel == null || SidebarSplitter == null) return;
        if (!sidebarCollapsed)
        {
            var currentWidth = SidebarCol.ActualWidth > 0
                ? SidebarCol.ActualWidth
                : SidebarCol.Width.IsAbsolute ? SidebarCol.Width.Value : savedSidebarWidth;
            if (currentWidth >= MinSidebarWidth && currentWidth <= MaxSidebarWidth)
                savedSidebarWidth = currentWidth;
            sidebarCollapsed = true;
            SidebarPanel.Visibility = Visibility.Collapsed;
            SidebarCol.MinWidth = 0;
            SidebarCol.Width = new GridLength(0);
            SidebarSplitter.Visibility = Visibility.Collapsed;
            SidebarSplitterCol.Width = new GridLength(0);
        }
        else
        {
            sidebarCollapsed = false;
            var maxAllowed = ActualWidth > 0 ? ComputeEffectiveMaxSidebarWidth(ActualWidth) : MaxSidebarWidth;
            SidebarCol.MaxWidth = maxAllowed;
            var restore = Math.Clamp(savedSidebarWidth, MinSidebarWidth, maxAllowed);
            SidebarCol.MinWidth = MinSidebarWidth;
            SidebarCol.Width = new GridLength(restore);
            SidebarPanel.Visibility = Visibility.Visible;
            SidebarSplitterCol.Width = new GridLength(4);
            SidebarSplitter.Visibility = Visibility.Visible;
        }
        model.Settings.SidebarCollapsed = sidebarCollapsed;
        model.Settings.SidebarWidth = AppSettings.ClampSidebarWidth(savedSidebarWidth);
        model.SaveSettings();
        RenderSidebarToggleButton();
    }

    private void RenderSidebarToggleButton()
    {
        if (SidebarToggleBtn == null || SidebarToggleIcon == null) return;
        SidebarToggleIcon.Text = sidebarCollapsed ? "\uE8A0" : "\uE89F";
        var tip = sidebarCollapsed ? L.T("展开侧栏 (Ctrl+B)") : L.T("折叠侧栏 (Ctrl+B)");
        SidebarToggleBtn.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetName(SidebarToggleBtn, tip);
    }

    private void RenderSyncStatusBadge()
    {
        if (SyncStatusBtn == null || SyncStatusDot == null || SyncStatusText == null) return;
        var cfg = model.Settings.Sync;
        var st = model.Sync.Status;
        Brush dotBrush;
        Brush textBrush;
        string label;
        string tip;
        if (!cfg.Enabled)
        {
            dotBrush = Theme.Grey2;
            textBrush = Theme.Grey;
            label = L.T("未开启");
            tip = L.T("云同步未开启 · 点击前往设置");
        }
        else if (st.State == SyncState.Syncing)
        {
            dotBrush = Theme.Primary;
            textBrush = Theme.Primary;
            label = L.T("同步中…");
            tip = L.T("正在同步会议记录、词库与模板…");
        }
        else if (st.State == SyncState.Failed)
        {
            dotBrush = Theme.Danger;
            textBrush = Theme.Danger;
            label = L.T("同步失败");
            tip = SyncText.FormatStatus(cfg, st) + "\n" + L.T("点击打开云同步设置");
        }
        else if (st.State == SyncState.Succeeded || st.LastSyncAt != null)
        {
            dotBrush = Theme.OnAir;
            textBrush = Theme.Grey;
            label = L.T("已同步");
            tip = SyncText.FormatStatus(cfg, st) + "\n" + L.T("点击立即同步");
        }
        else
        {
            dotBrush = Theme.Primary;
            textBrush = Theme.Grey;
            label = L.T("待同步");
            tip = SyncText.FormatStatus(cfg, st) + "\n" + L.T("点击立即同步");
        }
        SyncStatusDot.Fill = dotBrush;
        SyncStatusText.Foreground = textBrush;
        SyncStatusText.Text = label;
        SyncStatusBtn.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetName(SyncStatusBtn, $"{L.T("云同步")}：{label}");
    }

    private void SyncStatus_Click(object sender, RoutedEventArgs e)
    {
        var cfg = model.Settings.Sync;
        var st = model.Sync.Status;
        if (!cfg.Enabled || st.State == SyncState.Failed)
        {
            ((App)Application.Current).OpenSettingsTab(4);
            return;
        }
        if (st.State == SyncState.Syncing || manualSyncInFlight) return;
        manualSyncInFlight = true;
        _ = TriggerManualSyncAsync();
    }

    private async Task TriggerManualSyncAsync()
    {
        try
        {
            var result = await Task.Run(() => model.Sync.SyncNowAsync());
            if (libraryClosed) return;
            if (!result.Ok && result.Failure != SyncFailure.NotConfigured)
                model.Say(SyncText.FailureMessage(result.Failure, model.Settings.Sync.BackendKind));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Debug($"sync: sidebar trigger failed ({ex.GetType().Name})");
        }
        finally
        {
            manualSyncInFlight = false;
            if (!libraryClosed) RenderSyncStatusBadge();
        }
    }

    private void RenderThemeButton()
    {
        var mode = model.Settings.Theme;
        ThemeIcon.Text = Theme.ThemeGlyph(mode);
        var tip = L.F("外观：{0}（点击切换）", Theme.ThemeLabel(mode));
        ThemeBtn.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetName(ThemeBtn, tip);
    }

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        var next = AppSettings.NextTheme(model.Settings.Theme);
        model.Settings.Theme = next;
        model.SaveSettings();
        Theme.Apply(next);
    }

    /// The list and details again, soon: now if they were last drawn over a second ago, else once
    /// that second is up; when the window is minimised, as it comes back.
    private void RequestList(bool liveOnly = false)
    {
        if (libraryClosed) return;
        Followup.StoreChanged();
        listPending = true;
        if (!liveOnly) liveOnlyPending = false;
        else if (!listTimer.IsEnabled) liveOnlyPending = true;
        if (WindowState == WindowState.Minimized || listTimer.IsEnabled) return;
        var wait = listShown + listTimer.Interval - DateTime.Now;
        if (wait <= TimeSpan.Zero) RefreshList();
        else
        {
            listTimer.Interval = wait;
            listTimer.Start();
        }
    }

    internal LiveMeetingPanel? MeetingPanel => LiveHost.Content as LiveMeetingPanel;

    internal LiveMeetingPanel ShowMeetingPanel(bool ready)
    {
        Followup.Leave();
        if (audioPlayer.IsPlaying) audioPlayer.Pause();
        if (TitleBox.IsKeyboardFocused || UserNotesBox.IsKeyboardFocused) SearchBox.Focus();
        var panel = MeetingPanel ?? new LiveMeetingPanel(model, this);
        LiveHost.Content = panel;
        Native.SetMeetingMode(this, true);
        LibraryBody.Visibility = Visibility.Collapsed;
        LiveHost.Visibility = Visibility.Visible;
        UpdateNavHighlight();
        if (ready) panel.ShowReady();
        else panel.ShowMeeting();
        return panel;
    }

    private void UpdateNavHighlight()
    {
        if (RecordsBtn != null)
            RecordsBtn.Foreground = LibraryBody.Visibility == Visibility.Visible ? Theme.Primary : Theme.Grey;
        if (FollowupBtn != null)
            FollowupBtn.Foreground = Followup.Visibility == Visibility.Visible ? Theme.Primary : Theme.Grey;
    }

    internal void LeaveFollowup()
    {
        if (followupReturnToLive)
        {
            followupReturnToLive = false;
            if (Followup.Visibility == Visibility.Visible) Followup.Leave();
            ShowMeetingPanel(ready: !model.IsListening);
            return;
        }
        ShowLibrary();
    }

    private void Records_Click(object sender, RoutedEventArgs e)
    {
        followupReturnToLive = false;
        ShowLibrary();
    }

    internal bool IsPrivacySensitiveView =>
        model.IsListening
        || LiveHost?.Visibility == Visibility.Visible
        || Followup?.Visibility == Visibility.Visible
        || ChatDetail?.Visibility == Visibility.Visible;

    internal void RefreshCapture()
    {
        if (libraryClosed) return;
        if (LiveHost.Visibility == Visibility.Visible) MeetingPanel?.ApplyCapturable();
        else model.ApplyCaptureSetting(this, inScope: IsPrivacySensitiveView);
    }

    internal void ShowLibrary()
    {
        var becameVisible = LibraryBody.Visibility != Visibility.Visible;
        var leftFollowup = Followup.Visibility == Visibility.Visible;
        if (leftFollowup)
        {
            Followup.Leave();
            LibraryBody.Visibility = Visibility.Visible;
        }
        if (LiveHost.Visibility == Visibility.Visible)
        {
            Native.SetMeetingMode(this, false);
            LiveHost.Visibility = Visibility.Collapsed;
            LibraryBody.Visibility = Visibility.Visible;
            // Restore sharing only after the live content has left the screen.
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, RefreshCapture);
        }
        else if (leftFollowup)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, RefreshCapture);
        }
        UpdateNavHighlight();
        if (becameVisible && LibraryBody.Visibility == Visibility.Visible && detailDirty)
        {
            detailDirty = false;
            RefreshSelectedDetails();
        }
    }

    private void Followup_Click(object sender, RoutedEventArgs e)
    {
        if (Followup.IsVisible) return;
        followupReturnToLive = LiveHost.IsVisible;
        var id = LiveHost.IsVisible ? MeetingPanel?.DisplayedSessionId ?? model.LiveSessionId : ActiveId;
        ShowLibrary();
        if (audioPlayer.IsPlaying) audioPlayer.Pause();
        RecordPreview.Clear();
        LibraryBody.Visibility = Visibility.Collapsed;
        Followup.Show(this, model, source, id, id == null ? null : GroupFor(id));
        RefreshCapture();
        UpdateNavHighlight();
    }

    internal bool OpenSavedHighlight(SavedHighlight star)
    {
        if (!model.Store.GetCoachHistory(star.Meeting).Entries.Any(e => e.Id == star.Entry.Id) ||
            !OpenSearchMeeting(star.Meeting, "")) return false;
        NotesScroll.ScrollToTop();
        if (!FocusHistory.SelectEntry(star.Entry.Id)) return false;
        var warning = OpenHighlight(star.Meeting, star.Entry, false);
        if (warning != null) model.Say(L.T(warning));
        return true;
    }

    private void Live_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).ShowLive();

    private void Settings_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).OpenSettings();

    private void Translate_Click(object sender, RoutedEventArgs e) => model.SetTranslation(TranslateOn.IsChecked == true);

    private void RefreshList(string? targetId = null)
    {
        listTimer.Stop();
        listTimer.Interval = TimeSpan.FromSeconds(1);
        var liveOnly = liveOnlyPending && targetId == null;
        liveOnlyPending = false;
        listPending = false;
        listShown = DateTime.Now;
        var q = SearchBox.Text.Trim();
        SearchHint.Visibility = q.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchBtn.Visibility = SearchBox.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (liveOnly && !treeDirty && treeGroups.Count > 0 && q.Length == 0 && treeQuery.Length == 0 &&
            treeScope == archiveScope && model.LiveSessionId is { } liveId &&
            model.Store.All.Count == lastSessionCount && model.Store.GetSummary(liveId) is { } liveSummary)
        {
            var liveRow = treeGroups.SelectMany(g => g.Children).FirstOrDefault(r => r.Id == liveId);
            if (liveRow != null)
            {
                var mark = Mark(liveId);
                var stamp = liveSummary.StartedAt.ToLocalTime();
                liveRow.Title = (mark.Favorite ? "★ " : "") + "● " + liveSummary.DisplayTitle;
                liveRow.Meta = L.T("会议") + " · " + L.F("{0:MM-dd HH:mm} · {1} · {2} 句", stamp, Minutes(liveSummary.Duration), liveSummary.LineCount);
                if (LibraryBody.Visibility != Visibility.Visible)
                {
                    if (selected == liveId && !IsChat(selected)) detailDirty = true;
                    return;
                }
                // Gate RefreshList(liveOnly) so historical meetings are only re-rendered when actually edited,
                // and skip live detail refresh when neither EditVersion nor LineCount changed.
                if (selected == liveId && !IsChat(selected))
                {
                    if (liveId != lastLiveDetailSessionId || liveSummary.EditVersion != lastLiveDetailVersion || liveSummary.LineCount != lastLiveDetailLineCount)
                    {
                        lastLiveDetailSessionId = liveId;
                        lastLiveDetailVersion = liveSummary.EditVersion;
                        lastLiveDetailLineCount = liveSummary.LineCount;
                        ShowDetail(liveId);
                    }
                }
                else if (selected != null && !IsChat(selected) && model.Store.GetSummary(selected) is { } selSummary)
                {
                    var changedSelected = selected != lastSelectedDetailSessionId || selSummary.EditVersion != lastSelectedDetailVersion;
                    if (changedSelected)
                    {
                        var selNotesChanged = selected == lastSelectedDetailSessionId && selSummary.NotesVersion != lastSelectedDetailNotesVersion;
                        var selRow = treeGroups.SelectMany(g => g.Children).FirstOrDefault(r => r.Id == selected);
                        if (selRow != null)
                        {
                            var selMark = Mark(selected);
                            var selStamp = selSummary.StartedAt.ToLocalTime();
                            selRow.Title = (selMark.Favorite ? "★ " : "") + selSummary.DisplayTitle;
                            selRow.Meta = L.T("会议") + " · " + L.F("{0:MM-dd HH:mm} · {1} · {2} 句", selStamp, Minutes(selSummary.Duration), selSummary.LineCount);
                        }
                        if (selNotesChanged) todoBadgeDirty = true;
                        ShowDetail(selected);
                    }
                }
                if (todoBadgeDirty) RefreshTodoBadge();
                return;
            }
        }
        var currentCount = model.Store.All.Count;
        if (currentCount != lastSessionCount) todoBadgeDirty = true;
        if (todoBadgeDirty) RefreshTodoBadge();
        if (q.Length > 0 && !HasCachedAsyncSearch(q))
        {
            StartAsyncConversationSearch(q);
            return;
        }
        var rows = ConversationRows(q);
        treeDirty = false;
        lastSessionCount = currentCount;
        var keep = targetId ?? ActiveId;
        refreshingList = true;
        // Only counts and titles changed (a meeting running): those rows change in place. A new tree
        // would build every row again and drop the scroll position.
        RefreshMeetingTree(rows, q);
        EmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RenderLibraryEmpty(q);
        var shown = treeGroups.SelectMany(g => g.Children).ToList();
        var row = shown.FirstOrDefault(r => r.Id == keep) ?? shown.FirstOrDefault(r => r.Id == rows.FirstOrDefault()?.Id);
        if (row == null)
        {
            LeaveMeeting();
            LeaveChat();
            RenderActions();
            refreshingList = false;
            return;
        }
        // A scope change can rebuild the tree twice before WPF creates any containers.
        // Clear the old binding too, or it can replay a second selection after navigation.
        if (targetId != null || treeGroups.Any(g => g.IsExpanded && g.Children.Contains(row)))
        {
            foreach (var other in shown)
                if (other != row && other.IsSelected) other.IsSelected = false;
            row.IsSelected = true;
        }
        refreshingList = false;
        ShowRow(row.Id);
    }

    private static string Minutes(Session s) => Minutes(s.Duration);

    private static string Minutes(TimeSpan duration)
    {
        var m = (int)Math.Round(duration.TotalMinutes);
        return m < 1 ? L.T("不到 1 分钟") : L.F("{0} 分钟", m);
    }

    private void Session_Selected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (!refreshingList && e.NewValue is SessionRow r)
        {
            UiWatch.Time("open meeting", () => ShowRow(r.Id));
        }
    }

    private void ShowDetail(string id)
    {
        detailDirty = false;
        var s = model.Store.Get(id);
        if (s == null) { Detail.Visibility = Visibility.Collapsed; return; }
        var switched = selected != id;
        if (switched)
        {
            CancelInlineEdit();
            pendingPlayLineId = null;
            ClearPlayingLine();
            ResetLineFilter(refreshView: false);
        }
        FocusHistory.ShowFor(model.Store, id);
        if (switched) NotesScroll.ScrollToTop();
        if (switched && (TitleBox.IsKeyboardFocused || UserNotesBox.IsKeyboardFocused)) SearchBox.Focus();
        if (chatId != null) LeaveChat();
        if (switched) LibraryError.Visibility = Visibility.Collapsed;
        selected = id;
        lastSelectedDetailSessionId = id;
        lastSelectedDetailVersion = model.Store.GetEditVersion(id);
        lastSelectedDetailNotesVersion = model.Store.GetNotesRevision(id);
        if (id == model.LiveSessionId)
        {
            lastLiveDetailSessionId = id;
            lastLiveDetailVersion = lastSelectedDetailVersion;
            lastLiveDetailLineCount = s.Lines.Count;
        }
        RenderActions();
        Detail.Visibility = Visibility.Visible;
        EmptyText.Visibility = Visibility.Collapsed;
        if (!TitleBox.IsKeyboardFocused) TitleBox.Text = DisplayTitle(s);
        if (!UserNotesBox.IsKeyboardFocused) UserNotesBox.Text = s.UserNotes ?? "";
        UserNotesPlaceholder.Visibility = string.IsNullOrEmpty(UserNotesBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        UpdateStarBadgeCount(s.Lines.Count(l => l.Starred == true));
        UserNotesSavedHint.Foreground = Theme.Grey2;
        UiText.Set(UserNotesSavedHint, "Text", () => L.T("AI 整理纪要时会优先纳入"));
        UiText.Set(MetaText, "Text", () => L.F("{0:yyyy年M月d日 HH:mm} · 时长 {1} · {2} 句{3}", s.StartedAt.ToLocalTime(), Minutes(s), s.Lines.Count, (s.Id == model.LiveSessionId ? " · 正在记录" : "")) + LibraryMeta(s.Id));
        if (switched) lines.Clear();
        var displayMode = model.SpeakerDisplayFor(s);
        if (model.Store.Snapshot(id) is { } snap)
        {
            RenderAudioSection(snap);
            LineVM.Sync(lines, snap, displayMode: displayMode, canReplay: currentAudioPath != null && !model.IsListening);
            if (editingLine != null)
            {
                var matched = lines.FirstOrDefault(l => l.Id == editingLine.Id);
                if (matched == null) CancelInlineEdit();
                else
                {
                    editingLine = matched;
                    if (!editingLine.IsEditing) editingLine.IsEditing = true;
                }
            }
            RenderLineSpeakerFilter();
            if (IsLineFilterActive && FilteredLinesMembershipChanged())
            {
                linesView.Refresh();
                CancelEditingIfHiddenFromView();
            }
            UpdateLinesToolbarSummary();
            SpeechTimeline.Show(snap, lines);
            RenderSpeakers(snap);
            RenderSnapshots(snap);
            if (switched || mediaId != id) RenderMedia(id);
        }
        RenderSpeakerDisplayBox(s);
        RenderTemplateBox(s);
        TemplateBox.IsEnabled = model.Inbox?.Automation.Active(id) != true;
        var generating = model.Notes.GeneratingId == id || model.Inbox?.Automation.Active(id) == true;
        var notesErr = !generating && model.Notes.LastFailedId == id ? model.Notes.LastError : null;
        if (!generating && s.Notes == null && model.Inbox?.Automation.Status(id) == InboxAutomation.NotesState.Failed)
            notesErr ??= model.Ai.Usable ? L.T("生成纪要时发生异常，请重试") : L.T("在「设置 › AI 服务」里接入一个大模型后可以生成纪要。");
        UiText.Set(NotesBtn, "Content", () => generating ? L.T("整理中…") : s.Notes is { IsEmpty: false } ? L.T("重新整理纪要") : L.T("生成纪要"));
        NotesBtn.IsEnabled = !generating && s.Id != model.LiveSessionId;
        ResumeBtn.Visibility = s.Id != model.LiveSessionId && !model.IsListening ? Visibility.Visible : Visibility.Collapsed;
        InsertLinesBtn.IsEnabled = s.Id != model.LiveSessionId;
        UiText.Set(NotesBtn, "ToolTip", () => generating ? L.T("AI 正在通读整场会议…") : s.Notes?.UpdatedAt is { } at ? L.F("纪要更新于 {0:M月d日 HH:mm}", at.ToLocalTime()) : "");
        var names = SpeakerLabels.Names(s);
        var builtIn = model.TemplateFor(s).BuiltIn;
        var key = string.Join("|", s.Id, L.Language, model.Ai.HasKey, generating, notesErr ?? "", glossaryRevision, builtIn, displayMode, ReadingScale.Instance.BodyFontSize,
            string.Join(",", names.OrderBy(n => n.Key).Select(n => $"{n.Key}={n.Value}")),
            NotesCacheKey(s.Notes));
        if (key == notesKey && NotesHost.Content != null)
        {
            if (SearchBox.Text.Trim().Length > 0
                || (InMeetingSearchBar.Visibility == Visibility.Visible && InMeetingSearchBox.Text.Trim().Length > 0))
                QueueSearch();
            return;
        }
        notesKey = key;
        noteLocations.Clear();
        NotesHost.Content = BuildNotesContent(s, generating, notesErr, names, builtIn, displayMode);
        QueueSearch();
    }

    internal static string NotesCacheKey(MeetingNotes? notes)
    {
        if (notes == null || notes.IsEmpty) return "";
        ulong h = 14695981039346656037UL;
        void Add(long v)
        {
            unchecked
            {
                h ^= (ulong)v;
                h *= 1099511628211UL;
            }
        }
        void AddStr(string? value)
        {
            if (string.IsNullOrEmpty(value)) { Add(0); return; }
            Add(value.Length);
            foreach (var ch in value) Add(ch);
        }
        void AddItems(List<NoteItem>? list)
        {
            if (list == null) { Add(-1); return; }
            Add(list.Count);
            foreach (var item in list)
            {
                AddStr(item.Text);
                AddStr(item.Owner);
                AddStr(item.Due);
                Add(item.Done == true ? 1 : 0);
                Add(item.T.HasValue ? BitConverter.DoubleToInt64Bits(item.T.Value) : -1);
            }
        }
        Add(notes.UpdatedAt?.Ticks ?? 0);
        Add(notes.Final ? 1 : 0);
        Add(notes.Covered);
        AddStr(notes.TemplateId);
        AddStr(notes.Title);
        AddStr(notes.Summary);
        Add(notes.Topics.Count);
        foreach (var t in notes.Topics)
        {
            Add(BitConverter.DoubleToInt64Bits(t.Start));
            AddStr(t.Title);
            AddStr(t.Summary);
            Add(t.Points.Count);
            foreach (var p in t.Points) AddStr(p);
        }
        AddItems(notes.Conclusions);
        AddItems(notes.Todos);
        Add(notes.Terms.Count);
        foreach (var term in notes.Terms)
        {
            AddStr(term.Name);
            AddStr(term.Note);
            Add(term.Heard.Count);
            foreach (var heard in term.Heard) AddStr(heard);
        }
        Add(notes.Sections?.Count ?? -1);
        if (notes.Sections != null)
        {
            foreach (var sec in notes.Sections)
            {
                AddStr(sec.Key);
                AddStr(sec.Title);
                AddStr(sec.Style);
                AddItems(sec.Items);
            }
        }
        return $"{notes.UpdatedAt?.Ticks ?? 0}:{notes.Covered}:{(notes.Final ? 1 : 0)}:{h:X16}";
    }

    private UIElement BuildNotesContent(Session s, bool generating, string? notesErr,
        Dictionary<int, string> names, bool builtIn, SpeakerDisplayMode displayMode)
    {
        if (s.Notes is { IsEmpty: false } n)
        {
            var rendered = NotesRenderer.Build(n, s.StartedAt, ReadingScale.Instance.BodyFontSize, cards: true, names: names, localizeHeadings: builtIn,
                termExtra: LearnButton, displayMode: displayMode, replay: seconds => OpenAt(s.Id, seconds),
                transcriptTimes: s.Lines.Select(l => l.T).ToHashSet(), onItem: RegisterNote);
            if (!generating && string.IsNullOrEmpty(notesErr)) return rendered;

            var wrap = new StackPanel();
            wrap.Children.Add(BuildNotesStatusBanner(generating, notesErr));
            wrap.Children.Add(rendered);
            return wrap;
        }

        if (generating)
        {
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = L.T("AI 正在通读整场会议，整理完整纪要…"),
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = Theme.Primary,
            });
            stack.Children.Add(new ProgressBar
            {
                IsIndeterminate = true,
                Height = 4,
                Margin = new Thickness(0, 10, 0, 8),
                Foreground = Theme.Primary,
                Background = Theme.PrimarySoft,
                BorderThickness = new Thickness(0),
            });
            stack.Children.Add(new TextBlock
            {
                Style = (Style)FindResource("Helper"),
                Margin = new Thickness(0),
                Text = L.T("较长的会议可能需要 10 ~ 40 秒，完成后会自动显示在这里。"),
            });
            return new Border { Style = (Style)FindResource("Panel"), Child = stack };
        }

        if (!string.IsNullOrEmpty(notesErr))
        {
            return BuildNotesStatusBanner(generating: false, notesErr);
        }

        var emptyStack = new StackPanel();
        emptyStack.Children.Add(UiText.Bind(new TextBlock
        {
            Style = (Style)FindResource("Helper"), FontSize = 13, Margin = new Thickness(0),
            Text = model.Ai.HasKey ? L.T("这场会议还没有纪要，点击下方或右上角「生成纪要」即可开始整理。")
                                   : L.T("在「设置 › AI 服务」里接入一个大模型后可以生成纪要。完整的双语内容在「逐字稿」里。"),
        }, ("Text", () => model.Ai.HasKey ? L.T("这场会议还没有纪要，点击下方或右上角「生成纪要」即可开始整理。")
                                          : L.T("在「设置 › AI 服务」里接入一个大模型后可以生成纪要。完整的双语内容在「逐字稿」里。"))));
        if (s.Id != model.LiveSessionId)
        {
            var actionRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
            var btn = new Button
            {
                Content = model.Ai.HasKey ? L.T("生成纪要") : L.T("去配置 AI 服务"),
                Style = (Style)FindResource("PrimaryBtn"),
                Padding = new Thickness(16, 6, 16, 6),
            };
            btn.Click += Generate_Click;
            actionRow.Children.Add(btn);
            emptyStack.Children.Add(actionRow);
        }
        return new Border { Style = (Style)FindResource("Panel"), Child = emptyStack };
    }

    private Border BuildNotesStatusBanner(bool generating, string? notesErr)
    {
        var stack = new StackPanel();
        if (generating)
        {
            stack.Children.Add(new TextBlock
            {
                Text = L.T("AI 正在重新整理整场会议纪要…"),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = Theme.Primary,
            });
            stack.Children.Add(new ProgressBar
            {
                IsIndeterminate = true,
                Height = 4,
                Margin = new Thickness(0, 8, 0, 0),
                Foreground = Theme.Primary,
                Background = Theme.PrimarySoft,
                BorderThickness = new Thickness(0),
            });
            return new Border
            {
                Background = Theme.PrimarySoft,
                BorderBrush = Theme.PrimarySoftBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 10, 14, 10),
                Margin = new Thickness(0, 0, 0, 12),
                Child = stack,
            };
        }

        stack.Children.Add(new TextBlock
        {
            Text = L.T("纪要生成未完成"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = Theme.WarnText,
        });
        stack.Children.Add(new TextBlock
        {
            Text = notesErr ?? L.T("纪要这次没刷新"),
            FontSize = 12.5,
            Foreground = Theme.Ink,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 10),
        });
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var retry = new Button
        {
            Content = L.T("重试生成"),
            Style = (Style)FindResource("PrimaryBtn"),
            Padding = new Thickness(14, 5, 14, 5),
        };
        retry.Click += Generate_Click;
        actions.Children.Add(retry);
        if (model.Notes.Status is NotesEngine.State.NoKey or NotesEngine.State.InvalidKey)
        {
            var cfg = new Button
            {
                Content = L.T("检查 AI 服务设置"),
                Style = (Style)FindResource("Btn"),
                Padding = new Thickness(12, 5, 12, 5),
                Margin = new Thickness(8, 0, 0, 0),
            };
            cfg.Click += Settings_Click;
            actions.Children.Add(cfg);
        }
        stack.Children.Add(actions);
        return new Border
        {
            Background = Theme.DangerBg,
            BorderBrush = Theme.DangerBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 12),
            Child = stack,
        };
    }

    private void OnNotesChanged()
    {
        todoBadgeDirty = true;
        RefreshTodoBadge();
        if (waitingNotesSessionId is { } waiting && model.Notes.GeneratingId != waiting)
        {
            waitingNotesSessionId = null;
            if (model.Notes.LastFailedId == waiting && !string.IsNullOrWhiteSpace(model.Notes.LastError))
                model.Say(model.Notes.LastError);
        }
        RefreshSelectedDetails();
    }

    private SpeakersWindow? speakersWindow;
    private AskMeetingWindow? askWindow;
    private TodoCenterWindow? todoWindow;

    private void OnTodoToggled() => Dispatcher.BeginInvoke(() =>
    {
        if (libraryClosed) return;
        todoBadgeDirty = true;
        RefreshTodoBadge();
    });

    private void Todos_Click(object sender, RoutedEventArgs e)
    {
        if (todoWindow is { IsVisible: true })
        {
            todoWindow.Activate();
            return;
        }
        var win = new TodoCenterWindow(model, id =>
        {
            if (OpenSearchMeeting(id, "")) NotesScroll.ScrollToTop();
        }) { Owner = this };
        win.TodoToggled += OnTodoToggled;
        win.Closed += (_, _) =>
        {
            win.TodoToggled -= OnTodoToggled;
            if (todoWindow == win) todoWindow = null;
        };
        todoWindow = win;
        win.Show();
    }

    private void RefreshTodoBadge()
    {
        todoBadgeDirty = false;
        var ver = Interlocked.Increment(ref todoBadgeVersion);
        var store = model.Store;
        var roaming = Paths.Roaming;
        _ = Task.Run(() =>
        {
            int pending;
            try { pending = TodoCenter.CountPendingUnified(store, new ResearchBook(roaming)); }
            catch { return; }
            Dispatcher.BeginInvoke(() =>
            {
                if (libraryClosed || ver != Volatile.Read(ref todoBadgeVersion)) return;
                TodoBadge.Visibility = pending > 0 ? Visibility.Visible : Visibility.Collapsed;
                if (pending > 0) TodoBadgeText.Text = pending > 99 ? "99+" : pending.ToString();
            });
        });
    }

    private void AskMeeting_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null) return;
        if (askWindow is { IsVisible: true } open && open.SessionId == selected)
        {
            open.Activate();
            return;
        }
        askWindow?.Close();
        askWindow = new AskMeetingWindow(model, selected) { Owner = this };
        askWindow.Show();
    }

    private void RenderSpeakers(Session session)
    {
        var voices = SpeakerLabels.VoiceNumbers(session);
        SpeakersPanel.Visibility = voices.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        UiText.Set(SpeakersCount, "Text", () => L.F("发言人 · {0} 人", voices.Count));
        var names = SpeakerLabels.Names(session);
        var mode = model.SpeakerDisplayFor(session);
        UiText.Set(SpeakersPreview, "Text", () => string.Join(" · ", voices.OrderBy(v => v.Value).Take(3)
            .Select(v => LineVM.VoiceLabel(session, v.Key, v.Value, names.GetValueOrDefault(v.Value), mode)))
            + (voices.Count > 3 ? $"  +{voices.Count - 3}" : ""));
    }

    private void Speakers_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null) return;
        if (speakersWindow is { IsVisible: true } open && open.SessionId == selected)
        {
            open.Activate();
            return;
        }
        speakersWindow?.Close();
        speakersWindow = new SpeakersWindow(model, selected, onPreviewStarting: () =>
        {
            if (audioPlayer.IsPlaying) audioPlayer.Pause();
        }) { Owner = this };
        speakersWindow.Show();
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        treeDirty = true;
        var text = SearchBox.Text;
        SearchHint.Visibility = text.Trim().Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchBtn.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (SearchBox.IsKeyboardFocused) ShowLibrary();
        searchTimer.Stop();
        if (text.Trim().Length == 0) RefreshList();
        else searchTimer.Start();
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private bool IsUsingInMeetingSearch() =>
        InMeetingSearchBar.Visibility == Visibility.Visible && InMeetingSearchBox.Text.Trim().Length > 0;

    internal static string ResolveMeetingSearchQuery(string sidebarQuery, bool inMeetingBarOpen, string inMeetingQuery)
    {
        if (inMeetingBarOpen)
        {
            var local = (inMeetingQuery ?? "").Trim();
            if (local.Length > 0) return local;
        }
        var sidebar = (sidebarQuery ?? "").Trim();
        if (sidebar.StartsWith('#')) return "";
        return sidebar;
    }

    private string EffectiveMeetingSearchQuery() =>
        ResolveMeetingSearchQuery(SearchBox.Text, InMeetingSearchBar.Visibility == Visibility.Visible, InMeetingSearchBox.Text);

    private void OpenInMeetingSearch()
    {
        if (!Detail.IsVisible) return;
        InMeetingSearchBar.Visibility = Visibility.Visible;
        SearchNavigation.Visibility = Visibility.Collapsed;
        if (InMeetingSearchBox.Text.Trim().Length == 0)
        {
            InMeetingSearchCount.Text = "";
            InMeetingPrevBtn.IsEnabled = InMeetingNextBtn.IsEnabled = false;
        }
        InMeetingSearchBox.Focus();
        InMeetingSearchBox.SelectAll();
        QueueSearch();
    }

    private void CloseInMeetingSearch(bool refresh = true)
    {
        inMeetingSearchTimer.Stop();
        var wasOpen = InMeetingSearchBar.Visibility == Visibility.Visible || InMeetingSearchBox.Text.Length > 0;
        InMeetingSearchBar.Visibility = Visibility.Collapsed;
        if (InMeetingSearchBox.Text.Length > 0) InMeetingSearchBox.Clear();
        InMeetingSearchCount.Text = "";
        InMeetingPrevBtn.IsEnabled = InMeetingNextBtn.IsEnabled = false;
        if (refresh && wasOpen) QueueSearch();
    }

    private void CloseInMeetingSearch_Click(object sender, RoutedEventArgs e) => CloseInMeetingSearch();

    private void InMeetingSearch_Changed(object sender, TextChangedEventArgs e)
    {
        inMeetingSearchTimer.Stop();
        if (InMeetingSearchBox.Text.Trim().Length == 0)
        {
            InMeetingSearchCount.Text = "";
            InMeetingPrevBtn.IsEnabled = InMeetingNextBtn.IsEnabled = false;
            QueueSearch();
        }
        else inMeetingSearchTimer.Start();
    }

    private void InMeetingSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseInMeetingSearch();
            return;
        }
        if (e.Key != Key.Enter) return;
        if (inMeetingSearchTimer.IsEnabled)
        {
            inMeetingSearchTimer.Stop();
            QueueSearch();
        }
        else if (IsUsingInMeetingSearch())
        {
            int step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1;
            MoveSearch(step);
        }
        e.Handled = true;
    }

    private void UpdateSearchCountText(string text)
    {
        SearchCount.Text = text;
        var hasLocalQuery = IsUsingInMeetingSearch();
        InMeetingSearchCount.Text = hasLocalQuery ? text : "";
        InMeetingPrevBtn.IsEnabled = InMeetingNextBtn.IsEnabled = hasLocalQuery && searchMatches.Count > 0;
    }

    private void QueueSearch()
    {
        var revision = ++searchRevision;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (revision != searchRevision) return;
            var inMeetingOpen = InMeetingSearchBar.Visibility == Visibility.Visible;
            var query = EffectiveMeetingSearchQuery();
            var relocate = query != appliedQuery || selected != appliedSession;
            var previousIndex = searchIndex;
            if (query.Length == 0)
            {
                ClearHighlights();
                searchMatches.Clear();
                searchIndex = -1;
                appliedQuery = query;
                appliedSession = selected;
                SearchNavigation.Visibility = Visibility.Collapsed;
                UpdateSearchCountText("");
                return;
            }
            searchMatches.Clear();
            searchIndex = -1;
            foreach (var box in SelectableText.Descendants(NotesHost))
                foreach (var range in box.Highlight(query)) searchMatches.Add(new SearchMatch(box, range));
            // The transcript is searched in its lines' text, not in boxes: most of them aren't made.
            for (var i = 0; i < lines.Count; i++)
            {
                AddHits(i, lines[i].Src, false);
                if (lines[i].DstVisibility == Visibility.Visible) AddHits(i, lines[i].Dst ?? "", true);
            }
            void AddHits(int line, string text, bool dst)
            {
                var n = 0;
                for (var at = text.IndexOf(query, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(query, at + query.Length, StringComparison.OrdinalIgnoreCase))
                    searchMatches.Add(new SearchMatch(null, null, line, dst, n++));
            }
            highlighted = query;
            foreach (var box in SelectableText.Descendants(LinesList)) box.Highlight(query);
            appliedQuery = query;
            appliedSession = selected;
            SearchNavigation.Visibility = inMeetingOpen ? Visibility.Collapsed : Visibility.Visible;
            if (searchMatches.Count > 0 && relocate) MoveSearch(1);
            else
            {
                searchIndex = searchMatches.Count == 0 ? -1 : Math.Clamp(previousIndex, 0, searchMatches.Count - 1);
                UpdateSearchCountText(searchMatches.Count == 0 ? "0 / 0" : $"{searchIndex + 1} / {searchMatches.Count}");
            }
        }));
    }

    private void MoveSearch(int direction)
    {
        if (searchMatches.Count == 0) return;
        searchIndex = (searchIndex + direction + searchMatches.Count) % searchMatches.Count;
        var match = searchMatches[searchIndex];
        UpdateLayout();
        var (box, range) = match.Notes ? (match.Box, match.Range) : LineHit(match);
        if (box != null)
        {
            var rect = range?.Start.GetCharacterRect(System.Windows.Documents.LogicalDirection.Forward) ?? Rect.Empty;
            if (rect.IsEmpty) box.BringIntoView();
            else box.BringIntoView(rect);
        }
        UpdateSearchCountText($"{searchIndex + 1} / {searchMatches.Count}");
    }

    /// A transcript hit's box and range: its line is brought into view first, which makes it.
    private (SelectableText? Box, System.Windows.Documents.TextRange? Range) LineHit(SearchMatch match)
    {
        if (match.Line < 0 || match.Line >= lines.Count) return (null, null);
        var vm = lines[match.Line];
        var viewIndex = ScrollToLineInView(vm, resetFilterIfHidden: true);
        if (viewIndex < 0) return (null, null);
        if (LinesList.ItemContainerGenerator.ContainerFromIndex(viewIndex) is not DependencyObject item) return (null, null);
        var boxes = SelectableText.Descendants(item).ToList();
        var box = match.InDst ? boxes.ElementAtOrDefault(1) : boxes.FirstOrDefault();
        var ranges = box?.Highlight(highlighted);
        return (box, ranges?.ElementAtOrDefault(match.Nth));
    }

    private static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T found) return found;
            if (FindChild<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    /// A transcript line coming into view takes the search's highlight.
    private void LineBox_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not SelectableText box || box.DataContext is not LineVM) return;
        if (highlighted.Length == 0 && !box.HasHighlight) return;
        box.Highlight(highlighted);
    }

    /// A recycled virtualizing container keeps search highlights in sync with the new row.
    private void LineBox_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not SelectableText box || box.DataContext is not LineVM) return;
        if (highlighted.Length == 0 && !box.HasHighlight) return;
        box.Highlight(highlighted);
    }

    private void ClearHighlights()
    {
        highlighted = "";
        foreach (var box in searchMatches.Where(m => m.Box != null).Select(m => m.Box!).Distinct()) box.Highlight("");
        foreach (var box in SelectableText.Descendants(LinesList)) box.Highlight("");
    }

    private void PreviousMatch_Click(object sender, RoutedEventArgs e) => UiWatch.Time("search move", () => MoveSearch(-1));
    private void NextMatch_Click(object sender, RoutedEventArgs e) => UiWatch.Time("search move", () => MoveSearch(1));

    private void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        ShowLibrary();
        if (searchTimer.IsEnabled)
        {
            searchTimer.Stop();
            RefreshList();
            e.Handled = true;
            return;
        }
        int step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1;
        if (chatId != null) MoveChatHit(step);
        else MoveSearch(step);
        e.Handled = true;
    }

    internal static bool ConfirmStopMeeting(Window? owner, AppModel model)
    {
        if (!model.IsListening) return true;
        var elapsed = model.Meeting?.ElapsedSeconds ?? 0;
        if (elapsed <= 30) return true;
        return Dialog.Confirm(
            owner,
            L.T("结束本场会议？"),
            L.F("本场已录制 {0}，结束后将停止收听并开始整理纪要。", TranscriptExport.Clock(elapsed)),
            L.T("结束会议"),
            danger: true,
            defaultCancel: true);
    }

    private async void Listen_Click(object sender, RoutedEventArgs e)
    {
        if (model.IsListening && !ConfirmStopMeeting(this, model)) return;
        await ((App)Application.Current).ToggleListening();
        Refresh();
    }

    private async void ResumeMeeting_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null) return;
        await ResumeSessionAsync(selected);
    }

    private async Task ResumeSessionAsync(string sessionId)
    {
        if (model.IsListening) return;
        await ((App)Application.Current).ResumeMeeting(sessionId);
        Refresh();
    }

    private void InsertLines_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null || selected == model.LiveSessionId) return;
        var snap = model.Store.Snapshot(selected);
        if (snap == null) return;
        var entries = InsertLinesWindow.Ask(this, snap, model.Settings.SpeakerDisplay);
        if (entries == null || entries.Count == 0) return;
        var added = model.Store.InsertLines(selected, entries);
        if (added > 0)
        {
            ShowDetail(selected);
            model.Say(L.F("已补录 {0} 句内容，可点击「生成纪要」更新纪要", added));
        }
    }

    private bool fillingTemplates;
    private bool fillingSpeakerDisplay;

    private static string SpeakerDisplayLabel(SpeakerDisplayMode mode) => mode switch
    {
        SpeakerDisplayMode.NameWithNumber => L.T("姓名（编号）"),
        SpeakerDisplayMode.NumberOnly => L.T("仅编号（匿名）"),
        _ => L.T("仅姓名"),
    };

    private void RenderSpeakerDisplayBox(Session s)
    {
        if (SpeakerDisplayBox.IsDropDownOpen) return;
        var current = s.SpeakerDisplay?.ToString() ?? "";
        var itemsKey = (model.Settings.SpeakerDisplay, L.Language);
        var fullKey = (current, model.Settings.SpeakerDisplay, L.Language);
        if (SpeakerDisplayBox.Items.Count > 0 && speakerDisplayBoxKey == fullKey &&
            string.Equals((SpeakerDisplayBox.SelectedItem as ComboBoxItem)?.Tag as string, current, StringComparison.Ordinal))
            return;

        fillingSpeakerDisplay = true;
        if (SpeakerDisplayBox.Items.Count > 0 && speakerDisplayItemsKey == itemsKey)
        {
            var matched = SpeakerDisplayBox.Items.Cast<ComboBoxItem>().FirstOrDefault(i => string.Equals(i.Tag as string, current, StringComparison.Ordinal));
            SpeakerDisplayBox.SelectedItem = matched ?? SpeakerDisplayBox.Items[0];
            speakerDisplayBoxKey = fullKey;
            fillingSpeakerDisplay = false;
            return;
        }
        SpeakerDisplayBox.Items.Clear();
        var options = new (string Tag, string Text)[]
        {
            ("", L.F("跟随默认（{0}）", SpeakerDisplayLabel(model.Settings.SpeakerDisplay))),
            (nameof(SpeakerDisplayMode.Name), L.T("仅姓名")),
            (nameof(SpeakerDisplayMode.NameWithNumber), L.T("姓名（编号）")),
            (nameof(SpeakerDisplayMode.NumberOnly), L.T("仅编号（匿名）")),
        };
        foreach (var (tag, text) in options)
        {
            var item = new ComboBoxItem { Content = text, Tag = tag };
            SpeakerDisplayBox.Items.Add(item);
            if (tag == current) SpeakerDisplayBox.SelectedItem = item;
        }
        if (SpeakerDisplayBox.SelectedItem == null && SpeakerDisplayBox.Items.Count > 0) SpeakerDisplayBox.SelectedIndex = 0;
        speakerDisplayItemsKey = itemsKey;
        speakerDisplayBoxKey = fullKey;
        fillingSpeakerDisplay = false;
    }

    private void SpeakerDisplay_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (fillingSpeakerDisplay || selected == null || SpeakerDisplayBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        SpeakerDisplayMode? picked = Enum.TryParse<SpeakerDisplayMode>(tag, out var parsed) ? parsed : null;
        var s = model.Store.Get(selected);
        if (s == null || s.SpeakerDisplay == picked) return;
        model.Store.SetSpeakerDisplay(selected, picked);
        ShowDetail(selected);
    }

    /// The meeting's template: its own pick, else the default (marked so).
    private void RenderTemplateBox(Session s)
    {
        if (TemplateBox.IsDropDownOpen) return;
        var chosen = model.TemplateFor(s).Id;
        var templates = model.Templates;
        var keyBuilder = new System.Text.StringBuilder();
        keyBuilder.Append(L.Language).Append('|').Append(model.Settings.DefaultTemplateId);
        foreach (var t in templates)
            keyBuilder.Append('|').Append(t.Id).Append('\u001F').Append(t.BuiltIn ? '1' : '0')
                .Append('\u001F').Append(t.Name).Append('\u001F').Append(t.Description);
        var itemsKey = keyBuilder.ToString();
        if (TemplateBox.Items.Count > 0 && string.Equals(templateBoxItemsKey, itemsKey, StringComparison.Ordinal))
        {
            if (string.Equals(templateBoxSelectedId, chosen, StringComparison.Ordinal) &&
                string.Equals((TemplateBox.SelectedItem as ComboBoxItem)?.Tag as string, chosen, StringComparison.Ordinal))
                return;
            fillingTemplates = true;
            var matched = TemplateBox.Items.Cast<ComboBoxItem>().FirstOrDefault(i => string.Equals(i.Tag as string, chosen, StringComparison.Ordinal));
            if (matched != null) TemplateBox.SelectedItem = matched;
            templateBoxSelectedId = chosen;
            fillingTemplates = false;
            return;
        }
        fillingTemplates = true;
        TemplateBox.Items.Clear();
        foreach (var t in templates)
        {
            var item = UiText.Bind(new ComboBoxItem
            {
                Content = t.Id == model.Settings.DefaultTemplateId ? L.F("{0}（默认）", t.BuiltIn ? L.T(t.Name) : t.Name) : t.BuiltIn ? L.T(t.Name) : t.Name, Tag = t.Id, ToolTip = t.BuiltIn ? L.T(t.Description) : t.Description,
            }, ("Content", () => t.Id == model.Settings.DefaultTemplateId ? L.F("{0}（默认）", t.BuiltIn ? L.T(t.Name) : t.Name) : t.BuiltIn ? L.T(t.Name) : t.Name));
            TemplateBox.Items.Add(item);
            if (t.Id == chosen) TemplateBox.SelectedItem = item;
        }
        templateBoxItemsKey = itemsKey;
        templateBoxSelectedId = chosen;
        fillingTemplates = false;
    }

    /// A new template for this meeting: rewrite its notes in that shape (a live meeting picks it up
    /// at its next update).
    private void Template_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (fillingTemplates || selected == null || TemplateBox.SelectedItem is not ComboBoxItem { Tag: string tid }) return;
        var s = model.Store.Get(selected);
        if (s == null || model.TemplateFor(s).Id == tid) return;
        model.Store.SetTemplate(selected, tid == model.Settings.DefaultTemplateId ? null : tid);
        if (selected == model.LiveSessionId)
        {
            UiText.Set(NotesBtn, "ToolTip", () => L.T("下一次更新起按新模板整理"));
            model.Notes.UpdateNow();
            return;
        }
        if (model.Ai.HasKey && s.Lines.Count > 0)
        {
            model.Notes.Generate(selected);
            ShowDetail(selected);
            NotesScroll.ScrollToTop();
        }
    }

    private void Glossary_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).OpenGlossary();

    /// Under a name or term the AI found misheard: add it to the glossary, or say it is there.
    private UIElement? LearnButton(NoteTerm t)
    {
        if (t.Heard.Count == 0 || t.Name.Trim().Length == 0) return null;
        if (model.Glossary.Knows(t.Name, t.Heard))
            return new TextBlock { Text = L.T("✓ 已在词库"), FontSize = 11, Foreground = Theme.OnAir, Margin = new Thickness(0, 4, 0, 0) };
        var b = new Button
        {
            Content = L.T("＋ 加入词库"), Style = (Style)FindResource("GhostBtn"), FontSize = 11, Padding = new Thickness(0, 2, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-2, 2, 0, 0),
            ToolTip = L.F("以后识别成「{0}」时自动改成「{1}」", string.Join("、", t.Heard), t.Name),
        };
        b.Click += (_, _) =>
        {
            model.Glossary.Learn(t.Name, t.Heard, t.Note);
            model.Say(L.F("「{0}」已加入词库", t.Name));
        };
        return b;
    }

    /// Right-click on a transcript line: copy, correct the selected word into the glossary, or edit/delete the line.
    private void Src_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not SelectableText box) return;
        var picked = box.Selection.Text.Trim();
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = L.T("复制"), Command = ApplicationCommands.Copy, CommandTarget = box });
        var usable = picked.Length is > 0 and <= 30 && !picked.Contains('\n');
        var fix = new MenuItem
        {
            Header = usable ? L.F("改正「{0}」并加入词库…", picked) : L.T("选中认错的字，可以改正并加入词库"),
            IsEnabled = usable,
        };
        fix.Click += (_, _) => FixWord(picked);
        menu.Items.Add(fix);
        if (box.DataContext is LineVM vm && selected != null)
        {
            menu.Items.Add(new Separator());
            var edit = new MenuItem { Header = L.T("编辑此句") };
            edit.Click += (_, _) => BeginInlineEdit(vm);
            menu.Items.Add(edit);
            if (vm.DstVisibility == Visibility.Visible)
            {
                var editModal = new MenuItem { Header = L.T("编辑原文与译文…") };
                editModal.Click += (_, _) => EditLine(vm);
                menu.Items.Add(editModal);
            }
            var del = new MenuItem
            {
                Header = L.T("删除此句"),
                Foreground = Theme.Danger,
            };
            del.Click += (_, _) => DeleteLineConfirm(vm);
            menu.Items.Add(del);
        }
        box.ContextMenu = menu;
    }

    private void EditLine_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm }) return;
        e.Handled = true;
        BeginInlineEdit(vm);
    }

    private void LineRow_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not FrameworkElement { DataContext: LineVM vm }) return;
        if (vm.IsEditing || IsInteractiveLineRowElement(e.OriginalSource as DependencyObject, sender as DependencyObject)) return;
        e.Handled = true;
        BeginInlineEdit(vm);
    }

    private static bool IsInteractiveLineRowElement(DependencyObject? source, DependencyObject? stopAt)
    {
        var cur = source;
        while (cur != null && !ReferenceEquals(cur, stopAt))
        {
            if (cur is SelectableText or TextBoxBase or ButtonBase)
                return true;
            if (cur is FrameworkElement fe && fe.Name is "whoChip" or "replayChip" or "starChip" or "editLineBtn" or "lineEditPanel")
                return true;
            cur = cur is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void BeginInlineEdit(LineVM vm)
    {
        if (selected == null) return;
        if (editingLine != null && !ReferenceEquals(editingLine, vm)) CancelInlineEdit();
        if (ReferenceEquals(editingLine, vm) && vm.IsEditing) return;
        vm.EditDraft = vm.Src;
        vm.IsEditing = true;
        editingLine = vm;
        editingLineNeedsInitialFocus = true;
    }

    private bool CancelInlineEdit()
    {
        var cancelled = false;
        editingLineNeedsInitialFocus = false;
        if (editingLine != null)
        {
            var vm = editingLine;
            editingLine = null;
            vm.IsEditing = false;
            vm.EditDraft = "";
            cancelled = true;
        }
        foreach (var line in lines)
        {
            if (!line.IsEditing) continue;
            line.IsEditing = false;
            line.EditDraft = "";
            cancelled = true;
        }
        return cancelled;
    }

    private void CommitInlineEdit(LineVM? vm = null)
    {
        vm ??= editingLine;
        if (vm == null) return;
        var trimmed = (vm.EditDraft ?? "").Trim();
        if (trimmed.Length == 0)
        {
            model.Say(L.T("原文不能为空"));
            return;
        }
        var id = selected;
        editingLine = null;
        editingLineNeedsInitialFocus = false;
        vm.IsEditing = false;
        vm.EditDraft = "";
        if (id == null || string.Equals(trimmed, vm.Src, StringComparison.Ordinal)) return;
        if (model.UpdateLineText(id, vm.Id, trimmed))
        {
            vm.Src = trimmed;
            vm.Fixes = null;
            if (model.Store.Get(id) is { EndedAt: not null } &&
                model.Store.GroupOf(id) is { } gid &&
                model.Store.GroupExportFolder(gid) != null)
                _ = model.TryAutoExportAsync(id, quiet: true);
            ShowDetail(id);
            model.Say(L.T("已保存修改"));
        }
    }

    private void SaveInlineEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LineVM vm }) CommitInlineEdit(vm);
    }

    private void CancelInlineEdit_Click(object sender, RoutedEventArgs e) => CancelInlineEdit();

    private void InlineEditor_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not TextBox tb || !tb.IsVisible || !editingLineNeedsInitialFocus) return;
        if (!ReferenceEquals(tb.DataContext, editingLine) || !editingLine.IsEditing) return;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            if (!editingLineNeedsInitialFocus || !tb.IsVisible || !ReferenceEquals(tb.DataContext, editingLine) || !editingLine.IsEditing)
                return;
            editingLineNeedsInitialFocus = false;
            if (!tb.IsKeyboardFocusWithin)
            {
                tb.Focus();
                tb.CaretIndex = tb.Text.Length;
            }
        });
    }

    private void InlineEditor_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox tb) return;
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelInlineEdit();
            return;
        }
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            CommitInlineEdit(tb.DataContext as LineVM);
        }
    }

    private void EditLine(LineVM vm)
    {
        if (selected is not { } id || model.Store.Get(id) is not { } s) return;
        var line = s.Lines.FirstOrDefault(l => l.Id == vm.Id);
        if (line == null) return;
        if (LineEditWindow.Ask(this, vm.Who, vm.Time, line.Src, line.Dst) is not { } answer) return;
        if (answer.Deleted)
        {
            if (model.DeleteLine(id, vm.Id))
            {
                ShowDetail(id);
                model.Say(L.T("已删除该句"));
            }
            return;
        }
        if (model.UpdateLineText(id, vm.Id, answer.Src, answer.Dst))
        {
            ShowDetail(id);
            model.Say(L.T("已保存修改"));
        }
    }

    private void DeleteLineConfirm(LineVM vm)
    {
        if (selected is not { } id || model.Store.Get(id) is not { } s) return;
        if (s.Lines.All(l => l.Id != vm.Id)) return;
        if (!LineEditWindow.ConfirmDelete(this)) return;
        if (model.DeleteLine(id, vm.Id))
        {
            ShowDetail(id);
            model.Say(L.T("已删除该句"));
        }
    }

    private void FixWord(string heard)
    {
        if (selected is not { } id || model.Store.Get(id) is not { } s) return;
        var count = s.Lines.Sum(l => Glossary.CountOf(l.Src, heard));
        if (TermFixWindow.Ask(this, heard, count) is not { } answer) return;
        if (answer.Text == heard)
        {
            // Written right already: keep the spelling, so sound-alikes are corrected to it.
            model.Glossary.Learn(heard, []);
            model.Say(L.F("「{0}」已加入词库", heard));
            return;
        }
        model.Glossary.Learn(answer.Text, [heard]);
        var changed = answer.Everywhere ? model.CorrectMeeting(id, heard, answer.Text) : 0;
        model.Say(changed > 0 ? L.F("已加入词库，这场会议改正了 {0} 处", changed) : L.F("「{0}」已加入词库", answer.Text));
    }

    private void Templates_Click(object sender, RoutedEventArgs e) =>
        ((App)Application.Current).OpenTemplates(selected is { } id ? model.TemplateFor(model.Store.Get(id)).Id : null);

    private void Generate_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null) return;
        StartGenerateNotes(selected);
    }

    private void StartGenerateNotes(string id)
    {
        if (model.Inbox?.Automation.Active(id) == true) return;
        var s = model.Store.Get(id);
        if (s == null) return;
        if (!model.Ai.HasKey)
        {
            model.Say(L.T("在「设置 › AI 服务」里接入一个大模型后可以生成纪要。"));
            ((App)Application.Current).OpenSettings();
            return;
        }
        if (s.Lines.Count == 0)
        {
            model.Say(L.T("这场会议还没有对话内容"));
            return;
        }
        waitingNotesSessionId = id;
        NotesScroll.ScrollToTop();
        model.Notes.Generate(id);
        notesKey = null;
        ShowDetail(id);
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null || sender is not Button button) return;
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var items = new (string Label, string Format)[]
        {
            ("Word 文档 (.docx)", "docx"),
            ("Markdown (.md)", "md"),
            ("Markdown 与附件 (.zip)", "md-bundle"),
            ("文本 (.txt)", "txt"),
            ("双语字幕 (.srt)", "srt-bilingual"),
            ("原文字幕 (.srt)", "srt-source"),
            ("双语字幕 (.vtt)", "vtt-bilingual"),
        };
        foreach (var (label, fmt) in items)
        {
            if (fmt == "srt-bilingual") menu.Items.Add(new Separator());
            var item = UiText.Bind(new MenuItem(), ("Header", () => L.T(label)));
            item.Click += (_, _) => ExportTo(fmt);
            menu.Items.Add(item);
        }
        button.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private async void ExportTo(string format)
    {
        if (selected == null || model.Store.Snapshot(selected) is not { } s) return;
        var name = string.Concat(s.DisplayTitle.Split(Path.GetInvalidFileNameChars()));
        var (extension, filter) = format switch
        {
            "docx" => (".docx", L.T("Word 文档 (.docx)")),
            "md" => (".md", "Markdown (.md)"),
            "md-bundle" => (".zip", L.T("Markdown 与附件 (.zip)")),
            "srt-bilingual" => (".srt", L.T("双语字幕 (.srt)")),
            "srt-source" => (".srt", L.T("原文字幕 (.srt)")),
            "vtt-bilingual" => (".vtt", L.T("双语字幕 (.vtt)")),
            _ => (".txt", L.T("文本 (.txt)")),
        };
        var dlg = new SaveFileDialog { FileName = name + extension, Filter = filter + "|*" + extension, DefaultExt = extension, AddExtension = true };
        if (dlg.ShowDialog(this) != true) return;
        var targetFile = dlg.FileName;
        var temporary = targetFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var speakerDisplay = model.Settings.SpeakerDisplay;
        try
        {
            await Task.Run(() =>
            {
                var utf8NoBom = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                switch (format)
                {
                    case "docx":
                        File.WriteAllBytes(temporary, WordExport.Create(s, speakerDisplay));
                        break;
                    case "md-bundle":
                        using (var fs = File.Create(temporary))
                            TranscriptExport.WriteMarkdown(fs, s, model.Store.SessionFolder(s.Id), model.Settings.SpeakerDisplay, model.Store.Videos(s.Id), bundle: true);
                        break;
                    case "srt-bilingual":
                        File.WriteAllText(temporary, TranscriptExport.Srt(s, TranscriptExport.SubtitleTrack.Bilingual, includeSpeaker: false, speakerDisplay), utf8NoBom);
                        break;
                    case "srt-source":
                        File.WriteAllText(temporary, TranscriptExport.Srt(s, TranscriptExport.SubtitleTrack.SourceOnly, includeSpeaker: false, speakerDisplay), utf8NoBom);
                        break;
                    case "vtt-bilingual":
                        File.WriteAllText(temporary, TranscriptExport.Vtt(s, TranscriptExport.SubtitleTrack.Bilingual, includeSpeaker: false, speakerDisplay), utf8NoBom);
                        break;
                    default:
                        File.WriteAllText(temporary, TranscriptExport.Markdown(s, speakerDisplay));
                        break;
                }
                File.Move(temporary, targetFile, overwrite: true);
            });
            if (!libraryClosed) Native.Open(Path.GetDirectoryName(targetFile)!);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            Log.Debug($"export: failed {error.GetType().Name}");
            if (!libraryClosed)
                Dialog.Confirm(this, L.T("导出失败"), L.T("请检查文件是否正被占用，以及保存位置是否可写。"), L.T("确定"));
        }
        finally { if (File.Exists(temporary)) { try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } } }
    }

    private void DeleteSession(string id)
    {
        if (id == model.Store.LiveId || model.Store.Get(id) is not { } session) return;
        if (!Dialog.Confirm(this, L.F("删除「{0}」？", session.DisplayTitle), L.T("逐字稿和纪要会一起删掉，删除后无法恢复。"), L.T("删除"), danger: true)) return;
        LibraryAction(() => model.Store.Delete(id));
        todoBadgeDirty = true;
        if (selected == id && model.Store.Get(id) == null) selected = null;
        RefreshList();
    }

    // Keep the settings row and at least two tree rows reachable even with both live and merge controls.
    private void Sidebar_SizeChanged(object sender, SizeChangedEventArgs e) =>
        SidebarTools.MaxHeight = Math.Max(100, e.NewSize.Height - 148);

    private void Title_LostFocus(object sender, RoutedEventArgs e) => SaveTitle();

    private void UserNotes_TextChanged(object sender, TextChangedEventArgs e)
    {
        UserNotesPlaceholder.Visibility = string.IsNullOrEmpty(UserNotesBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UserNotes_GotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        UserNotesCard.BorderBrush = Theme.Primary;
    }

    private void UserNotes_LostFocus(object sender, RoutedEventArgs e)
    {
        UserNotesCard.BorderBrush = Theme.Line;
        if (selected is not { } id || model.Store.Get(id) is not { } s) return;
        var next = string.IsNullOrWhiteSpace(UserNotesBox.Text) ? null : UserNotesBox.Text.Trim();
        if (string.Equals(s.UserNotes, next, StringComparison.Ordinal)) return;
        model.Store.SetUserNotes(id, next);
        UserNotesSavedHint.Foreground = Theme.OnAir;
        UserNotesSavedHint.Text = L.T("✓ 已保存");
    }

    private async void CaptureSnapshot_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } id || model.Store.Snapshot(id) is not { } s) return;
        var prevState = WindowState;
        byte[]? png;
        try
        {
            WindowState = WindowState.Minimized;
            await Task.Delay(180);
            png = ScreenSnipWindow.Capture();
        }
        finally
        {
            if (!libraryClosed)
            {
                WindowState = prevState == WindowState.Minimized ? WindowState.Normal : prevState;
                if (LiveHost.IsVisible) Native.PresentMeeting(this);
                else Activate();
            }
        }
        if (png == null) return;
        var t = s.Id == model.LiveSessionId
            ? Math.Max(0, (DateTime.UtcNow - s.StartedAt.ToUniversalTime()).TotalSeconds)
            : s.Lines.LastOrDefault()?.T ?? 0;
        model.AttachSnapshot(id, t, png);
        ShowDetail(id);
    }

    private static System.Windows.Media.Imaging.BitmapSource? TryDecodeImage(string path, int? decodePixelWidth = null)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            if (decodePixelWidth is { } w) bmp.DecodePixelWidth = w;
            bmp.StreamSource = fs;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex)
        {
            Log.Debug($"snapshot: decode failed ({ex.GetType().Name})");
            return null;
        }
    }

    private void RenderSnapshots(Session session)
    {
        var items = session.Snapshots;
        if (items == null || items.Count == 0)
        {
            snapshotsLoadVersion++;
            snapshotsKey = null;
            snapshotsSessionId = null;
            SnapshotsStrip.Children.Clear();
            SnapshotsCard.Visibility = Visibility.Collapsed;
            return;
        }
        var ordered = items.OrderBy(x => x.T).ToList();
        var keyParts = new System.Text.StringBuilder();
        keyParts.Append(session.Id).Append('|').Append(model.Ai.HasKey ? '1' : '0').Append('|').Append(L.Language);
        foreach (var snap in ordered)
        {
            keyParts.Append('|').Append(snap.Id).Append(':').Append(snap.FileName)
                .Append(':').Append(snap.CreatedAt.Ticks)
                .Append(':').Append(snap.Caption?.Length ?? -1);
            if (!string.IsNullOrEmpty(snap.Caption)) keyParts.Append(':').Append(snap.Caption);
        }
        var nextKey = keyParts.ToString();
        if (nextKey == snapshotsKey) return;
        snapshotsKey = nextKey;

        // Avoid flashing thumbnails and delete buttons from the previous session while decoding asynchronously.
        if (!string.Equals(snapshotsSessionId, session.Id, StringComparison.Ordinal))
        {
            snapshotsSessionId = session.Id;
            SnapshotsStrip.Children.Clear();
            SnapshotsCard.Visibility = Visibility.Collapsed;
        }

        // Keep cache bounded to the active session.
        foreach (var stale in snapshotCache.Keys.Where(k => k.SessionId != session.Id).ToList())
            snapshotCache.Remove(stale);

        var version = ++snapshotsLoadVersion;
        var folder = Path.Combine(model.Store.SessionFolder(session.Id), "snapshots");
        var existingCache = new Dictionary<(string SessionId, string SnapId, string FileName, DateTime MtimeUtc), System.Windows.Media.Imaging.BitmapSource?>(snapshotCache);
        _ = LoadAndRenderSnapshotsAsync(version, session.Id, session.StartedAt.ToLocalTime(), model.Ai.HasKey, folder, ordered, existingCache);
    }

    private async Task LoadAndRenderSnapshotsAsync(
        int version,
        string sessionId,
        DateTime localStart,
        bool hasAiKey,
        string folder,
        List<MeetingSnapshot> ordered,
        Dictionary<(string SessionId, string SnapId, string FileName, DateTime MtimeUtc), System.Windows.Media.Imaging.BitmapSource?> existingCache)
    {
        var loaded = await Task.Run(() =>
        {
            var list = new List<(MeetingSnapshot Snap, string ImgPath, bool Exists, DateTime MtimeUtc, System.Windows.Media.Imaging.BitmapSource? Image)>(ordered.Count);
            foreach (var snap in ordered)
            {
                var imgPath = Path.Combine(folder, snap.FileName);
                var exists = File.Exists(imgPath);
                var mtime = DateTime.MinValue;
                if (exists)
                {
                    try { mtime = File.GetLastWriteTimeUtc(imgPath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { exists = false; }
                }
                System.Windows.Media.Imaging.BitmapSource? bmp = null;
                if (exists)
                {
                    var cacheKey = (sessionId, snap.Id, snap.FileName, mtime);
                    if (!existingCache.TryGetValue(cacheKey, out bmp))
                        bmp = TryDecodeImage(imgPath, decodePixelWidth: 360);
                }
                list.Add((snap, imgPath, exists, mtime, bmp));
            }
            return list;
        });

        if (libraryClosed || version != snapshotsLoadVersion || selected != sessionId) return;

        SnapshotsStrip.Children.Clear();
        SnapshotsCard.Visibility = Visibility.Visible;
        SnapshotsCountText.Text = L.F("{0} 张截图", ordered.Count);
        var lightboxItems = new List<SnapshotLightboxItem>();

        foreach (var (snap, imgPath, exists, mtime, bmp) in loaded)
        {
            if (!exists) continue;
            snapshotCache[(sessionId, snap.Id, snap.FileName, mtime)] = bmp;

            var tile = new Border
            {
                Width = 204,
                Background = Theme.FieldBg,
                BorderBrush = Theme.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8),
                Margin = new Thickness(0, 0, 10, 0),
            };
            var stack = new StackPanel();

            var capturedTime = NotesPrompt.ClockAt(localStart, snap.T);
            var itemIndex = lightboxItems.Count;
            if (bmp != null)
                lightboxItems.Add(new SnapshotLightboxItem(imgPath, capturedTime, snap.Caption));
            var thumbBorder = new Border
            {
                Height = 104,
                CornerRadius = new CornerRadius(8),
                ClipToBounds = true,
                Cursor = bmp != null ? Cursors.Hand : Cursors.Arrow,
                Background = bmp != null ? Theme.InkStrong : Theme.SurfaceAlt,
                Child = bmp != null
                    ? new Image { Source = bmp, Stretch = System.Windows.Media.Stretch.UniformToFill }
                    : new TextBlock
                    {
                        Text = L.T("截图无法读取"),
                        FontSize = 11.5,
                        Foreground = Theme.Grey,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                ToolTip = bmp != null ? L.T("点击查看大图") : L.T("截图文件已损坏或暂不可读取"),
            };
            if (bmp != null)
                thumbBorder.MouseLeftButtonUp += (_, _) => ShowImageLightbox(lightboxItems, itemIndex);
            stack.Children.Add(thumbBorder);

            var meta = new DockPanel { Margin = new Thickness(0, 7, 0, 0) };
            var delBtn = new Button
            {
                Content = "×",
                Style = (Style)FindResource("GhostBtn"),
                FontSize = 12,
                Padding = new Thickness(5, 0, 5, 0),
                ToolTip = L.T("删除截图"),
            };
            var snapId = snap.Id;
            var sid = sessionId;
            delBtn.Click += (_, _) =>
            {
                model.Store.RemoveSnapshot(sid, snapId);
                ShowDetail(sid);
            };
            DockPanel.SetDock(delBtn, Dock.Right);
            meta.Children.Add(delBtn);

            if (bmp != null && string.IsNullOrWhiteSpace(snap.Caption) && hasAiKey)
            {
                var visionBtn = new Button
                {
                    Content = L.T("AI 识图"),
                    Style = (Style)FindResource("GhostBtn"),
                    FontSize = 11,
                    Foreground = Theme.Primary,
                    Padding = new Thickness(6, 0, 6, 0),
                    Margin = new Thickness(0, 0, 2, 0),
                };
                visionBtn.Click += async (_, _) =>
                {
                    visionBtn.IsEnabled = false;
                    visionBtn.Content = L.T("识图中…");
                    var ok = await model.DescribeSnapshotAsync(sid, snapId);
                    if (!ok) model.Say(L.T("当前模型暂不支持识图，请换用支持视觉的模型"));
                    ShowDetail(sid);
                };
                DockPanel.SetDock(visionBtn, Dock.Right);
                meta.Children.Add(visionBtn);
            }

            meta.Children.Add(new TextBlock
            {
                Text = capturedTime,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = Theme.Primary,
                VerticalAlignment = VerticalAlignment.Center,
            });
            stack.Children.Add(meta);

            if (!string.IsNullOrWhiteSpace(snap.Caption))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = snap.Caption,
                    FontSize = 11.5,
                    Foreground = Theme.Grey,
                    TextWrapping = TextWrapping.Wrap,
                    MaxHeight = 46,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 4, 0, 0),
                    ToolTip = snap.Caption,
                });
            }

            tile.Child = stack;
            SnapshotsStrip.Children.Add(tile);
        }
    }

    private void ShowImageLightbox(IReadOnlyList<SnapshotLightboxItem> items, int startIndex)
    {
        if (items.Count == 0) return;
        if (lightboxWindow != null)
        {
            lightboxWindow.ShowItems(items, startIndex);
            if (!lightboxWindow.IsVisible) lightboxWindow.Show();
            lightboxWindow.Activate();
            return;
        }
        var win = new SnapshotLightboxWindow(items, startIndex, path => TryDecodeImage(path), model.Say)
        {
            Owner = this,
        };
        lightboxWindow = win;
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(lightboxWindow, win))
                lightboxWindow = null;
        };
        win.Show();
    }

    private void ExpandNotes_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } id || model.Store.Snapshot(id) is not { } s) return;
        if (scratchpadWindow != null)
        {
            if (scratchpadSessionId == id)
            {
                if (!scratchpadWindow.IsVisible) scratchpadWindow.Show();
                scratchpadWindow.Activate();
                return;
            }
            scratchpadWindow.Close();
        }
        var win = new ScratchpadWindow(s, text =>
        {
            model.Store.SetUserNotes(id, text);
            if (selected == id)
            {
                UserNotesBox.Text = text ?? "";
                UserNotesPlaceholder.Visibility = string.IsNullOrEmpty(UserNotesBox.Text) ? Visibility.Visible : Visibility.Collapsed;
                UserNotesSavedHint.Foreground = Theme.OnAir;
                UserNotesSavedHint.Text = L.T("✓ 已保存");
            }
        }) { Owner = this };
        scratchpadWindow = win;
        scratchpadSessionId = id;
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(scratchpadWindow, win))
            {
                scratchpadWindow = null;
                scratchpadSessionId = null;
            }
        };
        win.Show();
    }

    private void EnableKeepAudio_Click(object sender, RoutedEventArgs e)
    {
        if (model.Settings.KeepAudio) return;
        model.Settings.KeepAudio = true;
        model.SaveSettings();
        UpdateAudioFileMissingUi(show: AudioFileMissing.Visibility == Visibility.Visible);
        model.Say(L.T("已开启本机录音回听，今后的会议结束后可点句回听"));
    }

    private void UpdateAudioFileMissingUi(bool show)
    {
        AudioFileMissing.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        var keep = model.Settings.KeepAudio;
        EnableKeepAudioBtn.Visibility = keep ? Visibility.Collapsed : Visibility.Visible;
        UiText.Set(AudioFileMissingText, "Text", () => keep
            ? L.T("本场会议未保留本地录音")
            : L.T("本场会议未保留本地录音，可在「设置 › 会议」开启录音回听"));
    }

    private void RenderAudioSection(Session session)
    {
        var sessionId = session.Id;
        var folder = model.Store.SessionFolder(sessionId);
        var switchedSession = !string.Equals(audioSectionSessionId, sessionId, StringComparison.Ordinal);
        audioSectionSessionId = sessionId;
        if (switchedSession)
        {
            audioTimer.Stop();
            pendingPlayLineId = null;
            ClearPlayingLine();
            currentAudioPath = null;
            AudioReplayBar.Visibility = Visibility.Collapsed;
            AudioFileActions.Visibility = Visibility.Collapsed;
            UpdateAudioFileMissingUi(show: false);
        }
        var ver = Interlocked.Increment(ref audioLoadVersion);
        _ = LoadAudioSectionAsync(ver, sessionId, folder);
    }

    private async Task LoadAudioSectionAsync(int version, string sessionId, string folder)
    {
        string? path = null;
        bool loaded = false;
        await Task.Run(() =>
        {
            audioLoadGate.Wait();
            try
            {
                if (libraryClosed || version != Volatile.Read(ref audioLoadVersion)) return;
                path = AudioArchive.FindAudioFile(folder);
                if (path != null)
                {
                    if (libraryClosed || version != Volatile.Read(ref audioLoadVersion)) return;
                    loaded = audioPlayer.Load(path);
                }
                else
                {
                    audioPlayer.Unload();
                }
            }
            catch (ObjectDisposedException)
            {
                loaded = false;
            }
            finally
            {
                audioLoadGate.Release();
            }
        });
        if (libraryClosed || version != Volatile.Read(ref audioLoadVersion) || selected != sessionId) return;
        ApplyAudioPath(path, loadSync: false, alreadyLoaded: loaded);
    }

    private void ApplyAudioPath(string? path, bool loadSync = false, bool alreadyLoaded = false)
    {
        if (!string.Equals(path, currentAudioPath, StringComparison.OrdinalIgnoreCase))
        {
            audioTimer.Stop();
            if (path == null || !alreadyLoaded) audioPlayer.Unload();
            pendingPlayLineId = null;
            ClearPlayingLine();
        }
        currentAudioPath = path;
        FocusHistory.AllowReplay(path != null && !model.IsListening);
        AudioReplayBar.IsEnabled = !model.IsListening;
        AudioReplayBar.Visibility = path != null ? Visibility.Visible : Visibility.Collapsed;
        AudioFileActions.Visibility = AudioReplayBar.Visibility;
        foreach (var line in lines) line.CanReplay = path != null;
        UpdateAudioFileMissingUi(show: path == null && selected != null && selected != model.Store.LiveId);
        if (path != null)
        {
            if (alreadyLoaded)
            {
                RefreshAudioBar();
            }
            else if (loadSync)
            {
                audioPlayer.Load(path);
                RefreshAudioBar();
            }
            else if (selected is { } sid)
            {
                var ver = Interlocked.Increment(ref audioLoadVersion);
                var folder = model.Store.SessionFolder(sid);
                _ = LoadAudioSectionAsync(ver, sid, folder);
            }
        }
    }

    private static string FormatPlaybackRate(float rate) =>
        Math.Abs(rate - MathF.Round(rate)) < 0.01f
            ? $"{MathF.Round(rate).ToString("0", CultureInfo.InvariantCulture)}x"
            : $"{rate.ToString("0.##", CultureInfo.InvariantCulture)}x";

    private void UpdateAudioSpeedButton()
    {
        if (AudioSpeedBtn == null) return;
        AudioSpeedBtn.Content = FormatPlaybackRate(audioPlayer.PlaybackRate);
    }

    private void ClearPlayingLine()
    {
        if (playingLineId == null) return;
        playingLineId = null;
        LineVM.MarkPlaying(lines, null);
    }

    private void SetPlayingLine(LineVM? target, bool scrollIfFollowing)
    {
        var nextId = target?.Id;
        if (string.Equals(playingLineId, nextId, StringComparison.Ordinal)) return;
        playingLineId = nextId;
        LineVM.MarkPlaying(lines, nextId);
        if (scrollIfFollowing && target != null && AudioFollowToggle?.IsChecked == true)
            ScrollToLineInView(target, resetFilterIfHidden: false);
    }

    private void RefreshAudioBar()
    {
        UpdateAudioSpeedButton();
        if (currentAudioPath == null || !audioPlayer.IsLoaded)
        {
            audioTimer.Stop(); pendingPlayLineId = null; ClearPlayingLine();
            SpeechTimeline.SetPlayhead(-1, 1);
            return;
        }
        AudioPlayBtn.Content = FloraIcons.Icon(audioPlayer.IsPlaying ? FloraIcons.Pause : FloraIcons.Play, 11, Theme.OnPrimaryText);
        var pos = audioPlayer.PositionSeconds; var dur = Math.Max(0.1, audioPlayer.DurationSeconds);
        SpeechTimeline.SetPlayhead(pos, dur);
        AudioClockText.Text = $"{TranscriptExport.Clock(pos)} / {TranscriptExport.Clock(dur)}";
        if (!draggingAudioSlider)
        {
            AudioSlider.Maximum = dur;
            AudioSlider.Value = Math.Clamp(pos, 0, dur);
        }
        if (audioPlayer.IsPlaying)
        {
            if (lines.Count > 0)
            {
                LineVM? active = null;
                if (pendingPlayLineId != null)
                {
                    if (pos >= pendingPlayLineTargetT - 0.05 || pos < pendingPlayLineTargetT - 1.0)
                        pendingPlayLineId = null;
                    else
                        active = lines.FirstOrDefault(l => l.Id == pendingPlayLineId);
                }
                if (active == null)
                {
                    var idx = LocalAudioPlayer.FindLineIndexAtTime(lineTimes, pos);
                    if (idx >= 0 && idx < lines.Count) active = lines[idx];
                }
                SetPlayingLine(active, scrollIfFollowing: true);
            }
            else
            {
                ClearPlayingLine();
            }
            if (!audioTimer.IsEnabled) audioTimer.Start();
        }
        else
        {
            if (audioTimer.IsEnabled) audioTimer.Stop();
            pendingPlayLineId = null;
            ClearPlayingLine();
        }
    }

    private bool IsLineFilterActive => lineFilterStarredOnly || !string.IsNullOrEmpty(lineFilterSpeaker);

    private static string SpeakerFilterKey(LineVM vm) =>
        vm.IsMe ? "me" : vm.Voice is { } v ? $"v:{v}" : $"who:{vm.Who}";

    private bool FilterTranscriptLine(object item)
    {
        if (item is not LineVM vm) return false;
        if (lineFilterStarredOnly && !vm.Starred) return false;
        if (!string.IsNullOrEmpty(lineFilterSpeaker) &&
            !string.Equals(SpeakerFilterKey(vm), lineFilterSpeaker, StringComparison.Ordinal))
            return false;
        return true;
    }

    private void RenderLineSpeakerFilter()
    {
        if (LineSpeakerFilterBox == null || LineSpeakerFilterBox.IsDropDownOpen) return;
        var speakers = new List<(string Key, string Label)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var vm in lines)
        {
            var key = SpeakerFilterKey(vm);
            if (seen.Add(key)) speakers.Add((key, vm.Who));
        }
        var speakerCleared = !string.IsNullOrEmpty(lineFilterSpeaker) && !seen.Contains(lineFilterSpeaker);
        if (speakerCleared) lineFilterSpeaker = null;

        var sb = new System.Text.StringBuilder();
        sb.Append(L.Language).Append('|').Append(lineFilterSpeaker ?? "");
        foreach (var (key, label) in speakers)
            sb.Append('|').Append(key).Append('\u001F').Append(label);
        var nextKey = sb.ToString();
        if (LineSpeakerFilterBox.Items.Count > 0 && string.Equals(lineSpeakerFilterKey, nextKey, StringComparison.Ordinal))
            return;

        fillingLineSpeakerFilter = true;
        LineSpeakerFilterBox.Items.Clear();
        var allItem = new ComboBoxItem { Content = L.T("全部发言人"), Tag = "" };
        LineSpeakerFilterBox.Items.Add(allItem);
        ComboBoxItem? matched = null;
        foreach (var (key, label) in speakers)
        {
            var item = new ComboBoxItem { Content = label, Tag = key, ToolTip = label };
            LineSpeakerFilterBox.Items.Add(item);
            if (string.Equals(key, lineFilterSpeaker, StringComparison.Ordinal))
                matched = item;
        }
        LineSpeakerFilterBox.SelectedItem = matched ?? allItem;
        lineSpeakerFilterKey = nextKey;
        fillingLineSpeakerFilter = false;
        if (speakerCleared) linesView.Refresh();
    }

    private void UpdateLinesToolbarSummary()
    {
        if (LinesToolbarHint == null) return;
        if (!IsLineFilterActive)
        {
            UiText.Set(LinesToolbarHint, "Text", () => L.T("逐字稿"));
            return;
        }
        var shownCount = LinesList.Items.Count;
        var totalCount = lines.Count;
        UiText.Set(LinesToolbarHint, "Text", () => L.F("逐字稿 ({0}/{1})", shownCount, totalCount));
    }

    private void UpdateStarBadgeCount(int starredCount)
    {
        UserNotesStarBadge.Visibility = starredCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (starredCount > 0) UiText.Set(UserNotesStarText, "Text", () => L.F("★ {0} 句已标星", starredCount));
    }

    private void ResetLineFilter(bool refreshView = true)
    {
        var wasActive = IsLineFilterActive;
        fillingLineSpeakerFilter = true;
        lineFilterStarredOnly = false;
        lineFilterSpeaker = null;
        lineSpeakerFilterKey = null;
        if (LineFilterAllBtn != null) LineFilterAllBtn.IsChecked = true;
        if (LineFilterStarredBtn != null) LineFilterStarredBtn.IsChecked = false;
        if (LineSpeakerFilterBox != null && LineSpeakerFilterBox.Items.Count > 0)
            LineSpeakerFilterBox.SelectedIndex = 0;
        fillingLineSpeakerFilter = false;
        if (refreshView && wasActive)
        {
            linesView.Refresh();
            UpdateLinesToolbarSummary();
        }
    }

    private bool FilteredLinesMembershipChanged()
    {
        var shown = LinesList.Items;
        var expectedIndex = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var vm = lines[i];
            if (!FilterTranscriptLine(vm)) continue;
            if (expectedIndex >= shown.Count || !ReferenceEquals(shown[expectedIndex], vm))
                return true;
            expectedIndex++;
        }
        return expectedIndex != shown.Count;
    }

    private void CancelEditingIfHiddenFromView()
    {
        if (editingLine != null && LinesList.Items.IndexOf(editingLine) < 0)
            CancelInlineEdit();
    }

    private void ApplyLineFilter(bool starredOnly, string? speakerKey)
    {
        fillingLineSpeakerFilter = true;
        lineFilterStarredOnly = starredOnly;
        lineFilterSpeaker = string.IsNullOrEmpty(speakerKey) ? null : speakerKey;
        if (LineFilterAllBtn != null) LineFilterAllBtn.IsChecked = !starredOnly;
        if (LineFilterStarredBtn != null) LineFilterStarredBtn.IsChecked = starredOnly;
        if (LineSpeakerFilterBox != null && LineSpeakerFilterBox.Items.Count > 0)
        {
            var targetTag = lineFilterSpeaker ?? "";
            var matched = LineSpeakerFilterBox.Items.Cast<ComboBoxItem>()
                .FirstOrDefault(i => string.Equals(i.Tag as string, targetTag, StringComparison.Ordinal));
            LineSpeakerFilterBox.SelectedItem = matched ?? LineSpeakerFilterBox.Items[0];
        }
        lineSpeakerFilterKey = null;
        fillingLineSpeakerFilter = false;
        linesView.Refresh();
        CancelEditingIfHiddenFromView();
        UpdateLinesToolbarSummary();
    }

    private void LineFilterAll_Click(object sender, RoutedEventArgs e) =>
        ApplyLineFilter(starredOnly: false, speakerKey: lineFilterSpeaker);

    private void LineFilterStarred_Click(object sender, RoutedEventArgs e) =>
        ApplyLineFilter(starredOnly: true, speakerKey: lineFilterSpeaker);

    private void LineSpeakerFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (fillingLineSpeakerFilter || LineSpeakerFilterBox?.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        ApplyLineFilter(starredOnly: lineFilterStarredOnly, speakerKey: string.IsNullOrEmpty(tag) ? null : tag);
    }

    private void UserNotesStarBadge_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        ApplyLineFilter(starredOnly: true, speakerKey: null);
        if (LinesList.Items.Count > 0 && LinesList.Items[0] is LineVM first)
            ScrollToLineInView(first, resetFilterIfHidden: false);
    }

    private int ScrollToLineInView(LineVM vm, bool resetFilterIfHidden)
    {
        var viewIndex = LinesList.Items.IndexOf(vm);
        if (viewIndex < 0)
        {
            if (!resetFilterIfHidden) return -1;
            ResetLineFilter();
            viewIndex = LinesList.Items.IndexOf(vm);
            if (viewIndex < 0) return -1;
        }
        UpdateLayout();
        if (FindChild<VirtualizingStackPanel>(LinesList) is { } panel) panel.BringIndexIntoViewPublic(viewIndex);
        LinesList.UpdateLayout();
        if (LinesList.ItemContainerGenerator.ContainerFromIndex(viewIndex) is FrameworkElement row) row.BringIntoView();
        return viewIndex;
    }

    internal int QuoteIndex(double seconds, string exactText, string? lineId = null)
    {
        var matches = Enumerable.Range(0, lines.Count).Where(i => lines[i].T == seconds && lines[i].Src == exactText &&
            (string.IsNullOrEmpty(lineId) || lines[i].Id == lineId)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : -1;
    }

    internal bool OpenAt(string id, double seconds, string? exactText = null, string? lineId = null)
    {
        if (audioPlayer.IsPlaying) audioPlayer.Pause();
        LineVM.Locate(lines, null);
        if (!double.IsFinite(seconds) || seconds < 0 || !OpenSearchMeeting(id, "") || lines.Count == 0) return false;
        var at = exactText == null ? Enumerable.Range(0, lines.Count).MinBy(i => Math.Abs(lines[i].T - seconds))
            : QuoteIndex(seconds, exactText, lineId);
        if (at < 0) return false;
        LineVM.Locate(lines, lines[at].Id);
        ShowTranscriptAt(at);
        // Even meetings whose audio has expired can take the reader to the spoken line.
        if (currentAudioPath != null)
        {
            pendingPlayLineId = lines[at].Id;
            pendingPlayLineTargetT = lines[at].T;
            PlayEvidence(id, lines[at].T);
        }
        return true;
    }

    private void ShowTranscriptAt(int at)
    {
        if (at < 0 || at >= lines.Count) return;
        ScrollToLineInView(lines[at], resetFilterIfHidden: true);
    }

    private void PlayLine_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm } || selected is not { } id) return;
        e.Handled = true;
        pendingPlayLineId = vm.Id;
        pendingPlayLineTargetT = vm.T;
        if (TryReplay(id, vm.T) is { } warning)
        {
            pendingPlayLineId = null;
            model.Say(L.T(warning));
            return;
        }
        SetPlayingLine(vm, scrollIfFollowing: false);
    }

    private bool LocateTurn(string id, string lineId, double seconds)
    {
        if (selected != id || !lines.Any(l => l.Id == lineId && l.T == seconds)) return false;
        int at = LineVM.Locate(lines, lineId);
        ShowTranscriptAt(at);
        return true;
    }

    private string? OpenHighlight(string id, CoachEntry entry, bool replay)
    {
        if (replay && audioPlayer.IsPlaying) audioPlayer.Pause();
        LineVM.Locate(lines, null);
        if (selected != id || model.Store.Snapshot(id, freezeLines: true) is not { } session ||
            entry.Resolve(session) is not { } target)
            return "原话已删除或无法唯一定位。";
        if (!LocateTurn(id, target.Id, target.T)) return "原话已删除或无法唯一定位。";
        if (replay)
        {
            pendingPlayLineId = target.Id;
            pendingPlayLineTargetT = target.T;
            if (TryReplay(id, target.T) is { } warning)
            {
                pendingPlayLineId = null;
                return warning;
            }
        }
        return entry.MatchesQuote(target.Src) ? null : "逐字稿已修改，重点保留当时的原话。";
    }

    internal string? ReplayStoppedHighlight(string id, CoachEntry entry)
    {
        if (model.IsListening || !OpenSearchMeeting(id, "")) return "原话已删除或无法唯一定位。";
        NotesScroll.ScrollToTop();
        FocusHistory.SelectEntry(entry.Id);
        var warning = OpenHighlight(id, entry, true);
        if (warning != null) model.Say(L.T(warning));
        return warning;
    }

    private void PlayEvidence(string id, double seconds)
    {
        if (TryReplay(id, seconds) is { } warning) model.Say(L.T(warning));
    }

    private string? TryReplay(string id, double seconds)
    {
        if (selected != id || model.Store.Get(id) == null) return "原话已删除或无法唯一定位。";
        if (model.IsListening) return "收听中仅定位文字，结束后可回听。";
        if (audioPlayer.IsPlaying) audioPlayer.Pause();
        var path = AudioArchive.FindAudioFile(model.Store.SessionFolder(id));
        ApplyAudioPath(path, loadSync: true);
        if (path == null) return "本场会议未保留本地录音，可在「设置 › 会议」开启录音回听";
        if (!audioPlayer.IsLoaded) return "录音暂时无法播放，请检查文件和输出设备。";
        if (!double.IsFinite(seconds) || seconds < 0 || seconds >= audioPlayer.DurationSeconds)
            return "此处没有对应录音，已保留文字定位。";
        try
        {
            audioPlayer.PlayFrom(path, Math.Max(0, seconds - 0.3));
            RefreshAudioBar();
            return null;
        }
        catch (Exception ex)
        {
            Log.Debug($"audio: replay failed ({ex.GetType().Name})");
            audioPlayer.Unload();
            return "录音暂时无法播放，请检查文件和输出设备。";
        }
    }

    private void ToggleAudioPlayback()
    {
        if (model.IsListening || currentAudioPath == null) return;
        if (!audioPlayer.IsLoaded && !audioPlayer.Load(currentAudioPath)) return;
        pendingPlayLineId = null;
        audioPlayer.Toggle();
        RefreshAudioBar();
    }

    private void SkipAudio(double deltaSeconds)
    {
        if (model.IsListening || currentAudioPath == null) return;
        if (!audioPlayer.IsLoaded && !audioPlayer.Load(currentAudioPath)) return;
        pendingPlayLineId = null;
        audioPlayer.Skip(deltaSeconds);
        RefreshAudioBar();
    }

    private void AudioPlay_Click(object sender, RoutedEventArgs e) => ToggleAudioPlayback();

    private void AudioBack_Click(object sender, RoutedEventArgs e) => SkipAudio(-5);

    private void AudioFwd_Click(object sender, RoutedEventArgs e) => SkipAudio(5);

    private void AudioFollow_Checked(object sender, RoutedEventArgs e)
    {
        if (playingLineId != null && lines.FirstOrDefault(l => l.Id == playingLineId) is { } current)
            ScrollToLineInView(current, resetFilterIfHidden: false);
    }

    private void AudioSpeed_Click(object sender, RoutedEventArgs e)
    {
        var speeds = LocalAudioPlayer.SupportedSpeeds;
        if (speeds.Length == 0) return;
        var current = audioPlayer.PlaybackRate;
        var idx = -1;
        for (var i = 0; i < speeds.Length; i++)
        {
            if (Math.Abs(speeds[i] - current) < 0.02f) { idx = i; break; }
        }
        var next = idx >= 0 ? speeds[(idx + 1) % speeds.Length] : 1.0f;
        audioPlayer.PlaybackRate = next;
        model.Settings.AudioPlaybackRate = AppSettings.ClampPlaybackRate(next);
        model.SaveSettings();
        UpdateAudioSpeedButton();
    }

    private void AudioSlider_Down(object sender, MouseButtonEventArgs e) => draggingAudioSlider = true;

    private void AudioSlider_Up(object sender, MouseButtonEventArgs e)
    {
        if (!draggingAudioSlider) return;
        draggingAudioSlider = false;
        pendingPlayLineId = null;
        if (audioPlayer.IsLoaded)
        {
            audioPlayer.Seek(AudioSlider.Value);
            RefreshAudioBar();
        }
    }

    private void AudioSlider_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!draggingAudioSlider) return;
        draggingAudioSlider = false;
        pendingPlayLineId = null;
        if (audioPlayer.IsLoaded)
        {
            audioPlayer.Seek(AudioSlider.Value);
            RefreshAudioBar();
        }
    }

    private void AudioSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (draggingAudioSlider && audioPlayer.IsLoaded)
            AudioClockText.Text = $"{TranscriptExport.Clock(AudioSlider.Value)} / {TranscriptExport.Clock(audioPlayer.DurationSeconds)}";
    }

    private void AudioDelete_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } id) return;
        if (!Dialog.Confirm(this, L.T("删除本场本地录音？"), L.T("仅删除本机保存的录音文件，逐字稿与会议纪要不受影响。"), L.T("删除"), danger: true))
            return;
        audioTimer.Stop();
        audioPlayer.Unload();
        pendingPlayLineId = null;
        ClearPlayingLine();
        currentAudioPath = null;
        var folder = model.Store.SessionFolder(id);
        AudioArchive.DeleteAudioFiles(folder);
        var path = AudioArchive.FindAudioFile(folder);
        model.Store.SetHasAudio(id, path != null);
        ApplyAudioPath(path);
    }

    private void StarLine_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm } || selected is not { } id) return;
        e.Handled = true;
        vm.Starred = model.Store.ToggleLineStar(id, vm.Id);
        UpdateStarBadgeCount(lines.Count(l => l.Starred));
        if (lineFilterStarredOnly)
        {
            linesView.Refresh();
            CancelEditingIfHiddenFromView();
            UpdateLinesToolbarSummary();
        }
    }

    private void LineSpeaker_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm } chip || selected is not { } id) return;
        e.Handled = true;
        LineSpeakerMenu.Open(chip, this, model, id, vm, () => ShowDetail(id));
    }

    private static DependencyObject? VisualOrLogicalParent(DependencyObject cur) =>
        cur is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(cur)
            : LogicalTreeHelper.GetParent(cur);

    private static bool IsTextOrDropdownFocused(DependencyObject? source)
    {
        var cur = source ?? Keyboard.FocusedElement as DependencyObject;
        while (cur != null)
        {
            if (cur is TextBox tb && !tb.IsReadOnly) return true;
            if (cur is RichTextBox rtb && !rtb.IsReadOnly) return true;
            if (cur is PasswordBox or ComboBox or ComboBoxItem) return true;
            cur = VisualOrLogicalParent(cur);
        }
        return false;
    }

    private static bool IsInsideButtonBase(DependencyObject? source)
    {
        var cur = source ?? Keyboard.FocusedElement as DependencyObject;
        while (cur != null)
        {
            if (cur is ButtonBase) return true;
            cur = VisualOrLogicalParent(cur);
        }
        return false;
    }

    private bool IsInsideTreeViewOrOtherSlider(DependencyObject? source)
    {
        var cur = source ?? Keyboard.FocusedElement as DependencyObject;
        while (cur != null)
        {
            if (cur is TreeViewItem or TreeView) return true;
            if (cur is Slider slider && !ReferenceEquals(slider, AudioSlider)) return true;
            cur = VisualOrLogicalParent(cur);
        }
        return false;
    }

    private static bool IsComboBoxDropDownOpen(DependencyObject? source)
    {
        var cur = source ?? Keyboard.FocusedElement as DependencyObject;
        while (cur != null)
        {
            if (cur is ComboBox { IsDropDownOpen: true }) return true;
            cur = VisualOrLogicalParent(cur);
        }
        return false;
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if ((mods & (ModifierKeys.Control | ModifierKeys.Alt)) == ModifierKeys.Control)
        {
            if (key == Key.B && mods == ModifierKeys.Control)
            {
                ToggleSidebar();
                e.Handled = true;
                return;
            }
            if (key == Key.F && mods == ModifierKeys.Control)
            {
                if (LiveHost.Visibility == Visibility.Visible)
                {
                    MeetingPanel?.OpenLiveSearch();
                    e.Handled = true;
                    return;
                }
                if (LibraryBody.Visibility != Visibility.Visible) return;
                if (Detail.IsVisible)
                    OpenInMeetingSearch();
                else
                {
                    if (sidebarCollapsed) ToggleSidebar();
                    SearchBox.Focus();
                    SearchBox.SelectAll();
                }
                e.Handled = true;
                return;
            }
            if (key is Key.OemPlus or Key.Add)
            {
                StepReadingScale(0.1);
                e.Handled = true;
                return;
            }
            if (key is Key.OemMinus or Key.Subtract)
            {
                StepReadingScale(-0.1);
                e.Handled = true;
                return;
            }
            if (key is Key.D0 or Key.NumPad0)
            {
                ResetReadingScale();
                e.Handled = true;
                return;
            }
            return;
        }

        if (mods != ModifierKeys.None) return;

        if (key == Key.Escape)
        {
            if (DropOverlay.Visibility == Visibility.Visible) HideDropOverlay();
            if (LiveHost.Visibility == Visibility.Visible && MeetingPanel?.HandleEscape() == true)
            {
                e.Handled = true;
                return;
            }
            if (LibraryBody.Visibility != Visibility.Visible) return;
            if (TextSizePopup.IsOpen)
            {
                TextSizePopup.IsOpen = false;
                e.Handled = true;
                return;
            }
            if (IsComboBoxDropDownOpen(e.OriginalSource as DependencyObject)) return;
            if (CancelInlineEdit())
            {
                e.Handled = true;
                return;
            }
            if (TagForm.Visibility == Visibility.Visible)
            {
                EndTags();
                e.Handled = true;
                return;
            }
            if (TitleBox.IsKeyboardFocusWithin)
            {
                if (selected is { } sid && model.Store.Get(sid) is { } currentSession)
                    TitleBox.Text = DisplayTitle(currentSession);
                Keyboard.ClearFocus();
                e.Handled = true;
                return;
            }
            if (UserNotesBox.IsKeyboardFocusWithin)
            {
                Keyboard.ClearFocus();
                e.Handled = true;
                return;
            }
            if (InMeetingSearchBar.Visibility == Visibility.Visible)
            {
                CloseInMeetingSearch();
                e.Handled = true;
                return;
            }
            if (SearchBox.Text.Length > 0)
            {
                SearchBox.Clear();
                e.Handled = true;
                return;
            }
            if (mergeMode)
            {
                SetMergeMode(false);
                e.Handled = true;
            }
            return;
        }

        var origin = e.OriginalSource as DependencyObject;
        if (IsTextOrDropdownFocused(origin)) return;

        var audioReady = Detail.IsVisible && AudioReplayBar.IsVisible && AudioReplayBar.IsEnabled &&
                         currentAudioPath != null && !model.IsListening;
        if (key == Key.Space && audioReady && !IsInsideButtonBase(origin))
        {
            ToggleAudioPlayback();
            e.Handled = true;
            return;
        }
        if (key == Key.Left && audioReady && !IsInsideTreeViewOrOtherSlider(origin))
        {
            SkipAudio(-5);
            e.Handled = true;
            return;
        }
        if (key == Key.Right && audioReady && !IsInsideTreeViewOrOtherSlider(origin))
        {
            SkipAudio(5);
            e.Handled = true;
            return;
        }
        if (key == Key.F2 && Detail.IsVisible && selected != null)
        {
            TitleBox.Focus();
            TitleBox.SelectAll();
            e.Handled = true;
        }
    }

    internal static bool IsSafeDropFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var fullPath = Path.GetFullPath(path);
            if (Directory.Exists(fullPath) || !File.Exists(fullPath)) return false;
            var attrs = File.GetAttributes(fullPath);
            if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
            var dir = Path.GetDirectoryName(fullPath);
            while (!string.IsNullOrEmpty(dir))
            {
                var dirAttrs = File.GetAttributes(dir);
                if ((dirAttrs & FileAttributes.ReparsePoint) != 0) return false;
                var parent = Path.GetDirectoryName(dir);
                if (string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase)) break;
                dir = parent;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private (List<string> Media, List<string> Images) ClassifyDroppedFiles(DragEventArgs e)
    {
        var media = new List<string>();
        var images = new List<string>();
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return (media, images);
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] raw || raw.Length == 0) return (media, images);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in raw)
        {
            if (!IsSafeDropFile(path) || !seen.Add(path)) continue;
            var ext = Path.GetExtension(path);
            if (SupportedDropMediaExtensions.Contains(ext)) media.Add(path);
            else if (SupportedDropImageExtensions.Contains(ext)) images.Add(path);
        }
        return (media, images);
    }

    private bool CanAttachDroppedImages() =>
        LibraryBody.Visibility == Visibility.Visible &&
        Detail.Visibility == Visibility.Visible &&
        selected is { } sid &&
        sid != model.LiveSessionId &&
        model.Store.Get(sid) is { EndedAt: not null };

    private void ShowDropOverlay(int mediaCount, int imageCount)
    {
        if (DropOverlay == null) return;
        dragOverlayGen++;
        if (mediaCount > 0 && imageCount > 0)
        {
            DropOverlayIcon.Text = "\uE8B5";
            DropOverlayTitle.Text = L.F("松开鼠标导入 {0} 个音视频并添加 {1} 张截图", mediaCount, imageCount);
            DropOverlayHint.Text = L.T("音视频将进入导入流程，图片将附到当前会议截图区");
        }
        else if (mediaCount > 0)
        {
            DropOverlayIcon.Text = "\uE8B5";
            DropOverlayTitle.Text = mediaCount == 1
                ? L.T("松开鼠标导入音视频")
                : L.F("松开鼠标批量导入 {0} 个音视频", mediaCount);
            DropOverlayHint.Text = model.Inbox != null
                ? L.T("将自动加入录音收件箱队列并后台转写")
                : L.T("将打开导入音视频窗口继续导入");
        }
        else if (imageCount > 0)
        {
            DropOverlayIcon.Text = "\uE722";
            DropOverlayTitle.Text = imageCount == 1
                ? L.T("松开鼠标添加会议截图")
                : L.F("松开鼠标添加 {0} 张会议截图", imageCount);
            DropOverlayHint.Text = L.T("图片将保存到当前已结束会议的截图区");
        }
        DropOverlay.Visibility = Visibility.Visible;
    }

    private void HideDropOverlay()
    {
        dragOverlayGen++;
        if (DropOverlay != null) DropOverlay.Visibility = Visibility.Collapsed;
    }

    private void MainWindow_DragEnter(object sender, DragEventArgs e) => HandleWindowDrag(e);

    private void MainWindow_DragOver(object sender, DragEventArgs e) => HandleWindowDrag(e);

    private void HandleWindowDrag(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (dropping || LiveHost.Visibility == Visibility.Visible)
        {
            e.Effects = DragDropEffects.None;
            HideDropOverlay();
            e.Handled = true;
            return;
        }
        var (media, images) = ClassifyDroppedFiles(e);
        var validImages = CanAttachDroppedImages() ? images.Count : 0;
        if (media.Count > 0 || validImages > 0)
        {
            e.Effects = DragDropEffects.Copy;
            ShowDropOverlay(media.Count, validImages);
        }
        else
        {
            e.Effects = DragDropEffects.None;
            HideDropOverlay();
        }
        e.Handled = true;
    }

    private void MainWindow_DragLeave(object sender, DragEventArgs e)
    {
        if (DropOverlay == null || DropOverlay.Visibility != Visibility.Visible) return;
        var gen = dragOverlayGen;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            if (dragOverlayGen == gen) HideDropOverlay();
        });
    }

    private async void MainWindow_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        HideDropOverlay();
        e.Handled = true;
        if (dropping || LiveHost.Visibility == Visibility.Visible) return;
        var (media, images) = ClassifyDroppedFiles(e);
        var attachImages = CanAttachDroppedImages() && images.Count > 0 ? selected : null;
        if (media.Count == 0 && attachImages == null) return;

        dropping = true;
        try
        {
            if (media.Count > 0)
                await HandleDroppedMediaAsync(media);
            if (attachImages != null)
                await HandleDroppedImagesAsync(attachImages, images);
        }
        finally
        {
            dropping = false;
        }
    }

    private async Task HandleDroppedMediaAsync(List<string> mediaFiles)
    {
        if (model.Inbox is { } inbox)
        {
            var inboxReady = new List<string>();
            var fallbackOnly = new List<string>();
            foreach (var path in mediaFiles)
            {
                if (SupportedInboxMediaExtensions.Contains(Path.GetExtension(path))) inboxReady.Add(path);
                else fallbackOnly.Add(path);
            }

            if (inboxReady.Count > 0)
            {
                var (added, failed) = await Task.Run(async () =>
                {
                    var ok = 0;
                    var err = 0;
                    foreach (var path in inboxReady)
                    {
                        try
                        {
                            await inbox.Queue.AddAsync(path).ConfigureAwait(false);
                            ok++;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException)
                        {
                            Log.Debug($"drop: inbox add failed ({ex.GetType().Name})");
                            err++;
                        }
                    }
                    return (ok, err);
                });
                if (libraryClosed) return;
                var totalFailed = failed + fallbackOnly.Count;
                if (added > 0)
                {
                    InboxWindow.ShowFor(this, model);
                    model.Say(totalFailed == 0
                        ? L.F("已将 {0} 个文件加入录音收件箱队列", added)
                        : L.F("已加入录音收件箱 {0} 个文件，{1} 个未能导入", added, totalFailed));
                }
                else
                {
                    model.Say(L.T("未能加入录音收件箱，请检查录音格式、磁盘空间和权限。"));
                }
                return;
            }

            if (fallbackOnly.Count > 1)
                model.Say(L.T("所选视频格式暂不支持批量入队，请在「导入音视频」中单个导入。"));
            OpenMediaImport(fallbackOnly[0]);
            return;
        }

        if (mediaFiles.Count > 1)
            model.Say(L.T("录音收件箱暂不可用，请在「导入音视频」中逐个导入文件。"));
        OpenMediaImport(mediaFiles[0]);
    }

    private static bool LooksLikeImageBytes(byte[] bytes, string ext)
    {
        if (bytes.Length < 4) return false;
        if (string.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase))
            return bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
                && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;
        return bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;
    }

    private async Task HandleDroppedImagesAsync(string sessionId, List<string> imageFiles)
    {
        var snap = model.Store.Snapshot(sessionId);
        if (snap == null || snap.EndedAt == null || sessionId == model.LiveSessionId) return;
        var t = snap.Lines.LastOrDefault()?.T ?? 0;

        var (attached, failed, addedSnaps) = await Task.Run(() =>
        {
            var ok = 0;
            var err = 0;
            var created = new List<(MeetingSnapshot Snap, byte[] Bytes)>();
            foreach (var path in imageFiles)
            {
                try
                {
                    if (!IsSafeDropFile(path)) { err++; continue; }
                    var info = new FileInfo(path);
                    if (info.Length is <= 0 or > MaxDropImageBytes) { err++; continue; }
                    var ext = Path.GetExtension(path).ToLowerInvariant();
                    var bytes = File.ReadAllBytes(path);
                    if (!LooksLikeImageBytes(bytes, ext)) { err++; continue; }
                    var addedSnap = model.Store.AddSnapshot(sessionId, t, bytes, ext);
                    if (addedSnap != null)
                    {
                        ok++;
                        created.Add((addedSnap, bytes));
                    }
                    else err++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    Log.Debug($"drop: image attach failed ({ex.GetType().Name})");
                    err++;
                }
            }
            return (ok, err, created);
        });

        if (libraryClosed) return;
        if (attached > 0)
        {
            if (model.Settings.SnapshotVisionOn && model.Ai.HasKey)
            {
                foreach (var item in addedSnaps)
                    _ = model.DescribeSnapshotAsync(sessionId, item.Snap.Id, item.Bytes);
            }
            if (selected == sessionId) ShowDetail(sessionId);
            model.Say(failed == 0
                ? (attached == 1 ? L.T("已保存会议截图") : L.F("已添加 {0} 张会议截图", attached))
                : L.F("已添加 {0} 张会议截图，{1} 张读取失败", attached, failed));
        }
        else if (failed > 0)
        {
            model.Say(L.T("图片格式无效、体积过大或无法读取，未添加截图"));
        }
    }

    private void Title_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        SaveTitle();
        Keyboard.ClearFocus();
    }

    private void SaveTitle()
    {
        if (selected is not { } id || model.Store.Get(id) is not { } s) return;
        var t = TitleBox.Text.Trim();
        if (t.Length > 0 && t != DisplayTitle(s))
        {
            model.Store.Rename(id, t);
            _ = model.TryAutoExportAsync(id, quiet: true);
        }
    }

    internal static string DisplayTitle(Session session)
    {
        if ((session.Renamed ?? !session.Title.StartsWith("会议 ")) || L.Language == "zh-CN"
            || (!session.Title.StartsWith("会议 ") && string.IsNullOrWhiteSpace(session.Notes?.Title))) return session.DisplayTitle;
        var date = session.StartedAt.ToLocalTime();
        var culture = System.Globalization.CultureInfo.GetCultureInfo(L.Language);
        return !string.IsNullOrEmpty(session.Notes?.Title)
            ? date.ToString("m", culture) + " " + session.Notes.Title
            : L.F("会议 {0}", date.ToString("g", culture));
    }
}

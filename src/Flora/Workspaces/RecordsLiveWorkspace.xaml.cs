using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Flora.App.ViewModels;
using Flora.App.Workspaces.Inspector;
using Flora.Localization;
using Microsoft.Win32;

namespace Flora.App.Workspaces;

/// Workspace 1: Transcript/Records + embedded LiveMeetingPanel + collapsible right Inspector Drawer + DetachedHostWindow pop-out.
public partial class RecordsLiveWorkspace : UserControl
{
    public RecordsLiveViewModel ViewModel { get; } = new();

    private sealed record SearchMatch(SelectableText? Box, System.Windows.Documents.TextRange? Range, int Line = -1, bool InDst = false, int Nth = 0)
    {
        public bool Notes => Box != null;
    }

    private sealed class LineTimeList(ObservableCollection<LineVM> items) : IReadOnlyList<double>
    {
        public double this[int index] => items[index].T;
        public int Count => items.Count;
        public IEnumerator<double> GetEnumerator() { for (var i = 0; i < items.Count; i++) yield return items[i].T; }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private MainWindow host = null!;
    private AppModel model = null!;
    private readonly LineVMCollection lines = [];
    private readonly ICollectionView linesView;
    private readonly LineTimeList lineTimes;
    private readonly List<SearchMatch> searchMatches = [];
    private readonly Dictionary<(string SessionId, string SnapId, string FileName, DateTime MtimeUtc), BitmapSource?> snapshotCache = [];
    private readonly LocalAudioPlayer audioPlayer = new();
    private readonly SemaphoreSlim audioLoadGate = new(1, 1);
    private readonly DispatcherTimer inMeetingSearchTimer = new() { Interval = TimeSpan.FromMilliseconds(140) };
    private readonly DispatcherTimer audioTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer toastTimer = new() { Interval = TimeSpan.FromSeconds(8) };

    private readonly AiAskTimelinePanel aiAskTimelinePanel = new();
    private readonly SpeakersInspectorPanel speakersPanel = new();
    private readonly DevBriefInspectorPanel devBriefPanel = new();
    private readonly ScratchpadInspectorPanel scratchpadPanel = new();
    private DetachedHostWindow? detachedWindow;

    private string? selected;
    private string? chatId;
    private string? mediaId;
    private string? notesKey;
    private string? snapshotsKey;
    private string? snapshotsSessionId;
    private int snapshotsLoadVersion;
    private string? waitingNotesSessionId;
    private int glossaryRevision;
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
    private string? lastExportedFilePath;
    private bool showingSaveAlert;
    private readonly Dictionary<(EvidenceKind, string, double?), FrameworkElement> noteLocations = [];

    internal string? SelectedSessionId => selected;
    internal string? SelectedChatId => chatId;
    internal string? ActiveId => selected ?? chatId;
    internal bool IsLiveVisible => LiveHost.Visibility == Visibility.Visible;
    internal bool IsDetailVisible => LibraryBody.Visibility == Visibility.Visible && Detail.IsVisible;
    internal LiveMeetingPanel? MeetingPanel => LiveHost.Content as LiveMeetingPanel;

    public RecordsLiveWorkspace()
    {
        InitializeComponent();
        lineTimes = new LineTimeList(lines);
        linesView = CollectionViewSource.GetDefaultView(lines);
        linesView.Filter = FilterTranscriptLine;
        LinesList.ItemsSource = linesView;

        inMeetingSearchTimer.Tick += (_, _) => { inMeetingSearchTimer.Stop(); QueueSearch(); };
        audioTimer.Tick += (_, _) => RefreshAudioBar();
        toastTimer.Tick += (_, _) => { toastTimer.Stop(); ExportToastBanner.Visibility = Visibility.Collapsed; };
        audioPlayer.StateChanged += () => Dispatcher.BeginInvoke(RefreshAudioBar);

        Detail.SizeChanged += (_, e) => { DetailHeader.MaxHeight = e.NewSize.Height * .34; UpdateDetailHeaderCompactLayout(e.NewSize.Width); };
        Detail.IsVisibleChanged += (_, _) =>
        {
            if (Detail.IsVisible) return;
            CancelInlineEdit();
            if (Detail.Visibility != Visibility.Visible) { CloseInMeetingSearch(refresh: false); ResetLineFilter(refreshView: false); }
        };
        AudioReplayBar.SizeChanged += (_, _) => UpdateAudioBarCompactLayout();
        FocusHistory.Open = OpenHighlight;
        SpeechTimeline.Locate = LocateTurn;
        Unloaded += (_, _) => CleanupTimersAndAudio();
    }

    internal void Bind(MainWindow mainWindow, AppModel appModel)
    {
        host = mainWindow;
        model = appModel;
        RecordPanes.SetSplitRatio(model.Settings.RecordSplitRatio);
        RecordPanes.SplitRatioChanged += ratio =>
        {
            model.Settings.RecordSplitRatio = AppSettings.ClampSplitRatio(ratio);
            model.SaveSettings();
        };
        audioPlayer.PlaybackRate = (float)AppSettings.ClampPlaybackRate(model.Settings.AudioPlaybackRate);
        UpdateAudioSpeedButton();
        model.PostMeetingBundleChanged += OnDetailPostMeetingBundleChanged;
        if (model.LatestSaveAlert is { } alert) ShowSaveError(alert.Message);
    }

    internal void CleanupTimersAndAudio()
    {
        if (model != null) model.PostMeetingBundleChanged -= OnDetailPostMeetingBundleChanged;
        inMeetingSearchTimer.Stop();
        audioTimer.Stop();
        toastTimer.Stop();
        audioPlayer.Dispose();
        speakersPanel.DisposeResources();
        detachedWindow?.Close();
    }

    internal LiveMeetingPanel ShowMeetingPanel(bool ready)
    {
        if (audioPlayer.IsPlaying) audioPlayer.Pause();
        if (TitleBox.IsKeyboardFocused || UserNotesBox.IsKeyboardFocused) host.FocusSidebarSearch();
        var panel = MeetingPanel ?? new LiveMeetingPanel(model, host);
        LiveHost.Content = panel;
        LibraryBody.Visibility = Visibility.Collapsed;
        LiveHost.Visibility = Visibility.Visible;
        ViewModel.IsLiveMode = true;
        if (ready) panel.ShowReady();
        else panel.ShowMeeting();
        host.RefreshCapture();
        return panel;
    }

    internal void ShowLibrary()
    {
        var leftLive = LiveHost.Visibility == Visibility.Visible;
        if (leftLive)
        {
            LiveHost.Visibility = Visibility.Collapsed;
            LibraryBody.Visibility = Visibility.Visible;
            ViewModel.IsLiveMode = false;
            ViewModel.PreMeetingMemoryCardVisible = false;
            ViewModel.ConsistencyRadarVisible = false;
            host.RefreshCapture();
        }
        else LibraryBody.Visibility = Visibility.Visible;
    }

    internal void OnLanguageChanged()
    {
        snapshotsKey = null;
        notesKey = null;
        if (selected != null) ShowDetail(selected);
    }

    internal void OnThemeChanged()
    {
        notesKey = null;
        snapshotsKey = null;
        if (selected != null) ShowDetail(selected);
    }

    internal void OnDisplaySettingsUpdated()
    {
        SyncQuickTextSizeSlider();
        if (selected != null) ShowDetail(selected);
    }

    internal void OnGlossaryUpdated()
    {
        glossaryRevision++;
        RefreshSelectedDetails();
    }

    internal void OnNotesChanged()
    {
        if (waitingNotesSessionId is { } waiting && model.Notes.GeneratingId != waiting)
        {
            waitingNotesSessionId = null;
            if (model.Notes.LastFailedId == waiting && !string.IsNullOrWhiteSpace(model.Notes.LastError))
                model.Say(model.Notes.LastError);
        }
        RefreshSelectedDetails();
    }

    internal void RefreshLiveAndAudioState()
    {
        if (model.IsListening && audioPlayer.IsPlaying) audioPlayer.Pause();
        if (model.IsListening) { pendingPlayLineId = null; ClearPlayingLine(); }
        AudioReplayBar.IsEnabled = !model.IsListening;
        FocusHistory.AllowReplay(currentAudioPath != null && !model.IsListening);
    }

    internal void RefreshSelectedDetails()
    {
        if (selected == null || LibraryBody.Visibility != Visibility.Visible) return;
        var session = model.Store.Get(selected);
        var query = host.SidebarQuery;
        if (session != null && host.MatchesLibraryScopeAndQuery(session, query))
            ShowDetail(session.Id);
        else host.RefreshList();
    }

    internal bool TryHandleLiveFastUpdate(string liveId, SessionStore.SessionSummary liveSummary, string selId)
    {
        if (selId == liveId)
        {
            if (liveId != lastLiveDetailSessionId || liveSummary.EditVersion != lastLiveDetailVersion || liveSummary.LineCount != lastLiveDetailLineCount)
            {
                lastLiveDetailSessionId = liveId;
                lastLiveDetailVersion = liveSummary.EditVersion;
                lastLiveDetailLineCount = liveSummary.LineCount;
                ShowDetail(liveId);
            }
            return true;
        }
        return false;
    }

    internal bool DidSelectedChange(string selId, SessionStore.SessionSummary selSummary, out bool notesChanged)
    {
        notesChanged = selId == lastSelectedDetailSessionId && selSummary.NotesVersion != lastSelectedDetailNotesVersion;
        return selId != lastSelectedDetailSessionId || selSummary.EditVersion != lastSelectedDetailVersion;
    }

    internal void ShowEmptyLibrary(bool showWelcomeCta, bool isWeChatOnly, bool linkedFolderMissing)
    {
        LeaveMeeting();
        LeaveChat();
        EmptyText.Visibility = Visibility.Visible;
        EmptyActionsPanel.Visibility = showWelcomeCta ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = showWelcomeCta ? L.T("开始你的第一场会议记录") : L.T("没有匹配的对话");
        EmptyHint.Text = showWelcomeCta
            ? L.T("点击下方「开始收听」实时转写，或导入本地音视频文件，会议逐字稿与 AI 纪要会整理在这里。")
            : (isWeChatOnly && linkedFolderMissing ? L.T("请在「导入与数据源 › 微信来源」中关联导出目录。") : L.T("试试其他关键词，或调整分组与归档范围。"));
    }

    internal void ShowDetail(string id)
    {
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
        if (chatId != null) LeaveChat();
        if (switched && !showingSaveAlert) LibraryError.Visibility = Visibility.Collapsed;
        selected = id;
        ViewModel.ActiveSessionId = id;
        lastSelectedDetailSessionId = id;
        lastSelectedDetailVersion = model.Store.GetEditVersion(id);
        lastSelectedDetailNotesVersion = model.Store.GetNotesRevision(id);
        if (id == model.LiveSessionId) { lastLiveDetailSessionId = id; lastLiveDetailVersion = lastSelectedDetailVersion; lastLiveDetailLineCount = s.Lines.Count; }

        host.RenderActions();
        Detail.Visibility = Visibility.Visible;
        EmptyText.Visibility = Visibility.Collapsed;
        if (!TitleBox.IsKeyboardFocused) TitleBox.Text = MainWindow.DisplayTitle(s);
        if (!UserNotesBox.IsKeyboardFocused) UserNotesBox.Text = s.UserNotes ?? "";
        UserNotesPlaceholder.Visibility = string.IsNullOrEmpty(UserNotesBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        UpdateStarBadgeCount(s.Lines.Count(l => l.Starred == true));
        UserNotesSavedHint.Foreground = Theme.Grey2;
        UserNotesSavedHint.Text = L.T("AI 整理纪要时会优先纳入");
        MetaText.Text = L.F("{0:yyyy年M月d日 HH:mm} · 时长 {1} · {2} 句{3}", s.StartedAt.ToLocalTime(), MainWindow.Minutes(s.Duration), s.Lines.Count, s.Id == model.LiveSessionId ? " · 正在记录" : "") + host.LibraryMeta(s.Id);

        if (switched) lines.Clear();
        var displayMode = model.SpeakerDisplayFor(s);
        if (model.Store.Snapshot(id) is { } snap)
        {
            RenderAudioSection(snap);
            LineVM.Sync(lines, snap, displayMode: displayMode, canReplay: currentAudioPath != null && !model.IsListening);
            if (snap.AudioStart > 0)
                foreach (var line in lines) if (line.T < snap.AudioStart) line.CanReplay = false;
            ReconcileEditingLineAfterSync();
            RenderLineSpeakerFilter();
            if (IsLineFilterActive && FilteredLinesMembershipChanged()) { linesView.Refresh(); CancelEditingIfHiddenFromView(); }
            UpdateLinesToolbarSummary();
            SpeechTimeline.Show(snap, lines);
            RenderSpeakers(snap);
            RenderSnapshots(snap);
            if (switched || mediaId != id) RenderMedia(id);
        }
        RenderNotesAndSelectors(s, displayMode);
        RefreshDetailCloseoutCard(model.LatestPostMeetingBundle);
        if (ViewModel.InspectorOpen) BindActiveInspector();
    }

    private void OnDetailPostMeetingBundleChanged(PostMeetingCloseoutBundle? bundle) =>
        Dispatcher.BeginInvoke(() => RefreshDetailCloseoutCard(bundle));

    private void RefreshDetailCloseoutCard(PostMeetingCloseoutBundle? bundle)
    {
        if (model != null && bundle != null && string.Equals(bundle.SessionId, selected, StringComparison.Ordinal))
            DetailCloseoutCard.Bind(model, bundle);
        else
            DetailCloseoutCard.Bind(model!, null);
    }

    private void RenderNotesAndSelectors(Session s, SpeakerDisplayMode displayMode)
    {
        RenderSpeakerDisplayBox(s);
        RenderTemplateBox(s);
        var id = s.Id;
        TemplateBox.IsEnabled = model.Inbox?.Automation.Active(id) != true;
        var generating = model.Notes.GeneratingId == id || model.Inbox?.Automation.Active(id) == true;
        var notesErr = !generating && model.Notes.LastFailedId == id ? model.Notes.LastError : null;
        NotesBtn.Content = generating ? L.T("整理中…") : s.Notes is { IsEmpty: false } ? L.T("重新整理纪要") : L.T("生成纪要");
        NotesBtn.IsEnabled = !generating && id != model.LiveSessionId;
        ResumeBtn.Visibility = id != model.LiveSessionId && !model.IsListening ? Visibility.Visible : Visibility.Collapsed;
        InsertLinesBtn.IsEnabled = id != model.LiveSessionId;

        var names = SpeakerLabels.Names(s);
        var builtIn = model.TemplateFor(s).BuiltIn;
        var key = string.Join("|", id, L.Language, model.Ai.HasKey, generating, notesErr ?? "", glossaryRevision, builtIn, displayMode, ReadingScale.Instance.BodyFontSize,
            string.Join(",", names.OrderBy(n => n.Key).Select(n => $"{n.Key}={n.Value}")), MainWindow.NotesCacheKey(s.Notes));
        if (key == notesKey && NotesHost.Content != null) { QueueSearch(); return; }
        notesKey = key;
        noteLocations.Clear();
        NotesHost.Content = BuildNotesContent(s, generating, notesErr, names, builtIn, displayMode);
        QueueSearch();
    }

    private void RegisterNote(NoteSection section, NoteItem item, FrameworkElement element)
    {
        var kind = TodoCenter.IsTodoSection(section) ? EvidenceKind.Task : EvidenceKind.Decision;
        if (kind == EvidenceKind.Task || section.Key == "conclusions")
            noteLocations.TryAdd((kind, item.Text, item.T is >= 0 and <= 31536000 ? item.T : null), element);
    }

    internal bool TryBringNoteIntoView(EvidenceKind kind, string text, double? seconds)
    {
        if (!noteLocations.TryGetValue((kind, text, seconds), out var location)) return false;
        UpdateLayout();
        location.BringIntoView();
        return true;
    }

    private UIElement BuildNotesContent(Session s, bool generating, string? notesErr, Dictionary<int, string> names, bool builtIn, SpeakerDisplayMode displayMode)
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
        if (generating) return BuildNotesStatusBanner(true, null);
        if (!string.IsNullOrEmpty(notesErr)) return BuildNotesStatusBanner(false, notesErr);

        var emptyStack = new StackPanel();
        emptyStack.Children.Add(new TextBlock
        {
            Style = (Style)FindResource("Helper"),
            FontSize = 13,
            Text = model.Ai.HasKey ? L.T("这场会议还没有纪要，点击下方或上方「生成纪要」即可开始整理。") : L.T("在「设置 › 集成与云同步」里接入大模型后可以生成纪要。"),
        });
        if (s.Id != model.LiveSessionId)
        {
            var btn = new Button { Content = model.Ai.HasKey ? L.T("生成纪要") : L.T("去配置 AI 服务"), Style = (Style)FindResource("PrimaryBtn"), Padding = new Thickness(16, 6, 16, 6), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
            btn.Click += Generate_Click;
            emptyStack.Children.Add(btn);
        }
        return new Border { Style = (Style)FindResource("Panel"), Child = emptyStack };
    }

    private Border BuildNotesStatusBanner(bool generating, string? notesErr)
    {
        var stack = new StackPanel();
        if (generating)
        {
            stack.Children.Add(new TextBlock { Text = L.T("AI 正在通读整场会议，整理完整纪要…"), FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Theme.Primary });
            stack.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 4, Margin = new Thickness(0, 8, 0, 0), Foreground = Theme.Primary, Background = Theme.PrimarySoft, BorderThickness = new Thickness(0) });
            return new Border { Background = Theme.PrimarySoft, BorderBrush = Theme.PrimarySoftBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 10), Child = stack };
        }
        stack.Children.Add(new TextBlock { Text = L.T("纪要生成未完成"), FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Theme.WarnText });
        stack.Children.Add(new TextBlock { Text = notesErr ?? L.T("纪要这次没刷新"), FontSize = 12.5, Foreground = Theme.Ink, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 8) });
        var retry = new Button { Content = L.T("重试生成"), Style = (Style)FindResource("PrimaryBtn"), Padding = new Thickness(14, 5, 14, 5), HorizontalAlignment = HorizontalAlignment.Left };
        retry.Click += Generate_Click;
        stack.Children.Add(retry);
        return new Border { Background = Theme.DangerBg, BorderBrush = Theme.DangerBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 10), Child = stack };
    }

    private UIElement? LearnButton(NoteTerm t)
    {
        if (t.Heard.Count == 0 || t.Name.Trim().Length == 0) return null;
        if (model.Glossary.Knows(t.Name, t.Heard))
            return new TextBlock { Text = L.T("✓ 已在词库"), FontSize = 11, Foreground = Theme.OnAirText, Margin = new Thickness(0, 4, 0, 0) };
        var b = new Button { Content = L.T("＋ 加入词库"), Style = (Style)FindResource("GhostBtn"), FontSize = 11, Padding = new Thickness(0, 2, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        b.Click += (_, _) => { model.Glossary.Learn(t.Name, t.Heard, t.Note); model.Say(L.F("「{0}」已加入词库", t.Name)); };
        return b;
    }

    internal void LeaveMeeting()
    {
        CancelInlineEdit();
        audioTimer.Stop();
        audioPlayer.Unload();
        currentAudioPath = null;
        mediaId = null;
        RecordPreview.Clear();
        selected = null;
        ViewModel.ActiveSessionId = null;
        Detail.Visibility = Visibility.Collapsed;
    }

    internal void ShowExportToast(string message, string? folderTargetPath = null)
    {
        lastExportedFilePath = folderTargetPath;
        ExportToastText.Text = message;
        ExportToastOpenFolderBtn.Visibility = string.IsNullOrWhiteSpace(folderTargetPath) ? Visibility.Collapsed : Visibility.Visible;
        ExportToastBanner.Visibility = Visibility.Visible;
        toastTimer.Stop();
        toastTimer.Start();
    }

    private void ExportToastOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(lastExportedFilePath)) return;
        var dir = System.IO.Path.GetDirectoryName(lastExportedFilePath);
        if (!string.IsNullOrWhiteSpace(dir)) Native.Open(dir);
    }

    private void ExportToastClose_Click(object sender, RoutedEventArgs e)
    {
        toastTimer.Stop();
        ExportToastBanner.Visibility = Visibility.Collapsed;
    }

    // ── Inspector Drawer & Secondary-Monitor Pop-out (DetachedHostWindow) ──

    internal void OpenInspector(RecordsInspectorTab tab, bool showTimeline = false)
    {
        if (detachedWindow is { IsLoaded: true }) detachedWindow.ReattachAndClose();
        ViewModel.OpenInspector(tab);
        InspAiBtn.IsChecked = tab == RecordsInspectorTab.AiAskTimeline;
        InspSpeakersBtn.IsChecked = tab == RecordsInspectorTab.Speakers;
        InspBriefBtn.IsChecked = tab == RecordsInspectorTab.DevBrief;
        InspScratchBtn.IsChecked = tab == RecordsInspectorTab.Scratchpad;
        InspectorSplitterCol.Width = new GridLength(4);
        InspectorCol.Width = new GridLength(390);
        InspectorSplitter.Visibility = Visibility.Visible;
        InspectorDrawer.Visibility = Visibility.Visible;
        BindActiveInspector(showTimeline);
        host.RefreshCapture();
    }

    internal void CloseInspector()
    {
        speakersPanel.Cleanup();
        ViewModel.CloseInspector();
        InspectorContentHost.Content = null;
        InspectorDrawer.Visibility = Visibility.Collapsed;
        InspectorSplitter.Visibility = Visibility.Collapsed;
        InspectorSplitterCol.Width = new GridLength(0);
        InspectorCol.Width = new GridLength(0);
        host.RefreshCapture();
    }

    private void BindActiveInspector(bool showTimeline = false)
    {
        var tab = ViewModel.ActiveInspectorTab;
        if (tab == RecordsInspectorTab.AiAskTimeline)
        {
            aiAskTimelinePanel.Bind(model, selected, ActiveId, ActiveId == null ? null : host.GroupFor(ActiveId),
                host.VisibleIds().ToHashSet(), () => host.ChatMessages, line => host.OpenLine(line),
                (entry, gid) => host.OpenProjectMemory(gid, entry), showTimeline);
            InspectorContentHost.Content = aiAskTimelinePanel;
        }
        else if (tab == RecordsInspectorTab.Speakers)
        {
            speakersPanel.Bind(model, selected, () => { if (audioPlayer.IsPlaying) audioPlayer.Pause(); });
            InspectorContentHost.Content = speakersPanel;
        }
        else if (tab == RecordsInspectorTab.DevBrief)
        {
            devBriefPanel.Bind(model, selected);
            InspectorContentHost.Content = devBriefPanel;
        }
        else
        {
            var snap = selected != null ? model.Store.Snapshot(selected) : null;
            if (snap != null)
            {
                var sid = snap.Id;
                scratchpadPanel.Bind(snap, text =>
                {
                    model.Store.SetUserNotes(sid, text);
                    if (selected == sid) { UserNotesBox.Text = text ?? ""; UserNotesSavedHint.Text = L.T("✓ 已保存"); }
                }, CloseInspector);
            }
            InspectorContentHost.Content = scratchpadPanel;
        }
    }

    private void InspectorTab_Click(object sender, RoutedEventArgs e)
    {
        var tab = InspSpeakersBtn.IsChecked == true ? RecordsInspectorTab.Speakers
            : InspBriefBtn.IsChecked == true ? RecordsInspectorTab.DevBrief
            : InspScratchBtn.IsChecked == true ? RecordsInspectorTab.Scratchpad
            : RecordsInspectorTab.AiAskTimeline;
        OpenInspector(tab);
    }

    private void CloseInspector_Click(object sender, RoutedEventArgs e) => CloseInspector();

    private void PopOutInspector_Click(object sender, RoutedEventArgs e)
    {
        if (InspectorContentHost.Content is not UIElement content) return;
        var tab = ViewModel.ActiveInspectorTab;
        var title = tab switch
        {
            RecordsInspectorTab.Speakers => L.T("管理发言人"),
            RecordsInspectorTab.DevBrief => L.T("开发需求与任务清单"),
            RecordsInspectorTab.Scratchpad => L.T("随手记"),
            _ => L.T("AI 追问与时间线"),
        };
        InspectorContentHost.Content = null;
        CloseInspector();
        ViewModel.IsInspectorDetached = true;
        detachedWindow = new DetachedHostWindow(model, title, content, isPrivacySensitive: true, onReattach: returned =>
        {
            ViewModel.IsInspectorDetached = false;
            detachedWindow = null;
            OpenInspector(tab);
        });
        detachedWindow.Show();
    }

    // ── Header & Action Handlers ──

    private void EmptyListen_Click(object sender, RoutedEventArgs e) => host.TriggerListenFromWorkspace();
    private void EmptyImport_Click(object sender, RoutedEventArgs e) => host.OpenMediaImport();
    private void Favorite_Click(object sender, RoutedEventArgs e) => host.ToggleFavoriteActive();
    private void Tags_Click(object sender, RoutedEventArgs e) => host.BeginEditTags();
    private void Group_Click(object sender, RoutedEventArgs e) => host.OpenMoveGroupMenu(GroupBtn);
    private void Archive_Click(object sender, RoutedEventArgs e) => host.ToggleArchiveActive();
    private void SaveTags_Click(object sender, RoutedEventArgs e) => host.CommitTags();
    private void CancelTags_Click(object sender, RoutedEventArgs e) => host.EndTags();
    private void TagEditor_KeyDown(object sender, KeyEventArgs e) => host.HandleTagEditorKeyDown(e);
    private void Timeline_Click(object sender, RoutedEventArgs e) => OpenInspector(RecordsInspectorTab.AiAskTimeline, showTimeline: true);
    private void DevBrief_Click(object sender, RoutedEventArgs e) => OpenInspector(RecordsInspectorTab.DevBrief);
    private void AskMeeting_Click(object sender, RoutedEventArgs e) => OpenInspector(RecordsInspectorTab.AiAskTimeline, showTimeline: false);
    private void Speakers_Click(object sender, RoutedEventArgs e) => OpenInspector(RecordsInspectorTab.Speakers);
    private void ExpandNotes_Click(object sender, RoutedEventArgs e) => OpenInspector(RecordsInspectorTab.Scratchpad);
    private void ResumeMeeting_Click(object sender, RoutedEventArgs e) { if (selected != null) _ = host.ResumeSessionAsync(selected); }
    private void Generate_Click(object sender, RoutedEventArgs e) { if (selected != null) StartGenerateNotes(selected); }
    private void EnableKeepAudio_Click(object sender, RoutedEventArgs e) { model.Settings.KeepAudio = true; model.SaveSettings(); UpdateAudioFileMissingUi(AudioFileMissing.Visibility == Visibility.Visible); }
    private void TextSizeBtn_Click(object sender, RoutedEventArgs e) { SyncQuickTextSizeSlider(); TextSizePopup.IsOpen = !TextSizePopup.IsOpen; }
    private void QuickTextSize_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var pct = Math.Clamp(Math.Round(e.NewValue / 10.0) * 10, 80, 200);
        QuickTextSizeValue.Text = $"{pct:0}%";
        model.SetReadingScale(pct / 100.0);
    }
    private void SyncQuickTextSizeSlider()
    {
        var pct = Math.Clamp(Math.Round(model.Settings.ReadingScale * 100.0 / 10.0) * 10, 80, 200);
        QuickTextSizeSlider.Value = pct;
        QuickTextSizeValue.Text = $"{pct:0}%";
    }
    private void Title_LostFocus(object sender, RoutedEventArgs e) => SaveTitle();
    private void Title_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { SaveTitle(); Keyboard.ClearFocus(); } }
    private void SaveTitle()
    {
        if (selected is not { } id || model.Store.Get(id) is not { } s) return;
        var t = TitleBox.Text.Trim();
        if (t.Length > 0 && t != MainWindow.DisplayTitle(s)) { model.Store.Rename(id, t); _ = model.TryAutoExportAsync(id, quiet: true); }
    }
    private void UserNotes_TextChanged(object sender, TextChangedEventArgs e) => UserNotesPlaceholder.Visibility = string.IsNullOrEmpty(UserNotesBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    private void UserNotes_GotFocus(object sender, KeyboardFocusChangedEventArgs e) => UserNotesCard.BorderBrush = Theme.Primary;
    private void UserNotes_LostFocus(object sender, RoutedEventArgs e)
    {
        UserNotesCard.BorderBrush = Theme.Line;
        if (selected is not { } id || model.Store.Get(id) is not { } s) return;
        var next = string.IsNullOrWhiteSpace(UserNotesBox.Text) ? null : UserNotesBox.Text.Trim();
        if (string.Equals(s.UserNotes, next, StringComparison.Ordinal)) return;
        model.Store.SetUserNotes(id, next);
        UserNotesSavedHint.Foreground = Theme.OnAirText;
        UserNotesSavedHint.Text = L.T("✓ 已保存");
    }

    internal void DisposeResources() => CleanupTimersAndAudio();

    internal void ScrollNotesToTop() => NotesScroll.ScrollToTop();

    internal void TriggerGenerateNotes(string id) => StartGenerateNotes(id);

    internal void ShowLibraryError(string? text)
    {
        LibraryError.Text = text ?? "";
        LibraryError.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void ShowSaveError(string message)
    {
        showingSaveAlert = true;
        ShowLibraryError(message);
    }

    internal void ClearSaveError()
    {
        if (!showingSaveAlert) return;
        showingSaveAlert = false;
        ShowLibraryError(null);
    }

    internal void ShowLibraryNotice(string? key)
    {
        LibraryNotice.Visibility = key == null ? Visibility.Collapsed : Visibility.Visible;
        UiText.Set(LibraryNotice, "Text", () => key == null ? "" : L.T(key));
    }

    internal void RenderActionToolbar(bool hasId, bool canEditMarks, bool canArchive, bool hasSessionSelected,
        bool favorite, bool archived, string tags)
    {
        FavoriteBtn.IsEnabled = TagsBtn.IsEnabled = hasId && canEditMarks;
        ArchiveBtn.IsEnabled = hasId && canArchive;
        GroupBtn.IsEnabled = hasId && canEditMarks;
        TimelineBtn.IsEnabled = hasId;
        DevBriefBtn.IsEnabled = hasSessionSelected;
        UiText.Set(FavoriteBtn, "Content", () => favorite ? L.T("★ 已收藏") : L.T("☆ 收藏"));
        UiText.Set(ArchiveBtn, "Content", () => archived ? L.T("恢复") : L.T("归档"));
        TagLine.Text = string.Join("   ", tags.Split(", ", StringSplitOptions.RemoveEmptyEntries).Select(x => "#" + x));
        TagLine.ToolTip = TagLine.Text;
        TagLine.Visibility = TagLine.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void PopulateChatMenu(ContextMenu menu, Action onFav, Action onTags, Action onArchive, Action<FrameworkElement> onMove, FrameworkElement target)
    {
        void AddCmd(Button b, Action handler)
        {
            var entry = new MenuItem { Header = b.Content, IsEnabled = b.IsEnabled };
            entry.Click += (_, _) => handler();
            menu.Items.Add(entry);
        }
        AddCmd(FavoriteBtn, onFav);
        AddCmd(TagsBtn, onTags);
        AddCmd(ArchiveBtn, onArchive);
        AddCmd(GroupBtn, () => onMove(target));
    }

    internal string EditedTagsText => TagEditor.Text;

    internal void BeginEditTagsUi(string tags)
    {
        TagEditor.Text = tags;
        TagForm.Visibility = Visibility.Visible;
        TagEditor.Focus();
        TagEditor.SelectAll();
    }

    internal void EndTagsUi()
    {
        TagForm.Visibility = Visibility.Collapsed;
        TagEditor.Clear();
    }

    internal bool HandleEscape()
    {
        if (TextSizePopup.IsOpen) { TextSizePopup.IsOpen = false; return true; }
        if (CancelInlineEdit()) return true;
        if (TagForm.Visibility == Visibility.Visible) { host.EndTags(); return true; }
        if (TitleBox.IsKeyboardFocusWithin) { RestoreTitleOnEscape(); return true; }
        if (UserNotesBox.IsKeyboardFocusWithin) { Keyboard.ClearFocus(); return true; }
        if (InMeetingSearchBar.Visibility == Visibility.Visible) { CloseInMeetingSearch(); return true; }
        if (ViewModel.InspectorOpen) { CloseInspector(); return true; }
        return false;
    }
}

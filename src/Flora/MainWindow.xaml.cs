using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Flora.App.ViewModels;
using Flora.App.Workspaces;
using Flora.Localization;
using Flora.Sync;

namespace Flora.App;

/// Thin navigation shell hosting Sidebar + 4 main Workspaces + Ctrl+K Command Palette + Settings entrypoint.
public partial class MainWindow : Window
{
    private enum WorkspaceKind { Records, Actions, Knowledge, Sources }

    private readonly AppModel model;
    private string? selected;
    private bool refreshingList;
    private readonly DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly DispatcherTimer listTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTime listShown;
    private bool listPending;
    private bool treeDirty = true;
    private bool liveOnlyPending;
    private bool todoBadgeDirty = true;
    private int todoBadgeVersion;
    private bool detailDirty;
    private int lastSessionCount;

    private const double DefaultSidebarWidth = 268;
    private const double MinSidebarWidth = 200;
    private const double MaxSidebarWidth = 460;
    private bool sidebarCollapsed;
    private double savedSidebarWidth = DefaultSidebarWidth;
    private WorkspaceKind activeWorkspace = WorkspaceKind.Records;
    private bool followupReturnToLive;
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

    internal bool IsLibraryClosed => libraryClosed;
    internal string SidebarQuery => SearchBox.Text.Trim();
    internal string? CurrentActiveId => ActiveId;
    internal bool IsLiveVisible => RecordsWorkspace.IsLiveVisible;
    internal LiveMeetingPanel? MeetingPanel => RecordsWorkspace.MeetingPanel;

    internal bool IsPrivacySensitiveView =>
        model.IsListening
        || (RecordsWorkspace.Visibility == Visibility.Visible && RecordsWorkspace.ViewModel.IsPrivacySensitive)
        || (ActionsWorkspace.Visibility == Visibility.Visible && ActionsWorkspace.ViewModel.IsPrivacySensitive)
        || (KnowledgeWorkspace.Visibility == Visibility.Visible && KnowledgeWorkspace.ViewModel.IsPrivacySensitive)
        || (SourcesWorkspace.Visibility == Visibility.Visible && SourcesWorkspace.ViewModel.IsPrivacySensitive);

    public MainWindow(AppModel model)
    {
        this.model = model;
        InitializeComponent();

        RecordsWorkspace.Bind(this, model);
        ActionsWorkspace.Bind(this, model, source, RefreshCapture);
        KnowledgeWorkspace.Bind(model, () => ChatMessages, entry => ((App)Application.Current).OpenEvidence(entry), RefreshCapture);
        SourcesWorkspace.Bind(model, source, chatCache, id => OpenSearchMeeting(id, ""), entry => ((App)Application.Current).OpenEvidence(entry), RefreshCapture);
        CommandPalette.Configure(
            model,
            () => threads,
            id => OpenSearchMeeting(id, ""),
            id => TrySelectThread(id),
            (cat, kw) => ((App)Application.Current).OpenSettingsTab(cat, kw),
            ExecutePaletteCommand);

        SourceInitialized += (_, _) => Native.InstallMeetingFocusHook(this);
        model.FollowCaptureSetting(this, RefreshCapture);
        if (model.Inbox != null)
        {
            model.Inbox.Queue.MediaReceived += MediaReceived;
            Closed += (_, _) => model.Inbox.Queue.MediaReceived -= MediaReceived;
        }
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); RefreshList(); };
        listTimer.Tick += (_, _) => { listTimer.Stop(); RefreshList(); };
        Closed += (_, _) => { searchTimer.Stop(); listTimer.Stop(); Theme.Changed -= OnThemeChanged; };
        Deactivated += (_, _) => HideDropOverlay();
        PreviewKeyDown += MainWindow_PreviewKeyDown;
        StateChanged += (_, _) => { if (WindowState != WindowState.Minimized && listPending) RefreshList(); };

        UiText.Set(this, "Title", () => L.F("{0} · 对话记录", L.T("拾声 · EchoNote")));
        Icon = Icons.Mark(64, false);
        Logo.Source = Icons.Mark(52, false);
        AppName.Text = Brand.Name;

        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, area.Width * 0.92);
        Height = Math.Min(Height, area.Height * 0.92);

        savedSidebarWidth = AppSettings.ClampSidebarWidth(model.Settings.SidebarWidth);
        if (model.Settings.SidebarCollapsed) ApplyCollapsedSidebar(true, save: false);
        else SidebarCol.Width = new GridLength(savedSidebarWidth);
        SizeChanged += (_, _) => ClampSidebarToWindowWidth();

        PropertyChangedEventManager.AddHandler(L.Instance, LanguageChanged, "Item[]");
        Theme.Changed += OnThemeChanged;
        model.Store.Changed += StoreUpdated;
        model.StateChanged += StateUpdated;
        model.DisplaySettingsChanged += DisplaySettingsUpdated;
        model.Sync.Changed += SyncUpdated;
        model.NotesChanged += OnNotesChanged;
        model.Glossary.Changed += GlossaryUpdated;
        model.SaveAlert += OnSaveAlert;
        model.SaveAlertCleared += OnSaveAlertCleared;

        RecordsWorkspace.ViewModel.PropertyChanged += WorkspaceSensitivity_Changed;
        ActionsWorkspace.ViewModel.PropertyChanged += WorkspaceSensitivity_Changed;
        KnowledgeWorkspace.ViewModel.PropertyChanged += WorkspaceSensitivity_Changed;
        SourcesWorkspace.ViewModel.PropertyChanged += WorkspaceSensitivity_Changed;
        ConversationSourceChanged += ActionsWorkspace.Followup.SourceChanged;

        Closed += (_, _) =>
        {
            model.Store.Changed -= StoreUpdated;
            model.StateChanged -= StateUpdated;
            model.DisplaySettingsChanged -= DisplaySettingsUpdated;
            model.Sync.Changed -= SyncUpdated;
            model.Glossary.Changed -= GlossaryUpdated;
            model.NotesChanged -= OnNotesChanged;
            model.SaveAlert -= OnSaveAlert;
            model.SaveAlertCleared -= OnSaveAlertCleared;
            RecordsWorkspace.ViewModel.PropertyChanged -= WorkspaceSensitivity_Changed;
            ActionsWorkspace.ViewModel.PropertyChanged -= WorkspaceSensitivity_Changed;
            KnowledgeWorkspace.ViewModel.PropertyChanged -= WorkspaceSensitivity_Changed;
            SourcesWorkspace.ViewModel.PropertyChanged -= WorkspaceSensitivity_Changed;
            ConversationSourceChanged -= ActionsWorkspace.Followup.SourceChanged;
            PropertyChangedEventManager.RemoveHandler(L.Instance, LanguageChanged, "Item[]");
            RecordsWorkspace.DisposeResources();
            ActionsWorkspace.Leave();
        };

        SessionList.PreviewMouseLeftButtonDown += (_, _) => ShowLibrary();
        SessionList.PreviewMouseRightButtonDown += (_, _) => ShowLibrary();
        SearchBox.PreviewMouseLeftButtonDown += (_, _) => ShowLibrary();
        SearchBox.PreviewTextInput += (_, _) => ShowLibrary();
        SessionList.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Up or Key.Down or Key.Home or Key.End or Key.Enter or Key.PageDown or Key.PageUp)
                ShowLibrary();
        };

        SetupConversations();
        Refresh();
    }

    private void WorkspaceSensitivity_Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RecordsLiveViewModel.IsPrivacySensitive)
            or nameof(RecordsLiveViewModel.IsLiveMode)
            or nameof(RecordsLiveViewModel.InspectorOpen)
            or nameof(RecordsLiveViewModel.PreMeetingMemoryCardVisible)
            or nameof(RecordsLiveViewModel.ConsistencyRadarVisible)
            or nameof(ActionsTodosViewModel.ActiveTab)
            or nameof(ActionsTodosViewModel.FollowupPrivacyActive)
            or nameof(SourcesImportViewModel.ActiveTab)
            or nameof(SourcesImportViewModel.WeChatPreviewVisible))
        {
            RefreshCapture();
        }
    }

    private void StoreUpdated() => Dispatcher.BeginInvoke(() => { InvalidateAsyncSearch(); RequestList(liveOnly: true); });
    private void StateUpdated() => Dispatcher.BeginInvoke(() => { if (!libraryClosed) { RenderSyncStatusBadge(); RefreshSelectedDetails(); } });
    private void DisplaySettingsUpdated() => Dispatcher.BeginInvoke(() => { RecordsWorkspace.OnDisplaySettingsUpdated(); if (selected != null) ShowDetail(selected); });
    private void SyncUpdated() => Dispatcher.BeginInvoke(() =>
    {
        if (libraryClosed) return;
        RenderSyncStatusBadge();
        todoBadgeDirty = true;
        if (model.Sync.Status.State == SyncState.Succeeded) RefreshTodoBadge();
    });
    private void OnSaveAlert(string msg, bool _) => Dispatcher.BeginInvoke(() => RecordsWorkspace.ShowSaveError(msg));
    private void OnSaveAlertCleared() => Dispatcher.BeginInvoke(RecordsWorkspace.ClearSaveError);
    private void GlossaryUpdated() => Dispatcher.BeginInvoke(() => { RecordsWorkspace.OnGlossaryUpdated(); RefreshSelectedDetails(); });
    private void OnNotesChanged() => Dispatcher.BeginInvoke(() =>
    {
        todoBadgeDirty = true;
        RefreshTodoBadge();
        RecordsWorkspace.OnNotesChanged();
        if (selected != null) ShowDetail(selected);
    });
    private void OnThemeChanged() => Dispatcher.BeginInvoke(() =>
    {
        RenderThemeButton();
        RenderSyncStatusBadge();
        RecordsWorkspace.OnThemeChanged();
    });
    private void LanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        cachedChatRows = null;
        InvalidateAsyncSearch();
        treeDirty = true;
        RecordsWorkspace.OnLanguageChanged();
        ActionsWorkspace.Followup.LanguageChanged();
        Refresh();
    }

    public void Refresh()
    {
        treeDirty = true;
        InvalidateAsyncSearch();
        AppName.Text = Brand.Name;
        UiText.Set(ListenBtn, "Content", () => model.IsListening ? L.T("● 收听中 · 点击结束") : L.T("开始收听"));
        ListenBtn.Style = (Style)FindResource(model.IsListening ? "OnAirBtn" : "PrimaryBtn");
        LiveBtn.Visibility = model.IsListening ? Visibility.Visible : Visibility.Collapsed;
        TranslateOn.IsChecked = model.Settings.TranslationOn;
        RecordsWorkspace.RefreshLiveAndAudioState();
        RenderThemeButton();
        RenderSidebarToggleButton();
        RenderSyncStatusBadge();
        RequestList();
    }

    private void RequestList(bool liveOnly = false)
    {
        if (liveOnly) liveOnlyPending = true;
        else liveOnlyPending = false;
        if (WindowState == WindowState.Minimized) { listPending = true; return; }
        var wait = TimeSpan.FromSeconds(1) - (DateTime.UtcNow - listShown);
        if (wait <= TimeSpan.Zero) RefreshList();
        else { listTimer.Interval = wait; listTimer.Start(); }
    }

    // ── Workspace & Live Shell Navigation ──

    private void SwitchWorkspace(WorkspaceKind kind)
    {
        if (activeWorkspace == WorkspaceKind.Actions && kind != WorkspaceKind.Actions) ActionsWorkspace.Leave();
        activeWorkspace = kind;
        RecordsWorkspace.Visibility = kind == WorkspaceKind.Records ? Visibility.Visible : Visibility.Collapsed;
        ActionsWorkspace.Visibility = kind == WorkspaceKind.Actions ? Visibility.Visible : Visibility.Collapsed;
        KnowledgeWorkspace.Visibility = kind == WorkspaceKind.Knowledge ? Visibility.Visible : Visibility.Collapsed;
        SourcesWorkspace.Visibility = kind == WorkspaceKind.Sources ? Visibility.Visible : Visibility.Collapsed;
        UpdateNavHighlight();
        RefreshCapture();
    }

    private void UpdateNavHighlight()
    {
        RecordsBtn.Foreground = activeWorkspace == WorkspaceKind.Records ? Theme.Primary : Theme.Grey;
        ActionsBtn.Foreground = activeWorkspace == WorkspaceKind.Actions ? Theme.Primary : Theme.Grey;
        KnowledgeBtn.Foreground = activeWorkspace == WorkspaceKind.Knowledge ? Theme.Primary : Theme.Grey;
        SourcesBtn.Foreground = activeWorkspace == WorkspaceKind.Sources ? Theme.Primary : Theme.Grey;
    }

    internal LiveMeetingPanel ShowMeetingPanel(bool ready)
    {
        followupReturnToLive = false;
        SwitchWorkspace(WorkspaceKind.Records);
        var panel = RecordsWorkspace.ShowMeetingPanel(ready);
        Native.SetMeetingMode(this, true);
        UpdateNavHighlight();
        return panel;
    }

    internal void ShowLibrary()
    {
        followupReturnToLive = false;
        var leftLive = RecordsWorkspace.IsLiveVisible;
        if (leftLive) Native.SetMeetingMode(this, false);
        SwitchWorkspace(WorkspaceKind.Records);
        RecordsWorkspace.ShowLibrary();
        RefreshCapture();
        if (detailDirty)
        {
            detailDirty = false;
            RefreshSelectedDetails();
        }
    }

    internal void LeaveFollowup()
    {
        if (followupReturnToLive)
        {
            followupReturnToLive = false;
            ShowMeetingPanel(ready: !model.IsListening);
            return;
        }
        ShowLibrary();
    }

    internal void RefreshCapture()
    {
        if (libraryClosed) return;
        if (activeWorkspace == WorkspaceKind.Records && RecordsWorkspace.IsLiveVisible)
            MeetingPanel?.ApplyCapturable();
        else
            model.ApplyCaptureSetting(this, inScope: IsPrivacySensitiveView);
    }

    internal void OpenProjectMemory(string? groupId, Evidence? seed = null)
    {
        SwitchWorkspace(WorkspaceKind.Knowledge);
        KnowledgeWorkspace.SelectTab(KnowledgeReviewSubTab.ProjectMemory, groupId: groupId, seed: seed);
    }

    internal void OpenMediaImport(string? initialFile = null)
    {
        SwitchWorkspace(WorkspaceKind.Sources);
        SourcesWorkspace.SelectTab(SourcesImportSubTab.MediaImport, initialMediaFile: initialFile);
    }

    internal bool OpenSearchMeeting(string id, string term)
    {
        if (model.Store.Snapshot(id) is not { } session) return false;
        ShowLibrary();
        ResetConversationFilters();
        if (!InLibraryScope(session)) AllScope.IsChecked = true;
        var nextQuery = SessionSearch.Matches(session, term) || DisplayTitle(session).Contains(term, StringComparison.OrdinalIgnoreCase) ? term : "";
        if (!string.Equals(SearchBox.Text.Trim(), nextQuery, StringComparison.Ordinal))
        {
            if (nextQuery.Length > 0) SearchBox.Text = nextQuery;
            else SearchBox.Clear();
        }
        searchTimer.Stop();
        RefreshList(id);
        foreach (var group in treeGroups.Where(g => g.Children.Any(c => c.Id == id))) group.IsExpanded = true;
        ShowDetail(id);
        return selected == id;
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

    private void ClearSearch_Click(object sender, RoutedEventArgs e) { SearchBox.Clear(); SearchBox.Focus(); }
    private void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { RecordsWorkspace.MoveSearch(1); e.Handled = true; }
    }

    // ── Sidebar & Header Controls ──

    internal static double ComputeEffectiveMaxSidebarWidth(double windowWidth)
        => !double.IsFinite(windowWidth) || windowWidth <= 0 ? MaxSidebarWidth
            : Math.Clamp(windowWidth - 52 - 4 - 340, MinSidebarWidth, MaxSidebarWidth);

    internal static string ResolveMeetingSearchQuery(string sidebarQuery, bool inMeetingBarOpen, string inMeetingQuery)
    {
        if (inMeetingBarOpen) { var local = (inMeetingQuery ?? "").Trim(); if (local.Length > 0) return local; }
        var sidebar = (sidebarQuery ?? "").Trim();
        return sidebar.StartsWith('#') ? "" : sidebar;
    }

    private void ClampSidebarToWindowWidth()
    {
        if (SidebarCol == null || sidebarCollapsed || ActualWidth <= 0) return;
        var max = ComputeEffectiveMaxSidebarWidth(ActualWidth);
        SidebarCol.MaxWidth = max;
        if (SidebarCol.ActualWidth > max + 0.5 || (SidebarCol.Width.IsAbsolute && SidebarCol.Width.Value > max + 0.5))
            SidebarCol.Width = new GridLength(max);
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
    private void ToggleSidebar() => ApplyCollapsedSidebar(!sidebarCollapsed, save: true);

    private void ApplyCollapsedSidebar(bool collapse, bool save)
    {
        sidebarCollapsed = collapse;
        if (collapse)
        {
            var cur = SidebarCol.ActualWidth > 0 ? SidebarCol.ActualWidth : SidebarCol.Width.IsAbsolute ? SidebarCol.Width.Value : savedSidebarWidth;
            if (cur >= MinSidebarWidth && cur <= MaxSidebarWidth) savedSidebarWidth = cur;
            SidebarPanel.Visibility = Visibility.Collapsed;
            SidebarCol.MinWidth = 0;
            SidebarCol.Width = new GridLength(0);
            SidebarSplitter.Visibility = Visibility.Collapsed;
            SidebarSplitterCol.Width = new GridLength(0);
        }
        else
        {
            var maxAllowed = ActualWidth > 0 ? ComputeEffectiveMaxSidebarWidth(ActualWidth) : MaxSidebarWidth;
            SidebarCol.MaxWidth = maxAllowed;
            SidebarCol.MinWidth = MinSidebarWidth;
            SidebarCol.Width = new GridLength(Math.Clamp(savedSidebarWidth, MinSidebarWidth, maxAllowed));
            SidebarPanel.Visibility = Visibility.Visible;
            SidebarSplitterCol.Width = new GridLength(4);
            SidebarSplitter.Visibility = Visibility.Visible;
        }
        if (save) { model.Settings.SidebarCollapsed = collapse; model.Settings.SidebarWidth = AppSettings.ClampSidebarWidth(savedSidebarWidth); model.SaveSettings(); }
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
        Brush dotBrush = Theme.Grey2, textBrush = Theme.Grey;
        string label = L.T("未开启"), tip = L.T("云同步未开启 · 点击前往「设置 › 集成与云同步」");
        if (cfg.Enabled)
        {
            if (st.State == SyncState.Syncing) { dotBrush = textBrush = Theme.Primary; label = L.T("同步中…"); tip = label; }
            else if (st.State == SyncState.Failed) { dotBrush = textBrush = Theme.DangerText; label = L.T("同步失败"); tip = st.LastDetail ?? label; }
            else if (st.LastSyncAt is { } last) { dotBrush = Theme.OnAirText; textBrush = Theme.Grey; label = L.F("已同步 {0:HH:mm}", last.ToLocalTime()); tip = label; }
            else { dotBrush = Theme.Primary; textBrush = Theme.Grey; label = L.T("已连接"); tip = label; }
        }
        SyncStatusDot.Fill = dotBrush;
        SyncStatusText.Foreground = textBrush;
        SyncStatusText.Text = label;
        SyncStatusBtn.ToolTip = tip;
        SyncStatusBtn.IsEnabled = !manualSyncInFlight;
    }

    private void SyncStatus_Click(object sender, RoutedEventArgs e)
    {
        if (!model.Settings.Sync.Enabled) { ((App)Application.Current).OpenSettingsTab(4); return; }
        if (model.Sync.Status.State == SyncState.Syncing || manualSyncInFlight) return;
        manualSyncInFlight = true;
        RenderSyncStatusBadge();
        _ = WorkspaceViewModelBase.SafeRunAsync(TriggerManualSyncAsync);
    }

    private async Task TriggerManualSyncAsync()
    {
        try { await Task.Run(() => model.Sync.SyncNowAsync()); }
        finally { if (!libraryClosed) { manualSyncInFlight = false; RenderSyncStatusBadge(); } }
    }

    internal static bool ConfirmStopMeeting(Window? owner, AppModel model)
    {
        var elapsed = model.Meeting?.ElapsedSeconds ?? 0;
        if (elapsed <= 30) return true;
        return Dialog.Confirm(owner, L.T("结束当前会议？"), L.T("将停止录音并自动整理最终纪要。"), L.T("结束会议"), danger: true, defaultCancel: true);
    }

    private void Listen_Click(object sender, RoutedEventArgs e)
    {
        if (model.IsListening && !ConfirmStopMeeting(this, model)) return;
        _ = WorkspaceViewModelBase.SafeRunAsync(() => ((App)Application.Current).ToggleListening());
    }
    private void Live_Click(object sender, RoutedEventArgs e) => ShowMeetingPanel(ready: !model.IsListening);
    private void Translate_Click(object sender, RoutedEventArgs e) => model.SetTranslation(TranslateOn.IsChecked == true);
    private void Theme_Click(object sender, RoutedEventArgs e) { model.Settings.Theme = model.Settings.Theme == ThemeMode.Dark ? ThemeMode.Light : ThemeMode.Dark; model.SaveSettings(); Theme.Apply(model.Settings.Theme); }
    private void Settings_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).OpenSettings();
    private void RenderThemeButton()
    {
        if (ThemeIcon == null || ThemeBtn == null) return;
        var dark = Theme.IsDark;
        ThemeIcon.Text = dark ? "\uE706" : "\uE708";
        ThemeBtn.ToolTip = L.T(dark ? "切换到浅色主题" : "切换到深色主题");
    }

    internal void NotifyTodosChanged()
    {
        todoBadgeDirty = true;
        UpdateTodoBadge();
    }

    private void UpdateTodoBadge()
    {
        if (!todoBadgeDirty) return;
        todoBadgeDirty = false;
        var ver = ++todoBadgeVersion;
        var store = model.Store;
        var roaming = Paths.Roaming;
        _ = WorkspaceViewModelBase.SafeRunAsync(async () =>
        {
            var count = await Task.Run(() => TodoCenter.CountPendingUnified(store, new ResearchBook(roaming)));
            if (libraryClosed || ver != todoBadgeVersion) return;
            TodoBadgeText.Text = count > 99 ? "99+" : count.ToString();
            TodoBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        });
    }

    private void RefreshTodoBadge() => UpdateTodoBadge();

    // ── Shortcuts & Drag-Drop ──

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if ((mods & (ModifierKeys.Control | ModifierKeys.Alt)) == ModifierKeys.Control)
        {
            if (key == Key.K && mods == ModifierKeys.Control) { CommandPalette.Toggle(); e.Handled = true; return; }
            if (key == Key.C && (mods & ModifierKeys.Shift) == ModifierKeys.Shift && activeWorkspace == WorkspaceKind.Records && !RecordsWorkspace.IsLiveVisible)
            { RecordsWorkspace.CopyMarkdownToClipboard(); e.Handled = true; return; }
            if (key == Key.B && mods == ModifierKeys.Control) { ToggleSidebar(); e.Handled = true; return; }
            if (key == Key.F && mods == ModifierKeys.Control)
            {
                if (activeWorkspace == WorkspaceKind.Records && RecordsWorkspace.IsLiveVisible) { MeetingPanel?.OpenLiveSearch(); e.Handled = true; return; }
                if (activeWorkspace == WorkspaceKind.Records && RecordsWorkspace.IsDetailVisible) { RecordsWorkspace.OpenInMeetingSearch(); e.Handled = true; return; }
                FocusSidebarSearch(); e.Handled = true; return;
            }
            if (key is Key.OemPlus or Key.Add) { StepReadingScale(0.1); e.Handled = true; return; }
            if (key is Key.OemMinus or Key.Subtract) { StepReadingScale(-0.1); e.Handled = true; return; }
            if (key is Key.D0 or Key.NumPad0) { ResetReadingScale(); e.Handled = true; return; }
            return;
        }
        if (mods != ModifierKeys.None) return;
        if (key == Key.Escape)
        {
            if (CommandPalette.Visibility == Visibility.Visible) { CommandPalette.Close(); e.Handled = true; return; }
            if (DropOverlay.Visibility == Visibility.Visible) HideDropOverlay();
            if (activeWorkspace == WorkspaceKind.Records && RecordsWorkspace.IsLiveVisible && MeetingPanel?.HandleEscape() == true) { e.Handled = true; return; }
            if (activeWorkspace == WorkspaceKind.Records && RecordsWorkspace.HandleEscape()) { e.Handled = true; return; }
            if (SearchBox.Text.Length > 0) { SearchBox.Clear(); e.Handled = true; return; }
            if (mergeMode) { SetMergeMode(false); e.Handled = true; return; }
            return;
        }
        if (key == Key.F2 && activeWorkspace == WorkspaceKind.Records && !RecordsWorkspace.IsLiveVisible
            && !IsTextOrDropdownFocused(e.OriginalSource as DependencyObject))
        {
            RecordsWorkspace.FocusTitleForRename();
            e.Handled = true;
            return;
        }
        if (key == Key.Space && activeWorkspace == WorkspaceKind.Records && !RecordsWorkspace.IsLiveVisible && RecordsWorkspace.CanToggleReplayAudio
            && !IsTextOrDropdownFocused(e.OriginalSource as DependencyObject)
            && !IsInsideButtonBase(e.OriginalSource as DependencyObject)
            && !IsInsideTreeViewOrOtherSlider(e.OriginalSource as DependencyObject))
        {
            RecordsWorkspace.ToggleAudioPlayback();
            e.Handled = true;
        }
    }

    private static bool IsTextOrDropdownFocused(DependencyObject? src)
    {
        for (var cur = src; cur != null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is TextBox tb && !tb.IsReadOnly) return true;
            if (cur is PasswordBox or ComboBox or ComboBoxItem or System.Windows.Controls.Primitives.TextBoxBase) return true;
        }
        return false;
    }

    private static bool IsInsideButtonBase(DependencyObject? src)
    {
        for (var cur = src; cur != null; cur = VisualTreeHelper.GetParent(cur))
            if (cur is System.Windows.Controls.Primitives.ButtonBase) return true;
        return false;
    }

    private bool IsInsideTreeViewOrOtherSlider(DependencyObject? src)
    {
        for (var cur = src; cur != null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is TreeViewItem or TreeView) return true;
            if (cur is Slider slider && !ReferenceEquals(slider, RecordsWorkspace.AudioSliderControl)) return true;
        }
        return false;
    }

    private (List<string> Media, List<string> Images) ClassifyDroppedFiles(DragEventArgs e)
    {
        var media = new List<string>();
        var images = new List<string>();
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return (media, images);
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw) || DirectoryExists(raw) || !IsSafeDropFile(raw)) continue;
            var ext = Path.GetExtension(raw);
            if (SupportedDropMediaExtensions.Contains(ext)) media.Add(raw);
            else if (SupportedDropImageExtensions.Contains(ext)) images.Add(raw);
        }
        return (media, images);
    }

    private bool CanAttachDroppedImages() =>
        activeWorkspace == WorkspaceKind.Records && !RecordsWorkspace.IsLiveVisible && selected != null && selected != model.Store.LiveId && model.Store.Get(selected)?.EndedAt != null;

    private void ShowDropOverlay(int mediaCount, int imageCount)
    {
        dragOverlayGen++;
        DropOverlayTitle.Text = mediaCount > 0 ? (mediaCount == 1 ? L.T("松开鼠标导入音视频") : L.F("松开鼠标导入 {0} 个音视频文件", mediaCount))
            : (imageCount == 1 ? L.T("松开鼠标添加会议截图") : L.F("松开鼠标添加 {0} 张会议截图", imageCount));
        DropOverlay.Visibility = Visibility.Visible;
    }

    private void HideDropOverlay() { dragOverlayGen++; if (DropOverlay != null) DropOverlay.Visibility = Visibility.Collapsed; }
    private void MainWindow_DragEnter(object sender, DragEventArgs e) => HandleWindowDrag(e);
    private void MainWindow_DragOver(object sender, DragEventArgs e) => HandleWindowDrag(e);
    private void MainWindow_DragLeave(object sender, DragEventArgs e)
    {
        if (DropOverlay?.Visibility != Visibility.Visible) return;
        var gen = dragOverlayGen;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { if (dragOverlayGen == gen) HideDropOverlay(); });
    }

    private void HandleWindowDrag(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (dropping || IsLiveVisible) { e.Effects = DragDropEffects.None; HideDropOverlay(); e.Handled = true; return; }
        var (media, images) = ClassifyDroppedFiles(e);
        var validImages = CanAttachDroppedImages() ? images.Count : 0;
        if (media.Count > 0 || validImages > 0) { e.Effects = DragDropEffects.Copy; ShowDropOverlay(media.Count, validImages); }
        else { e.Effects = DragDropEffects.None; HideDropOverlay(); }
        e.Handled = true;
    }

    private void MainWindow_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        HideDropOverlay();
        e.Handled = true;
        if (dropping || IsLiveVisible) return;
        var (media, images) = ClassifyDroppedFiles(e);
        var attachImages = CanAttachDroppedImages() && images.Count > 0 ? selected : null;
        if (media.Count == 0 && attachImages == null) return;
        dropping = true;
        _ = WorkspaceViewModelBase.SafeRunAsync(async () =>
        {
            try
            {
                if (media.Count > 0) await HandleDroppedMediaAsync(media);
                if (attachImages != null) await HandleDroppedImagesAsync(attachImages, images);
            }
            finally { dropping = false; }
        });
    }

    private async Task HandleDroppedMediaAsync(List<string> mediaFiles)
    {
        if (model.Inbox is { } inbox)
        {
            var inboxReady = mediaFiles.Where(p => SupportedInboxMediaExtensions.Contains(Path.GetExtension(p))).ToList();
            var fallback = mediaFiles.Where(p => !SupportedInboxMediaExtensions.Contains(Path.GetExtension(p))).ToList();
            if (inboxReady.Count > 0)
            {
                var (added, failed) = await Task.Run(async () =>
                {
                    int ok = 0, err = 0;
                    foreach (var p in inboxReady)
                    {
                        try { await inbox.Queue.AddAsync(p).ConfigureAwait(false); ok++; }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException) { err++; }
                    }
                    return (ok, err);
                });
                if (libraryClosed) return;
                if (added > 0) OpenInbox();
                model.Say(added > 0 ? L.F("已加入录音收件箱 {0} 个文件", added) : L.T("未能加入录音收件箱，请检查格式和权限。"));
                if (fallback.Count == 0) return;
            }
            if (fallback.Count > 0) OpenMediaImport(fallback[0]);
            return;
        }
        OpenMediaImport(mediaFiles[0]);
    }

    private async Task HandleDroppedImagesAsync(string sessionId, List<string> imageFiles)
    {
        var snap = model.Store.Snapshot(sessionId);
        if (snap == null || snap.EndedAt == null || sessionId == model.LiveSessionId) return;
        var t = snap.Lines.LastOrDefault()?.T ?? 0;
        var (attached, addedSnaps) = await Task.Run(() =>
        {
            var ok = 0;
            var created = new List<(MeetingSnapshot Snap, byte[] Bytes)>();
            foreach (var path in imageFiles)
            {
                try
                {
                    if (!IsSafeDropFile(path)) continue;
                    var info = new FileInfo(path);
                    if (info.Length is <= 0 or > MaxDropImageBytes) continue;
                    var ext = Path.GetExtension(path).ToLowerInvariant();
                    var bytes = File.ReadAllBytes(path);
                    var addedSnap = model.Store.AddSnapshot(sessionId, t, bytes, ext);
                    if (addedSnap != null) { ok++; created.Add((addedSnap, bytes)); }
                }
                catch { }
            }
            return (ok, created);
        });
        if (libraryClosed || attached == 0) return;
        if (model.Settings.SnapshotVisionOn && model.Ai.HasKey)
            foreach (var item in addedSnaps) _ = model.DescribeSnapshotAsync(sessionId, item.Snap.Id, item.Bytes);
        if (selected == sessionId) ShowDetail(sessionId);
        model.Say(attached == 1 ? L.T("已保存会议截图") : L.F("已添加 {0} 张会议截图", attached));
    }

    internal static bool IsSafeDropFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var attr = File.GetAttributes(path);
            if ((attr & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
            var dir = Path.GetDirectoryName(path);
            while (!string.IsNullOrEmpty(dir))
            {
                var dirAttrs = File.GetAttributes(dir);
                if ((dirAttrs & FileAttributes.ReparsePoint) != 0) return false;
                dir = Path.GetDirectoryName(dir);
            }
            return true;
        }
        catch { return false; }
    }

    internal static bool DirectoryExists(string? path) => !string.IsNullOrWhiteSpace(path) && Directory.Exists(path);
    internal static string ReadTextFile(string path) => File.ReadAllText(path);
    internal static string? ReadSmallTextFile(string path, long maxBytes) => new FileInfo(path).Length > maxBytes ? null : ReadTextFile(path);
    internal static void WriteTextFile(string path, string content, Encoding encoding) => File.WriteAllText(path, content, encoding);

    internal static void CleanupImportTemps(string? tempWav, string? tempDir)
    {
        try { if (!string.IsNullOrWhiteSpace(tempWav) && File.Exists(tempWav)) File.Delete(tempWav); } catch { }
        try { if (!string.IsNullOrWhiteSpace(tempDir) && Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
    }

    internal static BitmapSource? TryDecodeImage(string path, int? decodePixelWidth = null)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            if (decodePixelWidth is > 0) bmp.DecodePixelWidth = decodePixelWidth.Value;
            bmp.StreamSource = fs;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    internal static Task ExportSessionFileAsync(string format, string targetFile, Session s, string sessionFolder, SpeakerDisplayMode speakerDisplay, PocketMedia[] videos) =>
        Task.Run(() =>
        {
            var temporary = targetFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            try
            {
                if (format == "docx") File.WriteAllBytes(temporary, WordExport.Create(s, speakerDisplay));
                else if (format == "md-bundle")
                {
                    using var fs = File.Create(temporary);
                    TranscriptExport.WriteMarkdown(fs, s, sessionFolder, speakerDisplay, videos, bundle: true);
                }
                else
                {
                    var text = format switch
                    {
                        "srt-bilingual" => TranscriptExport.Srt(s, TranscriptExport.SubtitleTrack.Bilingual, includeSpeaker: false, speakerDisplay),
                        "srt-source" => TranscriptExport.Srt(s, TranscriptExport.SubtitleTrack.SourceOnly, includeSpeaker: false, speakerDisplay),
                        "vtt-bilingual" => TranscriptExport.Vtt(s, TranscriptExport.SubtitleTrack.Bilingual, includeSpeaker: false, speakerDisplay),
                        _ => TranscriptExport.Markdown(s, speakerDisplay),
                    };
                    WriteTextFile(temporary, text, utf8NoBom);
                }
                File.Move(temporary, targetFile, overwrite: true);
            }
            finally { CleanupImportTemps(temporary, null); }
        });
}

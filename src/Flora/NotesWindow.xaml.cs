using Flora.App.Workspaces.Inspector;
using Flora.Localization;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Flora.Speak;
using Flora.Speech;

namespace Flora.App;

/// Live transcript, controls and coaching occupy the right pane of the records window.
public partial class LiveMeetingPanel : UserControl
{
    private readonly MainWindow host;
    private readonly AppModel model;
    private readonly LineVMCollection lines = [];
    private readonly System.ComponentModel.ICollectionView linesView;
    private bool fillingReadyGroups;
    private string? pendingReadyGroupId;
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer storeRefreshTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly DispatcherTimer rmsPollTimer = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private double pcLevel, micLevel;
    private bool cursorAnimating;
    private ScrollViewer? linesScroll;
    private ScrollViewer? TryGetLinesScroll()
    {
        if (linesScroll == null)
        {
            LinesList.ApplyTemplate();
            linesScroll = LinesList.Template?.FindName("LinesScroll", LinesList) as ScrollViewer;
        }
        return linesScroll;
    }
    internal ScrollViewer LinesScroll => TryGetLinesScroll()!;
    private string? sessionId;
    internal string? DisplayedSessionId => ReadyPanel.Visibility == Visibility.Visible ? null : sessionId;
    private DateTime startedAt;
    private MeetingEndWatch.Pending? pending;
    private bool syncingOpacity = true;
    private string? lastNotesKey;
    private bool notesDirty;
    private bool linesDirty;

    public LiveMeetingPanel(AppModel model, MainWindow host)
    {
        this.host = host;
        this.model = model;
        InitializeComponent();
        LivePanes.SetSplitRatio(model.Settings.LiveSplitRatio);
        Action<double> onLiveSplitChanged = ratio =>
        {
            model.Settings.LiveSplitRatio = AppSettings.ClampSplitRatio(ratio);
            model.SaveSettings();
        };
        LivePanes.SplitRatioChanged += onLiveSplitChanged;
        ApplyOpacity();
        linesView = System.Windows.Data.CollectionViewSource.GetDefaultView(lines);
        linesView.Filter = FilterLiveLine;
        LinesList.ItemsSource = linesView;
        FocusHistory.Open = OpenHighlight;
        SpeechTimeline.Locate = LocateTurn;
        MeetingBody.SizeChanged += (_, _) => ArrangeOverview();
        PropertyChangedEventManager.AddHandler(L.Instance, LanguageChanged, "Item[]");
        Theme.Changed += OnThemeChanged;
        host.Closed += (_, _) =>
        {
            clock.Stop();
            storeRefreshTimer.Stop();
            rmsPollTimer.Stop();
            LivePanes.SplitRatioChanged -= onLiveSplitChanged;
            Theme.Changed -= OnThemeChanged;
            PropertyChangedEventManager.RemoveHandler(L.Instance, LanguageChanged, "Item[]");
            model.LineChanged -= OnLine;
            model.Store.Changed -= StoreChanged;
            model.Subtitle -= OnSubtitle;
            model.NotesChanged -= RenderNotes;
            model.CoachChanged -= RefreshCoach;
            model.SpeakChanged -= RenderSpeak;
            model.StateChanged -= RenderSpeak;
            model.StateChanged -= RenderMic;
            model.StateChanged -= RenderPauseState;
            model.StateChanged -= RenderNotes;
            model.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        };
        Loaded += (_, _) => ApplyCapturable();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) { rmsPollTimer.Stop(); SetLiveCursor(false); return; }
            if (model.IsListening && !model.IsPaused) rmsPollTimer.Start();
            if (linesDirty) { linesDirty = false; OnLine(""); }
            if (notesDirty) { notesDirty = false; RenderNotes(); }
        };
        Header.SizeChanged += (_, _) => FitHeader();
        HeaderRight.SizeChanged += (_, _) => FitHeader();
        OnAirPill.SizeChanged += (_, _) => FitHeader();
        model.LineChanged += OnLine;
        // Speaker names (the user's or the AI's) change labels on lines already shown.
        model.Store.Changed += StoreChanged;
        model.Subtitle += OnSubtitle;
        model.NotesChanged += RenderNotes;
        model.CoachChanged += RefreshCoach;
        RefreshCoach();
        model.SpeakChanged += RenderSpeak;
        model.StateChanged += RenderSpeak;
        model.StateChanged += RenderMic;
        model.StateChanged += RenderPauseState;
        model.StateChanged += RenderNotes;
        model.DisplaySettingsChanged += OnDisplaySettingsChanged;
        clock.Tick += (_, _) => Tick();
        rmsPollTimer.Tick += (_, _) => PollAudioLevels();
        storeRefreshTimer.Tick += (_, _) =>
        {
            storeRefreshTimer.Stop();
            if (!IsVisible)
            {
                linesDirty = true;
                notesDirty = true;
                return;
            }
            OnLine("");
            RenderNotes();
        };
        RenderMic();
        RenderPauseState();
    }

    private void StoreChanged() => Dispatcher.BeginInvoke(() =>
    {
        if (!IsVisible)
        {
            linesDirty = true;
            notesDirty = true;
            return;
        }
        if (!storeRefreshTimer.IsEnabled) storeRefreshTimer.Start();
    });

    private void OnDisplaySettingsChanged() => Dispatcher.BeginInvoke(() =>
    {
        ApplyOpacity();
        SyncQuickTextSizeSlider();
        RenderNotes();
    });

    internal void OpenLiveSearch()
    {
        if (ReadyPanel.Visibility == Visibility.Visible) return;
        LiveSearchBar.Visibility = Visibility.Visible;
        LiveSearchBox.Focus();
        LiveSearchBox.SelectAll();
    }

    private void LiveSearchToggle_Click(object sender, RoutedEventArgs e)
    {
        if (LiveSearchBar.Visibility == Visibility.Visible)
        {
            LiveSearchBar.Visibility = Visibility.Collapsed;
            LiveSearchBox.Clear();
            linesView.Refresh();
        }
        else
        {
            OpenLiveSearch();
        }
    }

    private void LiveSearchClose_Click(object sender, RoutedEventArgs e)
    {
        LiveSearchBar.Visibility = Visibility.Collapsed;
        LiveSearchBox.Clear();
        linesView.Refresh();
    }

    private void LiveFilter_Changed(object sender, RoutedEventArgs e)
    {
        linesView?.Refresh();
    }

    private bool FilterLiveLine(object obj)
    {
        if (obj is not LineVM vm) return false;
        if (LiveStarFilterToggle?.IsChecked == true && !vm.Starred) return false;
        var q = LiveSearchBox?.Text.Trim() ?? "";
        if (q.Length == 0) return true;
        return (vm.Src?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (vm.Dst?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (vm.Who?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    internal bool HandleEscape()
    {
        if (OpacityPopup.IsOpen)
        {
            OpacityPopup.IsOpen = false;
            return true;
        }
        if (Editor.Visibility == Visibility.Visible)
        {
            Editor.Content = null;
            Editor.Visibility = Visibility.Collapsed;
            return true;
        }
        if (LiveSearchBar.Visibility == Visibility.Visible)
        {
            LiveSearchBar.Visibility = Visibility.Collapsed;
            LiveSearchBox.Clear();
            return true;
        }
        return false;
    }

    private void OnThemeChanged() => Dispatcher.BeginInvoke(() =>
    {
        RenderMic();
        RenderPauseState();
        if (ReadyPanel.Visibility == Visibility.Visible)
        {
            StateText.Foreground = Theme.NightMuted;
            OnAirPill.Background = Theme.NightRaised;
        }
        else if (!model.IsListening)
        {
            StateText.Foreground = Theme.NightMuted;
            OnAirPill.Background = Theme.NightRaised;
        }
        lastNotesKey = null;
        ApplyCapturable();
        SyncCoachDrawerVisibility();
        RenderNotes();
        RenderSpeak();
    });

    private void LanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        OnLine("");
        RenderNotes();
        RenderSpeak();
    }

    /// The microphone button: a mic, or a crossed-out one in red while it is closed.
    private void RenderMic()
    {
        var on = model.Settings.ListenMic;
        MicIcon.Text = on ? "" : "";
        MicBtn.Foreground = on ? Theme.NightMuted : Theme.Danger;
        UiText.Set(MicBtn, "ToolTip", () => on
            ? L.T("麦克风开着：点一下闭麦，只听电脑里的声音")
            : L.T("麦克风已关闭：点一下开启，同时收听你和会议室里的声音"));
        if (!on) UpdateRmsMeterBars();
        if (ReadyPanel.Visibility == Visibility.Visible) RenderFrom();
    }

    private void Mic_Click(object sender, RoutedEventArgs e) => model.SetMic(!model.Settings.ListenMic);

    private void Pause_Click(object sender, RoutedEventArgs e) => model.TogglePaused();

    private void RenderPauseState()
    {
        if (!model.IsListening) return;
        var paused = model.IsPaused;
        LiveDot.Visibility = Visibility.Visible;
        LiveDot.Fill = paused ? Theme.Warn : Theme.Danger;
        if (paused) ResetLiveActivity(showBars: false);
        else RenderLiveActivity();
        UiText.Set(StateText, "Text", () => paused ? L.T("已暂停") : L.T("收听中"));
        StateText.Foreground = paused ? Theme.WarnText : Theme.NightText;
        OnAirPill.Background = paused ? Theme.WarnBg : Theme.NightPill;
        PauseBtn.Visibility = Visibility.Visible;
        UiText.Set(PauseBtn, "Content", () => paused ? L.T("继续") : L.T("暂停"));
        UiText.Set(PauseBtn, "ToolTip", () => paused ? L.T("继续收听本场会议") : L.T("暂停收听（不结束本场会议）"));
        PauseBtn.Foreground = paused ? Theme.WarnText : Theme.NightText;
        if (paused) LivePanel.Visibility = Visibility.Collapsed;
        Tick();
        FitHeader();
    }

    private void PollAudioLevels()
    {
        if (!model.IsListening || model.IsPaused || !IsVisible) { rmsPollTimer.Stop(); return; }
        var levels = model.Meeting?.CurrentAudioLevels ?? Flora.Audio.AudioLevels.Zero;
        var fresh = levels.TimestampTicks > 0 && Environment.TickCount64 - levels.TimestampTicks <= 350;
        pcLevel = Flora.Audio.AudioLevels.StepDamped(pcLevel, levels.PcRms, active: fresh);
        micLevel = Flora.Audio.AudioLevels.StepDamped(micLevel, levels.MicRms, active: fresh && model.Settings.ListenMic);
        UpdateRmsMeterBars();
    }

    private void ResetLiveActivity(bool showBars)
    {
        rmsPollTimer.Stop();
        pcLevel = micLevel = 0.0;
        LiveActivityBars.Visibility = showBars ? Visibility.Visible : Visibility.Collapsed;
        UpdateRmsMeterBars();
    }

    private void RenderLiveActivity()
    {
        if (!model.IsListening || model.IsPaused) { ResetLiveActivity(showBars: false); return; }
        LiveActivityBars.Visibility = Visibility.Visible;
        if (IsVisible && !rmsPollTimer.IsEnabled) rmsPollTimer.Start();
        UpdateRmsMeterBars();
    }

    private void UpdateRmsMeterBars()
    {
        var active = model.IsListening && !model.IsPaused;
        var micOn = model.Settings.ListenMic;
        PcLevelBar.Height = 2.0 + pcLevel * 9.0;
        MicLevelBar.Height = micOn ? 2.0 + micLevel * 9.0 : 2.0;
        PcLevelBar.Background = pcLevel > 0.03 ? Theme.Primary : Theme.NightMuted;
        PcLevelBar.Opacity = pcLevel > 0.03 ? 1.0 : 0.45;
        MicLevelBar.Background = !micOn ? Theme.Danger : micLevel > 0.03 ? Theme.OnAir : Theme.NightMuted;
        MicLevelBar.Opacity = !micOn ? 0.8 : micLevel > 0.03 ? 1.0 : 0.45;
        LiveDot.Opacity = active && (pcLevel > 0.03 || micLevel > 0.03) ? 1.0 : 0.72;
    }

    private void SetLiveCursor(bool active)
    {
        if (active == cursorAnimating) return;
        cursorAnimating = active;
        if (!active) { LiveCursor.BeginAnimation(OpacityProperty, null); return; }
        var anim = new System.Windows.Media.Animation.DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(550))
        {
            AutoReverse = true,
            RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
        };
        LiveCursor.BeginAnimation(OpacityProperty, anim);
    }

    private static void SetShimmerState(FrameworkElement shimmer, bool active)
    {
        shimmer.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        shimmer.BeginAnimation(OpacityProperty, active
            ? new System.Windows.Media.Animation.DoubleAnimation(0.35, 0.85, TimeSpan.FromMilliseconds(700))
              { AutoReverse = true, RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever }
            : null);
    }

    private void Mode_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).SetDisplay(DisplayMode.Subtitles);

    private void Shared_Click(object sender, MouseButtonEventArgs e)
    {
        if (model.Settings.HideFromCaptures) return;
        e.Handled = true;
        model.Settings.HideFromCaptures = true;
        model.SaveSettings();
        if (Application.Current is App app) app.SwitchDisplay();
        else ApplyCapturable();
    }

    public void ApplyCapturable()
    {
        bool hide = model.Settings.HideFromCaptures;
        if (!host.IsLoaded || !host.IsLiveVisible) return;
        bool applied = model.ApplyCaptureSetting(host);
        bool hideFailed = hide && !applied;
        CoachSharing.Visibility = hideFailed ? Visibility.Visible : Visibility.Collapsed;
        Shared.Visibility = applied || hideFailed ? Visibility.Visible : Visibility.Collapsed;
        if (hideFailed)
        {
            Shared.Background = Theme.WarnBg;
            Shared.BorderBrush = Theme.WarnBorder;
            Shared.BorderThickness = new Thickness(1);
            Shared.Cursor = Cursors.Arrow;
            SharedIcon.Visibility = Visibility.Visible;
            SharedIcon.Text = "\uE7BA";
            SharedIcon.Foreground = Theme.WarnText;
            SharedText.Foreground = Theme.WarnText;
            UiText.Set(SharedText, "Text", () => L.T("隐藏失败 · 共享中可见"));
            UiText.Set(Shared, "ToolTip", () => L.T("当前系统无法隐藏此窗口，截图、录屏和屏幕共享里仍能看到它，请勿共享此屏幕"));
            FitHeader();
            return;
        }
        if (!hide)
        {
            Shared.Background = Theme.WarnBg;
            Shared.BorderBrush = Theme.WarnBorder;
            Shared.BorderThickness = new Thickness(1);
            Shared.Cursor = Cursors.Hand;
            SharedIcon.Visibility = Visibility.Visible;
            SharedIcon.Text = "\uE7BA";
            SharedIcon.Foreground = Theme.WarnText;
            SharedText.Foreground = Theme.WarnText;
            UiText.Set(SharedText, "Text", () => L.T("共享中可见"));
            UiText.Set(Shared, "ToolTip", () => L.T("当前窗口在截图和屏幕共享中可见 · 点击立即开启隐藏"));
            FitHeader();
            return;
        }
        Shared.Background = Theme.NightPill;
        Shared.BorderBrush = System.Windows.Media.Brushes.Transparent;
        Shared.BorderThickness = new Thickness(0);
        Shared.Cursor = Cursors.Arrow;
        SharedIcon.Visibility = Visibility.Visible;
        SharedIcon.Text = "\uED1A";
        SharedIcon.Foreground = Theme.NightMuted;
        SharedText.Foreground = Theme.NightText;
        UiText.Set(SharedText, "Text", () => L.T("对方看不到"));
        UiText.Set(Shared, "ToolTip", () => L.T("截图、录屏和屏幕共享里看不到这个窗口（设置 › 字幕里可以改）"));
        FitHeader();
    }

    public void ApplyOpacity()
    {
        var value = AppSettings.ClampOpacity(model.Settings.OverlayOpacity);
        // Window transparency applies only to the optional floating subtitles.
        var pct = Math.Round(value * 100);
        syncingOpacity = true;
        if (QuickOpacitySlider != null) QuickOpacitySlider.Value = pct;
        if (QuickOpacityValue != null) QuickOpacityValue.Text = $"{pct:0}%";
        syncingOpacity = false;
    }

    private void OpacityBtn_Click(object sender, RoutedEventArgs e)
    {
        ApplyOpacity();
        OpacityPopup.IsOpen = !OpacityPopup.IsOpen;
    }

    private void QuickOpacity_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (QuickOpacityValue != null) QuickOpacityValue.Text = $"{QuickOpacitySlider.Value:0}%";
        if (syncingOpacity) return;
        model.SetOverlayOpacity(QuickOpacitySlider.Value / 100.0);
    }

    /// 对方看不到 keeps only its eye when the words would not fit beside the buttons
    /// (a narrow panel, or 开始新会议 showing); the tooltip still says what it means.
    private void FitHeader()
    {
        if (Shared.Visibility != Visibility.Visible || Header.ActualWidth <= 0) return;
        SharedText.Visibility = Visibility.Visible;
        // Measure again with the words in: without this the cached size (maybe without them) comes back.
        for (DependencyObject? d = SharedText; d != null && d != Header; d = System.Windows.Media.VisualTreeHelper.GetParent(d))
            (d as UIElement)?.InvalidateMeasure();
        HeaderLeft.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var room = Header.ActualWidth - HeaderRight.ActualWidth - HeaderRight.Margin.Left;
        if (HeaderLeft.DesiredSize.Width > room && SharedIcon.Visibility == Visibility.Visible)
            SharedText.Visibility = Visibility.Collapsed;
    }

    /// Opened from the tray with no meeting going: the panel waits, and nothing records until
    /// 开始会议 (unless the user chose 单击直接开始收听 in settings).
    public void ShowReady()
    {
        Editor.Content = null;
        Editor.Visibility = Visibility.Collapsed;
        RenderFrom();
        FillReadyGroups();
        ReadyPanel.Visibility = Visibility.Visible;
        FocusHistory.ShowFor(model.Store, null);
        SpeechTimeline.Show(null, lines);
        coachDrawerOpen = false;
        SyncCoachDrawerVisibility();
        // Nothing behind the button: not the last meeting's transcript, not its notes.
        LivePanes.Visibility = Visibility.Collapsed;
        LiveDot.Visibility = Visibility.Collapsed;
        ResetLiveActivity(showBars: false);
        UiText.Set(StateText, "Text", () => L.T("未开始"));
        StateText.Foreground = Theme.NightMuted;
        OnAirPill.Background = Theme.NightRaised;
        ClockText.Text = DateTime.Now.ToString("HH:mm");
        clock.Stop();
        PauseBtn.Visibility = Visibility.Collapsed;
        StopBtn.Visibility = Visibility.Collapsed;
        StartBtn.Visibility = Visibility.Collapsed;
        ModeBtn.Visibility = Visibility.Collapsed;
        EndBanner.Visibility = Visibility.Collapsed;
        ApplyCapturable();
    }

    private void RenderFrom()
    {
        ReadyText.Text = model.Settings.ListenMic
            ? L.T("点「开始会议」后，拾声同时收听电脑里的声音和你的麦克风，实时出字幕、整理纪要。")
            : L.T("点「开始会议」后，拾声开始收听电脑里的声音，实时出字幕、整理纪要。");
        if (model.Settings.UseRemoteAsr)
        {
            var preset = RemoteAsrPresets.Find(model.Settings.RemoteAsr.Provider);
            ReadyModelBadge.Visibility = Visibility.Visible;
            ReadyModelText.Text = L.F("当前模型：远程 · {0}", L.T(preset.NameKey));
        }
        else if (AsrModels.IsWhisper(model.ActiveAsrModel))
        {
            ReadyModelBadge.Visibility = Visibility.Visible;
            ReadyModelText.Text = L.F("当前模型：{0}", L.T(AsrModels.InfoOf(model.ActiveAsrModel).NameKey));
        }
        else
        {
            ReadyModelBadge.Visibility = Visibility.Collapsed;
        }
    }

    private void FillReadyGroups()
    {
        if (ReadyGroupBox == null) return;
        fillingReadyGroups = true;
        try
        {
            var prev = pendingReadyGroupId;
            var found = false;
            ReadyGroupBox.Items.Clear();
            ReadyGroupBox.Items.Add(new ComboBoxItem { Content = L.T("不关联分组"), Tag = "" });
            ComboBoxItem? match = ReadyGroupBox.Items[0] as ComboBoxItem;
            foreach (var g in model.Store.Groups)
            {
                var item = new ComboBoxItem { Content = g.Name, Tag = g.Id };
                ReadyGroupBox.Items.Add(item);
                if (g.Id == prev)
                {
                    match = item;
                    found = true;
                }
            }
            if (!found) pendingReadyGroupId = null;
            ReadyGroupBox.SelectedItem = match;
        }
        finally
        {
            fillingReadyGroups = false;
        }
        RenderReadyBrief();
    }

    private void ReadyGroup_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (fillingReadyGroups) return;
        pendingReadyGroupId = (ReadyGroupBox?.SelectedItem as ComboBoxItem)?.Tag as string;
        if (string.IsNullOrEmpty(pendingReadyGroupId)) pendingReadyGroupId = null;
        RenderReadyBrief();
    }

    private void RenderReadyBrief()
    {
        if (ReadyBriefCard == null || ReadyBriefText == null) return;
        if (string.IsNullOrEmpty(pendingReadyGroupId))
        {
            ReadyBriefCard.Visibility = Visibility.Collapsed;
            ReadyBriefText.Text = "";
            return;
        }
        var parts = new List<string>();
        var last = model.Store.GetSummaries()
            .FirstOrDefault(s => model.Store.GroupOf(s.Id) == pendingReadyGroupId && s.EndedAt != null);
        if (last != null)
        {
            parts.Add(L.F("上场：{0}", last.DisplayTitle));
            if (!string.IsNullOrWhiteSpace(last.Preview))
                parts.Add(last.Preview!.Length > 100 ? last.Preview[..100] + "…" : last.Preview);
        }
        ProjectNote[] notes = [];
        try { notes = new ProjectMemory(Paths.Roaming).Read(pendingReadyGroupId); }
        catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException) { }
        var injected = Math.Min(notes.Length, ProjectContext.Limit);
        if (injected > 0)
            parts.Add(L.F("已加载 {0} 条项目记忆背景", injected));
        if (parts.Count == 0)
        {
            ReadyBriefCard.Visibility = Visibility.Collapsed;
            ReadyBriefText.Text = "";
            return;
        }
        ReadyBriefText.Text = string.Join("\n", parts);
        ReadyBriefCard.Visibility = Visibility.Visible;
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (model.IsListening) return;
        var chosenGroup = pendingReadyGroupId;
        var groupStillExists = !string.IsNullOrEmpty(chosenGroup)
            && model.Store.Groups.Any(g => g.Id == chosenGroup);
        if (groupStillExists)
        {
            try
            {
                var bgNotes = new ProjectMemory(Paths.Roaming).Read(chosenGroup!).Take(ProjectContext.Limit).ToArray();
                model.SetPendingCoachBackground(bgNotes);
            }
            catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException)
            {
                model.SetPendingCoachBackground(null);
            }
        }
        else
        {
            model.SetPendingCoachBackground(null);
        }
        await ((App)Application.Current).ToggleListening();
        if (model.IsListening && model.LiveSessionId is { } liveId && groupStillExists && model.Store.Groups.Any(g => g.Id == chosenGroup))
        {
            model.Store.MoveToGroup(liveId, chosenGroup);
        }
        else if (!model.IsListening)
        {
            model.SetPendingCoachBackground(null);
        }
    }

    public void ShowMeeting()
    {
        ReadyPanel.Visibility = Visibility.Collapsed;
        StartBtn.Visibility = Visibility.Collapsed;
        LivePanes.Visibility = Visibility.Visible;
        // Resuming a stopped session reuses its ID, but still starts a new live view.
        bool newRun = !clock.IsEnabled || model.LiveSessionId != sessionId;
        if (newRun)
        {
            // Collapsible AI Coach Drawer starts collapsed by default to preserve full transcript/notes reading width.
            coachDrawerOpen = false;
            lastNotesKey = null;
            NotesScroll.ScrollToTop();
            FollowLatest.Visibility = Visibility.Collapsed;
            sessionId = model.LiveSessionId;
            startedAt = model.Store.Get(sessionId ?? "")?.StartedAt.ToLocalTime() ?? DateTime.Now;
            Editor.Content = null;
            Editor.Visibility = Visibility.Collapsed;
            SpeakInputBox.Clear();
            lines.Clear();
            LivePanel.Visibility = Visibility.Collapsed;
            EndBanner.Visibility = Visibility.Collapsed;
            LiveSearchBar.Visibility = Visibility.Collapsed;
            LiveSearchBox.Clear();
            if (LiveStarFilterToggle != null) LiveStarFilterToggle.IsChecked = false;
            RememberCoach.IsChecked = false;
            CoachScroll.ScrollToTop();
            ResetLiveActivity(showBars: !model.IsPaused);
        }
        FocusHistory.ShowFor(model.Store, sessionId);
        FocusHistory.AllowReplay(false);
        RefreshCoach();
        SyncCoachDrawerVisibility();
        StopBtn.Visibility = Visibility.Visible;
        ModeBtn.Visibility = Visibility.Visible;
        RenderPauseState();
        clock.Start();
        ApplyOpacity();
        RenderNotes();
        RenderSpeak();
        OnLine("");
        if (newRun) TryGetLinesScroll()?.ScrollToEnd();
        ApplyCapturable();
    }

    /// Developer snapshot: show a stored meeting's lines and notes as the live panel would.
    public void Preview(string id)
    {
        sessionId = id;
        lastNotesKey = null;
        FocusHistory.ShowFor(model.Store, id);
        if (model.Store.Snapshot(id) is { } s)
        {
            LineVM.Sync(lines, s, model.Settings.TranslationOn, model.Meeting is { } m ? m.Shown : null, model.SpeakerDisplayFor(s));
            SpeechTimeline.Show(s, lines);
        }
        RefreshScratchpadDot();
        EmptyHint.Visibility = lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        model.Notes.Show(id);
        RenderNotes();
        ClockText.Text = "12:34";
        ModeBtn.Visibility = Visibility.Visible;
    }

    /// Developer snapshot: the 对方看不到 mark, as when hidden from captures.
    public void PreviewShared()
    {
        Shared.Visibility = Visibility.Visible;
        UpdateLayout();
        FitHeader();
    }

    public void OnStopped()
    {
        clock.Stop();
        LiveDot.Visibility = Visibility.Collapsed;
        ResetLiveActivity(showBars: false);
        UiText.Set(StateText, "Text", () => model.Ai.HasKey ? L.T("已结束 · 正在整理纪要") : L.T("已结束"));
        StateText.Foreground = Theme.NightMuted;
        OnAirPill.Background = Theme.NightRaised;
        PauseBtn.Visibility = Visibility.Collapsed;
        StopBtn.Visibility = Visibility.Collapsed;
        ModeBtn.Visibility = Visibility.Collapsed;
        StartBtn.Visibility = Visibility.Visible;
        LivePanel.Visibility = Visibility.Collapsed;
        EndBanner.Visibility = Visibility.Collapsed;
        FollowLatest.Visibility = Visibility.Collapsed;
        if (sessionId != null)
            FocusHistory.AllowReplay(AudioArchive.FindAudioFile(model.Store.SessionFolder(sessionId)) != null);
        // Keep the latest saved point in sight even after the live coach is cleared.
        if (FocusHistory.IsVisible && !FocusHistory.Details.IsExpanded) NotesScroll.ScrollToTop();
        coachDrawerOpen = false;
        SyncCoachDrawerVisibility();
    }

    private void Tick()
    {
        var elapsed = model.Meeting?.IsListening == true
            ? model.Meeting.ElapsedSeconds
            : (DateTime.Now - startedAt).TotalSeconds;
        ClockText.Text = TranscriptExport.Clock(elapsed);
        if (pending != null)
        {
            var left = Math.Max(0, (int)(pending.Deadline - DateTime.Now).TotalSeconds);
            var why = pending.Reason is MeetingEndWatch.Reason.AppLeft a ? L.F("看起来 {0} 的会议已经结束", a.Name) : L.T("已经有一阵没人说话了");
            UiText.Set(EndText, "Text", () => L.F("{0}，{1} 秒后自动结束本场记录。", why, left));
        }
    }

    public void ShowEndPending(MeetingEndWatch.Pending? p)
    {
        pending = p;
        EndBanner.Visibility = p == null ? Visibility.Collapsed : Visibility.Visible;
        Tick();
    }

    /// A click on a speaker's name: reassign this line's speaker or rename them for the whole meeting.
    private void Who_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm } chip || sessionId is not { } id) return;
        e.Handled = true;
        LineSpeakerMenu.Open(chip, host, model, id, vm, () =>
        {
            if (model.Store.Snapshot(id) is { } s)
                LineVM.Sync(lines, s, model.Settings.TranslationOn, model.Meeting is { } m ? m.Shown : null, model.SpeakerDisplayFor(s));
            RefreshScratchpadDot();
        });
    }

    private void Star_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm } || sessionId is not { } id) return;
        e.Handled = true;
        vm.Starred = model.Store.ToggleLineStar(id, vm.Id);
    }

    private async void Snip_Click(object sender, RoutedEventArgs e)
    {
        if (sessionId is not { } id || model.Store.Snapshot(id) is not { } s) return;
        var wasVisible = host.IsVisible;
        byte[]? png;
        try
        {
            if (wasVisible) host.Hide();
            await Task.Delay(120);
            png = ScreenSnipWindow.Capture();
        }
        finally
        {
            if (wasVisible && !host.IsVisible && new System.Windows.Interop.WindowInteropHelper(host).Handle != IntPtr.Zero)
            {
                host.Show();
                Native.PresentMeeting(host);
            }
        }
        if (png == null) return;
        var elapsed = model.Meeting?.ElapsedSeconds ?? 0;
        model.AttachSnapshot(id, elapsed, png);
    }

    private void Scratchpad_Click(object sender, RoutedEventArgs e)
    {
        if (sessionId is not { } id || model.Store.Snapshot(id) is not { } s) return;
        Editor.Visibility = Visibility.Visible;
        Editor.Content = new ScratchpadEditor(s, text =>
        {
            model.Store.SetUserNotes(id, text);
            RefreshScratchpadDot();
        }, () =>
        {
            Editor.Content = null;
            Editor.Visibility = Visibility.Collapsed;
        });
    }

    private void RefreshScratchpadDot()
    {
        var hasNotes = sessionId != null && !string.IsNullOrWhiteSpace(model.Store.Snapshot(sessionId)?.UserNotes);
        ScratchpadDot.Visibility = hasNotes ? Visibility.Visible : Visibility.Collapsed;
    }

    private string? OpenHighlight(string id, CoachEntry entry, bool replay)
    {
        LineVM.Locate(lines, null);
        if (id != sessionId || model.Store.Snapshot(id, freezeLines: true) is not { } session ||
            entry.Resolve(session) is not { } target)
            return "原话已删除或无法唯一定位。";
        if (replay && !model.IsListening) return host.ReplayStoppedHighlight(id, entry);
        if (!LocateTurn(id, target.Id, target.T)) return "原话已删除或无法唯一定位。";
        return entry.MatchesQuote(target.Src) ? null : "逐字稿已修改，重点保留当时的原话。";
    }

    private bool LocateTurn(string id, string lineId, double seconds)
    {
        var targetVm = lines.FirstOrDefault(l => l.Id == lineId && l.T == seconds);
        if (id != sessionId || targetVm == null) return false;
        LineVM.Locate(lines, lineId);
        var viewIndex = LinesList.Items.IndexOf(targetVm);
        if (viewIndex < 0 && (LiveStarFilterToggle?.IsChecked == true || !string.IsNullOrWhiteSpace(LiveSearchBox?.Text)))
        {
            if (LiveStarFilterToggle != null) LiveStarFilterToggle.IsChecked = false;
            LiveSearchBar.Visibility = Visibility.Collapsed;
            LiveSearchBox.Clear();
            linesView.Refresh();
            viewIndex = LinesList.Items.IndexOf(targetVm);
        }
        if (viewIndex < 0) return false;
        FollowLatest.Visibility = model.IsListening ? Visibility.Visible : Visibility.Collapsed;
        var scroll = TryGetLinesScroll();
        if (scroll == null) return true;
        if (FindChild<VirtualizingStackPanel>(LinesList) is { } panel)
            panel.BringIndexIntoViewPublic(viewIndex);
        scroll.UpdateLayout();
        if (LinesList.ItemContainerGenerator.ContainerFromIndex(viewIndex) is FrameworkElement row)
            row.BringIntoView(new Rect(0, 0, row.ActualWidth, Math.Min(row.ActualHeight, scroll.ViewportHeight)));
        return true;
    }

    private static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindChild<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private void FollowLatest_Click(object sender, RoutedEventArgs e)
    {
        LineVM.Locate(lines, null);
        FollowLatest.Visibility = Visibility.Collapsed;
        TryGetLinesScroll()?.ScrollToEnd();
    }

    private void OnLine(string id)
    {
        if (sessionId == null) return;
        if (!IsVisible)
        {
            linesDirty = true;
            return;
        }
        linesDirty = false;
        if (!model.IsListening) FocusHistory.AllowReplay(AudioArchive.FindAudioFile(model.Store.SessionFolder(sessionId)) != null);
        var scroll = TryGetLinesScroll();
        var atBottom = FollowLatest.Visibility != Visibility.Visible && (scroll == null || scroll.VerticalOffset >= scroll.ScrollableHeight - 30);
        if (model.Store.Snapshot(sessionId) is { } s)
        {
            LineVM.Sync(lines, s, model.Settings.TranslationOn, model.Meeting is { } m ? m.Shown : null, model.SpeakerDisplayFor(s));
            SpeechTimeline.Show(s, lines);
        }
        var hasFilter = LiveStarFilterToggle?.IsChecked == true || !string.IsNullOrWhiteSpace(LiveSearchBox?.Text);
        if (hasFilter) linesView.Refresh();
        EmptyHint.Visibility = linesView.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        if (atBottom) scroll?.ScrollToEnd();
    }

    private void OnSubtitle(MeetingController.Subtitle s)
    {
        if (!IsVisible) return;
        // Only the line being said shows here; finished lines are in the list.
        if (s.Live)
        {
            var scroll = TryGetLinesScroll();
            var atBottom = FollowLatest.Visibility != Visibility.Visible && (scroll == null || scroll.VerticalOffset >= scroll.ScrollableHeight - 30);
            var wasHidden = LivePanel.Visibility != Visibility.Visible;
            LivePanel.Visibility = Visibility.Visible;
            if (wasHidden)
                LivePanel.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0.55, 1.0, TimeSpan.FromMilliseconds(180)));
            SetLiveCursor(true);
            EmptyHint.Visibility = Visibility.Collapsed;
            LiveSrc.Text = s.Partial;
            LiveDst.Text = model.Settings.TranslationOn ? s.PartialTranslation : "";
            LiveDst.Visibility = LiveDst.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            UiText.Set(LiveWho, "Text", () => L.T("正在说…"));
            if (atBottom) scroll?.ScrollToEnd();
        }
        else
        {
            SetLiveCursor(false);
            LivePanel.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderNotes()
    {
        if (!IsVisible)
        {
            notesDirty = true;
            return;
        }
        notesDirty = false;
        var n = model.Notes;
        var shownId = n.ShownId;
        var notesRev = shownId is { } rid ? model.Store.GetNotesRevision(rid) : 0L;
        var editVer = shownId is { } eid ? model.Store.GetEditVersion(eid) : 0L;
        // Check revision key BEFORE taking a full Snapshot or computing SpeakerLabels.Names.
        var key = string.Join("|",
            shownId ?? "",
            notesRev,
            editVer,
            n.Notes.IsEmpty ? "0" : "1",
            n.Notes.UpdatedAt?.Ticks ?? 0,
            n.Notes.Covered,
            n.Notes.Final ? "1" : "0",
            (int)n.Status,
            model.Ai.HasKey ? "1" : "0",
            model.Settings.LiveNotes ? "1" : "0",
            L.Language,
            Theme.IsDark ? "1" : "0",
            (int)model.Settings.SpeakerDisplay,
            model.Settings.DefaultTemplateId,
            ReadingScale.Instance.BodyFontSize);
        if (key == lastNotesKey && NotesHost.Content != null) return;
        lastNotesKey = key;

        SetShimmerState(NotesShimmer, n.Notes.IsEmpty && n.Status == NotesEngine.State.Updating);
        var session = shownId is { } sid ? model.Store.Snapshot(sid) : null;
        var displayMode = model.SpeakerDisplayFor(session);
        var template = model.TemplateFor(session);
        var names = session != null ? SpeakerLabels.Names(session) : null;

        NotesHost.Content = n.Notes.IsEmpty
            ? new System.Windows.Controls.TextBlock
            {
                FontSize = 13, Foreground = Theme.NightMuted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0),
                Text = !model.Ai.HasKey ? L.T("在「设置 › AI 服务」里接入一个大模型，开会时就会自动整理纪要。")
                    : model.Settings.LiveNotes ? L.T("聊上几句后，AI 会在这里整理纪要，之后大约每 45 秒刷新一次。")
                    : L.T("开会时不实时整理纪要，会议结束后会整理一次（可以在「设置 › AI 服务」里打开）。"),
            }
            : NotesRenderer.Build(n.Notes, session?.StartedAt ?? DateTime.Now,
                fontSize: ReadingScale.Instance.BodyFontSize,
                names: names,
                localizeHeadings: template.BuiltIn,
                displayMode: displayMode);
        UiText.Set(NotesState, "Text", () => n.Status switch
        {
            NotesEngine.State.Updating => L.T("纪要整理中…"),
            NotesEngine.State.RateLimited => L.T("请求太多，稍后再试"),
            NotesEngine.State.InvalidKey => L.T("AI 服务的 key 不可用"),
            NotesEngine.State.Failed => L.T("纪要这次没刷新"),
            _ => "",
        });
    }

    // Whether the virtual cable is there, as last read off the UI thread: reading it asks Windows about
    // every audio device, and this redraws on every state change of the meeting.
    private bool? cable;
    private DateTime cableRead;

    private void CheckCable()
    {
        if (DateTime.Now - cableRead < TimeSpan.FromSeconds(15)) return;
        cableRead = DateTime.Now;
        _ = Task.Run(() => VirtualCable.Installed).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && cable != t.Result) Dispatcher.BeginInvoke(() => { cable = t.Result; RenderSpeak(); });
        });
    }

    private void RenderSpeak()
    {
        var on = model.Settings.SpeakEnabled;
        SpeakSection.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (!on) return;
        var key = model.Settings.SpeakKey == SpeakKey.RightAlt ? L.T("右 Alt") : L.T("右 Ctrl");
        var state = model.Speak?.Status ?? SpeakEngine.State.Idle;
        CheckCable();
        SpeakDot.Fill = state == SpeakEngine.State.Idle ? Theme.NightMuted : Theme.Primary;
        UiText.Set(SpeakText, "Text", () => state switch
        {
            SpeakEngine.State.Recording => L.T("录音中 · 松开按键后翻译"),
            SpeakEngine.State.Working => L.T("正在翻译…"),
            SpeakEngine.State.Speaking => L.T("正在播报给对方"),
            _ => cable == false ? L.T("同声传译：需要先安装虚拟麦克风（设置 › 同声传译）")
                : L.F("同声传译：按住 {0} 说，松开后译成{1}播报", key, L.T(Languages.ChineseName(model.Speak?.Target() ?? "en"))),
        });
        SpeakInputBar.Visibility = cable == false ? Visibility.Collapsed : Visibility.Visible;
        var idle = state == SpeakEngine.State.Idle;
        SpeakSendBtn.IsEnabled = idle;
        SpeakInputBox.IsEnabled = idle;
        SpeakInputBox.Opacity = idle ? 1.0 : 0.6;
    }

    private void SpeakInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.IsRepeat) return;
        e.Handled = true;
        SpeakSend_Click(sender, e);
    }

    private void SpeakSend_Click(object sender, RoutedEventArgs e)
    {
        var text = SpeakInputBox.Text.Trim();
        if (text.Length > 0 && model.Speak?.SpeakText(text) == true) SpeakInputBox.Clear();
        else if (text.Length == 0) SpeakInputBox.Focus();
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (!model.IsListening) return;
        if (!MainWindow.ConfirmStopMeeting(host, model)) return;
        await ((App)Application.Current).ToggleListening();
    }

    private async void ForceStop_Click(object sender, RoutedEventArgs e)
    {
        if (model.IsListening) await ((App)Application.Current).ToggleListening();
    }

    private void Hide_Click(object sender, RoutedEventArgs e)
    {
        host.ShowLibrary();
    }

    private void KeepGoing_Click(object sender, RoutedEventArgs e)
    {
        model.KeepGoing();
        ShowEndPending(null);
    }
}

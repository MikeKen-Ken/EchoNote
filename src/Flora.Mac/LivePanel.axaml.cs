using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Flora.Localization;
using Flora.Speak;
using Flora.Speech;

namespace Flora.Mac;

/// 实时面板 (the Windows app's NotesWindow): the transcript as it is said and the notes the AI keeps.
/// A panel that never takes focus from the meeting app and stays out of screen captures unless the
/// user lets it show (then it wears a badge).
public partial class LivePanel : FloatingWindow
{
    private readonly ObservableCollection<LineVM> lines = [];
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer rmsPollTimer = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private readonly DispatcherTimer pulseTimer = new() { Interval = TimeSpan.FromMilliseconds(550) };
    private double pcLevel, micLevel;
    private bool pulsePhase;
    private string? sessionId;
    private DateTime startedAt;
    private MeetingEndWatch.Pending? pending;
    private bool placed;
    private bool syncingOpacity = true;
    private bool isClosed;
    private string? lastNotesKey;
    private bool? cachedVirtualMicInstalled;
    private bool virtualMicCheckInFlight;
    private long lastVirtualMicCheckTicks;
    private ScrollViewer? linesViewer;

    /// For the XAML previewer only.
    public LivePanel() : this(null!) { }

    public LivePanel(MacAppModel model) : base(model)
    {
        InitializeComponent();
        if (model == null) return;
        CanResize = true;
        LinesList.ItemsSource = lines;
        ModeIcon.Content = Glyphs.Icon(Glyphs.Subtitles);
        OpacityBtn.Content = Glyphs.Icon(Glyphs.Opacity, 13);
        ReadyMic.Content = Glyphs.Icon(Glyphs.Mic, 24, 1.5);
        ScratchpadIcon.Content = Glyphs.Icon(Glyphs.Pencil, 13);
        SnipIcon.Content = Glyphs.Icon(Glyphs.Snip, 13);
        // Not only the header: the margins, the tabs row and the strip at the bottom move the panel too.
        DragByBlank(Root);
        // The three dots in the corner (Grip) resize it.
        ResizeFromCorner(Root);
        Header.SizeChanged += (_, _) => FitHeader();
        HeaderRight.SizeChanged += (_, _) => FitHeader();
        QuickOpacitySlider.ValueChanged += (_, _) => QuickOpacityChanged();
        OpacityBtn.Click += (_, _) =>
        {
            ApplyOpacity();
            ApplyTextSizeValue();
        };
        // At the current size from the start: a slider first shown at 0 is pulled up to its minimum,
        // and that change would be taken for the user's.
        ApplyTextSizeValue();
        QuickTextSizeSlider.ValueChanged += (_, _) => QuickTextSizeChanged();
        L.Changed += LanguageChanged;
        Palette.ThemeChanged += OnThemeChanged;
        model.LineChanged += OnLine;
        model.Store.Changed += OnStoreChanged;
        model.Subtitle += OnSubtitle;
        model.NotesChanged += RenderNotes;
        model.StateChanged += OnModelStateChanged;
        model.SpeakChanged += RenderSpeak;
        ReadingScale.Instance.PropertyChanged += OnReadingScaleChanged;
        Closed += (_, _) =>
        {
            isClosed = true;
            clock.Stop();
            rmsPollTimer.Stop();
            pulseTimer.Stop();
            L.Changed -= LanguageChanged;
            Palette.ThemeChanged -= OnThemeChanged;
            ReadingScale.Instance.PropertyChanged -= OnReadingScaleChanged;
            model.LineChanged -= OnLine;
            model.Store.Changed -= OnStoreChanged;
            model.Subtitle -= OnSubtitle;
            model.NotesChanged -= RenderNotes;
            model.StateChanged -= OnModelStateChanged;
            model.SpeakChanged -= RenderSpeak;
            UnwireCoach();
        };
        // The panel never takes the keyboard, except while the user types something to say.
        SpeakInput.GotFocus += (_, _) => AllowKey(true);
        SpeakInput.LostFocus += (_, _) => AllowKey(false);
        SpeakInput.AddHandler(PointerPressedEvent, (_, _) => AllowKey(true), RoutingStrategies.Tunnel);
        SpeakInput.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None) { e.Handled = true; SendSpeak(); }
            else if (e.Key == Key.Escape) { e.Handled = true; AllowKey(false); }
        };
        clock.Tick += (_, _) => Tick();
        rmsPollTimer.Tick += (_, _) => PollAudioLevels();
        pulseTimer.Tick += (_, _) =>
        {
            pulsePhase = !pulsePhase;
            if (LiveBox.IsVisible) LiveCursor.Opacity = pulsePhase ? 1.0 : 0.25;
            if (NotesShimmer.IsVisible) NotesShimmer.Opacity = pulsePhase ? 0.85 : 0.35;
        };
        OnLine("");
        RenderMic();
        RenderPauseState();
        RenderSpeak();
        ApplyOpacityValue();
        WireCoachAndShortcuts();
        RenderCoach(Model.CoachView);
    }

    private void OnStoreChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (!isClosed) OnLine("");
    });

    private void OnModelStateChanged()
    {
        if (isClosed) return;
        OnLine("");
        RenderMic();
        RenderPauseState();
        RenderNotes();
        RenderSpeak();
        ApplyCapturable();
    }

    /// 同声传译's strip: shown while it is on; what the key does now, and the typed-text line.
    private void RenderSpeak()
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(RenderSpeak); return; }
        if (isClosed) return;
        var on = Model.Settings.SpeakEnabled;
        SpeakSection.IsVisible = on;
        if (!on) return;
        var key = Model.Settings.SpeakKey == SpeakKey.RightCommand ? L.T("右 Command") : L.T("右 Option");
        var state = Model.Speak?.Status ?? SpeakEngine.State.Idle;
        var shouldProbe = cachedVirtualMicInstalled == null
            || (!cachedVirtualMicInstalled.Value && Environment.TickCount64 - lastVirtualMicCheckTicks >= 5000);
        if (shouldProbe && !virtualMicCheckInFlight)
        {
            virtualMicCheckInFlight = true;
            lastVirtualMicCheckTicks = Environment.TickCount64;
            _ = Task.Run(() =>
            {
                bool installed;
                try { installed = MacVirtualMic.Installed; }
                catch { installed = false; }
                Dispatcher.UIThread.Post(() =>
                {
                    virtualMicCheckInFlight = false;
                    if (isClosed) return;
                    var changed = cachedVirtualMicInstalled != installed;
                    cachedVirtualMicInstalled = installed;
                    Model.VirtualMicSeen(installed);
                    if (changed) RenderSpeak();
                });
            });
        }

        var mic = cachedVirtualMicInstalled ?? false;
        SpeakDot.Fill = state == SpeakEngine.State.Idle ? Palette.NightMuted : Palette.Primary;
        SpeakText.Text = state switch
        {
            SpeakEngine.State.Recording => L.T("录音中 · 松开按键后翻译"),
            SpeakEngine.State.Working => L.T("正在翻译…"),
            SpeakEngine.State.Speaking => L.T("正在播报给对方"),
            _ when cachedVirtualMicInstalled == null => L.T("虚拟麦克风") + "…",
            _ when !mic && MacVirtualMic.NeedsReload => L.F("同声传译：BlackHole 还没生效，在「终端」里运行 {0} 或重启电脑", MacVirtualMic.Reload),
            _ when !mic => L.T("同声传译：需要先安装虚拟麦克风（设置 › 同声传译）"),
            _ when Model.SpeakKeyBlocked => L.T("同声传译：按键需要「输入监控」权限（设置 › 同声传译）；也可以在下面打字转译"),
            _ => L.F("同声传译：按住 {0} 说，松开后译成{1}播报", key, L.T(Languages.ChineseName(Model.Speak?.Target() ?? "en"))),
        };
        SpeakInputBar.IsVisible = mic;
        var idle = state == SpeakEngine.State.Idle;
        SpeakSendBtn.IsEnabled = idle;
        SpeakInput.IsEnabled = idle;
    }

    private void SpeakSend_Click(object? sender, RoutedEventArgs e) => SendSpeak();

    private void SendSpeak()
    {
        var text = (SpeakInput.Text ?? "").Trim();
        if (text.Length == 0)
        {
            AllowKey(true);
            SpeakInput.Focus();
            return;
        }
        if (Model.Speak?.SpeakText(text) != true) return;
        SpeakInput.Text = "";
        AllowKey(false);
    }

    private void OnReadingScaleChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (!isClosed) RenderNotes();
    });

    private void OnThemeChanged() => Dispatcher.UIThread.Post(() =>
    {
        RenderMic();
        RenderPauseState();
        RenderNotes();
        RenderSpeak();
    });

    private void LanguageChanged()
    {
        OnLine("");
        RenderNotes();
        RenderSpeak();
    }

    /// A click on a speaker's name: reassign this line's speaker or rename them for the whole meeting.
    private void Who_Click(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left || sender is not Control { DataContext: LineVM vm } chip || sessionId is not { } id) return;
        e.Handled = true;
        LineSpeakerMenu.Open(chip, this, Model, id, vm, () =>
        {
            if (Model.Store.Snapshot(id) is { } s)
                LineVM.Sync(lines, s, Model.Settings.TranslationOn, Model.Meeting is { } m ? m.Shown : null, Model.SpeakerDisplayFor(s));
            RefreshScratchpadDot();
        });
    }

    /// The microphone button: a mic, or a crossed-out one in red while it is closed.
    private void RenderMic()
    {
        var on = Model.Settings.ListenMic;
        MicBtn.Content = Glyphs.Icon(on ? Glyphs.Mic : Glyphs.MicOff);
        MicBtn.Foreground = on ? Palette.NightMuted : Palette.MicOff;
        UiText.Set(MicBtn, ToolTip.TipProperty, () => on
            ? L.T("麦克风开着：点一下闭麦，只听电脑里的声音")
            : L.T("麦克风已关闭：点一下开启，同时收听你和会议室里的声音"));
        if (ReadyPanel.IsVisible) RenderFrom();
    }

    private void Mic_Click(object? sender, RoutedEventArgs e) => Model.SetMic(!Model.Settings.ListenMic);

    private void Pause_Click(object? sender, RoutedEventArgs e) => Model.TogglePaused();

    private void RenderPauseState()
    {
        if (!Model.IsListening) return;
        var paused = Model.IsPaused;
        LiveDot.IsVisible = true;
        LiveDot.Fill = paused ? Palette.PauseDot : Palette.LiveDot;
        UiText.Set(StateText, TextBlock.TextProperty, () => paused ? L.T("已暂停") : L.T("收听中"));
        StateText.Foreground = paused ? Palette.PauseText : Palette.NightText;
        OnAirPill.Background = paused ? Palette.PauseFill : Palette.NightPill;
        PauseBtn.IsVisible = true;
        UiText.Set(PauseBtn, ContentProperty, () => paused ? L.T("继续") : L.T("暂停"));
        UiText.Set(PauseBtn, ToolTip.TipProperty, () => paused ? L.T("继续收听本场会议") : L.T("暂停收听（不结束本场会议）"));
        PauseBtn.Foreground = paused ? Palette.PauseText : Palette.NightText;
        if (paused) LiveBox.IsVisible = false;
        if (paused) { rmsPollTimer.Stop(); pcLevel = micLevel = 0; LiveActivityBars.IsVisible = false; }
        else { LiveActivityBars.IsVisible = true; if (!rmsPollTimer.IsEnabled) rmsPollTimer.Start(); UpdateRmsMeterBars(); }
        Tick();
        FitHeader();
    }

    private void PollAudioLevels()
    {
        if (!Model.IsListening || Model.IsPaused || isClosed) { rmsPollTimer.Stop(); return; }
        var levels = Model.Meeting?.CurrentAudioLevels ?? Flora.Audio.AudioLevels.Zero;
        var fresh = levels.TimestampTicks > 0 && Environment.TickCount64 - levels.TimestampTicks <= 350;
        pcLevel = Flora.Audio.AudioLevels.StepDamped(pcLevel, levels.PcRms, active: fresh);
        micLevel = Flora.Audio.AudioLevels.StepDamped(micLevel, levels.MicRms, active: fresh && Model.Settings.ListenMic);
        UpdateRmsMeterBars();
    }

    private void UpdateRmsMeterBars()
    {
        var active = Model.IsListening && !Model.IsPaused;
        var micOn = Model.Settings.ListenMic;
        PcLevelBar.Height = 2.0 + pcLevel * 9.0;
        MicLevelBar.Height = micOn ? 2.0 + micLevel * 9.0 : 2.0;
        PcLevelBar.Background = pcLevel > 0.03 ? Palette.Primary : Palette.NightMuted;
        PcLevelBar.Opacity = pcLevel > 0.03 ? 1.0 : 0.45;
        MicLevelBar.Background = !micOn ? Palette.MicOff : micLevel > 0.03 ? Palette.OnAir : Palette.NightMuted;
        MicLevelBar.Opacity = !micOn ? 0.8 : micLevel > 0.03 ? 1.0 : 0.45;
        LiveDot.Opacity = active && (pcLevel > 0.03 || micLevel > 0.03) ? 1.0 : 0.72;
    }

    private void Mode_Click(object? sender, RoutedEventArgs e) => App.Instance.SetDisplay(DisplayMode.Subtitles);

    public override void ApplyCapturable()
    {
        base.ApplyCapturable();
        var hidden = Model.Settings.HideFromCaptures;
        Shared.IsVisible = true;
        if (hidden)
        {
            Shared.Background = Palette.NightPill;
            Shared.BorderBrush = Palette.NightBorder;
            SharedText.Text = L.T("对方看不到");
            SharedText.Foreground = Palette.NightText;
            ToolTip.SetTip(Shared, L.T("截图、录屏和屏幕共享里看不到这个窗口（设置 › 字幕里可以改）"));
        }
        else
        {
            Shared.Background = Palette.WarnBg;
            Shared.BorderBrush = Palette.WarnBorder;
            SharedText.Text = L.T("共享中可见");
            SharedText.Foreground = Palette.WarnText;
            ToolTip.SetTip(Shared, L.T("共享中可见"));
        }
        FitHeader();
    }

    public new void ApplyOpacity()
    {
        base.ApplyOpacity();
        ApplyOpacityValue();
    }

    private void ApplyOpacityValue()
    {
        var pct = Math.Round(AppSettings.ClampOpacity(Model.Settings.OverlayOpacity) * 100);
        syncingOpacity = true;
        QuickOpacitySlider.Value = pct;
        QuickOpacityValue.Text = $"{pct:0}%";
        syncingOpacity = false;
    }

    private bool syncingTextSize;

    private void ApplyTextSizeValue()
    {
        var pct = Math.Round(AppSettings.ClampReadingScale(Model.Settings.ReadingScale) * 100);
        syncingTextSize = true;
        QuickTextSizeSlider.Value = pct;
        QuickTextSizeValue.Text = $"{pct:0}%";
        syncingTextSize = false;
    }

    private void QuickTextSizeChanged()
    {
        QuickTextSizeValue.Text = $"{QuickTextSizeSlider.Value:0}%";
        if (syncingTextSize || Model == null) return;
        Model.SetReadingScale(QuickTextSizeSlider.Value / 100.0);
    }

    private void QuickOpacityChanged()
    {
        QuickOpacityValue.Text = $"{QuickOpacitySlider.Value:0}%";
        if (syncingOpacity) return;
        Model.Settings.OverlayOpacity = AppSettings.ClampOpacity(QuickOpacitySlider.Value / 100.0);
        Model.SaveSettings();
        App.Instance.ApplyOverlayOpacity();
    }

    /// Hide the whole capsule on narrow widths so no empty grey pill remains beside the buttons.
    private void FitHeader()
    {
        if (Header.Bounds.Width <= 0) return;
        Shared.IsVisible = true;
        SharedText.IsVisible = true;
        HeaderLeft.Measure(Size.Infinity);
        var room = Header.Bounds.Width - HeaderRight.Bounds.Width - HeaderRight.Margin.Left;
        if (HeaderLeft.DesiredSize.Width > room) Shared.IsVisible = false;
    }

    /// Top right of the work area, fully on screen (shorter than the screen when it must be).
    private void PlaceTopRight()
    {
        var area = WorkArea;
        var scale = Scale;
        Height = Math.Min(Height, area.Height / scale - 48);
        Position = new PixelPoint(area.Right - (int)((Width + 24) * scale), area.Y + (int)(24 * scale));
    }

    /// Opened from the menu bar with no meeting going: the panel waits, and nothing records until
    /// 开始会议.
    public void ShowReady(bool show = true)
    {
        RenderFrom();
        FillReadyGroups();
        ReadyPanel.IsVisible = true;
        LiveCloseoutHost.Content = null;
        // Nothing behind the button: not the last meeting's transcript, not its notes.
        LinesPane.IsVisible = false;
        NotesScroll.IsVisible = false;
        LiveDot.IsVisible = false;
        rmsPollTimer.Stop();
        LiveActivityBars.IsVisible = false;
        UiText.Set(StateText, TextBlock.TextProperty, () => L.T("未开始"));
        StateText.Foreground = Palette.NightMuted;
        OnAirPill.Background = Palette.NightRaised;
        ClockText.Text = DateTime.Now.ToString("HH:mm");
        clock.Stop();
        PauseBtn.IsVisible = false;
        StopBtn.IsVisible = false;
        ScratchpadBtn.IsVisible = SnipBtn.IsVisible = false;
        StartBtn.IsVisible = false;
        ModeBtn.IsVisible = false;
        EndBanner.IsVisible = false;
        RefreshRadarUi();
        SyncCoachDrawerVisibility();
        ApplyCapturable();
        if (!show) return;
        Place();
        ShowNoFocusWindow();
    }

    private void Place()
    {
        if (placed) return;
        placed = true;
        PlaceTopRight();
    }

    private void RenderFrom()
    {
        ReadyText.Text = Model.Settings.ListenMic
            ? L.T("点「开始会议」后，拾声同时收听电脑里的声音和你的麦克风，实时出字幕、整理纪要。")
            : L.T("点「开始会议」后，拾声开始收听电脑里的声音，实时出字幕、整理纪要。");
        if (Model.Settings.UseRemoteAsr)
        {
            var preset = RemoteAsrPresets.Find(Model.Settings.RemoteAsr.Provider);
            ReadyModelBadge.IsVisible = true;
            ReadyModelText.Text = L.F("当前模型：远程 · {0}", L.T(preset.NameKey));
        }
        else if (AsrModels.IsWhisper(Model.ActiveAsrModel))
        {
            ReadyModelBadge.IsVisible = true;
            ReadyModelText.Text = L.F("当前模型：{0}", L.T(AsrModels.InfoOf(Model.ActiveAsrModel).NameKey));
        }
        else
        {
            ReadyModelBadge.IsVisible = false;
        }
    }

    private async void Start_Click(object? sender, RoutedEventArgs e)
    {
        if (Model.IsListening) return;
        await StartMeetingWithPreMeetingSelectionAsync();
    }

    /// The meeting's view: a new meeting starts from an empty page.
    public void ShowLive()
    {
        ReadyPanel.IsVisible = false;
        StartBtn.IsVisible = false;
        LinesPane.IsVisible = TabNotes.IsChecked != true;
        NotesScroll.IsVisible = TabNotes.IsChecked == true;
        if (Model.LiveSessionId != sessionId)
        {
            sessionId = Model.LiveSessionId;
            startedAt = DateTime.Now;
            lines.Clear();
            LiveCloseoutHost.Content = null;
            LiveBox.IsVisible = false;
            EndBanner.IsVisible = false;
            TabLines.IsChecked = true;
            EmptyHint.IsVisible = true;
            OnLiveSessionTransitioned(sessionId);
        }
        StopBtn.IsVisible = true;
        ModeBtn.IsVisible = true;
        RefreshScratchpadDot();
        RenderPauseState();
        clock.Start();
        ApplyOpacity();
        RenderNotes();
        RenderCoach(Model.CoachView);
        RefreshRadarUi();
        Place();
        ShowNoFocusWindow();
    }

    private ScratchpadWindow? scratchpad;

    /// 随手记: a normal window that takes the keyboard (this panel never does).
    private async void Snip_Click(object? sender, RoutedEventArgs e)
    {
        if (sessionId is not { } id) return;
        var wasVisible = IsVisible;
        await Model.Snip(id, () => { if (wasVisible) Hide(); }, () => { if (wasVisible) ShowNoFocusWindow(); });
    }

    private void Scratchpad_Click(object? sender, RoutedEventArgs e)
    {
        if (sessionId is not { } id || Model.Store.Snapshot(id) is not { } s) return;
        if (scratchpad is { IsVisible: true })
        {
            scratchpad.ShowInFront(null);
            return;
        }
        scratchpad = new ScratchpadWindow(s, text =>
        {
            Model.Store.SetUserNotes(id, string.IsNullOrWhiteSpace(text) ? null : text);
            RefreshScratchpadDot();
        }, Model);
        scratchpad.Closed += (_, _) => scratchpad = null;
        scratchpad.ShowInFront(null);
    }

    private void RefreshScratchpadDot()
    {
        ScratchpadBtn.IsVisible = SnipBtn.IsVisible = sessionId != null;
        ScratchpadDot.IsVisible = sessionId != null && !string.IsNullOrWhiteSpace(Model.Store.Snapshot(sessionId)?.UserNotes);
    }

    /// Developer snapshot: a stored meeting's lines and notes as the live panel would show them.
    public void Preview(string id, bool notesTab)
    {
        sessionId = id;
        if (Model.Store.Snapshot(id) is { } s) LineVM.Sync(lines, s, Model.Settings.TranslationOn, null, Model.SpeakerDisplayFor(s));
        EmptyHint.IsVisible = lines.Count == 0;
        RefreshScratchpadDot();
        Model.Notes.Show(id);
        RenderNotes();
        TabNotes.IsChecked = notesTab;
        TabLines.IsChecked = !notesTab;
        LinesPane.IsVisible = !notesTab;
        NotesScroll.IsVisible = notesTab;
        ClockText.Text = "12:34";
        StopBtn.IsVisible = true;
        ModeBtn.IsVisible = true;
    }

    public void OnStopped()
    {
        clock.Stop();
        rmsPollTimer.Stop();
        pulseTimer.Stop();
        LiveDot.IsVisible = false;
        LiveActivityBars.IsVisible = false;
        UiText.Set(StateText, TextBlock.TextProperty, () => Model.Ai.HasKey ? L.T("已结束 · 正在整理纪要") : L.T("已结束"));
        StateText.Foreground = Palette.NightMuted;
        OnAirPill.Background = Palette.NightRaised;
        PauseBtn.IsVisible = false;
        StopBtn.IsVisible = false;
        ModeBtn.IsVisible = false;
        StartBtn.IsVisible = true;
        LiveBox.IsVisible = false;
        EndBanner.IsVisible = false;
        ResetPreMeetingStateOnStop();
        RefreshRadarUi();
        RefreshMacCloseoutCard(Model.LatestPostMeetingBundle);
        SyncCoachDrawerVisibility();
        // The notes are being rewritten over the whole meeting: show them.
        if (IsVisible && Model.Ai.HasKey) TabNotes.IsChecked = true;
    }

    private void Tick()
    {
        var elapsed = Model.Meeting?.IsListening == true ? Model.Meeting.ElapsedSeconds : (DateTime.Now - startedAt).TotalSeconds;
        ClockText.Text = TranscriptExport.Clock(elapsed);
        if (pending != null)
        {
            var left = Math.Max(0, (int)(pending.Deadline - DateTime.Now).TotalSeconds);
            var why = pending.Reason is MeetingEndWatch.Reason.AppLeft a ? L.F("看起来 {0} 的会议已经结束", a.Name) : L.T("已经有一阵没人说话了");
            UiText.Set(EndText, TextBlock.TextProperty, () => L.F("{0}，{1} 秒后自动结束本场记录。", why, left));
        }
    }

    public void ShowEndPending(MeetingEndWatch.Pending? p)
    {
        pending = p;
        EndBanner.IsVisible = p != null;
        Tick();
    }

    private void Star_Click(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is not Control { DataContext: LineVM vm } || sessionId is not { } id) return;
        e.Handled = true;
        vm.Starred = Model.Store.ToggleLineStar(id, vm.Id);
    }

    private ScrollViewer? GetLinesViewer()
    {
        linesViewer ??= LinesList.FindDescendantOfType<ScrollViewer>();
        return linesViewer;
    }

    private bool AtBottom => GetLinesViewer() is not { } sv || sv.Offset.Y >= sv.Extent.Height - sv.Viewport.Height - 30;

    private void ScrollLinesToEnd()
    {
        if (isClosed) return;
        if (lines.Count > 0) LinesList.ScrollIntoView(lines[^1]);
        else GetLinesViewer()?.ScrollToEnd();
    }

    private void OnLine(string id)
    {
        if (isClosed || sessionId == null) return;
        var atBottom = AtBottom;
        if (Model.Store.Snapshot(sessionId) is { } s)
            LineVM.Sync(lines, s, Model.Settings.TranslationOn, Model.Meeting is { } m ? m.Shown : null, Model.SpeakerDisplayFor(s));
        EmptyHint.IsVisible = lines.Count == 0 && !LiveBox.IsVisible;
        if (atBottom) Dispatcher.UIThread.Post(ScrollLinesToEnd, DispatcherPriority.Background);
    }

    private void OnSubtitle(MeetingController.Subtitle s)
    {
        if (isClosed || !IsVisible) return;
        // Only the line being said shows here; finished lines are in the list.
        if (s.Live)
        {
            var atBottom = AtBottom;
            if (!LiveBox.IsVisible) { LiveBox.Opacity = 0.55; LiveBox.IsVisible = true; LiveBox.Opacity = 1.0; }
            if (!pulseTimer.IsEnabled) pulseTimer.Start();
            EmptyHint.IsVisible = false;
            LiveSrc.Text = s.Partial;
            LiveDst.Text = Model.Settings.TranslationOn ? s.PartialTranslation : "";
            LiveDst.IsVisible = LiveDst.Text.Length > 0;
            if (atBottom) Dispatcher.UIThread.Post(ScrollLinesToEnd, DispatcherPriority.Background);
        }
        else
        {
            LiveBox.IsVisible = false;
            if (!NotesShimmer.IsVisible) pulseTimer.Stop();
        }
    }

    private void RenderNotes()
    {
        if (isClosed) return;
        var n = Model.Notes;
        var shownId = n.ShownId;
        var notesRevision = shownId != null ? Model.Store.GetNotesRevision(shownId) : 0L;
        var shownSession = shownId != null ? Model.Store.Snapshot(shownId) : null;
        var names = shownSession != null ? SpeakerLabels.Names(shownSession) : null;
        var template = Model.TemplateFor(shownSession);
        var displayMode = Model.SpeakerDisplayFor(shownSession);
        var namesKey = names is { Count: > 0 }
            ? string.Join(",", names.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}"))
            : "";
        var notesKey = string.Join("|",
            shownId ?? "",
            notesRevision,
            n.Status,
            n.Notes.IsEmpty,
            n.Notes.Covered,
            n.Notes.UpdatedAt?.Ticks ?? 0L,
            System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(n.Notes),
            L.Language,
            Palette.IsDark,
            template.Id,
            template.BuiltIn,
            displayMode,
            Model.Ai.HasKey,
            Model.Settings.LiveNotes,
            namesKey,
            ReadingScale.BodyFontSize);

        var showShimmer = n.Notes.IsEmpty && n.Status == NotesEngine.State.Updating;
        NotesShimmer.IsVisible = showShimmer;
        if (showShimmer && !pulseTimer.IsEnabled) pulseTimer.Start();
        else if (!showShimmer && !LiveBox.IsVisible) pulseTimer.Stop();

        if (notesKey != lastNotesKey || NotesHost.Content == null)
        {
            lastNotesKey = notesKey;
            NotesHost.Content = n.Notes.IsEmpty
                ? new TextBlock
                {
                    FontSize = 13, Foreground = Palette.NightMuted, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0),
                    Text = !Model.Ai.HasKey ? L.T("在「设置 › AI 服务」里接入一个大模型，开会时就会自动整理纪要。")
                        : Model.Settings.LiveNotes ? L.T("聊上几句后，AI 会在这里整理纪要，之后大约每 45 秒刷新一次。")
                        : L.T("开会时不实时整理纪要，会议结束后会整理一次（可以在「设置 › AI 服务」里打开）。"),
                }
                : NotesRenderer.Build(n.Notes, shownSession?.StartedAt ?? DateTime.Now,
                    fontSize: ReadingScale.BodyFontSize,
                    names: names,
                    localizeHeadings: template.BuiltIn,
                    displayMode: displayMode);
        }

        UiText.Set(NotesState, TextBlock.TextProperty, () => n.Status switch
        {
            NotesEngine.State.Updating => L.T("纪要整理中…"),
            NotesEngine.State.RateLimited => L.T("请求太多，稍后再试"),
            NotesEngine.State.InvalidKey => L.T("AI 服务的 key 不可用"),
            NotesEngine.State.Failed => L.T("纪要这次没刷新"),
            _ => "",
        });
    }

    private void Tab_Checked(object? sender, RoutedEventArgs e)
    {
        // Waiting for 开始会议: the tabs don't uncover the last meeting behind the button.
        if (LinesPane == null || ReadyPanel.IsVisible) return;
        var notes = TabNotes.IsChecked == true;
        LinesPane.IsVisible = !notes;
        NotesScroll.IsVisible = notes;
    }

    private async void Stop_Click(object? sender, RoutedEventArgs e)
    {
        var elapsed = Model.Meeting?.ElapsedSeconds ?? 0;
        if (PrivacyUxPolicies.ShouldConfirmStop(Model.IsListening, elapsed))
        {
            var confirmed = await Dialog.Confirm(
                this,
                L.T("结束当前会议？"),
                L.T("将停止录音并自动整理最终纪要。"),
                L.T("结束会议"),
                danger: true,
                defaultCancel: true);
            if (!confirmed) return;
        }
        await ForceStopAsync();
    }

    private void ForceStop_Click(object? sender, RoutedEventArgs e) => _ = ForceStopAsync();

    private async Task ForceStopAsync()
    {
        if (Model.IsListening) await App.Instance.ToggleListening();
    }

    private void Hide_Click(object? sender, RoutedEventArgs e)
    {
        Hide();
        if (Model.IsListening) App.Instance.PanelHidden();
    }

    private void KeepGoing_Click(object? sender, RoutedEventArgs e)
    {
        Model.KeepGoing();
        ShowEndPending(null);
    }
}

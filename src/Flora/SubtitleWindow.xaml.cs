using Flora.Localization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace Flora.App;

/// 悬浮字幕: the translation of what is being said, large, with the original under it and the
/// speaker above. Never takes focus; drag it anywhere. Clears after a quiet spell.
public partial class SubtitleWindow : Window
{
    private readonly AppModel model;
    private readonly DispatcherTimer quiet = new() { Interval = TimeSpan.FromSeconds(6) };
    private readonly DispatcherTimer boundsSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly Action<string> onLineChanged;
    private readonly Action onStoreChanged;
    private readonly Action onDisplaySettingsChanged;
    private MeetingController.Subtitle? lastSubtitle;
    private (string? LineId, bool Live, int SpeakerRev, string Lang)? lastBadgeKey;
    private (double FontSize, bool TranslationOn)? lastFitKey;
    private int speakerRev;
    private bool closed;
    private bool placed;
    private bool syncingOpacity = true;

    public SubtitleWindow(AppModel model)
    {
        this.model = model;
        InitializeComponent();
        Bar.Effect = Theme.CreateCardShadow(18, 4, 0.18);
        ApplyOpacity();
        SourceInitialized += (_, _) =>
        {
            Native.MakeNonActivating(this);
            ApplyOpacity();
        };
        model.FollowCaptureSetting(this, ApplyCapturable);
        Bar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };
        quiet.Tick += (_, _) =>
        {
            quiet.Stop();
            if (closed) return;
            lastSubtitle = null;
            if (!model.IsPaused) Idle();
        };
        boundsSaveTimer.Tick += (_, _) =>
        {
            boundsSaveTimer.Stop();
            if (closed || !placed || !IsVisible) return;
            if (!double.IsFinite(Left) || !double.IsFinite(Top) || !double.IsFinite(Width) || Width < 200) return;
            model.Settings.SubtitleBounds = new AppSettings.WindowBounds
            {
                Left = Left,
                Top = Top,
                Width = Width,
                Height = ActualHeight > 0 ? ActualHeight : Height,
            };
            model.SaveSettings();
        };
        LocationChanged += (_, _) => ScheduleBoundsSave();
        SizeChanged += (_, _) => ScheduleBoundsSave();
        SourceText.SizeChanged += (_, _) => AlignSourceText();
        SourceBox.SizeChanged += (_, _) => AlignSourceText();
        onLineChanged = _ =>
        {
            if (closed) return;
            speakerRev++;
            RefreshSpeakerBadge();
        };
        onStoreChanged = () => Dispatcher.BeginInvoke(() =>
        {
            if (closed) return;
            speakerRev++;
            RefreshSpeakerBadge();
        });
        onDisplaySettingsChanged = () => Dispatcher.BeginInvoke(() =>
        {
            if (closed) return;
            ApplyOpacity();
            var prevSize = lastFitKey?.FontSize;
            Fit();
            if (prevSize != model.Settings.SubtitleFontSize)
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(KeepOnScreen));
            SyncQuickFontSlider();
        });
        model.StateChanged += RenderMic;
        model.StateChanged += RenderPause;
        model.DisplaySettingsChanged += onDisplaySettingsChanged;
        model.LineChanged += onLineChanged;
        model.Store.Changed += onStoreChanged;
        Theme.Changed += OnThemeChanged;
        Closed += (_, _) =>
        {
            if (boundsSaveTimer.IsEnabled && placed && double.IsFinite(Left) && double.IsFinite(Top) && double.IsFinite(Width) && Width >= 200)
            {
                model.Settings.SubtitleBounds = new AppSettings.WindowBounds
                {
                    Left = Left,
                    Top = Top,
                    Width = Width,
                    Height = ActualHeight > 0 ? ActualHeight : Height,
                };
                model.SaveSettings();
            }
            closed = true;
            quiet.Stop();
            boundsSaveTimer.Stop();
            model.StateChanged -= RenderMic;
            model.StateChanged -= RenderPause;
            model.DisplaySettingsChanged -= onDisplaySettingsChanged;
            model.LineChanged -= onLineChanged;
            model.Store.Changed -= onStoreChanged;
            Theme.Changed -= OnThemeChanged;
        };
        RenderMic();
        RenderPause();
        Idle();
    }

    private void OnThemeChanged() => Dispatcher.BeginInvoke(() =>
    {
        if (closed) return;
        lastBadgeKey = null;
        Bar.Effect = Theme.CreateCardShadow(18, 4, 0.18);
        ApplyCapturable();
        RenderMic();
        RenderPause();
    });

    /// The microphone button, as on the panel: a crossed-out mic in red while it is closed.
    private void RenderMic()
    {
        var on = model.Settings.ListenMic;
        MicIcon.Text = on ? "" : "";
        MicBtn.Foreground = on ? Theme.NightMuted : Theme.Danger;
        UiText.Set(MicBtn, "ToolTip", () => on
            ? L.T("麦克风开着：点一下闭麦，只听电脑里的声音")
            : L.T("麦克风已关闭：点一下开启，同时收听你和会议室里的声音"));
    }

    private void Mic_Click(object sender, RoutedEventArgs e) => model.SetMic(!model.Settings.ListenMic);

    private void Pause_Click(object sender, RoutedEventArgs e) => model.TogglePaused();

    private void RenderPause()
    {
        var paused = model.IsPaused;
        PauseIcon.Text = paused ? "\uE768" : "\uE769";
        UiText.Set(PauseLabel, "Text", () => paused ? L.T("继续") : L.T("暂停"));
        PauseBtn.Foreground = paused ? Theme.WarnText : Theme.NightMuted;
        UiText.Set(PauseBtn, "ToolTip", () => paused ? L.T("继续收听本场会议") : L.T("暂停收听（不结束本场会议）"));
        if (!IsVisible) return;
        if (paused)
        {
            quiet.Stop();
            lastSubtitle = null;
            ShowPausedView();
        }
        else if (lastSubtitle is { } s)
        {
            Show(s);
        }
        else
        {
            Idle();
        }
    }

    private void ShowPausedView()
    {
        WhoBadge.Background = Theme.WarnBg;
        WhoBadge.BorderBrush = Theme.Warn;
        WhoDot.Fill = Theme.Warn;
        WhoText.Foreground = Theme.WarnText;
        UiText.Set(WhoText, "Text", () => L.T("已暂停"));
        UiText.Set(StatusText, "Text", () => L.T("会议已暂停，点「继续」恢复收听"));
        Bar.BorderBrush = Theme.Warn;
        TranslationText.Text = "";
        SourceText.Text = "";
        Fit();
    }

    private void RefreshSpeakerBadge()
    {
        if (!IsVisible || model.IsPaused || lastSubtitle is not { } s) return;
        ApplySpeakerBadge(s);
    }

    private void AlignSourceText()
    {
        var next = SourceText.ActualHeight > SourceBox.Height + 1 ? VerticalAlignment.Bottom : VerticalAlignment.Top;
        if (SourceText.VerticalAlignment != next) SourceText.VerticalAlignment = next;
    }

    private void ApplySpeakerBadge(MeetingController.Subtitle s)
    {
        var key = (s.LineId, s.Live, speakerRev, L.Language);
        if (lastBadgeKey == key) return;
        lastBadgeKey = key;
        var (_, number) = model.SpeakerOf(s.LineId);
        var accent = number is { } n ? Theme.Speaker(n) : Theme.Primary;
        WhoBadge.Background = Theme.NightRaised;
        WhoBadge.BorderBrush = accent;
        WhoDot.Fill = accent;
        WhoText.Foreground = Theme.NightText;
        UiText.Set(WhoText, "Text", () => model.SpeakerOf(s.LineId).Who);
        UiText.Set(StatusText, "Text", () => s.Live ? L.T("正在说") : "");
        Bar.BorderBrush = accent;
    }

    private void Panel_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).SetDisplay(DisplayMode.Notes);

    private void Idle()
    {
        if (model.IsPaused)
        {
            ShowPausedView();
            return;
        }
        WhoBadge.Background = Theme.NightRaised;
        WhoBadge.BorderBrush = Theme.SubtitleBorder;
        WhoDot.Fill = Theme.OnAir;
        WhoText.Foreground = Theme.NightText;
        UiText.Set(WhoText, "Text", () => L.T("收听中"));
        UiText.Set(StatusText, "Text", () => L.T("有人说话时字幕会出现在这里"));
        Bar.BorderBrush = Theme.Primary;
        TranslationText.Text = "";
        SourceText.Text = "";
        Fit();
    }

    /// Two lines for each stream, at the chosen size; the translation's only while translating.
    private void Fit()
    {
        var size = model.Settings.SubtitleFontSize;
        var translateOn = model.Settings.TranslationOn;
        var key = (size, translateOn);
        if (lastFitKey == key) return;
        lastFitKey = key;
        TranslationText.FontSize = size;
        TranslationText.LineHeight = Math.Round(size * 1.4);
        TranslationBox.Height = TranslationText.LineHeight * 2;
        TranslationBox.Visibility = translateOn ? Visibility.Visible : Visibility.Collapsed;
        // The original grows with the translation (15 at the default 26), so a big translation never sits over a tiny line.
        var source = Math.Max(15, Math.Round(size * 15 / 26));
        SourceText.FontSize = source;
        SourceText.LineHeight = Math.Round(source * 1.4);
        // With no translation the original is all there is: give it a third line.
        SourceBox.Height = SourceText.LineHeight * (translateOn ? 2 : 3);
        AlignSourceText();
    }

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
        bool applied = model.ApplyCaptureSetting(this);
        bool hideFailed = hide && !applied;
        Shared.Visibility = applied || hideFailed ? Visibility.Visible : Visibility.Collapsed;
        if (hideFailed)
        {
            Shared.Background = Theme.WarnBg;
            Shared.BorderBrush = Theme.WarnBorder;
            Shared.BorderThickness = new Thickness(1);
            Shared.Cursor = Cursors.Arrow;
            SharedText.Foreground = Theme.WarnText;
            UiText.Set(SharedText, "Text", () => L.T("隐藏失败 · 共享中可见"));
            UiText.Set(Shared, "ToolTip", () => L.T("当前系统无法隐藏此窗口，截图、录屏和屏幕共享里仍能看到它，请勿共享此屏幕"));
            return;
        }
        if (!hide)
        {
            Shared.Background = Theme.WarnBg;
            Shared.BorderBrush = Theme.WarnBorder;
            Shared.BorderThickness = new Thickness(1);
            Shared.Cursor = Cursors.Hand;
            SharedText.Foreground = Theme.WarnText;
            UiText.Set(SharedText, "Text", () => L.T("共享中可见"));
            UiText.Set(Shared, "ToolTip", () => L.T("当前窗口在截图和屏幕共享中可见 · 点击立即开启隐藏"));
            return;
        }
        Shared.Background = Theme.NightPill;
        Shared.BorderBrush = System.Windows.Media.Brushes.Transparent;
        Shared.BorderThickness = new Thickness(0);
        Shared.Cursor = Cursors.Arrow;
        SharedText.Foreground = Theme.NightText;
        UiText.Set(SharedText, "Text", () => L.T("对方看不到"));
        UiText.Set(Shared, "ToolTip", () => L.T("截图、录屏和屏幕共享里看不到这个窗口（设置 › 字幕里可以改）"));
    }

    public void ApplyOpacity()
    {
        var value = AppSettings.ClampOpacity(model.Settings.OverlayOpacity);
        Opacity = value;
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

    private void ScheduleBoundsSave()
    {
        if (closed || !placed || !IsVisible) return;
        boundsSaveTimer.Stop();
        boundsSaveTimer.Start();
    }

    public void ShowNoFocus()
    {
        if (!placed)
        {
            var area = SystemParameters.WorkArea;
            var clamped = AppSettings.ClampWindowBounds(
                model.Settings.SubtitleBounds,
                SystemParameters.VirtualScreenLeft,
                SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth,
                SystemParameters.VirtualScreenHeight,
                area.Left, area.Top, area.Width, area.Height);
            Width = clamped.Width;
            Left = clamped.Left;
            Top = clamped.Top;
            placed = true;
        }
        ApplyOpacity();
        Fit();
        Show();
        RenderPause();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(KeepOnScreen));
    }

    public void Show(MeetingController.Subtitle s)
    {
        if (!IsVisible) return;
        if (model.IsPaused)
        {
            ShowPausedView();
            return;
        }
        if (s.Source.Length == 0 && s.Translation.Length == 0)
        {
            lastSubtitle = null;
            Idle();
            return;
        }
        lastSubtitle = s;
        ApplySpeakerBadge(s);
        Fit();
        // The boxes show the end of each stream; what is far out of sight needn't be laid out.
        TranslationText.Text = model.Settings.TranslationOn ? Tail(s.Translation, 400) : "";
        SourceText.Text = Tail(s.Source, 400);
        quiet.Stop();
        if (!s.Live) quiet.Start();
    }

    private static string Tail(string s, int max) => s.Length <= max ? s : s[^max..];

    private async void Stop_Click(object sender, RoutedEventArgs e) => await ((App)Application.Current).ToggleListening();
}

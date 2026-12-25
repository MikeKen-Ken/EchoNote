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
            closed = true;
            quiet.Stop();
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

    public void ApplyCapturable()
    {
        bool applied = model.ApplyCaptureSetting(this);
        Shared.Visibility = applied ? Visibility.Visible : Visibility.Collapsed;
        UiText.Set(SharedText, "Text", () => model.Settings.HideFromCaptures ? L.T("对方看不到") : L.T("共享中可见"));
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

    public void ShowNoFocus()
    {
        if (!placed)
        {
            var area = SystemParameters.WorkArea;
            Width = Math.Min(1000, area.Width * 0.66);
            Left = area.Left + (area.Width - Width) / 2;
            Top = area.Bottom - 200;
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

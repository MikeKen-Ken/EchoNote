using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Runtime;
using Android.Text;
using Android.Views;
using Android.Widget;
using Flora.App.Core;
using Flora.App.UI;
using Flora.Localization;
using Orientation = Android.Widget.Orientation;
using SettingsProvider = Android.Provider.Settings;

namespace Flora.App.Platform;

/// Draggable, non-focus-stealing dark translucent bilingual subtitle overlay shown over other apps
/// (YouTube, Zoom, Tencent Meeting, Feishu) when enabled by the user and SYSTEM_ALERT_WINDOW is granted.
public sealed class FloatingSubtitleOverlay
{
    private static FloatingSubtitleOverlay? instance;

    private bool IsDark => AndroidTheme.IsDark(appContext);
    private int ColorPrimary => IsDark ? Color.Rgb(0x6C, 0x7B, 0xFF) : Color.Rgb(0x4F, 0x5B, 0xD5);
    private int ColorOnAir => IsDark ? Color.Rgb(0x25, 0xC1, 0x8A) : Color.Rgb(0x22, 0xB0, 0x7D);
    private int ColorPause => IsDark ? Color.Rgb(0xE6, 0xA2, 0x3C) : Color.Rgb(0xD9, 0x82, 0x2B);
    private int ColorPauseBg => IsDark ? Color.Rgb(0x3A, 0x2F, 0x22) : Color.Rgb(0xFE, 0xF6, 0xEA);
    private int ColorPauseText => IsDark ? Color.Rgb(0xF3, 0xC9, 0x95) : Color.Rgb(0xA6, 0x60, 0x14);
    private int ColorMicOff => IsDark ? Color.Rgb(0xFF, 0x6B, 0x78) : Color.Rgb(0xE5, 0x48, 0x4D);
    private int ColorBadgeBg => IsDark ? Color.Rgb(0x26, 0x2B, 0x3E) : Color.Rgb(0xF0, 0xF1, 0xF6);
    private int ColorBadgeBorder => IsDark ? Color.Rgb(0x3D, 0x44, 0x5E) : Color.Rgb(0xDC, 0xE0, 0xEB);
    private int ColorBadgeText => IsDark ? Color.Rgb(0xF0, 0xF2, 0xFA) : Color.Rgb(0x1E, 0x22, 0x35);
    private int ColorOverlayBg => IsDark ? Color.Argb(0xEB, 0x11, 0x13, 0x20) : Color.Argb(0xF2, 0xFF, 0xFF, 0xFF);
    private int ColorOverlayBorder => IsDark ? Color.Rgb(0x38, 0x3F, 0x58) : Color.Rgb(0xDC, 0xE0, 0xEB);
    private int ColorIconMuted => IsDark ? Color.Rgb(0xC8, 0xCD, 0xDE) : Color.Rgb(0x64, 0x6B, 0x80);
    private int ColorStatusText => IsDark ? Color.Rgb(0x8E, 0x94, 0xA8) : Color.Rgb(0x64, 0x6B, 0x80);
    private int ColorPrimaryText => IsDark ? Color.Rgb(0xF2, 0xF3, 0xF8) : Color.Rgb(0x11, 0x13, 0x20);
    private int ColorSecondaryText => IsDark ? Color.Rgb(0x9A, 0xA1, 0xB2) : Color.Rgb(0x64, 0x6B, 0x80);

    private readonly Context appContext;
    private readonly AndroidAppModel model;
    private readonly IWindowManager? windowManager;

    private View? overlayView;
    private View? accentStrip;
    private LinearLayout? speakerBadge;
    private View? speakerDot;
    private GradientDrawable? overlayBg;
    private GradientDrawable? accentStripBg;
    private GradientDrawable? speakerBadgeBg;
    private GradientDrawable? speakerDotBg;
    private TextView? speakerText;
    private TextView? statusText;
    private TextView? micMiniBtn;
    private TextView? pauseMiniBtn;
    private readonly List<TextView> miniBtns = [];
    private WindowManagerLayoutParams? layoutParams;
    private TextView? primaryText;
    private TextView? secondaryText;
    private MeetingController.Subtitle? lastSubtitle;
    private float fontSp = 15f;
    private bool dismissedForSession;

    public static bool IsShowing => instance?.overlayView != null;
    public static event Action? VisibilityChanged;

    private FloatingSubtitleOverlay(Context context, AndroidAppModel model)
    {
        appContext = context.ApplicationContext ?? context;
        this.model = model;
        windowManager = appContext.GetSystemService(Context.WindowService).JavaCast<IWindowManager>();
        this.model.StateChanged += OnStateChanged;
        this.model.Subtitle += OnSubtitle;
        this.model.LineChanged += OnLineChanged;
        this.model.Store.Changed += OnStoreChanged;
        L.Changed += OnLanguageChanged;
    }

    public static void Attach(Context context, AndroidAppModel model)
    {
        instance ??= new FloatingSubtitleOverlay(context, model);
        instance.SyncVisibility();
    }

    public static void Refresh() => instance?.SyncVisibility();

    public static void RefreshTheme() => instance?.model.Ui(() => instance.ApplyThemeToOverlay());

    private void ApplyThemeToOverlay()
    {
        if (overlayView == null) return;
        var dp = appContext.Resources!.DisplayMetrics!.Density;
        if (overlayBg == null)
        {
            overlayBg = new GradientDrawable();
            overlayBg.SetShape(ShapeType.Rectangle);
            overlayBg.SetCornerRadius(14 * dp);
            overlayView.Background = overlayBg;
        }
        overlayBg.SetColor(new Color(ColorOverlayBg));
        overlayBg.SetStroke(Math.Max(1, (int)Math.Round(dp)), new Color(ColorOverlayBorder));

        statusText?.SetTextColor(new Color(ColorStatusText));
        primaryText?.SetTextColor(new Color(ColorPrimaryText));
        secondaryText?.SetTextColor(new Color(ColorSecondaryText));
        foreach (var btn in miniBtns) btn.SetTextColor(new Color(ColorIconMuted));
        RenderHeaderControlsAndState();
    }

    /// Re-opens the floating subtitle overlay during an active session (clearing any previous × dismiss).
    public static void ShowForSession()
    {
        if (instance == null) return;
        instance.model.Ui(() =>
        {
            instance.dismissedForSession = false;
            instance.SyncVisibilityCore();
        });
    }

    /// Hides the floating subtitle overlay for the rest of the current session (can be reopened anytime).
    public static void HideForSession()
    {
        if (instance == null) return;
        instance.model.Ui(() =>
        {
            instance.dismissedForSession = true;
            instance.HideOverlay();
        });
    }

    public static bool HasOverlayPermission(Context context) =>
        Build.VERSION.SdkInt < BuildVersionCodes.M || SettingsProvider.CanDrawOverlays(context);

    private void OnStateChanged()
    {
        if (!model.IsListening)
        {
            dismissedForSession = false;
            lastSubtitle = null;
        }
        SyncVisibility();
        if (overlayView != null) RenderHeaderControlsAndState();
    }

    private void OnLanguageChanged() => model.Ui(() =>
    {
        if (overlayView != null) RenderHeaderControlsAndState();
    });

    private void OnLineChanged(string _) => model.Ui(() =>
    {
        if (overlayView != null && lastSubtitle != null && !model.IsPaused)
            ApplySpeakerBadge(lastSubtitle);
    });

    private void OnStoreChanged() => model.Ui(() =>
    {
        if (overlayView != null && lastSubtitle != null && !model.IsPaused)
            ApplySpeakerBadge(lastSubtitle);
    });

    private void OnSubtitle(MeetingController.Subtitle sub)
    {
        if (overlayView == null || primaryText == null || secondaryText == null) return;
        if (model.IsPaused)
        {
            RenderHeaderControlsAndState();
            return;
        }

        var hasText = !string.IsNullOrWhiteSpace(sub.Source) || !string.IsNullOrWhiteSpace(sub.Translation);
        lastSubtitle = hasText ? sub : null;

        if (!hasText)
        {
            ApplyIdleBadge();
            primaryText.Text = model.IsMicMuted ? L.T("已闭麦 · 暂停拾音") : L.T("正在收听…");
            secondaryText.Visibility = ViewStates.Gone;
            return;
        }

        ApplySpeakerBadge(sub);
        var hasTrans = model.Settings.TranslationOn && !string.IsNullOrWhiteSpace(sub.Translation);
        var main = hasTrans ? sub.Translation : sub.Source;
        var aux = hasTrans ? sub.Source : "";

        primaryText.Text = string.IsNullOrWhiteSpace(main) ? L.T("正在收听…") : Tail(main, 120);
        if (string.IsNullOrWhiteSpace(aux))
        {
            secondaryText.Visibility = ViewStates.Gone;
        }
        else
        {
            secondaryText.Text = Tail(aux, 120);
            secondaryText.Visibility = ViewStates.Visible;
        }
    }

    private void SyncVisibility() => model.Ui(SyncVisibilityCore);

    private void SyncVisibilityCore()
    {
        var shouldShow = model.IsListening
            && model.Settings.AndroidFloatingSubtitles
            && !dismissedForSession
            && HasOverlayPermission(appContext);

        if (shouldShow && overlayView == null) ShowOverlay();
        else if (!shouldShow && overlayView != null) HideOverlay();
        else if (overlayView != null)
        {
            ApplyOpacity();
            RenderHeaderControlsAndState();
        }
    }

    private void ApplyOpacity()
    {
        if (overlayView != null)
            overlayView.Alpha = (float)AppSettings.ClampOpacity(model.Settings.OverlayOpacity);
    }

    private void CycleOpacity()
    {
        double[] steps = [1.0, 0.8, 0.6, 0.45];
        var cur = AppSettings.ClampOpacity(model.Settings.OverlayOpacity);
        var next = steps.FirstOrDefault(s => s < cur - 0.04);
        if (next <= 0) next = steps[0];
        model.Settings.OverlayOpacity = next;
        model.SaveSettings();
        ApplyOpacity();
    }

    private void RenderHeaderControlsAndState()
    {
        if (overlayView == null) return;
        var paused = model.IsPaused;
        var muted = model.IsMicMuted;

        if (micMiniBtn != null)
        {
            micMiniBtn.Text = muted ? "🔇" : "🎙";
            micMiniBtn.SetTextColor(new Color(muted ? ColorMicOff : ColorIconMuted));
        }
        if (pauseMiniBtn != null)
        {
            pauseMiniBtn.Text = paused ? "▶" : "⏸";
            pauseMiniBtn.SetTextColor(new Color(paused ? ColorPauseText : ColorIconMuted));
        }

        if (paused)
        {
            ApplyPausedBadge();
            if (primaryText != null) primaryText.Text = L.T("会议已暂停");
            if (secondaryText != null) secondaryText.Visibility = ViewStates.Gone;
        }
        else if (lastSubtitle is { } sub)
        {
            ApplySpeakerBadge(sub);
        }
        else
        {
            ApplyIdleBadge();
            if (primaryText != null)
                primaryText.Text = muted ? L.T("已闭麦 · 暂停拾音") : L.T("正在收听…");
            if (secondaryText != null)
                secondaryText.Visibility = ViewStates.Gone;
        }
    }

    private void ApplyIdleBadge()
    {
        var dp = appContext.Resources!.DisplayMetrics!.Density;
        var muted = model.IsMicMuted;
        var accent = muted ? ColorMicOff : ColorPrimary;
        SetStripColor(accent, dp);
        SetBadgeStyle(ColorBadgeBg, muted ? ColorMicOff : ColorBadgeBorder, muted ? ColorMicOff : ColorOnAir, ColorBadgeText, dp);
        if (speakerText != null) speakerText.Text = muted ? L.T("已闭麦") : L.T("悬浮字幕");
        if (statusText != null) statusText.Text = "";
    }

    private void ApplyPausedBadge()
    {
        var dp = appContext.Resources!.DisplayMetrics!.Density;
        SetStripColor(ColorPause, dp);
        SetBadgeStyle(ColorPauseBg, ColorPause, ColorPause, ColorPauseText, dp);
        if (speakerText != null) speakerText.Text = L.T("已暂停");
        if (statusText != null) statusText.Text = "";
    }

    private void ApplySpeakerBadge(MeetingController.Subtitle sub)
    {
        var dp = appContext.Resources!.DisplayMetrics!.Density;
        var (who, number) = model.SpeakerOf(sub.LineId);
        var accent = number is { } n ? LiveNotesViewBuilder.SpeakerColor(n) : ColorPrimary;
        SetStripColor(accent, dp);
        SetBadgeStyle(ColorBadgeBg, accent, accent, ColorBadgeText, dp);
        if (speakerText != null) speakerText.Text = who;
        if (statusText != null)
            statusText.Text = sub.Live ? L.T("正在说") : "";
    }

    private void SetStripColor(int color, float dp)
    {
        if (accentStrip == null) return;
        if (accentStripBg == null)
        {
            accentStripBg = new GradientDrawable();
            accentStripBg.SetShape(ShapeType.Rectangle);
            accentStripBg.SetCornerRadius(2 * dp);
            accentStrip.Background = accentStripBg;
        }
        accentStripBg.SetColor(new Color(color));
    }

    private void SetBadgeStyle(int fillColor, int borderColor, int dotColor, int textColor, float dp)
    {
        if (speakerBadge != null)
        {
            if (speakerBadgeBg == null)
            {
                speakerBadgeBg = new GradientDrawable();
                speakerBadgeBg.SetShape(ShapeType.Rectangle);
                speakerBadgeBg.SetCornerRadius(10 * dp);
                speakerBadge.Background = speakerBadgeBg;
            }
            speakerBadgeBg.SetColor(new Color(fillColor));
            speakerBadgeBg.SetStroke(Math.Max(1, (int)Math.Round(dp)), new Color(borderColor));
        }
        if (speakerDot != null)
        {
            if (speakerDotBg == null)
            {
                speakerDotBg = new GradientDrawable();
                speakerDotBg.SetShape(ShapeType.Oval);
                speakerDot.Background = speakerDotBg;
            }
            speakerDotBg.SetColor(new Color(dotColor));
        }
        if (speakerText != null)
            speakerText.SetTextColor(new Color(textColor));
    }

    private void ShowOverlay()
    {
        if (windowManager == null || overlayView != null) return;
        try
        {
            var dp = appContext.Resources!.DisplayMetrics!.Density;
            int Dp(float v) => (int)Math.Round(v * dp);

            var shell = new LinearLayout(appContext)
            {
                Orientation = Orientation.Horizontal,
            };
            overlayBg = new GradientDrawable();
            overlayBg.SetShape(ShapeType.Rectangle);
            overlayBg.SetCornerRadius(14 * dp);
            overlayBg.SetColor(new Color(ColorOverlayBg));
            overlayBg.SetStroke(Math.Max(1, Dp(1)), new Color(ColorOverlayBorder));
            shell.Background = overlayBg;
            shell.SetPadding(Dp(6), Dp(8), Dp(10), Dp(10));

            accentStrip = new View(appContext)
            {
                LayoutParameters = new LinearLayout.LayoutParams(Dp(4), ViewGroup.LayoutParams.MatchParent)
                {
                    RightMargin = Dp(10),
                },
            };
            accentStripBg = new GradientDrawable();
            accentStripBg.SetShape(ShapeType.Rectangle);
            accentStripBg.SetCornerRadius(2 * dp);
            accentStrip.Background = accentStripBg;
            shell.AddView(accentStrip);

            var card = new LinearLayout(appContext)
            {
                Orientation = Orientation.Vertical,
                LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
            };

            // Top bar: speaker pill badge + live status + quick controls (mic, pause, opacity, A-/A+, close)
            var bar = new LinearLayout(appContext)
            {
                Orientation = Orientation.Horizontal,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
            };
            bar.SetGravity(GravityFlags.CenterVertical);

            var leftWrap = new LinearLayout(appContext)
            {
                Orientation = Orientation.Horizontal,
                LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
            };
            leftWrap.SetGravity(GravityFlags.CenterVertical);

            speakerBadge = new LinearLayout(appContext)
            {
                Orientation = Orientation.Horizontal,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent),
            };
            speakerBadge.SetGravity(GravityFlags.CenterVertical);
            speakerBadge.SetPadding(Dp(7), Dp(2), Dp(8), Dp(2));
            speakerBadgeBg = new GradientDrawable();
            speakerBadgeBg.SetShape(ShapeType.Rectangle);
            speakerBadgeBg.SetCornerRadius(10 * dp);
            speakerBadge.Background = speakerBadgeBg;

            speakerDot = new View(appContext)
            {
                LayoutParameters = new LinearLayout.LayoutParams(Dp(6), Dp(6))
                {
                    RightMargin = Dp(5),
                },
            };
            speakerDotBg = new GradientDrawable();
            speakerDotBg.SetShape(ShapeType.Oval);
            speakerDot.Background = speakerDotBg;
            speakerBadge.AddView(speakerDot);

            speakerText = new TextView(appContext)
            {
                Text = L.T("悬浮字幕"),
                TextSize = 11f,
                Ellipsize = TextUtils.TruncateAt.End,
            };
            speakerText.SetSingleLine(true);
            speakerText.SetMaxWidth(Dp(120));
            speakerText.SetTypeface(speakerText.Typeface, TypefaceStyle.Bold);
            speakerBadge.AddView(speakerText);
            leftWrap.AddView(speakerBadge);

            statusText = new TextView(appContext)
            {
                Text = "",
                TextSize = 10.5f,
                Ellipsize = TextUtils.TruncateAt.End,
            };
            statusText.SetSingleLine(true);
            statusText.SetTextColor(new Color(ColorStatusText));
            statusText.SetPadding(Dp(6), 0, Dp(4), 0);
            leftWrap.AddView(statusText);

            bar.AddView(leftWrap);

            miniBtns.Clear();
            TextView MakeMiniBtn(string text, Action onClick)
            {
                var tv = new TextView(appContext)
                {
                    Text = text,
                    TextSize = 11.5f,
                    Clickable = true,
                    Focusable = false,
                };
                tv.SetTextColor(new Color(ColorIconMuted));
                tv.SetPadding(Dp(6), Dp(2), Dp(6), Dp(2));
                tv.Click += (_, _) => onClick();
                miniBtns.Add(tv);
                return tv;
            }

            micMiniBtn = MakeMiniBtn("🎙", () => model.ToggleMicMuted());
            pauseMiniBtn = MakeMiniBtn("⏸", () => model.TogglePaused());
            bar.AddView(micMiniBtn);
            bar.AddView(pauseMiniBtn);
            bar.AddView(MakeMiniBtn("◐", CycleOpacity));
            bar.AddView(MakeMiniBtn("A-", () => AdjustFont(-1.5f)));
            bar.AddView(MakeMiniBtn("A+", () => AdjustFont(+1.5f)));
            bar.AddView(MakeMiniBtn("×", HideForSession));
            card.AddView(bar);

            primaryText = new TextView(appContext)
            {
                Text = L.T("正在收听…"),
                TextSize = fontSp,
                Ellipsize = TextUtils.TruncateAt.Start,
            };
            primaryText.SetMaxLines(3);
            primaryText.SetTextColor(new Color(ColorPrimaryText));
            primaryText.SetLineSpacing(0f, 1.25f);
            primaryText.SetPadding(0, Dp(5), 0, 0);
            card.AddView(primaryText);

            secondaryText = new TextView(appContext)
            {
                TextSize = Math.Max(11.5f, fontSp - 2.5f),
                Ellipsize = TextUtils.TruncateAt.Start,
                Visibility = ViewStates.Gone,
            };
            secondaryText.SetMaxLines(2);
            secondaryText.SetTextColor(new Color(ColorSecondaryText));
            secondaryText.SetPadding(0, Dp(3), 0, 0);
            card.AddView(secondaryText);

            shell.AddView(card);

            var widthPx = Math.Min(
                appContext.Resources.DisplayMetrics.WidthPixels - Dp(20),
                Dp(440));

            var overlayType = Build.VERSION.SdkInt >= BuildVersionCodes.O
                ? WindowManagerTypes.ApplicationOverlay
                : WindowManagerTypes.Phone;

            layoutParams = new WindowManagerLayoutParams(
                widthPx,
                ViewGroup.LayoutParams.WrapContent,
                overlayType,
                WindowManagerFlags.NotFocusable | WindowManagerFlags.LayoutInScreen,
                Format.Translucent)
            {
                Gravity = GravityFlags.Top | GravityFlags.CenterHorizontal,
                X = 0,
                Y = Dp(76),
            };

            shell.Alpha = (float)AppSettings.ClampOpacity(model.Settings.OverlayOpacity);
            var touchSlop = ViewConfiguration.Get(appContext)?.ScaledTouchSlop ?? Dp(8);
            shell.SetOnTouchListener(new DragListener(windowManager, shell, layoutParams, touchSlop));
            windowManager.AddView(shell, layoutParams);
            overlayView = shell;

            RenderHeaderControlsAndState();
            if (!model.IsPaused && model.CurrentSubtitle is { } current) OnSubtitle(current);
            VisibilityChanged?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Debug($"overlay: show failed ({ex.GetType().Name})");
            overlayView = null;
            overlayBg = null;
            accentStripBg = null;
            speakerBadgeBg = null;
            speakerDotBg = null;
        }
    }

    private void AdjustFont(float delta)
    {
        fontSp = Math.Clamp(fontSp + delta, 12f, 24f);
        if (primaryText != null) primaryText.TextSize = fontSp;
        if (secondaryText != null) secondaryText.TextSize = Math.Max(11f, fontSp - 2.5f);
    }

    private void HideOverlay()
    {
        if (overlayView == null) return;
        try { windowManager?.RemoveView(overlayView); } catch { }
        overlayView = null;
        accentStrip = null;
        speakerBadge = null;
        speakerDot = null;
        overlayBg = null;
        accentStripBg = null;
        speakerBadgeBg = null;
        speakerDotBg = null;
        speakerText = null;
        statusText = null;
        micMiniBtn = null;
        pauseMiniBtn = null;
        miniBtns.Clear();
        layoutParams = null;
        primaryText = null;
        secondaryText = null;
        VisibilityChanged?.Invoke();
    }

    private static string Tail(string text, int maxChars)
    {
        var clean = text.Trim();
        return clean.Length <= maxChars ? clean : "…" + clean[^maxChars..];
    }

    private sealed class DragListener(IWindowManager wm, View view, WindowManagerLayoutParams lp, int touchSlop)
        : Java.Lang.Object, View.IOnTouchListener
    {
        private readonly int touchSlopSq = touchSlop * touchSlop;
        private int startX, startY;
        private float touchX, touchY;
        private bool dragging;

        public bool OnTouch(View? v, MotionEvent? e)
        {
            if (e == null) return false;
            switch (e.Action)
            {
                case MotionEventActions.Down:
                    dragging = false;
                    startX = lp.X;
                    startY = lp.Y;
                    touchX = e.RawX;
                    touchY = e.RawY;
                    return false;
                case MotionEventActions.Move:
                    var dx = e.RawX - touchX;
                    var dy = e.RawY - touchY;
                    if (!dragging && (dx * dx + dy * dy) < touchSlopSq)
                        return false;
                    dragging = true;
                    var metrics = view.Resources?.DisplayMetrics;
                    var nextX = startX + (int)dx;
                    var nextY = startY + (int)dy;
                    if (metrics != null)
                    {
                        var viewW = view.Width > 0 ? view.Width : lp.Width;
                        var viewH = view.Height > 0 ? view.Height : 0;
                        var maxX = Math.Max(0, (metrics.WidthPixels - viewW) / 2);
                        var maxY = Math.Max(0, metrics.HeightPixels - viewH);
                        nextX = Math.Clamp(nextX, -maxX, maxX);
                        nextY = Math.Clamp(nextY, 0, maxY);
                    }
                    lp.X = nextX;
                    lp.Y = nextY;
                    try { wm.UpdateViewLayout(view, lp); } catch { }
                    return true;
                case MotionEventActions.Up:
                case MotionEventActions.Cancel:
                    var wasDragging = dragging;
                    dragging = false;
                    return wasDragging;
                default:
                    return false;
            }
        }
    }
}

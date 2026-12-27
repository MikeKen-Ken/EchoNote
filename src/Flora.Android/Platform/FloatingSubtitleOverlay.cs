using Android.Content;
using Android.Content.Res;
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

/// Draggable, non-focus-stealing translucent bilingual subtitle overlay shown over other apps
/// (YouTube, Zoom, Tencent Meeting, Feishu) when enabled by the user and SYSTEM_ALERT_WINDOW is granted.
public sealed class FloatingSubtitleOverlay
{
    private const string PrefsName = "flora_floating_overlay";
    private const string PrefKeyX = "overlay_x";
    private const string PrefKeyY = "overlay_y";
    private const string PrefKeyFontOffset = "overlay_font_offset";
    private const float DefaultFontSp = 15f;
    private const float MinFontSp = 12f;
    private const float MaxFontSp = 24f;
    private const int MinTouchWidthDp = 36;
    private const int MinTouchHeightDp = 34;

    private static FloatingSubtitleOverlay? instance;

    private bool IsDark => AndroidTheme.IsDark(appContext);
    private int ColorPrimary => AndroidTheme.ColorOf(appContext, Resource.Color.flora_primary);
    private int ColorOnAir => AndroidTheme.ColorOf(appContext, Resource.Color.flora_on_air_text);
    private int ColorPause => AndroidTheme.ColorOf(appContext, Resource.Color.flora_warn_text);
    private int ColorPauseBg => AndroidTheme.ColorOf(appContext, Resource.Color.flora_warn_bg);
    private int ColorPauseText => AndroidTheme.ColorOf(appContext, Resource.Color.flora_warn_text);
    private int ColorMicOff => AndroidTheme.ColorOf(appContext, Resource.Color.flora_overlay_mic_off);
    private int ColorBadgeBg => AndroidTheme.ColorOf(appContext, Resource.Color.flora_overlay_badge_bg);
    private int ColorBadgeBorder => AndroidTheme.ColorOf(appContext, Resource.Color.flora_overlay_badge_border);
    private int ColorBadgeText => AndroidTheme.ColorOf(appContext, Resource.Color.flora_overlay_badge_text);
    private int ColorOverlayBg => AndroidTheme.ColorOf(appContext, Resource.Color.flora_overlay_bg);
    private int ColorOverlayBorder => AndroidTheme.ColorOf(appContext, Resource.Color.flora_overlay_border);
    private int ColorTopHighlight => AndroidTheme.ColorOf(appContext, Resource.Color.flora_subtitle_top_highlight);
    private int ColorIconMuted => AndroidTheme.ColorOf(appContext, Resource.Color.flora_overlay_icon_muted);
    private int ColorStatusText => AndroidTheme.ColorOf(appContext, Resource.Color.flora_overlay_status_text);
    private int ColorPrimaryText => AndroidTheme.ColorOf(appContext, Resource.Color.flora_overlay_primary_text);
    private int ColorSecondaryText => AndroidTheme.ColorOf(appContext, Resource.Color.flora_overlay_secondary_text);

    private readonly Context appContext;
    private readonly AndroidAppModel model;
    private readonly IWindowManager? windowManager;

    private View? overlayView;
    private View? topHighlight;
    private View? accentStrip;
    private LinearLayout? speakerBadge;
    private View? speakerDot;
    private LinearLayout? toolsRow;
    private GradientDrawable? overlayBg;
    private GradientDrawable? accentStripBg;
    private GradientDrawable? speakerBadgeBg;
    private GradientDrawable? speakerDotBg;
    private GradientDrawable? toolsRowBg;
    private TextView? speakerText;
    private TextView? statusText;
    private TextView? micMiniBtn;
    private TextView? pauseMiniBtn;
    private TextView? moreMiniBtn;
    private TextView? closeMiniBtn;
    private TextView? opacityMiniBtn;
    private TextView? fontDownMiniBtn;
    private TextView? fontUpMiniBtn;
    private readonly List<TextView> miniBtns = [];
    private WindowManagerLayoutParams? layoutParams;
    private OverlayConfigCallbacks? configCallbacks;
    private OverlayLayoutChangeListener? layoutChangeListener;
    private TextView? primaryText;
    private TextView? secondaryText;
    private MeetingController.Subtitle? lastSubtitle;
    private int? savedX;
    private int? savedY;
    private float fontOffset;
    private float fontSp = DefaultFontSp;
    private bool toolsExpanded;
    private bool dismissedForSession;

    private readonly record struct SafeBounds(
        int ScreenWidth,
        int ScreenHeight,
        int SafeLeft,
        int SafeTop,
        int SafeRight,
        int SafeBottom,
        float Density);

    public static bool IsShowing => instance?.overlayView != null;
    public static event Action? VisibilityChanged;

    private FloatingSubtitleOverlay(Context context, AndroidAppModel model)
    {
        appContext = context.ApplicationContext ?? context;
        this.model = model;
        windowManager = appContext.GetSystemService(Context.WindowService).JavaCast<IWindowManager>();
        LoadPreferences();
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

    private ISharedPreferences? GetPrefs()
    {
        try { return appContext.GetSharedPreferences(PrefsName, FileCreationMode.Private); }
        catch { return null; }
    }

    private void LoadPreferences()
    {
        var prefs = GetPrefs();
        if (prefs == null) return;
        try
        {
            if (prefs.Contains(PrefKeyX)) savedX = prefs.GetInt(PrefKeyX, 0);
            if (prefs.Contains(PrefKeyY)) savedY = prefs.GetInt(PrefKeyY, 0);
            if (prefs.Contains(PrefKeyFontOffset))
            {
                fontOffset = Math.Clamp(
                    prefs.GetFloat(PrefKeyFontOffset, 0f),
                    MinFontSp - DefaultFontSp,
                    MaxFontSp - DefaultFontSp);
                fontSp = Math.Clamp(DefaultFontSp + fontOffset, MinFontSp, MaxFontSp);
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"overlay: load prefs failed ({ex.GetType().Name})");
        }
    }

    private void SavePositionPreferences(int x, int y)
    {
        savedX = x;
        savedY = y;
        try
        {
            var editor = GetPrefs()?.Edit();
            if (editor == null) return;
            editor.PutInt(PrefKeyX, x);
            editor.PutInt(PrefKeyY, y);
            editor.Apply();
        }
        catch (Exception ex)
        {
            Log.Debug($"overlay: save position failed ({ex.GetType().Name})");
        }
    }

    private void SaveFontPreferences()
    {
        try
        {
            var editor = GetPrefs()?.Edit();
            if (editor == null) return;
            editor.PutFloat(PrefKeyFontOffset, fontOffset);
            editor.Apply();
        }
        catch (Exception ex)
        {
            Log.Debug($"overlay: save font offset failed ({ex.GetType().Name})");
        }
    }

    private void ApplyThemeToOverlay()
    {
        if (overlayView == null) return;
        var dp = appContext.Resources!.DisplayMetrics!.Density;
        if (overlayBg == null)
        {
            overlayBg = new GradientDrawable();
            overlayBg.SetShape(ShapeType.Rectangle);
            overlayBg.SetCornerRadius(12 * dp);
            overlayView.Background = overlayBg;
        }
        overlayBg.SetColor(new Color(ColorOverlayBg));
        overlayBg.SetStroke(Math.Max(1, (int)Math.Round(dp)), new Color(ColorOverlayBorder));
        topHighlight?.SetBackgroundColor(new Color(ColorTopHighlight));

        if (toolsRow != null)
        {
            if (toolsRowBg == null)
            {
                toolsRowBg = new GradientDrawable();
                toolsRowBg.SetShape(ShapeType.Rectangle);
                toolsRowBg.SetCornerRadius(8 * dp);
                toolsRow.Background = toolsRowBg;
            }
            toolsRowBg.SetColor(new Color(ColorBadgeBg));
            toolsRowBg.SetStroke(Math.Max(1, (int)Math.Round(dp)), new Color(ColorBadgeBorder));
        }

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

    private void OnConfigurationChanged(Configuration newConfig) => model.Ui(() =>
    {
        if (overlayView == null) return;
        ApplyThemeToOverlay();
        ApplyLayoutBounds(persistIfChanged: false);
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
            ApplyLayoutBounds(persistIfChanged: false);
            RenderHeaderControlsAndState();
        }
    }

    private void ApplyOpacity()
    {
        var clamped = AppSettings.ClampOpacity(model.Settings.OverlayOpacity);
        if (overlayView != null)
            overlayView.Alpha = (float)clamped;
        if (opacityMiniBtn != null)
            AndroidIcons.SetIconText(opacityMiniBtn, Resource.Drawable.ic_contrast, 13, ColorIconMuted, $"{Math.Round(clamped * 100):0}%");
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

    private void ToggleToolsRow()
    {
        toolsExpanded = !toolsExpanded;
        if (toolsRow != null)
            toolsRow.Visibility = toolsExpanded ? ViewStates.Visible : ViewStates.Gone;
        RenderHeaderControlsAndState();
    }

    private void RenderHeaderControlsAndState()
    {
        if (overlayView == null) return;
        var paused = model.IsPaused;
        var muted = model.IsMicMuted;

        if (micMiniBtn != null)
        {
            var micClr = muted ? ColorMicOff : ColorIconMuted;
            AndroidIcons.SetIcon(micMiniBtn, muted ? Resource.Drawable.ic_mic_off : Resource.Drawable.ic_mic, 15, micClr);
            micMiniBtn.ContentDescription = muted ? L.T("取消闭麦") : L.T("闭麦");
        }
        if (pauseMiniBtn != null)
        {
            var pauseClr = paused ? ColorPauseText : ColorIconMuted;
            AndroidIcons.SetIcon(pauseMiniBtn, paused ? Resource.Drawable.ic_play : Resource.Drawable.ic_pause, 15, pauseClr);
            pauseMiniBtn.ContentDescription = paused ? L.T("继续") : L.T("暂停");
        }
        if (moreMiniBtn != null)
        {
            if (toolsExpanded) { moreMiniBtn.Text = "▴"; moreMiniBtn.SetTextColor(new Color(ColorPrimary)); }
            else AndroidIcons.SetIcon(moreMiniBtn, Resource.Drawable.ic_more_horiz, 15, ColorIconMuted);
            moreMiniBtn.ContentDescription = toolsExpanded ? L.T("收起更多调节") : L.T("更多调节");
        }
        if (closeMiniBtn != null)
        {
            closeMiniBtn.ContentDescription = L.T("关闭悬浮字幕");
        }
        if (opacityMiniBtn != null)
        {
            var clamped = AppSettings.ClampOpacity(model.Settings.OverlayOpacity);
            AndroidIcons.SetIconText(opacityMiniBtn, Resource.Drawable.ic_contrast, 13, ColorIconMuted, $"{Math.Round(clamped * 100):0}%");
            opacityMiniBtn.ContentDescription = L.T("调节透明度");
        }
        if (fontDownMiniBtn != null)
            fontDownMiniBtn.ContentDescription = L.T("减小字号");
        if (fontUpMiniBtn != null)
            fontUpMiniBtn.ContentDescription = L.T("增大字号");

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
        var accent = number is { } n ? AndroidTokenHelpers.SpeakerColor(appContext, n) : ColorPrimary;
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
            accentStripBg.SetCornerRadius(999 * dp);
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
                speakerBadgeBg.SetCornerRadius(999 * dp);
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

    private SafeBounds GetSafeDisplayBounds()
    {
        var metrics = appContext.Resources!.DisplayMetrics!;
        var dp = metrics.Density;
        if (OperatingSystem.IsAndroidVersionAtLeast(30) && windowManager != null)
        {
            try
            {
                var wm = windowManager.CurrentWindowMetrics;
                var bounds = wm.Bounds;
                var insets = wm.WindowInsets.GetInsetsIgnoringVisibility(
                    WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
                return new SafeBounds(
                    bounds.Width(),
                    bounds.Height(),
                    insets.Left,
                    insets.Top,
                    insets.Right,
                    insets.Bottom,
                    dp);
            }
            catch { }
        }
        return new SafeBounds(
            metrics.WidthPixels,
            metrics.HeightPixels,
            0,
            GetStatusBarHeightFallback(dp),
            0,
            0,
            dp);
    }

    private int GetStatusBarHeightFallback(float dp)
    {
        var res = appContext.Resources;
        if (res != null)
        {
            var id = res.GetIdentifier("status_bar_height", "dimen", "android");
            if (id > 0) return res.GetDimensionPixelSize(id);
        }
        return (int)Math.Round(24 * dp);
    }

    private static int ComputeOverlayWidthPx(SafeBounds safe)
    {
        var dp = safe.Density;
        var usableWidth = Math.Max(1, safe.ScreenWidth - safe.SafeLeft - safe.SafeRight);
        var marginPx = (int)Math.Round(20 * dp);
        var maxWidthPx = (int)Math.Round(440 * dp);
        return Math.Max(1, Math.Min(usableWidth - marginPx, maxWidthPx));
    }

    private void OnOverlayLayoutSizeChanged()
    {
        if (overlayView == null) return;
        overlayView.Post(() => ApplyLayoutBounds(persistIfChanged: false));
    }

    private void ApplyLayoutBounds(bool persistIfChanged = false)
    {
        if (overlayView == null || layoutParams == null || windowManager == null) return;
        var safe = GetSafeDisplayBounds();
        var widthPx = ComputeOverlayWidthPx(safe);
        var viewH = overlayView.Height > 0 ? overlayView.Height : (int)Math.Round(112 * safe.Density);
        var horizInset = Math.Max(safe.SafeLeft, safe.SafeRight);
        var maxX = Math.Max(0, (safe.ScreenWidth - widthPx) / 2 - horizInset);
        var minY = safe.SafeTop;
        var maxY = Math.Max(0, safe.ScreenHeight - safe.SafeBottom - viewH - minY);

        var nextX = Math.Clamp(layoutParams.X, -maxX, maxX);
        var nextY = layoutParams.Y - minY;
        nextY = minY + Math.Clamp(nextY, 0, maxY);

        var changed = layoutParams.Width != widthPx || layoutParams.X != nextX || layoutParams.Y != nextY;
        layoutParams.Width = widthPx;
        layoutParams.X = nextX;
        layoutParams.Y = nextY;

        if (changed)
        {
            try { windowManager.UpdateViewLayout(overlayView, layoutParams); } catch { }
            if (persistIfChanged) SavePositionPreferences(nextX, nextY);
        }
    }

    private void ShowOverlay()
    {
        if (windowManager == null || overlayView != null) return;
        View? createdShell = null;
        var addedToWindow = false;
        try
        {
            var safe = GetSafeDisplayBounds();
            var dp = safe.Density;
            int Dp(float v) => (int)Math.Round(v * dp);

            var shell = new LinearLayout(appContext) { Orientation = Orientation.Vertical, Clickable = true, Elevation = 10 * dp };
            createdShell = shell;
            overlayBg = new GradientDrawable();
            overlayBg.SetShape(ShapeType.Rectangle);
            overlayBg.SetCornerRadius(12 * dp);
            overlayBg.SetColor(new Color(ColorOverlayBg));
            overlayBg.SetStroke(Math.Max(1, Dp(1)), new Color(ColorOverlayBorder));
            shell.Background = overlayBg;
            topHighlight = new View(appContext) { LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Math.Max(1, Dp(1))) };
            topHighlight.SetBackgroundColor(new Color(ColorTopHighlight));
            shell.AddView(topHighlight);
            var row = new LinearLayout(appContext) { Orientation = Orientation.Horizontal, LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) };
            row.SetPadding(Dp(6), Dp(7), Dp(8), Dp(10));
            shell.AddView(row);

            accentStrip = new View(appContext) { LayoutParameters = new LinearLayout.LayoutParams(Dp(4), ViewGroup.LayoutParams.MatchParent) { RightMargin = Dp(8) } };
            accentStripBg = new GradientDrawable();
            accentStripBg.SetShape(ShapeType.Rectangle);
            accentStripBg.SetCornerRadius(999 * dp);
            accentStrip.Background = accentStripBg;
            row.AddView(accentStrip);

            var card = new LinearLayout(appContext)
            {
                Orientation = Orientation.Vertical,
                LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
            };

            // Top bar: speaker pill badge + live status + 4 spacious quick controls (mic, pause, more, close)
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
            speakerBadge.SetPadding(Dp(7), Dp(3), Dp(8), Dp(3));
            speakerBadgeBg = new GradientDrawable();
            speakerBadgeBg.SetShape(ShapeType.Rectangle);
            speakerBadgeBg.SetCornerRadius(999 * dp);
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
            speakerText.SetMaxWidth(Dp(110));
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
            TextView MakeTopBtn(string text, string contentDescription, Action onClick)
            {
                var tv = new TextView(appContext)
                {
                    Text = text,
                    TextSize = 13.5f,
                    Clickable = true,
                    Focusable = false,
                    Gravity = GravityFlags.Center,
                    ContentDescription = contentDescription,
                    LayoutParameters = new LinearLayout.LayoutParams(Dp(MinTouchWidthDp), Dp(MinTouchHeightDp))
                    {
                        LeftMargin = Dp(2),
                    },
                };
                tv.SetMinWidth(Dp(MinTouchWidthDp));
                tv.SetMinHeight(Dp(MinTouchHeightDp));
                tv.SetTextColor(new Color(ColorIconMuted));
                tv.Click += (_, _) => onClick();
                miniBtns.Add(tv);
                return tv;
            }

            micMiniBtn = MakeTopBtn("", L.T("闭麦"), () => model.ToggleMicMuted());
            pauseMiniBtn = MakeTopBtn("", L.T("暂停"), () => model.TogglePaused());
            moreMiniBtn = MakeTopBtn("", L.T("更多调节"), ToggleToolsRow);
            closeMiniBtn = MakeTopBtn("×", L.T("关闭悬浮字幕"), HideForSession);
            bar.AddView(micMiniBtn);
            bar.AddView(pauseMiniBtn);
            bar.AddView(moreMiniBtn);
            bar.AddView(closeMiniBtn);
            card.AddView(bar);

            // Collapsible secondary adjustment strip: opacity, A-, A+
            toolsRow = new LinearLayout(appContext)
            {
                Orientation = Orientation.Horizontal,
                Visibility = toolsExpanded ? ViewStates.Visible : ViewStates.Gone,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                {
                    TopMargin = Dp(6),
                },
            };
            toolsRow.SetGravity(GravityFlags.CenterVertical);
            toolsRow.SetPadding(Dp(4), Dp(2), Dp(4), Dp(2));
            toolsRowBg = new GradientDrawable();
            toolsRowBg.SetShape(ShapeType.Rectangle);
            toolsRowBg.SetCornerRadius(8 * dp);
            toolsRowBg.SetColor(new Color(ColorBadgeBg));
            toolsRowBg.SetStroke(Math.Max(1, Dp(1)), new Color(ColorBadgeBorder));
            toolsRow.Background = toolsRowBg;

            TextView MakeToolBtn(string text, string contentDescription, Action onClick)
            {
                var tv = new TextView(appContext)
                {
                    Text = text,
                    TextSize = 12.5f,
                    Clickable = true,
                    Focusable = false,
                    Gravity = GravityFlags.Center,
                    ContentDescription = contentDescription,
                    LayoutParameters = new LinearLayout.LayoutParams(0, Dp(MinTouchHeightDp), 1f),
                };
                tv.SetMinWidth(Dp(MinTouchWidthDp));
                tv.SetMinHeight(Dp(MinTouchHeightDp));
                tv.SetTextColor(new Color(ColorIconMuted));
                tv.Click += (_, _) => onClick();
                miniBtns.Add(tv);
                return tv;
            }

            opacityMiniBtn = MakeToolBtn("", L.T("调节透明度"), CycleOpacity);
            fontDownMiniBtn = MakeToolBtn("A-", L.T("减小字号"), () => AdjustFont(-1.5f));
            fontUpMiniBtn = MakeToolBtn("A+", L.T("增大字号"), () => AdjustFont(+1.5f));
            toolsRow.AddView(opacityMiniBtn);
            toolsRow.AddView(fontDownMiniBtn);
            toolsRow.AddView(fontUpMiniBtn);
            card.AddView(toolsRow);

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

            row.AddView(card);

            var widthPx = ComputeOverlayWidthPx(safe);
            var estHeight = Dp(112);
            var horizInset = Math.Max(safe.SafeLeft, safe.SafeRight);
            var maxX = Math.Max(0, (safe.ScreenWidth - widthPx) / 2 - horizInset);
            var minY = safe.SafeTop;
            var maxY = Math.Max(0, safe.ScreenHeight - safe.SafeBottom - estHeight - minY);
            var initX = Math.Clamp(savedX ?? 0, -maxX, maxX);
            var initY = minY + Math.Clamp((savedY ?? Math.Max(minY, Dp(76))) - minY, 0, maxY);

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
                X = initX,
                Y = initY,
            };

            shell.Alpha = (float)AppSettings.ClampOpacity(model.Settings.OverlayOpacity);
            var touchSlop = ViewConfiguration.Get(appContext)?.ScaledTouchSlop ?? Dp(8);
            shell.SetOnTouchListener(new DragListener(windowManager, shell, layoutParams, touchSlop, GetSafeDisplayBounds, SavePositionPreferences));
            windowManager.AddView(shell, layoutParams);
            addedToWindow = true;
            overlayView = shell;

            layoutChangeListener = new OverlayLayoutChangeListener(this);
            shell.AddOnLayoutChangeListener(layoutChangeListener);

            configCallbacks = new OverlayConfigCallbacks(this);
            appContext.RegisterComponentCallbacks(configCallbacks);

            ApplyOpacity();
            RenderHeaderControlsAndState();
            if (!model.IsPaused && model.CurrentSubtitle is { } current) OnSubtitle(current);
        }
        catch (Exception ex)
        {
            Log.Debug($"overlay: show failed ({ex.GetType().Name})");
            if (configCallbacks != null)
            {
                try { appContext.UnregisterComponentCallbacks(configCallbacks); } catch { }
                try { configCallbacks.Dispose(); } catch { }
                configCallbacks = null;
            }
            if (createdShell != null)
            {
                if (layoutChangeListener != null)
                {
                    try { createdShell.RemoveOnLayoutChangeListener(layoutChangeListener); } catch { }
                    try { layoutChangeListener.Dispose(); } catch { }
                    layoutChangeListener = null;
                }
                try { createdShell.SetOnTouchListener(null); } catch { }
                if (addedToWindow)
                {
                    try { windowManager.RemoveViewImmediate(createdShell); }
                    catch
                    {
                        try { windowManager.RemoveView(createdShell); } catch { }
                    }
                }
            }
            ClearOverlayViewRefs();
            return;
        }

        VisibilityChanged?.Invoke();
    }

    private void ClearOverlayViewRefs()
    {
        overlayView = null;
        topHighlight = null;
        accentStrip = null;
        speakerBadge = null;
        speakerDot = null;
        toolsRow = null;
        overlayBg = null;
        accentStripBg = null;
        speakerBadgeBg = null;
        speakerDotBg = null;
        toolsRowBg = null;
        speakerText = null;
        statusText = null;
        micMiniBtn = null;
        pauseMiniBtn = null;
        moreMiniBtn = null;
        closeMiniBtn = null;
        opacityMiniBtn = null;
        fontDownMiniBtn = null;
        fontUpMiniBtn = null;
        miniBtns.Clear();
        layoutParams = null;
        primaryText = null;
        secondaryText = null;
    }

    private void AdjustFont(float delta)
    {
        fontOffset = Math.Clamp(fontOffset + delta, MinFontSp - DefaultFontSp, MaxFontSp - DefaultFontSp);
        fontSp = Math.Clamp(DefaultFontSp + fontOffset, MinFontSp, MaxFontSp);
        if (primaryText != null) primaryText.TextSize = fontSp;
        if (secondaryText != null) secondaryText.TextSize = Math.Max(11f, fontSp - 2.5f);
        SaveFontPreferences();
    }

    private void HideOverlay()
    {
        if (configCallbacks != null)
        {
            try { appContext.UnregisterComponentCallbacks(configCallbacks); } catch { }
            try { configCallbacks.Dispose(); } catch { }
            configCallbacks = null;
        }
        if (overlayView == null) return;
        var viewToRemove = overlayView;
        overlayView = null;
        if (layoutChangeListener != null)
        {
            try { viewToRemove.RemoveOnLayoutChangeListener(layoutChangeListener); } catch { }
            try { layoutChangeListener.Dispose(); } catch { }
            layoutChangeListener = null;
        }
        try { viewToRemove.SetOnTouchListener(null); } catch { }
        try { windowManager?.RemoveViewImmediate(viewToRemove); }
        catch
        {
            try { windowManager?.RemoveView(viewToRemove); } catch { }
        }
        ClearOverlayViewRefs();
        VisibilityChanged?.Invoke();
    }

    private static string Tail(string text, int maxChars)
    {
        var clean = text.Trim();
        return clean.Length <= maxChars ? clean : "…" + clean[^maxChars..];
    }

    private sealed class OverlayConfigCallbacks(FloatingSubtitleOverlay owner)
        : Java.Lang.Object, IComponentCallbacks
    {
        public void OnConfigurationChanged(Configuration newConfig) =>
            owner.OnConfigurationChanged(newConfig);

        public void OnLowMemory() { }
    }

    private sealed class OverlayLayoutChangeListener(FloatingSubtitleOverlay owner)
        : Java.Lang.Object, View.IOnLayoutChangeListener
    {
        public void OnLayoutChange(
            View? v,
            int left,
            int top,
            int right,
            int bottom,
            int oldLeft,
            int oldTop,
            int oldRight,
            int oldBottom)
        {
            if ((bottom - top) != (oldBottom - oldTop) || (right - left) != (oldRight - oldLeft))
                owner.OnOverlayLayoutSizeChanged();
        }
    }

    private sealed class DragListener(
        IWindowManager wm,
        View view,
        WindowManagerLayoutParams lp,
        int touchSlop,
        Func<SafeBounds> getSafeBounds,
        Action<int, int> onDragEnded)
        : Java.Lang.Object, View.IOnTouchListener
    {
        private readonly int touchSlopSq = touchSlop * touchSlop;
        private int startX, startY;
        private float touchX, touchY;
        private bool dragging;

        public bool OnTouch(View? v, MotionEvent? e)
        {
            if (e == null) return false;
            switch (e.ActionMasked)
            {
                case MotionEventActions.Down:
                    dragging = false;
                    startX = lp.X;
                    startY = lp.Y;
                    touchX = e.RawX;
                    touchY = e.RawY;
                    // Consume ACTION_DOWN on non-button regions so Android continues delivering ACTION_MOVE/UP.
                    return true;
                case MotionEventActions.Move:
                    var dx = e.RawX - touchX;
                    var dy = e.RawY - touchY;
                    if (!dragging && (dx * dx + dy * dy) < touchSlopSq)
                        return true;
                    dragging = true;
                    var safe = getSafeBounds();
                    var viewW = view.Width > 0 ? view.Width : lp.Width;
                    var viewH = view.Height > 0 ? view.Height : 0;
                    var horizInset = Math.Max(safe.SafeLeft, safe.SafeRight);
                    var maxX = Math.Max(0, (safe.ScreenWidth - viewW) / 2 - horizInset);
                    var minY = safe.SafeTop;
                    var maxY = Math.Max(0, safe.ScreenHeight - safe.SafeBottom - viewH - minY);
                    var nextX = startX + (int)dx;
                    var nextY = startY + (int)dy - minY;
                    nextX = Math.Clamp(nextX, -maxX, maxX);
                    nextY = minY + Math.Clamp(nextY, 0, maxY);
                    lp.X = nextX;
                    lp.Y = nextY;
                    try { wm.UpdateViewLayout(view, lp); } catch { }
                    return true;
                case MotionEventActions.Up:
                case MotionEventActions.Cancel:
                    var wasDragging = dragging;
                    dragging = false;
                    if (wasDragging) onDragEnded(lp.X, lp.Y);
                    return true;
                default:
                    return false;
            }
        }
    }
}

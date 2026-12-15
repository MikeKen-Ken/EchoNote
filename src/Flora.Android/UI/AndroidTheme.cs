using Android.App;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using AndroidX.AppCompat.App;
using AndroidX.Core.Content;
using AndroidX.Core.View;
using Flora.Localization;

namespace Flora.App.UI;

/// Central DayNight theme helper for Android UI views, overlays, and Activities.
public static class AndroidTheme
{
    public static ThemeMode CurrentMode { get; private set; } = ThemeMode.System;

    public static void Apply(ThemeMode mode)
    {
        CurrentMode = mode;
        AppCompatDelegate.DefaultNightMode = mode switch
        {
            ThemeMode.Light => AppCompatDelegate.ModeNightNo,
            ThemeMode.Dark => AppCompatDelegate.ModeNightYes,
            _ => AppCompatDelegate.ModeNightFollowSystem,
        };
    }

    public static bool IsDark(Context context)
    {
        if (CurrentMode == ThemeMode.Dark) return true;
        if (CurrentMode == ThemeMode.Light) return false;
        var mask = context.Resources?.Configuration?.UiMode & UiMode.NightMask;
        return mask == UiMode.NightYes;
    }

    public static int ColorOf(Context context, int colorResId) =>
        ContextCompat.GetColor(context, colorResId);

    public static Color ArgbColorOf(Context context, int colorResId) =>
        new(ColorOf(context, colorResId));

    public static string ThemeLabel(ThemeMode mode) => mode switch
    {
        ThemeMode.Light => L.T("浅色"),
        ThemeMode.Dark => L.T("深色"),
        _ => L.T("跟随系统"),
    };

    public static string ThemeBadgeGlyph(ThemeMode mode) => mode switch
    {
        ThemeMode.Light => "☀",
        ThemeMode.Dark => "☾",
        _ => "◐",
    };

    public static void ApplyStatusBar(Activity activity, int colorResId = Resource.Color.flora_surface)
    {
        if (activity.Window is not { } window) return;
        if (!OperatingSystem.IsAndroidVersionAtLeast(35))
        {
#pragma warning disable CA1422
            window.SetStatusBarColor(ArgbColorOf(activity, colorResId));
#pragma warning restore CA1422
        }
        if (WindowCompat.GetInsetsController(window, window.DecorView) is { } controller)
            controller.AppearanceLightStatusBars = !IsDark(activity);
    }
}

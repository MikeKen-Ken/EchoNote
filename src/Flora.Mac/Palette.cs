using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Flora.Localization;

namespace Flora.Mac;

/// The product name shown to users (the same rule as on Windows).
public static class Brand
{
    public static string Name => L.T("拾声 · EchoNote");
    public static string Tagline => L.T("会议实时字幕与纪要");
}

/// 拾声's dynamic colours (matching the Windows app's Theme.cs), for code-built views.
/// Uses mutable SolidColorBrush instances so switching Light / Dark / System updates every open window live.
public static class Palette
{
    public static readonly SolidColorBrush Ground = Mutable(0xF5, 0xF6, 0xFA);
    public static readonly SolidColorBrush Surface = Mutable(0xFF, 0xFF, 0xFF);
    public static readonly SolidColorBrush SurfaceAlt = Mutable(0xF0, 0xF1, 0xF6);
    public static readonly SolidColorBrush SurfaceHover = Mutable(0xEC, 0xEE, 0xF5);
    public static readonly SolidColorBrush SurfacePressed = Mutable(0xE2, 0xE5, 0xF0);
    public static readonly SolidColorBrush FieldBg = Mutable(0xF7, 0xF8, 0xFB);
    public static readonly SolidColorBrush PopupBg = Mutable(0xFF, 0xFF, 0xFF);

    public static readonly SolidColorBrush Ink = Mutable(0x1E, 0x22, 0x35);
    public static readonly SolidColorBrush InkStrong = Mutable(0x11, 0x13, 0x20);
    public static readonly SolidColorBrush Grey = Mutable(0x64, 0x6B, 0x80);
    public static readonly SolidColorBrush Grey2 = Mutable(0x9A, 0xA1, 0xB2);
    public static readonly SolidColorBrush Line = Mutable(0xE3, 0xE6, 0xEE);
    public static readonly SolidColorBrush LineStrong = Mutable(0xCD, 0xD2, 0xDE);

    public static readonly SolidColorBrush Primary = Mutable(0x4F, 0x5B, 0xD5);
    public static readonly SolidColorBrush PrimaryBtnBg = Mutable(0x4F, 0x5B, 0xD5);
    public static readonly SolidColorBrush PrimarySoft = Mutable(0xEC, 0xEE, 0xFC);
    public static readonly SolidColorBrush PrimarySoftBorder = Mutable(0xD5, 0xDA, 0xFA);
    public static readonly SolidColorBrush OnAir = Mutable(0x22, 0xB0, 0x7D);
    public static readonly SolidColorBrush OnAirSoft = Mutable(0xED, 0xF9, 0xF3);
    public static readonly SolidColorBrush OnAirBorder = Mutable(0xCB, 0xEE, 0xDD);
    public static readonly SolidColorBrush Warn = Mutable(0xD9, 0x82, 0x2B);
    public static readonly SolidColorBrush WarnBg = Mutable(0xFE, 0xF6, 0xEA);
    public static readonly SolidColorBrush WarnBorder = Mutable(0xF5, 0xDE, 0xB3);
    public static readonly SolidColorBrush WarnText = Mutable(0xA6, 0x60, 0x14);
    public static readonly SolidColorBrush Danger = Mutable(0xE5, 0x48, 0x4D);
    public static readonly SolidColorBrush DangerBg = Mutable(0xFF, 0xF1, 0xF1);
    public static readonly SolidColorBrush DangerBorder = Mutable(0xF6, 0xB9, 0xBB);

    public static readonly SolidColorBrush SubtitleBg = Mutable(0xF2, 0xFF, 0xFF, 0xFF);
    public static readonly SolidColorBrush SubtitleBorder = Mutable(0xDC, 0xE0, 0xEB);

    public static readonly SolidColorBrush Night = Mutable(0xFF, 0xFF, 0xFF);
    public static readonly SolidColorBrush NightText = Mutable(0x1E, 0x22, 0x35);
    public static readonly SolidColorBrush NightMuted = Mutable(0x64, 0x6B, 0x80);
    public static readonly SolidColorBrush NightFaint = Mutable(0x9A, 0xA1, 0xB2);
    public static readonly SolidColorBrush NightBorder = Mutable(0xE3, 0xE6, 0xEE);
    public static readonly SolidColorBrush NightRaised = Mutable(0xF0, 0xF1, 0xF6);
    public static readonly SolidColorBrush NightPill = Mutable(0xEC, 0xEE, 0xF5);
    public static readonly SolidColorBrush NightPopupBg = Mutable(0xFF, 0xFF, 0xFF);
    public static readonly SolidColorBrush ToastBg = Mutable(0xF5, 0xFF, 0xFF, 0xFF);

    public static readonly SolidColorBrush LiveDot = Mutable(0xE5, 0x48, 0x4D);
    public static readonly SolidColorBrush MicOff = Mutable(0xE5, 0x48, 0x4D);
    public static readonly SolidColorBrush PauseFill = Mutable(0xFE, 0xF6, 0xEA);
    public static readonly SolidColorBrush PauseText = Mutable(0xA6, 0x60, 0x14);
    public static readonly SolidColorBrush PauseDot = Mutable(0xD9, 0x82, 0x2B);
    public static readonly SolidColorBrush StarGold = Mutable(0xD9, 0x82, 0x2B);
    public static readonly SolidColorBrush SearchHighlight = Mutable(0xFF, 0xEA, 0x79);
    public static readonly IBrush White = Brushes.White;

    public static ThemeMode Mode { get; private set; } = ThemeMode.System;
    public static bool IsDark { get; private set; }
    public static event Action? ThemeChanged;

    private static bool initialized;

    /// 发言人 1, 2…: told apart at a glance, readable on both light and dark panels.
    private static readonly IBrush[] Speakers =
    [
        Solid(0x5B, 0x8D, 0xEF), Solid(0x2F, 0xB3, 0x8A), Solid(0xB0, 0x7C, 0xE8),
        Solid(0xE0, 0x9B, 0x3D), Solid(0x3B, 0xB4, 0xC9), Solid(0xE0, 0x6C, 0x9A),
    ];

    public static IBrush Speaker(int number) => Speakers[(Math.Max(1, number) - 1) % Speakers.Length];

    public static string ThemeLabel(ThemeMode mode) => mode switch
    {
        ThemeMode.Light => L.T("浅色"),
        ThemeMode.Dark => L.T("深色"),
        _ => L.T("跟随系统"),
    };

    public static void Init(ThemeMode mode)
    {
        if (!initialized && Application.Current is { } app)
        {
            initialized = true;
            app.ActualThemeVariantChanged += (_, _) =>
            {
                if (Mode == ThemeMode.System) SyncFromApplication();
            };
        }
        Apply(mode);
    }

    public static void Apply(ThemeMode mode)
    {
        Mode = mode;
        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = mode switch
            {
                ThemeMode.Light => ThemeVariant.Light,
                ThemeMode.Dark => ThemeVariant.Dark,
                _ => ThemeVariant.Default,
            };
        }
        SyncFromApplication();
    }

    private static void SyncFromApplication()
    {
        var dark = Mode == ThemeMode.Dark ||
                   (Mode == ThemeMode.System && Application.Current?.ActualThemeVariant == ThemeVariant.Dark);
        IsDark = dark;

        void UpdateBrushes()
        {
            Ground.Color = dark ? C(0x12, 0x14, 0x1E) : C(0xF5, 0xF6, 0xFA);
            Surface.Color = dark ? C(0x1B, 0x1E, 0x2B) : C(0xFF, 0xFF, 0xFF);
            SurfaceAlt.Color = dark ? C(0x25, 0x29, 0x39) : C(0xF0, 0xF1, 0xF6);
            SurfaceHover.Color = dark ? C(0x2C, 0x31, 0x48) : C(0xEC, 0xEE, 0xF5);
            SurfacePressed.Color = dark ? C(0x35, 0x3B, 0x55) : C(0xE2, 0xE5, 0xF0);
            FieldBg.Color = dark ? C(0x25, 0x29, 0x39) : C(0xF7, 0xF8, 0xFB);
            PopupBg.Color = dark ? C(0x1F, 0x23, 0x33) : C(0xFF, 0xFF, 0xFF);

            Ink.Color = dark ? C(0xE8, 0xEA, 0xF2) : C(0x1E, 0x22, 0x35);
            InkStrong.Color = dark ? C(0xFF, 0xFF, 0xFF) : C(0x11, 0x13, 0x20);
            Grey.Color = dark ? C(0x9A, 0xA0, 0xB4) : C(0x64, 0x6B, 0x80);
            Grey2.Color = dark ? C(0x94, 0x9B, 0xB3) : C(0x9A, 0xA1, 0xB2);
            Line.Color = dark ? C(0x2E, 0x33, 0x46) : C(0xE3, 0xE6, 0xEE);
            LineStrong.Color = dark ? C(0x3D, 0x44, 0x5E) : C(0xCD, 0xD2, 0xDE);

            Primary.Color = dark ? C(0x6C, 0x7B, 0xFF) : C(0x4F, 0x5B, 0xD5);
            PrimaryBtnBg.Color = dark ? C(0x58, 0x65, 0xE8) : C(0x4F, 0x5B, 0xD5);
            PrimarySoft.Color = dark ? C(0x25, 0x2B, 0x4A) : C(0xEC, 0xEE, 0xFC);
            PrimarySoftBorder.Color = dark ? C(0x3A, 0x43, 0x70) : C(0xD5, 0xDA, 0xFA);
            OnAir.Color = dark ? C(0x25, 0xC1, 0x8A) : C(0x22, 0xB0, 0x7D);
            OnAirSoft.Color = dark ? C(0x1B, 0x33, 0x2B) : C(0xED, 0xF9, 0xF3);
            OnAirBorder.Color = dark ? C(0x2D, 0x58, 0x49) : C(0xCB, 0xEE, 0xDD);
            Warn.Color = dark ? C(0xE6, 0xA2, 0x3C) : C(0xD9, 0x82, 0x2B);
            WarnBg.Color = dark ? C(0x3A, 0x2F, 0x22) : C(0xFE, 0xF6, 0xEA);
            WarnBorder.Color = dark ? C(0x5E, 0x49, 0x2E) : C(0xF5, 0xDE, 0xB3);
            WarnText.Color = dark ? C(0xF3, 0xC9, 0x95) : C(0xA6, 0x60, 0x14);
            Danger.Color = dark ? C(0xF2, 0x63, 0x68) : C(0xE5, 0x48, 0x4D);
            DangerBg.Color = dark ? C(0x3B, 0x20, 0x26) : C(0xFF, 0xF1, 0xF1);
            DangerBorder.Color = dark ? C(0x6E, 0x32, 0x3B) : C(0xF6, 0xB9, 0xBB);

            SubtitleBg.Color = dark ? Color.FromArgb(0xEB, 0x11, 0x13, 0x20) : Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF);
            SubtitleBorder.Color = dark ? C(0x3A, 0x3F, 0x55) : C(0xDC, 0xE0, 0xEB);

            Night.Color = dark ? C(0x1B, 0x1E, 0x2B) : C(0xFF, 0xFF, 0xFF);
            NightText.Color = dark ? C(0xE8, 0xEA, 0xF2) : C(0x1E, 0x22, 0x35);
            NightMuted.Color = dark ? C(0x8E, 0x94, 0xA8) : C(0x64, 0x6B, 0x80);
            NightFaint.Color = dark ? C(0x94, 0x9B, 0xB3) : C(0x9A, 0xA1, 0xB2);
            NightBorder.Color = dark ? C(0x2E, 0x33, 0x46) : C(0xE3, 0xE6, 0xEE);
            NightRaised.Color = dark ? C(0x25, 0x29, 0x39) : C(0xF0, 0xF1, 0xF6);
            NightPill.Color = dark ? C(0x2C, 0x31, 0x48) : C(0xEC, 0xEE, 0xF5);
            NightPopupBg.Color = dark ? C(0x1F, 0x23, 0x33) : C(0xFF, 0xFF, 0xFF);
            ToastBg.Color = dark ? Color.FromArgb(0xF2, 0x1B, 0x1E, 0x2B) : Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF);

            LiveDot.Color = dark ? C(0xFF, 0x5C, 0x6C) : C(0xE5, 0x48, 0x4D);
            MicOff.Color = dark ? C(0xFF, 0x6B, 0x78) : C(0xE5, 0x48, 0x4D);
            PauseFill.Color = dark ? C(0x3A, 0x2F, 0x22) : C(0xFE, 0xF6, 0xEA);
            PauseText.Color = dark ? C(0xF3, 0xC9, 0x95) : C(0xA6, 0x60, 0x14);
            PauseDot.Color = dark ? C(0xE6, 0xA2, 0x3C) : C(0xD9, 0x82, 0x2B);
            StarGold.Color = dark ? C(0xF5, 0xBF, 0x4F) : C(0xD9, 0x82, 0x2B);
            SearchHighlight.Color = dark ? C(0x9C, 0x7B, 0x1E) : C(0xFF, 0xEA, 0x79);

            ThemeChanged?.Invoke();
        }

        if (Dispatcher.UIThread.CheckAccess()) UpdateBrushes();
        else Dispatcher.UIThread.Post(UpdateBrushes);
    }

    private static Color C(byte r, byte g, byte b) => Color.FromRgb(r, g, b);
    private static SolidColorBrush Mutable(byte r, byte g, byte b, byte a = 0xFF) => new(Color.FromArgb(a, r, g, b));
    public static IBrush Solid(byte r, byte g, byte b, byte a = 0xFF) => new SolidColorBrush(Color.FromArgb(a, r, g, b));
}

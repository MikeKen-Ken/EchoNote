using Flora.Localization;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Media;

namespace Flora.App;

/// Central dynamic colour palette shared across XAML ({DynamicResource ...}) and code-built views.
/// Brushes are mutable on the UI thread (never frozen) so switching Light / Dark / System updates every open window live.
public static class Theme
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
    public static readonly SolidColorBrush OnAirBtnBg = Mutable(0x16, 0x85, 0x5E);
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

    // Live panel & floating subtitle semantic brushes (follow the active theme just like normal windows).
    public static readonly SolidColorBrush Night = Mutable(0xFF, 0xFF, 0xFF);
    public static readonly SolidColorBrush NightRaised = Mutable(0xF0, 0xF1, 0xF6);
    public static readonly SolidColorBrush NightText = Mutable(0x1E, 0x22, 0x35);
    public static readonly SolidColorBrush NightMuted = Mutable(0x64, 0x6B, 0x80);
    public static readonly SolidColorBrush NightFaint = Mutable(0x9A, 0xA1, 0xB2);
    public static readonly SolidColorBrush NightBorder = Mutable(0xE3, 0xE6, 0xEE);
    public static readonly SolidColorBrush NightHover = Mutable(0xEC, 0xEE, 0xF5);
    public static readonly SolidColorBrush NightPressed = Mutable(0xE2, 0xE5, 0xF0);
    public static readonly SolidColorBrush NightPopupBg = Mutable(0xFF, 0xFF, 0xFF);
    public static readonly SolidColorBrush NightPill = Mutable(0xEC, 0xEE, 0xF5);

    public static readonly SolidColorBrush ScrollThumb = Mutable(0xA9, 0xAF, 0xBF);
    public static readonly SolidColorBrush NightScrollThumb = Mutable(0xA9, 0xAF, 0xBF);
    public static readonly SolidColorBrush SwitchTrackOff = Mutable(0xCD, 0xD2, 0xDE);
    public static readonly SolidColorBrush FocusRing = Mutable(0xE4, 0xE7, 0xFA);
    public static readonly SolidColorBrush SearchHighlight = Mutable(0xFF, 0xEA, 0x79);
    public static readonly SolidColorBrush SearchHighlightText = Mutable(0x1E, 0x22, 0x35);
    public static readonly SolidColorBrush StarGold = Mutable(0xD9, 0x82, 0x2B);
    public static readonly SolidColorBrush ScrimBg = Mutable(0x88, 0x11, 0x13, 0x20);

    public static System.Windows.Media.Effects.DropShadowEffect CreateCardShadow(double blur = 24, double depth = 4, double opacity = 0.18) => new()
    {
        BlurRadius = blur,
        ShadowDepth = depth,
        Opacity = IsDark ? Math.Min(0.55, opacity * 2.1) : opacity,
        Color = IsDark ? Color.FromRgb(0x05, 0x07, 0x0D) : Color.FromRgb(0x0D, 0x10, 0x20),
    };

    public static ThemeMode Mode { get; private set; } = ThemeMode.System;
    public static bool IsDark { get; private set; }
    public static event Action? Changed;

    private static bool initialized;

    /// 发言人 1, 2…: told apart at a glance, readable on both light and dark panels.
    private static readonly Brush[] Speakers =
    [
        Frozen(0x5B, 0x8D, 0xEF), Frozen(0x2F, 0xB3, 0x8A), Frozen(0xB0, 0x7C, 0xE8),
        Frozen(0xE0, 0x9B, 0x3D), Frozen(0x3B, 0xB4, 0xC9), Frozen(0xE0, 0x6C, 0x9A),
    ];

    public static Brush Speaker(int number) => Speakers[(Math.Max(1, number) - 1) % Speakers.Length];

    public static string ThemeLabel(ThemeMode mode) => mode switch
    {
        ThemeMode.Light => L.T("浅色"),
        ThemeMode.Dark => L.T("深色"),
        _ => L.T("跟随系统"),
    };

    public static string ThemeGlyph(ThemeMode mode) => mode switch
    {
        ThemeMode.Light => "\uE706",
        ThemeMode.Dark => "\uE708",
        _ => "\uE7F4",
    };

    public static void Init(ThemeMode mode)
    {
        if (!initialized)
        {
            initialized = true;
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
                new RoutedEventHandler((sender, _) => { if (sender is Window w) Native.SetDarkTitleBar(w, IsDark); }));
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        }
        Apply(mode);
    }

    public static void Shutdown()
    {
        if (!initialized) return;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        initialized = false;
    }

    private static void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General || Mode != ThemeMode.System) return;
        Application.Current?.Dispatcher.BeginInvoke(() => Apply(ThemeMode.System));
    }

    public static void Apply(ThemeMode mode)
    {
        Mode = mode;
        var dark = mode == ThemeMode.Dark || (mode == ThemeMode.System && Native.IsSystemDark());
        IsDark = dark;

        Set(Ground, dark ? C(0x12, 0x14, 0x1E) : C(0xF5, 0xF6, 0xFA));
        Set(Surface, dark ? C(0x1B, 0x1E, 0x2B) : C(0xFF, 0xFF, 0xFF));
        Set(SurfaceAlt, dark ? C(0x25, 0x29, 0x39) : C(0xF0, 0xF1, 0xF6));
        Set(SurfaceHover, dark ? C(0x2C, 0x31, 0x48) : C(0xEC, 0xEE, 0xF5));
        Set(SurfacePressed, dark ? C(0x35, 0x3B, 0x55) : C(0xE2, 0xE5, 0xF0));
        Set(FieldBg, dark ? C(0x25, 0x29, 0x39) : C(0xF7, 0xF8, 0xFB));
        Set(PopupBg, dark ? C(0x1F, 0x23, 0x33) : C(0xFF, 0xFF, 0xFF));

        Set(Ink, dark ? C(0xE8, 0xEA, 0xF2) : C(0x1E, 0x22, 0x35));
        Set(InkStrong, dark ? C(0xFF, 0xFF, 0xFF) : C(0x11, 0x13, 0x20));
        Set(Grey, dark ? C(0x9A, 0xA0, 0xB4) : C(0x64, 0x6B, 0x80));
        Set(Grey2, dark ? C(0x94, 0x9B, 0xB3) : C(0x9A, 0xA1, 0xB2));
        Set(Line, dark ? C(0x2E, 0x33, 0x46) : C(0xE3, 0xE6, 0xEE));
        Set(LineStrong, dark ? C(0x3D, 0x44, 0x5E) : C(0xCD, 0xD2, 0xDE));

        Set(Primary, dark ? C(0x6C, 0x7B, 0xFF) : C(0x4F, 0x5B, 0xD5));
        Set(PrimaryBtnBg, dark ? C(0x58, 0x65, 0xE8) : C(0x4F, 0x5B, 0xD5));
        Set(PrimarySoft, dark ? C(0x25, 0x2B, 0x4A) : C(0xEC, 0xEE, 0xFC));
        Set(PrimarySoftBorder, dark ? C(0x3A, 0x43, 0x70) : C(0xD5, 0xDA, 0xFA));
        Set(OnAir, dark ? C(0x25, 0xC1, 0x8A) : C(0x22, 0xB0, 0x7D));
        Set(OnAirBtnBg, dark ? C(0x16, 0x84, 0x5D) : C(0x16, 0x85, 0x5E));
        Set(OnAirSoft, dark ? C(0x1B, 0x33, 0x2B) : C(0xED, 0xF9, 0xF3));
        Set(OnAirBorder, dark ? C(0x2D, 0x58, 0x49) : C(0xCB, 0xEE, 0xDD));
        Set(Warn, dark ? C(0xE6, 0xA2, 0x3C) : C(0xD9, 0x82, 0x2B));
        Set(WarnBg, dark ? C(0x3A, 0x2F, 0x22) : C(0xFE, 0xF6, 0xEA));
        Set(WarnBorder, dark ? C(0x5E, 0x49, 0x2E) : C(0xF5, 0xDE, 0xB3));
        Set(WarnText, dark ? C(0xF3, 0xC9, 0x95) : C(0xA6, 0x60, 0x14));
        Set(Danger, dark ? C(0xF2, 0x63, 0x68) : C(0xE5, 0x48, 0x4D));
        Set(DangerBg, dark ? C(0x3B, 0x20, 0x26) : C(0xFF, 0xF1, 0xF1));
        Set(DangerBorder, dark ? C(0x6E, 0x32, 0x3B) : C(0xF6, 0xB9, 0xBB));

        Set(SubtitleBg, dark ? Color.FromArgb(0xEB, 0x11, 0x13, 0x20) : Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));
        Set(SubtitleBorder, dark ? C(0x3A, 0x3F, 0x55) : C(0xDC, 0xE0, 0xEB));

        Set(Night, dark ? C(0x1B, 0x1E, 0x2B) : C(0xFF, 0xFF, 0xFF));
        Set(NightRaised, dark ? C(0x25, 0x29, 0x39) : C(0xF0, 0xF1, 0xF6));
        Set(NightText, dark ? C(0xE8, 0xEA, 0xF2) : C(0x1E, 0x22, 0x35));
        Set(NightMuted, dark ? C(0x8E, 0x94, 0xA8) : C(0x64, 0x6B, 0x80));
        Set(NightFaint, dark ? C(0x94, 0x9B, 0xB3) : C(0x9A, 0xA1, 0xB2));
        Set(NightBorder, dark ? C(0x2E, 0x33, 0x46) : C(0xE3, 0xE6, 0xEE));
        Set(NightHover, dark ? C(0x2C, 0x31, 0x48) : C(0xEC, 0xEE, 0xF5));
        Set(NightPressed, dark ? C(0x35, 0x3B, 0x55) : C(0xE2, 0xE5, 0xF0));
        Set(NightPopupBg, dark ? C(0x1F, 0x23, 0x33) : C(0xFF, 0xFF, 0xFF));
        Set(NightPill, dark ? C(0x2C, 0x31, 0x48) : C(0xEC, 0xEE, 0xF5));

        Set(ScrollThumb, dark ? C(0x8E, 0x94, 0xA8) : C(0xA9, 0xAF, 0xBF));
        Set(NightScrollThumb, dark ? C(0xC9, 0xCD, 0xDB) : C(0xA9, 0xAF, 0xBF));
        Set(SwitchTrackOff, dark ? C(0x3A, 0x3F, 0x55) : C(0xCD, 0xD2, 0xDE));
        Set(FocusRing, dark ? C(0x33, 0x40, 0x6A) : C(0xE4, 0xE7, 0xFA));
        Set(SearchHighlight, dark ? C(0x9C, 0x7B, 0x1E) : C(0xFF, 0xEA, 0x79));
        Set(SearchHighlightText, dark ? C(0xFF, 0xFF, 0xFF) : C(0x1E, 0x22, 0x35));
        Set(StarGold, dark ? C(0xF5, 0xBF, 0x4F) : C(0xD9, 0x82, 0x2B));
        Set(ScrimBg, dark ? Color.FromArgb(0xB8, 0x0B, 0x0D, 0x16) : Color.FromArgb(0x88, 0x11, 0x13, 0x20));

        if (Application.Current is { } app)
        {
            var r = app.Resources;
            void Put(string key, SolidColorBrush brush) => r[key] = new SolidColorBrush(brush.Color);

            Put("Ground", Ground);
            Put("Surface", Surface);
            Put("SurfaceAlt", SurfaceAlt);
            Put("SurfaceHover", SurfaceHover);
            Put("SurfacePressed", SurfacePressed);
            Put("FieldBg", FieldBg);
            Put("PopupBg", PopupBg);
            Put("Ink", Ink);
            Put("InkStrong", InkStrong);
            Put("Muted", Grey);
            Put("Faint", Grey2);
            Put("Line", Line);
            Put("LineStrong", LineStrong);
            Put("Primary", Primary);
            Put("PrimaryBtnBg", PrimaryBtnBg);
            Put("PrimarySoft", PrimarySoft);
            Put("PrimarySoftBorder", PrimarySoftBorder);
            Put("OnAir", OnAir);
            Put("OnAirBtnBg", OnAirBtnBg);
            Put("OnAirSoft", OnAirSoft);
            Put("OnAirBorder", OnAirBorder);
            Put("Warn", Warn);
            Put("WarnBg", WarnBg);
            Put("WarnBorder", WarnBorder);
            Put("WarnText", WarnText);
            Put("Danger", Danger);
            Put("DangerBg", DangerBg);
            Put("DangerBorder", DangerBorder);
            Put("SubtitleBg", SubtitleBg);
            Put("SubtitleBorder", SubtitleBorder);
            Put("Night", Night);
            Put("NightRaised", NightRaised);
            Put("NightText", NightText);
            Put("NightMuted", NightMuted);
            Put("NightFaint", NightFaint);
            Put("NightBorder", NightBorder);
            Put("NightHover", NightHover);
            Put("NightPressed", NightPressed);
            Put("NightPopupBg", NightPopupBg);
            Put("NightPill", NightPill);
            Put("ScrollThumb", ScrollThumb);
            Put("NightScrollThumb", NightScrollThumb);
            Put("SwitchTrackOff", SwitchTrackOff);
            Put("FocusRing", FocusRing);
            Put("ScrimBg", ScrimBg);

            foreach (Window w in app.Windows) Native.SetDarkTitleBar(w, dark);
        }

        Changed?.Invoke();
    }

    private static Color C(byte r, byte g, byte b) => Color.FromRgb(r, g, b);
    private static void Set(SolidColorBrush b, Color c) => b.Color = c;

    private static SolidColorBrush Mutable(byte r, byte g, byte b) => new(Color.FromRgb(r, g, b));
    private static SolidColorBrush Mutable(byte a, byte r, byte g, byte b) => new(Color.FromArgb(a, r, g, b));

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var x = new SolidColorBrush(Color.FromRgb(r, g, b));
        x.Freeze();
        return x;
    }
}

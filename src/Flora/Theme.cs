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
    public static readonly SolidColorBrush Grey = Mutable(0x47, 0x4E, 0x64);
    public static readonly SolidColorBrush Grey2 = Mutable(0x67, 0x6E, 0x84);
    public static readonly SolidColorBrush Line = Mutable(0xE3, 0xE6, 0xEE);
    public static readonly SolidColorBrush ControlBorder = Mutable(0x83, 0x8B, 0x9E);
    public static readonly SolidColorBrush LineStrong = Mutable(0x83, 0x8B, 0x9E);

    public static readonly SolidColorBrush Primary = Mutable(0x48, 0x54, 0xCC);
    public static readonly SolidColorBrush PrimaryBtnBg = Mutable(0x48, 0x54, 0xCC);
    public static readonly SolidColorBrush PrimaryBtnHover = Mutable(0x3C, 0x47, 0xB8);
    public static readonly SolidColorBrush PrimarySoft = Mutable(0xEC, 0xEE, 0xFC);
    public static readonly SolidColorBrush PrimarySoftBorder = Mutable(0xD5, 0xDA, 0xFA);
    public static readonly SolidColorBrush OnAir = Mutable(0x11, 0x7A, 0x55);
    public static readonly SolidColorBrush OnAirText = Mutable(0x11, 0x7A, 0x55);
    public static readonly SolidColorBrush OnAirBtnBg = Mutable(0x14, 0x7D, 0x58);
    public static readonly SolidColorBrush OnAirBtnHover = Mutable(0x0F, 0x68, 0x49);
    public static readonly SolidColorBrush OnAirSoft = Mutable(0xE8, 0xF7, 0xF0);
    public static readonly SolidColorBrush OnAirBorder = Mutable(0xCB, 0xEE, 0xDD);
    public static readonly SolidColorBrush Warn = Mutable(0x9A, 0x54, 0x0E);
    public static readonly SolidColorBrush WarnBg = Mutable(0xFE, 0xF6, 0xEA);
    public static readonly SolidColorBrush WarnBorder = Mutable(0xF5, 0xDE, 0xB3);
    public static readonly SolidColorBrush WarnText = Mutable(0x9A, 0x54, 0x0E);
    public static readonly SolidColorBrush Danger = Mutable(0xC9, 0x2A, 0x33);
    public static readonly SolidColorBrush DangerText = Mutable(0xC9, 0x2A, 0x33);
    public static readonly SolidColorBrush DangerBtnBg = Mutable(0xC9, 0x2A, 0x33);
    public static readonly SolidColorBrush DangerBtnHover = Mutable(0xAD, 0x21, 0x2A);
    public static readonly SolidColorBrush DangerBg = Mutable(0xFF, 0xF1, 0xF1);
    public static readonly SolidColorBrush DangerBorder = Mutable(0xF6, 0xB9, 0xBB);
    public static readonly SolidColorBrush OnPrimaryText = Mutable(0xFF, 0xFF, 0xFF);
    public static readonly SolidColorBrush SpeakerBadgeForeground = Mutable(0xFF, 0xFF, 0xFF);
    public static readonly SolidColorBrush LiveDot = Mutable(0xE5, 0x48, 0x4D);

    public static readonly SolidColorBrush SubtitleBg = Mutable(0xF2, 0xFF, 0xFF, 0xFF);
    public static readonly SolidColorBrush SubtitleBorder = Mutable(0xDC, 0xE0, 0xEB);
    public static readonly SolidColorBrush SubtitleTopHighlight = Mutable(0xB8, 0xFF, 0xFF, 0xFF);

    // Live panel & floating subtitle semantic brushes (follow the active theme just like normal windows).
    public static readonly SolidColorBrush Night = Mutable(0xFF, 0xFF, 0xFF);
    public static readonly SolidColorBrush NightRaised = Mutable(0xF0, 0xF1, 0xF6);
    public static readonly SolidColorBrush NightText = Mutable(0x1E, 0x22, 0x35);
    public static readonly SolidColorBrush NightMuted = Mutable(0x47, 0x4E, 0x64);
    public static readonly SolidColorBrush NightFaint = Mutable(0x67, 0x6E, 0x84);
    public static readonly SolidColorBrush NightBorder = Mutable(0xE3, 0xE6, 0xEE);
    public static readonly SolidColorBrush NightHover = Mutable(0xEC, 0xEE, 0xF5);
    public static readonly SolidColorBrush NightPressed = Mutable(0xE2, 0xE5, 0xF0);
    public static readonly SolidColorBrush NightPopupBg = Mutable(0xFF, 0xFF, 0xFF);
    public static readonly SolidColorBrush NightPill = Mutable(0xEC, 0xEE, 0xF5);

    public static readonly SolidColorBrush ScrollThumb = Mutable(0x83, 0x8B, 0x9E);
    public static readonly SolidColorBrush NightScrollThumb = Mutable(0x83, 0x8B, 0x9E);
    public static readonly SolidColorBrush SwitchTrackOff = Mutable(0x83, 0x8B, 0x9E);
    public static readonly SolidColorBrush FocusRing = Mutable(0xE4, 0xE7, 0xFA);
    public static readonly SolidColorBrush SearchHighlight = Mutable(0xFF, 0xE6, 0x66);
    public static readonly SolidColorBrush SearchHighlightText = Mutable(0x1E, 0x22, 0x35);
    public static readonly SolidColorBrush StarGold = Mutable(0xB4, 0x69, 0x0E);
    public static readonly SolidColorBrush ScrimBg = Mutable(0x88, 0x11, 0x13, 0x20);
    public static readonly SolidColorBrush SnipScrim = Mutable(0x55, 0x10, 0x13, 0x20);
    public static readonly SolidColorBrush SnipSelection = Mutable(0x22, 0x48, 0x54, 0xCC);
    public static readonly SolidColorBrush SnipHintBg = Mutable(0xE8, 0x1A, 0x1D, 0x29);

    public static readonly SolidColorBrush Speaker1 = Mutable(0x1B, 0x58, 0xC4);
    public static readonly SolidColorBrush Speaker2 = Mutable(0xB5, 0x3A, 0x12);
    public static readonly SolidColorBrush Speaker3 = Mutable(0x0D, 0x73, 0x66);
    public static readonly SolidColorBrush Speaker4 = Mutable(0x9E, 0x2A, 0x78);
    public static readonly SolidColorBrush Speaker5 = Mutable(0x8A, 0x5B, 0x00);
    public static readonly SolidColorBrush Speaker6 = Mutable(0x4F, 0x3C, 0xC2);

    private static readonly SolidColorBrush[] Speakers =
    [
        Speaker1, Speaker2, Speaker3, Speaker4, Speaker5, Speaker6,
    ];

    public static System.Windows.Media.Effects.DropShadowEffect CreateCardShadow(double blur = 24, double depth = 4, double opacity = 0.18) => new()
    {
        BlurRadius = blur,
        ShadowDepth = depth,
        Opacity = IsDark ? Math.Min(0.55, opacity * 2.1) : opacity,
        Color = IsDark ? Color.FromRgb(0x05, 0x07, 0x0D) : Color.FromRgb(0x0D, 0x10, 0x20),
    };

    public static Brush Wash(Brush fore)
    {
        var c = fore is SolidColorBrush sc ? sc.Color : Grey.Color;
        var wash = new SolidColorBrush(Color.FromArgb(IsDark ? (byte)0x2E : (byte)0x1F, c.R, c.G, c.B));
        wash.Freeze();
        return wash;
    }

    public static ThemeMode Mode { get; private set; } = ThemeMode.System;
    public static bool IsDark { get; private set; }
    public static event Action? Changed;

    private static bool initialized;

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

        Set(Ground, dark ? C(0x11, 0x13, 0x1C) : C(0xF5, 0xF6, 0xFA));
        Set(Surface, dark ? C(0x1A, 0x1D, 0x29) : C(0xFF, 0xFF, 0xFF));
        Set(SurfaceAlt, dark ? C(0x23, 0x27, 0x37) : C(0xF0, 0xF1, 0xF6));
        Set(SurfaceHover, dark ? C(0x2C, 0x31, 0x48) : C(0xEC, 0xEE, 0xF5));
        Set(SurfacePressed, dark ? C(0x35, 0x3B, 0x55) : C(0xE2, 0xE5, 0xF0));
        Set(FieldBg, dark ? C(0x22, 0x26, 0x36) : C(0xF7, 0xF8, 0xFB));
        Set(PopupBg, dark ? C(0x1F, 0x23, 0x33) : C(0xFF, 0xFF, 0xFF));

        Set(Ink, dark ? C(0xEA, 0xEC, 0xF4) : C(0x1E, 0x22, 0x35));
        Set(InkStrong, dark ? C(0xFF, 0xFF, 0xFF) : C(0x11, 0x13, 0x20));
        Set(Grey, dark ? C(0xB5, 0xBB, 0xD0) : C(0x47, 0x4E, 0x64));
        Set(Grey2, dark ? C(0x8E, 0x95, 0xAC) : C(0x67, 0x6E, 0x84));
        Set(Line, dark ? C(0x2C, 0x31, 0x44) : C(0xE3, 0xE6, 0xEE));
        Set(ControlBorder, dark ? C(0x6E, 0x76, 0x92) : C(0x83, 0x8B, 0x9E));
        Set(LineStrong, dark ? C(0x6E, 0x76, 0x92) : C(0x83, 0x8B, 0x9E));

        Set(Primary, dark ? C(0x8B, 0x98, 0xFF) : C(0x48, 0x54, 0xCC));
        Set(PrimaryBtnBg, dark ? C(0x4F, 0x5B, 0xD5) : C(0x48, 0x54, 0xCC));
        Set(PrimaryBtnHover, dark ? C(0x45, 0x50, 0xC4) : C(0x3C, 0x47, 0xB8));
        Set(PrimarySoft, dark ? C(0x23, 0x29, 0x47) : C(0xEC, 0xEE, 0xFC));
        Set(PrimarySoftBorder, dark ? C(0x3A, 0x43, 0x70) : C(0xD5, 0xDA, 0xFA));
        Set(OnAir, dark ? C(0x38, 0xD3, 0x9B) : C(0x11, 0x7A, 0x55));
        Set(OnAirText, dark ? C(0x38, 0xD3, 0x9B) : C(0x11, 0x7A, 0x55));
        Set(OnAirBtnBg, dark ? C(0x15, 0x7F, 0x59) : C(0x14, 0x7D, 0x58));
        Set(OnAirBtnHover, dark ? C(0x11, 0x6C, 0x4B) : C(0x0F, 0x68, 0x49));
        Set(OnAirSoft, dark ? C(0x17, 0x2E, 0x26) : C(0xE8, 0xF7, 0xF0));
        Set(OnAirBorder, dark ? C(0x2D, 0x58, 0x49) : C(0xCB, 0xEE, 0xDD));
        Set(Warn, dark ? C(0xF3, 0xC9, 0x95) : C(0x9A, 0x54, 0x0E));
        Set(WarnBg, dark ? C(0x38, 0x2C, 0x1E) : C(0xFE, 0xF6, 0xEA));
        Set(WarnBorder, dark ? C(0x5E, 0x49, 0x2E) : C(0xF5, 0xDE, 0xB3));
        Set(WarnText, dark ? C(0xF3, 0xC9, 0x95) : C(0x9A, 0x54, 0x0E));
        Set(Danger, dark ? C(0xFF, 0x80, 0x86) : C(0xC9, 0x2A, 0x33));
        Set(DangerText, dark ? C(0xFF, 0x80, 0x86) : C(0xC9, 0x2A, 0x33));
        Set(DangerBtnBg, dark ? C(0xC8, 0x32, 0x3A) : C(0xC9, 0x2A, 0x33));
        Set(DangerBtnHover, dark ? C(0xB0, 0x28, 0x30) : C(0xAD, 0x21, 0x2A));
        Set(DangerBg, dark ? C(0x3A, 0x1F, 0x25) : C(0xFF, 0xF1, 0xF1));
        Set(DangerBorder, dark ? C(0x6E, 0x32, 0x3B) : C(0xF6, 0xB9, 0xBB));
        Set(OnPrimaryText, dark ? C(0xFF, 0xFF, 0xFF) : C(0xFF, 0xFF, 0xFF));
        Set(SpeakerBadgeForeground, dark ? C(0x11, 0x13, 0x1C) : C(0xFF, 0xFF, 0xFF));
        Set(LiveDot, dark ? C(0xFF, 0x5C, 0x6C) : C(0xE5, 0x48, 0x4D));
        Set(SubtitleBg, dark ? Color.FromArgb(0xEB, 0x11, 0x13, 0x1C) : Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));
        Set(SubtitleBorder, dark ? C(0x6E, 0x76, 0x92) : C(0xDC, 0xE0, 0xEB));
        Set(SubtitleTopHighlight, dark ? Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF));
        Set(Night, dark ? C(0x1A, 0x1D, 0x29) : C(0xFF, 0xFF, 0xFF));
        Set(NightRaised, dark ? C(0x23, 0x27, 0x37) : C(0xF0, 0xF1, 0xF6));
        Set(NightText, dark ? C(0xEA, 0xEC, 0xF4) : C(0x1E, 0x22, 0x35));
        Set(NightMuted, dark ? C(0xB5, 0xBB, 0xD0) : C(0x47, 0x4E, 0x64));
        Set(NightFaint, dark ? C(0x8E, 0x95, 0xAC) : C(0x67, 0x6E, 0x84));
        Set(NightBorder, dark ? C(0x2C, 0x31, 0x44) : C(0xE3, 0xE6, 0xEE));
        Set(NightHover, dark ? C(0x2C, 0x31, 0x48) : C(0xEC, 0xEE, 0xF5));
        Set(NightPressed, dark ? C(0x35, 0x3B, 0x55) : C(0xE2, 0xE5, 0xF0));
        Set(NightPopupBg, dark ? C(0x1F, 0x23, 0x33) : C(0xFF, 0xFF, 0xFF));
        Set(NightPill, dark ? C(0x2C, 0x31, 0x48) : C(0xEC, 0xEE, 0xF5));
        Set(ScrollThumb, dark ? C(0x6E, 0x76, 0x92) : C(0x83, 0x8B, 0x9E));
        Set(NightScrollThumb, dark ? C(0x6E, 0x76, 0x92) : C(0x83, 0x8B, 0x9E));
        Set(SwitchTrackOff, dark ? C(0x6E, 0x76, 0x92) : C(0x83, 0x8B, 0x9E));
        Set(FocusRing, dark ? C(0x33, 0x40, 0x6A) : C(0xE4, 0xE7, 0xFA));
        Set(SearchHighlight, dark ? C(0x7D, 0x5E, 0x0C) : C(0xFF, 0xE6, 0x66));
        Set(SearchHighlightText, dark ? C(0xFF, 0xFF, 0xFF) : C(0x1E, 0x22, 0x35));
        Set(StarGold, dark ? C(0xF5, 0xBF, 0x4F) : C(0xB4, 0x69, 0x0E));
        Set(ScrimBg, dark ? Color.FromArgb(0xB8, 0x0B, 0x0D, 0x16) : Color.FromArgb(0x88, 0x11, 0x13, 0x20));
        Set(SnipScrim, Color.FromArgb(0x55, 0x10, 0x13, 0x20));
        Set(SnipSelection, dark ? Color.FromArgb(0x28, 0x8B, 0x98, 0xFF) : Color.FromArgb(0x22, 0x48, 0x54, 0xCC));
        Set(SnipHintBg, Color.FromArgb(0xE8, 0x1A, 0x1D, 0x29));

        Set(Speaker1, dark ? C(0x6B, 0xA8, 0xFF) : C(0x1B, 0x58, 0xC4));
        Set(Speaker2, dark ? C(0xFF, 0x8C, 0x5A) : C(0xB5, 0x3A, 0x12));
        Set(Speaker3, dark ? C(0x3C, 0xD4, 0xBC) : C(0x0D, 0x73, 0x66));
        Set(Speaker4, dark ? C(0xF5, 0x86, 0xCC) : C(0x9E, 0x2A, 0x78));
        Set(Speaker5, dark ? C(0xF5, 0xC8, 0x56) : C(0x8A, 0x5B, 0x00));
        Set(Speaker6, dark ? C(0xB8, 0xA6, 0xFF) : C(0x4F, 0x3C, 0xC2));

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
            Put("ControlBorder", ControlBorder);
            Put("LineStrong", LineStrong);
            Put("Primary", Primary);
            Put("PrimaryBtnBg", PrimaryBtnBg);
            Put("PrimaryBtnHover", PrimaryBtnHover);
            Put("PrimarySoft", PrimarySoft);
            Put("PrimarySoftBorder", PrimarySoftBorder);
            Put("OnAir", OnAir);
            Put("OnAirText", OnAirText);
            Put("OnAirBtnBg", OnAirBtnBg);
            Put("OnAirBtnHover", OnAirBtnHover);
            Put("OnAirSoft", OnAirSoft);
            Put("OnAirBorder", OnAirBorder);
            Put("Warn", Warn);
            Put("WarnBg", WarnBg);
            Put("WarnBorder", WarnBorder);
            Put("WarnText", WarnText);
            Put("Danger", Danger);
            Put("DangerText", DangerText);
            Put("DangerBtnBg", DangerBtnBg);
            Put("DangerBtnHover", DangerBtnHover);
            Put("DangerBg", DangerBg);
            Put("DangerBorder", DangerBorder);
            Put("OnPrimaryText", OnPrimaryText);
            Put("SpeakerBadgeForeground", SpeakerBadgeForeground);
            Put("LiveDot", LiveDot);
            Put("SubtitleBg", SubtitleBg);
            Put("SubtitleBorder", SubtitleBorder);
            Put("SubtitleTopHighlight", SubtitleTopHighlight);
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
            Put("SearchHighlight", SearchHighlight);
            Put("SearchHighlightText", SearchHighlightText);
            Put("StarGold", StarGold);
            Put("ScrimBg", ScrimBg);

            foreach (Window w in app.Windows) Native.SetDarkTitleBar(w, dark);
        }

        Changed?.Invoke();
    }

    private static Color C(byte r, byte g, byte b) => Color.FromRgb(r, g, b);
    private static void Set(SolidColorBrush b, Color c) => b.Color = c;

    private static SolidColorBrush Mutable(byte r, byte g, byte b) => new(Color.FromRgb(r, g, b));
    private static SolidColorBrush Mutable(byte a, byte r, byte g, byte b) => new(Color.FromArgb(a, r, g, b));
}

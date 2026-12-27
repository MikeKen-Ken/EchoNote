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
    public static readonly SolidColorBrush Grey = Mutable(0x47, 0x4E, 0x64);
    public static readonly SolidColorBrush Muted = Mutable(0x47, 0x4E, 0x64);
    public static readonly SolidColorBrush Grey2 = Mutable(0x67, 0x6E, 0x84);
    public static readonly SolidColorBrush Faint = Mutable(0x67, 0x6E, 0x84);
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
    public static readonly SolidColorBrush OnAirHover = Mutable(0x0F, 0x68, 0x49);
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
    public static readonly SolidColorBrush DangerHover = Mutable(0xAD, 0x21, 0x2A);
    public static readonly SolidColorBrush DangerBg = Mutable(0xFF, 0xF1, 0xF1);
    public static readonly SolidColorBrush DangerBorder = Mutable(0xF6, 0xB9, 0xBB);
    public static readonly SolidColorBrush OnPrimaryText = Mutable(0xFF, 0xFF, 0xFF);
    public static readonly SolidColorBrush SpeakerBadgeForeground = Mutable(0xFF, 0xFF, 0xFF);

    public static readonly SolidColorBrush SubtitleBg = Mutable(0xF2, 0xFF, 0xFF, 0xFF);
    public static readonly SolidColorBrush SubtitleBorder = Mutable(0xDC, 0xE0, 0xEB);
    public static readonly SolidColorBrush SubtitleTopHighlight = Mutable(0xB8, 0xFF, 0xFF, 0xFF);
    public static readonly SolidColorBrush MenuBarTemplate = Mutable(0x00, 0x00, 0x00);

    public static readonly SolidColorBrush Night = Mutable(0xFF, 0xFF, 0xFF);
    public static readonly SolidColorBrush NightText = Mutable(0x1E, 0x22, 0x35);
    public static readonly SolidColorBrush NightMuted = Mutable(0x47, 0x4E, 0x64);
    public static readonly SolidColorBrush NightFaint = Mutable(0x67, 0x6E, 0x84);
    public static readonly SolidColorBrush NightBorder = Mutable(0xE3, 0xE6, 0xEE);
    public static readonly SolidColorBrush NightHover = Mutable(0xEC, 0xEE, 0xF5);
    public static readonly SolidColorBrush NightPressed = Mutable(0xE2, 0xE5, 0xF0);
    public static readonly SolidColorBrush NightRaised = Mutable(0xF0, 0xF1, 0xF6);
    public static readonly SolidColorBrush NightPill = Mutable(0xEC, 0xEE, 0xF5);
    public static readonly SolidColorBrush NightPopupBg = Mutable(0xFF, 0xFF, 0xFF);
    public static readonly SolidColorBrush ToastBg = Mutable(0xF5, 0xFF, 0xFF, 0xFF);

    public static readonly SolidColorBrush SwitchTrackOff = Mutable(0x83, 0x8B, 0x9E);
    public static readonly SolidColorBrush SwitchKnobOff = Mutable(0xFF, 0xFF, 0xFF);
    public static readonly SolidColorBrush ScrollThumb = Mutable(0x83, 0x8B, 0x9E);
    public static readonly SolidColorBrush NightScrollThumb = Mutable(0x83, 0x8B, 0x9E);
    public static readonly SolidColorBrush SelectionFill = Mutable(0xC9, 0xCE, 0xF6);
    public static readonly SolidColorBrush FocusRing = Mutable(0xE4, 0xE7, 0xFA);
    public static readonly SolidColorBrush FocusRingBrush = Mutable(0x22, 0x48, 0x54, 0xCC);
    public static readonly SolidColorBrush ScrimBg = Mutable(0x88, 0x11, 0x13, 0x20);

    public static readonly SolidColorBrush LiveDot = Mutable(0xE5, 0x48, 0x4D);
    public static readonly SolidColorBrush MicOff = Mutable(0xC9, 0x2A, 0x33);
    public static readonly SolidColorBrush PauseFill = Mutable(0xFE, 0xF6, 0xEA);
    public static readonly SolidColorBrush PauseText = Mutable(0x9A, 0x54, 0x0E);
    public static readonly SolidColorBrush PauseDot = Mutable(0x9A, 0x54, 0x0E);
    public static readonly SolidColorBrush StarGold = Mutable(0xB4, 0x69, 0x0E);
    public static readonly SolidColorBrush SearchHighlight = Mutable(0xFF, 0xE6, 0x66);
    public static readonly SolidColorBrush SearchHighlightText = Mutable(0x1E, 0x22, 0x35);
    public static readonly SolidColorBrush SnapshotBackdrop = Mutable(0x16, 0x18, 0x22);
    public static readonly SolidColorBrush SnapshotCaptionBg = Mutable(0x1F, 0x22, 0x33);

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

    public static ThemeMode Mode { get; private set; } = ThemeMode.System;
    public static bool IsDark { get; private set; }
    public static event Action? ThemeChanged;

    private static bool initialized;

    public static IBrush Speaker(int number) => Speakers[(Math.Max(1, number) - 1) % Speakers.Length];

    public static BoxShadows CreateCardShadow(double blur = 20, double offsetY = 4, byte alpha = 0x18) =>
        new(new BoxShadow
        {
            OffsetY = offsetY,
            Blur = blur,
            Color = Color.FromArgb(IsDark ? (byte)Math.Min(0x55, alpha * 2) : alpha, 0x00, 0x00, 0x00),
        });

    public static IBrush Wash(IBrush fore)
    {
        var c = fore is ISolidColorBrush sc ? sc.Color : Grey.Color;
        return Solid(c.R, c.G, c.B, IsDark ? (byte)0x2E : (byte)0x1F);
    }

    public static IBrush WithAlpha(Color color, byte alpha) =>
        Solid(color.R, color.G, color.B, alpha);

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
            Ground.Color = dark ? C(0x11, 0x13, 0x1C) : C(0xF5, 0xF6, 0xFA);
            Surface.Color = dark ? C(0x1A, 0x1D, 0x29) : C(0xFF, 0xFF, 0xFF);
            SurfaceAlt.Color = dark ? C(0x23, 0x27, 0x37) : C(0xF0, 0xF1, 0xF6);
            SurfaceHover.Color = dark ? C(0x2C, 0x31, 0x48) : C(0xEC, 0xEE, 0xF5);
            SurfacePressed.Color = dark ? C(0x35, 0x3B, 0x55) : C(0xE2, 0xE5, 0xF0);
            FieldBg.Color = dark ? C(0x22, 0x26, 0x36) : C(0xF7, 0xF8, 0xFB);
            PopupBg.Color = dark ? C(0x1F, 0x23, 0x33) : C(0xFF, 0xFF, 0xFF);

            Ink.Color = dark ? C(0xEA, 0xEC, 0xF4) : C(0x1E, 0x22, 0x35);
            InkStrong.Color = dark ? C(0xFF, 0xFF, 0xFF) : C(0x11, 0x13, 0x20);
            Grey.Color = dark ? C(0xB5, 0xBB, 0xD0) : C(0x47, 0x4E, 0x64);
            Muted.Color = dark ? C(0xB5, 0xBB, 0xD0) : C(0x47, 0x4E, 0x64);
            Grey2.Color = dark ? C(0x8E, 0x95, 0xAC) : C(0x67, 0x6E, 0x84);
            Faint.Color = dark ? C(0x8E, 0x95, 0xAC) : C(0x67, 0x6E, 0x84);
            Line.Color = dark ? C(0x2C, 0x31, 0x44) : C(0xE3, 0xE6, 0xEE);
            ControlBorder.Color = dark ? C(0x6E, 0x76, 0x92) : C(0x83, 0x8B, 0x9E);
            LineStrong.Color = dark ? C(0x6E, 0x76, 0x92) : C(0x83, 0x8B, 0x9E);

            Primary.Color = dark ? C(0x8B, 0x98, 0xFF) : C(0x48, 0x54, 0xCC);
            PrimaryBtnBg.Color = dark ? C(0x4F, 0x5B, 0xD5) : C(0x48, 0x54, 0xCC);
            PrimaryBtnHover.Color = dark ? C(0x45, 0x50, 0xC4) : C(0x3C, 0x47, 0xB8);
            PrimarySoft.Color = dark ? C(0x23, 0x29, 0x47) : C(0xEC, 0xEE, 0xFC);
            PrimarySoftBorder.Color = dark ? C(0x3A, 0x43, 0x70) : C(0xD5, 0xDA, 0xFA);
            OnAir.Color = dark ? C(0x38, 0xD3, 0x9B) : C(0x11, 0x7A, 0x55);
            OnAirText.Color = dark ? C(0x38, 0xD3, 0x9B) : C(0x11, 0x7A, 0x55);
            OnAirBtnBg.Color = dark ? C(0x15, 0x7F, 0x59) : C(0x14, 0x7D, 0x58);
            OnAirBtnHover.Color = dark ? C(0x11, 0x6C, 0x4B) : C(0x0F, 0x68, 0x49);
            OnAirHover.Color = dark ? C(0x11, 0x6C, 0x4B) : C(0x0F, 0x68, 0x49);
            OnAirSoft.Color = dark ? C(0x17, 0x2E, 0x26) : C(0xE8, 0xF7, 0xF0);
            OnAirBorder.Color = dark ? C(0x2D, 0x58, 0x49) : C(0xCB, 0xEE, 0xDD);
            Warn.Color = dark ? C(0xF3, 0xC9, 0x95) : C(0x9A, 0x54, 0x0E);
            WarnBg.Color = dark ? C(0x38, 0x2C, 0x1E) : C(0xFE, 0xF6, 0xEA);
            WarnBorder.Color = dark ? C(0x5E, 0x49, 0x2E) : C(0xF5, 0xDE, 0xB3);
            WarnText.Color = dark ? C(0xF3, 0xC9, 0x95) : C(0x9A, 0x54, 0x0E);
            Danger.Color = dark ? C(0xFF, 0x80, 0x86) : C(0xC9, 0x2A, 0x33);
            DangerText.Color = dark ? C(0xFF, 0x80, 0x86) : C(0xC9, 0x2A, 0x33);
            DangerBtnBg.Color = dark ? C(0xC8, 0x32, 0x3A) : C(0xC9, 0x2A, 0x33);
            DangerBtnHover.Color = dark ? C(0xB0, 0x28, 0x30) : C(0xAD, 0x21, 0x2A);
            DangerHover.Color = dark ? C(0xB0, 0x28, 0x30) : C(0xAD, 0x21, 0x2A);
            DangerBg.Color = dark ? C(0x3A, 0x1F, 0x25) : C(0xFF, 0xF1, 0xF1);
            DangerBorder.Color = dark ? C(0x6E, 0x32, 0x3B) : C(0xF6, 0xB9, 0xBB);
            OnPrimaryText.Color = dark ? C(0xFF, 0xFF, 0xFF) : C(0xFF, 0xFF, 0xFF);
            SpeakerBadgeForeground.Color = dark ? C(0x11, 0x13, 0x1C) : C(0xFF, 0xFF, 0xFF);

            SubtitleBg.Color = dark ? Color.FromArgb(0xEB, 0x11, 0x13, 0x1C) : Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF);
            SubtitleBorder.Color = dark ? C(0x6E, 0x76, 0x92) : C(0xDC, 0xE0, 0xEB);
            SubtitleTopHighlight.Color = dark ? Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF);

            Night.Color = dark ? C(0x1A, 0x1D, 0x29) : C(0xFF, 0xFF, 0xFF);
            NightText.Color = dark ? C(0xEA, 0xEC, 0xF4) : C(0x1E, 0x22, 0x35);
            NightMuted.Color = dark ? C(0xB5, 0xBB, 0xD0) : C(0x47, 0x4E, 0x64);
            NightFaint.Color = dark ? C(0x8E, 0x95, 0xAC) : C(0x67, 0x6E, 0x84);
            NightBorder.Color = dark ? C(0x2C, 0x31, 0x44) : C(0xE3, 0xE6, 0xEE);
            NightHover.Color = dark ? C(0x2C, 0x31, 0x48) : C(0xEC, 0xEE, 0xF5);
            NightPressed.Color = dark ? C(0x35, 0x3B, 0x55) : C(0xE2, 0xE5, 0xF0);
            NightRaised.Color = dark ? C(0x23, 0x27, 0x37) : C(0xF0, 0xF1, 0xF6);
            NightPill.Color = dark ? C(0x2C, 0x31, 0x48) : C(0xEC, 0xEE, 0xF5);
            NightPopupBg.Color = dark ? C(0x1F, 0x23, 0x33) : C(0xFF, 0xFF, 0xFF);
            ToastBg.Color = dark ? Color.FromArgb(0xF2, 0x1A, 0x1D, 0x29) : Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF);

            SwitchTrackOff.Color = dark ? C(0x6E, 0x76, 0x92) : C(0x83, 0x8B, 0x9E);
            SwitchKnobOff.Color = dark ? C(0xC9, 0xCD, 0xDA) : C(0xFF, 0xFF, 0xFF);
            ScrollThumb.Color = dark ? C(0x6E, 0x76, 0x92) : C(0x83, 0x8B, 0x9E);
            NightScrollThumb.Color = dark ? C(0x6E, 0x76, 0x92) : C(0x83, 0x8B, 0x9E);
            SelectionFill.Color = dark ? C(0x3F, 0x4B, 0x9E) : C(0xC9, 0xCE, 0xF6);
            FocusRing.Color = dark ? C(0x33, 0x40, 0x6A) : C(0xE4, 0xE7, 0xFA);
            FocusRingBrush.Color = dark ? Color.FromArgb(0x33, 0x8B, 0x98, 0xFF) : Color.FromArgb(0x22, 0x48, 0x54, 0xCC);
            ScrimBg.Color = dark ? Color.FromArgb(0xB8, 0x0B, 0x0D, 0x16) : Color.FromArgb(0x88, 0x11, 0x13, 0x20);

            LiveDot.Color = dark ? C(0xFF, 0x5C, 0x6C) : C(0xE5, 0x48, 0x4D);
            MicOff.Color = dark ? C(0xFF, 0x80, 0x86) : C(0xC9, 0x2A, 0x33);
            PauseFill.Color = dark ? C(0x38, 0x2C, 0x1E) : C(0xFE, 0xF6, 0xEA);
            PauseText.Color = dark ? C(0xF3, 0xC9, 0x95) : C(0x9A, 0x54, 0x0E);
            PauseDot.Color = dark ? C(0xF3, 0xC9, 0x95) : C(0x9A, 0x54, 0x0E);
            StarGold.Color = dark ? C(0xF5, 0xBF, 0x4F) : C(0xB4, 0x69, 0x0E);
            SearchHighlight.Color = dark ? C(0x7D, 0x5E, 0x0C) : C(0xFF, 0xE6, 0x66);
            SearchHighlightText.Color = dark ? C(0xFF, 0xFF, 0xFF) : C(0x1E, 0x22, 0x35);

            Speaker1.Color = dark ? C(0x6B, 0xA8, 0xFF) : C(0x1B, 0x58, 0xC4);
            Speaker2.Color = dark ? C(0xFF, 0x8C, 0x5A) : C(0xB5, 0x3A, 0x12);
            Speaker3.Color = dark ? C(0x3C, 0xD4, 0xBC) : C(0x0D, 0x73, 0x66);
            Speaker4.Color = dark ? C(0xF5, 0x86, 0xCC) : C(0x9E, 0x2A, 0x78);
            Speaker5.Color = dark ? C(0xF5, 0xC8, 0x56) : C(0x8A, 0x5B, 0x00);
            Speaker6.Color = dark ? C(0xB8, 0xA6, 0xFF) : C(0x4F, 0x3C, 0xC2);

            ThemeChanged?.Invoke();
        }

        if (Dispatcher.UIThread.CheckAccess()) UpdateBrushes();
        else Dispatcher.UIThread.Post(UpdateBrushes);
    }

    private static Color C(byte r, byte g, byte b) => Color.FromRgb(r, g, b);
    private static SolidColorBrush Mutable(byte r, byte g, byte b, byte a = 0xFF) => new(Color.FromArgb(a, r, g, b));
    public static IBrush Solid(byte r, byte g, byte b, byte a = 0xFF) => new SolidColorBrush(Color.FromArgb(a, r, g, b));
}

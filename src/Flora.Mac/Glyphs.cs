using Avalonia;
using Avalonia.Controls.Shapes;
using Avalonia.Media;

namespace Flora.Mac;

/// The small line icons on the panel and subtitles, drawn as paths on a 16×16 grid (the Mac has no
/// Segoe Fluent Icons). Stroked, rounded, in the button's foreground colour.
public static class Glyphs
{
    public const string Mic = "M8,2.2 C6.8,2.2 6,3 6,4.2 L6,8 C6,9.2 6.8,10 8,10 C9.2,10 10,9.2 10,8 L10,4.2 C10,3 9.2,2.2 8,2.2 Z M3.8,7.6 C3.8,10 5.7,11.9 8,11.9 C10.3,11.9 12.2,10 12.2,7.6 M8,11.9 L8,14";
    public const string MicOff = Mic + " M2.5,2.5 L13.5,13.5";
    /// Half-filled circle: opacity.
    public const string Opacity = "M8,2 A6,6 0 1 1 7.99,2 Z M8,2 L8,14";
    /// A screen with a caption bar: the floating subtitles.
    public const string Subtitles = "M2,3.5 L14,3.5 L14,12.5 L2,12.5 Z M4.5,9.5 L8.5,9.5 M10,9.5 L11.5,9.5";
    /// A tall card: the live panel.
    public const string Panel = "M3.5,2 L12.5,2 L12.5,14 L3.5,14 Z M5.5,5 L10.5,5 M5.5,7.5 L10.5,7.5 M5.5,10 L8.5,10";
    public const string Pencil = "M10.5,2.8 L13.2,5.5 L6,12.7 L2.8,13.2 L3.3,10 Z M9.3,4 L12,6.7";
    /// A dashed frame: snip part of the screen.
    public const string Snip = "M2.5,5 L2.5,2.5 L5,2.5 M11,2.5 L13.5,2.5 L13.5,5 M13.5,11 L13.5,13.5 L11,13.5 M5,13.5 L2.5,13.5 L2.5,11";
    public const string Pause = "M5.5,3.5 L5.5,12.5 M10.5,3.5 L10.5,12.5";
    public const string Play = "M5.2,3.4 L12.4,8 L5.2,12.6 Z";
    public const string Stop = "M4.2,4.2 L11.8,4.2 L11.8,11.8 L4.2,11.8 Z";
    public const string Alert = "M8,2.4 L14,13 L2,13 Z M8,6.5 L8,9.5 M8,11.4 L8,11.5";
    public const string Mail = "M2.2,4 L13.8,4 L13.8,12 L2.2,12 Z M2.5,4.4 L8,8.8 L13.5,4.4";
    public const string Users = "M6,7.5 A2.2,2.2 0 1 1 5.99,7.5 Z M2.4,13.2 C2.8,11 4.3,10 6,10 C7.7,10 9.2,11 9.6,13.2 M10.6,7.8 A1.8,1.8 0 1 0 10.59,4.2 M11.2,10.2 C12.4,10.5 13.3,11.5 13.6,13.2";
    public const string Hash = "M6,2.5 L4.5,13.5 M11.5,2.5 L10,13.5 M2.5,6 L13.5,6 M2.5,10 L13.5,10";
    public const string Sparkle = "M8,1.8 L9.4,6.6 L14.2,8 L9.4,9.4 L8,14.2 L6.6,9.4 L1.8,8 L6.6,6.6 Z";

    // The meeting records' tools.
    /// A tray with an arrow into it: import audio or video.
    public const string Import = "M8,2 L8,9.5 M5,6.8 L8,9.8 L11,6.8 M2.5,9.5 L2.5,13.5 L13.5,13.5 L13.5,9.5";
    /// Ticked lines: the to-do centre.
    public const string Todos = "M2.5,4.2 L3.6,5.3 L5.6,3.2 M7.5,4.3 L13.5,4.3 M2.5,10.2 L3.6,11.3 L5.6,9.2 M7.5,10.3 L13.5,10.3";
    /// A page with lines: notes templates.
    public const string Template = "M3.5,2 L10,2 L12.5,4.5 L12.5,14 L3.5,14 Z M5.8,6.5 L10.2,6.5 M5.8,9 L10.2,9 M5.8,11.5 L8.5,11.5";
    /// A book: the glossary.
    public const string Book = "M3,3 C4.8,2.3 6.6,2.5 8,3.6 C9.4,2.5 11.2,2.3 13,3 L13,13 C11.2,12.3 9.4,12.5 8,13.6 C6.6,12.5 4.8,12.3 3,13 Z M8,3.6 L8,13.6";
    /// A cog: settings.
    /// 翻译: a character beside a Latin A.
    public const string Translate = "M2,3.6 L8.4,3.6 M5.2,2 L5.2,3.6 M3.2,3.6 C3.8,6.2 5.3,8.1 7.8,9.2 M7.2,3.6 C6.6,6.2 5,8.2 2.4,9.6 M8.6,14 L11.1,7.6 L13.6,14 M9.5,12 L12.7,12";

    public const string Gear = "M12.68,6.55 L14.27,6.73 L14.27,9.27 L12.68,9.45 L12.33,10.29 L13.33,11.54 L11.54,13.33 L10.29,12.33 L9.45,12.68 L9.27,14.27 L6.73,14.27 L6.55,12.68 L5.71,12.33 L4.46,13.33 L2.67,11.54 L3.67,10.29 L3.32,9.45 L1.73,9.27 L1.73,6.73 L3.32,6.55 L3.67,5.71 L2.67,4.46 L4.46,2.67 L5.71,3.67 L6.55,3.32 L6.73,1.73 L9.27,1.73 L9.45,3.32 L10.29,3.67 L11.54,2.67 L13.33,4.46 L12.33,5.71 Z M10.2,8 A2.2,2.2 0 1 1 10.19,7.99 Z";
    /// A folder: a group.
    public const string Folder = "M2,4 L6.2,4 L7.6,5.5 L14,5.5 L14,12.8 L2,12.8 Z";
    public const string Search = "M7,2.5 A4.5,4.5 0 1 1 6.99,2.5 Z M10.3,10.3 L13.6,13.6";
    /// A folder with an arrow out: the group's bound export folder.
    public const string Export = "M2,4 L6.2,4 L7.6,5.5 L14,5.5 L14,12.8 L2,12.8 Z M8,7.3 L8,11 M6.5,8.7 L8,7.2 L9.5,8.7";
    public const string Sun = "M8,5.2 A2.8,2.8 0 1 1 7.99,5.2 Z M8,1.6 L8,3 M8,13 L8,14.4 M1.6,8 L3,8 M13,8 L14.4,8 M3.5,3.5 L4.5,4.5 M11.5,11.5 L12.5,12.5 M12.5,3.5 L11.5,4.5 M4.5,11.5 L3.5,12.5";
    public const string Moon = "M11.8,10.2 A4.6,4.6 0 0 1 5.8,4.2 A4.8,4.8 0 1 0 11.8,10.2 Z";
    public const string Monitor = "M2,3 L14,3 L14,11 L2,11 Z M6,13.5 L10,13.5 M8,11 L8,13.5";

    public static string ThemeIcon(ThemeMode mode) => mode switch
    {
        ThemeMode.Light => Sun,
        ThemeMode.Dark => Moon,
        _ => Monitor,
    };

    public static Avalonia.Controls.Shapes.Path Icon(string data, double size = 14, double thickness = 1.5) => new()
    {
        Data = Geometry.Parse(data),
        Width = size,
        Height = size,
        Stretch = Stretch.Uniform,
        StrokeThickness = 1.5,
        StrokeLineCap = PenLineCap.Round,
        StrokeJoin = PenLineJoin.Round,
        [!Shape.StrokeProperty] = new Avalonia.Data.Binding("Foreground")
        {
            RelativeSource = new Avalonia.Data.RelativeSource(Avalonia.Data.RelativeSourceMode.FindAncestor)
            { AncestorType = typeof(Avalonia.Controls.Primitives.TemplatedControl) },
        },
    };
}

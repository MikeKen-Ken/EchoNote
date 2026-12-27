using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Flora.App;

/// Unified 1.5px rounded-cap geometric icon catalog on a 16x16 viewbox (replacing raw Emoji & Unicode pictograms).
public static class FloraIcons
{
    public const double DefaultStrokeThickness = 1.5;

    public const string Play = "M5.2,3.4 L12.4,8 L5.2,12.6 Z";
    public const string Pause = "M5.5,3.5 L5.5,12.5 M10.5,3.5 L10.5,12.5";
    public const string Stop = "M4.2,4.2 L11.8,4.2 L11.8,11.8 L4.2,11.8 Z";
    public const string Mic = "M8,2.2 C6.8,2.2 6,3 6,4.2 L6,8 C6,9.2 6.8,10 8,10 C9.2,10 10,9.2 10,8 L10,4.2 C10,3 9.2,2.2 8,2.2 Z M3.8,7.6 C3.8,10 5.7,11.9 8,11.9 C10.3,11.9 12.2,10 12.2,7.6 M8,11.9 L8,14";
    public const string MicOff = Mic + " M2.5,2.5 L13.5,13.5";
    public const string Alert = "M8,2.4 L14,13 L2,13 Z M8,6.5 L8,9.5 M8,11.4 L8,11.5";
    public const string Mail = "M2.2,4 L13.8,4 L13.8,12 L2.2,12 Z M2.5,4.4 L8,8.8 L13.5,4.4";
    public const string Users = "M6,7.5 A2.2,2.2 0 1 1 5.99,7.5 Z M2.4,13.2 C2.8,11 4.3,10 6,10 C7.7,10 9.2,11 9.6,13.2 M10.6,7.8 A1.8,1.8 0 1 0 10.59,4.2 M11.2,10.2 C12.4,10.5 13.3,11.5 13.6,13.2";
    public const string Hash = "M6,2.5 L4.5,13.5 M11.5,2.5 L10,13.5 M2.5,6 L13.5,6 M2.5,10 L13.5,10";
    public const string Sparkle = "M8,1.8 L9.4,6.6 L14.2,8 L9.4,9.4 L8,14.2 L6.6,9.4 L1.8,8 L6.6,6.6 Z";
    public const string Search = "M7,2.5 A4.5,4.5 0 1 1 6.99,2.5 Z M10.3,10.3 L13.6,13.6";
    public const string Edit = "M10.5,2.8 L13.2,5.5 L6,12.7 L2.8,13.2 L3.3,10 Z M9.3,4 L12,6.7";
    public const string Star = "M8,2.2 L9.8,5.9 L13.8,6.5 L10.9,9.3 L11.6,13.3 L8,11.4 L4.4,13.3 L5.1,9.3 L2.2,6.5 L6.2,5.9 Z";
    public const string Check = "M3.2,8.4 L6.5,11.6 L12.8,4.6";
    public const string Close = "M4,4 L12,12 M12,4 L4,12";
    public const string Plus = "M8,3 L8,13 M3,8 L13,8";
    public const string More = "M3.8,8 L3.9,8 M8,8 L8.1,8 M12.2,8 L12.3,8";
    public const string ChevronDown = "M4,6 L8,10 L12,6";
    public const string ChevronRight = "M6,4 L10,8 L6,12";
    public const string ArrowUp = "M8,13 L8,3 M4.5,6.5 L8,3 L11.5,6.5";
    public const string ArrowDown = "M8,3 L8,13 M4.5,9.5 L8,13 L11.5,9.5";
    public const string Contrast = "M8,2 A6,6 0 1 1 7.99,2 Z M8,2 L8,14";

    public static Geometry PlayGeometry { get; } = ParseFrozen(Play);
    public static Geometry PauseGeometry { get; } = ParseFrozen(Pause);
    public static Geometry StopGeometry { get; } = ParseFrozen(Stop);
    public static Geometry MicGeometry { get; } = ParseFrozen(Mic);
    public static Geometry MicOffGeometry { get; } = ParseFrozen(MicOff);
    public static Geometry AlertGeometry { get; } = ParseFrozen(Alert);
    public static Geometry MailGeometry { get; } = ParseFrozen(Mail);
    public static Geometry UsersGeometry { get; } = ParseFrozen(Users);
    public static Geometry HashGeometry { get; } = ParseFrozen(Hash);
    public static Geometry SparkleGeometry { get; } = ParseFrozen(Sparkle);
    public static Geometry SearchGeometry { get; } = ParseFrozen(Search);
    public static Geometry EditGeometry { get; } = ParseFrozen(Edit);
    public static Geometry StarGeometry { get; } = ParseFrozen(Star);
    public static Geometry CheckGeometry { get; } = ParseFrozen(Check);
    public static Geometry CloseGeometry { get; } = ParseFrozen(Close);
    public static Geometry PlusGeometry { get; } = ParseFrozen(Plus);
    public static Geometry MoreGeometry { get; } = ParseFrozen(More);
    public static Geometry ChevronDownGeometry { get; } = ParseFrozen(ChevronDown);
    public static Geometry ChevronRightGeometry { get; } = ParseFrozen(ChevronRight);
    public static Geometry ArrowUpGeometry { get; } = ParseFrozen(ArrowUp);
    public static Geometry ArrowDownGeometry { get; } = ParseFrozen(ArrowDown);
    public static Geometry ContrastGeometry { get; } = ParseFrozen(Contrast);

    private static Geometry ParseFrozen(string data)
    {
        var g = Geometry.Parse(data);
        g.Freeze();
        return g;
    }

    public static System.Windows.Shapes.Path Icon(string pathData, double size = 14, Brush? stroke = null, Brush? fill = null)
    {
        var path = new System.Windows.Shapes.Path
        {
            Data = ParseFrozen(pathData),
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            StrokeThickness = DefaultStrokeThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = fill,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        if (stroke != null) path.Stroke = stroke;
        else path.SetResourceReference(Shape.StrokeProperty, "Ink");
        return path;
    }

    public static StackPanel IconLabel(string pathData, string text, double iconSize = 13, Brush? stroke = null, double gap = 6)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var icon = Icon(pathData, iconSize, stroke);
        icon.Margin = new Thickness(0, 0, gap, 0);
        panel.Children.Add(icon);
        var label = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(label);
        return panel;
    }
}

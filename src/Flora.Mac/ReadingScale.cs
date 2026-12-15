using Avalonia.Media;

namespace Flora.Mac;

/// The size of the reading text (transcript lines and notes), shared by the live panel and the
/// records window, as on Windows. Their reading areas sit in a LayoutTransformControl with this one
/// transform, so a change reaches every open window at once.
public static class ReadingScale
{
    public static ScaleTransform Transform { get; } = new(1, 1);

    public static double Factor
    {
        get => Transform.ScaleX;
        set
        {
            value = AppSettings.ClampReadingScale(value);
            if (value == Transform.ScaleX) return;
            Transform.ScaleX = Transform.ScaleY = value;
        }
    }
}

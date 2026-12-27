using System.ComponentModel;

namespace Flora.Mac;

/// Fluid reading typography scale (transcript lines and notes), shared by the live panel and the
/// records window. Drives BodyFontSize (14..24) and BodyLineHeight (BodyFontSize * 1.65) so 1px
/// borders, icons, and paddings remain sharp at every zoom level.
public sealed class ReadingScale : INotifyPropertyChanged
{
    public static ReadingScale Instance { get; } = new();

    private static double factor = 1.0;

    public static double Factor
    {
        get => factor;
        set
        {
            value = AppSettings.ClampReadingScale(value);
            if (value == factor) return;
            factor = value;
            Instance.RaiseChanged();
        }
    }

    public static double BodyFontSize => ComputeBodyFontSize(factor);
    public static double BodyLineHeight => ComputeBodyLineHeight(BodyFontSize);
    public static double SecondaryFontSize => Math.Round(Math.Max(13.0, BodyFontSize - 1.0), 1);
    public static double SecondaryLineHeight => ComputeBodyLineHeight(SecondaryFontSize);

    public double CurrentBodyFontSize => BodyFontSize;
    public double CurrentBodyLineHeight => BodyLineHeight;
    public double CurrentSecondaryFontSize => SecondaryFontSize;
    public double CurrentSecondaryLineHeight => SecondaryLineHeight;

    public static double ComputeBodyFontSize(double scaleFactor)
    {
        var f = AppSettings.ClampReadingScale(scaleFactor);
        return Math.Clamp(Math.Round(14.0 * f, 1), 14.0, 24.0);
    }

    public static double ComputeBodyLineHeight(double bodyFontSize) =>
        Math.Round(bodyFontSize * 1.65, 1);

    public event PropertyChangedEventHandler? PropertyChanged;

    private void RaiseChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentBodyFontSize)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentBodyLineHeight)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentSecondaryFontSize)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentSecondaryLineHeight)));
    }
}

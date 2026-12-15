using System.ComponentModel;

namespace Flora.App;

/// The size of the reading text (transcript lines and notes), shared by the live panel and the
/// records window. XAML scales its reading areas with a `ScaleTransform` bound to `Factor`, so one
/// change reaches every open window at once.
public sealed class ReadingScale : INotifyPropertyChanged
{
    public static ReadingScale Instance { get; } = new();

    private double factor = 1.0;

    public double Factor
    {
        get => factor;
        set
        {
            value = AppSettings.ClampReadingScale(value);
            if (value == factor) return;
            factor = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Factor)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

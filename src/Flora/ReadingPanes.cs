using System.Windows;
using System.Windows.Controls;

namespace Flora.App;

/// The transcript and minutes keep their own scroll positions when the available space changes.
public sealed class ReadingPanes : Grid
{
    // History rows have a separate speaker column and editing controls.
    public bool HasLineTools { get; set; }

    public ReadingPanes()
    {
        ColumnDefinitions.Add(new ColumnDefinition());
        ColumnDefinitions.Add(new ColumnDefinition());
        RowDefinitions.Add(new RowDefinition());
        RowDefinitions.Add(new RowDefinition());
        SizeChanged += (_, _) => Reflow();
        Loaded += (_, _) => Reflow();
    }

    private void Reflow()
    {
        if (Children.Count != 2) return;
        bool across = HasLineTools ? ActualWidth >= 760
            : ActualWidth >= 565 || (ActualHeight < 340 && ActualWidth >= 390);
        var share = new GridLength(1, GridUnitType.Star);
        ColumnDefinitions[1].Width = across ? share : new GridLength(0);
        // Reserve room for editing and at least one line of text above the notes on short windows.
        RowDefinitions[0].MinHeight = HasLineTools && !across ? Math.Min(110, ActualHeight * .54) : 0;
        RowDefinitions[1].Height = across ? new GridLength(0) : share;
        var second = (FrameworkElement)Children[1];
        SetColumn(second, across ? 1 : 0);
        SetRow(second, across ? 0 : 1);
        second.Margin = across ? new Thickness(12, 0, 0, 0) : new Thickness(0, 10, 0, 0);
    }
}

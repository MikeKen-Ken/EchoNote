using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;

namespace Flora.Mac;

/// 文字大小 (Aa) in the records window: the size of the transcript lines and notes, shared with the
/// live panel (see ReadingScale).
public partial class RecordsWindow
{
    private bool syncingTextSize;

    private void TextSize_Click(object? sender, RoutedEventArgs e)
    {
        var pct = Math.Round(AppSettings.ClampReadingScale(model.Settings.ReadingScale) * 100);
        syncingTextSize = true;
        QuickTextSizeSlider.Value = pct;
        QuickTextSizeValue.Text = $"{pct:0}%";
        syncingTextSize = false;
    }

    private void QuickTextSize_Changed(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (QuickTextSizeValue == null) return;
        QuickTextSizeValue.Text = $"{QuickTextSizeSlider.Value:0}%";
        // The slider reports a change while the window is still being built: only a hand on it counts.
        if (syncingTextSize || model == null || !IsLoaded) return;
        model.SetReadingScale(QuickTextSizeSlider.Value / 100.0);
    }
}

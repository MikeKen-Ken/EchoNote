using System.Windows;

namespace Flora.App;

/// 文字大小 quick control in the records window: the size of the transcript lines and notes, shared
/// with the live panel (see ReadingScale).
public partial class MainWindow
{
    private bool syncingTextSize;

    private void TextSizeBtn_Click(object sender, RoutedEventArgs e)
    {
        SyncQuickTextSizeSlider();
        TextSizePopup.IsOpen = !TextSizePopup.IsOpen;
    }

    private void SyncQuickTextSizeSlider()
    {
        if (QuickTextSizeSlider == null || QuickTextSizeValue == null) return;
        var pct = Math.Round(AppSettings.ClampReadingScale(model.Settings.ReadingScale) * 100);
        syncingTextSize = true;
        QuickTextSizeSlider.Value = pct;
        QuickTextSizeValue.Text = $"{pct:0}%";
        syncingTextSize = false;
    }

    private void QuickTextSize_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (QuickTextSizeValue != null) QuickTextSizeValue.Text = $"{QuickTextSizeSlider.Value:0}%";
        // The slider reports a change while the window is still being built: only a hand on it counts.
        if (syncingTextSize || !IsLoaded) return;
        model.SetReadingScale(QuickTextSizeSlider.Value / 100.0);
    }

    private void StepReadingScale(double delta)
    {
        var current = AppSettings.ClampReadingScale(model.Settings.ReadingScale);
        var next = Math.Round((current + delta) * 10.0) / 10.0;
        model.SetReadingScale(next);
        SyncQuickTextSizeSlider();
    }

    private void ResetReadingScale()
    {
        model.SetReadingScale(1.0);
        SyncQuickTextSizeSlider();
    }
}

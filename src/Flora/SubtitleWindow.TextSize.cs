using System.Windows;
using System.Windows.Threading;

namespace Flora.App;

/// The subtitle size in the opacity popup: the same setting as 设置 › 字幕, applied at once.
public partial class SubtitleWindow
{
    private bool syncingFont;

    private void OpacityPopup_Opened(object? sender, EventArgs e) => SyncQuickFontSlider();

    private void SyncQuickFontSlider()
    {
        if (QuickFontSlider == null || QuickFontValue == null) return;
        syncingFont = true;
        QuickFontSlider.Value = model.Settings.SubtitleFontSize;
        QuickFontValue.Text = $"{QuickFontSlider.Value:0}";
        syncingFont = false;
    }

    private void QuickFont_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (QuickFontValue != null) QuickFontValue.Text = $"{QuickFontSlider.Value:0}";
        // The slider reports a change while the window is still being built: only a hand on it counts.
        if (syncingFont || !IsLoaded) return;
        model.SetSubtitleFontSize(QuickFontSlider.Value);
        Fit();
        // The bar grows downward: keep it on the screen.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(KeepOnScreen));
    }

    /// A larger size makes the bar taller; move it up when its bottom would leave the work area.
    private void KeepOnScreen()
    {
        if (!IsVisible) return;
        UpdateLayout();
        var area = SystemParameters.WorkArea;
        if (Top + ActualHeight > area.Bottom) Top = Math.Max(area.Top, area.Bottom - ActualHeight);
    }
}

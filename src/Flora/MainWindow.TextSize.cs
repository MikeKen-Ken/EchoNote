namespace Flora.App;

/// ReadingScale keyboard shortcuts shared across RecordsLiveWorkspace and LiveMeetingPanel.
public partial class MainWindow
{
    private void StepReadingScale(double delta)
    {
        var current = AppSettings.ClampReadingScale(model.Settings.ReadingScale);
        var next = Math.Round((current + delta) * 10.0) / 10.0;
        model.SetReadingScale(next);
        RecordsWorkspace.SyncReadingScaleUi();
    }

    private void ResetReadingScale()
    {
        model.SetReadingScale(1.0);
        RecordsWorkspace.SyncReadingScaleUi();
    }
}

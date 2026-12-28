using System.Windows;

namespace Flora.App;

public partial class SetupWindow
{
    private bool loadingKeepAudio;

    private void InitKeepAudioOptIn()
    {
        loadingKeepAudio = true;
        SetupKeepAudioCheck.IsChecked = model.Settings.KeepAudio;
        loadingKeepAudio = false;
    }

    private void KeepAudio_Changed(object sender, RoutedEventArgs e)
    {
        if (loadingKeepAudio) return;
        model.Settings.KeepAudio = SetupKeepAudioCheck.IsChecked == true;
        model.SaveSettings();
    }
}

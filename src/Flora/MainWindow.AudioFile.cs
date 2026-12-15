using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Flora.Localization;

namespace Flora.App;

public partial class MainWindow
{
    private void OpenRecording_Click(object sender, RoutedEventArgs e) => LaunchRecording(reveal: false);
    private void RevealRecording_Click(object sender, RoutedEventArgs e) => LaunchRecording(reveal: true);

    private void LaunchRecording(bool reveal)
    {
        if (selected is not { } id) return;
        // The file may have been moved or removed since this meeting was displayed.
        var path = AudioArchive.FindAudioFile(model.Store.SessionFolder(id));
        ApplyAudioPath(path);
        if (path == null) return;

        try
        {
            var start = reveal
                ? new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"/select,\"{path}\"")
                : new ProcessStartInfo(path) { UseShellExecute = true };
            using var process = Process.Start(start);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.Debug($"audio: file action failed ({ex.GetType().Name})");
            model.Say(L.T("无法打开本机录音，请检查文件和系统的默认播放器。"));
        }
    }
}

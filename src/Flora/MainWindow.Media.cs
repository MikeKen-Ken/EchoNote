using System.IO;
using System.Windows;
using System.Windows.Controls;
using Flora.Localization;

namespace Flora.App;

public partial class MainWindow
{
    internal void MediaReceived(string id) => RecordsWorkspace.MediaReceived(id);
}

public partial class LiveMeetingPanel
{
    private async void Media_Click(object sender, RoutedEventArgs e)
    {
        if (model.LiveSessionId is not { } id || model.Meeting is not { } meeting) return;
        int at = Math.Max(0, (int)meeting.ElapsedSeconds);
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "JPEG / MP4|*.jpg;*.jpeg;*.mp4" };
        if (dialog.ShowDialog(host) != true || id != model.LiveSessionId) return;
        MediaBtn.IsEnabled = false;
        try
        {
            var folder = Path.Combine(model.Store.SessionFolder(id), "pocket-media");
            string kind = Path.GetExtension(dialog.FileName).Equals(".mp4", StringComparison.OrdinalIgnoreCase) ? "mp4" : "jpg";
            string source = dialog.FileName;
            await Task.Run(async () =>
            {
                using var file = File.OpenRead(source);
                await PocketMedia.AddAsync(folder, at, kind, file);
            });
            if (model.Store.Get(id) == null) throw new IOException();
            host.MediaReceived(id);
            model.Say(L.T("附件已保存"));
        }
        catch { model.Say(L.T("附件保存失败，请检查格式和大小。")); }
        finally { MediaBtn.IsEnabled = true; }
    }
}

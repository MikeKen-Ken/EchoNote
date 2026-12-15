using System.IO;
using System.Windows;
using System.Windows.Controls;
using Flora.Localization;

namespace Flora.App;

public partial class MainWindow
{
    private string? mediaId;

    internal void MediaReceived(string id) => Dispatcher.BeginInvoke(() =>
    {
        if (selected == id) RenderMedia(id);
    });

    private void RenderMedia(string id)
    {
        mediaId = id;
        RecordPreview.Clear();
        MediaRows.Children.Clear();
        try
        {
            var folder = Path.Combine(model.Store.SessionFolder(id), "pocket-media");
            foreach (var media in PocketMedia.List(folder))
            {
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
                var time = new Button { Content = media.Time, Style = (Style)FindResource("Btn"), Margin = new Thickness(0, 0, 8, 0) };
                UiText.Set(time, "ToolTip", () => L.T("回听"));
                time.Click += (_, _) =>
                {
                    RecordPreview.Clear();
                    if (selected != id) return;
                    if (lines.Count > 0)
                        ShowTranscriptAt(Enumerable.Range(0, lines.Count).MinBy(i => Math.Abs(lines[i].T - media.Second)));
                    if (currentAudioPath != null || lines.Count == 0) PlayEvidence(id, media.Second);
                };
                row.Children.Add(time);
                if (media.Kind == "txt")
                {
                    if (new FileInfo(media.Path).Length > 8192) continue;
                    row.Children.Add(new TextBlock { Text = File.ReadAllText(media.Path), TextWrapping = TextWrapping.Wrap,
                        VerticalAlignment = VerticalAlignment.Center });
                }
                else
                {
                    var open = new Button { Style = (Style)FindResource("Btn"), HorizontalAlignment = HorizontalAlignment.Left };
                    UiText.Set(open, "Content", () => L.T(media.Kind == "jpg" ? "查看图片" : "播放视频"));
                    open.Click += (_, _) => { audioPlayer.Pause(); RecordPreview.ShowMedia(() => media.Path); };
                    row.Children.Add(open);
                }
                MediaRows.Children.Add(row);
            }
        }
        catch { MediaRows.Children.Add(new TextBlock { Text = L.T("附件不存在或格式不支持") }); }
        MediaCard.Visibility = MediaRows.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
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

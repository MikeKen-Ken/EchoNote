using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Flora.Localization;

namespace Flora.App;

public sealed class MediaPreview : StackPanel
{
    private MediaElement? video;
    private int revision;

    public MediaPreview()
    {
        Visibility = Visibility.Collapsed;
        Unloaded += (_, _) => Clear();
        IsVisibleChanged += (_, _) => { if (!IsVisible && Visibility == Visibility.Visible) Clear(); };
    }

    public void Clear()
    {
        revision++;
        video?.Close();
        video = null;
        Children.Clear();
        Visibility = Visibility.Collapsed;
    }

    public async void ShowMedia(Func<string> resolve)
    {
        Clear();
        int request = revision;
        var actions = new WrapPanel { Margin = new Thickness(0, 5, 0, 5) };
        void Add(string label, Action handler)
        {
            var button = new Button { Style = (Style)FindResource("Btn"), Margin = new Thickness(0, 0, 6, 0) };
            UiText.Set(button, "Content", () => L.T(label));
            button.Click += (_, _) => handler();
            actions.Children.Add(button);
        }
        Add("关闭", Clear);
        Children.Add(actions);
        Visibility = Visibility.Visible;
        void Error()
        {
            if (request != revision) return;
            revision++;
            video?.Close();
            video = null;
            Children.Clear();
            Children.Add(actions);
            Children.Add(new TextBlock { Text = L.T("附件不存在或格式不支持"), TextWrapping = TextWrapping.Wrap });
        }
        try
        {
            string path = resolve();
            if (Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            {
                var player = new MediaElement { LoadedBehavior = MediaState.Manual, Height = 185 };
                video = player;
                player.MediaFailed += (_, _) => Error();
                player.MediaEnded += (_, _) => player.Stop();
                Children.Add(player);
                Add("播放", player.Play);
                Add("暂停", player.Pause);
                player.Source = new Uri(path, UriKind.Absolute);
                player.Play();
            }
            else
            {
                var image = await Task.Run(() =>
                {
                    using var file = File.OpenRead(path);
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.StreamSource = file;
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.DecodePixelWidth = 900;
                    bitmap.EndInit();
                    bitmap.Freeze();
                    return bitmap;
                });
                if (revision == request) Children.Add(new Image { MaxHeight = 195, Source = image });
            }
            if (request == revision) BringIntoView();
        }
        catch { Error(); }
    }
}

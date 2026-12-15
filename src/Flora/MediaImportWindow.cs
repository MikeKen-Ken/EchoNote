using System.IO;
using System.Windows;
using System.Windows.Controls;
using Flora.Localization;
using Flora.Speech;
using Microsoft.Win32;

namespace Flora.App;

public sealed class MediaImportWindow : Window
{
    private readonly AppModel model;
    private readonly TextBox link = new();
    internal CheckBox UseQwen { get; } = new() { Margin = new(0, 0, 0, 6), FontWeight = FontWeights.SemiBold };
    internal CheckBox SeparateVoices { get; } = new() { Margin = new(0, 0, 0, 6) };
    internal TextBlock EngineHint { get; } = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Theme.Grey };
    private readonly CheckBox keepAudio = new() { IsChecked = true, FontSize = 12, Foreground = Theme.Grey, Margin = new(2, 12, 0, 0), Cursor = System.Windows.Input.Cursors.Hand };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Foreground = Theme.Grey, FontSize = 12, Margin = new(2, 14, 0, 0), Visibility = Visibility.Collapsed };
    private readonly ProgressBar progress = new() { Minimum = 0, Maximum = 1, Height = 5, Margin = new(0, 8, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Button file = new() { Padding = new(22, 8, 22, 8), HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Button download = new() { Padding = new(16, 7, 16, 7), Margin = new(8, 0, 0, 0), IsEnabled = false };
    private readonly Button cancel = new() { Padding = new(18, 6, 18, 6), HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 20, 0, 0) };
    private readonly Border drop = new();
    private readonly System.Windows.Shapes.Rectangle outline = new()
    {
        Stroke = Theme.Line, StrokeThickness = 1.5, StrokeDashArray = [4, 3], RadiusX = 12, RadiusY = 12, IsHitTestVisible = false,
    };
    private CancellationTokenSource? cancellation;
    public string? ImportedId { get; private set; }

    /// Media the recognizer can read (Media Foundation): the picker's filter and what a drop accepts.
    private static readonly string[] Kinds = [".wav", ".mp3", ".m4a", ".mp4", ".wma", ".aac", ".flac", ".wmv", ".avi", ".mov", ".mkv", ".webm"];

    public MediaImportWindow(AppModel model)
    {
        this.model = model;
        // One column: the file (what most people import) as the big target, a link below it.
        Width = 520; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (System.Windows.Media.Brush)FindResource("Ground");
        Foreground = Theme.Ink;
        UiText.Set(this, "Title", () => L.T("导入音视频"));
        MaxHeight = SystemParameters.WorkArea.Height;
        var panel = new StackPanel { Margin = new(24, 22, 24, 20) };
        var heading = new TextBlock { FontSize = 20, FontWeight = FontWeights.SemiBold };
        UiText.Set(heading, "Text", () => L.T("导入音视频"));
        panel.Children.Add(heading);
        UiText.Set(UseQwen, "Content", () => L.T("本次用微信同款 Qwen3-ASR 1.7B（GPU）"));
        var engine = new StackPanel();
        engine.Children.Add(UseQwen);
        UiText.Set(SeparateVoices, "Content", () => L.T("区分发言人，保存本次声纹特征"));
        engine.Children.Add(SeparateVoices);
        SeparateVoices.Checked += (_, _) => UpdateEngineHint();
        SeparateVoices.Unchecked += (_, _) => UpdateEngineHint();
        engine.Children.Add(EngineHint);
        panel.Children.Add(new Border
        {
            Background = Theme.Surface, CornerRadius = new CornerRadius(8), Child = engine,
            Padding = new Thickness(12), Margin = new Thickness(0, 12, 0, 14)
        });
        UseQwen.Checked += (_, _) => UpdateEngineHint();
        UseQwen.Unchecked += (_, _) => UpdateEngineHint();
        UpdateEngineHint();

        // The drop target: a dashed card that lights up while a file is dragged over it.
        var inside = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        inside.Children.Add(new TextBlock
        {
            Text = "\uE8B5", FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 28,
            Foreground = Theme.Primary, HorizontalAlignment = HorizontalAlignment.Center, Margin = new(0, 0, 0, 12),
        });
        file.Style = (Style)FindResource("PrimaryBtn");
        UiText.Set(file, "Content", () => L.T("选择本地文件"));
        inside.Children.Add(file);
        var hint = new TextBlock { FontSize = 12, Foreground = Theme.Grey2, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new(0, 10, 0, 0) };
        UiText.Set(hint, "Text", () => L.T("也可以把文件拖到这里 · 支持 WAV、MP3、M4A、MP4、FLAC 等"));
        inside.Children.Add(hint);
        drop.Child = inside;
        drop.Background = Theme.Surface;
        drop.CornerRadius = new CornerRadius(12);
        drop.Padding = new Thickness(20, 24, 20, 22);
        drop.AllowDrop = true;
        drop.DragEnter += (_, e) => Hover(e, true);
        drop.DragOver += (_, e) => Hover(e, true);
        drop.DragLeave += (_, _) => Light(false);
        drop.Drop += async (_, e) =>
        {
            Light(false);
            if (Dropped(e) is { } path) await Run(path, false);
        };
        // The dashed outline over the card (a Border can't dash).
        var target = new Grid();
        target.Children.Add(drop);
        target.Children.Add(outline);
        panel.Children.Add(target);

        // Or a link.
        var or = new Grid { Margin = new(0, 18, 0, 10) };
        or.ColumnDefinitions.Add(new ColumnDefinition());
        or.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        or.ColumnDefinitions.Add(new ColumnDefinition());
        var orText = new TextBlock { FontSize = 12, Foreground = Theme.Grey2, Margin = new(10, 0, 10, 0) };
        UiText.Set(orText, "Text", () => L.T("或粘贴视频链接"));
        Grid.SetColumn(orText, 1);
        foreach (var col in new[] { 0, 2 })
        {
            var line = new Border { Height = 1, Background = Theme.Line, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(line, col);
            or.Children.Add(line);
        }
        or.Children.Add(orText);
        panel.Children.Add(or);
        var linkRow = new DockPanel();
        download.Style = (Style)FindResource("Btn");
        UiText.Set(download, "Content", () => L.T("识别链接"));
        DockPanel.SetDock(download, Dock.Right);
        linkRow.Children.Add(download);
        link.Style = (Style)FindResource("Field");
        UiText.Set(link, "Tag", () => L.T("B 站、YouTube 等视频页面的链接"));
        link.TextChanged += (_, _) => download.IsEnabled = cancellation == null && link.Text.Trim().Length > 0;
        link.KeyDown += async (_, e) => { if (e.Key == System.Windows.Input.Key.Enter && download.IsEnabled) await Run(link.Text.Trim(), true); };
        linkRow.Children.Add(link);
        panel.Children.Add(linkRow);

        UiText.Set(keepAudio, "Content", () => L.T("保留本地音频，支持点击逐字稿回听"));
        panel.Children.Add(keepAudio);

        panel.Children.Add(status);
        panel.Children.Add(progress);
        cancel.Style = (Style)FindResource("Btn");
        UiText.Set(cancel, "Content", () => L.T("关闭"));
        panel.Children.Add(cancel);
        Content = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = panel
        };
        file.Click += async (_, _) =>
        {
            var picker = new OpenFileDialog
            {
                Filter = L.T("音视频文件") + "|" + string.Join(";", Kinds.Select(k => "*" + k)) + "|" + L.T("所有文件") + "|*.*"
            };
            if (picker.ShowDialog(this) == true) await Run(picker.FileName, false);
        };
        download.Click += async (_, _) => await Run(link.Text.Trim(), true);
        cancel.Click += (_, _) => { if (cancellation != null) cancellation.Cancel(); else Close(); };
        Closing += (_, e) =>
        {
            if (cancellation == null) return;
            e.Cancel = true;
            if (cancel.IsEnabled) cancellation.Cancel();
        };
    }

    private void UpdateEngineHint()
    {
        SeparateVoices.Visibility = UseQwen.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (UseQwen.IsChecked != true) SeparateVoices.IsChecked = false;
        UiText.Set(EngineHint, "Text", () => UseQwen.IsChecked == true
            ? SeparateVoices.IsChecked == true
                ? L.T("首次可能下载约 28 MB 的发言人模型。声纹特征随会议保存，若已开启云同步也会同步。在「管理发言人」中确认姓名。")
                : L.T("仅读取现有权重，不改微信。首次可能下载 1.8 MB 分段组件。本次不区分发言人，失败不会切换模型。")
            : model.Settings.UseRemoteAsr
                ? L.T("当前设置为云端识别，音频将发送到已配置的服务。")
                : L.T("使用拾声当前的本地识别模型。"));
    }

    private void Light(bool on)
    {
        drop.Background = on ? Theme.PrimarySoft : Theme.Surface;
        outline.Stroke = on ? Theme.Primary : Theme.Line;
    }

    private void Hover(DragEventArgs e, bool on)
    {
        var ok = cancellation == null && Dropped(e) != null;
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        Light(ok && on);
    }

    /// The one media file being dropped, or null.
    private static string? Dropped(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files && File.Exists(files[0])
        && Kinds.Contains(Path.GetExtension(files[0]).ToLowerInvariant()) ? files[0] : null;

    private async Task Run(string input, bool remote)
    {
        if (cancellation != null) return;
        cancellation = new();
        var token = cancellation.Token;
        var saveAudio = keepAudio.IsChecked == true;
        var useQwen = UseQwen.IsChecked == true;
        var distinguish = useQwen && SeparateVoices.IsChecked == true;
        UseQwen.IsEnabled = SeparateVoices.IsEnabled = false;
        file.IsEnabled = download.IsEnabled = link.IsEnabled = keepAudio.IsEnabled = false;
        status.Visibility = Visibility.Visible;
        drop.AllowDrop = false;
        UiText.Set(cancel, "Content", () => L.T("取消"));
        progress.IsIndeterminate = true;
        progress.Visibility = Visibility.Visible;
        progress.Value = 0;
        string? directory = null;
        string? tempWav = saveAudio ? Path.Combine(Path.GetTempPath(), $"Flora-import-audio-{Guid.NewGuid():N}.wav") : null;
        try
        {
            UiText.Set(status, "Text", () => L.T("正在准备识别模型…"));
            if (!useQwen && !await model.EnsureEngines()) throw new InvalidOperationException(L.T("请先完成识别模型下载"));
            token.ThrowIfCancellationRequested();
            var path = input;
            string? title = null;
            if (remote)
            {
                UiText.Set(status, "Text", () => L.T("正在下载音轨，首次使用会下载 yt-dlp…"));
                directory = Path.Combine(Path.GetTempPath(), "Flora-import-" + Guid.NewGuid().ToString("N"));
                var downloaded = await VideoDownload.Download(input, directory, token);
                path = downloaded.Path;
                title = downloaded.Title;
            }
            UiText.Set(status, "Text", () => L.T("正在识别音轨…"));
            var reporter = new Progress<double>(value =>
            {
                if (cancellation?.Token != token || token.IsCancellationRequested) return;
                progress.IsIndeterminate = false;
                progress.Value = value;
            });
            IProgress<string> stages = new Progress<string>(message =>
            {
                if (cancellation?.Token == token && !token.IsCancellationRequested)
                    UiText.Set(status, "Text", () => L.T(message));
            });
            var session = useQwen
                ? await Task.Run(() => QwenImport.Recognize(path, model.Models, reporter, token, tempWav, stages.Report,
                    distinguish, () => model.Say(L.T("声纹模型不可用，本次仅转写。"))), token)
                : await Task.Run(() => WindowsMediaImport.Recognize(path, model.Recognizer!, model.Models,
                    model.Settings.SpeakerVoices, reporter, token, tempWav), token);
            if (title != null) session.Title = title;
            session.TemplateId = model.Settings.DefaultTemplateId;
            token.ThrowIfCancellationRequested();
            // Import publishes to the library. Past this boundary a cancellation would
            // report failure while leaving a saved meeting or half-finished audio archive.
            cancel.IsEnabled = false;
            ImportedId = await Task.Run(() => model.Store.Import(session));
            if (tempWav != null && File.Exists(tempWav) && !token.IsCancellationRequested)
            {
                UiText.Set(status, "Text", () => L.T("正在保存本地音频…"));
                progress.IsIndeterminate = true;
                try
                {
                    var folder = model.Store.SessionFolder(ImportedId);
                    var archived = await Task.Run(() => WindowsAudioArchive.CompressToLocalArchive(folder, [tempWav]));
                    if (!string.IsNullOrEmpty(archived))
                        model.Store.SetHasAudio(ImportedId, true);
                    else
                        Log.Debug("import: audio archive skipped (empty)");
                }
                catch (Exception ex)
                {
                    // Archiving failure never blocks an already-imported meeting; keep private paths out of logs.
                    Log.Debug($"import: audio archive skipped ({ex.GetType().Name})");
                }
            }
        }
        catch (OperationCanceledException) { UiText.Set(status, "Text", () => L.T("已取消导入")); }
        catch (Exception error)
        {
            Log.Debug($"import: failed {error.GetType().Name}");
            // Decoder failures may include a private file path. Keep that out of the debug log.
            UiText.Set(status, "Text", () => L.T("导入失败") + " · " + error.Message);
        }
        finally
        {
            try { if (tempWav != null && File.Exists(tempWav)) File.Delete(tempWav); } catch { }
            if (directory != null) { try { Directory.Delete(directory, true); } catch { } }
            cancellation.Dispose(); cancellation = null;
            cancel.IsEnabled = UseQwen.IsEnabled = SeparateVoices.IsEnabled = file.IsEnabled = link.IsEnabled = keepAudio.IsEnabled = true;
            download.IsEnabled = link.Text.Trim().Length > 0;
            drop.AllowDrop = true;
            progress.IsIndeterminate = false;
            progress.Visibility = Visibility.Collapsed;
            UiText.Set(cancel, "Content", () => L.T("关闭"));
        }
        if (ImportedId != null) { DialogResult = true; }
    }
}

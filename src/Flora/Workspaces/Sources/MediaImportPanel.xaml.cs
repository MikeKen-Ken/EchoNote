using System.IO;
using System.Windows;
using System.Windows.Controls;
using Flora.App.ViewModels;
using Flora.Localization;
using Flora.Speech;
using Microsoft.Win32;

namespace Flora.App.Workspaces.Sources;

/// Single-file / video-URL media import panel inside SourcesImportWorkspace (absorbs MediaImportWindow).
public partial class MediaImportPanel : UserControl
{
    private static readonly HashSet<string> Kinds = new(
        [".wav", ".mp3", ".m4a", ".mp4", ".wma", ".aac", ".flac", ".wmv", ".avi", ".mov", ".mkv", ".webm"],
        StringComparer.OrdinalIgnoreCase);

    private AppModel? model;
    private Action<string>? onImported;
    private Action<string[]>? onMultiDrop;
    private CancellationTokenSource? cancellation;
    private bool batching;

    public MediaImportPanel() => InitializeComponent();

    public void Bind(AppModel appModel, Action<string> importedCallback, Action<string[]>? multiDropCallback = null)
    {
        model = appModel;
        onImported = importedCallback;
        onMultiDrop = multiDropCallback;
        KeepAudioBox.IsChecked = appModel.Settings.KeepAudio;
        RefreshEngineHint();
    }

    public bool TryStartFile(string filePath)
    {
        if (cancellation != null || batching || !IsSupportedSingleFile(filePath)) return false;
        _ = WorkspaceViewModelBase.SafeRunAsync(() => RunImportAsync(filePath, remote: false));
        return true;
    }

    private static bool IsSupportedSingleFile(string path) =>
        MainWindow.IsSafeDropFile(path) && Kinds.Contains(Path.GetExtension(path));

    private void RefreshEngineHint()
    {
        if (model == null) return;
        var qwenAvail = QwenImport.IsAvailable();
        UseQwenBox.IsEnabled = qwenAvail && cancellation == null;
        if (!qwenAvail && UseQwenBox.IsChecked == true) UseQwenBox.IsChecked = false;
        var qwen = UseQwenBox.IsChecked == true;
        SeparateVoicesBox.Visibility = qwen ? Visibility.Visible : Visibility.Collapsed;
        if (!qwen) SeparateVoicesBox.IsChecked = false;
        EngineHint.Text = qwen
            ? L.T("将使用本机 Qwen3-ASR 1.7B GPU 引擎转写，支持词库上下文增强与 VAD 批处理。")
            : qwenAvail
                ? L.T("当前使用常规识别引擎；勾选上方可使用 Qwen3-ASR GPU 引擎。")
                : L.T("当前使用常规识别引擎。");
    }

    private void Option_Changed(object sender, RoutedEventArgs e) => RefreshEngineHint();
    private void Link_TextChanged(object sender, TextChangedEventArgs e) =>
        DownloadBtn.IsEnabled = cancellation == null && LinkBox.Text.Trim().Length > 0;

    private void PickFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Media|*.wav;*.mp3;*.m4a;*.mp4;*.wma;*.aac;*.flac;*.wmv;*.avi;*.mov;*.mkv;*.webm" };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        _ = WorkspaceViewModelBase.SafeRunAsync(() => RunImportAsync(dlg.FileName, remote: false));
    }

    private void Download_Click(object sender, RoutedEventArgs e)
    {
        var url = LinkBox.Text.Trim();
        if (url.Length > 0) _ = WorkspaceViewModelBase.SafeRunAsync(() => RunImportAsync(url, remote: true));
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => cancellation?.Cancel();

    private void Panel_DragEnter(object sender, DragEventArgs e) => Hover(e, true);
    private void Panel_DragOver(object sender, DragEventArgs e) => Hover(e, true);
    private void Panel_DragLeave(object sender, DragEventArgs e) => Light(false);

    private void Light(bool on)
    {
        DropZone.Background = on ? Theme.PrimarySoft : Theme.Surface;
        DropZone.BorderBrush = on ? Theme.Primary : Theme.Line;
    }

    private void Hover(DragEventArgs e, bool on)
    {
        var files = ExtractSupportedFiles(e);
        e.Effects = cancellation == null && !batching && files.Length > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        Light(e.Effects == DragDropEffects.Copy && on);
    }

    private string[] ExtractSupportedFiles(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetData(DataFormats.FileDrop) is not string[] raw) return [];
        return raw.Where(IsSupportedSingleFile).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private void Panel_Drop(object sender, DragEventArgs e)
    {
        Light(false);
        e.Handled = true;
        if (cancellation != null || batching) return;
        var files = ExtractSupportedFiles(e);
        if (files.Length == 1) _ = WorkspaceViewModelBase.SafeRunAsync(() => RunImportAsync(files[0], remote: false));
        else if (files.Length >= 2) _ = WorkspaceViewModelBase.SafeRunAsync(() => HandleMultiDropAsync(files));
    }

    private async Task HandleMultiDropAsync(string[] files)
    {
        if (model?.Inbox is { } inbox)
        {
            batching = true;
            var added = 0;
            try
            {
                foreach (var p in files)
                {
                    try { await Task.Run(() => inbox.Queue.AddAsync(p)); added++; } catch { }
                }
            }
            finally { batching = false; }
            if (added > 0)
            {
                model.Say(L.F("已将 {0} 个文件加入录音收件箱队列", added));
                onMultiDrop?.Invoke(files);
                return;
            }
        }
        await RunImportAsync(files[0], remote: false);
    }

    private async Task RunImportAsync(string input, bool remote)
    {
        if (model == null || cancellation != null) return;
        cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var saveAudio = KeepAudioBox.IsChecked == true;
        var useQwen = UseQwenBox.IsChecked == true;
        var distinguish = useQwen && SeparateVoicesBox.IsChecked == true;
        SetBusyUi(true);
        string? tempDir = null;
        var tempWav = saveAudio ? Path.Combine(Path.GetTempPath(), $"Flora-import-audio-{Guid.NewGuid():N}.wav") : null;
        string? importedId = null;

        try
        {
            StatusText.Text = L.T("正在准备识别模型…");
            if (!useQwen && !await model.EnsureEngines()) throw new InvalidOperationException(L.T("请先完成识别模型下载"));
            token.ThrowIfCancellationRequested();
            var path = input;
            string? title = null;
            if (remote)
            {
                StatusText.Text = L.T("正在下载音轨，首次使用会下载 yt-dlp…");
                tempDir = Path.Combine(Path.GetTempPath(), "Flora-import-" + Guid.NewGuid().ToString("N"));
                var downloaded = await VideoDownload.Download(input, tempDir, token);
                path = downloaded.Path;
                title = downloaded.Title;
            }
            StatusText.Text = L.T("正在识别音轨…");
            var reporter = new Progress<double>(v => { Progress.IsIndeterminate = false; Progress.Value = v; });
            var stages = new Progress<string>(msg => StatusText.Text = L.T(msg));
            Func<string, (string Text, IReadOnlyList<TermFix> Fixes)> fix =
                text => model.Settings.GlossaryOn ? model.Glossary.FixWithDetails(text) : (text, []);
            var glossaryContext = model.Settings.GlossaryOn ? model.Glossary.ContextPrompt() : null;
            var session = useQwen
                ? await Task.Run(() => QwenImport.Recognize(path, model.Models, reporter, token, tempWav, ((IProgress<string>)stages).Report,
                    distinguish, () => model.Say(L.T("声纹模型不可用，本次仅转写。")), fix, glossaryContext), token)
                : await Task.Run(() => WindowsMediaImport.Recognize(path, model.Recognizer!, model.Models,
                    model.Settings.SpeakerVoices, reporter, token, tempWav), token);
            if (title != null) session.Title = title;
            session.TemplateId = model.Settings.DefaultTemplateId;
            token.ThrowIfCancellationRequested();
            CancelBtn.IsEnabled = false;
            importedId = await Task.Run(() => model.Store.Import(session));
            if (tempWav != null && MainWindow.IsSafeDropFile(tempWav) && !token.IsCancellationRequested)
            {
                StatusText.Text = L.T("正在保存本地音频…");
                var folder = model.Store.SessionFolder(importedId);
                var archived = await Task.Run(() => WindowsAudioArchive.CompressToLocalArchive(folder, [tempWav]));
                if (!string.IsNullOrEmpty(archived)) model.Store.SetHasAudio(importedId, true);
            }
            StatusText.Text = L.T("导入完成");
        }
        catch (OperationCanceledException) { StatusText.Text = L.T("已取消导入"); }
        catch (Exception ex) { StatusText.Text = L.T("导入失败") + " · " + ex.Message; }
        finally
        {
            MainWindow.CleanupImportTemps(tempWav, tempDir);
            cancellation.Dispose();
            cancellation = null;
            SetBusyUi(false);
        }

        if (importedId != null) onImported?.Invoke(importedId);
    }

    private void SetBusyUi(bool busy)
    {
        FileBtn.IsEnabled = LinkBox.IsEnabled = KeepAudioBox.IsEnabled = !busy;
        DownloadBtn.IsEnabled = !busy && LinkBox.Text.Trim().Length > 0;
        UseQwenBox.IsEnabled = !busy && QwenImport.IsAvailable();
        SeparateVoicesBox.IsEnabled = !busy;
        CancelBtn.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CancelBtn.IsEnabled = busy;
        Progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Progress.IsIndeterminate = busy;
        DropZone.AllowDrop = !busy;
    }
}

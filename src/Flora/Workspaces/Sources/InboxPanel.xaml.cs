using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Flora.App.ViewModels;
using Flora.Localization;
using Microsoft.Win32;

namespace Flora.App.Workspaces.Sources;

/// Batch transcription inbox panel inside SourcesImportWorkspace (absorbs InboxWindow).
public partial class InboxPanel : UserControl
{
    private sealed record Row(InboxItem Item, string Description);

    private static readonly HashSet<string> SupportedExtensions = new(
        RecordingInbox.Formats.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(f => f.Trim().TrimStart('*')),
        StringComparer.OrdinalIgnoreCase);

    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private AppModel? model;
    private InboxController? controller;
    private Action<string>? onOpenMeeting;
    private Row[] previous = [];
    private string? feedback;
    private bool adding;

    public InboxPanel()
    {
        InitializeComponent();
        timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { if (controller != null) timer.Start(); };
        Unloaded += (_, _) => timer.Stop();
    }

    public void Bind(AppModel appModel, Action<string> openMeeting)
    {
        model = appModel;
        controller = appModel.Inbox;
        onOpenMeeting = openMeeting;
        if (controller != null && IsLoaded) timer.Start();
        Refresh();
    }

    private InboxItem? Selected => (RowsList.SelectedItem as Row)?.Item;

    public void Refresh()
    {
        if (controller == null)
        {
            EmptyText.Visibility = Visibility.Visible;
            IssueText.Text = L.T("录音收件箱暂不可用，请检查数据目录权限。");
            AddBtn.IsEnabled = PickBtn.IsEnabled = false;
            return;
        }
        var queue = controller.Queue;
        var rows = queue.Items.Where(i => i.Title.Length != 0).Reverse().Select(i => new Row(i,
            i.Recorded.ToLocalTime().ToString("g") + " · " + L.T(i.State switch
            {
                InboxState.Queued => "排队中",
                InboxState.Working => "正在转写",
                InboxState.Waiting => "等待显存，稍后自动重试",
                InboxState.Cancelled => "已取消",
                InboxState.Failed => "转写失败",
                _ => "已完成",
            }) + (i.Message == null ? "" : " · " + i.Message) +
            (i.State == InboxState.Complete && controller.NotesStatus(i.Id) is { } note ? " · " + L.T(note) : ""))).ToArray();
        if (!previous.SequenceEqual(rows))
        {
            var id = Selected?.Id;
            RowsList.ItemsSource = previous = rows;
            RowsList.SelectedItem = rows.FirstOrDefault(r => r.Item.Id == id) ?? rows.FirstOrDefault();
        }
        EmptyText.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        PauseBtn.Visibility = DetachBtn.Visibility = queue.Folder == null ? Visibility.Collapsed : Visibility.Visible;
        PauseBtn.Content = queue.Paused ? L.T("恢复监听") : L.T("暂停监听");
        FolderText.Text = queue.Folder ?? L.T("仅监听启用后新增或改动的文件，不扫描子目录。");

        var settings = controller.Automation;
        NotifyCheck.IsChecked = settings.Notify;
        VoicesCheck.IsChecked = settings.Voices;
        AutoNotesCheck.IsChecked = settings.Target != null;
        var warning = settings.InvalidFile ? "无法保存设置，请检查磁盘空间和权限。"
            : settings.Target != null && settings.Target != AiClient.TargetId(controller.Ai.Current) ? "AI 服务已更改，请重新开启自动整理。" : null;
        IssueText.Text = L.T(controller.QueueIssue ?? controller.FolderIssue ?? feedback ?? controller.AutomationIssue ?? warning ?? "");
        UpdateSelectionButtons();
    }

    private void Selection_Changed(object sender, SelectionChangedEventArgs e) => UpdateSelectionButtons();

    private void UpdateSelectionButtons()
    {
        if (controller == null) return;
        OpenBtn.IsEnabled = Selected?.State == InboxState.Complete;
        RetryBtn.IsEnabled = Selected?.State is InboxState.Failed or InboxState.Cancelled or InboxState.Waiting;
        CancelJobBtn.IsEnabled = Selected is { State: InboxState.Working or InboxState.Queued or InboxState.Waiting } job && !controller.IsCommitting(job.Id);
        RemoveBtn.IsEnabled = Selected is { State: not InboxState.Working };
    }

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Filter = "Audio / Video|" + RecordingInbox.Formats };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        _ = WorkspaceViewModelBase.SafeRunAsync(() => EnqueueFilesAsync(dlg.FileNames));
    }

    private async Task EnqueueFilesAsync(IReadOnlyList<string> paths, int skippedUnsupported = 0)
    {
        if (controller == null || adding) return;
        adding = true;
        AddBtn.IsEnabled = false;
        int added = 0, failed = 0;
        feedback = null;
        try
        {
            foreach (var path in paths)
            {
                try
                {
                    var item = await Task.Run(() => controller.Queue.AddAsync(path));
                    added++;
                    Refresh();
                    RowsList.SelectedItem = previous.FirstOrDefault(r => r.Item.Id == item.Id);
                }
                catch { failed++; }
            }
        }
        finally
        {
            adding = false;
            var totalFailed = failed + skippedUnsupported;
            if (added > 0 && totalFailed > 0) feedback = L.F("已加入 {0} 个文件，{1} 个失败或不支持。", added, totalFailed);
            else if (added > 0) feedback = L.F("已加入 {0} 个文件到转写队列。", added);
            else if (totalFailed > 0) feedback = L.F("{0} 个文件未能加入，请检查录音格式、磁盘空间和权限。", totalFailed);
            AddBtn.IsEnabled = true;
            Refresh();
        }
    }

    private static (string[] Valid, int Skipped) ExtractDroppedFiles(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetData(DataFormats.FileDrop) is not string[] raw || raw.Length == 0)
            return ([], 0);
        var unique = raw.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var valid = unique.Where(p => MainWindow.IsSafeDropFile(p) && SupportedExtensions.Contains(Path.GetExtension(p))).ToArray();
        return (valid, unique.Length - valid.Length);
    }

    private void SetDropHint(bool visible, int count = 0, int skipped = 0)
    {
        DropHintBanner.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible)
            DropHintText.Text = skipped > 0
                ? L.F("松开鼠标，将 {0} 个音视频文件加入转写队列（将跳过 {1} 个不支持项）", count, skipped)
                : L.F("松开鼠标，将 {0} 个音视频文件加入转写队列", count);
    }

    private void Panel_DragEnter(object sender, DragEventArgs e) => HandleDrag(e);
    private void Panel_DragOver(object sender, DragEventArgs e) => HandleDrag(e);
    private void Panel_DragLeave(object sender, DragEventArgs e) => SetDropHint(false);

    private void HandleDrag(DragEventArgs e)
    {
        if (adding) { e.Effects = DragDropEffects.None; e.Handled = true; SetDropHint(false); return; }
        var (valid, skipped) = ExtractDroppedFiles(e);
        e.Effects = valid.Length > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        SetDropHint(valid.Length > 0, valid.Length, skipped);
    }

    private void Panel_Drop(object sender, DragEventArgs e)
    {
        SetDropHint(false);
        e.Handled = true;
        if (adding) return;
        var (valid, skipped) = ExtractDroppedFiles(e);
        if (valid.Length == 0) { if (skipped > 0) { feedback = L.T("请检查录音格式、磁盘空间和权限。"); Refresh(); } return; }
        _ = WorkspaceViewModelBase.SafeRunAsync(() => EnqueueFilesAsync(valid, skipped));
    }

    private void PickFolder_Click(object sender, RoutedEventArgs e)
    {
        if (controller == null) return;
        var dlg = new OpenFolderDialog { Title = L.T("选择录音监听文件夹") };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        controller.Queue.Watch(dlg.FolderName);
        Refresh();
    }

    private void Pause_Click(object sender, RoutedEventArgs e) { if (controller != null) { controller.Queue.Pause(!controller.Queue.Paused); Refresh(); } }
    private void Detach_Click(object sender, RoutedEventArgs e) { if (controller != null) { controller.Queue.Watch(null); Refresh(); } }
    private void Open_Click(object sender, RoutedEventArgs e) { if (Selected?.State == InboxState.Complete) onOpenMeeting?.Invoke(Selected.Id); }
    private void Retry_Click(object sender, RoutedEventArgs e) { if (controller != null && Selected != null) { controller.Queue.Change(Selected.Id, InboxState.Queued); Refresh(); } }
    private void CancelJob_Click(object sender, RoutedEventArgs e) { if (controller != null && Selected != null) { controller.Cancel(Selected.Id); Refresh(); } }
    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (controller != null && Selected != null && Dialog.Confirm(Window.GetWindow(this), L.T("移除记录"), L.T("从队列中移除这条记录？"), L.T("移除"), danger: true, defaultCancel: true))
        {
            controller.Queue.Remove(Selected.Id);
            Refresh();
        }
    }

    private void Automation_Click(object sender, RoutedEventArgs e)
    {
        if (controller == null) return;
        var auto = AutoNotesCheck.IsChecked == true;
        if (auto && !controller.Ai.Usable)
        {
            AutoNotesCheck.IsChecked = false;
            Dialog.Warn(Window.GetWindow(this), L.T("录音收件箱"), L.T("请先在「设置 › 集成与云同步」中配置 AI 服务。"));
            return;
        }
        controller.Automation.SetNotify(NotifyCheck.IsChecked == true);
        controller.Automation.SetVoices(VoicesCheck.IsChecked == true);
        controller.Automation.Authorize(auto ? AiClient.TargetId(controller.Ai.Current) : null, controller.Queue.Items);
        Refresh();
    }
}

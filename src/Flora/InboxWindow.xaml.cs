using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Flora.Localization;
using Microsoft.Win32;

namespace Flora.App;

public partial class InboxWindow : Window
{
    private readonly InboxController controller;
    private RecordingInbox Queue => controller.Queue;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private sealed record Row(InboxItem Item, string Description);
    private InboxItem? Selected => (Rows.SelectedItem as Row)?.Item;
    private Row[] previous = [];
    private string? feedback;
    private bool adding;
    private bool closed;
    private static readonly HashSet<string> SupportedExtensions = new(
        RecordingInbox.Formats.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(f => f.Trim().TrimStart('*')),
        StringComparer.OrdinalIgnoreCase);

    internal static void ShowFor(Window owner, AppModel model)
    {
        if (model.Inbox is not { } controller)
        {
            MessageBox.Show(owner, L.T("无法保存队列，请检查磁盘空间和权限。"));
            return;
        }
        if (Application.Current.Windows.OfType<InboxWindow>().FirstOrDefault() is { } open)
        {
            open.WindowState = WindowState.Normal;
            if (owner.ShowActivated) open.Activate();
            return;
        }
        var window = new InboxWindow(controller) { Owner = owner, ShowActivated = owner.ShowActivated };
        if (!owner.ShowActivated)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = owner.Left;
            window.Top = owner.Top;
        }
        window.Show();
    }

    internal InboxWindow(InboxController controller)
    {
        this.controller = controller;
        InitializeComponent();
        timer.Tick += (_, _) => Refresh();
        Closed += (_, _) => { closed = true; timer.Stop(); };
        timer.Start();
        Refresh();
    }

    internal void Refresh()
    {
        var rows = Queue.Items.Where(i => i.Title.Length != 0).Reverse().Select(i => new Row(i,
            i.Recorded.ToLocalTime().ToString("g") + "   ·   " + L.T(i.State switch
            {
                InboxState.Queued => "排队中", InboxState.Working => "正在转写", InboxState.Waiting => "等待显存，稍后自动重试",
                InboxState.Cancelled => "已取消", InboxState.Failed => "转写失败", _ => "已完成"
            }) + (i.Message == null ? "" : "   ·   " + i.Message) +
            (i.State == InboxState.Complete && controller.NotesStatus(i.Id) is { } note ? "   ·   " + L.T(note) : ""))).ToArray();
        if (!previous.SequenceEqual(rows))
        {
            string? id = Selected?.Id;
            Rows.ItemsSource = previous = rows;
            Rows.SelectedItem = rows.FirstOrDefault(r => r.Item.Id == id) ?? rows.FirstOrDefault();
        }
        Empty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Pause.Visibility = Detach.Visibility = Queue.Folder == null ? Visibility.Collapsed : Visibility.Visible;
        var caption = Queue.Paused ? L.T("恢复监听") : L.T("暂停监听");
        if (!Equals(Pause.Content, caption)) UiText.Set(Pause, "Content", () => Queue.Paused ? L.T("恢复监听") : L.T("暂停监听"));
        Folder.Text = Queue.Folder ?? L.T("仅监听启用后新增或改动的文件，不扫描子目录。");
        var settings = controller.Automation;
        Notify.IsChecked = settings.Notify;
        Voices.IsChecked = settings.Voices;
        var approved = settings.Target;
        AutoNotes.IsChecked = approved != null;
        string? warning = settings.InvalidFile ? "无法保存设置，请检查磁盘空间和权限。"
            : approved != null && approved != AiClient.TargetId(controller.Ai.Current)
                ? "AI 服务已更改，请重新开启自动整理。" : null;
        Issue.Text = L.T(controller.QueueIssue ?? controller.FolderIssue ?? feedback ?? controller.AutomationIssue ?? warning ?? "");
        Selection(null, null);
    }

    private void Selection(object? sender, RoutedEventArgs? e)
    {
        if (Open == null) return;
        Open.IsEnabled = Selected?.State == InboxState.Complete;
        Retry.IsEnabled = Selected?.State is InboxState.Failed or InboxState.Cancelled or InboxState.Waiting;
        CancelJob.IsEnabled = Selected is { State: InboxState.Working or InboxState.Queued or InboxState.Waiting } job &&
            !controller.IsCommitting(job.Id);
        Remove.IsEnabled = Selected is { State: not InboxState.Working };
    }

    private async void AddFiles(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Filter = "Audio / Video|" + RecordingInbox.Formats };
        if (dlg.ShowDialog(this) != true) return;
        await EnqueueFilesAsync(dlg.FileNames);
    }

    private async Task EnqueueFilesAsync(IReadOnlyList<string> paths, int skippedUnsupported = 0)
    {
        if (adding) return;
        adding = true;
        Add.IsEnabled = false;
        int added = 0;
        int failed = 0;
        feedback = null;
        try
        {
            foreach (var path in paths)
            {
                if (closed) break;
                try
                {
                    var item = await Task.Run(() => Queue.AddAsync(path));
                    added++;
                    if (closed) break;
                    Refresh();
                    Rows.SelectedItem = previous.FirstOrDefault(r => r.Item.Id == item.Id);
                    if (Rows.SelectedItem != null) Rows.ScrollIntoView(Rows.SelectedItem);
                }
                catch { failed++; }
            }
        }
        finally
        {
            adding = false;
            if (!closed)
            {
                int totalFailed = failed + skippedUnsupported;
                if (added > 0 && totalFailed > 0)
                    feedback = L.F("已加入 {0} 个文件，{1} 个失败或不支持。请检查录音格式、磁盘空间和权限。", added, totalFailed);
                else if (added > 0)
                    feedback = L.F("已加入 {0} 个文件到转写队列。", added);
                else if (totalFailed > 0)
                    feedback = L.F("{0} 个文件未能加入，请检查录音格式、磁盘空间和权限。", totalFailed);
                Add.IsEnabled = true;
                Refresh();
            }
        }
    }

    private static bool IsSupportedInboxFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var full = Path.GetFullPath(path);
            if (Directory.Exists(full) || !File.Exists(full)) return false;
            var attrs = File.GetAttributes(full);
            if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
            var parent = Path.GetDirectoryName(full);
            for (var dir = parent != null ? new DirectoryInfo(parent) : null; dir != null; dir = dir.Parent)
            {
                if ((File.GetAttributes(dir.FullName) & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
            return SupportedExtensions.Contains(Path.GetExtension(full));
        }
        catch { return false; }
    }

    private static (string[] Valid, int Skipped) ExtractDroppedFiles(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) ||
            e.Data.GetData(DataFormats.FileDrop) is not string[] raw || raw.Length == 0)
            return ([], 0);
        var unique = raw.Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var valid = unique.Where(IsSupportedInboxFile).ToArray();
        return (valid, unique.Length - valid.Length);
    }

    private void SetDropHint(bool visible, int count = 0, int skipped = 0)
    {
        if (DropHintBanner == null) return;
        DropHintBanner.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible || DropHintText == null) return;
        DropHintText.Text = skipped > 0
            ? L.F("松开鼠标，将 {0} 个音视频文件加入转写队列（将跳过 {1} 个不支持项）", count, skipped)
            : count > 1
                ? L.F("松开鼠标，将 {0} 个音视频文件加入转写队列", count)
                : L.T("松开鼠标，将音视频文件加入转写队列");
    }

    private void HandleDrag(DragEventArgs e)
    {
        if (adding)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            SetDropHint(false);
            return;
        }
        var (valid, skipped) = ExtractDroppedFiles(e);
        bool ok = valid.Length > 0;
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        SetDropHint(ok, valid.Length, skipped);
    }

    private void Window_DragEnter(object sender, DragEventArgs e) => HandleDrag(e);
    private void Window_DragOver(object sender, DragEventArgs e) => HandleDrag(e);
    private void Window_DragLeave(object sender, DragEventArgs e) => SetDropHint(false);

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        SetDropHint(false);
        e.Handled = true;
        if (adding) return;
        var (valid, skipped) = ExtractDroppedFiles(e);
        if (valid.Length == 0)
        {
            if (skipped > 0)
            {
                feedback = L.T("请检查录音格式、磁盘空间和权限。");
                Refresh();
            }
            return;
        }
        await EnqueueFilesAsync(valid, skipped);
    }

    private static bool HasOpenComboBox(DependencyObject? root)
    {
        if (root == null) return false;
        if (root is ComboBox { IsDropDownOpen: true }) return true;
        if (root is not Visual && root is not System.Windows.Media.Media3D.Visual3D) return false;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
            if (HasOpenComboBox(VisualTreeHelper.GetChild(root, i))) return true;
        return false;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || Keyboard.Modifiers != ModifierKeys.None) return;
        if (Keyboard.FocusedElement is TextBoxBase) return;
        if (HasOpenComboBox(this)) return;
        e.Handled = true;
        Close();
    }

    private void Run(Action action)
    {
        feedback = null;
        try { action(); }
        catch { feedback = "无法保存队列，请检查磁盘空间和权限。"; }
        Refresh();
    }

    private void NotifyClick(object sender, RoutedEventArgs e) =>
        Run(() => controller.Automation.SetNotify(Notify.IsChecked == true));

    private void VoicesClick(object sender, RoutedEventArgs e)
    {
        bool enable = Voices.IsChecked == true;
        if (enable && MessageBox.Show(this, L.T("首次启用需下载本地声纹模型。声纹特征随会议保存，开启云同步时也会同步。姓名须手动确认。"),
            Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
        { Refresh(); return; }
        Run(() => controller.Automation.SetVoices(enable));
    }

    private void AutoNotesClick(object sender, RoutedEventArgs e)
    {
        var ai = controller.Ai;
        string? target = null;
        if (AutoNotes.IsChecked == true)
        {
            if (ai.Current is not { } provider || !ai.Usable)
            {
                feedback = "在「设置 › AI 服务」里接入一个大模型后可以生成纪要。";
                Refresh();
                ((App)Application.Current).OpenSettings();
                return;
            }
            target = AiClient.TargetId(provider);
            var service = Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out var url) ? url.Authority : provider.Name;
            if (MessageBox.Show(this, L.F("将新收件的逐字稿、发言人编号和会议时间发送至 {0}（{1}），生成标题、摘要、决定与待办。服务可能收费。不发送音频或微信记录。是否开启？", service, provider.Model),
                Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            { Refresh(); return; }
        }
        Run(() => controller.Automation.Authorize(target, controller.Queue.Items));
    }

    private async void Pick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = L.T("选择监听目录") };
        if (dialog.ShowDialog(this) == true && !string.Equals(dialog.FolderName, Queue.Folder, StringComparison.OrdinalIgnoreCase))
        {
            IsEnabled = false;
            try { await Task.Run(() => Queue.Watch(dialog.FolderName)); feedback = null; }
            catch { feedback = "请检查录音格式、磁盘空间和权限。"; }
            finally { IsEnabled = true; Refresh(); }
        }
    }

    private void Toggle(object sender, RoutedEventArgs e) => Run(() => Queue.Pause(!Queue.Paused));
    private void Forget(object sender, RoutedEventArgs e) => Run(() => Queue.Watch(null));
    private void CancelClick(object sender, RoutedEventArgs e) { if (Selected is { } i) Run(() => controller.Cancel(i.Id)); }
    private void RetryClick(object sender, RoutedEventArgs e) { if (Selected is { } i) Run(() => Queue.Change(i.Id, InboxState.Queued)); }
    private void RemoveClick(object sender, RoutedEventArgs e)
    {
        if (Selected is { } i && MessageBox.Show(this, L.T("移除任务和收件箱副本？原文件和已保存会议不受影响。"),
            Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            Run(() => Queue.Remove(i.Id));
    }
    private void ShowMeeting(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } i) return;
        if (((App)Application.Current).OpenSearchMeeting(i.Id, "")) Close();
        else { feedback = "会议已移除"; Refresh(); }
    }
    private void PhoneClick(object sender, RoutedEventArgs e) => new PhoneWindow(controller.Phone) { Owner = this }.ShowDialog();
    private void CloseClick(object sender, RoutedEventArgs e) => Close();
}

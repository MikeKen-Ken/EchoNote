using System.IO;
using System.Windows;
using Flora.Localization;
using Microsoft.Win32;

namespace Flora.App;

public partial class DeveloperBriefWindow : Window
{
    private readonly AppModel model;
    private readonly string sessionId;
    private ProjectNote[] context = [];
    private DeveloperBrief? brief;
    private CancellationTokenSource? pending;
    private string? displayedTarget;
    private string? approved;
    private bool changed, closed, replacing, invalidated;

    internal DeveloperBriefWindow(AppModel model, string sessionId)
    {
        this.model = model;
        this.sessionId = sessionId;
        InitializeComponent();
        Icon = Icons.Mark(64, false);
        model.FollowCaptureSetting(this);
        if (!ApplyContext([]))
        {
            MeetingTitle.Text = Title;
            Tell("请选择有逐字稿的已结束会议。");
            Refresh();
        }
        model.Ai.Changed += OnChange;
        model.Store.Changed += OnChange;
        ProjectMemory.Changed += OnChange;
        Closing += (_, e) =>
        {
            if (changed && !Confirm("未保存的文档将丢失，仍然关闭？")) e.Cancel = true;
        };
        Closed += (_, _) =>
        {
            closed = true;
            pending?.Cancel();
            model.Ai.Changed -= OnChange;
            model.Store.Changed -= OnChange;
            ProjectMemory.Changed -= OnChange;
        };
    }

    private void OnChange() => Dispatcher.BeginInvoke(() =>
    {
        if (closed) return;
        if (pending != null && (!Current() || Target != approved))
        {
            invalidated = true;
            pending.Cancel();
        }
        Refresh();
    });

    private string? Target => model.Ai.Usable ? AiClient.TargetId(model.Ai.Current) : null;

    private bool Current()
    {
        try
        {
            if (brief == null || !brief.Matches(model.Store.Snapshot(sessionId))) return false;
            return ProjectContext.IsCurrent(new ProjectMemory(Paths.Roaming), model.Store, context);
        }
        catch { return false; }
    }

    private void Refresh()
    {
        bool busy = pending != null;
        bool exists = brief != null;
        displayedTarget = Target;
        var provider = model.Ai.Current;
        var host = Uri.TryCreate(provider?.BaseUrl, UriKind.Absolute, out var url) ? url.Host : "";
        var label = $"{host} · {provider?.Model}";
        int count = brief?.Count ?? 0, selected = context.Length, batches = brief?.BatchCount ?? 0;
        UiText.Set(Scope, "Text", () => L.F("本场逐字稿 {0} 行 · 手选背景 {1} 条 · AI 分 {2} 段处理", count, selected, batches));
        bool tooLong = brief is { CanGenerate: false };
        bool configured = displayedTarget != null;
        UiText.Set(Service, "Text", () => tooLong ? L.T("内容过长，请分成较短的会议。当前仅提供本地底稿。")
            : configured ? L.F("所选服务为 {0}。确认后才发送原文，不发送编辑内容。", label)
            : L.T("未配置可用服务。可直接编辑并保存本地底稿。"));
        Pick.IsEnabled = exists && !busy;
        ClearContext.IsEnabled = selected > 0 && !busy;
        Generate.IsEnabled = exists && !tooLong && configured && !busy;
        Cancel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Restore.IsEnabled = !busy;
        Editor.IsReadOnly = busy || !exists;
        var folder = BoundExportFolder();
        UiText.Set(SaveToProject, "ToolTip", () => folder != null
            ? L.F("保存到项目目录：{0}", folder)
            : L.T("请先在侧边栏为所属项目分组绑定导出文件夹。"));
        UpdateExportActions(folder != null);
    }

    private string? BoundExportFolder()
    {
        var groupId = model.Store.GroupOf(sessionId);
        return groupId == null ? null : model.Store.GroupExportFolder(groupId);
    }

    private void UpdateExportActions() => UpdateExportActions(BoundExportFolder() != null);

    private void UpdateExportActions(bool hasBoundFolder)
    {
        if (Save == null || SaveToProject == null || CopyIdeContext == null) return;
        var canExport = pending == null && !string.IsNullOrWhiteSpace(Editor.Text);
        Save.IsEnabled = canExport;
        CopyIdeContext.IsEnabled = canExport && brief != null;
        SaveToProject.IsEnabled = canExport && brief != null && hasBoundFolder;
    }

    private void Tell(string key) => UiText.Set(Status, "Text", () => L.T(key));

    private bool Confirm(string key) => MessageBox.Show(this, L.T(key), Title, MessageBoxButton.YesNo,
        MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void Replace(string text, bool unsaved)
    {
        replacing = true;
        Editor.Text = text;
        Editor.IsUndoEnabled = false;
        Editor.IsUndoEnabled = true;
        Editor.CaretIndex = 0;
        Editor.ScrollToHome();
        replacing = false;
        changed = unsaved;
    }

    internal bool ApplyContext(ProjectNote[] notes)
    {
        if (pending != null) return false;
        bool ValidSelection()
        {
            if (ProjectContext.IsCurrent(new ProjectMemory(Paths.Roaming), model.Store, notes)) return true;
            Tell("背景已变更，请移除背景或重新选择。原文档已保留。");
            return false;
        }
        if (!ValidSelection() || (changed && (!Confirm("替换将丢弃未保存的编辑，是否继续？") || !ValidSelection()))) return false;
        try
        {
            if (model.Store.Snapshot(sessionId) is not { } session) throw new InvalidOperationException();
            var next = new DeveloperBrief(session, notes);
            var draft = next.LocalDraft();
            brief = next;
            context = notes.ToArray();
            MeetingTitle.Text = next.Title;
            Replace(draft, false);
            Refresh();
            Tell("本地底稿已就绪，没有发送数据。");
            return true;
        }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException)
        {
            Tell("请选择有逐字稿的已结束会议。");
            return false;
        }
    }

    private void Pick_Click(object sender, RoutedEventArgs e)
    {
        var picker = new ProjectContextPicker(model, context.FirstOrDefault()?.GroupId ?? model.Store.GroupOf(sessionId))
        { Owner = this };
        if (picker.ShowDialog() == true) ApplyContext(picker.Selected);
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => ApplyContext([]);
    private void Restore_Click(object sender, RoutedEventArgs e) => ApplyContext(context);

    private async void Generate_Click(object sender, RoutedEventArgs e)
    {
        if (pending != null || displayedTarget == null || brief is not { CanGenerate: true } input) return;
        string StaleMessage() => ProjectContext.IsCurrent(new ProjectMemory(Paths.Roaming), model.Store, context)
            ? "会议、背景或服务已变更。请重新核对并重建底稿。"
            : "背景已变更，请移除背景或重新选择。原文档已保留。";
        var destination = displayedTarget;
        if (!Current() || Target != destination) { Tell(StaleMessage()); return; }
        var prompt = L.T("向所选服务发送本场全部逐字稿和手选背景的类别及正文？可能产生费用，成功后将替换当前文档。")
            + "\n\n" + Scope.Text + "\n" + Service.Text;
        if (MessageBox.Show(this, prompt, Title, MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.No) != MessageBoxResult.Yes || closed) return;
        if (!Current() || Target != destination) { Tell(StaleMessage()); return; }

        using var run = pending = new CancellationTokenSource();
        invalidated = false;
        approved = destination;
        Refresh();
        Tell("正在生成，关闭窗口将停止请求。");
        try
        {
            var result = await input.GenerateAsync(model.Ai, destination, model.Notes.Language(),
                () => !closed && Current() && Target == destination, run.Token);
            if (closed) return;
            run.Token.ThrowIfCancellationRequested();
            if (!Current() || Target != destination) { Tell(StaleMessage()); return; }
            Replace(result, true);
            Tell("已生成 AI 草稿，请按行号核对原话。");
        }
        catch
        {
            if (!closed) Tell(invalidated || !Current() || Target != destination ? StaleMessage()
                : run.IsCancellationRequested ? "已取消，原文档保留。"
                : "生成失败或缺少可靠依据。原文档保留，可继续编辑或重试。");
        }
        finally
        {
            pending = null;
            approved = null;
            if (!closed) Refresh();
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => pending?.Cancel();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Editor_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (replacing || Save == null) return;
        changed = true;
        UpdateExportActions();
    }

    internal void WriteDocument(string path)
    {
        DeveloperBrief.Save(path, Editor.Text);
        changed = false;
        Tell("已保存 Markdown 文件。");
    }

    private void SaveToProject_Click(object sender, RoutedEventArgs e)
    {
        if (pending != null || string.IsNullOrWhiteSpace(Editor.Text)) return;
        var folder = BoundExportFolder();
        if (folder == null)
        {
            Refresh();
            Tell("当前会议所属分组未绑定导出文件夹。");
            return;
        }
        var session = model.Store.Snapshot(sessionId);
        if (session == null)
        {
            Tell("会议已不存在，请使用「另存为 Markdown」保存。");
            return;
        }
        if (SessionGroupExport.TryWriteDeveloperBrief(session, folder, Editor.Text, out var writtenPath) && writtenPath != null)
        {
            changed = false;
            var fileName = Path.GetFileName(writtenPath);
            UiText.Set(Status, "Text", () => L.F("已保存到项目目录：{0}", fileName));
        }
        else
        {
            Tell("保存到项目目录失败，请检查分组绑定的文件夹权限。");
        }
    }

    private void CopyIdeContext_Click(object sender, RoutedEventArgs e)
    {
        if (pending != null || string.IsNullOrWhiteSpace(Editor.Text)) return;
        var session = model.Store.Snapshot(sessionId);
        if (session == null)
        {
            Tell("会议已不存在，请先复制编辑区内容。");
            return;
        }
        var groupId = model.Store.GroupOf(sessionId);
        var groupName = groupId == null ? null : model.Store.Groups.FirstOrDefault(g => g.Id == groupId)?.Name;
        var payload = SessionGroupExport.FormatIdeContext(session, Editor.Text, groupName);
        try
        {
            Clipboard.SetDataObject(payload, true);
            Tell("已复制 IDE 开发上下文");
        }
        catch
        {
            Tell("复制失败，请检查剪贴板是否被其他程序占用。");
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Filter = "Markdown (*.md)|*.md", FileName = $"EchoNote-{DateTime.Now:yyyyMMdd-HHmmss}.md",
            DefaultExt = ".md", AddExtension = true, OverwritePrompt = true, AddToRecent = false
        };
        if (dialog.ShowDialog(this) != true) return;
        try { WriteDocument(dialog.FileName); }
        catch { Tell("未能保存，请检查文件名和目录权限。"); }
    }
}

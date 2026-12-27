using System.IO;
using System.Windows;
using System.Windows.Controls;
using Flora.App.ViewModels;
using Flora.Localization;
using Microsoft.Win32;

namespace Flora.App.Workspaces.Inspector;

/// Inspector drawer panel for generating & exporting PRD / Dev Briefs (replaces DeveloperBriefWindow).
public partial class DevBriefInspectorPanel : UserControl
{
    private AppModel? model;
    private string? sessionId;
    private ProjectNote[] context = [];
    private DeveloperBrief? brief;
    private CancellationTokenSource? pending;
    private string? displayedTarget;
    private string? approved;
    private bool changed;
    private bool replacing;
    private bool hooked;

    public DevBriefInspectorPanel()
    {
        InitializeComponent();
        Unloaded += (_, _) => CancelGeneration();
    }

    public void Bind(AppModel appModel, string? sid)
    {
        if (!string.Equals(sessionId, sid, StringComparison.Ordinal))
        {
            CancelGeneration();
            context = [];
            changed = false;
        }
        model = appModel;
        sessionId = sid;
        if (!hooked)
        {
            hooked = true;
            model.Ai.Changed += OnExternalChange;
            model.Store.Changed += OnExternalChange;
            ProjectMemory.Changed += OnExternalChange;
        }
        if (!ApplyContext([]))
        {
            MeetingTitle.Text = L.T("开发需求与任务清单");
            Tell("请选择有逐字稿的已结束会议。");
            Refresh();
        }
    }

    private void OnExternalChange() => Dispatcher.BeginInvoke(() =>
    {
        if (pending != null && (!Current() || Target != approved)) CancelGeneration();
        Refresh();
    });

    private void CancelGeneration()
    {
        try { pending?.Cancel(); } catch { }
    }

    private string? Target => model?.Ai.Usable == true ? AiClient.TargetId(model.Ai.Current) : null;

    private bool Current()
    {
        try
        {
            if (model == null || sessionId == null || brief == null) return false;
            if (!brief.Matches(model.Store.Snapshot(sessionId))) return false;
            return ProjectContext.IsCurrent(new ProjectMemory(Paths.Roaming), model.Store, context);
        }
        catch { return false; }
    }

    private void Refresh()
    {
        if (model == null) return;
        var busy = pending != null;
        var exists = brief != null;
        displayedTarget = Target;
        var provider = model.Ai.Current;
        var host = Uri.TryCreate(provider?.BaseUrl, UriKind.Absolute, out var url) ? url.Host : "";
        var label = $"{host} · {provider?.Model}";
        Scope.Text = L.F("本场逐字稿 {0} 行 · 手选背景 {1} 条 · AI 分 {2} 段处理", brief?.Count ?? 0, context.Length, brief?.BatchCount ?? 0);
        var tooLong = brief is { CanGenerate: false };
        var configured = displayedTarget != null;
        Service.Text = tooLong ? L.T("内容过长，请分成较短的会议。当前仅提供本地底稿。")
            : configured ? L.F("所选服务为 {0}。确认后才发送原文，不发送编辑内容。", label)
            : L.T("未配置可用服务。可直接编辑并保存本地底稿。");
        PickBtn.IsEnabled = exists && !busy;
        ClearContextBtn.IsEnabled = context.Length > 0 && !busy;
        GenerateBtn.IsEnabled = exists && !tooLong && configured && !busy;
        CancelBtn.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        RestoreBtn.IsEnabled = !busy;
        Editor.IsReadOnly = busy || !exists;
        UpdateExportActions();
    }

    private string? BoundExportFolder()
    {
        if (model == null || sessionId == null) return null;
        var groupId = model.Store.GroupOf(sessionId);
        return groupId == null ? null : model.Store.GroupExportFolder(groupId);
    }

    private void UpdateExportActions()
    {
        var hasBound = BoundExportFolder() != null;
        var canExport = pending == null && !string.IsNullOrWhiteSpace(Editor.Text);
        SaveBtn.IsEnabled = canExport;
        CopyIdeContextBtn.IsEnabled = canExport && brief != null;
        SaveToProjectBtn.IsEnabled = canExport && brief != null && hasBound;
    }

    private void Tell(string key) => Status.Text = L.T(key);

    private void Replace(string text, bool unsaved)
    {
        replacing = true;
        Editor.Text = text;
        Editor.CaretIndex = 0;
        Editor.ScrollToHome();
        replacing = false;
        changed = unsaved;
    }

    private bool ApplyContext(ProjectNote[] notes)
    {
        if (model == null || sessionId == null || pending != null) return false;
        if (!ProjectContext.IsCurrent(new ProjectMemory(Paths.Roaming), model.Store, notes))
        {
            Tell("背景已变更，请移除背景或重新选择。原文档已保留。");
            return false;
        }
        if (changed && !Dialog.Confirm(Window.GetWindow(this), L.T("开发需求与任务清单"), L.T("替换将丢弃未保存的编辑，是否继续？"), L.T("确定"), danger: true))
            return false;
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
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException)
        {
            brief = null;
            Replace("", false);
            return false;
        }
    }

    private void Pick_Click(object sender, RoutedEventArgs e)
    {
        if (model == null || sessionId == null) return;
        var picker = new ProjectContextPicker(model, context.FirstOrDefault()?.GroupId ?? model.Store.GroupOf(sessionId))
        { Owner = Window.GetWindow(this) };
        if (picker.ShowDialog() == true) ApplyContext(picker.Selected);
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => ApplyContext([]);
    private void Restore_Click(object sender, RoutedEventArgs e) => ApplyContext(context);
    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelGeneration();
    private void Editor_Changed(object sender, TextChangedEventArgs e) { if (!replacing) { changed = true; UpdateExportActions(); } }

    private void Generate_Click(object sender, RoutedEventArgs e) => _ = WorkspaceViewModelBase.SafeRunAsync(GenerateAsync);

    private async Task GenerateAsync()
    {
        if (model == null || sessionId == null || pending != null || displayedTarget == null || brief is not { CanGenerate: true } input) return;
        var destination = displayedTarget;
        if (!Current() || Target != destination) { Tell("会议、背景或服务已变更。请重新核对并重建底稿。"); return; }
        var prompt = L.T("向所选服务发送本场全部逐字稿和手选背景的类别及正文？可能产生费用，成功后将替换当前文档。") + "\n\n" + Scope.Text + "\n" + Service.Text;
        if (!Dialog.Confirm(Window.GetWindow(this), L.T("开发需求与任务清单"), prompt, L.T("发送"), defaultCancel: true)) return;

        using var run = pending = new CancellationTokenSource();
        approved = destination;
        Refresh();
        Tell("正在生成，请稍候…");
        try
        {
            var result = await input.GenerateAsync(model.Ai, destination, model.Notes.Language(), () => Current() && Target == destination, run.Token);
            run.Token.ThrowIfCancellationRequested();
            if (!Current() || Target != destination) { Tell("背景或会议已变更。"); return; }
            Replace(result, true);
            Tell("已生成 AI 草稿，请按行号核对原话。");
        }
        catch (OperationCanceledException) { Tell("已取消，原文档保留。"); }
        catch { Tell("生成失败或缺少可靠依据。原文档保留，可继续编辑或重试。"); }
        finally { pending = null; approved = null; Refresh(); }
    }

    private void SaveToProject_Click(object sender, RoutedEventArgs e)
    {
        if (model == null || sessionId == null || pending != null || string.IsNullOrWhiteSpace(Editor.Text)) return;
        var folder = BoundExportFolder();
        if (folder == null) { Tell("当前会议所属分组未绑定导出文件夹。"); return; }
        var session = model.Store.Snapshot(sessionId);
        if (session == null) { Tell("会议已不存在，请使用「另存为 Markdown」保存。"); return; }
        if (SessionGroupExport.TryWriteDeveloperBrief(session, folder, Editor.Text, out var writtenPath) && writtenPath != null)
        {
            changed = false;
            Status.Text = L.F("已保存到项目目录：{0}", Path.GetFileName(writtenPath));
        }
        else Tell("保存到项目目录失败，请检查分组绑定的文件夹权限。");
    }

    private void CopyIdeContext_Click(object sender, RoutedEventArgs e)
    {
        if (model == null || sessionId == null || pending != null || string.IsNullOrWhiteSpace(Editor.Text)) return;
        var session = model.Store.Snapshot(sessionId);
        if (session == null) return;
        var groupId = model.Store.GroupOf(sessionId);
        var groupName = groupId == null ? null : model.Store.Groups.FirstOrDefault(g => g.Id == groupId)?.Name;
        var payload = SessionGroupExport.FormatIdeContext(session, Editor.Text, groupName);
        try { Clipboard.SetDataObject(payload, true); Tell("已复制 IDE 开发上下文"); }
        catch { Tell("复制失败，请检查剪贴板是否被其他程序占用。"); }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Filter = "Markdown (*.md)|*.md",
            FileName = $"EchoNote-{DateTime.Now:yyyyMMdd-HHmmss}.md",
            DefaultExt = ".md",
            AddExtension = true,
            OverwritePrompt = true,
            AddToRecent = false,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try { DeveloperBrief.Save(dialog.FileName, Editor.Text); changed = false; Tell("已保存 Markdown 文件。"); }
        catch { Tell("未能保存，请检查文件名和目录权限。"); }
    }
}

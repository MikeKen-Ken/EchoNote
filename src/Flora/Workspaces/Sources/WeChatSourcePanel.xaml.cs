using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Flora.App.ViewModels;
using Flora.Localization;
using Microsoft.Win32;

namespace Flora.App.Workspaces.Sources;

/// WeChat folder link, single-file preview, and search panel inside SourcesImportWorkspace (absorbs WeChatWindow).
public partial class WeChatSourcePanel : UserControl
{
    public sealed record HitRow(string Header, string Text, Evidence Source);

    private AppModel? model;
    private WeChatPreference? preference;
    private WeChatSharedCache? sharedCache;
    private WeChatToolHelper? toolHelper;
    private Func<Evidence, bool>? onOpenEvidence;
    private Action<bool>? onPrivacyChanged;
    private IDisposable? cacheLease;
    private string? linked;
    private string? singleFile;
    private IReadOnlyList<WeChatMessage> messages = [];
    private bool busy;
    private bool hooked;

    public WeChatSourcePanel()
    {
        InitializeComponent();
        Unloaded += (_, _) =>
        {
            if (hooked && sharedCache != null)
            {
                hooked = false;
                sharedCache.Updated -= OnSharedCacheUpdated;
            }
            cacheLease?.Dispose();
            cacheLease = null;
        };
    }

    internal void Bind(AppModel appModel, WeChatPreference pref, WeChatSharedCache cache, Func<Evidence, bool> openEvidence, Action<bool> privacyChanged)
    {
        model = appModel;
        preference = pref;
        sharedCache = cache;
        toolHelper ??= new WeChatToolHelper(pref.Profile);
        onOpenEvidence = openEvidence;
        onPrivacyChanged = privacyChanged;
        cacheLease ??= sharedCache.Attach();
        if (!hooked)
        {
            hooked = true;
            sharedCache.Updated += OnSharedCacheUpdated;
        }
        _ = WorkspaceViewModelBase.SafeRunAsync(RestoreAsync);
    }

    private void OnSharedCacheUpdated(WeChatSharedState state) => Dispatcher.BeginInvoke(() =>
    {
        if (singleFile != null) return;
        if (state.FolderPath == null) { NoSource(); return; }
        if (state.Folder != null) ApplyFolder(state.FolderPath, state.Folder);
        else InfoText.Text = L.T("目录不可用，将自动重试。");
    });

    private async Task RestoreAsync()
    {
        if (preference == null || sharedCache == null) return;
        try { linked = preference.Load(); }
        catch { NoSource(); return; }
        if (linked == null) { NoSource(); return; }
        var cached = sharedCache.Current;
        if (cached.Folder == null && sharedCache.IsScanning)
            cached = await sharedCache.EnsureLoadedAsync();
        if (cached.Folder != null && !cached.ReadFailed && string.Equals(cached.FolderPath, linked, StringComparison.OrdinalIgnoreCase))
            ApplyFolder(linked, cached.Folder);
        else
            await ScanPathAsync(linked, remember: false);
    }

    private void NoSource()
    {
        linked = singleFile = null;
        messages = [];
        SourceNameText.Text = "";
        InfoText.Text = L.T("关联后仅在本机记住目录。微信记录只读，不上传或同步。");
        CoverageText.Visibility = Visibility.Collapsed;
        UpdateControls();
        RenderResults();
        onPrivacyChanged?.Invoke(false);
    }

    private void ApplyFolder(string path, WeChatFolder result)
    {
        linked = path;
        singleFile = null;
        SourceNameText.Text = path;
        InfoText.Text = L.F("{0} 个文件 · 跳过 {1} 项 · 每 8 秒自动检查", result.FileCount, result.Skipped);
        messages = result.Messages;
        CoverageText.Visibility = Visibility.Visible;
        CoverageText.Text = result.Coverage.First is { } first && result.Coverage.Last is { } last
            ? L.F("可见消息 {0} 至 {1}", first.ToString("yyyy-MM-dd HH:mm"), last.ToString("yyyy-MM-dd HH:mm"))
            : "";
        UpdateControls();
        RenderResults();
        onPrivacyChanged?.Invoke(messages.Count > 0);
    }

    private void UpdateControls()
    {
        LinkBtn.IsEnabled = ChooseBtn.IsEnabled = ReloadBtn.IsEnabled = ForgetBtn.IsEnabled = !busy;
        ForgetBtn.Visibility = linked == null ? Visibility.Collapsed : Visibility.Visible;
        ReloadBtn.Visibility = singleFile == null && linked == null ? Visibility.Collapsed : Visibility.Visible;
        ReloadBtn.Content = singleFile != null && linked != null ? L.T("返回目录") : L.T("刷新");
        LinkBtn.Content = linked == null ? L.T("关联微信导出目录") : L.T("更换目录");
    }

    private void Link_Click(object sender, RoutedEventArgs e)
    {
        if (sharedCache == null) return;
        using var pause = sharedCache.PausePolling();
        var picker = new OpenFolderDialog { Title = L.T("关联微信导出目录"), AddToRecent = false };
        if (MainWindow.DirectoryExists(linked)) picker.InitialDirectory = linked;
        if (picker.ShowDialog(Window.GetWindow(this)) == true)
            _ = WorkspaceViewModelBase.SafeRunAsync(() => ScanPathAsync(picker.FolderName, remember: true));
    }

    private void Choose_Click(object sender, RoutedEventArgs e)
    {
        if (sharedCache == null) return;
        using var pause = sharedCache.PausePolling();
        var picker = new OpenFileDialog { Title = L.T("选择导出文件"), Filter = "WeChat (*_parsed.json)|*_parsed.json|JSON (*.json)|*.json", AddToRecent = false };
        if (picker.ShowDialog(Window.GetWindow(this)) == true)
            _ = WorkspaceViewModelBase.SafeRunAsync(() => OpenSingleAsync(picker.FileName));
    }

    private void Reload_Click(object sender, RoutedEventArgs e)
    {
        if (linked != null) _ = WorkspaceViewModelBase.SafeRunAsync(() => ScanPathAsync(linked, remember: false));
        else if (singleFile != null) _ = WorkspaceViewModelBase.SafeRunAsync(() => OpenSingleAsync(singleFile));
    }

    private void Forget_Click(object sender, RoutedEventArgs e)
    {
        preference?.Save(null);
        NoSource();
    }

    private async Task ScanPathAsync(string path, bool remember)
    {
        if (sharedCache == null || busy) return;
        busy = true;
        UpdateControls();
        InfoText.Text = L.T("正在读取文件…");
        try
        {
            var outcome = await sharedCache.ScanAndPublishAsync(path, remember: remember, automatic: false, forceRescan: true);
            if (outcome.State.Folder != null) ApplyFolder(path, outcome.State.Folder);
            else InfoText.Text = L.T("目录不可用，请选择其他目录。");
        }
        finally { busy = false; UpdateControls(); }
    }

    private async Task OpenSingleAsync(string path)
    {
        if (busy) return;
        busy = true;
        UpdateControls();
        try
        {
            var folder = await Task.Run(() => WeChatSnapshot.ReadExport(path, CancellationToken.None));
            singleFile = path;
            SourceNameText.Text = path;
            messages = folder.Rows;
            InfoText.Text = L.F("已打开单文件导出 · {0} 条消息", messages.Count);
            RenderResults();
            onPrivacyChanged?.Invoke(messages.Count > 0);
        }
        catch { InfoText.Text = L.T("无法读取该导出文件。"); }
        finally { busy = false; UpdateControls(); }
    }

    private void Query_TextChanged(object sender, TextChangedEventArgs e)
    {
        var has = !string.IsNullOrEmpty(QueryBox.Text);
        QueryHint.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        ClearQueryBtn.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        RenderResults();
    }

    private void ClearQuery_Click(object sender, RoutedEventArgs e) { QueryBox.Clear(); QueryBox.Focus(); }

    private void RenderResults()
    {
        if (model == null) return;
        var q = (QueryBox.Text ?? "").Trim();
        var rows = new List<HitRow>();
        foreach (var m in messages)
        {
            if (q.Length > 0 && !m.Matches(q)) continue;
            var e = Evidence.From(m);
            rows.Add(new HitRow($"{L.T("微信")} · {e.LocalTime:yyyy-MM-dd HH:mm} · {e.Source}", m.Text, e));
            if (rows.Count >= 120) break;
        }
        if (q.Length > 0)
        {
            foreach (var s in model.Store.All)
            {
                if (!SessionSearch.Matches(s, q) || model.Store.Snapshot(s.Id) is not { } snap) continue;
                foreach (var e in Evidence.From(snap).Where(x => x.Matches(q)).Take(5))
                    rows.Add(new HitRow($"{L.T("会议")} · {e.LocalTime:yyyy-MM-dd HH:mm} · {e.Source}", e.Text, e));
                if (rows.Count >= 200) break;
            }
        }
        RowsList.ItemsSource = rows;
    }

    private void Row_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RowsList.SelectedItem is HitRow row) onOpenEvidence?.Invoke(row.Source);
    }

    private void LaunchTool_Click(object sender, RoutedEventArgs e) =>
        _ = WorkspaceViewModelBase.SafeRunAsync(() => toolHelper?.LaunchAsync(Window.GetWindow(this)) ?? Task.CompletedTask);

    private void ChangeTool_Click(object sender, RoutedEventArgs e) =>
        _ = WorkspaceViewModelBase.SafeRunAsync(() => toolHelper?.ChangeAsync(Window.GetWindow(this)) ?? Task.CompletedTask);
}

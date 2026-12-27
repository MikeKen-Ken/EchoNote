using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Flora.Localization;
using Microsoft.Win32;

namespace Flora.App;

public partial class WeChatWindow : Window
{
    private readonly WeChatPreference preference = ((App)Application.Current).SearchPreference;
    private readonly WeChatSharedCache sharedCache = ((App)Application.Current).WeChatCache;
    private readonly CancellationTokenSource lifetime = new();
    private IDisposable? cacheLease;
    private CancellationTokenSource? search;
    private IReadOnlyList<WeChatMessage> messages = [];
    internal event Action<IReadOnlyList<WeChatMessage>, bool>? SourceChanged;
    private WeChatFolder? snapshot;
    private string? linked, singleFile;
    private bool busy, closed;
    private int meetingsChanged;
    internal Task ResultsReady { get; private set; } = Task.CompletedTask;
    internal Task InitialLoad { get; private set; } = Task.CompletedTask;

    internal static void OpenFor(Window owner, string query = "")
    {
        if (Application.Current.Windows.OfType<WeChatWindow>().FirstOrDefault() is { } existing)
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            if (query.Length > 0) existing.Query.Text = query;
            if (owner.ShowActivated) existing.Activate();
            return;
        }
        var window = new WeChatWindow { Owner = owner, ShowActivated = owner.ShowActivated };
        if (!owner.ShowActivated)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = owner.Left;
            window.Top = owner.Top;
        }
        window.Show();
        window.Query.Text = query;
        window.Query.Focus();
        window.InitialLoad = window.RestoreAsync();
    }

    private WeChatWindow()
    {
        InitializeComponent();
        if (Application.Current is App && App.Model is { } appModel) appModel.FollowCaptureSetting(this);
        PreviewKeyDown += Window_PreviewKeyDown;
        Icon = Icons.Mark(64, false);
        L.Changed += LanguageChanged;
        App.Model.Store.Changed += MeetingsChanged;
        sharedCache.Updated += OnSharedCacheUpdated;
        sharedCache.PollTicked += OnSharedPollTicked;
        cacheLease = sharedCache.Attach();
        Closed += (_, _) =>
        {
            closed = true;
            sharedCache.Updated -= OnSharedCacheUpdated;
            sharedCache.PollTicked -= OnSharedPollTicked;
            cacheLease?.Dispose();
            cacheLease = null;
            L.Changed -= LanguageChanged;
            App.Model.Store.Changed -= MeetingsChanged;
            lifetime.Cancel();
            lifetime.Dispose();
            snapshot = null;
            ChatPreview.Clear();
            RelatedMedia.Children.Clear();
            messages = [];
            SourceChanged?.Invoke(messages, false);
            Rows.ItemsSource = null;
        };
    }

    private void LanguageChanged() => QueueResults(preserve: true);
    private void MeetingsChanged() => Interlocked.Exchange(ref meetingsChanged, 1);

    private void OnSharedPollTicked()
    {
        if (busy || closed) return;
        if (Interlocked.Exchange(ref meetingsChanged, 0) != 0 && Query.Text.Trim().Length > 0)
            QueueResults(preserve: true);
    }

    private void OnSharedCacheUpdated(WeChatSharedState state)
    {
        if (busy || closed) return;
        // Single-file temporary preview stays isolated from folder snapshots.
        if (singleFile != null)
        {
            if (state.FolderPath == null && !state.ReadFailed && linked != null)
            {
                linked = null;
                Controls(false);
            }
            return;
        }
        if (state.FolderPath == null)
        {
            if (state.ReadFailed)
            {
                NoSource();
                Notice("无法读取目录设置，请重新关联。");
            }
            else if (linked != null || snapshot != null)
            {
                NoSource();
            }
            return;
        }
        if (state.ReadFailed || state.Folder == null)
        {
            linked = state.FolderPath;
            SourceName.Text = state.FolderPath;
            Notice("目录不可用，将自动重试。");
            if (snapshot != null)
            {
                snapshot = null;
                ClearMessages();
                QueueResults();
            }
            Controls(false);
            return;
        }
        ApplyLoadedFolder(state.FolderPath, state.Folder, state.Automatic);
        Controls(false);
    }

    private void ApplyFolderInfo(WeChatFolder result) =>
        UiText.Set(Info, "Text", () => L.F("{0} 个文件 · 跳过 {1} 项 · 每 8 秒自动检查", result.FileCount, result.Skipped)
            + (result.Limited ? L.T(" · 已达上限，请选更小的目录。") : ""));

    private void ApplyLoadedFolder(string path, WeChatFolder result, bool automatic)
    {
        linked = path;
        singleFile = null;
        SourceName.Text = path;
        ApplyFolderInfo(result);
        if (ReferenceEquals(snapshot, result)) return;
        snapshot = result;
        ShowMessages(result.Messages, result.Coverage);
        QueueResults(preserve: automatic);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private async Task RestoreAsync()
    {
        try { linked = preference.Load(); }
        catch (Exception e) when (WeChatFolder.ReadError(e))
        {
            NoSource();
            Notice("无法读取目录设置，请重新关联。");
            return;
        }
        if (linked == null) { NoSource(); return; }

        var cached = sharedCache.Current;
        if (cached.Folder == null && sharedCache.IsScanning)
        {
            Controls(true);
            Notice("正在读取文件…");
            try { cached = await sharedCache.EnsureLoadedAsync(); }
            finally { if (!closed) Controls(false); }
            if (closed) return;
        }
        if (cached.Folder != null && !cached.ReadFailed &&
            string.Equals(cached.FolderPath, linked, StringComparison.OrdinalIgnoreCase))
        {
            ApplyLoadedFolder(linked, cached.Folder, automatic: false);
            Controls(false);
            return;
        }
        await RefreshAsync(linked);
    }

    private void Notice(string message) => UiText.Set(Info, "Text", () => L.T(message));

    private void NoSource()
    {
        linked = singleFile = null;
        snapshot = null;
        ClearMessages();
        SourceName.Text = "";
        Notice("关联后仅在本机记住目录。微信记录只读，不上传或同步。");
        Controls(false);
        QueueResults();
    }

    private void ClearMessages()
    {
        ChatPreview.Clear();
        RelatedMedia.Children.Clear();
        messages = [];
        SourceChanged?.Invoke(messages, false);
        Coverage.Visibility = Visibility.Collapsed;
        Coverage.Text = "";
    }

    private void ShowMessages(IReadOnlyList<WeChatMessage> source, WeChatCoverage coverage)
    {
        ChatPreview.Clear();
        RelatedMedia.Children.Clear();
        messages = source;
        SourceChanged?.Invoke(messages, snapshot != null || messages.Count > 0);
        Coverage.Visibility = Visibility.Visible;
        UiText.Set(Coverage, "Text", () =>
        {
            var parts = new List<string>();
            if (coverage.Watermark is { } watermark)
                parts.Add(L.F("最近导出标记 {0}", watermark.ToString("yyyy-MM-dd HH:mm")));
            if (coverage.ModifiedUtc is { } modified)
                parts.Add(L.F("文件修改 {0}", modified.ToLocalTime().ToString("yyyy-MM-dd HH:mm")));
            if (coverage.First is { } first && coverage.Last is { } last)
                parts.Add(L.F("可见消息 {0} 至 {1}", first.ToString("yyyy-MM-dd HH:mm"), last.ToString("yyyy-MM-dd HH:mm")));
            if (coverage.Undated > 0) parts.Add(L.F("{0} 条缺少完整日期", coverage.Undated));
            return string.Join(" · ", parts);
        });
    }

    private void Research_Click(object sender, RoutedEventArgs e) =>
        ResearchWindow.OpenFor(this, messages, Query.Text.Trim(), linked != null && snapshot != null || singleFile != null && messages.Count > 0);

    private void Controls(bool loading)
    {
        busy = loading;
        Link.IsEnabled = Choose.IsEnabled = Reload.IsEnabled = Forget.IsEnabled = !loading;
        Forget.Visibility = linked == null ? Visibility.Collapsed : Visibility.Visible;
        Reload.Visibility = singleFile == null && linked == null ? Visibility.Collapsed : Visibility.Visible;
        UiText.Set(Reload, "Content", () => singleFile != null && linked != null ? L.T("返回目录") : L.T("刷新"));
        UiText.Set(Link, "Content", () => linked == null ? L.T("关联微信导出目录") : L.T("更换目录"));
    }

    private bool Pick(CommonDialog picker)
    {
        // The native dialog pumps dispatcher messages. A poll here could swallow the chosen path.
        using var _ = sharedCache.PausePolling();
        return picker.ShowDialog(this) == true && !closed;
    }

    private async void Link_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = L.T("关联微信导出目录"), AddToRecent = false };
        if (Directory.Exists(linked)) picker.InitialDirectory = linked;
        if (Pick(picker)) await RefreshAsync(picker.FolderName, remember: true);
    }

    private async void Reload_Click(object sender, RoutedEventArgs e)
    {
        if (linked != null) await RefreshAsync(linked);
        else if (singleFile != null) await OpenAsync(singleFile);
    }

    private void Forget_Click(object sender, RoutedEventArgs e)
    {
        try { preference.Save(null); }
        catch (Exception ex) when (WeChatFolder.ReadError(ex))
        {
            Notice("未能保存目录设置，原关联未变。");
            return;
        }
        NoSource();
    }

    internal async Task RefreshAsync(string path, bool remember = false, bool automatic = false)
    {
        if (busy || closed) return;
        var token = lifetime.Token;
        var previous = automatic ? snapshot : null;
        Controls(true);
        if (!automatic) Notice("正在读取文件…");
        try
        {
            var outcome = await sharedCache.ScanAndPublishAsync(
                path,
                remember: remember,
                automatic: automatic,
                forceRescan: !automatic,
                externalCt: token);
            if (closed || outcome.Status == WeChatScanStatus.Cancelled) return;
            if (outcome.Status == WeChatScanStatus.SaveFailed)
            {
                Notice("未能保存目录设置，原关联未变。");
                return;
            }
            if (outcome.Status == WeChatScanStatus.ReadFailed || outcome.State.Folder == null)
            {
                if (remember) Notice("目录不可用，请选择其他目录。");
                else
                {
                    singleFile = null;
                    SourceName.Text = path;
                    Notice("目录不可用，将自动重试。");
                    if (snapshot != null || !automatic)
                    {
                        snapshot = null;
                        ClearMessages();
                        QueueResults();
                    }
                }
                return;
            }
            var result = outcome.State.Folder;
            linked = path;
            singleFile = null;
            SourceName.Text = path;
            ApplyFolderInfo(result);
            if (ReferenceEquals(result, previous)) return;
            snapshot = result;
            ShowMessages(result.Messages, result.Coverage);
            QueueResults(preserve: automatic);
        }
        finally { if (!closed) Controls(false); }
    }

    private async void Choose_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = L.T("选择导出文件"),
            Filter = "WeChat (*_parsed.json)|*_parsed.json|JSON (*.json)|*.json",
            AddToRecent = false,
            RestoreDirectory = true
        };
        if (Pick(picker)) await OpenAsync(picker.FileName);
    }

    internal async Task OpenAsync(string path)
    {
        if (busy || closed) return;
        var token = lifetime.Token;
        Controls(true);
        snapshot = null;
        singleFile = path;
        ClearMessages();
        SourceName.Text = Path.GetFileName(path);
        Notice("正在读取文件…");
        QueueResults();
        try
        {
            var (result, coverage) = await Task.Run(() =>
            {
                var export = WeChatSnapshot.ReadExport(path, token);
                return (export.Rows, WeChatCoverage.Measure([export], export.Rows));
            }, token);
            if (closed) return;
            ShowMessages(result, coverage);
            Notice("仅本次查看此文件，未更改目录设置。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (WeChatFolder.ReadError(ex))
        {
            if (!closed) Notice(ex is WeChatSnapshot.TooManyMessagesException ? "文件超过 20 万条消息，请分段导出。"
                : ex is InvalidDataException ? "文件超过 32 MB，请按日期分段导出。"
                : "无法读取，请选择完整的微信导出 JSON 文件。");
        }
        finally
        {
            if (!closed)
            {
                Controls(false);
                QueueResults();
            }
        }
        await ResultsReady;
    }

    private void ClearQuery_Click(object sender, RoutedEventArgs e)
    {
        Query.Clear();
        Query.Focus();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            Query.Focus();
            Query.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (Query.Text.Length > 0)
            {
                Query.Clear();
                Query.Focus();
            }
            else
            {
                Close();
            }
            e.Handled = true;
        }
    }

    private void Query_Changed(object sender, TextChangedEventArgs e)
    {
        ChatPreview?.Clear();
        RelatedMedia?.Children.Clear();
        var hasText = Query.Text.Length > 0;
        Hint.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        if (ClearQueryBtn != null) ClearQueryBtn.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        QueueResults(debounce: true);
    }

    private void QueueResults(bool debounce = false, bool preserve = false)
    {
        if (closed) return;
        search?.Cancel();
        search = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        ResultsReady = ShowResultsAsync(search, debounce, preserve);
    }

    private async Task ShowResultsAsync(CancellationTokenSource request, bool debounce, bool preserve)
    {
        var term = Query.Text.Trim();
        var source = messages;
        var token = request.Token;
        var prior = preserve ? Rows.ItemsSource as IReadOnlyList<LocalHit> : null;
        if (prior == null)
        {
            Rows.ItemsSource = null;
            UiText.Set(Status, "Text", () => L.T("正在搜索…"));
        }
        try
        {
            if (debounce) await Task.Delay(160, token);
            var matches = await Task.Run(() =>
            {
                var hits = LocalSearch.Find(App.Model.Store, source, term, token, MainWindow.DisplayTitle);
                return prior != null && prior.SequenceEqual(hits) &&
                    prior.Zip(hits).All(pair => ReferenceEquals(pair.First.MediaSource, pair.Second.MediaSource)) ? prior : hits;
            }, token);
            if (token.IsCancellationRequested || ReferenceEquals(matches, prior)) return;
            var selected = Rows.SelectedItem as LocalHit;
            var scroll = prior != null ? FindScroll(Rows) : null;
            var first = (int)(scroll?.VerticalOffset ?? 0);
            var anchor = prior != null && first >= 0 && first < prior.Count ? prior[first] : null;
            Rows.ItemsSource = matches;
            if (selected != null) Rows.SelectedItem = selected;
            if (anchor != null)
            {
                int index = Rows.Items.IndexOf(anchor);
                if (index >= 0) scroll?.ScrollToVerticalOffset(index);
            }
            int meetings = matches.TakeWhile(m => m.MeetingId != null).Count();
            int chats = matches.Count - meetings;
            UiText.Set(Status, "Text", () => matches.Count > 0 ? L.F("微信 {0} 条 · 会议 {1} 场", chats, meetings)
                : term.Length > 0 ? L.T("没有匹配的消息或会议。") : L.T("输入关键词可搜索全部本机会议。"));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (InvalidOperationException)
        {
            // A meeting can change while an older notes collection is being enumerated.
            if (!token.IsCancellationRequested)
            {
                Rows.ItemsSource = null;
                UiText.Set(Status, "Text", () => L.T("会议已变更，请重新搜索。"));
            }
        }
        finally
        {
            if (search == request) search = null;
            request.Dispose();
        }
    }

    private static ScrollViewer? FindScroll(DependencyObject root)
    {
        if (root is ScrollViewer viewer) return viewer;
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindScroll(System.Windows.Media.VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }

    private void OpenMedia_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: LocalHit { MediaSource: { } source } } ||
            !messages.Any(m => ReferenceEquals(m, source))) return;
        ChatPreview.Clear();
        RelatedMedia.Children.Clear();
        if (source.Attachment != null) { ChatPreview.ShowMedia(source.Attachment.Resolve); return; }
        var nearby = WeChatMedia.Nearby(source, messages).Take(6).ToArray();
        Notice(nearby.Length == 0 ? "附近没有可预览的附件" : "同一发言人前后两分钟内的附件，关联需核对。");
        foreach (var candidate in nearby)
        {
            var button = new Button { Content = candidate.Time, Style = (Style)FindResource("Btn") };
            button.Click += (_, _) => ChatPreview.ShowMedia(candidate.Attachment!.Resolve);
            RelatedMedia.Children.Add(button);
        }
    }

    private void OpenMeeting_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: LocalHit { MeetingId: { } id } }) return;
        string term = Query.Text.Trim();
        var opened = Owner is MainWindow main ? main.OpenSearchMeeting(id, term)
            : ((App)Application.Current).OpenSearchMeeting(id, term);
        if (opened) Close();
        else
        {
            Notice("会议已变更，请重新搜索。");
            QueueResults();
        }
    }
}

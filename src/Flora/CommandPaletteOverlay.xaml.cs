using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Flora.Localization;

namespace Flora.App;

public sealed record CommandPaletteItem(string Badge, string Title, string Subtitle, Action Execute);

/// Global Ctrl+K Command Palette searching meetings, WeChat messages, todos, project memories,
/// settings categories, and quick actions (<= 2 steps anywhere).
public partial class CommandPaletteOverlay : UserControl
{
    private readonly DispatcherTimer searchDebounce = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private AppModel? model;
    private Func<IReadOnlyDictionary<string, ChatThread>>? getThreads;
    private Action<string>? onOpenMeeting;
    private Action<string>? onOpenChat;
    private Action<int, string?>? onOpenSettings;
    private Action<string>? onQuickAction;
    private List<CommandPaletteItem> currentItems = [];

    public CommandPaletteOverlay()
    {
        InitializeComponent();
        PaletteCard.Effect = Theme.CreateCardShadow(24, 6, 0.22);
        searchDebounce.Tick += (_, _) =>
        {
            searchDebounce.Stop();
            RebuildResults();
        };
    }

    internal void Configure(
        AppModel appModel,
        Func<IReadOnlyDictionary<string, ChatThread>> threadsProvider,
        Action<string> openMeeting,
        Action<string> openChat,
        Action<int, string?> openSettings,
        Action<string> quickAction)
    {
        model = appModel;
        getThreads = threadsProvider;
        onOpenMeeting = openMeeting;
        onOpenChat = openChat;
        onOpenSettings = openSettings;
        onQuickAction = quickAction;
    }

    public void Toggle()
    {
        if (Visibility == Visibility.Visible) Close();
        else Open();
    }

    public void Open()
    {
        Visibility = Visibility.Visible;
        PaletteInput.Text = "";
        PaletteHint.Visibility = Visibility.Visible;
        RebuildResults();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            PaletteInput.Focus();
            PaletteInput.SelectAll();
        });
    }

    public void Close()
    {
        searchDebounce.Stop();
        Visibility = Visibility.Collapsed;
    }

    private void Scrim_MouseDown(object sender, MouseButtonEventArgs e) => Close();
    private void Card_MouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void PaletteInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        PaletteHint.Visibility = string.IsNullOrEmpty(PaletteInput.Text) ? Visibility.Visible : Visibility.Collapsed;
        searchDebounce.Stop();
        searchDebounce.Start();
    }

    private void Overlay_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }
        if (e.Key == Key.Down && PaletteList.Items.Count > 0)
        {
            e.Handled = true;
            PaletteList.SelectedIndex = Math.Min(PaletteList.Items.Count - 1, Math.Max(0, PaletteList.SelectedIndex + 1));
            PaletteList.ScrollIntoView(PaletteList.SelectedItem);
            return;
        }
        if (e.Key == Key.Up && PaletteList.Items.Count > 0)
        {
            e.Handled = true;
            PaletteList.SelectedIndex = Math.Max(0, PaletteList.SelectedIndex - 1);
            PaletteList.ScrollIntoView(PaletteList.SelectedItem);
            return;
        }
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ExecuteSelected();
        }
    }

    private void PaletteList_DoubleClick(object sender, MouseButtonEventArgs e) => ExecuteSelected();
    private void PaletteList_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (PaletteList.SelectedItem != null) ExecuteSelected();
    }

    private void ExecuteSelected()
    {
        var item = PaletteList.SelectedItem as CommandPaletteItem ?? currentItems.FirstOrDefault();
        if (item == null) return;
        Close();
        item.Execute();
    }

    internal static bool MatchesQuery(string query, params string?[] fields)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        foreach (var f in fields)
        {
            if (!string.IsNullOrEmpty(f) && f.Contains(query, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void RebuildResults()
    {
        if (model == null) return;
        var q = (PaletteInput.Text ?? "").Trim();
        var items = new List<CommandPaletteItem>();
        AddQuickActionResults(items, q);
        AddSettingResults(items, q);
        AddMeetingResults(items, q);
        AddWeChatResults(items, q);
        AddTodoResults(items, q);
        AddMemoryResults(items, q);

        currentItems = items.Take(32).ToList();
        PaletteList.ItemsSource = currentItems;
        if (currentItems.Count > 0) PaletteList.SelectedIndex = 0;
        ResultCountText.Text = L.F("{0} 条结果", currentItems.Count);
    }

    private void AddQuickActionResults(List<CommandPaletteItem> items, string q)
    {
        var actions = new (string Id, string Title, string Sub)[]
        {
            ("toggle-listen", model!.IsListening ? L.T("结束当前会议") : L.T("开始实时收听"), L.T("切换会议实时录音与转写")),
            ("copy-md", L.T("一键复制 Markdown 纪要"), L.T("复制当前会议纪要与逐字稿 (Ctrl+Shift+C)")),
            ("new-group", L.T("新建项目分组"), L.T("在左侧栏创建新的会议分组")),
            ("workspace-records", L.T("打开对话与实时"), L.T("切换到会议记录与实时面板")),
            ("workspace-actions", L.T("打开行动与待办"), L.T("查看全局待办、重点跟进与已确认承诺")),
            ("workspace-knowledge", L.T("打开知识与复盘"), L.T("查看项目记忆、日周复盘、词库与纪要模板")),
            ("workspace-sources", L.T("打开导入与数据源"), L.T("录音收件箱、导入音视频、手机直传与微信关联")),
            ("toggle-theme", L.T("切换浅色 / 深色主题"), L.T("立即切换应用外观主题")),
        };
        foreach (var (id, title, sub) in actions)
        {
            if (MatchesQuery(q, title, sub, id))
                items.Add(new CommandPaletteItem(L.T("快捷命令"), title, sub, () => onQuickAction?.Invoke(id)));
        }
    }

    private void AddSettingResults(List<CommandPaletteItem> items, string q)
    {
        var cats = new (int Index, string Title, string Keywords)[]
        {
            (0, L.T("设置 › 语音与词库"), "ASR 麦克风 SenseVoice Whisper 远程 词库 术语"),
            (1, L.T("设置 › 字幕与翻译"), "翻译 同声传译 虚拟麦克风 字体 不透明度 共享隐藏 音色克隆"),
            (2, L.T("设置 › 会议与纪要"), "自动结束 录音回听 保留 模板 实时纪要 参谋"),
            (3, L.T("设置 › 发言人与声纹"), "声纹 发言人 触发词 校对 匿名"),
            (4, L.T("设置 › 集成与云同步"), "AI 大模型 API Key WebDAV S3 云同步 配对 MCP"),
            (5, L.T("设置 › 通用"), "语言 主题 启动 更新 日志 数据文件夹"),
        };
        foreach (var (idx, title, kw) in cats)
        {
            if (MatchesQuery(q, title, kw))
                items.Add(new CommandPaletteItem(L.T("设置"), title, kw, () => onOpenSettings?.Invoke(idx, q.Length > 0 ? q : null)));
        }
    }

    private void AddMeetingResults(List<CommandPaletteItem> items, string q)
    {
        if (model == null) return;
        int added = 0;
        foreach (var s in model.Store.All)
        {
            if (added >= 8) break;
            var title = MainWindow.DisplayTitle(s);
            if (!MatchesQuery(q, title, s.UserNotes) && (q.Length == 0 || !SessionSearch.Matches(s, q)))
                continue;
            var sid = s.Id;
            var sub = L.F("{0:yyyy-MM-dd HH:mm} · {1} 句", s.StartedAt.ToLocalTime(), s.Lines.Count);
            items.Add(new CommandPaletteItem(L.T("会议"), title, sub, () => onOpenMeeting?.Invoke(sid)));
            added++;
        }
    }

    private void AddWeChatResults(List<CommandPaletteItem> items, string q)
    {
        var threads = getThreads?.Invoke();
        if (threads == null || threads.Count == 0) return;
        int added = 0;
        foreach (var chat in threads.Values)
        {
            if (added >= 6) break;
            var hitMsg = q.Length == 0 ? chat.Messages.LastOrDefault() : chat.Messages.FirstOrDefault(m => m.Matches(q));
            if (q.Length > 0 && !chat.Title.Contains(q, StringComparison.OrdinalIgnoreCase) && hitMsg == null)
                continue;
            var cid = chat.Id;
            var sub = hitMsg != null ? $"{hitMsg.Sender}: {hitMsg.Text}" : L.F("{0} 条消息", chat.Messages.Length);
            items.Add(new CommandPaletteItem(L.T("微信"), chat.Title, sub, () => onOpenChat?.Invoke(cid)));
            added++;
        }
    }

    private void AddTodoResults(List<CommandPaletteItem> items, string q)
    {
        if (model == null || q.Length == 0) return;
        try
        {
            var todos = TodoCenter.CollectUnified(model.Store, new ResearchBook(Paths.Roaming));
            foreach (var t in todos.Where(x => !x.Done && MatchesQuery(q, x.Text, x.Owner, x.SessionTitle)).Take(5))
            {
                items.Add(new CommandPaletteItem(
                    L.T("待办"),
                    t.Text,
                    $"{t.SessionTitle} · {(string.IsNullOrEmpty(t.Owner) ? L.T("未指定") : t.Owner)}",
                    () => onQuickAction?.Invoke("workspace-actions")));
            }
        }
        catch { }
    }

    private void AddMemoryResults(List<CommandPaletteItem> items, string q)
    {
        if (model == null || q.Length == 0) return;
        try
        {
            var mem = new ProjectMemory(Paths.Roaming);
            var notes = model.Store.Groups.SelectMany(g => mem.Read(g.Id));
            foreach (var n in notes.Where(x => MatchesQuery(q, x.Text, x.Source, x.Customer)).Take(5))
            {
                items.Add(new CommandPaletteItem(
                    L.T("项目记忆"),
                    n.Text,
                    n.Source,
                    () => onQuickAction?.Invoke("workspace-knowledge")));
            }
        }
        catch { }
    }
}

using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Flora.App.ViewModels;
using Flora.Localization;

namespace Flora.App.Workspaces.Inspector;

public partial class AiAskPanel : UserControl
{
    private readonly List<QaTurn> history = [];
    private AppModel? model;
    private string? sessionId;
    private string? groupId;
    private string? groupName;
    private bool groupScope;
    private bool busy;
    private Border? thinkingCard;
    private CancellationTokenSource? requestCts;

    private sealed class StreamingCard(Border card, TextBox body, Button copyBtn, TextBlock statusLabel, string text)
    {
        public Border Card { get; } = card;
        public TextBox Body { get; } = body;
        public Button CopyBtn { get; } = copyBtn;
        public TextBlock StatusLabel { get; } = statusLabel;
        public string CurrentText { get; set; } = text;
    }

    public AiAskPanel()
    {
        InitializeComponent();
        BuildPromptChips();
        Unloaded += (_, _) => CancelCurrentRequest();
    }

    public void Bind(AppModel appModel, string? sid, bool startInGroup = false)
    {
        if (!string.Equals(sessionId, sid, StringComparison.Ordinal))
        {
            CancelCurrentRequest();
            history.Clear();
            ChatPanel.Children.Clear();
            EmptyScroll.Visibility = Visibility.Visible;
            ChatScroll.Visibility = Visibility.Collapsed;
            ClearBtn.Visibility = Visibility.Collapsed;
            ErrorBar.Visibility = Visibility.Collapsed;
        }
        model = appModel;
        sessionId = sid;
        var session = sid != null ? appModel.Store.Snapshot(sid) : null;
        groupId = sid != null && session != null ? appModel.Store.GroupOf(sid) : null;
        groupName = groupId != null ? appModel.Store.Groups.FirstOrDefault(g => g.Id == groupId)?.Name : null;
        groupScope = startInGroup && !string.IsNullOrEmpty(groupId);

        MeetingTitleText.Text = session?.DisplayTitle ?? L.T("AI 追问");
        var hasGroup = !string.IsNullOrEmpty(groupId) && !string.IsNullOrEmpty(groupName);
        ScopeSwitch.Visibility = hasGroup ? Visibility.Visible : Visibility.Collapsed;
        if (hasGroup)
        {
            ScopeGroup.Content = L.F("同分组 ({0})", GroupSessions().Count);
            ScopeSingle.IsChecked = !groupScope;
            ScopeGroup.IsChecked = groupScope;
        }
        RefreshMeta();
        UpdateInputState();
    }

    private List<Session> GroupSessions()
    {
        if (model == null || string.IsNullOrEmpty(groupId)) return [];
        var list = new List<Session>();
        foreach (var s in model.Store.All)
        {
            if (model.Store.GroupOf(s.Id) != groupId) continue;
            if (model.Store.Snapshot(s.Id) is { } snap) list.Add(snap);
        }
        return list;
    }

    private void BuildPromptChips()
    {
        PromptChips.Children.Clear();
        foreach (var key in new[] { "核心结论是什么？", "有哪些待办和负责人？", "主要风险与分歧点？", "下次沟通前需要准备什么？" })
        {
            var btn = new Button
            {
                Content = L.T(key),
                Style = (Style)Application.Current.FindResource("Btn"),
                FontSize = 11.5,
                Padding = new Thickness(9, 4, 9, 4),
                Margin = new Thickness(0, 0, 6, 6),
            };
            btn.Click += (_, _) =>
            {
                InputBox.Text = L.T(key);
                _ = WorkspaceViewModelBase.SafeRunAsync(SendAsync);
            };
            PromptChips.Children.Add(btn);
        }
    }

    private void RefreshMeta()
    {
        if (model == null) return;
        MetaText.Text = groupScope && !string.IsNullOrEmpty(groupName)
            ? L.F("范围：{0} · 同分组全部会议", groupName)
            : L.T("范围：仅当前会议");
        NoKeyBanner.Visibility = model.Ai.HasKey ? Visibility.Collapsed : Visibility.Visible;
        ModelDot.Fill = model.Ai.HasKey ? Theme.OnAir : Theme.Warn;
        ModelLabel.Text = model.Ai.HasKey ? model.Ai.Describe : L.T("未配置 AI 服务");
    }

    private void UpdateInputState()
    {
        InputPlaceholder.Visibility = string.IsNullOrEmpty(InputBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        SendBtn.Content = busy ? L.T("■ 停止") : L.T("提问");
        SendBtn.Style = (Style)Application.Current.FindResource(busy ? "DangerBtn" : "PrimaryBtn");
        SendBtn.IsEnabled = busy || (!string.IsNullOrWhiteSpace(InputBox.Text) && sessionId != null);
    }

    private void Scope_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        groupScope = ScopeGroup.IsChecked == true;
        RefreshMeta();
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        CancelCurrentRequest();
        history.Clear();
        ChatPanel.Children.Clear();
        EmptyScroll.Visibility = Visibility.Visible;
        ChatScroll.Visibility = Visibility.Collapsed;
        ClearBtn.Visibility = Visibility.Collapsed;
        ErrorBar.Visibility = Visibility.Collapsed;
    }

    private void InputBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateInputState();

    private void InputBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            if (!busy && !string.IsNullOrWhiteSpace(InputBox.Text))
                _ = WorkspaceViewModelBase.SafeRunAsync(SendAsync);
        }
    }

    private void OpenAiSettings_Click(object sender, RoutedEventArgs e) =>
        ((App)Application.Current).OpenSettingsTab(4);

    private void Send_Click(object sender, RoutedEventArgs e)
    {
        if (busy) { CancelCurrentRequest(); return; }
        _ = WorkspaceViewModelBase.SafeRunAsync(SendAsync);
    }

    private void CancelCurrentRequest()
    {
        try { requestCts?.Cancel(); } catch { }
    }

    private async Task SendAsync()
    {
        if (model == null || sessionId == null || busy) return;
        var q = InputBox.Text.Trim();
        if (q.Length == 0) return;
        if (!model.Ai.HasKey)
        {
            ErrorText.Text = L.T("请先配置 AI 大模型后再提问。");
            ErrorBar.Visibility = Visibility.Visible;
            return;
        }

        busy = true;
        ErrorBar.Visibility = Visibility.Collapsed;
        InputBox.Text = "";
        UpdateInputState();
        EmptyScroll.Visibility = Visibility.Collapsed;
        ChatScroll.Visibility = Visibility.Visible;
        ClearBtn.Visibility = Visibility.Visible;
        AppendUserBubble(q);
        ShowThinkingCard();

        using var runCts = new CancellationTokenSource();
        requestCts = runCts;
        var gate = new object();
        var acc = new StringBuilder();
        var flushScheduled = 0;
        var streamDone = false;
        StreamingCard? liveCard = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };

        void Flush()
        {
            timer.Stop();
            Interlocked.Exchange(ref flushScheduled, 0);
            string snap;
            lock (gate) { if (acc.Length == 0) return; snap = acc.ToString(); }
            if (liveCard == null) { RemoveThinkingCard(); liveCard = AppendAssistantCard(snap, true); }
            else if (!string.Equals(liveCard.CurrentText, snap, StringComparison.Ordinal))
            {
                liveCard.CurrentText = snap;
                liveCard.Body.Text = snap;
                ChatScroll.ScrollToEnd();
            }
        }
        timer.Tick += (_, _) => Flush();

        void OnDelta(string delta)
        {
            if (string.IsNullOrEmpty(delta)) return;
            bool first;
            lock (gate) { first = acc.Length == 0; acc.Append(delta); }
            if (first) Dispatcher.BeginInvoke(() => { if (!streamDone) Flush(); });
            else if (Interlocked.CompareExchange(ref flushScheduled, 1, 0) == 0)
                Dispatcher.BeginInvoke(() => { if (!streamDone && !timer.IsEnabled) timer.Start(); });
        }

        try
        {
            var answer = await ExecuteQaStreamAsync(q, OnDelta, runCts.Token);
            timer.Stop();
            Flush();
            RemoveThinkingCard();
            var finalText = string.IsNullOrEmpty(answer) && liveCard != null ? liveCard.CurrentText : answer;
            if (liveCard == null) AppendAssistantCard(finalText, false);
            else { liveCard.CurrentText = finalText; liveCard.Body.Text = finalText; liveCard.CopyBtn.IsEnabled = !string.IsNullOrEmpty(finalText); }
            history.Add(new QaTurn(q, finalText, DateTime.UtcNow));
        }
        catch (OperationCanceledException) when (runCts.IsCancellationRequested)
        {
            timer.Stop();
            Flush();
            RemoveThinkingCard();
            if (liveCard != null) { liveCard.StatusLabel.Text = L.T("· 已停止"); liveCard.StatusLabel.Visibility = Visibility.Visible; liveCard.CopyBtn.IsEnabled = true; }
        }
        catch (Exception ex)
        {
            timer.Stop();
            Flush();
            RemoveThinkingCard();
            ErrorText.Text = ex is AiException ae && ae.Failure == AiFailure.InvalidKey ? L.T("AI 服务的 key 不可用，请到设置里检查。") : L.T("回答失败，请稍后再试。");
            ErrorBar.Visibility = Visibility.Visible;
        }
        finally
        {
            streamDone = true;
            timer.Stop();
            if (requestCts == runCts) requestCts = null;
            busy = false;
            UpdateInputState();
            InputBox.Focus();
        }
    }

    private async Task<string> ExecuteQaStreamAsync(string q, Action<string> onDelta, CancellationToken ct)
    {
        if (groupScope && !string.IsNullOrEmpty(groupId))
        {
            var sessions = GroupSessions();
            if (sessions.Count == 0 && model!.Store.Snapshot(sessionId!) is { } s) sessions = [s];
            return await MeetingQa.AskGroupStreamAsync(model!.Ai, sessions, groupName ?? "", q, onDelta: onDelta, history: history, defaultDisplay: model.Settings.SpeakerDisplay, ct: ct);
        }
        var snap = model!.Store.Snapshot(sessionId!) ?? throw new InvalidOperationException("Missing session");
        return await MeetingQa.AskSessionStreamAsync(model.Ai, snap, q, onDelta: onDelta, history: history, defaultDisplay: model.Settings.SpeakerDisplay, ct: ct);
    }

    private void AppendUserBubble(string text)
    {
        ChatPanel.Children.Add(new Border
        {
            Background = Theme.PrimaryBtnBg,
            CornerRadius = new CornerRadius(12, 12, 4, 12),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(48, 0, 0, 10),
            HorizontalAlignment = HorizontalAlignment.Right,
            Child = new TextBlock { Text = text, Foreground = Theme.OnPrimaryText, FontSize = 13, TextWrapping = TextWrapping.Wrap },
        });
        ChatScroll.ScrollToEnd();
    }

    private void ShowThinkingCard()
    {
        RemoveThinkingCard();
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = L.T("AI 正在阅读会议内容并整理回答…"), FontSize = 12, Foreground = Theme.Grey });
        stack.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 3, Margin = new Thickness(0, 8, 0, 0), Foreground = Theme.Primary, Background = Theme.PrimarySoft, BorderThickness = new Thickness(0) });
        thinkingCard = new Border { Background = Theme.Surface, BorderBrush = Theme.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 24, 10), Child = stack };
        ChatPanel.Children.Add(thinkingCard);
        ChatScroll.ScrollToEnd();
    }

    private void RemoveThinkingCard()
    {
        if (thinkingCard == null) return;
        ChatPanel.Children.Remove(thinkingCard);
        thinkingCard = null;
    }

    private StreamingCard AppendAssistantCard(string answer, bool streaming)
    {
        var box = new StackPanel();
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var copyBtn = new Button { Content = L.T("复制"), Style = (Style)Application.Current.FindResource("GhostBtn"), Padding = new Thickness(6, 2, 6, 2), FontSize = 11, IsEnabled = !streaming && !string.IsNullOrEmpty(answer) };
        DockPanel.SetDock(copyBtn, Dock.Right);
        head.Children.Add(copyBtn);
        var statusLabel = new TextBlock { FontSize = 11, Foreground = Theme.Grey2, Visibility = Visibility.Collapsed };
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(new TextBlock { Text = model?.Ai.Describe ?? "AI", FontSize = 11.5, FontWeight = FontWeights.Medium, Foreground = Theme.Grey, Margin = new Thickness(0, 0, 6, 0) });
        left.Children.Add(statusLabel);
        head.Children.Add(left);
        box.Children.Add(head);

        var body = new TextBox { Text = answer, IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = Theme.Ink, FontSize = 13, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(0) };
        box.Children.Add(body);
        var card = new Border { Background = Theme.Surface, BorderBrush = Theme.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(13, 10, 13, 11), Margin = new Thickness(0, 0, 20, 10), Child = box };
        var state = new StreamingCard(card, body, copyBtn, statusLabel, answer);
        copyBtn.Click += (_, _) =>
        {
            try { Clipboard.SetDataObject(state.CurrentText, true); copyBtn.Content = L.T("✓ 已复制"); } catch { }
        };
        ChatPanel.Children.Add(card);
        ChatScroll.ScrollToEnd();
        return state;
    }
}

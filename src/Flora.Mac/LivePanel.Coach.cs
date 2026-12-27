using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Flora.Localization;

namespace Flora.Mac;

/// Collapsible AI Coach drawer, live transcript search, and desktop keyboard shortcuts for LivePanel.
public partial class LivePanel
{
    private bool coachDrawerOpen;
    private bool coachEnabled;
    private bool hasUnreadCoach;
    private string? lastSeenCoachSignature;
    private double savedWidthBeforeCoach = 400;

    private void WireCoachAndShortcuts()
    {
        CoachOffHint.Text = MacL10n.T("开启 AI 参谋后，将实时提炼重点、建议答复并提醒风险。");
        CoachRoomCheck.Content = MacL10n.T("同时收听我的麦克风");
        RememberCoachCheck.Content = MacL10n.T("以后自动开启");
        CoachAskBtn.Content = MacL10n.T("我该怎么回答？");
        LiveSearchBox.PlaceholderText = MacL10n.T("实时面板内搜索逐字稿…");
        LiveSearchBox.GotFocus += (_, _) => AllowKey(true);
        LiveSearchBox.LostFocus += (_, _) => AllowKey(false);
        LiveSearchBox.AddHandler(PointerPressedEvent, (_, _) => AllowKey(true), RoutingStrategies.Tunnel);

        Model.CoachChanged += OnCoachChanged;
        AddHandler(KeyDownEvent, OnLivePanelKeyDown, RoutingStrategies.Tunnel);
    }

    private void UnwireCoach() => Model.CoachChanged -= OnCoachChanged;

    private void OnCoachChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (!isClosed) RenderCoach(Model.CoachView);
    });

    internal void ToggleCoachDrawer()
    {
        coachDrawerOpen = !coachDrawerOpen;
        if (coachDrawerOpen) hasUnreadCoach = false;
        SyncCoachDrawerVisibility();
    }

    private void CoachToggle_Click(object? sender, RoutedEventArgs e) => ToggleCoachDrawer();

    private void CoachCollapse_Click(object? sender, RoutedEventArgs e)
    {
        coachDrawerOpen = false;
        SyncCoachDrawerVisibility();
    }

    private void SyncCoachDrawerVisibility()
    {
        var liveActive = !ReadyPanel.IsVisible && Model.IsListening;
        CoachToggleBtn.IsVisible = liveActive;
        var showDrawer = liveActive && coachDrawerOpen;
        var wasVisible = CoachDrawer.IsVisible;
        CoachDrawer.IsVisible = showDrawer;
        BodySplitGrid.ColumnDefinitions[1].Width = showDrawer ? new GridLength(300) : new GridLength(0);
        if (showDrawer && !wasVisible)
        {
            savedWidthBeforeCoach = Width;
            if (Width < 680) Width = 700;
        }
        else if (!showDrawer && wasVisible && savedWidthBeforeCoach > 0 && Width >= 680)
        {
            Width = savedWidthBeforeCoach;
        }

        if (!liveActive) return;
        var view = Model.CoachView;
        CoachToggleDot.Fill = !view.Enabled ? Palette.NightMuted
            : view.State is CoachState.Paused or CoachState.RateLimited or CoachState.Failed or CoachState.InvalidKey or CoachState.NoService or CoachState.Timeout
                ? Palette.Warn
                : Palette.OnAir;
        UiText.Set(CoachToggleLabel, TextBlock.TextProperty, () => view.Enabled ? L.T("AI 参谋") : L.T("AI 参谋（未开启）"));
        CoachUnreadDot.IsVisible = hasUnreadCoach && !coachDrawerOpen;
        CoachToggleBtn.Background = coachDrawerOpen ? Palette.PrimarySoft : Palette.NightRaised;
    }

    private void RenderCoach(CoachView view)
    {
        if (isClosed) return;
        var justEnabled = !coachEnabled && view.Enabled;
        coachEnabled = view.Enabled;
        if (justEnabled)
        {
            coachDrawerOpen = true;
            hasUnreadCoach = false;
        }

        var brief = view.Enabled ? view.Brief : null;
        var sig = brief == null ? null : $"{brief.At:0.0}|{brief.Focus}|{brief.Reply}";
        if (sig != null && sig != lastSeenCoachSignature)
        {
            lastSeenCoachSignature = sig;
            if (!coachDrawerOpen) hasUnreadCoach = true;
        }
        else if (brief == null)
        {
            lastSeenCoachSignature = null;
            hasUnreadCoach = false;
        }

        SyncCoachDrawerVisibility();
        CoachSource.Text = view.Service;
        CoachOff.IsVisible = !view.Enabled;
        CoachActions.IsVisible = view.Enabled;
        CoachEnableBtn.IsEnabled = view.State == CoachState.Off && !string.IsNullOrWhiteSpace(view.Service);
        CoachRefreshBtn.IsEnabled = view.CanRefresh;
        CoachAskBtn.IsEnabled = view.CanAsk;

        var statusMsg = ResolveCoachStatusText(view);
        CoachStatusPill.IsVisible = !string.IsNullOrEmpty(statusMsg);
        CoachStatus.Text = statusMsg;

        CoachShimmer.IsVisible = view.State == CoachState.Thinking && brief == null;
        CoachResult.IsVisible = brief != null;
        if (brief != null)
        {
            CoachFocus.Text = brief.Focus;
            CoachReplyTitle.Text = brief.FromMe ? L.T("下一步建议") : L.T("建议这样说");
            CoachReply.Text = brief.Reply ?? "";
            CoachReplyCard.IsVisible = !string.IsNullOrWhiteSpace(brief.Reply);
            CoachQuestion.Text = brief.Question ?? "";
            CoachFollowUp.IsVisible = !string.IsNullOrWhiteSpace(brief.Question);
            CoachNeed.Text = brief.Need ?? "";
            CoachHypothesis.IsVisible = !string.IsNullOrWhiteSpace(brief.Need);
            CoachRisk.Text = brief.Risk ?? "";
            CoachCaution.IsVisible = !string.IsNullOrWhiteSpace(brief.Risk);
            CoachQuote.Text = brief.Quote ?? "";
            CoachQuote.IsVisible = !string.IsNullOrWhiteSpace(brief.Quote);
            var clock = TranscriptExport.Clock(brief.At);
            var who = brief.FromMe ? MacL10n.T("我方") : MacL10n.T("对方");
            CoachTime.Text = $"{who} · {clock}";
        }

        PromisePanel.IsVisible = view.Commitment != null;
        if (view.Commitment is { } cue)
        {
            PromiseLabel.Text = L.F("我方可能作了承诺 · {0}", TranscriptExport.Clock(cue.At));
            PromiseQuote.Text = cue.Quote;
        }
    }

    private string ResolveCoachStatusText(CoachView view)
    {
        if (view.Feedback == RefreshFeedback.UpToDate) return L.T("没有新增发言，已保留上次重点。");
        if (view.Feedback == RefreshFeedback.NoSpeech) return L.T("还没有定稿的发言。等一句话出现在逐字稿里再更新。");
        return view.State switch
        {
            CoachState.Inactive => L.T("开始会议后，可在这里开启 AI 参谋。"),
            CoachState.NoService => L.T("请先在「设置 › AI 服务」里配置一个大模型后，即可使用 AI 追问功能。"),
            CoachState.InvalidKey => L.T("AI 服务的 key 不可用"),
            CoachState.Listening => MacL10n.T("等待发言，听完一段后自动分析。"),
            CoachState.Pending => MacL10n.T("正在听取新的内容…"),
            CoachState.Thinking => MacL10n.T("正在分析刚才的发言…"),
            CoachState.Paused => L.T("会议已暂停，参谋不会发送请求。"),
            CoachState.Failed => MacL10n.T("分析失败，请检查 AI 服务后重试。"),
            CoachState.RateLimited when view.RetrySeconds > 0 => L.F("AI 服务限流，{0} 秒后可重试。", view.RetrySeconds),
            _ => "",
        };
    }

    private void CoachEnable_Click(object? sender, RoutedEventArgs e) =>
        Model.EnableCoach(CoachRoomCheck.IsChecked == true, remember: RememberCoachCheck.IsChecked == true);

    private void CoachRefresh_Click(object? sender, RoutedEventArgs e) => Model.RefreshFocus();
    private void CoachAsk_Click(object? sender, RoutedEventArgs e) => Model.AskCoach();
    private void CoachDisable_Click(object? sender, RoutedEventArgs e) => Model.DisableCoach();

    private void CopyReply_Click(object? sender, RoutedEventArgs e) => _ = CopyCoachReplyAsync();

    private async Task CopyCoachReplyAsync()
    {
        var text = CoachReply.Text ?? "";
        if (text.Length == 0 || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(text);
        Model.Say(L.T("已复制"));
    }

    private void LiveSearch_Changed(object? sender, TextChangedEventArgs e)
    {
        var q = (LiveSearchBox.Text ?? "").Trim();
        LinesList.Tag = q;
        if (q.Length == 0) { LiveSearchCount.Text = ""; return; }
        var hits = lines.Sum(l => TextHighlight.Count(l.Src, q) + (l.HasDst ? TextHighlight.Count(l.Dst, q) : 0));
        LiveSearchCount.Text = hits.ToString();
    }

    private void LiveSearchClose_Click(object? sender, RoutedEventArgs e)
    {
        LiveSearchBar.IsVisible = false;
        LiveSearchBox.Text = "";
        LinesList.Tag = "";
        AllowKey(false);
    }

    private void OnLivePanelKeyDown(object? sender, KeyEventArgs e)
    {
        var meta = e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        if (meta && e.Key == Key.F)
        {
            e.Handled = true;
            TabLines.IsChecked = true;
            LiveSearchBar.IsVisible = true;
            AllowKey(true);
            LiveSearchBox.Focus();
            LiveSearchBox.SelectAll();
            return;
        }
        if (meta && e.Key == Key.B && Model.IsListening)
        {
            e.Handled = true;
            ToggleCoachDrawer();
            return;
        }
        if (meta && e.Key == Key.K)
        {
            e.Handled = true;
            CommandPaletteWindow.OpenPalette(this, Model, livePanel: this);
            return;
        }
        if (meta && e.Key is Key.OemPlus or Key.Add)
        {
            e.Handled = true;
            Model.SetReadingScale(Model.Settings.ReadingScale + 0.1);
            ApplyTextSizeValue();
            return;
        }
        if (meta && e.Key is Key.OemMinus or Key.Subtract)
        {
            e.Handled = true;
            Model.SetReadingScale(Model.Settings.ReadingScale - 0.1);
            ApplyTextSizeValue();
            return;
        }
        if (meta && e.Key is Key.D0 or Key.NumPad0)
        {
            e.Handled = true;
            Model.SetReadingScale(1.0);
            ApplyTextSizeValue();
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (LiveSearchBar.IsVisible) { e.Handled = true; LiveSearchClose_Click(null, new RoutedEventArgs()); return; }
            if (coachDrawerOpen) { e.Handled = true; coachDrawerOpen = false; SyncCoachDrawerVisibility(); return; }
            AllowKey(false);
            return;
        }

        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox) return;

        if (e.Key == Key.Space && Model.IsListening)
        {
            e.Handled = true;
            Model.TogglePaused();
        }
        else if (e.Key == Key.Left && !ReadyPanel.IsVisible)
        {
            e.Handled = true;
            TabLines.IsChecked = true;
        }
        else if (e.Key == Key.Right && !ReadyPanel.IsVisible)
        {
            e.Handled = true;
            TabNotes.IsChecked = true;
        }
    }
}

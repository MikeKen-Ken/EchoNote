using Flora.Localization;
using System.Windows;

namespace Flora.App;

public partial class LiveMeetingPanel
{
    private void ArrangeOverview()
    {
        bool split = CoachPanel.Visibility == Visibility.Visible && ReadyPanel.Visibility != Visibility.Visible;
        bool wide = split && MeetingBody.ActualWidth >= 690;
        bool stacked = split && !wide;
        AdviceColumn.Width = wide ? new GridLength(MeetingBody.ActualWidth < 850 ? .9 : .62, GridUnitType.Star) : new GridLength(0);
        AdviceRow.Height = stacked ? new GridLength(.9, GridUnitType.Star) : new GridLength(0);
        System.Windows.Controls.Grid.SetColumn(CoachPanel, wide ? 1 : 0);
        System.Windows.Controls.Grid.SetRow(CoachPanel, stacked ? 1 : 0);
    }

    private bool coachEnabled;
    private bool coachDrawerOpen;
    private string? lastSeenBriefKey;
    private bool coachUnread;

    private void SyncCoachDrawerVisibility()
    {
        var liveActive = ReadyPanel.Visibility != Visibility.Visible && model.IsListening;
        CoachToggleBtn.Visibility = liveActive ? Visibility.Visible : Visibility.Collapsed;
        CoachPanel.Visibility = liveActive && coachDrawerOpen ? Visibility.Visible : Visibility.Collapsed;
        if (liveActive)
        {
            if (coachDrawerOpen) coachUnread = false;
            var view = model.CoachView;
            CoachToggleDot.Fill = !view.Enabled ? Theme.NightMuted
                : view.State is CoachState.Paused or CoachState.RateLimited or CoachState.Failed or CoachState.InvalidKey or CoachState.NoService or CoachState.Timeout
                    ? Theme.Warn
                    : Theme.OnAir;
            UiText.Set(CoachToggleLabel, "Text", () => view.Enabled ? L.T("AI 参谋") : L.T("AI 参谋（未开启）"));
            CoachToggleBtn.Background = coachDrawerOpen ? Theme.PrimarySoft : Theme.NightRaised;
            CoachToggleBtn.BorderBrush = coachDrawerOpen ? Theme.PrimarySoftBorder : Theme.NightBorder;
            if (CoachUnreadDot != null)
                CoachUnreadDot.Visibility = coachUnread && !coachDrawerOpen ? Visibility.Visible : Visibility.Collapsed;
        }
        ArrangeOverview();
    }

    private void CoachToggle_Click(object sender, RoutedEventArgs e)
    {
        coachDrawerOpen = !coachDrawerOpen;
        if (coachDrawerOpen) coachUnread = false;
        SyncCoachDrawerVisibility();
    }

    private void CoachCollapse_Click(object sender, RoutedEventArgs e)
    {
        coachDrawerOpen = false;
        SyncCoachDrawerVisibility();
    }

    private string? renderedTarget;
    private ProjectNote[] chosen = [];
    private string? chosenMeeting;
    private string? chosenTarget;
    private CoachBrief? renderedBrief;
    private CommitmentCue? renderedCommitment;
    private int copyReplyEpoch;
    private bool copyReplyFeedbackActive;
    private bool copyReplyDirty;
    private bool copyReplyLifecycleWired;

    private void EnsureCopyReplyLifecycle()
    {
        if (copyReplyLifecycleWired) return;
        copyReplyLifecycleWired = true;
        Loaded += (_, _) =>
        {
            if (copyReplyDirty && !copyReplyFeedbackActive) ResetCopyReplyButton();
        };
        Unloaded += (_, _) =>
        {
            if (copyReplyDirty || copyReplyFeedbackActive) ResetCopyReplyButton();
        };
    }

    private void ResetCopyReplyButton()
    {
        copyReplyEpoch++;
        copyReplyFeedbackActive = false;
        copyReplyDirty = false;
        CopyReplyBtn.ClearValue(System.Windows.Controls.Control.ForegroundProperty);
        UiText.Set(CopyReplyBtn, "Content", () => L.T("复制话术"));
    }

    private void RefreshCoach() => RenderCoach(model.CoachView);

    private void PickBackground_Click(object sender, RoutedEventArgs e)
    {
        if (model.LiveSessionId is not { } id || model.CoachView.State != CoachState.Off) return;
        var target = AiClient.TargetId(model.Ai.Current);
        var picker = new ProjectContextPicker(model, chosen.FirstOrDefault()?.GroupId ?? model.Store.GroupOf(id)) { Owner = host };
        if (picker.ShowDialog() != true || model.LiveSessionId != id || model.CoachView.State != CoachState.Off ||
            AiClient.TargetId(model.Ai.Current) != target) return;
        SetBackground(picker.Selected);
    }

    private void ClearBackground_Click(object sender, RoutedEventArgs e) => SetBackground([]);

    internal void SetBackground(ProjectNote[] notes)
    {
        chosen = notes;
        chosenMeeting = model.LiveSessionId;
        chosenTarget = AiClient.TargetId(model.Ai.Current);
        ClearBackground.Visibility = notes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        string? group = model.Store.Groups.FirstOrDefault(g => g.Id == notes.FirstOrDefault()?.GroupId)?.Name;
        int count = notes.Length;
        UiText.Set(BackgroundSummary, "Text", () => count == 0
            ? L.T("可选。默认不附加项目背景。")
            : L.F("开启后会附上「{0}」的 {1} 条背景，停用后清空。", group ?? "", count));
    }

    private void ReviewDetails(CoachView view, CoachBrief? brief)
    {
        renderedBrief = brief;
        renderedCommitment = view.Commitment;
        var cue = view.Commitment;
        var text = cue?.Quote ?? "";
        if (text != "" && text != PromiseQuote.Text) CoachScroll.ScrollToTop();
        PromiseQuote.Text = text;
        PromisePanel.Visibility = cue != null ? Visibility.Visible : Visibility.Collapsed;
        var time = cue == null ? "" : TranscriptExport.Clock(cue.At);
        UiText.Set(PromiseLabel, "Text", () => L.F("我方可能作了承诺 · {0}", time));
        int count = view.ContextCount;
        BackgroundActive.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UiText.Set(BackgroundActive, "Text", () => L.F("本场附带 {0} 条项目背景", count));
        var details = brief?.Review;
        var change = details?.Comparison;
        ChangePanel.Visibility = change == null ? Visibility.Collapsed : Visibility.Visible;
        ChangeText.Text = change?.Difference ?? "";
        PreviousText.Text = change?.Prior.Text ?? "";
        PreviousSource.Text = change?.Prior.Source ?? "";
        PreviousSource.Visibility = PreviousSource.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Requirements.Visibility = details?.HasDetails == true ? Visibility.Visible : Visibility.Collapsed;
        void Detail(System.Windows.Controls.TextBlock label, System.Windows.Controls.TextBlock body, string? value)
        {
            body.Text = value ?? "";
            body.Visibility = label.Visibility = body.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        Detail(ScopeTitle, ScopeText, details?.Scope);
        Detail(AcceptanceTitle, AcceptanceText, details?.Acceptance);
        Detail(MissingTitle, MissingText, details?.Missing);
    }

    internal void RenderCoach(CoachView view)
    {
        var justEnabled = !coachEnabled && view.Enabled;
        if (coachEnabled != view.Enabled) CoachScroll.ScrollToTop();
        coachEnabled = view.Enabled;
        if (justEnabled) coachDrawerOpen = true;
        var briefKey = view.Enabled && view.Brief != null ? $"{view.Brief.At}:{view.Brief.Focus}:{view.Brief.Reply}" : null;
        if (briefKey != null && briefKey != lastSeenBriefKey)
        {
            lastSeenBriefKey = briefKey;
            if (!coachDrawerOpen) coachUnread = true;
        }
        SyncCoachDrawerVisibility();
        var state = view.State;
        var brief = view.Enabled ? view.Brief : null;
        if (state != CoachState.Off || chosen.Length == 0 || chosenMeeting != model.LiveSessionId ||
            chosenTarget != AiClient.TargetId(model.Ai.Current)) SetBackground([]);
        ReviewDetails(view, brief);
        var previous = brief != null && state is not (CoachState.Ready or CoachState.Paused);
        CoachOff.Visibility = view.Enabled ? Visibility.Collapsed : Visibility.Visible;
        CoachActions.Visibility = view.Enabled ? Visibility.Visible : Visibility.Collapsed;
        CoachRefresh.IsEnabled = view.CanRefresh;
        CoachAsk.IsEnabled = view.CanAsk;
        string WhyWait() => state switch
        {
            CoachState.Paused => L.T("会议已暂停，参谋不会发送请求。"),
            CoachState.RateLimited when view.RetrySeconds > 0 => L.F("AI 服务限流，{0} 秒后可重试。", view.RetrySeconds),
            CoachState.Thinking => L.T("正在分析刚才的发言…"),
            _ => L.T("请稍候，按钮亮起后即可更新。")
        };
        UiText.Set(CoachRefresh, "ToolTip", () => !view.CanRefresh ? WhyWait() :
            state == CoachState.Thinking ? L.T("有新发言时，点一次即可在当前分析结束后更新。") :
            L.T("结合上次重点，补充本场尚未总结的定稿发言，包括你的麦克风。"));
        UiText.Set(CoachAsk, "ToolTip", () => view.CanAsk ? L.T("我该怎么回答？") :
            (state == CoachState.Listening || view.LocalOnly && view.CanRefresh)
                ? L.T("听到对方或同室发言后，才可生成建议答复。") : WhyWait());
        var currentTarget = AiClient.TargetId(model.Ai.Current);
        if (state != CoachState.Off || CoachSource.Text != view.Service || renderedTarget != currentTarget)
            CoachRoom.IsChecked = RememberCoach.IsChecked = false;
        renderedTarget = currentTarget;
        CoachConsent.Visibility = state == CoachState.Off ? Visibility.Visible : Visibility.Collapsed;
        CoachEnable.IsEnabled = state == CoachState.Off && !string.IsNullOrWhiteSpace(view.Service);
        CoachSource.Text = view.Service;
        CoachStatus.Visibility = (state is CoachState.Off or CoachState.Ready) && view.Feedback == RefreshFeedback.None
            ? Visibility.Collapsed : Visibility.Visible;
        CoachDisclaimer.Visibility = brief != null ? Visibility.Visible : Visibility.Collapsed;
        UiText.Set(CoachStatus, "Text", () =>
        {
            if (view.Feedback == RefreshFeedback.UpToDate) return L.T("没有新增发言，已保留上次重点。");
            if (view.Feedback == RefreshFeedback.NoSpeech)
                return model.CoachResumed
                    ? L.T("续录后还没有新发言。说完一句再更新，会一起总结之前遗漏的内容。")
                    : L.T("还没有定稿的发言。等一句话出现在逐字稿里再更新。");
            if (view.Feedback == RefreshFeedback.InProgress) return L.T("正在分析这段发言，无需重复点击。");
            if (view.Feedback == RefreshFeedback.Queued) return L.T("新发言已排队，当前分析结束后立即更新。");
            if (view.Feedback == RefreshFeedback.Recent)
                return state == CoachState.Ready ? L.T("这段发言刚刚更新过。") : L.T("刚刚已请求过这段发言，请稍后重试。");
            var message = state switch
            {
                CoachState.Listening when view.LocalOnly => L.T("已收到我方发言，点「立即更新」即可总结。"),
                CoachState.Inactive => L.T("开始会议后，可在这里开启 AI 参谋。"),
                CoachState.NoService => L.T("请先在「设置 › AI 服务」中配置模型并测试连接。"),
                CoachState.InvalidKey => L.T("AI 服务的 key 不可用"),
                CoachState.Listening => L.T("等待发言，听完一段后自动分析。"),
                CoachState.Pending => L.T("正在听取新的内容…"),
                CoachState.Thinking => L.T("正在分析刚才的发言…"),
                CoachState.Paused => L.T("会议已暂停，参谋不会发送请求。"),
                CoachState.Failed => L.T("分析失败，请检查 AI 服务后重试。"),
                CoachState.RateLimited => WhyWait(),
                CoachState.NoEvidence => L.T("暂时没听到明确的观点，等待下段发言。"),
                CoachState.Timeout => L.T("分析超时，请稍后重试。"),
                _ => ""
            };
            return previous ? L.F("{0} 下方是上一段的分析。", message) : message;
        });

        // Do not move the viewport during a pending refresh or a manual-button cooldown.
        if ((brief?.Quote ?? "") != CoachQuote.Text || (brief?.Reply ?? "") != CoachReply.Text)
            CoachScroll.ScrollToTop();
        SetShimmerState(CoachShimmer, state == CoachState.Thinking && !previous);
        CoachHeadline.Visibility = CoachResult.Visibility = brief != null ? Visibility.Visible : Visibility.Collapsed;
        FocusHistory.ShowLive(CurrentActions, brief);
        CoachFocus.Text = brief?.Focus ?? "";
        UiText.Set(CoachReplyTitle, "Text", () => brief?.FromMe == true ? L.T("下一步建议") : L.T("建议这样说"));
        EnsureCopyReplyLifecycle();
        var nextReply = brief?.Reply ?? "";
        if (copyReplyDirty && (nextReply != CoachReply.Text || !copyReplyFeedbackActive))
            ResetCopyReplyButton();
        CoachReply.Text = nextReply;
        CopyReplyBtn.Visibility = nextReply.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        CoachQuestion.Text = brief?.Question ?? "";
        CoachNeed.Text = brief?.Need ?? "";
        CoachRisk.Text = brief?.Risk ?? "";
        CoachQuote.Text = brief?.Quote ?? "";
        CoachFollowUp.Visibility = CoachQuestion.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        CoachHypothesis.Visibility = CoachNeed.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        CoachCaution.Visibility = CoachRisk.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var time = brief == null ? "" : TranscriptExport.Clock(brief.At);
        UiText.Set(CoachTime, "Text", () => CoachHistoryView.SourceLabel(brief?.FromMe == true, brief?.Room == true, time));
    }

    private void CoachEnable_Click(object sender, RoutedEventArgs e)
    {
        if (model.CoachView is { State: CoachState.Off } view && view.Service == CoachSource.Text &&
            renderedTarget == AiClient.TargetId(model.Ai.Current))
        {
            var notes = chosen;
            if (notes.Length > 0 && (chosenMeeting != model.LiveSessionId || chosenTarget != AiClient.TargetId(model.Ai.Current)
                || !ProjectContext.IsCurrent(new ProjectMemory(Paths.Roaming), model.Store, notes)))
            {
                SetBackground([]);
                UiText.Set(BackgroundSummary, "Text", () => L.T("项目资料已变更，请重新选择。"));
                return;
            }
            model.EnableCoach(CoachRoom.IsChecked == true, notes, RememberCoach.IsChecked == true);
        }
        else RefreshCoach();
    }

    private void CoachDisable_Click(object sender, RoutedEventArgs e) => model.DisableCoach();

    private void CoachRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (!model.CoachView.CanRefresh) return;
        CoachScroll.ScrollToTop();
        model.RefreshFocus();
    }

    private void CoachAsk_Click(object sender, RoutedEventArgs e)
    {
        if (!model.CoachView.CanAsk) return;
        CoachScroll.ScrollToTop();
        model.AskCoach();
    }

    private void UpdateMemory_Click(object sender, RoutedEventArgs e)
    {
        var brief = renderedBrief ?? (model.CoachView.Enabled ? model.CoachView.Brief : null);
        if (brief?.Review?.Comparison is not { } comparison) return;
        var prior = comparison.Prior;
        var proposedText = !string.IsNullOrWhiteSpace(brief.Quote) ? brief.Quote.Trim()
            : !string.IsNullOrWhiteSpace(comparison.Difference) ? comparison.Difference.Trim()
            : brief.Focus.Trim();
        var meetingId = sessionId ?? model.LiveSessionId;
        var meeting = meetingId != null ? model.Store.Get(meetingId) : null;
        var title = meeting != null ? MainWindow.DisplayTitle(meeting) : L.T("实时会议");
        var clock = TranscriptExport.Clock(brief.At);
        var stamp = meeting != null ? $"{meeting.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm} · {clock}" : clock;
        var proposedSource = $"{L.T("会议原话")} · {stamp} · {title}";

        host.OpenProjectMemoryForUpdate(prior, proposedText, proposedSource, comparison.Difference);
    }

    private void TrackPromise_Click(object sender, RoutedEventArgs e)
    {
        var cue = renderedCommitment ?? model.CoachView.Commitment;
        if (cue == null) return;
        host.OpenFollowupPromises(cue.Quote);
    }

    private async void CopyReply_Click(object sender, RoutedEventArgs e)
    {
        EnsureCopyReplyLifecycle();
        var text = CoachReply.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        var epoch = ++copyReplyEpoch;
        if (!TryCopyReply(text))
        {
            model.Say(L.T("剪贴板暂时被占用，请再点一次复制"));
            return;
        }
        copyReplyFeedbackActive = true;
        copyReplyDirty = true;
        UiText.Set(CopyReplyBtn, "Content", () => L.T("✓ 已复制"));
        await Task.Delay(1800);
        if (epoch != copyReplyEpoch) return;
        copyReplyFeedbackActive = false;
        if (IsLoaded) ResetCopyReplyButton();
    }

    private static bool TryCopyReply(string text)
    {
        for (var i = 0; i < 3; i++)
        {
            try
            {
                Clipboard.SetDataObject(text, true);
                return true;
            }
            catch
            {
                Thread.Sleep(25);
            }
        }
        return false;
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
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
    private bool fillingReadyGroups;
    private string? pendingReadyGroupId;
    private readonly Dictionary<string, CheckBox> preMeetingCheckBoxes = new(StringComparer.Ordinal);
    private ProjectNote[] confirmedPreMeetingNotes = [];
    private string? confirmedForSessionId;
    private string? confirmedTargetId;
    private bool startingFromReadyPanel;

    private sealed record MacGroupOption(string? Id, string Name);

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
        PreMeetingSeedBox.GotFocus += (_, _) => AllowKey(true);
        PreMeetingSeedBox.LostFocus += (_, _) => AllowKey(false);
        PreMeetingSeedBox.AddHandler(PointerPressedEvent, (_, _) => AllowKey(true), RoutingStrategies.Tunnel);

        Model.CoachChanged += OnCoachChanged;
        Model.PreMeetingRecallChanged += OnMacPreMeetingRecallChanged;
        Model.RadarChanged += OnMacRadarChanged;
        Model.PostMeetingBundleChanged += OnMacPostMeetingBundleChanged;
        AddHandler(KeyDownEvent, OnLivePanelKeyDown, RoutingStrategies.Tunnel);
    }

    private void UnwireCoach()
    {
        Model.CoachChanged -= OnCoachChanged;
        Model.PreMeetingRecallChanged -= OnMacPreMeetingRecallChanged;
        Model.RadarChanged -= OnMacRadarChanged;
        Model.PostMeetingBundleChanged -= OnMacPostMeetingBundleChanged;
    }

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

    private void CoachEnable_Click(object? sender, RoutedEventArgs e)
    {
        var currentTarget = AiClient.TargetId(Model.Ai.Current);
        var bg = confirmedPreMeetingNotes;
        if (bg.Length > 0 && (confirmedForSessionId != Model.LiveSessionId || confirmedTargetId != currentTarget || !Model.IsCurrentCoachContext(bg)))
        {
            confirmedPreMeetingNotes = [];
            confirmedForSessionId = null;
            confirmedTargetId = null;
            bg = [];
        }
        Model.EnableCoach(CoachRoomCheck.IsChecked == true, background: bg.Length > 0 ? bg : null, remember: RememberCoachCheck.IsChecked == true);
    }

    private void FillReadyGroups()
    {
        fillingReadyGroups = true;
        try
        {
            var prev = pendingReadyGroupId;
            var options = new List<MacGroupOption> { new(null, L.T("不关联分组")) };
            foreach (var g in Model.Store.Groups)
                options.Add(new(g.Id, g.Name));
            ReadyGroupBox.ItemsSource = options;
            var match = options.FirstOrDefault(o => string.Equals(o.Id, prev, StringComparison.Ordinal)) ?? options[0];
            pendingReadyGroupId = match.Id;
            ReadyGroupBox.SelectedItem = match;
        }
        finally
        {
            fillingReadyGroups = false;
        }
        RenderPreMeetingGroupState();
    }

    private void ReadyGroup_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (fillingReadyGroups) return;
        pendingReadyGroupId = (ReadyGroupBox.SelectedItem as MacGroupOption)?.Id;
        RenderPreMeetingGroupState();
    }

    private void RenderPreMeetingGroupState()
    {
        confirmedPreMeetingNotes = [];
        if (string.IsNullOrEmpty(pendingReadyGroupId))
        {
            PreMeetingCard.IsVisible = false;
            Model.ClearPreMeetingRecall();
            ApplyCapturable();
            return;
        }
        PreMeetingCard.IsVisible = true;
        ApplyCapturable();
        _ = Model.LoadPreMeetingCandidatesAsync(pendingReadyGroupId, PreMeetingSeedBox.Text);
    }

    private void PreMeetingQuery_Click(object? sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(pendingReadyGroupId))
            _ = Model.LoadPreMeetingCandidatesAsync(pendingReadyGroupId, PreMeetingSeedBox.Text);
    }

    private void PreMeetingSeed_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        PreMeetingQuery_Click(sender, e);
    }

    private void OnMacPreMeetingRecallChanged() => Dispatcher.UIThread.Post(RenderPreMeetingCandidatesUi);

    private void RenderPreMeetingCandidatesUi()
    {
        if (isClosed) return;
        PreMeetingCandidatesPanel.Children.Clear();
        preMeetingCheckBoxes.Clear();

        var candidates = Model.PreMeetingCandidates;
        PreMeetingEmptyHint.IsVisible = candidates.Count == 0;
        PreMeetingEmptyHint.Text = string.IsNullOrEmpty(pendingReadyGroupId)
            ? L.T("请先选择一个项目分组，仅在该分组本地记录内召回。")
            : L.T("当前分组暂无匹配的本地记忆、待办或历史纪要。");

        foreach (var cand in candidates)
        {
            var cb = new CheckBox
            {
                IsChecked = false,
                Content = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = $"[{cand.Kind}] {cand.Title}", FontSize = 11.5, FontWeight = FontWeight.SemiBold, Foreground = Palette.NightText, TextWrapping = TextWrapping.Wrap },
                        new TextBlock { Text = cand.Snippet, FontSize = 11, Foreground = Palette.NightMuted, TextWrapping = TextWrapping.Wrap, MaxLines = 2 },
                    },
                },
            };
            cb.IsCheckedChanged += (_, _) => UpdatePreMeetingButtonsUi();
            preMeetingCheckBoxes[cand.Id] = cb;
            PreMeetingCandidatesPanel.Children.Add(new Border
            {
                Background = Palette.Night,
                BorderBrush = Palette.NightBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 6),
                Child = cb,
            });
        }
        UpdatePreMeetingButtonsUi();
        ApplyCapturable();
    }

    private void PreMeetingConfirm_Click(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(pendingReadyGroupId)) return;
        var ids = preMeetingCheckBoxes.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).ToArray();
        confirmedPreMeetingNotes = Model.ConfirmPreMeetingCandidates(pendingReadyGroupId, ids);
        UpdatePreMeetingButtonsUi();
    }

    private void PreMeetingClear_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var cb in preMeetingCheckBoxes.Values) cb.IsChecked = false;
        confirmedPreMeetingNotes = !string.IsNullOrEmpty(pendingReadyGroupId)
            ? Model.ConfirmPreMeetingCandidates(pendingReadyGroupId, [])
            : [];
        UpdatePreMeetingButtonsUi();
    }

    private void UpdatePreMeetingButtonsUi()
    {
        var any = preMeetingCheckBoxes.Count > 0;
        var checkedCnt = preMeetingCheckBoxes.Values.Count(c => c.IsChecked == true);
        PreMeetingConfirmBtn.IsEnabled = any && checkedCnt > 0;
        PreMeetingClearBtn.IsEnabled = any && (checkedCnt > 0 || confirmedPreMeetingNotes.Length > 0);
        PreMeetingStatusText.Foreground = confirmedPreMeetingNotes.Length > 0 ? Palette.OnAirText : Palette.NightMuted;
        PreMeetingStatusText.Text = confirmedPreMeetingNotes.Length > 0
            ? L.F("已确认 {0} 条背景（仅确认条目可进入 AI 参谋）", confirmedPreMeetingNotes.Length)
            : L.T("未确认前不会进入 AI 参谋或云端提示词");
    }

    private void OnLiveSessionTransitioned(string? liveId)
    {
        if (startingFromReadyPanel && !string.IsNullOrEmpty(liveId))
        {
            confirmedForSessionId = liveId;
            confirmedTargetId = AiClient.TargetId(Model.Ai.Current);
            pendingReadyGroupId = null;
            return;
        }
        if (confirmedForSessionId != liveId)
        {
            confirmedPreMeetingNotes = [];
            confirmedForSessionId = null;
            confirmedTargetId = null;
            pendingReadyGroupId = null;
        }
    }

    private void ResetPreMeetingStateOnStop()
    {
        confirmedPreMeetingNotes = [];
        confirmedForSessionId = null;
        confirmedTargetId = null;
        pendingReadyGroupId = null;
        preMeetingCheckBoxes.Clear();
        PreMeetingCandidatesPanel.Children.Clear();
    }

    private async Task StartMeetingWithPreMeetingSelectionAsync()
    {
        var chosenGroup = pendingReadyGroupId;
        var groupStillExists = !string.IsNullOrEmpty(chosenGroup)
            && Model.Store.Groups.Any(g => string.Equals(g.Id, chosenGroup, StringComparison.Ordinal));
        // Fail-closed: ONLY candidates explicitly confirmed by the user enter LiveCoach!
        var bgNotes = groupStillExists
            ? confirmedPreMeetingNotes.Take(ProjectContext.Limit).ToArray()
            : [];
        Model.ArmPreMeetingLaunch(groupStillExists ? chosenGroup : null, bgNotes);
        startingFromReadyPanel = true;
        try
        {
            await App.Instance.ToggleListening();
        }
        finally
        {
            startingFromReadyPanel = false;
        }
        if (Model.IsListening && Model.LiveSessionId is { } liveId)
        {
            if (groupStillExists && Model.Store.Groups.Any(g => string.Equals(g.Id, chosenGroup, StringComparison.Ordinal)))
            {
                Model.Store.MoveToGroup(liveId, chosenGroup);
                Model.UpdateLiveRadarScope(chosenGroup, bgNotes);
            }
            confirmedPreMeetingNotes = bgNotes;
            confirmedForSessionId = liveId;
            confirmedTargetId = AiClient.TargetId(Model.Ai.Current);
            pendingReadyGroupId = null;
        }
        else
        {
            confirmedPreMeetingNotes = [];
            confirmedForSessionId = null;
            confirmedTargetId = null;
            Model.ClearPreMeetingRecall();
        }
    }

    private void OnMacRadarChanged() => Dispatcher.UIThread.Post(RefreshRadarUi);

    private void RefreshRadarUi()
    {
        if (isClosed) return;
        var alerts = Model.ConsistencyRadar.Alerts;
        var show = Model.IsListening && !ReadyPanel.IsVisible && alerts.Count > 0;
        LiveRadarCard.IsVisible = show;
        RadarAlertsPanel.Children.Clear();
        RadarHeaderTitle.Text = alerts.Count > 0 ? L.F("口径冲突雷达 ({0})", alerts.Count) : L.T("口径冲突雷达");

        foreach (var alert in alerts)
        {
            var dismiss = new Button { Content = "×", Classes = { "nightIcon" }, Padding = new Thickness(5, 1), FontSize = 11.5 };
            var alertId = alert.Id;
            dismiss.Click += (_, _) => Model.ConsistencyRadar.DismissAlert(alertId);

            var header = new DockPanel();
            DockPanel.SetDock(dismiss, Dock.Right);
            header.Children.Add(dismiss);
            header.Children.Add(new TextBlock
            {
                Text = alert.ConflictReason,
                FontSize = 11.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = Palette.WarnText,
                TextWrapping = TextWrapping.Wrap,
            });

            var priorHeader = alert.PriorAt is { } pat
                ? L.F("历史对照 · {0} ({1})", alert.PriorSessionTitle, TranscriptExport.Clock(pat))
                : L.F("历史对照 · {0}", alert.PriorSessionTitle);

            RadarAlertsPanel.Children.Add(new Border
            {
                Background = Palette.Night,
                BorderBrush = Palette.WarnBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 6),
                Child = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        header,
                        new TextBlock { Text = L.F("本场 {0}：{1}", TranscriptExport.Clock(alert.CurrentAt), alert.CurrentQuote), FontSize = 11, Foreground = Palette.NightText, TextWrapping = TextWrapping.Wrap },
                        new TextBlock { Text = priorHeader, FontSize = 10.5, Foreground = Palette.NightFaint, TextWrapping = TextWrapping.Wrap },
                        new TextBlock { Text = alert.PriorQuote, FontSize = 10.5, Foreground = Palette.NightMuted, TextWrapping = TextWrapping.Wrap },
                    },
                },
            });
        }
        ApplyCapturable();
    }

    private void OnMacPostMeetingBundleChanged(PostMeetingCloseoutBundle? bundle) =>
        Dispatcher.UIThread.Post(() => RefreshMacCloseoutCard(bundle));

    private void RefreshMacCloseoutCard(PostMeetingCloseoutBundle? bundle)
    {
        if (isClosed) return;
        if (Model.IsListening || ReadyPanel.IsVisible || bundle == null || !string.Equals(bundle.SessionId, sessionId, StringComparison.Ordinal))
        {
            LiveCloseoutHost.Content = null;
            return;
        }
        LiveCloseoutHost.Content = RecordsWindow.BuildMacCloseoutCard(this, Model, bundle);
    }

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

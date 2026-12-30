using Android.Views;
using Android.Widget;
using Flora.Localization;
using Google.Android.Material.Button;
using Google.Android.Material.Dialog;

namespace Flora.App.UI;

public sealed partial class LiveFragment
{
    private void WireFocusActions(View root)
    {
        root.FindViewById<MaterialButton>(Resource.Id.liveFocusAction)!.Click += (_, _) => OnFocusAction();
        root.FindViewById<MaterialButton>(Resource.Id.liveFocusAsk)!.Click += (_, _) => Model.AskCoach();
        root.FindViewById<MaterialButton>(Resource.Id.liveFocusOff)!.Click += (_, _) => Model.DisableFocus();
    }

    private void OnFocusAction()
    {
        if (!isStarted || Model.LiveSessionId is not { } id) return;
        var view = Model.Focus;
        if (view.Enabled) { Model.RefreshFocus(); return; }
        if (view.State != CoachState.Off || Model.FocusTarget is not { } target) return;
        ConfirmFocus(view.Service, () => Model.EnableFocus(id, target));
    }

    private void ConfirmFocus(string service, Action approved)
    {
        activeDialog?.Dismiss();
        activeDialog = new MaterialAlertDialogBuilder(RequireContext())
            .SetTitle(L.T("本场开启 AI 参谋"))!
            .SetMessage(L.T("下方 AI 服务会收到本场上次重点和未总结的逐字稿，含续录前的发言。建议答复会用最近的原话。切换页面后仍会发送，长会可能分次计费。")
                + "\n\n" + service)!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .SetPositiveButton(L.T("本场开启 AI 参谋"), (_, _) =>
            {
                if (isStarted && IsAdded) approved();
            })!.Show();
    }

    private void RenderFocus()
    {
        if (!isStarted || selectedTab != LiveTab.Focus || liveFocusPane is not { } pane) return;
        var view = Model.Focus;
        var action = pane.FindViewById<MaterialButton>(Resource.Id.liveFocusAction)!;
        var ask = pane.FindViewById<MaterialButton>(Resource.Id.liveFocusAsk);
        var off = pane.FindViewById<MaterialButton>(Resource.Id.liveFocusOff)!;
        action.Text = view.Enabled ? L.T("立即更新") : L.T("本场开启 AI 参谋");
        action.Enabled = view.CanRefresh || (view.State == CoachState.Off && view.Service.Length > 0);
        if (ask != null)
        {
            ask.Text = L.T("怎么回答？");
            ask.Visibility = view.Enabled ? ViewStates.Visible : ViewStates.Gone;
            ask.Enabled = view.CanAsk;
        }
        off.Text = L.T("关闭");
        off.Visibility = view.Enabled ? ViewStates.Visible : ViewStates.Gone;
        var status = FocusStatus(view);
        if (view.Enabled || view.State == CoachState.Off)
        {
            var timing = L.F("有新发言时，自动更新间隔至少 {0} 秒。", Model.FocusInterval);
            status = string.Join("\n", new[] { view.Service, timing, status }.Where(s => s.Length > 0));
        }
        pane.FindViewById<TextView>(Resource.Id.liveFocusStatus)!.Text = status;
        var brief = view.Brief;
        pane.FindViewById<TextView>(Resource.Id.liveFocusSummary)!.Text = brief?.Focus ?? "";
        var details = new List<string>();
        void Add(string heading, string value)
        {
            if (!string.IsNullOrWhiteSpace(value)) details.Add(heading + "\n" + value);
        }
        if (brief != null)
        {
            Add(brief.FromMe ? L.T("下一步建议") : L.T("建议这样说"), brief.Reply);
            Add(L.T("可以追问"), brief.Question);
            Add(L.T("待确认"), brief.Need);
            Add(L.T("风险"), brief.Risk);
            Add(L.T("会议原话"), brief.Quote);
        }
        pane.FindViewById<TextView>(Resource.Id.liveFocusDetails)!.Text = string.Join("\n\n", details);
    }

    private static string FocusStatus(CoachView view) => view.Feedback switch
    {
        RefreshFeedback.NoSpeech => L.T("还没有定稿的发言。等一句话出现在逐字稿里再更新。"),
        RefreshFeedback.InProgress => L.T("正在分析这段发言，无需重复点击。"),
        RefreshFeedback.Queued => L.T("新发言已排队，当前分析结束后立即更新。"),
        RefreshFeedback.Recent => L.T("刚刚已请求过这段发言，请稍后重试。"),
        RefreshFeedback.UpToDate => L.T("没有新增发言，已保留上次重点。"),
        _ => view.State switch
        {
            CoachState.Off => L.T("结合上次重点，补充本场尚未总结的定稿发言，包括你的麦克风。"),
            CoachState.NoService => L.T("请先在「设置 › AI 服务」中配置模型并测试连接。"),
            CoachState.InvalidKey => L.T("AI 服务的 key 不可用"),
            CoachState.Listening when view.LocalOnly => L.T("已收到我方发言，点「立即更新」即可总结。"),
            CoachState.Listening => L.T("等待发言，听完一段后自动分析。"),
            CoachState.Pending => L.T("正在听取新的内容…"),
            CoachState.Thinking => L.T("正在分析刚才的发言…"),
            CoachState.Paused => L.T("会议已暂停，参谋不会发送请求。"),
            CoachState.Failed => L.T("分析失败，请检查 AI 服务后重试。"),
            CoachState.RateLimited => L.F("AI 服务限流，{0} 秒后可重试。", view.RetrySeconds),
            CoachState.NoEvidence => L.T("暂时没听到明确的观点，等待下段发言。"),
            CoachState.Timeout => L.T("分析超时，请稍后重试。"),
            _ => ""
        }
    };
}

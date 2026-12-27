using System.Windows;
using Flora.Localization;

namespace Flora.App;

public partial class LiveMeetingPanel
{
    private void WireProactive()
    {
        PreMeetingCard.Bind(model, OnPreMeetingCandidatesConfirmed);
        LiveRadarCard.Bind(model);
        model.RadarChanged += OnRadarChanged;
        model.PostMeetingBundleChanged += OnPostMeetingBundleChanged;
    }

    private void UnwireProactive()
    {
        model.RadarChanged -= OnRadarChanged;
        model.PostMeetingBundleChanged -= OnPostMeetingBundleChanged;
    }

    private void OnPreMeetingCandidatesConfirmed(ProjectNote[] confirmed)
    {
        SetBackground(confirmed);
        SyncProactivePrivacy();
    }

    private void OnRadarChanged() => Dispatcher.BeginInvoke(RefreshRadarUi);

    private void RefreshRadarUi()
    {
        var alerts = model.ConsistencyRadar.Alerts;
        var visible = model.IsListening && ReadyPanel.Visibility != Visibility.Visible && alerts.Count > 0;
        LiveRadarCard.SetAlerts(alerts);
        LiveRadarCard.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        SyncProactivePrivacy();
    }

    private void OnPostMeetingBundleChanged(PostMeetingCloseoutBundle? bundle) =>
        Dispatcher.BeginInvoke(() => RefreshCloseoutCardUi(bundle));

    private void RefreshCloseoutCardUi(PostMeetingCloseoutBundle? bundle)
    {
        if (!model.IsListening && ReadyPanel.Visibility != Visibility.Visible && bundle != null && bundle.SessionId == sessionId)
            LiveCloseoutCard.Bind(model, bundle);
        else
            LiveCloseoutCard.Bind(model, null);
    }

    private void SyncProactivePrivacy()
    {
        var readyCardVisible = ReadyPanel.Visibility == Visibility.Visible && ReadyBriefCard.Visibility == Visibility.Visible;
        var radarVisible = LiveRadarCard.Visibility == Visibility.Visible;
        host.RecordsWorkspace.ViewModel.PreMeetingMemoryCardVisible = readyCardVisible;
        host.RecordsWorkspace.ViewModel.ConsistencyRadarVisible = radarVisible;
        ApplyCapturable();
        host.RefreshCapture();
    }

    private void RenderReadyBriefCore()
    {
        if (ReadyBriefCard == null || ReadyBriefText == null) return;
        if (string.IsNullOrEmpty(pendingReadyGroupId))
        {
            ReadyBriefCard.Visibility = Visibility.Collapsed;
            ReadyBriefText.Text = "";
            PreMeetingCard.SetGroup(null);
            SyncProactivePrivacy();
            return;
        }
        PreMeetingCard.SetGroup(pendingReadyGroupId);
        ReadyBriefText.Text = L.T("仅在当前分组本地召回，需手动勾选确认后才会注入 AI 参谋。");
        ReadyBriefCard.Visibility = Visibility.Visible;
        SyncProactivePrivacy();
    }
}

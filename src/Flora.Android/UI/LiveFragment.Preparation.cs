using Android.Views;
using Android.Widget;
using Flora.App.Platform;
using Flora.Localization;
using Google.Android.Material.Dialog;

namespace Flora.App.UI;

public sealed partial class LiveFragment
{
    private bool PreparingRecording => startingMeeting || MeetingForegroundService.IsStartingRecording;

    private void RenderMeetingUpdates()
    {
        if (View is not { } root) return;
        var draft = Model.Preparation;
        var settings = Model.Settings;
        var setup = Model.Ai.Current == null || Model.Ai.State is AiClient.KeyState.Invalid or AiClient.KeyState.None;
        root.FindViewById<TextView>(Resource.Id.readyUpdatesHint)!.Text =
            L.T("以下两项仅对本场生效。更新越频繁，AI 用量越多。");
        root.FindViewById<TextView>(Resource.Id.readyFocusLabel)!.Text = L.T("实时重点");
        root.FindViewById<TextView>(Resource.Id.readyLiveNotesLabel)!.Text = L.T("自动纪要");
        var focusOn = draft.LiveFocus(settings);
        void Value(int id, string label)
        {
            var text = root.FindViewById<TextView>(id)!;
            var needsAi = id == Resource.Id.readyFocusValue ? focusOn : draft.AutomaticNotes(settings);
            text.Text = setup && needsAi ? L.T("去配置") : label;
        }
        Value(Resource.Id.readyFocusValue, !focusOn
            ? L.T("关闭") : L.F("{0} 秒", draft.FocusInterval(settings)));
        Value(Resource.Id.readyLiveNotesValue, draft.LiveNotes(settings)
            ? L.F("{0} 秒", draft.NotesInterval(settings)) : draft.AutomaticNotes(settings) ? L.T("仅会后") : L.T("关闭"));
        root.FindViewById<View>(Resource.Id.readyFocusRow)!.Enabled = !PreparingRecording;
        root.FindViewById<View>(Resource.Id.readyLiveNotesRow)!.Enabled = !PreparingRecording;
    }

    private void PickMeetingUpdate(bool focus)
    {
        if (!isStarted || !IsAdded || PreparingRecording || Model.IsListening) return;
        var ai = Model.Ai;
        if (!ai.Usable || ai.Current is not { } provider || AiClient.TargetId(provider) is not { } target ||
            !System.Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out var uri))
        {
            StartActivity(AiProvidersActivity.CreateIntent(RequireContext()));
            return;
        }

        var draft = Model.Preparation;
        var settings = Model.Settings;
        var options = focus ? MeetingUpdates.FocusIntervals : MeetingUpdates.NotesIntervals;
        int current = focus
            ? (draft.FocusSeconds ?? (settings.LiveFocus ? settings.FocusIntervalSeconds : 0))
            : (draft.NotesSeconds ?? (settings.LiveNotes ? settings.NotesIntervalSeconds : 0));
        int preferred = focus
            ? (settings.LiveFocus ? settings.FocusIntervalSeconds : 0)
            : (settings.LiveNotes ? settings.NotesIntervalSeconds : 0);
        var values = focus ? options.Prepend(0).ToArray() : [0, MeetingUpdates.AfterMeeting, .. options];
        var labels = values.Select(n =>
        {
            var label = n == 0 ? L.T("关闭") : n == MeetingUpdates.AfterMeeting ? L.T("仅会后") : L.F("{0} 秒", n);
            return n == preferred ? label + " · " + L.T("默认") : label;
        }).ToArray();

        void Apply(int seconds)
        {
            if (!isStarted || !IsAdded || PreparingRecording || Model.IsListening ||
                !ReferenceEquals(draft, Model.Preparation) || !ai.Usable || target != AiClient.TargetId(ai.Current)) return;
            Model.Preparation = focus ? draft.WithFocus(target, seconds) : draft.WithNotes(seconds);
            RenderMeetingUpdates();
        }

        activeDialog?.Dismiss();
        activeDialog = new MaterialAlertDialogBuilder(RequireContext())
            .SetTitle((focus ? L.T("实时重点") : L.T("自动纪要")) + " · " + L.T("仅本场"))!
            .SetSingleChoiceItems(labels, Array.IndexOf(values, current), (sender, args) =>
            {
                (sender as AndroidX.AppCompat.App.AlertDialog)?.Dismiss();
                if (!isStarted || !IsAdded || args.Which < 0 || args.Which >= values.Length) return;
                var seconds = values[args.Which];
                Apply(seconds);
            })!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .Show();
    }
}

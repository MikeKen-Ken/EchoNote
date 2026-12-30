using Android.Graphics;
using Android.Views;
using Android.Widget;
using Flora.Localization;
using Google.Android.Material.MaterialSwitch;

namespace Flora.App.UI;

public sealed partial class SettingsFragment
{
    private TextView? liveNotesTitle;
    private TextView? liveNotesSub;
    private MaterialSwitch? liveNotesSwitch;
    private TextView? liveFocusTitle;
    private TextView? liveFocusSub;
    private MaterialSwitch? liveFocusSwitch;

    private void BindLiveUpdatesViews(View root)
    {
        liveNotesTitle = root.FindViewById<TextView>(Resource.Id.settingsLiveNotesTitle);
        liveNotesSub = root.FindViewById<TextView>(Resource.Id.settingsLiveNotesSub);
        liveNotesSwitch = root.FindViewById<MaterialSwitch>(Resource.Id.settingsLiveNotesSwitch);
        liveFocusTitle = root.FindViewById<TextView>(Resource.Id.settingsLiveFocusTitle);
        liveFocusSub = root.FindViewById<TextView>(Resource.Id.settingsLiveFocusSub);
        liveFocusSwitch = root.FindViewById<MaterialSwitch>(Resource.Id.settingsLiveFocusSwitch);
        root.FindViewById<TextView>(Resource.Id.settingsNotesInterval)!.Click += (_, _) => PickInterval(false);
        root.FindViewById<TextView>(Resource.Id.settingsFocusInterval)!.Click += (_, _) => PickInterval(true);
    }

    private void ClearLiveUpdatesViews()
    {
        liveNotesTitle = null;
        liveNotesSub = null;
        liveNotesSwitch = null;
        liveFocusTitle = null;
        liveFocusSub = null;
        liveFocusSwitch = null;
    }

    private void WireLiveUpdatesEvents()
    {
        if (liveNotesSwitch != null)
        {
            liveNotesSwitch.CheckedChange += (_, args) =>
            {
                if (suppressEvents) return;
                var s = Model.Settings;
                SaveIntervals(args.IsChecked, s.FocusIntervalSeconds, s.NotesIntervalSeconds, s.LiveFocus);
            };
        }
        if (liveFocusSwitch != null)
        {
            liveFocusSwitch.CheckedChange += (_, args) =>
            {
                if (suppressEvents) return;
                var s = Model.Settings;
                SaveIntervals(s.LiveNotes, s.FocusIntervalSeconds, s.NotesIntervalSeconds, args.IsChecked);
            };
        }
    }

    private void RefreshLiveUpdatesText(AppSettings s)
    {
        if (liveNotesTitle != null) liveNotesTitle.Text = L.T("自动纪要");
        if (liveNotesSub != null)
            liveNotesSub.Text = L.T("关闭后，会议中和结束时都不会自动生成纪要。可在会前单独选择「仅会后」。");
        if (View?.FindViewById<TextView>(Resource.Id.settingsNotesInterval) is { } notesRow)
        {
            notesRow.Text = L.T("纪要更新间隔") + "  ·  " + L.F("{0} 秒", s.NotesIntervalSeconds) + "  ▾";
            notesRow.Enabled = s.LiveNotes;
            notesRow.SetTextColor(new Color(s.LiveNotes ? ColorPrimary : ColorMuted));
        }
        if (liveFocusTitle != null) liveFocusTitle.Text = L.T("开会时默认开启实时重点");
        if (liveFocusSub != null)
            liveFocusSub.Text = L.T("打开时，开始会议后自动开启实时重点、建议回答与追问提示。关掉可在会前或会议中按需手动开启。");
        if (View?.FindViewById<TextView>(Resource.Id.settingsFocusInterval) is { } focusRow)
        {
            focusRow.Text = L.T("实时重点更新间隔") + "  ·  " + L.F("{0} 秒", s.FocusIntervalSeconds) + "  ▾";
            focusRow.Enabled = s.LiveFocus;
            focusRow.SetTextColor(new Color(s.LiveFocus ? ColorPrimary : ColorMuted));
        }
    }

    private void RefreshLiveUpdatesSwitches(AppSettings s)
    {
        if (liveNotesSwitch != null) liveNotesSwitch.Checked = s.LiveNotes;
        if (liveFocusSwitch != null) liveFocusSwitch.Checked = s.LiveFocus;
    }

    private void PickInterval(bool focus)
    {
        var s = Model.Settings;
        var options = focus ? MeetingUpdates.FocusIntervals : MeetingUpdates.NotesIntervals;
        ShowChoiceDialog(focus ? L.T("实时重点更新间隔") : L.T("纪要更新间隔"),
            options.Select(n => (n.ToString(), L.F("{0} 秒", n))).ToArray(),
            (focus ? s.FocusIntervalSeconds : s.NotesIntervalSeconds).ToString(), value =>
            {
                var seconds = int.Parse(value);
                SaveIntervals(s.LiveNotes, focus ? seconds : s.FocusIntervalSeconds,
                    focus ? s.NotesIntervalSeconds : seconds);
            });
    }

    private void SaveIntervals(bool live, int focus, int notes, bool? liveFocus = null)
    {
        if (!Model.Settings.TrySaveLiveUpdates(live, focus, notes, liveFocus ?? Model.Settings.LiveFocus))
            ShowToast(L.T("无法保存设置，请检查磁盘空间和权限。"));
        RefreshAll();
    }
}

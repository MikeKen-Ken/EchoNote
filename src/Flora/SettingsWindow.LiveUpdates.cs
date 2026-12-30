using System.Windows;

namespace Flora.App;

public partial class SettingsWindow
{
    private void LoadMeetingLiveDefaults(AppSettings s)
    {
        ForgetCoach.Visibility = s.AutoCoachTarget == null || !s.AutoCoachCumulative ? Visibility.Collapsed : Visibility.Visible;
        LiveFocusOn.IsChecked = s.LiveFocus;
        LiveNotesOn.IsChecked = s.LiveNotes;
    }

    private void SaveMeetingLiveDefaults(AppSettings s)
    {
        s.LiveFocus = LiveFocusOn.IsChecked == true;
        s.LiveNotes = LiveNotesOn.IsChecked == true;
    }

    private void ForgetCoach_Click(object sender, RoutedEventArgs e)
    {
        if (model.SaveAutoCoach(null, false)) ForgetCoach.Visibility = Visibility.Collapsed;
    }
}

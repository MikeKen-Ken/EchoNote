using System.Windows;
using System.Windows.Controls;

namespace Flora.App.Workspaces.Inspector;

/// Unified AI Q&A + Evidence Timeline drawer panel (absorbs both AskMeetingWindow and ConversationTimelineWindow).
public partial class AiAskTimelinePanel : UserControl
{
    public AiAskTimelinePanel() => InitializeComponent();

    public void Bind(
        AppModel model,
        string? sessionId,
        string? activeId,
        string? projectId,
        HashSet<string> visibleIds,
        Func<IReadOnlyList<WeChatMessage>> chatMessagesProvider,
        Func<ConversationLine, bool> openLine,
        Action<Evidence, string?> rememberMemory,
        bool showTimeline = false)
    {
        if (sessionId != null)
            AskView.Bind(model, sessionId);
        if (activeId != null)
            TimelineView.Bind(model, activeId, projectId, visibleIds, chatMessagesProvider, openLine, rememberMemory);

        if (showTimeline || sessionId == null)
            TimelineModeBtn.IsChecked = true;
        else
            AskModeBtn.IsChecked = true;
        SyncMode();
    }

    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) SyncMode();
    }

    private void SyncMode()
    {
        var timeline = TimelineModeBtn.IsChecked == true;
        AskView.Visibility = timeline ? Visibility.Collapsed : Visibility.Visible;
        TimelineView.Visibility = timeline ? Visibility.Visible : Visibility.Collapsed;
    }
}

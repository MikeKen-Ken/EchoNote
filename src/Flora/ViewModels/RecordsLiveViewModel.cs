namespace Flora.App.ViewModels;

public enum RecordsInspectorTab
{
    AiAskTimeline = 0,
    Speakers = 1,
    DevBrief = 2,
    Scratchpad = 3,
}

/// Coordinates state between the Records/Live workspace, collapsible right inspector drawer,
/// and secondary-monitor pop-out host.
public sealed class RecordsLiveViewModel : WorkspaceViewModelBase
{
    private bool isLiveMode;
    private bool inspectorOpen;
    private RecordsInspectorTab activeInspectorTab = RecordsInspectorTab.AiAskTimeline;
    private string? activeSessionId;
    private string? activeChatId;
    private bool isInspectorDetached;
    private bool preMeetingMemoryCardVisible;
    private bool consistencyRadarVisible;

    public bool IsLiveMode
    {
        get => isLiveMode;
        set
        {
            if (Set(ref isLiveMode, value))
                Raise(nameof(IsPrivacySensitive));
        }
    }

    public bool InspectorOpen
    {
        get => inspectorOpen;
        set
        {
            if (Set(ref inspectorOpen, value))
                Raise(nameof(IsPrivacySensitive));
        }
    }

    public RecordsInspectorTab ActiveInspectorTab
    {
        get => activeInspectorTab;
        set
        {
            if (Set(ref activeInspectorTab, value))
                Raise(nameof(IsPrivacySensitive));
        }
    }

    public string? ActiveSessionId
    {
        get => activeSessionId;
        set => Set(ref activeSessionId, value);
    }

    public string? ActiveChatId
    {
        get => activeChatId;
        set
        {
            if (Set(ref activeChatId, value))
                Raise(nameof(IsPrivacySensitive));
        }
    }

    public bool IsInspectorDetached
    {
        get => isInspectorDetached;
        set => Set(ref isInspectorDetached, value);
    }

    /// Wave 4 hook: pre-meeting zero-egress memory candidate card visibility.
    public bool PreMeetingMemoryCardVisible
    {
        get => preMeetingMemoryCardVisible;
        set
        {
            if (Set(ref preMeetingMemoryCardVisible, value))
                Raise(nameof(IsPrivacySensitive));
        }
    }

    /// Wave 4 hook: in-meeting consistency radar drawer visibility.
    public bool ConsistencyRadarVisible
    {
        get => consistencyRadarVisible;
        set
        {
            if (Set(ref consistencyRadarVisible, value))
                Raise(nameof(IsPrivacySensitive));
        }
    }

    public bool IsPrivacySensitive =>
        isLiveMode
        || !string.IsNullOrEmpty(activeChatId)
        || (inspectorOpen && activeInspectorTab is RecordsInspectorTab.AiAskTimeline or RecordsInspectorTab.Speakers or RecordsInspectorTab.DevBrief or RecordsInspectorTab.Scratchpad)
        || preMeetingMemoryCardVisible
        || consistencyRadarVisible;

    public void OpenInspector(RecordsInspectorTab tab)
    {
        ActiveInspectorTab = tab;
        InspectorOpen = true;
    }

    public void CloseInspector() => InspectorOpen = false;
}

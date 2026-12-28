namespace Flora.App.ViewModels;

public enum ActionsTodosSubTab
{
    Todos = 0,
    Followup = 1,
    Confirmed = 2,
}

/// ViewModel for ActionsTodosWorkspace (unified TodoCenter + Followup + Research Tab 1).
public sealed class ActionsTodosViewModel : WorkspaceViewModelBase
{
    private ActionsTodosSubTab activeTab = ActionsTodosSubTab.Todos;
    private int todoFilterStatus;
    private string todoSearchText = "";
    private bool followupPrivacyActive;

    public ActionsTodosSubTab ActiveTab
    {
        get => activeTab;
        set
        {
            if (Set(ref activeTab, value))
                Raise(nameof(IsPrivacySensitive));
        }
    }

    public int TodoFilterStatus
    {
        get => todoFilterStatus;
        set => Set(ref todoFilterStatus, value);
    }

    public string TodoSearchText
    {
        get => todoSearchText;
        set => Set(ref todoSearchText, value);
    }

    public bool FollowupPrivacyActive
    {
        get => followupPrivacyActive;
        set
        {
            if (Set(ref followupPrivacyActive, value))
                Raise(nameof(IsPrivacySensitive));
        }
    }

    public bool IsPrivacySensitive =>
        PrivacyUxPolicies.IsWindowsTodosPrivacySensitive(
            activeTab == ActionsTodosSubTab.Todos,
            activeTab == ActionsTodosSubTab.Followup,
            activeTab == ActionsTodosSubTab.Confirmed,
            followupPrivacyActive);
}

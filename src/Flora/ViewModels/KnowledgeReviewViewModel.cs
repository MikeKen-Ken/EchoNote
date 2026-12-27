namespace Flora.App.ViewModels;

public enum KnowledgeReviewSubTab
{
    ProjectMemory = 0,
    DailyWeeklyReview = 1,
    Glossary = 2,
    Templates = 3,
}

/// ViewModel for KnowledgeReviewWorkspace (ProjectMemory + Daily/Weekly Review + Glossary + Templates).
public sealed class KnowledgeReviewViewModel : WorkspaceViewModelBase
{
    private KnowledgeReviewSubTab activeTab = KnowledgeReviewSubTab.ProjectMemory;
    private string? selectedGroupId;

    public KnowledgeReviewSubTab ActiveTab
    {
        get => activeTab;
        set
        {
            if (Set(ref activeTab, value))
                Raise(nameof(IsPrivacySensitive));
        }
    }

    public string? SelectedGroupId
    {
        get => selectedGroupId;
        set => Set(ref selectedGroupId, value);
    }

    public bool IsPrivacySensitive =>
        activeTab is KnowledgeReviewSubTab.ProjectMemory or KnowledgeReviewSubTab.DailyWeeklyReview;
}

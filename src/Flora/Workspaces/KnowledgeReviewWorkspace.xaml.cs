using System.Windows;
using System.Windows.Controls;
using Flora.App.ViewModels;

namespace Flora.App.Workspaces;

/// Workspace 3: ProjectMemory + Daily/Weekly Review + Glossary + Templates.
public partial class KnowledgeReviewWorkspace : UserControl
{
    public KnowledgeReviewViewModel ViewModel { get; } = new();
    private AppModel? model;
    private Func<IReadOnlyList<WeChatMessage>>? getMessages;
    private Func<Evidence, bool>? onOpenEvidence;
    private Action? onPrivacyChanged;

    public KnowledgeReviewWorkspace() => InitializeComponent();

    internal void Bind(AppModel appModel, Func<IReadOnlyList<WeChatMessage>> messagesProvider, Func<Evidence, bool> openEvidence, Action privacyChanged)
    {
        model = appModel;
        getMessages = messagesProvider;
        onOpenEvidence = openEvidence;
        onPrivacyChanged = privacyChanged;
    }

    internal void SelectTab(KnowledgeReviewSubTab tab, string? groupId = null, Evidence? seed = null, string? templateId = null)
    {
        ViewModel.ActiveTab = tab;
        MemoryTabBtn.IsChecked = tab == KnowledgeReviewSubTab.ProjectMemory;
        ReviewTabBtn.IsChecked = tab == KnowledgeReviewSubTab.DailyWeeklyReview;
        GlossaryTabBtn.IsChecked = tab == KnowledgeReviewSubTab.Glossary;
        TemplatesTabBtn.IsChecked = tab == KnowledgeReviewSubTab.Templates;
        SyncActiveTab(groupId, seed, templateId);
    }

    internal void OpenMemoryForUpdate(ProjectNote prior, string proposedText, string proposedSource, string? diffSummary)
    {
        if (model == null) return;
        SelectTab(KnowledgeReviewSubTab.ProjectMemory);
        MemoryView.OpenForUpdate(model, prior, proposedText, proposedSource, diffSummary);
    }

    internal void OpenMemoryForDraft(string? groupId, MemoryKind kind, string text, string source, string? banner = null)
    {
        if (model == null) return;
        SelectTab(KnowledgeReviewSubTab.ProjectMemory);
        MemoryView.OpenForDraft(model, groupId, kind, text, source, banner);
    }

    private void SubTab_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ViewModel.ActiveTab = ReviewTabBtn.IsChecked == true ? KnowledgeReviewSubTab.DailyWeeklyReview
            : GlossaryTabBtn.IsChecked == true ? KnowledgeReviewSubTab.Glossary
            : TemplatesTabBtn.IsChecked == true ? KnowledgeReviewSubTab.Templates
            : KnowledgeReviewSubTab.ProjectMemory;
        SyncActiveTab();
    }

    private void SyncActiveTab(string? groupId = null, Evidence? seed = null, string? templateId = null)
    {
        var tab = ViewModel.ActiveTab;
        MemoryView.Visibility = tab == KnowledgeReviewSubTab.ProjectMemory ? Visibility.Visible : Visibility.Collapsed;
        ReviewView.Visibility = tab == KnowledgeReviewSubTab.DailyWeeklyReview ? Visibility.Visible : Visibility.Collapsed;
        GlossaryView.Visibility = tab == KnowledgeReviewSubTab.Glossary ? Visibility.Visible : Visibility.Collapsed;
        TemplatesView.Visibility = tab == KnowledgeReviewSubTab.Templates ? Visibility.Visible : Visibility.Collapsed;

        if (model != null)
        {
            if (tab == KnowledgeReviewSubTab.ProjectMemory) MemoryView.Bind(model, groupId, seed);
            else if (tab == KnowledgeReviewSubTab.DailyWeeklyReview && getMessages != null && onOpenEvidence != null)
                ReviewView.Bind(model, getMessages, onOpenEvidence);
            else if (tab == KnowledgeReviewSubTab.Glossary) GlossaryView.Bind(model);
            else if (tab == KnowledgeReviewSubTab.Templates) TemplatesView.Bind(model, templateId);
        }
        onPrivacyChanged?.Invoke();
    }
}

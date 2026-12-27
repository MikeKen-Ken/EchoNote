using System.Windows;
using System.Windows.Controls;
using Flora.App.ViewModels;

namespace Flora.App.Workspaces;

/// Workspace 4: Unified Inbox + MediaImport + PhoneTransfer + WeChatSource.
public partial class SourcesImportWorkspace : UserControl
{
    public SourcesImportViewModel ViewModel { get; } = new();
    private AppModel? model;
    private WeChatPreference? preference;
    private WeChatSharedCache? cache;
    private Action<string>? onOpenMeeting;
    private Func<Evidence, bool>? onOpenEvidence;
    private Action? onPrivacyChanged;

    public SourcesImportWorkspace() => InitializeComponent();

    internal void Bind(
        AppModel appModel,
        WeChatPreference pref,
        WeChatSharedCache sharedCache,
        Action<string> openMeeting,
        Func<Evidence, bool> openEvidence,
        Action privacyChanged)
    {
        model = appModel;
        preference = pref;
        cache = sharedCache;
        onOpenMeeting = openMeeting;
        onOpenEvidence = openEvidence;
        onPrivacyChanged = privacyChanged;
    }

    internal void SelectTab(SourcesImportSubTab tab, string? initialMediaFile = null)
    {
        ViewModel.ActiveTab = tab;
        InboxTabBtn.IsChecked = tab == SourcesImportSubTab.Inbox;
        MediaTabBtn.IsChecked = tab == SourcesImportSubTab.MediaImport;
        PhoneTabBtn.IsChecked = tab == SourcesImportSubTab.PhoneTransfer;
        WeChatTabBtn.IsChecked = tab == SourcesImportSubTab.WeChatSource;
        SyncActiveTab(initialMediaFile);
    }

    private void SubTab_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ViewModel.ActiveTab = MediaTabBtn.IsChecked == true ? SourcesImportSubTab.MediaImport
            : PhoneTabBtn.IsChecked == true ? SourcesImportSubTab.PhoneTransfer
            : WeChatTabBtn.IsChecked == true ? SourcesImportSubTab.WeChatSource
            : SourcesImportSubTab.Inbox;
        SyncActiveTab();
    }

    private void SyncActiveTab(string? initialMediaFile = null)
    {
        var tab = ViewModel.ActiveTab;
        InboxView.Visibility = tab == SourcesImportSubTab.Inbox ? Visibility.Visible : Visibility.Collapsed;
        MediaView.Visibility = tab == SourcesImportSubTab.MediaImport ? Visibility.Visible : Visibility.Collapsed;
        PhoneView.Visibility = tab == SourcesImportSubTab.PhoneTransfer ? Visibility.Visible : Visibility.Collapsed;
        WeChatView.Visibility = tab == SourcesImportSubTab.WeChatSource ? Visibility.Visible : Visibility.Collapsed;

        if (model != null)
        {
            if (tab == SourcesImportSubTab.Inbox && onOpenMeeting != null)
                InboxView.Bind(model, onOpenMeeting);
            else if (tab == SourcesImportSubTab.MediaImport && onOpenMeeting != null)
            {
                MediaView.Bind(model, onOpenMeeting, _ => SelectTab(SourcesImportSubTab.Inbox));
                if (!string.IsNullOrWhiteSpace(initialMediaFile)) MediaView.TryStartFile(initialMediaFile);
            }
            else if (tab == SourcesImportSubTab.PhoneTransfer)
                PhoneView.Bind(model.Inbox?.Phone);
            else if (tab == SourcesImportSubTab.WeChatSource && preference != null && cache != null && onOpenEvidence != null)
                WeChatView.Bind(model, preference, cache, onOpenEvidence, hasMsgs =>
                {
                    ViewModel.WeChatPreviewVisible = hasMsgs;
                    onPrivacyChanged?.Invoke();
                });
        }
        onPrivacyChanged?.Invoke();
    }
}

namespace Flora.App.ViewModels;

public enum SourcesImportSubTab
{
    Inbox = 0,
    MediaImport = 1,
    PhoneTransfer = 2,
    WeChatSource = 3,
}

/// ViewModel for SourcesImportWorkspace (Inbox + MediaImport + Phone + WeChat folder link).
public sealed class SourcesImportViewModel : WorkspaceViewModelBase
{
    private SourcesImportSubTab activeTab = SourcesImportSubTab.Inbox;
    private bool weChatPreviewVisible;

    public SourcesImportSubTab ActiveTab
    {
        get => activeTab;
        set
        {
            if (Set(ref activeTab, value))
                Raise(nameof(IsPrivacySensitive));
        }
    }

    public bool WeChatPreviewVisible
    {
        get => weChatPreviewVisible;
        set
        {
            if (Set(ref weChatPreviewVisible, value))
                Raise(nameof(IsPrivacySensitive));
        }
    }

    public bool IsPrivacySensitive =>
        activeTab == SourcesImportSubTab.WeChatSource || weChatPreviewVisible;
}

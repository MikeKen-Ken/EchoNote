namespace Flora.App.ViewModels;

/// Unified 6-category Settings IA matching macOS & Android.
public enum SettingsCategory
{
    SpeechAndGlossary = 0,     // 语音与词库
    SubtitlesAndTranslation = 1, // 字幕与翻译（含同声传译）
    MeetingsAndNotes = 2,      // 会议与纪要
    SpeakersAndVoiceprints = 3,// 发言人与声纹
    IntegrationsAndSync = 4,   // 集成与云同步（AI 服务 + 云同步 + 手机配对 + MCP 授权）
    General = 5,               // 通用
}

/// ViewModel for SettingsWorkspace / SettingsWindow.
public sealed class SettingsViewModel : WorkspaceViewModelBase
{
    private SettingsCategory activeCategory = SettingsCategory.SpeechAndGlossary;
    private string searchQuery = "";
    private bool aiCardDirty;
    private bool aiKeyDirty;
    private bool remoteAsrFormDirty;
    private bool syncFormDirty;
    private bool cloneKeyFormDirty;

    public SettingsCategory ActiveCategory
    {
        get => activeCategory;
        set => Set(ref activeCategory, value);
    }

    public string SearchQuery
    {
        get => searchQuery;
        set => Set(ref searchQuery, value);
    }

    public bool AiCardDirty
    {
        get => aiCardDirty;
        set { if (Set(ref aiCardDirty, value)) Raise(nameof(HasUnsavedChanges)); }
    }

    public bool AiKeyDirty
    {
        get => aiKeyDirty;
        set { if (Set(ref aiKeyDirty, value)) Raise(nameof(HasUnsavedChanges)); }
    }

    public bool RemoteAsrFormDirty
    {
        get => remoteAsrFormDirty;
        set { if (Set(ref remoteAsrFormDirty, value)) Raise(nameof(HasUnsavedChanges)); }
    }

    public bool SyncFormDirty
    {
        get => syncFormDirty;
        set { if (Set(ref syncFormDirty, value)) Raise(nameof(HasUnsavedChanges)); }
    }

    public bool CloneKeyFormDirty
    {
        get => cloneKeyFormDirty;
        set { if (Set(ref cloneKeyFormDirty, value)) Raise(nameof(HasUnsavedChanges)); }
    }

    public bool HasUnsavedChanges =>
        aiCardDirty || aiKeyDirty || remoteAsrFormDirty || syncFormDirty || cloneKeyFormDirty;
}

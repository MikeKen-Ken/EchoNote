using System.Text.Json.Serialization;

namespace Flora.Sync;

public sealed class SyncE2eeHeader
{
    public int Version { get; set; } = 1;
    public string Salt { get; set; } = "";
    public string Check { get; set; } = "";
}

public sealed class SyncManifest
{
    public int Version { get; set; } = 1;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public bool Encrypted { get; set; }
    public Dictionary<string, SyncSessionEntry> Sessions { get; set; } = new(StringComparer.Ordinal);
    public SyncBlobRef? Glossary { get; set; }
    public SyncBlobRef? Templates { get; set; }
    public SyncBlobRef? Organization { get; set; }
    public SyncBlobRef? Voices { get; set; }
}

public sealed class SyncSessionEntry
{
    public string Id { get; set; } = "";
    public string Path { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
    public string Sha256 { get; set; } = "";
    public bool Deleted { get; set; }
}

public sealed class SyncBlobRef
{
    public string Path { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
    public string Sha256 { get; set; } = "";
}

public sealed class SyncGlossaryPayload
{
    public List<GlossaryTerm> Terms { get; set; } = [];
    public Dictionary<string, List<string>> Scopes { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, DateTime> DeletedIds { get; set; } = new(StringComparer.Ordinal);
}

public sealed class SyncTemplatesPayload
{
    public List<NoteTemplate> Templates { get; set; } = [];
    public Dictionary<string, DateTime> DeletedIds { get; set; } = new(StringComparer.Ordinal);
}

public sealed class SyncOrganizationEntry
{
    public string? GroupId { get; set; }
    public bool Archived { get; set; }
}

public sealed class SyncOrganizationPayload
{
    public List<SessionGroup> Groups { get; set; } = [];
    public Dictionary<string, SyncOrganizationEntry> Sessions { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, DateTime> DeletedGroupIds { get; set; } = new(StringComparer.Ordinal);
}

public sealed class SyncLineMeta
{
    public bool ManualText { get; set; }
    public bool ManualSpeaker { get; set; }
    [JsonConverter(typeof(PreciseNullableIso8601Converter))]
    public DateTime? ManualTextAt { get; set; }
    [JsonConverter(typeof(PreciseNullableIso8601Converter))]
    public DateTime? ManualSpeakerAt { get; set; }
}

public sealed class SyncSessionPayload
{
    public int SyncVersion { get; set; } = 2;
    public Session Session { get; set; } = new();
    public Dictionary<string, SyncLineMeta>? LineMeta { get; set; }
    [JsonConverter(typeof(PreciseDateTimeDictionaryConverter))]
    public Dictionary<string, DateTime>? DeletedLines { get; set; }
}

public sealed class SyncVoicesPayload
{
    public List<VoiceProfile> Profiles { get; set; } = [];
    public Dictionary<string, DateTime> DeletedIds { get; set; } = new(StringComparer.Ordinal);
}

/// Local tracking file persisted at Paths.Roaming/sync-state.json so we can detect local edits and deletions
/// without modifying existing `session.json` files.
public sealed class LocalSyncState
{
    public string RemoteFingerprint { get; set; } = "";
    public string? LastManifestETag { get; set; }
    public DateTime? LastSyncAt { get; set; }
    public Dictionary<string, LocalSyncItem> KnownSessions { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, DateTime> DeletedSessions { get; set; } = new(StringComparer.Ordinal);

    public string? KnownGlossaryHash { get; set; }
    public HashSet<string> KnownGlossaryIds { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, DateTime> DeletedGlossaryIds { get; set; } = new(StringComparer.Ordinal);

    public string? KnownTemplatesHash { get; set; }
    public HashSet<string> KnownTemplateIds { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, DateTime> DeletedTemplateIds { get; set; } = new(StringComparer.Ordinal);

    public string? KnownOrgHash { get; set; }
    public HashSet<string> KnownGroupIds { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, DateTime> DeletedGroupIds { get; set; } = new(StringComparer.Ordinal);

    public string? KnownVoicesHash { get; set; }
    public HashSet<string> KnownVoiceIds { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, DateTime> DeletedVoiceIds { get; set; } = new(StringComparer.Ordinal);
}

public sealed class LocalSyncItem
{
    public string Sha256 { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
}

public enum SyncState
{
    Idle,
    Syncing,
    Succeeded,
    Failed,
}

public sealed record SyncSummary(
    int UploadedSessions,
    int DownloadedSessions,
    int DeletedSessions,
    bool UpdatedMetadata,
    bool SkippedNotModified)
{
    public bool AnyChanges => UploadedSessions > 0 || DownloadedSessions > 0 || DeletedSessions > 0 || UpdatedMetadata;
}

public sealed record SyncResult(
    bool Ok,
    SyncFailure Failure = SyncFailure.None,
    string? Detail = null,
    SyncSummary? Summary = null);

public sealed record SyncStatus(
    SyncState State,
    DateTime? LastSyncAt = null,
    SyncSummary? LastSummary = null,
    SyncFailure LastFailure = SyncFailure.None,
    string? LastDetail = null);

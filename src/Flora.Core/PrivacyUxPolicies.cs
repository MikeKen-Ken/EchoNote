namespace Flora;

/// Pure UI privacy and anti-mistouch policy helpers shared across platforms and regression tests.
public static class PrivacyUxPolicies
{
    public const double StopConfirmThresholdSeconds = 30.0;

    /// Returns true when stopping a meeting should prompt for confirmation (active listening > 30s).
    public static bool ShouldConfirmStop(bool isListening, double elapsedSeconds) =>
        isListening && elapsedSeconds > StopConfirmThresholdSeconds;

    /// macOS RecordsWindow Tier-2 privacy scope: hidden from screen sharing while listening
    /// or when sensitive panels/editors are visible; idle browsing remains shareable.
    public static bool IsMacRecordsPrivacySensitive(
        bool isListening,
        bool closeoutVisible,
        bool inlineEditOpen,
        bool askWindowOpen = false,
        bool speakersWindowOpen = false) =>
        isListening || closeoutVisible || inlineEditOpen || askWindowOpen || speakersWindowOpen;

    /// Windows ActionsTodosWorkspace privacy scope: all sub-tabs (Todos, Followup, Confirmed)
    /// expose private cross-meeting commitments and action items.
    public static bool IsWindowsTodosPrivacySensitive(
        bool isTodosTabActive,
        bool isFollowupTabActive,
        bool isConfirmedTabActive,
        bool followupPrivacyActive) =>
        isTodosTabActive || isFollowupTabActive || isConfirmedTabActive || followupPrivacyActive;

    /// Android overlay FLAG_SECURE helper.
    public static bool ShouldSecureOverlay(bool blockScreenCapture) => blockScreenCapture;

    /// Pure C# screen-capture exclusion inheritance for CardWindow / floating dialogs.
    public static bool ShouldInheritCaptureProtection(bool hideFromCaptures, bool ownerIsFloatingOrSensitive) =>
        hideFromCaptures && ownerIsFloatingOrSensitive;
}

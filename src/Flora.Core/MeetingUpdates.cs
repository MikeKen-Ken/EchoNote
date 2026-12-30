namespace Flora;

/// In-memory choices for one recording. Null inherits the device setting. Zero disables automatic notes or live focus. AfterMeeting skips live updates only.
public sealed record MeetingUpdates
{
    public static MeetingUpdates Defaults { get; } = new();
    public static IReadOnlyList<int> FocusIntervals { get; } = Array.AsReadOnly<int>([5, 10, 30, 60]);
    public static IReadOnlyList<int> NotesIntervals { get; } = Array.AsReadOnly<int>([15, 30, 45, 60, 120]);

    public const int AfterMeeting = -1;
    public int? NotesSeconds { get; private init; }
    public int? FocusSeconds { get; private init; }
    public string? ApprovedTarget { get; private init; }

    public bool AutomaticNotes(AppSettings settings) => NotesSeconds is int n ? n != 0 : settings.LiveNotes;
    public bool LiveNotes(AppSettings settings) => NotesSeconds is int n ? n > 0 : settings.LiveNotes;
    public bool LiveFocus(AppSettings settings) => FocusSeconds is int f ? f > 0 : settings.LiveFocus;
    public int NotesInterval(AppSettings settings) => NotesSeconds is > 0 ? NotesSeconds.Value : settings.NotesIntervalSeconds;
    public int FocusInterval(AppSettings settings) => FocusSeconds is > 0 ? FocusSeconds.Value : settings.FocusIntervalSeconds;

    public MeetingUpdates WithNotes(int? seconds) =>
        this with { NotesSeconds = seconds is 0 or AfterMeeting || (seconds.HasValue && NotesIntervals.Contains(seconds.Value)) ? seconds : null };

    public MeetingUpdates WithFocus(string? target, int seconds)
    {
        if (seconds == 0)
            return this with { ApprovedTarget = null, FocusSeconds = 0 };
        var enable = !string.IsNullOrEmpty(target) && FocusIntervals.Contains(seconds);
        return this with { ApprovedTarget = enable ? target : null, FocusSeconds = enable ? seconds : null };
    }

    public MeetingUpdates ForTarget(string? current) =>
        ApprovedTarget == current ? this : FocusSeconds == 0 ? this with { ApprovedTarget = null } : this with { ApprovedTarget = null, FocusSeconds = null };
}

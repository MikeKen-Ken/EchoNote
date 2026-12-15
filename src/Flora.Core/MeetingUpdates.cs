namespace Flora;

/// In-memory choices for one recording. Null inherits the device setting. Zero means notes after the meeting only.
public sealed record MeetingUpdates
{
    public static MeetingUpdates Defaults { get; } = new();
    public static IReadOnlyList<int> FocusIntervals { get; } = Array.AsReadOnly<int>([5, 10, 30, 60]);
    public static IReadOnlyList<int> NotesIntervals { get; } = Array.AsReadOnly<int>([15, 30, 45, 60, 120]);

    public int? NotesSeconds { get; private init; }
    public int? FocusSeconds { get; private init; }
    public string? ApprovedTarget { get; private init; }

    public bool LiveNotes(AppSettings settings) => NotesSeconds is int n ? n > 0 : settings.LiveNotes;
    public int NotesInterval(AppSettings settings) => NotesSeconds is > 0 ? NotesSeconds.Value : settings.NotesIntervalSeconds;
    public int FocusInterval(AppSettings settings) => FocusSeconds ?? settings.FocusIntervalSeconds;

    public MeetingUpdates WithNotes(int? seconds) =>
        this with { NotesSeconds = seconds == 0 || NotesIntervals.Contains(seconds ?? -1) ? seconds : null };

    public MeetingUpdates WithFocus(string? target, int seconds)
    {
        var enable = !string.IsNullOrEmpty(target) && FocusIntervals.Contains(seconds);
        return this with { ApprovedTarget = enable ? target : null, FocusSeconds = enable ? seconds : null };
    }

    public MeetingUpdates ForTarget(string? current) =>
        ApprovedTarget == current ? this : WithFocus(null, 0);
}

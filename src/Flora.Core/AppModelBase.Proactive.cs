namespace Flora;

public abstract partial class AppModelBase
{
    private readonly HashSet<string> approvedRecallVirtualNoteIds = new(StringComparer.Ordinal);
    private int preMeetingLoadVersion;
    private string? dismissedPostMeetingSessionId;
    private bool readyLaunchArmed;
    private string? armedPreMeetingGroupId;

    public PreMeetingRecall PreMeetingRecall { get; } = new();
    public ConsistencyRadar ConsistencyRadar { get; } = new();

    public string? SelectedPreMeetingGroupId { get; private set; }
    public IReadOnlyList<PreMeetingCandidate> PreMeetingCandidates { get; private set; } = [];
    public IReadOnlyList<PreMeetingCandidate> ConfirmedPreMeetingCandidates { get; private set; } = [];
    public PostMeetingCloseoutBundle? LatestPostMeetingBundle { get; private set; }

    public event Action? PreMeetingRecallChanged;
    public event Action? RadarChanged;
    public event Action<PostMeetingCloseoutBundle?>? PostMeetingBundleChanged;

    private void WireProactive()
    {
        ConsistencyRadar.AlertsChanged += () => Ui(() => RadarChanged?.Invoke());
        LineChanged += OnLineChangedProactive;
    }

    private bool CheckProactiveCoachContext(IReadOnlyList<ProjectNote> notes)
    {
        if (notes.Count == 0) return true;
        if (!ProjectContext.IsValid(notes)) return false;
        var groupId = notes[0].GroupId;
        if (!Store.Groups.Any(g => string.Equals(g.Id, groupId, StringComparison.Ordinal))) return false;

        var memoryNotes = new List<ProjectNote>(notes.Count);
        foreach (var n in notes)
        {
            if (approvedRecallVirtualNoteIds.Contains(n.Id)) continue;
            memoryNotes.Add(n);
        }
        return memoryNotes.Count == 0 || ProjectContext.IsCurrent(new ProjectMemory(ProfileDirectory), Store, memoryNotes);
    }

    public async Task<IReadOnlyList<PreMeetingCandidate>> LoadPreMeetingCandidatesAsync(
        string? groupId,
        string? seedQuery = null,
        CancellationToken ct = default)
    {
        var version = Interlocked.Increment(ref preMeetingLoadVersion);
        var normalizedGroup = string.IsNullOrWhiteSpace(groupId) ? null : groupId.Trim();

        // Fail-closed: changing group or reloading candidates clears unconfirmed background injection.
        SelectedPreMeetingGroupId = normalizedGroup;
        ConfirmedPreMeetingCandidates = [];
        approvedRecallVirtualNoteIds.Clear();
        SetPendingCoachBackground(null);

        if (normalizedGroup == null || !Store.Groups.Any(g => string.Equals(g.Id, normalizedGroup, StringComparison.Ordinal)))
        {
            PreMeetingCandidates = [];
            Ui(() => PreMeetingRecallChanged?.Invoke());
            return [];
        }

        var found = await PreMeetingRecall.RecallAsync(
            Store,
            TryOpenProjectMemory(),
            normalizedGroup,
            seedQuery,
            TryOpenResearchBook(),
            limit: 8,
            ct: ct).ConfigureAwait(false);

        if (version != Volatile.Read(ref preMeetingLoadVersion))
            return PreMeetingCandidates;

        PreMeetingCandidates = found;
        Ui(() => PreMeetingRecallChanged?.Invoke());
        return found;
    }

    public ProjectNote[] ConfirmPreMeetingCandidates(string? groupId, IEnumerable<string> checkedCandidateIds)
    {
        if (string.IsNullOrWhiteSpace(groupId) ||
            !string.Equals(groupId.Trim(), SelectedPreMeetingGroupId, StringComparison.Ordinal) ||
            !Store.Groups.Any(g => string.Equals(g.Id, groupId.Trim(), StringComparison.Ordinal)))
        {
            ConfirmedPreMeetingCandidates = [];
            approvedRecallVirtualNoteIds.Clear();
            SetPendingCoachBackground(null);
            Ui(() => PreMeetingRecallChanged?.Invoke());
            return [];
        }

        var normalizedGroup = groupId.Trim();
        var checkedSet = checkedCandidateIds?.Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.Ordinal)
            ?? new HashSet<string>(StringComparer.Ordinal);
        var selectedCandidates = PreMeetingCandidates
            .Where(c => string.Equals(c.GroupId, normalizedGroup, StringComparison.Ordinal) && checkedSet.Contains(c.Id))
            .Take(ProjectContext.Limit)
            .ToList();

        var approved = PreMeetingRecall.ConfirmSelection(normalizedGroup, selectedCandidates, checkedSet);
        approvedRecallVirtualNoteIds.Clear();
        foreach (var cand in selectedCandidates)
        {
            if (cand.Kind != RecallCandidateKind.Memory)
                approvedRecallVirtualNoteIds.Add(cand.ToApprovedProjectNote().Id);
        }

        ConfirmedPreMeetingCandidates = selectedCandidates;
        // Fail-closed: do NOT push into pendingCoachBackground until ReadyPanel explicitly starts the meeting.
        SetPendingCoachBackground(null);
        Ui(() => PreMeetingRecallChanged?.Invoke());
        return approved;
    }

    public void ArmPreMeetingLaunch(string? groupId, ProjectNote[]? approvedBackground)
    {
        armedPreMeetingGroupId = string.IsNullOrWhiteSpace(groupId) ? null : groupId.Trim();
        SetPendingCoachBackground(approvedBackground);
        readyLaunchArmed = true;
    }

    public void ClearPreMeetingRecall()
    {
        Interlocked.Increment(ref preMeetingLoadVersion);
        readyLaunchArmed = false;
        armedPreMeetingGroupId = null;
        SelectedPreMeetingGroupId = null;
        PreMeetingCandidates = [];
        ConfirmedPreMeetingCandidates = [];
        approvedRecallVirtualNoteIds.Clear();
        SetPendingCoachBackground(null);
        Ui(() => PreMeetingRecallChanged?.Invoke());
    }

    private void BeginProactiveForMeeting(string? resumeId)
    {
        ConsistencyRadar.Clear();
        dismissedPostMeetingSessionId = null;
        var isReadyLaunch = string.IsNullOrEmpty(resumeId) && readyLaunchArmed;
        readyLaunchArmed = false;

        if (isReadyLaunch)
        {
            var gid = armedPreMeetingGroupId;
            armedPreMeetingGroupId = null;
            var approved = pendingCoachBackground;
            SelectedPreMeetingGroupId = null;
            PreMeetingCandidates = [];
            ConfirmedPreMeetingCandidates = [];
            UpdateLiveRadarScope(gid, approved);
            return;
        }

        // Started via another entry point (MainWindow, Tray, Mac menu bar, Resume, or Meeting 2):
        // drop any abandoned ReadyPanel selections so stale Group A context can never leak.
        armedPreMeetingGroupId = null;
        SelectedPreMeetingGroupId = null;
        PreMeetingCandidates = [];
        ConfirmedPreMeetingCandidates = [];
        approvedRecallVirtualNoteIds.Clear();
        var resumeGroup = !string.IsNullOrEmpty(resumeId) ? Store.GroupOf(resumeId) : null;
        UpdateLiveRadarScope(resumeGroup, pendingCoachBackground);
    }

    private void EndProactiveForMeeting()
    {
        readyLaunchArmed = false;
        armedPreMeetingGroupId = null;
        SelectedPreMeetingGroupId = null;
        PreMeetingCandidates = [];
        ConfirmedPreMeetingCandidates = [];
        approvedRecallVirtualNoteIds.Clear();
        ConsistencyRadar.ConfigureScope(null, [], []);
    }

    public void UpdateLiveRadarScope(string? groupId, IReadOnlyList<ProjectNote>? approvedContext = null)
    {
        var gid = !string.IsNullOrWhiteSpace(groupId)
            ? groupId.Trim()
            : approvedContext?.FirstOrDefault()?.GroupId;

        if (string.IsNullOrWhiteSpace(gid) || !Store.Groups.Any(g => string.Equals(g.Id, gid, StringComparison.Ordinal)))
        {
            ConsistencyRadar.ConfigureScope(null, [], []);
            return;
        }

        var liveId = LiveSessionId;
        var authorizedSessions = new List<Session>();
        foreach (var s in Store.All)
        {
            if (s.EndedAt == null || string.Equals(s.Id, liveId, StringComparison.Ordinal)) continue;
            if (!string.Equals(Store.GroupOf(s.Id), gid, StringComparison.Ordinal)) continue;
            authorizedSessions.Add(Store.Snapshot(s.Id) ?? s);
        }

        ConsistencyRadar.ConfigureScope(gid, approvedContext, authorizedSessions, sessionGroupLookup: Store.GroupOf);
    }

    private void OnLineChangedProactive(string lineId)
    {
        if (!IsListening || LiveSessionId is not { } liveId) return;
        if (Store.Snapshot(liveId) is not { } snap) return;

        if (ConsistencyRadar.ActiveGroupId == null && Store.GroupOf(liveId) is { } gid)
            UpdateLiveRadarScope(gid, null);

        ConsistencyRadar.EvaluateSessionLines(snap);
    }

    private void OnMeetingEndedProactive(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        dismissedPostMeetingSessionId = null;
        LatestPostMeetingBundle = BuildPostMeetingBundle(sessionId);
        PostMeetingBundleChanged?.Invoke(LatestPostMeetingBundle);
    }

    private void OnNotesChangedProactive()
    {
        if (IsListening) return;
        var current = LatestPostMeetingBundle;
        if (current == null) return;
        if (string.Equals(dismissedPostMeetingSessionId, current.SessionId, StringComparison.Ordinal)) return;
        if (Notes.GeneratingId == current.SessionId) return;

        var refreshed = BuildPostMeetingBundle(current.SessionId);
        if (refreshed != null)
        {
            LatestPostMeetingBundle = refreshed;
            PostMeetingBundleChanged?.Invoke(refreshed);
        }
    }

    public PostMeetingCloseoutBundle? BuildPostMeetingBundle(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        var snap = Store.Snapshot(sessionId) ?? Store.Get(sessionId);
        if (snap == null || snap.EndedAt == null) return null;

        return PostMeetingBundle.Build(
            Store,
            snap,
            Glossary,
            TryOpenProjectMemory(),
            new MeetingAccess(ProfileDirectory),
            TryOpenResearchBook(),
            TryReadDismissedTerms());
    }

    public PostMeetingConfirmResult ConfirmPostMeetingBundle(
        PostMeetingCloseoutBundle bundle,
        PostMeetingConfirmSelection selection)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(selection);

        var result = PostMeetingBundle.Confirm(
            bundle,
            selection,
            Store,
            Glossary,
            new ProjectMemory(ProfileDirectory),
            new MeetingAccess(ProfileDirectory),
            new ResearchBook(ProfileDirectory));

        dismissedPostMeetingSessionId = bundle.SessionId;
        LatestPostMeetingBundle = null;
        Ui(() =>
        {
            PostMeetingBundleChanged?.Invoke(null);
            RaiseStateChanged();
        });
        return result;
    }

    public void DismissPostMeetingBundle(string? sessionId = null)
    {
        dismissedPostMeetingSessionId = sessionId ?? LatestPostMeetingBundle?.SessionId;
        LatestPostMeetingBundle = null;
        Ui(() => PostMeetingBundleChanged?.Invoke(null));
    }

    private ProjectMemory? TryOpenProjectMemory()
    {
        try { return new ProjectMemory(ProfileDirectory); }
        catch { return null; }
    }

    private ResearchBook? TryOpenResearchBook()
    {
        try { return new ResearchBook(ProfileDirectory); }
        catch { return null; }
    }

    private IReadOnlySet<string>? TryReadDismissedTerms()
    {
        try { return new GlossaryDismissed(Path.Combine(ProfileDirectory, "glossary-dismissed.json")).Names; }
        catch { return null; }
    }
}

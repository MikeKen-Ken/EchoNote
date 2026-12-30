using Flora.Localization;

namespace Flora;

public abstract partial class AppModelBase
{
    protected readonly LiveCoach coach;
    private readonly object coachTimerGate = new();
    private Timer? coachTimer;
    private bool coachTimerRunning;
    protected IReadOnlySet<string>? priorCoachLines;
    private bool endingCoach, coachRoomMic, checkAutoCoach;
    private string? coachContextGroup;
    private ProjectNote[]? pendingCoachBackground;

    public event Action? CoachChanged;
    public LiveCoach LiveCoach => coach;
    public CoachView CoachView => coach.View;
    public string? CoachTarget { get; protected set; }
    public bool CoachResumed => priorCoachLines is { Count: > 0 };

    protected virtual bool CoachRoomOnlyDefault => false;
    protected virtual int CoachTimerIntervalMs => 400;

    protected virtual bool CheckCoachContext(IReadOnlyList<ProjectNote> notes) =>
        CheckProactiveCoachContext(notes);

    public bool IsCurrentCoachContext(IReadOnlyList<ProjectNote> notes) => CheckCoachContext(notes);

    private void WireCoach()
    {
        coach.BriefReady += Store.RecordCoach;
        coach.Changed += OnCoachChangedCore;
        ProjectMemory.Changed += OnProjectMemoryChanged;
        StateChanged += () => Ui(SyncCoach);
        LineChanged += _ => ObserveCoach();
    }

    private void OnStoreChangedCoach()
    {
        if (coach.View.ContextCount <= 0) return;
        Ui(() =>
        {
            if (coachContextGroup != null && !Store.Groups.Any(g => g.Id == coachContextGroup))
                coach.Disable();
        });
    }

    private void OnProjectMemoryChanged() => Ui(coach.RecheckContext);

    private void OnCoachChangedCore()
    {
        if (coach.View.Enabled && coach.View.State != CoachState.Paused && !shuttingDown)
            StartCoachTimer();
        else
            StopCoachTimer();
        CoachChanged?.Invoke();
    }

    protected internal void StartCoachTimer()
    {
        lock (coachTimerGate)
        {
            if (shuttingDown || coachTimerRunning) return;
            coachTimerRunning = true;
            coachTimer ??= new Timer(_ => OnCoachTimerTick(), null, Timeout.Infinite, Timeout.Infinite);
            var interval = Math.Max(100, CoachTimerIntervalMs);
            coachTimer.Change(interval, interval);
        }
    }

    protected internal void StopCoachTimer()
    {
        lock (coachTimerGate)
        {
            coachTimerRunning = false;
            coachTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private void OnCoachTimerTick()
    {
        lock (coachTimerGate)
        {
            if (shuttingDown || !coachTimerRunning) return;
        }
        if (!CanInvokeUi) return;
        Ui(() => RunCoach(false));
    }

    private void DisposeCoachTimerOnShutdown()
    {
        Timer? timerToDispose;
        lock (coachTimerGate)
        {
            coachTimerRunning = false;
            timerToDispose = coachTimer;
            coachTimer = null;
        }
        timerToDispose?.Dispose();
    }

    public void SetPendingCoachBackground(ProjectNote[]? background)
    {
        pendingCoachBackground = background is { Length: > 0 }
            ? background.Take(ProjectContext.Limit).ToArray()
            : null;
    }

    protected internal void BeginCoach(string? resumeId, bool allowAutoCoach = true)
    {
        coach.Disable();
        endingCoach = false;
        checkAutoCoach = allowAutoCoach;
        priorCoachLines = string.IsNullOrEmpty(resumeId) ? null : Store.LinesOf(resumeId).Select(l => l.Id).ToHashSet();
        BeginProactiveForMeeting(resumeId);
    }

    protected internal void EndCoach()
    {
        endingCoach = true;
        checkAutoCoach = false;
        pendingCoachBackground = null;
        priorCoachLines = null;
        CoachTarget = null;
        StopCoachTimer();
        EndProactiveForMeeting();
        coach.Context(null, false, null, "", false);
    }

    protected virtual void OnCoachSessionCleared() { }

    public void SyncCoach()
    {
        if (endingCoach || LiveSessionId is not { } id)
        {
            if (LiveSessionId == null)
            {
                priorCoachLines = null;
                OnCoachSessionCleared();
            }
            CoachTarget = null;
            coach.Context(null, false, null, "", false);
            return;
        }
        var provider = Ai.Current;
        var host = Uri.TryCreate(provider?.BaseUrl, UriKind.Absolute, out var uri) ? uri.Host : "";
        var display = provider == null ? "" : $"{host} · {provider.Model}";
        CoachTarget = Ai.HasKey ? AiClient.TargetId(provider) : null;
        coach.Context(id, IsPaused, CoachTarget, display, Ai.State == AiClient.KeyState.Invalid);
        if (checkAutoCoach)
        {
            checkAutoCoach = false;
            var bg = pendingCoachBackground;
            pendingCoachBackground = null;
            bool auto = Settings.LiveFocus || (Settings.AutoCoachCumulative && Settings.AutoCoachTarget == CoachTarget);
            if (CoachTarget != null && auto && coach.View.State == CoachState.Off)
            {
                coachRoomMic = Settings.AutoCoachTarget == CoachTarget && Settings.AutoCoachRoom;
                coachContextGroup = bg?.FirstOrDefault()?.GroupId;
                coach.Enable(bg);
                UpdateLiveRadarScope(coachContextGroup ?? Store.GroupOf(id), bg);
            }
        }
        ObserveCoach();
    }

    public void ObserveCoach()
    {
        if (coach.View.Enabled && !endingCoach && !IsPaused && LiveSessionId is { } id)
            coach.Observe(Store.CoachTail(id, priorCoachLines, coachRoomMic || CoachRoomOnlyDefault));
    }

    public void EnableCoach(bool room = false, ProjectNote[]? background = null, bool remember = false)
    {
        var approved = CoachTarget;
        SyncCoach();
        if (approved == null || CoachTarget != approved || coach.View.State != CoachState.Off) return;
        coachRoomMic = room;
        coachContextGroup = background?.FirstOrDefault()?.GroupId;
        coach.Enable(background);
        UpdateLiveRadarScope(coachContextGroup ?? (LiveSessionId is { } sid ? Store.GroupOf(sid) : null), background);
        if (remember && coach.View.Enabled) SaveAutoCoach(approved, room);
        ObserveCoach();
    }

    public bool SaveAutoCoach(string? target, bool room)
    {
        var previous = (Settings.AutoCoachTarget, Settings.AutoCoachRoom, Settings.AutoCoachCumulative);
        Settings.AutoCoachTarget = target;
        Settings.AutoCoachCumulative = target != null;
        Settings.AutoCoachRoom = room;
        if (TrySaveSettingsNowCore()) return true;
        (Settings.AutoCoachTarget, Settings.AutoCoachRoom, Settings.AutoCoachCumulative) = previous;
        Say(L.T("无法保存设置，请检查磁盘空间和权限。"));
        return false;
    }

    public virtual void DisableCoach()
    {
        coach.Disable();
        if (Settings.AutoCoachTarget != null) SaveAutoCoach(null, false);
    }

    public void AskCoach() => RunCoach(true);

    public virtual void RefreshFocus() => RunCoach(true, prioritizeReply: false);

    protected void RunCoach(bool manual, bool prioritizeReply = true)
    {
        if (!IsListening || IsPaused || endingCoach || CoachTarget != AiClient.TargetId(Ai.Current))
        {
            SyncCoach();
            return;
        }
        if (manual) ObserveCoach();
        _ = coach.TickAsync(manual, prioritizeReply);
    }
}

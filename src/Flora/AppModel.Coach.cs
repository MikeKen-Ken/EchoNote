using System.Windows.Threading;

namespace Flora.App;

public sealed partial class AppModel
{
    private readonly LiveCoach coach;
    private readonly DispatcherTimer coachTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private IReadOnlySet<string>? priorLines;
    private string? shownTarget;
    private bool endingCoach, roomMic, checkAutoCoach;

    public event Action? CoachChanged;
    public CoachView CoachView => coach.View;
    internal bool CoachResumed => priorLines is { Count: > 0 };

    private void WireCoach()
    {
        coach.BriefReady += Store.RecordCoach;
        coach.Changed += () =>
        {
            coachTimer.IsEnabled = coach.View.Enabled && coach.View.State != CoachState.Paused;
            CoachChanged?.Invoke();
        };
        ProjectMemory.Changed += MemoryChanged;
        Store.Changed += () =>
        {
            if (coach.View.ContextCount > 0) Ui(() =>
            {
                if (contextGroup != null && !Store.Groups.Any(g => g.Id == contextGroup)) coach.Disable();
            });
        };
        coachTimer.Tick += (_, _) => RunCoach(false);
        StateChanged += () => Ui(RefreshCoach);
        LineChanged += _ => ObserveCoach();
    }

    private string? contextGroup;
    private ProjectNote[]? pendingCoachBackground;
    private void MemoryChanged() => Ui(coach.RecheckContext);

    internal void SetPendingCoachBackground(ProjectNote[]? background)
    {
        pendingCoachBackground = background is { Length: > 0 }
            ? background.Take(ProjectContext.Limit).ToArray()
            : null;
    }

    private void BeginCoach(string? resumeId)
    {
        coach.Disable();
        endingCoach = false;
        checkAutoCoach = string.IsNullOrEmpty(resumeId);
        priorLines = string.IsNullOrEmpty(resumeId) ? null : Store.LinesOf(resumeId).Select(l => l.Id).ToHashSet();
    }

    private void EndCoach()
    {
        endingCoach = true;
        checkAutoCoach = false;
        pendingCoachBackground = null;
        priorLines = null;
        shownTarget = null;
        coach.Context(null, false, null, "", false);
    }

    private void RefreshCoach()
    {
        if (endingCoach || LiveSessionId is not { } id)
        {
            coach.Context(null, false, null, "", false);
            return;
        }
        var provider = Ai.Current;
        var host = Uri.TryCreate(provider?.BaseUrl, UriKind.Absolute, out var uri) ? uri.Host : "";
        var display = provider == null ? "" : $"{host} · {provider.Model}";
        shownTarget = Ai.HasKey ? AiClient.TargetId(provider) : null;
        coach.Context(id, IsPaused, shownTarget, display, Ai.State == AiClient.KeyState.Invalid);
        if (checkAutoCoach)
        {
            checkAutoCoach = false;
            var bg = pendingCoachBackground;
            pendingCoachBackground = null;
            if (shownTarget != null && Settings.AutoCoachCumulative && Settings.AutoCoachTarget == shownTarget &&
                coach.View.State == CoachState.Off)
            {
                roomMic = Settings.AutoCoachRoom;
                contextGroup = bg?.FirstOrDefault()?.GroupId;
                coach.Enable(bg);
            }
        }
        ObserveCoach();
    }

    private void ObserveCoach()
    {
        if (coach.View.Enabled && !endingCoach && !IsPaused && LiveSessionId is { } id)
            coach.Observe(Store.CoachTail(id, priorLines, roomMic));
    }

    public void EnableCoach(bool room = false, ProjectNote[]? background = null, bool remember = false)
    {
        var approved = shownTarget;
        RefreshCoach();
        if (approved == null || shownTarget != approved || coach.View.State != CoachState.Off) return;
        roomMic = room;
        contextGroup = background?.FirstOrDefault()?.GroupId;
        coach.Enable(background);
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
        Say(Flora.Localization.L.T("无法保存设置，请检查磁盘空间和权限。"));
        return false;
    }

    public void DisableCoach()
    {
        coach.Disable();
        if (Settings.AutoCoachTarget != null) SaveAutoCoach(null, false);
    }
    public void AskCoach() => RunCoach(true);

    public void RefreshFocus() => RunCoach(true, prioritizeReply: false);

    private void RunCoach(bool manual, bool prioritizeReply = true)
    {
        if (!IsListening || IsPaused || endingCoach || shownTarget != AiClient.TargetId(Ai.Current))
        {
            RefreshCoach();
            return;
        }
        if (manual) ObserveCoach();
        _ = coach.TickAsync(manual, prioritizeReply);
    }
}

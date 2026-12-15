namespace Flora.App.Core;

// Owned by the meeting, not the fragment. Keep all coach calls and continuations on the main Looper.
public sealed partial class AndroidAppModel
{
    private readonly LiveCoach coach;
    private IReadOnlySet<string>? previousSpeech;
    private bool tickPosted;
    public event Action? CoachChanged;
    public CoachView Focus => coach.View;
    public string? FocusTarget { get; private set; }

    private void SyncCoach()
    {
        var id = LiveSessionId;
        if (id == null)
        {
            previousSpeech = null;
            if (Preparation.ApprovedTarget != null)
                Preparation = Preparation.ForTarget(Ai.Usable ? AiClient.TargetId(Ai.Current) : null);
        }
        var provider = Ai.Current;
        FocusTarget = id != null && Ai.HasKey ? AiClient.TargetId(provider) : null;
        var display = provider != null && Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out var uri)
            ? $"{uri.Host} · {provider.Model}" : "";
        coach.Context(id, IsPaused, FocusTarget, display, Ai.State == AiClient.KeyState.Invalid);
        ObserveCoach();
    }

    private void ObserveCoach()
    {
        if (Focus.Enabled && !IsPaused && LiveSessionId is { } id)
            coach.Observe(Store.CoachTail(id, previousSpeech, roomOnly: true));
    }

    public void EnableFocus(string session, string target)
    {
        SyncCoach();
        if (session != LiveSessionId || target != FocusTarget || Focus.State != CoachState.Off) return;
        coach.Enable();
        ObserveCoach();
    }

    public void DisableFocus() => coach.Disable();

    public void RefreshFocus()
    {
        SyncCoach();
        if (Focus.CanRefresh) _ = coach.TickAsync(manual: true, prioritizeReply: false);
    }

    private void OnCoachChanged()
    {
        ScheduleFocusTick();
        CoachChanged?.Invoke();
    }

    private void ScheduleFocusTick()
    {
        if (tickPosted || !Focus.Enabled || IsPaused || !IsListening) return;
        tickPosted = mainHandler.PostDelayed(TickFocus, 500);
    }

    private void TickFocus()
    {
        tickPosted = false;
        if (!Focus.Enabled) return;
        if (!IsListening || IsPaused || FocusTarget != AiClient.TargetId(Ai.Current) ||
            Ai.State == AiClient.KeyState.Invalid)
        {
            SyncCoach();
            return;
        }
        _ = coach.TickAsync();
        ScheduleFocusTick();
    }
}

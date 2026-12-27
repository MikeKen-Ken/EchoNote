namespace Flora.App.Core;

// Owned by the meeting, not the fragment. Keep all coach calls and continuations on the main Looper.
public sealed partial class AndroidAppModel
{
    public CoachView Focus => CoachView;
    public string? FocusTarget => CoachTarget;

    protected override bool CoachRoomOnlyDefault => true;
    protected override int CoachTimerIntervalMs => 500;

    protected override void OnCoachSessionCleared()
    {
        if (Preparation.ApprovedTarget != null)
            Preparation = Preparation.ForTarget(Ai.Usable ? AiClient.TargetId(Ai.Current) : null);
    }

    public void EnableFocus(string session, string target)
    {
        SyncCoach();
        if (session != LiveSessionId || target != FocusTarget || Focus.State != CoachState.Off) return;
        coach.Enable();
        ObserveCoach();
    }

    public void DisableFocus() => coach.Disable();

    public override void RefreshFocus()
    {
        SyncCoach();
        if (Focus.CanRefresh) _ = coach.TickAsync(manual: true, prioritizeReply: false);
    }
}

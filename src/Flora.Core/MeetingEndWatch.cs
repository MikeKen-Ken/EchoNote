namespace Flora;

/// Decides when a meeting is over, so one nobody ended doesn't run on for hours. Two signals: a
/// meeting app that was using the microphone lets go of it (hanging up), or nothing was recognised
/// for a while. While a meeting app is still in a call, silence doesn't count. Pure logic.
public sealed class MeetingEndWatch
{
    public enum Silence { Prompt, End, Off }

    public sealed record Config
    {
        public bool FollowApps { get; init; } = true;
        public Silence Silence { get; init; } = Silence.Prompt;
        public TimeSpan SilenceAfter { get; init; } = TimeSpan.FromMinutes(10);
        public TimeSpan Countdown { get; init; } = TimeSpan.FromSeconds(60);
        public TimeSpan AppGrace { get; init; } = TimeSpan.FromSeconds(30);
    }

    public abstract record Reason
    {
        public sealed record AppLeft(string Name) : Reason;
        public sealed record SilenceReason : Reason;
        public sealed record NobodySpoke : Reason;
    }

    public sealed record Pending(Reason Reason, DateTime Deadline);

    private readonly object gate = new();
    private Config settings;
    private Pending? waiting;
    private DateTime lastSpeech;
    private Dictionary<string, string> inCall = new();

    public Config Settings
    {
        get { lock (gate) return settings; }
        set { lock (gate) settings = value; }
    }

    public Pending? Waiting
    {
        get { lock (gate) return waiting; }
    }

    public DateTime LastSpeech
    {
        get { lock (gate) return lastSpeech; }
    }

    public IReadOnlyDictionary<string, string> InCall
    {
        get { lock (gate) return new Dictionary<string, string>(inCall); }
    }

    public MeetingEndWatch(Config config, DateTime start)
    {
        settings = config;
        lastSpeech = start;
    }

    public void Heard(DateTime now)
    {
        lock (gate)
        {
            lastSpeech = now;
            if (waiting?.Reason is Reason.SilenceReason) waiting = null;
        }
    }

    public void KeepGoing(DateTime now)
    {
        lock (gate)
        {
            waiting = null;
            lastSpeech = now;
            inCall = new();
        }
    }

    /// `calls`: meeting apps using a microphone now (id → name). `said`: the meeting has lines.
    public Reason? Tick(DateTime now, IReadOnlyDictionary<string, string> calls, bool said)
    {
        lock (gate) return TickLocked(now, calls, said);
    }

    internal (Reason? Reason, Pending? Before, Pending? After) TickWithTransition(
        DateTime now, IReadOnlyDictionary<string, string> calls, bool said, Config config)
    {
        lock (gate)
        {
            settings = config;
            var before = waiting;
            var reason = TickLocked(now, calls, said);
            return (reason, before, waiting);
        }
    }

    private Reason? TickLocked(DateTime now, IReadOnlyDictionary<string, string> calls, bool said)
    {
        var inACall = settings.FollowApps && calls.Count > 0;
        if (!said)
        {
            inCall = settings.FollowApps ? new(calls) : new();
            waiting = null;
            if (settings.Silence != Silence.Off && !inACall && now - lastSpeech >= settings.SilenceAfter)
                return new Reason.NobodySpoke();
            return null;
        }
        if (settings.FollowApps)
        {
            foreach (var (id, name) in calls) inCall[id] = name;
            var hungUp = inCall.Count > 0 && inCall.Keys.All(k => !calls.ContainsKey(k));
            if (waiting?.Reason is Reason.AppLeft && !hungUp) waiting = null; // rejoined
            if (hungUp && (waiting == null || waiting.Reason is Reason.SilenceReason))
            {
                var name = inCall.OrderBy(kv => kv.Key, StringComparer.Ordinal).First().Value;
                waiting = new Pending(new Reason.AppLeft(name), now + settings.AppGrace);
            }
        }
        else if (waiting?.Reason is Reason.AppLeft)
        {
            waiting = null;
        }
        if (waiting == null && settings.Silence != Silence.Off && !inACall && now - lastSpeech >= settings.SilenceAfter)
        {
            if (settings.Silence == Silence.End) return new Reason.SilenceReason();
            waiting = new Pending(new Reason.SilenceReason(), now + settings.Countdown);
        }
        if ((settings.Silence == Silence.Off || inACall) && waiting?.Reason is Reason.SilenceReason) waiting = null;
        if (waiting is { } p && now >= p.Deadline)
        {
            waiting = null;
            return p.Reason;
        }
        return null;
    }
}

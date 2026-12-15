namespace Flora;

/// Watches active meeting apps (via OS mic session detection) while Flora is idle and emits a
/// one-shot prompt suggestion after a sustained call (>= 5 s). Never starts recording on its own.
public sealed class MeetingStartWatch
{
    public const int DefaultDebounceSeconds = 5;
    private readonly TimeSpan debounce;
    private readonly Dictionary<string, DateTime> activeSince = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> handledInCall = new(StringComparer.OrdinalIgnoreCase);

    public MeetingStartWatch(int debounceSeconds = DefaultDebounceSeconds)
    {
        debounce = TimeSpan.FromSeconds(Math.Max(1, debounceSeconds));
    }

    /// Evaluates currently active meeting apps. Returns (AppId, AppName) once per call after debounce.
    public (string AppId, string AppName)? Tick(DateTime now, IReadOnlyDictionary<string, string> activeApps,
        bool isListening, bool enabled)
    {
        // Clear tracking for any app that has left the microphone so future calls can prompt cleanly.
        foreach (var id in activeSince.Keys.Where(k => !activeApps.ContainsKey(k)).ToList())
            activeSince.Remove(id);
        foreach (var id in handledInCall.Where(k => !activeApps.ContainsKey(k)).ToList())
            handledInCall.Remove(id);

        if (isListening)
        {
            // Mark every active meeting app as already covered by the current recording session.
            foreach (var id in activeApps.Keys)
                handledInCall.Add(id);
            activeSince.Clear();
            return null;
        }

        if (!enabled || activeApps.Count == 0)
        {
            activeSince.Clear();
            return null;
        }

        foreach (var (id, name) in activeApps)
        {
            if (handledInCall.Contains(id)) continue;
            if (!activeSince.TryGetValue(id, out var firstSeen))
            {
                activeSince[id] = now;
                continue;
            }
            if (now - firstSeen >= debounce)
            {
                handledInCall.Add(id);
                activeSince.Remove(id);
                return (id, name);
            }
        }
        return null;
    }

    /// Explicitly marks an app's current call as dismissed so it won't prompt again until the call ends.
    public void Dismiss(string appId)
    {
        if (!string.IsNullOrWhiteSpace(appId))
        {
            handledInCall.Add(appId);
            activeSince.Remove(appId);
        }
    }
}

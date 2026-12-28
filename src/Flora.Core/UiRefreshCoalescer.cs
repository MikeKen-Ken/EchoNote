namespace Flora;

/// Thread-safe coalescing scheduler for rapid UI refresh notifications (e.g., Store.Changed + LineChanged).
/// Coalesces multiple notifications inside a delay window into one callback where Full dominates LinesOnly.
public sealed class UiRefreshCoalescer
{
    private readonly object gate = new();
    private readonly int delayMs;
    private readonly Func<long> clockMs;
    private bool pending;
    private bool pendingFull;
    private bool hasConsumed;
    private long lastConsumeMs;

    public UiRefreshCoalescer(int delayMs = 180, Func<long>? clockMs = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(delayMs);
        this.delayMs = delayMs;
        this.clockMs = clockMs ?? (static () => Environment.TickCount64);
    }

    public int? Request(bool fullRefresh)
    {
        lock (gate)
        {
            pendingFull |= fullRefresh;
            if (pending) return null;
            pending = true;
            if (!hasConsumed || delayMs == 0) return delayMs;
            var elapsed = Math.Max(0, clockMs() - lastConsumeMs);
            return elapsed >= delayMs ? delayMs : (int)Math.Max(1, delayMs - elapsed);
        }
    }

    public bool TryConsume(out bool fullRefresh)
    {
        lock (gate)
        {
            if (!pending)
            {
                fullRefresh = false;
                return false;
            }
            pending = false;
            fullRefresh = pendingFull;
            pendingFull = false;
            hasConsumed = true;
            lastConsumeMs = clockMs();
            return true;
        }
    }

    public void Cancel()
    {
        lock (gate)
        {
            pending = false;
            pendingFull = false;
        }
    }
}

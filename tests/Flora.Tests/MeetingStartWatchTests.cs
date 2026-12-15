using Xunit;

namespace Flora.Tests;

public sealed class MeetingStartWatchTests
{
    [Fact]
    public void Tick_PromptsOnceAfterDebounce_NeverRepeatsInSameCall_AndRearmsForNextCall()
    {
        var watch = new MeetingStartWatch(debounceSeconds: 5);
        var t0 = new DateTime(2026, 12, 2, 10, 0, 0);
        var zoom = new Dictionary<string, string> { ["zoom.exe"] = "Zoom" };
        var none = new Dictionary<string, string>();

        // Brief 2s activation should NOT prompt.
        Assert.Null(watch.Tick(t0, zoom, isListening: false, enabled: true));
        Assert.Null(watch.Tick(t0.AddSeconds(2), zoom, isListening: false, enabled: true));

        // Sustained >= 5s triggers exactly once.
        var hit = watch.Tick(t0.AddSeconds(5), zoom, isListening: false, enabled: true);
        Assert.NotNull(hit);
        Assert.Equal("Zoom", hit!.Value.AppName);

        // Subsequent ticks in same call do not re-trigger.
        Assert.Null(watch.Tick(t0.AddSeconds(10), zoom, isListening: false, enabled: true));

        // Once call ends and a new call starts later, it re-arms cleanly.
        Assert.Null(watch.Tick(t0.AddSeconds(15), none, isListening: false, enabled: true));
        Assert.Null(watch.Tick(t0.AddSeconds(20), zoom, isListening: false, enabled: true));
        var hit2 = watch.Tick(t0.AddSeconds(26), zoom, isListening: false, enabled: true);
        Assert.NotNull(hit2);
    }

    [Fact]
    public void Tick_DoesNotPromptWhileListeningOrRightAfterStoppingSameCall()
    {
        var watch = new MeetingStartWatch(debounceSeconds: 5);
        var t0 = new DateTime(2026, 12, 2, 11, 0, 0);
        var teams = new Dictionary<string, string> { ["teams.exe"] = "Teams" };

        // Already recording during Teams call.
        Assert.Null(watch.Tick(t0, teams, isListening: true, enabled: true));
        // User stops recording while Teams is still open -> must not nag to start again!
        Assert.Null(watch.Tick(t0.AddSeconds(10), teams, isListening: false, enabled: true));
    }
}

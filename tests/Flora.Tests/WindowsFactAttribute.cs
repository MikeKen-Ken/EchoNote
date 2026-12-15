namespace Flora.Tests;

/// A fact that needs Windows itself, such as a FileShare lock that makes a write fail: on macOS and
/// Linux file locks are advisory and the write goes through, so the test would prove nothing there.
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Needs Windows' mandatory file locks";
    }
}

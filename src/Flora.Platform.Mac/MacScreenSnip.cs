using System.Diagnostics;

namespace Flora;

/// 截取画面 on the Mac: macOS's own region picker (screencapture -i: drag a region, space for a
/// window, Esc to cancel), saved as PNG. Needs Screen Recording, else only the wallpaper and our own
/// windows show.
public static class MacScreenSnip
{
    public const string SettingsLink = "x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture";

    public static bool Allowed
    {
        get
        {
            try { return MacNative.hy_screen_capture_allowed() == 1; }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return true; }
        }
    }

    /// Asks once (the system prompt); true when already allowed.
    public static bool Request()
    {
        try { return MacNative.hy_screen_capture_request() == 1; }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return true; }
    }

    /// The region the user picks, as PNG; null when cancelled.
    public static async Task<byte[]?> Capture()
    {
        var file = Path.Combine(Path.GetTempPath(), $"flora-snip-{Guid.NewGuid():N}.png");
        try
        {
            var start = new ProcessStartInfo("/usr/sbin/screencapture") { UseShellExecute = false };
            foreach (var a in new[] { "-i", "-x", "-t", "png", file }) start.ArgumentList.Add(a);
            using var p = Process.Start(start)!;
            await p.WaitForExitAsync();
            return File.Exists(file) && new FileInfo(file).Length > 0 ? await File.ReadAllBytesAsync(file) : null;
        }
        catch (Exception e)
        {
            Log.Debug($"snip: failed ({e.GetType().Name})");
            return null;
        }
        finally
        {
            try { File.Delete(file); } catch { }
        }
    }
}

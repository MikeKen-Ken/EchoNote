namespace Flora;

/// The AppKit calls Avalonia doesn't make: floating panels that never take focus from the meeting
/// app, windows kept out of screen sharing, and the app's place in the Dock. Each takes the window's
/// NSWindow handle (Avalonia's TryGetPlatformHandle()).
public static class MacWindows
{
    /// A panel that never activates the app: clicks on it leave the meeting app in front and the
    /// keyboard with it. False when it could not be made one (it then floats as a normal window).
    public static bool MakePanel(IntPtr nsWindow) => nsWindow != IntPtr.Zero && MacNative.hy_window_make_panel(nsWindow) == 1;

    /// Back to the window's own class, before it closes (see hy_window_unmake_panel).
    public static void UnmakePanel(IntPtr nsWindow)
    {
        if (nsWindow != IntPtr.Zero) MacNative.hy_window_unmake_panel(nsWindow);
    }

    /// Lets the panel take the keyboard while the user types in it (a text box), or gives it back.
    public static void AllowKey(IntPtr nsWindow, bool on)
    {
        if (nsWindow != IntPtr.Zero) MacNative.hy_window_allow_key(nsWindow, on ? 1 : 0);
    }

    /// Shown in, or kept out of, screenshots, recordings and screen sharing.
    public static void SetCapturable(IntPtr nsWindow, bool capturable)
    {
        if (nsWindow != IntPtr.Zero) MacNative.hy_window_set_capturable(nsWindow, capturable ? 1 : 0);
    }

    /// In front without activating the app.
    public static void ShowInactive(IntPtr nsWindow)
    {
        if (nsWindow != IntPtr.Zero) MacNative.hy_window_show_inactive(nsWindow);
    }

    /// Brings the app forward (a menu-bar app's new window would otherwise open behind the others).
    public static void ActivateApp() => MacNative.hy_app_activate();

    /// A Dock icon while records, settings or setup are open; the menu bar only otherwise.
    public static void SetDockIcon(bool on) => MacNative.hy_app_set_dock(on ? 1 : 0);

    /// The user's languages in order ("zh-Hans-CN", "en-US"), as Windows' GlobalizationPreferences gives them.
    public static IReadOnlyList<string> PreferredLanguages()
    {
        try
        {
            var all = MacNative.TakeString(MacNative.hy_preferred_languages());
            var list = (all ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (list.Length > 0) return list;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        return [System.Globalization.CultureInfo.CurrentUICulture.Name];
    }

    /// Opens a link, file or folder the way Finder would.
    public static void Open(string target) => RunOpen(target);

    /// The file selected in a Finder window (Windows' explorer /select).
    public static void Reveal(string path) => RunOpen("-R", path);

    /// Open or Reveal, and whether it worked (`open` fails when no app opens the file).
    public static async Task<bool> TryOpen(string path, bool reveal)
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("/usr/bin/open") { UseShellExecute = false, RedirectStandardError = true };
            if (reveal) start.ArgumentList.Add("-R");
            start.ArgumentList.Add(path);
            using var p = System.Diagnostics.Process.Start(start);
            if (p == null) return false;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await p.WaitForExitAsync(cts.Token);
            return p.ExitCode == 0;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or OperationCanceledException)
        {
            Log.Debug($"open: failed {e.GetType().Name}");
            return false;
        }
    }

    private static void RunOpen(params string[] args)
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
            foreach (var a in args) start.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(start);
        }
        catch (Exception e)
        {
            Log.Debug($"open: failed {e.GetType().Name}");
        }
    }
}

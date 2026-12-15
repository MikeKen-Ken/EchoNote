using System.Security;

namespace Flora;

/// 登录 Mac 后自动启动: a launch agent in ~/Library/LaunchAgents that opens the app through
/// LaunchServices (so its Info.plist environment applies) with --background, so it waits in the menu
/// bar without windows, as the Windows app waits in the tray. AssociatedBundleIdentifiers shows it
/// under the app's own name in System Settings › Login Items.
public static class MacLoginItem
{
    public const string BundleId = "app.echonote.desktop";
    public static string PlistPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Library", "LaunchAgents", BundleId + ".login.plist");

    public static bool Enabled => File.Exists(PlistPath);

    /// The .app this process runs from; null when run outside a bundle (dotnet run, tests).
    public static string? AppPath()
    {
        var dir = Path.GetDirectoryName(Environment.ProcessPath ?? "");
        while (!string.IsNullOrEmpty(dir))
        {
            if (dir.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) return dir;
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }

    /// Turns it on (for `app`) or off. False when it can't be on: no bundle, or the folder can't be written.
    public static bool Set(bool on, string? app = null)
    {
        try
        {
            if (!on)
            {
                if (File.Exists(PlistPath)) File.Delete(PlistPath);
                return true;
            }
            app ??= AppPath();
            if (app == null) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(PlistPath)!);
            File.WriteAllText(PlistPath, Plist(app));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"login item: {e.GetType().Name}");
            return false;
        }
    }

    /// When on, keeps it pointing at this copy of the app (it may have been moved).
    public static void Refresh()
    {
        if (!Enabled || AppPath() is not { } app) return;
        try { if (File.ReadAllText(PlistPath) != Plist(app)) Set(true, app); }
        catch (IOException) { }
    }

    internal static string Plist(string app) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>Label</key><string>{BundleId}.login</string>
          <key>AssociatedBundleIdentifiers</key><array><string>{BundleId}</string></array>
          <key>ProgramArguments</key>
          <array><string>/usr/bin/open</string><string>-g</string><string>-a</string><string>{SecurityElement.Escape(app)}</string><string>--args</string><string>--background</string></array>
          <key>RunAtLoad</key><true/>
          <key>LimitLoadToSessionType</key><string>Aqua</string>
        </dict>
        </plist>

        """;
}

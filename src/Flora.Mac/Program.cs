using Avalonia;
using Velopack;

namespace Flora.Mac;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // First thing: when an update runs us with its hook arguments, Velopack handles them and exits.
        VelopackApp.Build().Run();
        MacPlatform.EnsureRegistered();
        UseSystemLanguage();
        // --snapshot <folder>: every window rendered off screen to PNG (no desktop, no permissions).
        if (Array.IndexOf(args, "--snapshot") is var at and >= 0 && at + 1 < args.Length)
            return Snapshot.Run(args[at + 1], args);
        if (Array.IndexOf(args, "--export-iconset") is var ic and >= 0 && ic + 1 < args.Length)
            return Snapshot.ExportIconset(args[ic + 1]);
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
    }

    /// .NET on macOS takes its interface culture from the environment (often plain English when
    /// launched from Finder), not from System Settings › Language & Region: 跟随系统 means the latter.
    /// Only the interface culture: dates and numbers keep the region's format.
    private static void UseSystemLanguage()
    {
        try
        {
            var culture = System.Globalization.CultureInfo.GetCultureInfo(MacWindows.PreferredLanguages()[0]);
            System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = culture;
            System.Globalization.CultureInfo.CurrentUICulture = culture;
        }
        catch (System.Globalization.CultureNotFoundException) { }
    }

    /// Also what the XAML previewer uses.
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .With(new MacOSPlatformOptions { ShowInDock = false })
        .LogToTrace();
}

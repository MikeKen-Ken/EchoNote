using Velopack;

namespace Flora.App;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args is ["--meeting-mcp"] or ["--meeting-mcp", "--data", _])
        {
            var profile = args.Length == 3 ? System.IO.Path.GetFullPath(args[2]) : Paths.Roaming;
            new MeetingMcp(profile).Run(Console.OpenStandardInput(), Console.OpenStandardOutput());
            return;
        }
        // First thing: when Setup.exe or an update runs us with its hook arguments, Velopack handles
        // them (shortcuts, uninstall clean-up) and exits before any window or tray icon exists.
        VelopackApp.Build().Run();
        WindowsPlatform.EnsureRegistered();
        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}

using System.Runtime.CompilerServices;

namespace Flora;

/// Registers the macOS implementations into the Core's hooks when this assembly loads: where files
/// live, the Keychain for API keys, and which meeting apps are in a call.
public static class MacPlatform
{
    private static int registered;

    /// ~/Library/Application Support/Flora for what the Windows app keeps in %APPDATA%, and a Local
    /// folder inside it for models, recordings and the debug log. .NET maps both of the Windows
    /// folders to Application Support on a Mac; keeping Local apart means the two never collide.
    public static string Roaming => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "Flora");
    public static string Local => Path.Combine(Roaming, "Local");

#pragma warning disable CA2255 // Intentional platform auto-registration hook when Flora.Platform.Mac loads.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Register()
    {
        if (!OperatingSystem.IsMacOS()) return;
        if (Interlocked.Exchange(ref registered, 1) != 0) return;
        Apply();
    }

    /// Only what is still at the Core's defaults: a host that chose first (the CLI's FLORA_DATA,
    /// tests with their own key store) keeps its choice.
    internal static void Apply()
    {
        if (Paths.Roaming == DefaultOf(Environment.SpecialFolder.ApplicationData)) Paths.Roaming = Roaming;
        if (Paths.Local == DefaultOf(Environment.SpecialFolder.LocalApplicationData)) Paths.Local = Local;
        AIKey.Backend ??= new KeychainKeyStore();
        // Meetings end when the meeting app hangs up, and 开会检测 sees one start (Core Audio's
        // process list, as Windows reads its microphone bookkeeping).
        MeetingController.DefaultMeetingApps = MacMicUsers.InCall;
    }

    internal static string DefaultRoaming => DefaultOf(Environment.SpecialFolder.ApplicationData);
    internal static string DefaultLocal => DefaultOf(Environment.SpecialFolder.LocalApplicationData);

    /// Forces loading the macOS platform assembly and registering its providers at process startup.
    public static void EnsureRegistered() => Register();

    private static string DefaultOf(Environment.SpecialFolder folder) =>
        Path.Combine(Environment.GetFolderPath(folder), "Flora");
}

using System.Runtime.CompilerServices;

namespace Flora;

/// Registers Windows platform implementations (DPAPI key storage and active meeting app detection)
/// into <see cref="Flora"/> core hooks when loaded.
public static class WindowsPlatform
{
    private static int registered;

#pragma warning disable CA2255 // Intentional platform auto-registration hook when Flora.Platform.Windows loads.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Register()
    {
        if (Interlocked.Exchange(ref registered, 1) != 0) return;
        AIKey.Backend ??= new DpapiKeyStore();
        MeetingController.DefaultMeetingApps = MicUsers.InCall;
    }

    /// Forces loading the Windows platform assembly and registering its providers at process startup.
    public static void EnsureRegistered() => Register();
}

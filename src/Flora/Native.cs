using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace Flora.App;

/// The Windows calls WPF doesn't wrap: windows that never take focus, windows kept out of screen
/// captures, the global push-to-talk key, and launch at login.
internal static class Native
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WDA_NONE = 0x0;
    private const uint WDA_MONITOR = 0x1;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    /// Checks Windows personalization setting (`AppsUseLightTheme == 0` means dark mode).
    public static bool IsSystemDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int v) return v == 0;
        }
        catch { }
        return false;
    }

    /// Applies Windows 10/11 immersive dark title bar attribute when the window has a native handle.
    public static void SetDarkTitleBar(Window w, bool dark)
    {
        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) return;
            var value = dark ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref value, sizeof(int));
        }
        catch { }
    }

    /// A panel that never takes focus from the meeting app and stays off the taskbar and Alt-Tab.
    public static void MakeNonActivating(Window w)
    {
        var hwnd = new WindowInteropHelper(w).EnsureHandle();
        SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
    }

    // The records window remains a normal taskbar window. While in the live view, playback
    // controls should leave the external meeting focused. Text input still needs activation.
    public static void SetMeetingMode(Window window, bool live)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        var style = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, live ? style | WS_EX_NOACTIVATE : style & ~WS_EX_NOACTIVATE);
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    // Raise the existing window on an explicit request, without stealing focus or making it topmost.
    public static void PresentMeeting(Window window)
    {
        const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOACTIVATE = 0x10;
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero && window.IsVisible)
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE);
    }

    public static void InstallMeetingFocusHook(MainWindow window)
    {
        const int WM_MOUSEACTIVATE = 0x0021, MA_ACTIVATE = 1, MA_NOACTIVATE = 3;
        var hwnd = new WindowInteropHelper(window).Handle;
        HwndSource.FromHwnd(hwnd)?.AddHook((IntPtr _, int message, IntPtr w, IntPtr l, ref bool handled) =>
        {
            if (message != WM_MOUSEACTIVATE || !window.IsLiveVisible)
                return IntPtr.Zero;
            var panel = window.MeetingPanel;
            handled = true;
            return panel != null && panel.IsMouseOver && !panel.Editor.IsVisible && !panel.SpeakInputBox.IsMouseOver
                ? MA_NOACTIVATE : MA_ACTIVATE;
        });
    }

    /// Kept out of screen shares and recordings (Windows 10 2004+; older systems show it black).
    public static bool SetCapturable(Window w, bool capturable)
    {
        var hwnd = new WindowInteropHelper(w).EnsureHandle();
        if (capturable) return SetWindowDisplayAffinity(hwnd, WDA_NONE);
        return SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE) || SetWindowDisplayAffinity(hwnd, WDA_MONITOR);
    }

    // MARK: Push-to-talk key

    public const int VK_RCONTROL = 0xA3, VK_RMENU = 0xA5;

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);

    /// Watches one push-to-talk key system-wide without installing a global WH_KEYBOARD_LL hook
    /// (which Windows silently drops on UI stalls and antivirus tools often block on unsigned builds).
    /// Polls GetAsyncKeyState every 20 ms on a lightweight background thread.
    public sealed class KeyWatch : IDisposable
    {
        private readonly ManualResetEventSlim stop = new();
        private readonly Thread thread;
        private volatile int key;
        private volatile bool down;
        private int disposed;

        public int Key
        {
            get => key;
            set
            {
                if (key != value)
                {
                    key = value;
                    down = false;
                    Log.Debug($"key: watch vk=0x{value:X2}");
                }
            }
        }

        public event Action? Down;
        public event Action? Up;

        public KeyWatch(int key)
        {
            this.key = key;
            Log.Debug($"key: watch ready vk=0x{key:X2}");
            thread = new Thread(RunLoop) { IsBackground = true, Name = "Flora.KeyWatch" };
            thread.Start();
        }

        private void RunLoop()
        {
            while (!stop.Wait(20))
            {
                var vk = key;
                var pressed = (GetAsyncKeyState(vk) & 0x8000) != 0;
                if (pressed && !down)
                {
                    down = true;
                    Log.Debug($"key: down vk=0x{vk:X2}");
                    Down?.Invoke();
                }
                else if (!pressed && down)
                {
                    down = false;
                    Log.Debug($"key: up vk=0x{vk:X2}");
                    Up?.Invoke();
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            stop.Set();
            if (thread.IsAlive && Thread.CurrentThread != thread) thread.Join(500);
            stop.Dispose();
        }
    }

    // MARK: Launch at login

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "Flora";

    public static void SetLaunchAtLogin(bool on)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (key == null) return;
            if (on) key.SetValue(RunName, $"\"{Environment.ProcessPath}\" --background");
            else key.DeleteValue(RunName, false);
        }
        catch (Exception e)
        {
            Log.Debug($"login item: {e.GetType().Name} (0x{e.HResult:X8})");
        }
    }

    public static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception e) { Log.Debug($"open: {e.GetType().Name} (0x{e.HResult:X8})"); }
    }
}

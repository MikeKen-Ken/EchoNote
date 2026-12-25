using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Flora.Localization;
using Microsoft.Win32;

namespace Flora.App;

public partial class WeChatWindow
{
    private readonly WeChatTool tool = new(((App)Application.Current).SearchPreference.Profile);
    private DateTime lastOpen;

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);

    private async Task<bool> PickProgram()
    {
        const string name = WeChatTool.ProgramName;
        var open = new OpenFileDialog
        {
            Title = L.T("打开微信导出工具"), Filter = $"{name}|{name}", AddToRecent = false
        };
        if (!Pick(open)) return false;
        var path = open.FileName;
        await tool.BindAsync(path, lifetime.Token);
        return true;
    }

    private async void LaunchTool(object sender, RoutedEventArgs e)
    {
        if (closed || !Launch.IsEnabled || (DateTime.UtcNow - lastOpen).TotalSeconds < 5) return;
        Launch.IsEnabled = Change.IsEnabled = false;
        try
        {
            var start = await Task.Run(tool.LaunchInfo);
            if (closed) return;
            if (start == null)
            {
                if (!await PickProgram() || closed) return;
                start = await Task.Run(tool.LaunchInfo);
                if (closed) return;
                if (start == null) throw new IOException();
            }
            bool running = false;
            foreach (var proc in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(WeChatTool.ProgramName)))
            {
                using (proc)
                {
                    try
                    {
                        if (!string.Equals(proc.MainModule?.FileName, start.FileName, StringComparison.OrdinalIgnoreCase)) continue;
                        running = true;
                        var hwnd = proc.MainWindowHandle;
                        if (hwnd == IntPtr.Zero) continue;
                        if (IsIconic(hwnd)) ShowWindowAsync(hwnd, 9);
                        SetForegroundWindow(hwnd);
                        return;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                }
            }
            if (!running)
            {
                Process.Start(start)?.Dispose();
                lastOpen = DateTime.UtcNow;
            }
            else Dialog.Info(this, Title, L.T("程序已在运行，请查看系统托盘。"));
        }
        catch { if (!closed) Dialog.Warn(this, Title, L.T("无法打开程序，请重新选择。")); }
        finally { Launch.IsEnabled = Change.IsEnabled = true; }
    }

    private async void ChangeTool(object sender, RoutedEventArgs e)
    {
        if (closed || !Change.IsEnabled) return;
        Launch.IsEnabled = Change.IsEnabled = false;
        try
        {
            if (tool.Associated)
            {
                var answer = Dialog.Choose(this, Title, L.T("解除当前程序关联，或直接更换导出程序？"),
                    L.T("解除关联"), L.T("更换程序"), primaryDanger: true);
                if (answer == null || closed) return;
                if (answer == true)
                {
                    tool.Unbind();
                    lastOpen = default;
                    return;
                }
            }
            if (await PickProgram()) lastOpen = default;
        }
        catch { if (!closed) Dialog.Warn(this, Title, L.T("无法打开程序，请重新选择。")); }
        finally { Launch.IsEnabled = Change.IsEnabled = true; }
    }
}

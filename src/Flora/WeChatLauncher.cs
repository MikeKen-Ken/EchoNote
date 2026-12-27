using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Flora.Localization;
using Microsoft.Win32;

namespace Flora.App;

/// Launches or configures the companion WeChat export helper (used by WeChatSourcePanel).
internal sealed class WeChatToolHelper
{
    private readonly WeChatTool tool;
    private DateTime lastOpen;

    public WeChatToolHelper(string profileDir)
    {
        tool = new WeChatTool(profileDir);
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);

    private async Task<bool> PickProgramAsync(Window? owner)
    {
        const string name = WeChatTool.ProgramName;
        var open = new OpenFileDialog
        {
            Title = L.T("打开微信导出工具"),
            Filter = $"{name}|{name}",
            AddToRecent = false,
        };
        if (open.ShowDialog(owner) != true) return false;
        await tool.BindAsync(open.FileName, CancellationToken.None);
        return true;
    }

    public async Task LaunchAsync(Window? owner)
    {
        if ((DateTime.UtcNow - lastOpen).TotalSeconds < 5) return;
        try
        {
            var start = await Task.Run(tool.LaunchInfo);
            if (start == null)
            {
                if (!await PickProgramAsync(owner)) return;
                start = await Task.Run(tool.LaunchInfo);
                if (start == null) throw new IOException();
            }
            foreach (var proc in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(WeChatTool.ProgramName)))
            {
                using (proc)
                {
                    try
                    {
                        if (!string.Equals(proc.MainModule?.FileName, start.FileName, StringComparison.OrdinalIgnoreCase)) continue;
                        var hwnd = proc.MainWindowHandle;
                        if (hwnd != IntPtr.Zero)
                        {
                            if (IsIconic(hwnd)) ShowWindowAsync(hwnd, 9);
                            SetForegroundWindow(hwnd);
                            return;
                        }
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                }
            }
            Process.Start(start)?.Dispose();
            lastOpen = DateTime.UtcNow;
        }
        catch
        {
            Dialog.Warn(owner, L.T("微信来源"), L.T("无法打开程序，请重新选择。"));
        }
    }

    public async Task ChangeAsync(Window? owner)
    {
        try
        {
            if (tool.Associated)
            {
                var answer = Dialog.Choose(owner, L.T("微信来源"), L.T("解除当前程序关联，或直接更换导出程序？"),
                    L.T("解除关联"), L.T("更换程序"), primaryDanger: true);
                if (answer == null) return;
                if (answer == true)
                {
                    tool.Unbind();
                    lastOpen = default;
                    return;
                }
            }
            if (await PickProgramAsync(owner)) lastOpen = default;
        }
        catch
        {
            Dialog.Warn(owner, L.T("微信来源"), L.T("无法打开程序，请重新选择。"));
        }
    }
}

namespace Flora;

/// Which meeting apps are using a microphone right now, from Core Audio's process list (the Mac's
/// MicUsers): a call ending looks like the app letting go of the mic. Only known meeting apps count,
/// matched by bundle ID prefix so their helper processes count too.
public static class MacMicUsers
{
    /// Bundle ID prefix (lower case) → the name shown to the user.
    public static readonly Dictionary<string, string> MeetingApps = new()
    {
        ["us.zoom."] = "Zoom",
        ["com.microsoft.teams"] = "Teams",
        ["com.tencent.meeting"] = "腾讯会议",
        ["com.bytedance.macos.feishu"] = "飞书",
        ["com.electron.feishu"] = "飞书",
        ["com.electron.lark"] = "Lark",
        ["com.larksuite."] = "Lark",
        ["com.alibaba.dingtalkmac"] = "钉钉",
        ["com.cisco.webex"] = "Webex",
        ["com.webex."] = "Webex",
        ["com.tinyspeck.slackmacgap"] = "Slack",
        ["com.hnc.discord"] = "Discord",
        ["com.skype."] = "Skype",
        ["com.tencent.xinwechat"] = "微信",
    };

    /// The meeting app a bundle ID belongs to (its table prefix and name), if any.
    public static (string Id, string Name)? Match(string bundleId)
    {
        var id = bundleId.ToLowerInvariant();
        foreach (var (prefix, name) in MeetingApps)
            if (id.StartsWith(prefix, StringComparison.Ordinal)) return (prefix.TrimEnd('.'), name);
        return null;
    }

    /// Meeting apps using a microphone now (id → name).
    public static Dictionary<string, string> InCall()
    {
        var result = new Dictionary<string, string>();
        try
        {
            if (MacNative.TakeString(MacNative.hy_mic_users()) is not { } users) return result;
            foreach (var bundle in users.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                if (Match(bundle) is { } app) result[app.Id] = app.Name;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            Log.Debug($"mic users: {e.GetType().Name}");
        }
        return result;
    }
}

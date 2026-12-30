using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Flora.Localization;
using Flora.Speech;

namespace Flora.Mac;

/// General settings category: UI language, theme, startup, keyboard shortcuts, local data & updates.
public sealed partial class SettingsWindow
{
    private TextBlock? modelState;
    private TextBlock? versionText, updateText;
    private Button? updateBtn;

    private Control BuildGeneral()
    {
        var s = model.Settings;
        var language = Panel(
            Row(L.T("界面语言"), Combo([("auto", L.T("跟随系统")), ("zh-CN", "简体中文"), ("zh-TW", "繁體中文"), ("en", "English"), ("ja", "日本語"), ("ko", "한국어")],
                s.UiLanguage, tag =>
                {
                    s.UiLanguage = tag;
                    s.Save();
                    Dispatcher.UIThread.Post(() => L.SetLanguage(tag));
                }, 210), 0),
            Helper(L.T("切换后立即生效。字幕和纪要语言可分别设置。")),
            Row(L.T("外观主题"), Combo([("System", L.T("跟随系统")), ("Light", L.T("浅色")), ("Dark", L.T("深色"))],
                s.Theme.ToString(), tag =>
                {
                    if (Enum.TryParse<ThemeMode>(tag, out var mode))
                    {
                        s.Theme = mode;
                        s.Save();
                        Dispatcher.UIThread.Post(() => Palette.Apply(mode));
                    }
                }, 210), 8),
            Helper(L.T("切换后立即生效，作用于主窗口、实时面板与悬浮字幕。")));

        var inBundle = MacLoginItem.AppPath() != null;
        var login = Switch(L.T("登录 Mac 后自动启动"), MacLoginItem.Enabled, on =>
        {
            s.LaunchAtLogin = MacLoginItem.Set(on) && on;
            Save();
        });
        login.IsEnabled = inBundle;
        var startup = Panel(Overline(L.T("启动")), login,
            Helper(inBundle ? L.T("登录后在菜单栏待命，不打开窗口。") : L.T("当前不是安装版（开发版），不能开机自启。")));

        modelState = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap };
        RenderModelState();
        var data = Panel(Overline(L.T("本机模型与数据")), modelState,
            new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 10, 0, 0),
                Children = { Btn(L.T("打开数据文件夹"), null, () => MacWindows.Open(Paths.Roaming)), Btn(L.T("查看运行日志"), "ghost", () => MacWindows.Open(Paths.DebugLog)) },
            });

        var github = Btn(L.T("GitHub 项目仓库 ↗"), "ghost", () => MacWindows.Open(ReleaseCheck.RepoUrl));
        github.HorizontalAlignment = HorizontalAlignment.Left;
        github.Margin = new Thickness(-6, 4, 0, 0);
        versionText = new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        updateText = Helper();
        updateBtn = new Button();
        updateBtn.Click += (_, _) => _ = CheckUpdatesAsync();
        DockPanel.SetDock(updateBtn, Dock.Right);
        RenderUpdates();

        var shortcuts = Panel(Overline(MacL10n.T("快捷键一览")),
            Helper(MacL10n.T("搜索：⌘F · 侧边栏/参谋：⌘B · 字号：⌘+/⌘-/⌘0 · 命令面板：⌘K · 复制 MD：⌘⇧C · 播放/暂停：Space · 快进/退：←/→")));
        var about = Panel(Overline(L.T("版本与更新")), new DockPanel { Children = { updateBtn, versionText } }, updateText, github);
        return Pages(language, startup, shortcuts, data, about,
            new TextBlock { Classes = { "helper" }, Margin = new Thickness(2, 0, 0, 0), Text = L.T("语音识别与发言人区分都在本机完成。开源组件与许可见安装目录里的 THIRD_PARTY_NOTICES.md。") });
    }

    private async Task CheckUpdatesAsync()
    {
        if (updateBtn == null) return;
        updateBtn.IsEnabled = false;
        var found = App.Updates.AvailableVersion != null || await App.Updates.Check();
        updateBtn.IsEnabled = true;
        if (found) UpdateWindow.ShowFor(model, App.Updates);
    }

    private void RenderUpdates()
    {
        if (versionText == null || updateText == null || updateBtn == null) return;
        var u = App.Updates;
        versionText.Text = $"{Brand.Name} {u.Version}";
        var found = u.AvailableVersion;
        updateBtn.Content = found != null ? L.F("查看新版本 {0}", found) : L.T("检查更新");
        updateBtn.Classes.Set("primary", found != null);
        updateText.Text = u.Status.Length > 0 ? u.Status
            : u.Installed ? L.T("每 6 小时自动检查一次新版本，发现后会问你要不要更新。") : L.T("个人版未启用在线更新");
    }

    private void OnUpdates() => Dispatcher.UIThread.Post(RenderUpdates);

    private Control BuildLiveMeetingSwitches(AppSettings s) => new StackPanel
    {
        Children =
        {
            Switch(L.T("开会时默认开启实时重点"), s.LiveFocus, on => { s.LiveFocus = on; Save(); }, 10),
            Helper(L.T("打开时，开始会议后自动开启实时重点、建议回答与追问提示。关掉可在会前或会议中按需手动开启。")),
            Switch(L.T("开会时实时整理纪要"), s.LiveNotes, on => { s.LiveNotes = on; Save(); }, 10),
            Helper(L.T("打开时，开会期间大约每 45 秒请 AI 更新一次纪要。关掉可以省下大部分 token：会议结束后整理一次，也可以随时点「生成纪要」。")),
        },
    };

    private void RenderModelState()
    {
        if (modelState == null) return;
        var s = model.Settings;
        modelState.Text = s.UseRemoteAsr ? L.F("当前模型：远程 · {0}", L.T(RemoteAsrPresets.Find(s.RemoteAsr.Provider).NameKey))
            : model.ModelsReady ? L.F("当前模型：{0}", L.T(AsrModels.InfoOf(model.ActiveAsrModel).NameKey))
            : L.T("识别模型未下载，首次收听前会自动下载");
    }
}

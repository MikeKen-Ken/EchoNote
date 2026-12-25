using Flora.Localization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using H.NotifyIcon;

namespace Flora.App;

/// Lives in the notification area (tray). Left click starts or stops listening; the menu has the
/// rest. One instance per user.
public partial class App : Application
{
    public static AppModel Model { get; private set; } = null!;
    public static Updates Updates { get; } = new();
    internal WeChatPreference SearchPreference { get; private set; } = null!;
    internal WeChatSharedCache WeChatCache { get; private set; } = null!;
    private TaskbarIcon? tray;
    private Mutex? single;
    private SubtitleWindow? subtitles;
    private LiveMeetingPanel? MeetingPanel => mainWindow?.MeetingPanel;
    private MainWindow? mainWindow;
    private SettingsWindow? settingsWindow;
    private SetupWindow? setupWindow;
    private MeetingPromptWindow? meetingPromptWindow;
    private readonly MeetingStartWatch meetingStartWatch = new();
    private Timer? meetingDetectTimer;
    private int meetingDetectBusy;
    private volatile bool quitting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (Array.IndexOf(e.Args, "--export-icon") is var at and >= 0 && at + 1 < e.Args.Length)
        {
            Icons.SaveIco(e.Args[at + 1]);
            Shutdown();
            return;
        }
        if (e.Args.Contains("--snapshot"))
        {
            // Snapshots work on a copy of the meetings: they must never touch the user's records,
            // and they can run beside the real app.
            var copy = Path.Combine(Path.GetTempPath(), "Flora-snapshot");
            if (Directory.Exists(copy)) Directory.Delete(copy, true);
            // --demo: made-up meetings (for the README's screenshots) instead of a copy of the real ones.
            if (e.Args.Contains("--demo")) Demo.Write(Path.Combine(copy, "Sessions"));
            else CopyFolder(Path.Combine(Paths.Roaming, "Sessions"), Path.Combine(copy, "Sessions"));
            Paths.Roaming = copy;
        }
        // --data <folder>: settings, meetings and the glossary in that folder (tests, demos), running
        // beside the real app; the models stay shared.
        var dataAt = Array.IndexOf(e.Args, "--data");
        var data = dataAt >= 0 && dataAt + 1 < e.Args.Length ? e.Args[dataAt + 1] : null;
        if (data != null)
        {
            Directory.CreateDirectory(data);
            Paths.Roaming = Path.GetFullPath(data);
        }
        // Even a snapshot with --data must never read or replace the user's linked folder.
        SearchPreference = new WeChatPreference(e.Args.Contains("--snapshot")
            ? Path.Combine(Path.GetTempPath(), "Flora-snapshot") : Paths.Roaming);
        WeChatCache = new WeChatSharedCache(SearchPreference, Dispatcher);
        single = new Mutex(true, e.Args.Contains("--snapshot") ? @"Local\Flora.snapshot"
            : data != null ? @"Local\Flora.data." + Paths.Roaming.ToLowerInvariant().Replace('\\', '_').Replace(':', '_') : @"Local\Flora.single", out var first);
        if (!first)
        {
            // Already running (the desktop shortcut double-clicked again): ask that one to show the
            // meeting records, and leave quietly.
            if (!e.Args.Contains("--background") && EventWaitHandle.TryOpenExisting(OpenSignal, out var signal))
            {
                AllowSetForegroundWindow(-1); // let the running copy bring its window to the front
                signal.Set();
                signal.Dispose();
            }
            Shutdown();
            return;
        }
        if (!e.Args.Contains("--snapshot") && data == null) ListenForOpen();
        DispatcherUnhandledException += (_, ex) =>
        {
            if (e.Args.Contains("--snapshot")) Environment.ExitCode = 1;
            Log.Debug($"app: unhandled {ex.Exception}");
            ex.Handled = true;
        };
        Model = new AppModel(preview: e.Args.Contains("--snapshot"), separateProfile: data != null);
        string? Arg(string name) => Array.IndexOf(e.Args, name) is var i and >= 0 && i + 1 < e.Args.Length ? e.Args[i + 1] : null;
        var themeArg = Arg("--theme") ?? Environment.GetEnvironmentVariable("FLORA_SNAPSHOT_THEME");
        Theme.Init(themeArg != null ? AppSettings.ParseTheme(themeArg) : Model.Settings.Theme);
        Model.StateChanged += UpdateTray;
        Model.DisplaySettingsChanged += ApplyOverlayOpacity;
        Model.Toast += ShowToast;
        Model.EndPending += OnEndPending;
        Model.Subtitle += s => subtitles?.Show(s);
        if (!e.Args.Contains("--snapshot")) CreateTray();
        Log.Debug("app: started");
        if (!e.Args.Contains("--snapshot")) UiWatch.Start(Dispatcher);

        var background = e.Args.Contains("--background");
        // Developer switches, for checking the app without clicking: --listen, --show main|settings|setup,
        // --feed <audio> (listen to a file instead of the PC, silently).
        var show = Arg("--show");
        Model.FeedFile = Arg("--feed");
        Model.FeedMicFile = Arg("--feed-mic");
        if (Arg("--ui-language") is { } language) L.SetLanguage(language);
        L.Changed += RefreshLanguage;
        if (Arg("--snapshot") is { } shots)
        {
            // --snapshot <folder>: render every window to PNG off screen, then quit.
            Dispatcher.BeginInvoke(async () =>
            {
                try { await Snapshot.Run(Model, shots, data == null && e.Args.Contains("--demo")); }
                catch (Exception ex) { Environment.ExitCode = 1; Log.Debug($"snapshot failed {ex}"); }
                Quit();
            });
            return;
        }
        if (show == "main") OpenMain();
        else if (show == "settings") OpenSettings();
        else if (show == "setup" || !Model.Settings.OnboardingDone || !Model.ModelsReady) OpenSetup();
        // Opened from the shortcut: show the meeting records. Started with Windows: stay in the tray.
        else if (!background) OpenMain();
        if (e.Args.Contains("--listen")) _ = ToggleListening();
        StartUpdateChecks();
        StartMeetingDetection();
    }

    private void StartMeetingDetection()
    {
        meetingDetectTimer = new Timer(_ =>
        {
            if (quitting || Interlocked.Exchange(ref meetingDetectBusy, 1) == 1) return;
            try
            {
                if (quitting || !Model.ModelsReady || !Model.Settings.OnboardingDone) return;
                var active = MeetingController.DefaultMeetingApps();
                var hit = meetingStartWatch.Tick(DateTime.UtcNow, active, Model.IsListening, Model.Settings.MeetingDetectPrompt);
                if (quitting || hit is not { } detected) return;
                Dispatcher.BeginInvoke(() => ShowMeetingPrompt(detected.AppId, detected.AppName));
            }
            catch (Exception ex)
            {
                Log.Debug($"detect: failed ({ex.GetType().Name})");
            }
            finally
            {
                Interlocked.Exchange(ref meetingDetectBusy, 0);
            }
        }, null, TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(3));
    }

    private void ShowMeetingPrompt(string appId, string appName)
    {
        if (quitting || Model.IsListening || meetingPromptWindow is { IsVisible: true }) return;
        meetingPromptWindow = new MeetingPromptWindow(
            appName,
            onStart: () => _ = ToggleListening(),
            onDismiss: () => meetingStartWatch.Dismiss(appId));
        meetingPromptWindow.Closed += (_, _) => meetingPromptWindow = null;
        meetingPromptWindow.Show();
    }

    private void RefreshLanguage()
    {
        UpdateTrayText();
        mainWindow?.Refresh();
        if (tray?.ContextMenu is { } menu) FillMenu(menu);
    }

    private const string OpenSignal = @"Local\Flora.open";

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    /// A second launch sets this signal instead of starting another copy.
    private void ListenForOpen()
    {
        var signal = new EventWaitHandle(false, EventResetMode.AutoReset, OpenSignal);
        var thread = new Thread(() =>
        {
            while (signal.WaitOne())
                Dispatcher.BeginInvoke(() =>
                {
                    if (!Model.Settings.OnboardingDone || !Model.ModelsReady) OpenSetup();
                    else OpenMain();
                });
        }) { IsBackground = true, Name = "open-signal" };
        thread.Start();
    }

    private System.Windows.Threading.DispatcherTimer? updateTimer;
    private string? toldAbout;

    /// Half a minute after start, then every six hours: check GitHub and ask before downloading.
    private void StartUpdateChecks()
    {
        if (!Updates.Installed) return;
        updateTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        updateTimer.Tick += async (_, _) =>
        {
            updateTimer.Interval = TimeSpan.FromHours(6);
            // Found a newer version: ask once per version per run (下次提醒 means "next time I start").
            if (await Updates.Check() && !Model.IsListening && Updates.AvailableVersion != toldAbout)
            {
                toldAbout = Updates.AvailableVersion;
                UpdateWindow.ShowFor(Model, Updates);
            }
        };
        updateTimer.Start();
    }

    /// Stops everything cleanly, then lets Velopack swap in the new version and start it.
    public void RestartToUpdate()
    {
        if (Updates.ReadyVersion == null) return;
        Model.Shutdown();
        tray?.Dispose();
        single?.ReleaseMutex();
        single = null;
        Updates.ApplyAndRestart();
    }

    private void CreateTray()
    {
        tray = new TaskbarIcon
        {
            Icon = Icons.Tray(false),
            ToolTipText = $"{Brand.Name} · {Brand.Tagline}",
            NoLeftClickDelay = true,
            MenuActivation = H.NotifyIcon.Core.PopupActivationMode.RightClick,
        };
        tray.TrayLeftMouseUp += async (_, _) => await TrayClick();
        var menu = new ContextMenu();
        FillMenu(menu);
        // The items depend on whether we are listening: refill them each time the menu opens.
        menu.Opened += (_, _) => FillMenu(menu);
        tray.ContextMenu = menu;
        tray.ForceCreate(false);
    }

    private void FillMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        MenuItem Item(string header, Action click, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            mi.Click += (_, _) => click();
            menu.Items.Add(mi);
            return mi;
        }
        var listening = Model.IsListening;
        Item(listening ? L.T("结束本场会议") : L.T("开始收听"), () => _ = ToggleListening());
        if (listening)
            Item(Model.IsPaused ? L.T("继续会议") : L.T("暂停会议"), () => Model.TogglePaused());
        Item(L.T("打开实时面板"), ShowLive, listening);
        var translate = Item(L.T("翻译字幕"), () => Model.SetTranslation(!Model.Settings.TranslationOn));
        translate.IsCheckable = false;
        translate.IsChecked = Model.Settings.TranslationOn;
        menu.Items.Add(new Separator());
        Item(L.T("对话记录"), OpenMain);
        Item(L.T("纪要模板"), () => OpenTemplates());
        Item(L.T("词库"), () => OpenGlossary());
        Item(L.T("设置"), OpenSettings);
        menu.Items.Add(new Separator());
        if (Updates.ReadyVersion is { } next) Item(L.F("重启并更新到 {0}", next), RestartToUpdate);
        else if (Updates.AvailableVersion is { } found) Item(L.F("发现新版本 {0}", found), () => UpdateWindow.ShowFor(Model, Updates));
        Item(L.F("退出{0}", Brand.Name), Quit);
    }

    private DateTime lastTrayClick = DateTime.MinValue;

    /// A click on the tray icon starts listening; while listening it only brings the panel back
    /// (after 收起 that is what people reach for). Ending a meeting takes 结束会议 or the menu, so a
    /// click never ends one by surprise, and a double click doesn't end one and start the next.
    private async Task TrayClick()
    {
        if (DateTime.Now - lastTrayClick < TimeSpan.FromSeconds(1)) return;
        lastTrayClick = DateTime.Now;
        if (Model.IsListening)
        {
            ShowLive();
            return;
        }
        if (Model.Settings.TrayClickStarts || !Model.ModelsReady) await ToggleListening();
        else ShowReady();
    }

    /// The live panel, waiting for 开始会议.
    public void ShowReady()
    {
        subtitles?.Hide();
        OpenMeeting(ready: true);
    }

    public async Task ToggleListening()
    {
        if (Model.IsListening)
        {
            // The notes window stays: it shows the full notes being written for the meeting.
            Model.StopListening();
            subtitles?.Hide();
            return;
        }
        await StartMeeting(null);
    }

    public Task ResumeMeeting(string sessionId) => StartMeeting(sessionId);

    private bool startingMeeting;

    private async Task StartMeeting(string? sessionId)
    {
        // The recognizer may still be loading when a second start or resume is clicked.
        if (startingMeeting || Model.IsListening) return;
        if (!Model.ModelsReady)
        {
            OpenSetup();
            return;
        }
        startingMeeting = true;
        try
        {
            if (await Model.StartListening(sessionId) && Model.IsListening) ShowLive();
        }
        finally { startingMeeting = false; }
    }

    // Starting and resuming always reuse the library. Only an explicit subtitle command opens an overlay.
    public void ShowLive()
    {
        subtitles?.Hide();
        OpenMeeting(ready: false);
    }

    private MainWindow Library()
    {
        if (mainWindow != null) return mainWindow;
        var window = mainWindow = new MainWindow(Model);
        window.Closed += (_, _) => mainWindow = null;
        return window;
    }

    private void OpenMeeting(bool ready)
    {
        var window = Library();
        if (!window.IsVisible)
        {
            var activate = window.ShowActivated;
            window.ShowActivated = false;
            try { window.Show(); }
            finally { window.ShowActivated = activate; }
        }
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.ShowMeetingPanel(ready);
        Native.PresentMeeting(window);
    }

    public void SetDisplay(DisplayMode mode)
    {
        if (!Model.IsListening) return;
        if (mode == DisplayMode.Notes) { ShowLive(); return; }
        subtitles ??= new SubtitleWindow(Model);
        if (subtitles.IsVisible) subtitles.Hide();
        else subtitles.ShowNoFocus();
    }

    public void SwitchDisplay()
    {
        Model.RefreshCaptureSetting();
        ApplyOverlayOpacity();
    }

    public void ApplyOverlayOpacity()
    {
        MeetingPanel?.ApplyOpacity();
        subtitles?.ApplyOpacity();
    }

    private bool wasListening;
    private void UpdateTray()
    {
        if (tray == null) return;
        var live = Model.IsListening;
        tray.Icon = Icons.Tray(live);
        UpdateTrayText();
        if (wasListening && !live)
        {
            subtitles?.Hide();
            MeetingPanel?.OnStopped();
            mainWindow?.RefreshCapture();
        }
        wasListening = live;
        mainWindow?.Refresh();
    }

    private void UpdateTrayText()
    {
        if (tray == null) return;
        tray.ToolTipText = Model.IsListening
            ? (Model.IsPaused ? L.F("{0} · 已暂停（单击打开面板，右键继续或结束）", Brand.Name) : L.F("{0} · 收听中（单击打开面板，右键结束会议）", Brand.Name))
            : Model.Settings.TrayClickStarts ? L.F("{0} · 单击开始收听", Brand.Name) : L.F("{0} · 单击打开面板", Brand.Name);
    }

    public void OpenMain()
    {
        var window = Library();
        window.ShowLibrary();
        Bring(window);
    }

    internal bool OpenEvidence(Evidence entry)
    {
        OpenMain();
        return mainWindow?.OpenLine(new ConversationLine(entry, "")) == true;
    }

    internal bool OpenSearchMeeting(string id, string term)
    {
        OpenMain();
        return mainWindow?.OpenSearchMeeting(id, term) == true;
    }

    private TemplateWindow? templateWindow;
    private GlossaryWindow? glossaryWindow;

    public void OpenGlossary()
    {
        if (glossaryWindow == null)
        {
            glossaryWindow = new GlossaryWindow(Model);
            glossaryWindow.Closed += (_, _) => glossaryWindow = null;
        }
        Bring(glossaryWindow);
    }

    public void OpenTemplates(string? select = null)
    {
        if (templateWindow == null)
        {
            templateWindow = new TemplateWindow(Model, select);
            templateWindow.Closed += (_, _) => templateWindow = null;
        }
        Bring(templateWindow);
    }

    public void OpenSettings() => OpenSettingsTab(0);

    public void OpenSettingsTab(int tabIndex)
    {
        UiWatch.Time("open settings", () =>
        {
            if (settingsWindow == null)
            {
                settingsWindow = new SettingsWindow(Model);
                settingsWindow.Closed += (_, _) => settingsWindow = null;
            }
            if (tabIndex >= 0 && tabIndex < settingsWindow.Pages.Items.Count)
                settingsWindow.Pages.SelectedIndex = tabIndex;
            Bring(settingsWindow);
        });
    }

    public void OpenSetup()
    {
        if (setupWindow == null)
        {
            setupWindow = new SetupWindow(Model);
            setupWindow.Closed += (_, _) => setupWindow = null;
        }
        Bring(setupWindow);
    }

    private static void Bring(Window w)
    {
        w.Show();
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Activate();
    }

    private bool hintedHidden;

    /// The panel was put away mid-meeting: say once where it went and that recording goes on.
    public void PanelHidden()
    {
        if (hintedHidden) return;
        hintedHidden = true;
        ShowToast(L.T("面板已收起，会议仍在记录。单击通知区域的图标可重新打开。"));
    }

    private void ShowToast(string message)
    {
        // Windows can refuse a notification (Focus Assist, notifications off, the shell busy): it is
        // only a hint, so a refusal is logged and dropped rather than surfacing as an app error.
        try
        {
            tray?.ShowNotification(Brand.Name, message);
            Log.Debug("toast shown");
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Debug($"toast refused: {e.GetType().Name}");
        }
    }

    private void OnEndPending(MeetingEndWatch.Pending? p)
    {
        MeetingPanel?.ShowEndPending(p);
        if (p != null && MeetingPanel?.IsVisible != true)
        {
            var why = p.Reason is MeetingEndWatch.Reason.AppLeft a ? L.F("{0} 的会议似乎已结束", a.Name) : L.T("已经有一阵没人说话");
            ShowToast(L.F("{0}，稍后将自动结束本场记录。如需继续，请打开实时面板点「不结束，继续」。", why));
        }
    }

    private static void CopyFolder(string from, string to)
    {
        if (!Directory.Exists(from)) return;
        foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(dir.Replace(from, to));
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, file.Replace(from, to), true);
    }

    public void Quit()
    {
        quitting = true;
        updateTimer?.Stop();
        updateTimer = null;
        meetingDetectTimer?.Dispose();
        meetingDetectTimer = null;
        meetingPromptWindow?.Close();
        WeChatCache?.Dispose();
        Model.Shutdown();
        Theme.Shutdown();
        Updates.ApplyOnExit();
        tray?.Dispose();
        single?.ReleaseMutex();
        Shutdown();
    }
}

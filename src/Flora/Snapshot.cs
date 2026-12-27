using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Flora.App.ViewModels;

namespace Flora.App;

/// Developer switch --snapshot <folder>: renders every workspace and window to PNG off screen, then quits.
public static class Snapshot
{
    private static void CheckPanes(ReadingPanes panes, FrameworkElement transcript, FrameworkElement minutes)
    {
        Rect Bounds(FrameworkElement view) => new(view.TranslatePoint(new Point(), panes), view.RenderSize);
        var a = Bounds(transcript);
        var b = Bounds(minutes);
        if (!transcript.IsVisible || !minutes.IsVisible || Math.Min(a.Height, b.Height) < 40 ||
            Math.Min(a.Width, b.Width) < 120 || (a.Right > b.Left + 1 && a.Bottom > b.Top + 1) ||
            b.Right > panes.ActualWidth + 1 || b.Bottom > panes.ActualHeight + 1)
            throw new InvalidOperationException($"Parallel meeting panes: {panes.Name} {panes.RenderSize}, transcript {a}, minutes {b}");
    }

    public static async Task Run(AppModel model, string folder, bool demo = false)
    {
        Directory.CreateDirectory(folder);
        model.Settings.TranslationOn = true;
        model.Settings.OnboardingDone = true;
        if (double.TryParse(Environment.GetEnvironmentVariable("FLORA_SNAPSHOT_READING_SCALE"), out var reading)) model.SetReadingScale(reading);
        if (double.TryParse(Environment.GetEnvironmentVariable("FLORA_SNAPSHOT_SUBTITLE_SIZE"), out var subtitleSize)) model.Settings.SubtitleFontSize = subtitleSize;

        var latest = model.Store.All.FirstOrDefault(s => s.Lines.Count > 0);
        if (latest != null && latest.Notes == null) model.Store.SetNotes(latest.Id, Sample());
        if (latest != null)
            model.Store.Mutate(latest.Id, s =>
            {
                if (s.Lines.FirstOrDefault(l => l.Src.Contains("压测")) is { } line) line.Fixes = [new LineFix { From = "鸭测", To = "压测" }];
                if (s.Notes is { } n)
                {
                    n.Terms.RemoveAll(t => t.Name == "压测");
                    n.Terms.Insert(0, new NoteTerm { Name = "压测", Note = "压力测试", Heard = ["鸭测"] });
                }
            });

        var firstRun = new SetupWindow(model);
        Save(firstRun, folder, "setup", keepOpen: true);
        firstRun.Close();

        var main = new MainWindow(model);
        var ws = main.RecordsWorkspace;
        Save(main, folder, "main-notes", keepOpen: true);
        if (latest != null) CheckPanes(ws.RecordPanes, ws.LinesList, ws.NotesScroll);
        Save(main, folder, "main-lines", keepOpen: true);
        main.Height = main.MinHeight;
        main.Width = main.MinWidth;
        main.LiveBtn.Visibility = main.MergeBar.Visibility = Visibility.Visible;
        Save(main, folder, "main-compact", keepOpen: true);

        main.OpenActionsTab(ActionsTodosSubTab.Todos);
        Save(main, folder, "actions-todos", keepOpen: true);
        main.OpenKnowledgeTab(KnowledgeReviewSubTab.ProjectMemory);
        Save(main, folder, "knowledge-memory", keepOpen: true);
        main.OpenKnowledgeTab(KnowledgeReviewSubTab.Glossary);
        Save(main, folder, "knowledge-glossary", keepOpen: true);
        main.OpenKnowledgeTab(KnowledgeReviewSubTab.Templates);
        Save(main, folder, "knowledge-templates", keepOpen: true);
        main.OpenSourcesTab(SourcesImportSubTab.Inbox);
        Save(main, folder, "sources-inbox", keepOpen: true);
        main.OpenSourcesTab(SourcesImportSubTab.MediaImport);
        Save(main, folder, "sources-media", keepOpen: true);
        main.OpenSourcesTab(SourcesImportSubTab.WeChatSource);
        Save(main, folder, "sources-wechat", keepOpen: true);
        main.CommandPalette.Open();
        Save(main, folder, "command-palette", keepOpen: true);
        main.CommandPalette.Close();
        main.ShowLibrary();

        if (demo) await CheckWorkspacesDemoAsync(main, model, folder);
        main.Close();

        SaveSettingsSnapshots(model, folder);
        SaveLiveAndStandaloneSnapshots(model, folder, latest, demo);
        await Task.Delay(100);
    }

    private static void SaveSettingsSnapshots(AppModel model, string folder)
    {
        if (model.Settings.Providers.Count == 0)
        {
            model.Settings.Providers.Add(ProviderPreset.Find("ucloud").Create());
            model.Settings.Providers.Add(ProviderPreset.Find("deepseek").Create());
        }
        var settings = new SettingsWindow(model);
        Save(settings, folder, "settings-asr-glossary", keepOpen: true);
        settings.Pages.SelectedIndex = 1;
        Save(settings, folder, "settings-subtitle-translate", keepOpen: true);
        settings.CloneVoiceOn.IsChecked = true;
        settings.UpdateLayout();
        if (settings.CloneVoicePanel.Parent is FrameworkElement { Parent: FrameworkElement voiceCard })
            SaveElement(voiceCard, folder, "settings-speak-clone", Theme.Ground);
        settings.CloneVoiceOn.IsChecked = false;
        settings.Pages.SelectedIndex = 4;
        Save(settings, folder, "settings-integrations-sync", keepOpen: true);
        settings.Pages.SelectedIndex = 5;
        Save(settings, folder, "settings-general", keepOpen: true);
        settings.Close();

        var setup = new SetupWindow(model);
        setup.ShowStep(3);
        Save(setup, folder, "setup-speak");
    }

    private static void SaveLiveAndStandaloneSnapshots(AppModel model, string folder, Session? latest, bool demo)
    {
        var liveHost = new MainWindow(model);
        Prepare(liveHost);
        var panel = liveHost.ShowMeetingPanel(false);
        if (latest != null)
        {
            panel.Preview(latest.Id);
            if (Window.GetWindow(panel) != liveHost)
                throw new InvalidOperationException("Meeting not embedded");
            Save(liveHost, folder, "panel-lines", keepOpen: true);
            CheckPanes(panel.LivePanes, panel.LinesScroll, panel.NotesScroll);
            panel.OnStopped();
            panel.PreviewShared();
            Save(liveHost, folder, "panel-ended-shared", keepOpen: true);
        }
        liveHost.Close();

        Save(TermFixWindow.ForSnapshot("网管", 2), folder, "term-fix");
        Save(Dialog.ForSnapshot("删除「11月4日 支付项目周会」？", "逐字稿和纪要会一起删掉，删除后无法恢复。", "删除", true), folder, "dialog-delete");
        Save(UpdateWindow.ForSnapshot(model, App.Updates, "0.1.5",
            ["五合一大工作区与 Ctrl+K 命令面板", "可弹出副屏检查面板与实时 AI 参谋抽屉"]), folder, "update");

        var subs = new SubtitleWindow(model) { Width = 900 };
        Prepare(subs);
        if (demo) CheckCaptureSetting(model, subs);
        model.Settings.TranslationOn = true;
        subs.Show(new MeetingController.Subtitle("超时的问题定位到了，是网关的配置不对。", "We found the timeout: the gateway was misconfigured.", false));
        Save(subs, folder, "subtitle");
    }

    private static async Task CheckWorkspacesDemoAsync(MainWindow main, AppModel model, string folder)
    {
        await main.ConversationsReady;
        var detached = new DetachedHostWindow(model, "AI 追问与时间线", new Workspaces.Inspector.AiAskTimelinePanel(), isPrivacySensitive: true) { Owner = main };
        Prepare(detached);
        CheckCaptureSetting(model, detached);
        Save(detached, folder, "detached-inspector");
        await Task.CompletedTask;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);

    private static void CheckCaptureSetting(AppModel model, Window window)
    {
        const uint wdaExcludeFromCapture = 0x11;
        var hwnd = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
        var saved = model.Settings.HideFromCaptures;
        try
        {
            model.Settings.HideFromCaptures = true;
            model.RefreshCaptureSetting();
            if (!GetWindowDisplayAffinity(hwnd, out var hidden) || hidden != wdaExcludeFromCapture)
                throw new InvalidOperationException("Capture exclusion failed to engage");
            model.Settings.HideFromCaptures = false;
            model.RefreshCaptureSetting();
            if (!GetWindowDisplayAffinity(hwnd, out var visible) || visible != 0)
                throw new InvalidOperationException("Capture exclusion failed to clear");
        }
        finally { model.Settings.HideFromCaptures = saved; model.RefreshCaptureSetting(); }
    }

    private static void SaveElement(FrameworkElement root, string folder, string name, Brush back)
    {
        int w = Math.Max(1, (int)Math.Ceiling(root.ActualWidth));
        int h = Math.Max(1, (int)Math.Ceiling(root.ActualHeight));
        var dpi = VisualTreeHelper.GetDpi(root);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(back, null, new Rect(0, 0, w, h));
            dc.DrawRectangle(new VisualBrush(root), null, new Rect(0, 0, w, h));
        }
        var bmp = new RenderTargetBitmap((int)Math.Ceiling(w * dpi.DpiScaleX), (int)Math.Ceiling(h * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bmp.Render(dv);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bmp));
        using var file = File.Create(Path.Combine(folder, name + ".png"));
        png.Save(file);
    }

    private static void Prepare(Window w)
    {
        w.ShowActivated = false;
        w.Left = -32000;
        w.Top = -32000;
        w.Show();
        w.UpdateLayout();
        w.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private static void Save(Window w, string folder, string name, bool keepOpen = false)
    {
        Prepare(w);
        if (w.Content is FrameworkElement root)
            SaveElement(root, folder, name, w.Background is Brush bg ? bg : Theme.Ground);
        if (!keepOpen) w.Close();
    }

    private static MeetingNotes Sample() => new()
    {
        Title = "支付网关超时排查",
        Summary = "定位到 504 来自上游网关超时配置过短，本周由运维与研发联合完成压测并复核。",
        Todos = [new NoteItem { Text = "调大网关超时并重新跑一轮压测", Owner = "Alex", Due = "周五" }],
        Conclusions = [new NoteItem { Text = "先保障主链路稳定性，次要看板延后至下一迭代" }],
    };
}

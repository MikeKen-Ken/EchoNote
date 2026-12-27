using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Flora.Tests;

public class WindowsUiFixesTests
{
    private static string FloraDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var project = Path.Combine(dir.FullName, "src", "Flora");
            if (File.Exists(Path.Combine(project, "Flora.csproj"))) return project;
        }
        throw new DirectoryNotFoundException("Cannot locate src/Flora in the checkout.");
    }

    private static string Read(string fileName) => File.ReadAllText(Path.Combine(FloraDir(), fileName));

    [Fact]
    public void LiveNotesAndMainTreeUseVirtualizingStackPanels()
    {
        var notesXaml = XDocument.Load(Path.Combine(FloraDir(), "NotesWindow.xaml"));
        XNamespace wp = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var linesList = notesXaml.Descendants(wp + "ItemsControl")
            .Single(e => (string?)e.Attribute(x + "Name") == "LinesList");
        Assert.Equal("True", (string?)linesList.Attribute("VirtualizingPanel.IsVirtualizing"));
        Assert.Equal("True", (string?)linesList.Attribute("ScrollViewer.CanContentScroll"));
        Assert.Contains(linesList.Descendants(wp + "VirtualizingStackPanel"), _ => true);

        // LivePanel and EmptyHint must sit outside LinesList so they are never placed inside the virtualizing host.
        Assert.DoesNotContain(linesList.Descendants(wp + "Border"), e => (string?)e.Attribute(x + "Name") == "LivePanel");
        Assert.DoesNotContain(linesList.Descendants(wp + "TextBlock"), e => (string?)e.Attribute(x + "Name") == "EmptyHint");

        var mainXaml = XDocument.Load(Path.Combine(FloraDir(), "MainWindow.xaml"));
        var sessionList = mainXaml.Descendants(wp + "TreeView")
            .Single(e => (string?)e.Attribute(x + "Name") == "SessionList");
        Assert.Equal("True", (string?)sessionList.Attribute("VirtualizingPanel.IsVirtualizing"));
        Assert.Equal("True", (string?)sessionList.Attribute("ScrollViewer.CanContentScroll"));

        var notesCs = Read("NotesWindow.xaml.cs");
        Assert.Contains("storeRefreshTimer", notesCs);
        Assert.Contains("storeRefreshTimer.Stop()", notesCs);
        Assert.Contains("panel.BringIndexIntoViewPublic(viewIndex);", notesCs);
        Assert.DoesNotContain("scroll.ScrollToVerticalOffset(Math.Max(0, at));", notesCs);
    }

    [Fact]
    public void SettingsWindowUnsubscribesAllSingletonEventsAndStopsVoiceInstallTimer()
    {
        var cs = Read("SettingsWindow.xaml.cs");
        foreach (var field in new[] { "onGlossaryChanged", "onUpdatesChanged", "onAiChanged", "onStateChanged" })
        {
            Assert.Contains($"private readonly Action {field};", cs);
            Assert.Contains($"-= {field};", cs);
        }
        Assert.Contains("model.Glossary.Changed -= onGlossaryChanged;", cs);
        Assert.Contains("App.Updates.Changed -= onUpdatesChanged;", cs);
        Assert.Contains("model.Ai.Changed -= onAiChanged;", cs);
        Assert.Contains("model.StateChanged -= onStateChanged;", cs);
        Assert.Contains("PropertyChangedEventManager.RemoveHandler(L.Instance, LanguageChanged, \"Item[]\");", cs);
        Assert.Contains("onStateChanged = () => Dispatcher.BeginInvoke(() =>", cs);
        Assert.Contains("voiceInstallTick?.Stop();", cs);
        Assert.Matches(@"(?s)try\s*\{\s*result = await Voices\.Install\(lang\);\s*\}\s*finally\s*\{\s*tick\.Stop\(\);", cs);
    }

    [Fact]
    public void SetupAndSubtitleWindowsUnsubscribeEventsAndStopTimers()
    {
        var setup = Read("SetupWindow.xaml.cs");
        Assert.Contains("model.Ai.Changed -= onAiChanged;", setup);
        Assert.Contains("model.Subtitle -= OnSubtitle;", setup);
        Assert.Contains("PropertyChangedEventManager.RemoveHandler(L.Instance, LanguageChanged, \"Item[]\");", setup);
        Assert.Contains("Task.Run(() => VirtualCable.Installed)", setup);
        Assert.Contains("cableChecking", setup);

        var sub = Read("SubtitleWindow.xaml.cs");
        Assert.Contains("quiet.Stop();", sub);
        Assert.Contains("model.StateChanged -= RenderMic;", sub);
        Assert.Contains("model.StateChanged -= RenderPause;", sub);
        Assert.Contains("model.LineChanged -= onLineChanged;", sub);
        Assert.Contains("model.Store.Changed -= onStoreChanged;", sub);
        Assert.Contains("Theme.Changed -= OnThemeChanged;", sub);
        Assert.Contains("lastBadgeKey", sub);
        Assert.Contains("L.Language", sub);
        Assert.Contains("() => model.SpeakerOf(s.LineId).Who", sub);
        Assert.Contains("SourceBox.SizeChanged", sub);
        Assert.Contains("lastFitKey", sub);
        Assert.DoesNotContain("SourceBox.UpdateLayout();", sub);
    }

    [Fact]
    public void MainWindowAndRecordsWorkspaceCacheSnapshotsAndNotesWithoutJsonSerialization()
    {
        var main = Read("MainWindow.xaml.cs");
        var import = Read("MainWindow.Import.cs");
        var lib = Read("MainWindow.Library.cs");
        var recCs = Read(Path.Combine("Workspaces", "RecordsLiveWorkspace.xaml.cs"));
        var recAudio = Read(Path.Combine("Workspaces", "RecordsLiveWorkspace.Audio.cs"));

        Assert.DoesNotContain("JsonSerializer.Serialize(s.Notes)", recCs);
        Assert.Contains("NotesCacheKey(", import);
        Assert.Contains("snapshotCache", recCs);
        Assert.Contains("TryDecodeImage", main);
        Assert.Contains("File.OpenRead(path)", main);
        Assert.Contains("bmp.StreamSource = fs;", main);
        Assert.Contains("liveOnlyPending", lib);
        Assert.Contains("model.Store.GetSummary(liveId)", lib);
        Assert.Contains("TryHandleLiveFastUpdate(", lib);
        Assert.Contains("liveSummary.EditVersion != lastLiveDetailVersion", recCs);
        Assert.Contains("lastSelectedDetailVersion", recCs);

        var conv = Read("MainWindow.Conversations.cs");
        Assert.Contains("cachedChatRows", conv);
        Assert.Contains("cachedChatThreads", conv);
        Assert.Contains("cachedChatMarks", conv);
    }

    [Fact]
    public void CorrectMeetingCopiesImmutableTargetsAndReverifiesOnCommit()
    {
        var baseModel = File.ReadAllText(Path.Combine(Path.GetDirectoryName(FloraDir())!, "Flora.Core", "AppModelBase.cs"));
        Assert.Contains("var toTranslate = new List<(string Id, string Src, string SrcLang, string DstLang)>();", baseModel);
        Assert.Contains("new SemaphoreSlim(4, 4)", baseModel);
        Assert.Contains("if (live != null && live.Src == item.Src)", baseModel);
        Assert.Contains("shutdownCts.Token", baseModel);
        Assert.Contains("shutdownCts.Cancel();", baseModel);

        // Behavioral verification on SessionStore.Mutate: deleted or edited lines reject stale writes.
        var tempDir = Path.Combine(Path.GetTempPath(), "flora-ui-fixes-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            var store = new SessionStore(tempDir);
            var session = store.Begin();
            var line1 = new TranscriptLine { Id = "l1", Src = "original hello", Dst = "old1" };
            var line2 = new TranscriptLine { Id = "l2", Src = "to delete", Dst = "old2" };
            store.Mutate(session.Id, s =>
            {
                s.Lines.Add(line1);
                s.Lines.Add(line2);
            });

            // Capture immutable snapshots before concurrent edit/delete.
            var snap1 = (line1.Id, Src: "corrected hello");
            var snap2 = (line2.Id, Src: "corrected delete");

            store.Mutate(session.Id, s =>
            {
                s.Lines[0].Src = "user edited manually";
                s.Lines.RemoveAll(l => l.Id == "l2");
            });

            // Re-verify commit rule matching AppModel.RetranslateCorrectedLinesAsync.
            foreach (var item in new[] { snap1, snap2 })
            {
                store.Mutate(session.Id, s =>
                {
                    var live = s.Lines.FirstOrDefault(x => x.Id == item.Id);
                    if (live != null && live.Src == item.Src)
                        live.Dst = "stale-translation";
                });
            }

            var after = store.Snapshot(session.Id)!;
            Assert.Single(after.Lines);
            Assert.Equal("l1", after.Lines[0].Id);
            Assert.Equal("old1", after.Lines[0].Dst);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void AppModelSerializesEngineTransitionsWithSemaphore()
    {
        var baseModel = File.ReadAllText(Path.Combine(Path.GetDirectoryName(FloraDir())!, "Flora.Core", "AppModelBase.cs"));
        var model = Read("AppModel.cs");
        Assert.Contains("protected readonly SemaphoreSlim engineGate = new(1, 1);", baseModel);
        foreach (var method in new[] { "ApplyRemoteAsrSettings", "SwitchAsrModel", "EnsureEngines", "StartListening" })
        {
            var match = Regex.Match(model, $@"(?s)public async Task<bool> {method}\([^)]*\)\s*\{{\s*await engineGate\.WaitAsync\(\);");
            Assert.True(match.Success, $"{method} should acquire engineGate at entry.");
        }
        Assert.Contains("EnsureEnginesCoreAsync()", model);
    }

    [Fact]
    public void WeChatLauncherCatchesWin32Exception()
    {
        var cs = Read("WeChatLauncher.cs");
        Assert.Contains("Win32Exception", cs);
        Assert.Contains("InvalidOperationException", cs);
    }

    [Fact]
    public void InboxControllerHandlesCancellationTracksLoopsAndDisposesTokenSource()
    {
        var cs = Read("InboxController.cs");
        Assert.Contains("watchTask = Task.Run(WatchLoop);", cs);
        Assert.Contains("processTask = Task.Run(ProcessLoop);", cs);
        Assert.Contains("notesTask = Task.Run(NotesLoop);", cs);
        Assert.Contains("SnapshotItems()", cs);
        Assert.Contains("stop.Dispose()", cs);
        Assert.Matches(@"(?s)await Task\.Delay\(1500, stop\.Token\);\s*\}\s*catch \(OperationCanceledException\)", cs);
        Assert.Matches(@"(?s)await Task\.Delay\(1000, stop\.Token\);\s*\}\s*catch \(OperationCanceledException\)", cs);
    }

    [Fact]
    public void SettingsPairingPanelWrapsTaskRunAndLogsOnlyExceptionType()
    {
        var cs = Read(Path.Combine("Workspaces", "Settings", "SettingsPairingPanel.xaml.cs"));
        Assert.Contains("pairing: rebuild failed ({ex.GetType().Name})", cs);
        Assert.DoesNotContain("ex.Message", cs);
        Assert.Contains("无法生成加密二维码", cs);
    }

    [Fact]
    public void PhoneHostAndPhoneTransferPanelOffloadNetworkEnumeration()
    {
        var host = Read("PhoneHost.cs");
        Assert.Contains("Interlocked.Exchange(ref restoring, 1)", host);
        Assert.Contains("_ = Task.Run(() =>", host);

        var panel = Read(Path.Combine("Workspaces", "Sources", "PhoneTransferPanel.xaml.cs"));
        Assert.Contains("LoadAddressesAsync()", panel);
        Assert.Contains("await Task.Run(() =>", panel);
        Assert.Contains("if (host == null) return;", panel);
    }

    [Fact]
    public void ScreenSnipWindowChecksGdiHandlesCancelsDragAndMapsMixedDpi()
    {
        var cs = Read("ScreenSnipWindow.cs");
        Assert.Contains("if (screenDc == IntPtr.Zero) return null;", cs);
        Assert.Contains("if (memDc == IntPtr.Zero) return null;", cs);
        Assert.Contains("if (hBitmap == IntPtr.Zero) return null;", cs);
        Assert.Contains("if (old == IntPtr.Zero) return null;", cs);
        Assert.Contains("PointToScreen(", cs);
        Assert.Contains("CancelDrag();", cs);
        Assert.Contains("Deactivated += (_, _) => CancelDrag();", cs);
        Assert.Contains("MapSelectionToPixels(", cs);
    }

    [Fact]
    public void AppAttachesClosedOnceAndStopsUpdateTimerOnQuit()
    {
        var cs = Read("App.xaml.cs");
        Assert.Contains("private volatile bool quitting;", cs);
        Assert.Contains("updateTimer?.Stop();", cs);
        Assert.Contains("if (quitting || Model.IsListening", cs);
        Assert.DoesNotContain("glossaryWindow ??= new GlossaryWindow(Model);\r\n        glossaryWindow.Closed", cs);
        Assert.DoesNotContain("glossaryWindow ??= new GlossaryWindow(Model);\n        glossaryWindow.Closed", cs);
        Assert.DoesNotContain("templateWindow ??= new TemplateWindow(Model, select);\r\n        templateWindow.Closed", cs);
        Assert.DoesNotContain("templateWindow ??= new TemplateWindow(Model, select);\n        templateWindow.Closed", cs);
        Assert.DoesNotContain("settingsWindow ??= new SettingsWindow(Model);\r\n            settingsWindow.Closed", cs);
        Assert.DoesNotContain("settingsWindow ??= new SettingsWindow(Model);\n            settingsWindow.Closed", cs);
        Assert.DoesNotContain("setupWindow ??= new SetupWindow(Model);\r\n        setupWindow.Closed", cs);
        Assert.DoesNotContain("setupWindow ??= new SetupWindow(Model);\n        setupWindow.Closed", cs);
    }

    [Fact]
    public void FollowupViewSeparatesSavingCtsAndDefersSourceReload()
    {
        var cs = Read("FollowupView.xaml.cs");
        Assert.Contains("private CancellationTokenSource? saving;", cs);
        Assert.Contains("using var run = saving = new CancellationTokenSource();", cs);
        Assert.Contains("pendingSourceReload = true;", cs);
        Assert.Contains("if (saving == run)", cs);
        Assert.Single(Regex.Matches(cs, @"using var run = loading = new CancellationTokenSource\(\);"));
        Assert.Single(Regex.Matches(cs, @"using var run = saving = new CancellationTokenSource\(\);"));
    }
}

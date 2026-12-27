using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Flora.Tests;

public class Wave1WinUiTests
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
    public void MainWindowAndRecordsWorkspaceGateTodoBadgeHiddenDetailsComboBoxesAndAsyncSnapshots()
    {
        var main = Read("MainWindow.xaml.cs");
        var lib = Read("MainWindow.Library.cs");
        var conv = Read("MainWindow.Conversations.cs");
        var recCs = Read(Path.Combine("Workspaces", "RecordsLiveWorkspace.xaml.cs"));
        var recAudio = Read(Path.Combine("Workspaces", "RecordsLiveWorkspace.Audio.cs"));
        var todo = Read(Path.Combine("Workspaces", "Actions", "TodosPanel.xaml.cs"));
        var actionsWs = Read(Path.Combine("Workspaces", "ActionsTodosWorkspace.xaml.cs"));

        // RefreshList must not call UpdateTodoBadge unconditionally before the liveOnly fast path.
        var refreshListMatch = Regex.Match(lib, @"(?s)internal void RefreshList\(string\? selectId = null\)\s*\{(?<body>.*?)var rows = ConversationRows\(");
        Assert.True(refreshListMatch.Success, "Could not locate RefreshList preamble.");
        var body = refreshListMatch.Groups["body"].Value;
        var liveOnlyIndex = body.IndexOf("if (liveOnlyPending", StringComparison.Ordinal);
        var todoBadgeIndex = body.IndexOf("UpdateTodoBadge(", StringComparison.Ordinal);
        Assert.True(liveOnlyIndex >= 0, "liveOnly fast path missing.");
        Assert.True(todoBadgeIndex > liveOnlyIndex, "UpdateTodoBadge must only run after the liveOnly fast path when dirty.");
        Assert.Contains("if (todoBadgeDirty) UpdateTodoBadge();", body);

        // Hidden detail gating when RecordsWorkspace detail is not visible, with RefreshSelectedDetails fallback on ShowLibrary.
        Assert.Contains("if (!RecordsWorkspace.IsDetailVisible)", lib);
        Assert.Contains("detailDirty = true;", lib);
        Assert.Contains("if (detailDirty)", main);
        Assert.Contains("RefreshSelectedDetails();", main);

        // Dirty flags raised on notes change, archive, delete, merge, manual todo toggle, and immediate badge update on sync success.
        Assert.Contains("todoBadgeDirty = true;", main);
        Assert.Contains("model.Sync.Status.State == SyncState.Succeeded", main);
        Assert.Contains("todoBadgeDirty = true;", lib);
        Assert.Contains("todoBadgeDirty = true;", conv);
        Assert.Contains("public event Action? TodoToggled;", todo);
        Assert.Contains("TodoToggled?.Invoke();", todo);
        Assert.Contains("NotifyTodosChanged();", actionsWs);

        // ComboBox dirty checks avoid clearing & recreating ComboBoxItems on unchanged renders.
        var recLines = Read(Path.Combine("Workspaces", "RecordsLiveWorkspace.Lines.cs"));
        Assert.Contains("speakerDisplayBoxKey", recCs);
        Assert.Contains("speakerDisplayItemsKey", recLines);
        Assert.Contains("templateBoxItemsKey", recCs);
        Assert.Contains("templateBoxSelectedId", recLines);

        // RenderSnapshots short-circuits on in-memory metadata key before any disk I/O, clears stale thumbnails on session switch, and decodes off UI thread.
        var renderSnapshotsMatch = Regex.Match(recAudio, @"(?s)private void RenderSnapshots\(Session session\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(renderSnapshotsMatch.Success);
        var snapBody = renderSnapshotsMatch.Groups["body"].Value;
        Assert.DoesNotContain("File.Exists", snapBody);
        Assert.DoesNotContain("File.GetLastWriteTimeUtc", snapBody);
        Assert.DoesNotContain("TryDecodeImage", snapBody);
        Assert.Contains("if (nextKey == snapshotsKey) return;", snapBody);
        Assert.Contains("snapshotsSessionId", snapBody);
        Assert.Contains("SnapshotsStrip.Children.Clear();", snapBody);
        Assert.Contains("LoadSnapshotsAsync", snapBody);
        Assert.Contains("await Task.Run(() =>", recAudio);
        Assert.Contains("if (host.IsLibraryClosed || ver != snapshotsLoadVersion || selected != sessionId) return;", recAudio);
    }

    [Fact]
    public void LiveMeetingPanelDefersHiddenUpdatesAndDeduplicatesNotesWithRevision()
    {
        var cs = Read("NotesWindow.xaml.cs");

        Assert.Contains("private string? lastNotesKey;", cs);
        Assert.Contains("private bool notesDirty;", cs);
        Assert.Contains("private bool linesDirty;", cs);
        Assert.Contains("IsVisibleChanged += (_, _) =>", cs);
        Assert.Contains("model.Store.GetNotesRevision(rid)", cs);
        Assert.Contains("if (key == lastNotesKey && NotesHost.Content != null) return;", cs);

        // Both OnLine and RenderNotes must guard on !IsVisible.
        var onLineMatch = Regex.Match(cs, @"(?s)private void OnLine\(string id\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(onLineMatch.Success);
        Assert.Contains("if (!IsVisible)", onLineMatch.Groups["body"].Value);
        Assert.Contains("linesDirty = true;", onLineMatch.Groups["body"].Value);

        var renderNotesMatch = Regex.Match(cs, @"(?s)private void RenderNotes\(\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(renderNotesMatch.Success);
        Assert.Contains("if (!IsVisible)", renderNotesMatch.Groups["body"].Value);
        Assert.Contains("notesDirty = true;", renderNotesMatch.Groups["body"].Value);

        // storeRefreshTimer.Tick sets dirty flags when hidden and updates both lines and notes when visible.
        var tickMatch = Regex.Match(cs, @"(?s)storeRefreshTimer\.Tick \+= \(_, _\) =>\s*\{(?<body>.*?)\r?\n        \};");
        Assert.True(tickMatch.Success);
        var tickBody = tickMatch.Groups["body"].Value;
        Assert.Contains("if (!IsVisible)", tickBody);
        Assert.Contains("linesDirty = true;", tickBody);
        Assert.Contains("notesDirty = true;", tickBody);
        Assert.Contains("OnLine(\"\");", tickBody);
        Assert.Contains("RenderNotes();", tickBody);
    }

    [Fact]
    public void LinesListsUseRecyclingAndSelectableTextBatchesRenderAndUsesVisualTree()
    {
        XNamespace wp = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        foreach (var file in new[] { Path.Combine("Workspaces", "RecordsLiveWorkspace.xaml"), "NotesWindow.xaml" })
        {
            var doc = XDocument.Load(Path.Combine(FloraDir(), file));
            var linesList = doc.Descendants(wp + "ItemsControl")
                .Single(e => (string?)e.Attribute(x + "Name") == "LinesList");
            Assert.Equal("True", (string?)linesList.Attribute("VirtualizingPanel.IsVirtualizing"));
            Assert.Equal("Recycling", (string?)linesList.Attribute("VirtualizingPanel.VirtualizationMode"));
            Assert.Equal("Pixel", (string?)linesList.Attribute("VirtualizingPanel.ScrollUnit"));
            Assert.Equal("True", (string?)linesList.Attribute("ScrollViewer.CanContentScroll"));
        }

        // RecordsLiveWorkspace re-applies search highlights when virtualizing containers recycle, skipping DisconnectedItem and redundant empty renders.
        var recXaml = Read(Path.Combine("Workspaces", "RecordsLiveWorkspace.xaml"));
        var recLines = Read(Path.Combine("Workspaces", "RecordsLiveWorkspace.Lines.cs"));
        Assert.Contains("DataContextChanged=\"LineBox_DataContextChanged\"", recXaml);
        Assert.Contains("private void LineBox_DataContextChanged(", recLines);
        Assert.Contains("b.DataContext is LineVM", recLines);
        Assert.Contains("highlighted.Length > 0 || b.HasHighlight", recLines);

        // SelectableText coalesces Text+Marks changes, avoids double ApplyHighlight, passes real PixelsPerDip, and walks realized visuals for ItemsControl.
        var st = Read("SelectableText.cs");
        Assert.Contains("ScheduleRender()", st);
        Assert.Contains("ComputeMarksKey(", st);
        Assert.Contains("MeasureOverride(Size constraint)", st);
        Assert.Contains("Render(reapplyHighlight: false);", st);
        Assert.Contains("internal bool HasHighlight", st);
        Assert.Contains("VisualTreeHelper.GetDpi(text).PixelsPerDip", st);
        Assert.DoesNotContain("ContainerFromItem(", st);
        Assert.Contains("VisualDescendants(", st);
        Assert.Contains("Selection.Select(Document.ContentStart, Document.ContentStart);", st);
    }

    [Fact]
    public void DisplaySlidersUseDebouncedSaveAndDedicatedEventInsteadOfStateChanged()
    {
        var coreDir = Path.Combine(Path.GetDirectoryName(FloraDir())!, "Flora.Core");
        var baseModel = File.ReadAllText(Path.Combine(coreDir, "AppModelBase.cs"));
        var baseSettings = File.ReadAllText(Path.Combine(coreDir, "AppModelBase.Settings.cs"));
        var baseCoach = File.ReadAllText(Path.Combine(coreDir, "AppModelBase.Coach.cs"));
        var model = Read("AppModel.cs");
        Assert.Contains("public event Action? DisplaySettingsChanged;", baseModel);
        Assert.Contains("public void SaveSettingsDebounced(int delayMs = 250)", baseSettings);
        Assert.Contains("public void FlushPendingSettingsSave()", baseSettings);
        Assert.Contains("protected readonly object settingsIoGate = new();", baseSettings);
        Assert.Contains("protected bool shuttingDown;", baseSettings);
        Assert.Contains("shuttingDown = true;", baseSettings);
        Assert.Contains("timerToDispose?.Dispose();", baseSettings);
        Assert.Contains("ui.BeginInvoke(FlushPendingSettingsSave);", model);
        Assert.DoesNotContain("Settings.TrySave()", baseCoach);

        var setScaleMatch = Regex.Match(model, @"(?s)public void SetReadingScale\(double value\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(setScaleMatch.Success);
        Assert.Contains("SaveSettingsDebounced();", setScaleMatch.Groups["body"].Value);
        Assert.Contains("NotifyDisplaySettingsChanged();", setScaleMatch.Groups["body"].Value);
        Assert.DoesNotContain("SaveSettings();", setScaleMatch.Groups["body"].Value);

        var app = Read("App.xaml.cs");
        Assert.Contains("Model.DisplaySettingsChanged += ApplyOverlayOpacity;", app);

        var notesCs = Read("NotesWindow.xaml.cs");
        Assert.Contains("model.SetOverlayOpacity(", notesCs);
        Assert.Contains("model.DisplaySettingsChanged += OnDisplaySettingsChanged;", notesCs);
        Assert.Contains("model.DisplaySettingsChanged -= OnDisplaySettingsChanged;", notesCs);

        var subCs = Read("SubtitleWindow.xaml.cs");
        Assert.Contains("model.SetOverlayOpacity(", subCs);
        Assert.Contains("model.DisplaySettingsChanged += onDisplaySettingsChanged;", subCs);
        Assert.Contains("model.DisplaySettingsChanged -= onDisplaySettingsChanged;", subCs);

        var subText = Read("SubtitleWindow.TextSize.cs");
        Assert.Contains("model.SetSubtitleFontSize(", subText);
        Assert.DoesNotContain("model.SaveSettings();", subText);

        var settingsCs = Read("SettingsWindow.xaml.cs");
        Assert.Contains("private readonly Action onDisplaySettingsChanged;", settingsCs);
        Assert.Contains("model.DisplaySettingsChanged += onDisplaySettingsChanged;", settingsCs);
        Assert.Contains("model.DisplaySettingsChanged -= onDisplaySettingsChanged;", settingsCs);
        Assert.Contains("model.SetSubtitleFontSize(", settingsCs);
        Assert.Contains("model.SetOverlayOpacity(", settingsCs);
        Assert.DoesNotContain("model.Settings.Save();", settingsCs);

        var mainCs = Read("MainWindow.xaml.cs");
        Assert.Contains("model.DisplaySettingsChanged += DisplaySettingsUpdated;", mainCs);
        Assert.Contains("model.DisplaySettingsChanged -= DisplaySettingsUpdated;", mainCs);
        Assert.DoesNotContain("model.Settings.Save();", mainCs);
    }

    [Fact]
    public void AiAskPanelStreamsResponsesWithThrottlingAndCancellation()
    {
        var cs = Read(Path.Combine("Workspaces", "Inspector", "AiAskPanel.xaml.cs"));
        Assert.Contains("MeetingQa.AskSessionStreamAsync(", cs);
        Assert.Contains("MeetingQa.AskGroupStreamAsync(", cs);
        Assert.DoesNotContain("MeetingQa.AskSessionAsync(", cs);
        Assert.DoesNotContain("MeetingQa.AskGroupAsync(", cs);
        Assert.Contains("private CancellationTokenSource? requestCts;", cs);
        Assert.Contains("CancelCurrentRequest();", cs);
        Assert.Contains("TimeSpan.FromMilliseconds(40)", cs);
        Assert.Contains("catch (OperationCanceledException)", cs);
        Assert.Contains("RemoveThinkingCard();", cs);
        Assert.Contains("L.T(\"■ 停止\")", cs);
    }

    [Fact]
    public void MainWindowAndWeChatSourcePanelShareSingleWeChatFolderCacheAndPollingTimer()
    {
        var cache = Read("WeChatSharedCache.cs");
        var app = Read("App.xaml.cs");
        var conv = Read("MainWindow.Conversations.cs");
        var wechat = Read(Path.Combine("Workspaces", "Sources", "WeChatSourcePanel.xaml.cs"));

        Assert.Contains("internal sealed class WeChatSharedCache : IDisposable", cache);
        Assert.Contains("TimeSpan.FromSeconds(8)", cache);
        Assert.Contains("WeChatFolder.Scan(", cache);
        Assert.Contains("ChatThread.Build(", cache);
        Assert.Contains("runTask.WaitAsync(externalCt)", cache);
        Assert.Contains("wechat-cache: poll failed", cache);

        Assert.Contains("internal WeChatSharedCache WeChatCache", app);
        Assert.Contains("WeChatCache?.Dispose();", app);

        // Neither MainWindow nor WeChatSourcePanel should own its own 8s WeChat polling DispatcherTimer or call WeChatFolder.Scan directly.
        Assert.DoesNotContain("WeChatFolder.Scan(", conv);
        Assert.DoesNotContain("DispatcherTimer", conv);
        Assert.Contains("chatCache.Attach()", conv);
        Assert.Contains("chatCacheLease?.Dispose();", conv);

        Assert.DoesNotContain("WeChatFolder.Scan(", wechat);
        Assert.DoesNotContain("DispatcherTimer", wechat);
        Assert.Contains("sharedCache.Attach()", wechat);
        Assert.Contains("cacheLease?.Dispose();", wechat);
        // Single-file preview remains independent via WeChatSnapshot.ReadExport.
        Assert.Contains("WeChatSnapshot.ReadExport(", wechat);
    }
}

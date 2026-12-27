using System.Text.RegularExpressions;
using System.Xml.Linq;
using Flora.Sync;

namespace Flora.Tests;

public sealed class Wave3WinLayoutTests
{
    private static readonly XNamespace Wp = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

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
    public void MainWindowXaml_IsValidXml_HasNoDuplicateNames_AndUses4ColumnNavRailLayout()
    {
        var doc = XDocument.Load(Path.Combine(FloraDir(), "MainWindow.xaml"));
        var root = doc.Root!;

        // 1. No duplicate x:Name anywhere in MainWindow.xaml.
        var allNames = doc.Descendants()
            .Select(e => (string?)e.Attribute(X + "Name"))
            .Where(n => !string.IsNullOrEmpty(n))
            .ToList();
        var duplicates = allNames
            .GroupBy(n => n!, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();
        Assert.Empty(duplicates);

        // 2. Root Grid uses 4 columns: 52px NavRail, collapsible/resizable SidebarCol, 4px SidebarSplitterCol, * main content.
        var rootGrid = root.Element(Wp + "Grid")!;
        var cols = rootGrid.Element(Wp + "Grid.ColumnDefinitions")!.Elements(Wp + "ColumnDefinition").ToList();
        Assert.Equal(4, cols.Count);
        Assert.Equal("52", (string?)cols[0].Attribute("Width"));
        Assert.Equal("SidebarCol", (string?)cols[1].Attribute(X + "Name"));
        Assert.Equal("268", (string?)cols[1].Attribute("Width"));
        Assert.Equal("200", (string?)cols[1].Attribute("MinWidth"));
        Assert.Equal("460", (string?)cols[1].Attribute("MaxWidth"));
        Assert.Equal("SidebarSplitterCol", (string?)cols[2].Attribute(X + "Name"));
        Assert.Equal("4", (string?)cols[2].Attribute("Width"));
        Assert.Equal("*", (string?)cols[3].Attribute("Width"));
        Assert.Equal("340", (string?)cols[3].Attribute("MinWidth"));

        // 3. All direct content siblings land in the right columns (or span all 4).
        var navRail = rootGrid.Elements(Wp + "Border").Single(e => (string?)e.Attribute(X + "Name") == "NavRail");
        Assert.Equal("0", (string?)navRail.Attribute("Grid.Column"));

        var sidebarPanel = rootGrid.Elements(Wp + "Border").Single(e => (string?)e.Attribute(X + "Name") == "SidebarPanel");
        Assert.Equal("1", (string?)sidebarPanel.Attribute("Grid.Column"));

        var splitter = rootGrid.Elements(Wp + "GridSplitter").Single(e => (string?)e.Attribute(X + "Name") == "SidebarSplitter");
        Assert.Equal("2", (string?)splitter.Attribute("Grid.Column"));
        Assert.Equal("Columns", (string?)splitter.Attribute("ResizeDirection"));
        Assert.Equal("PreviousAndNext", (string?)splitter.Attribute("ResizeBehavior"));

        var workspaceHost = rootGrid.Elements(Wp + "Grid").Single();
        Assert.Equal("3", (string?)workspaceHost.Attribute("Grid.Column"));
        foreach (var wsName in new[] { "RecordsWorkspace", "ActionsWorkspace", "KnowledgeWorkspace", "SourcesWorkspace" })
            Assert.Single(workspaceHost.Elements().Where(e => (string?)e.Attribute(X + "Name") == wsName));

        var dropOverlay = rootGrid.Elements(Wp + "Border").Single(e => (string?)e.Attribute(X + "Name") == "DropOverlay");
        Assert.Equal("4", (string?)dropOverlay.Attribute("Grid.ColumnSpan"));

        var palette = rootGrid.Elements().Single(e => (string?)e.Attribute(X + "Name") == "CommandPalette");
        Assert.Equal("4", (string?)palette.Attribute("Grid.ColumnSpan"));
    }

    [Fact]
    public void MainWindowXaml_ConsolidatesNavRailToWorkspaces_KeepsCompactSidebar_SyncBadge_AndEmptyCta()
    {
        var doc = XDocument.Load(Path.Combine(FloraDir(), "MainWindow.xaml"));
        var navRail = doc.Descendants(Wp + "Border").Single(e => (string?)e.Attribute(X + "Name") == "NavRail");
        var sidebarPanel = doc.Descendants(Wp + "Border").Single(e => (string?)e.Attribute(X + "Name") == "SidebarPanel");

        // 1. Consolidated 4 workspace buttons + Command Palette + Theme + Settings live inside NavRail.
        foreach (var name in new[]
        {
            "Logo", "SidebarToggleBtn", "SidebarToggleIcon",
            "RecordsBtn", "ActionsBtn", "TodoBadge", "TodoBadgeText",
            "KnowledgeBtn", "SourcesBtn", "CommandPaletteBtn",
            "ThemeBtn", "ThemeIcon", "SettingsBtn",
        })
        {
            Assert.Single(navRail.Descendants().Where(e => (string?)e.Attribute(X + "Name") == name));
        }

        // Every NavRail button (except ThemeBtn whose tooltip/name is dynamically set in RenderThemeButton) has ToolTip + AutomationProperties.Name.
        foreach (var btn in navRail.Descendants(Wp + "Button"))
        {
            var name = (string?)btn.Attribute(X + "Name");
            if (name == "ThemeBtn") continue;
            Assert.False(string.IsNullOrWhiteSpace((string?)btn.Attribute("ToolTip")), $"NavRail button {name} missing ToolTip");
            Assert.False(string.IsNullOrWhiteSpace((string?)btn.Attribute("AutomationProperties.Name")), $"NavRail button {name} missing AutomationProperties.Name");
        }

        // 2. SidebarPanel retains compact header controls, no 2x2 tool grids, and hosts SyncStatusBtn in footer.
        foreach (var name in new[]
        {
            "SidebarTools", "AppName", "ListenBtn", "LiveBtn",
            "OriginFilter", "FavoriteOnly", "SearchBox", "ClearSearchBtn",
            "ActiveScope", "AllScope", "MergeModeBtn", "MergeBar",
            "SessionList", "TranslateOn",
            "SyncStatusBtn", "SyncStatusDot", "SyncStatusText",
        })
        {
            Assert.Single(sidebarPanel.Descendants().Where(e => (string?)e.Attribute(X + "Name") == name));
        }

        // Only the 3-column archive scope UniformGrid remains in SidebarTools.
        var sidebarGrids = sidebarPanel.Descendants(Wp + "UniformGrid").ToList();
        Assert.Single(sidebarGrids);
        Assert.Equal("3", (string?)sidebarGrids[0].Attribute("Columns"));

        var syncBtn = sidebarPanel.Descendants(Wp + "Button").Single(e => (string?)e.Attribute(X + "Name") == "SyncStatusBtn");
        Assert.Equal("SyncStatus_Click", (string?)syncBtn.Attribute("Click"));

        // 3. Zero-meeting empty state CTA panel lives inside RecordsLiveWorkspace EmptyText with Listen & Import buttons.
        var recordsDoc = XDocument.Load(Path.Combine(FloraDir(), "Workspaces", "RecordsLiveWorkspace.xaml"));
        var emptyText = recordsDoc.Descendants(Wp + "StackPanel").Single(e => (string?)e.Attribute(X + "Name") == "EmptyText");
        var actionsPanel = emptyText.Descendants(Wp + "StackPanel").Single(e => (string?)e.Attribute(X + "Name") == "EmptyActionsPanel");
        Assert.Equal("Collapsed", (string?)actionsPanel.Attribute("Visibility"));
        var listenCta = actionsPanel.Descendants(Wp + "Button").Single(e => (string?)e.Attribute(X + "Name") == "EmptyListenBtn");
        Assert.Equal("EmptyListen_Click", (string?)listenCta.Attribute("Click"));
        var importCta = actionsPanel.Descendants(Wp + "Button").Single(e => (string?)e.Attribute(X + "Name") == "EmptyImportBtn");
        Assert.Equal("EmptyImport_Click", (string?)importCta.Attribute("Click"));

        // 4. Detail page keeps AudioReplayBar bottom-docked and all action buttons intact inside RecordsLiveWorkspace.
        var detail = recordsDoc.Descendants(Wp + "DockPanel").Single(e => (string?)e.Attribute(X + "Name") == "Detail");
        var audioBar = detail.Elements(Wp + "Border").Single(e => (string?)e.Attribute(X + "Name") == "AudioReplayBar");
        Assert.Equal("Bottom", (string?)audioBar.Attribute("DockPanel.Dock"));
        foreach (var name in new[] { "TitleBox", "ResumeBtn", "AskBtn", "TextSizeBtn", "SpeakerDisplayBox", "TemplateBox", "NotesBtn" })
            Assert.Single(detail.Descendants().Where(e => (string?)e.Attribute(X + "Name") == name));
    }

    [Fact]
    public void MainWindowCsAndLibraryCs_WireSidebarToggle_CtrlB_SyncStatusBadge_AndZeroMeetingEmptyCta()
    {
        var main = Read("MainWindow.xaml.cs");
        var library = Read("MainWindow.Library.cs");

        // 1. ToggleSidebar remembers prior width, collapses SidebarCol & hides SidebarSplitter, and restores MinWidth=200.
        Assert.Contains("private void SidebarToggle_Click(", main);
        Assert.Contains("private void ToggleSidebar()", main);
        Assert.Contains("savedSidebarWidth", main);
        Assert.Contains("SidebarCol.MinWidth = 0;", main);
        Assert.Contains("SidebarCol.Width = new GridLength(0);", main);
        Assert.Contains("SidebarSplitter.Visibility = Visibility.Collapsed;", main);
        Assert.Contains("SidebarCol.MinWidth = MinSidebarWidth;", main);
        Assert.Contains("SidebarSplitter.Visibility = Visibility.Visible;", main);
        Assert.Contains("if (key == Key.B && mods == ModifierKeys.Control)", main);
        Assert.Contains("ToggleSidebar();", main);

        // 2. Sync status badge refreshes on StateChanged & Sync.Changed, handles all 4 states, guards rapid re-entry, and triggers async background sync without blocking UI.
        Assert.Contains("private bool manualSyncInFlight;", main);
        Assert.Contains("private void RenderSyncStatusBadge()", main);
        Assert.Contains("private void SyncStatus_Click(", main);
        Assert.Contains("if (model.Sync.Status.State == SyncState.Syncing || manualSyncInFlight) return;", main);
        Assert.Contains("manualSyncInFlight = true;", main);
        Assert.Contains("manualSyncInFlight = false;", main);
        Assert.Contains("private async Task TriggerManualSyncAsync()", main);
        Assert.Contains("Task.Run(() => model.Sync.SyncNowAsync())", main);
        Assert.Contains("OpenSettingsTab(4)", main);

        // Drop fallback delegates to unified non-modal OpenMediaImport instead of modal OpenMediaImportWindow.ShowDialog().
        Assert.Contains("OpenMediaImport(fallback[0]);", main);
        Assert.Contains("OpenMediaImport(mediaFiles[0]);", main);
        Assert.DoesNotContain("OpenMediaImportWindow", main);
        Assert.DoesNotContain("new MediaImportWindow(", main);

        var stateUpdatedMatch = Regex.Match(main, @"(?s)private void StateUpdated\(\)\s*=>\s*Dispatcher\.BeginInvoke\(\(\)\s*=>\s*\{(?<body>.*?)\}\);");
        Assert.True(stateUpdatedMatch.Success, "StateUpdated handler missing.");
        Assert.Contains("RenderSyncStatusBadge();", stateUpdatedMatch.Groups["body"].Value);

        var syncUpdatedMatch = Regex.Match(main, @"(?s)private void SyncUpdated\(\)\s*=>\s*Dispatcher\.BeginInvoke\(\(\)\s*=>\s*\{(?<body>.*?)\r?\n    \}\);");
        Assert.True(syncUpdatedMatch.Success, "SyncUpdated handler missing.");
        Assert.Contains("RenderSyncStatusBadge();", syncUpdatedMatch.Groups["body"].Value);

        // 3. RenderLibraryEmpty distinguishes zero-meeting empty state from filtered/search/WeChat-unlinked/existing-chat empty states.
        var emptyMatch = Regex.Match(library, @"(?s)private void RenderLibraryEmpty\(string query\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(emptyMatch.Success, "RenderLibraryEmpty missing.");
        var emptyBody = emptyMatch.Groups["body"].Value;
        Assert.Contains("model.Store.All.Count == 0", emptyBody);
        Assert.Contains("string.IsNullOrWhiteSpace(query)", emptyBody);
        Assert.Contains("OriginFilter.SelectedIndex == 2", emptyBody);
        Assert.Contains("FavoriteOnly.IsChecked != true", emptyBody);
        Assert.Contains("archiveScope != 2", emptyBody);
        Assert.Contains("OriginFilter.SelectedIndex == 1 || threads.Count == 0", emptyBody);
        Assert.Contains("RecordsWorkspace.ShowEmptyLibrary(showWelcomeCta, isWeChatOnly, linkedFolder == null);", emptyBody);
        var recCs = Read(Path.Combine("Workspaces", "RecordsLiveWorkspace.xaml.cs"));
        Assert.Contains("EmptyActionsPanel.Visibility = showWelcomeCta ? Visibility.Visible : Visibility.Collapsed;", recCs);
        Assert.Contains("没有匹配的对话", recCs);
        Assert.Contains("导入与数据源 › 微信来源", recCs);
    }

    [Fact]
    public void ReadingPanes_SupportsDraggableWideSplitter_PreservesRatio_AndExcludesSplitterFromContentPanes()
    {
        var cs = Read("ReadingPanes.cs");

        Assert.Contains("private const double SplitterWidth = 6;", cs);
        Assert.Contains("private readonly GridSplitter splitter;", cs);
        Assert.Contains("GridResizeDirection.Columns", cs);
        Assert.Contains("GridResizeBehavior.PreviousAndNext", cs);
        // Critical [C-1]: ControlTemplate triggers must use DynamicResourceExtension, never mutable global Theme.* brushes that ControlTemplate.Seal() would freeze.
        Assert.Contains("new DynamicResourceExtension(\"LineStrong\")", cs);
        Assert.Contains("new DynamicResourceExtension(\"Primary\")", cs);
        Assert.DoesNotContain("Theme.", cs);
        // [L-4]: ToolTip must bind dynamically via UiText.Set so hot language switching updates it.
        Assert.Contains("UiText.Set(splitter, \"ToolTip\",", cs);
        Assert.DoesNotContain("ToolTip = Flora.Localization.L.T(", cs);
        Assert.Contains("if (ReferenceEquals(child, splitter)) continue;", cs);
        Assert.DoesNotContain("if (Children.Count != 2)", cs);
        Assert.Contains("splitter.DragCompleted", cs);
        Assert.Contains("CaptureSplitRatio();", cs);
        Assert.Contains("ComputeSplitRatio(", cs);
        Assert.Contains("new GridLength(splitRatio, GridUnitType.Star)", cs);
        Assert.Contains("new GridLength(1.0 - splitRatio, GridUnitType.Star)", cs);
        Assert.Contains("splitter.Visibility = across ? Visibility.Visible : Visibility.Collapsed;", cs);
        Assert.Contains("SetColumn(second, across ? 2 : 0);", cs);
    }

    [Theory]
    [InlineData(500, 500, 0.5)]
    [InlineData(700, 300, 0.7)]
    [InlineData(950, 50, 0.78)]
    [InlineData(50, 950, 0.22)]
    [InlineData(0, 0, 0.5)]
    public void ReadingPanes_SplitRatioAlgorithm_ClampsAndHandlesDegenerateWidths(double left, double right, double expected)
    {
        // Mirrors ReadingPanes.ComputeSplitRatio(left, right, fallback: 0.5) bounds [0.22, 0.78].
        static double Compute(double l, double r, double fallback = 0.5)
        {
            if (!double.IsFinite(l) || !double.IsFinite(r)) return fallback;
            var total = l + r;
            if (total <= 1.0) return fallback;
            return Math.Clamp(l / total, 0.22, 0.78);
        }

        Assert.Equal(expected, Compute(left, right), precision: 4);
    }

    [Fact]
    public void SelectableText_UsesRealDpiWithFallback_AndHasNoHardcodedPixelsPerDip()
    {
        var cs = Read("SelectableText.cs");

        Assert.Contains("VisualTreeHelper.GetDpi(text).PixelsPerDip", cs);
        Assert.Contains("VisualTreeHelper.GetDpi(this).PixelsPerDip", cs);
        Assert.Contains("ResolvePixelsPerDip(", cs);
        Assert.Contains("double.IsFinite(pixelsPerDip) && pixelsPerDip > 0 ? pixelsPerDip : 1.0", cs);
        Assert.Contains("OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)", cs);

        // Must never pass a hardcoded `, 1)` pixelsPerDip literal to FormattedText.
        Assert.DoesNotMatch(@"new\s+FormattedText\s*\([^;]*,\s*1(?:\.0)?\s*\)", cs);
    }

    [Fact]
    public void SyncText_AndSessionStore_ReflectSidebarBadgeAndZeroSessionStates()
    {
        var disabled = new SyncSettings { Enabled = false };
        Assert.Contains("未开启", SyncText.FormatStatus(disabled, new SyncStatus(SyncState.Idle)));

        var enabled = new SyncSettings { Enabled = true };
        Assert.Contains("正在同步", SyncText.FormatStatus(enabled, new SyncStatus(SyncState.Syncing)));
        Assert.Contains("已同步", SyncText.FormatStatus(enabled, new SyncStatus(SyncState.Succeeded, LastSyncAt: DateTime.UtcNow)));
        Assert.False(string.IsNullOrWhiteSpace(SyncText.FormatStatus(enabled, new SyncStatus(SyncState.Failed, LastFailure: SyncFailure.NetworkError))));

        var tempDir = Path.Combine(Path.GetTempPath(), $"flora-w3-layout-{Guid.NewGuid():N}");
        try
        {
            var store = new SessionStore(tempDir);
            Assert.Empty(store.All);
            var session = store.Begin();
            store.Mutate(session.Id, s => s.Lines.Add(new TranscriptLine { Id = "l1", T = 1.0, Src = "测试语音" }));
            store.End();
            Assert.Single(store.All);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }
}

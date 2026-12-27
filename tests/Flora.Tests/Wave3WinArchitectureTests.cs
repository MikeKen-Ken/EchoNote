using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Flora.Tests;

public sealed class Wave3WinArchitectureTests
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

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([FloraDir(), .. parts]));

    [Fact]
    public void ConcreteWindowSubclasses_ReducedFrom34ToRange15To19_AndMainWindowIsThinShell()
    {
        var windowRe = new Regex(@"(?m)^\s*(?:public|internal|private|sealed|abstract|partial|\s)+class\s+([A-Za-z0-9_]+)\s*:\s*Window\b");
        var xamlRootRe = new Regex(@"^<Window\b");
        var windowClasses = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in Directory.EnumerateFiles(FloraDir(), "*.*", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                continue;
            var ext = Path.GetExtension(file);
            if (ext == ".cs")
            {
                var text = File.ReadAllText(file);
                foreach (Match m in windowRe.Matches(text))
                    windowClasses.Add(m.Groups[1].Value);
            }
            else if (ext == ".xaml")
            {
                var text = File.ReadAllText(file).TrimStart();
                if (xamlRootRe.IsMatch(text))
                {
                    var doc = XDocument.Parse(text);
                    var cls = (string?)doc.Root?.Attribute(X + "Class");
                    if (!string.IsNullOrEmpty(cls))
                        windowClasses.Add(cls.Split('.').Last());
                }
            }
        }

        Assert.InRange(windowClasses.Count, 15, 19);
        Assert.Contains("DetachedHostWindow", windowClasses);
        Assert.Contains("MainWindow", windowClasses);
        Assert.Contains("SettingsWindow", windowClasses);

        var mainLines = File.ReadAllLines(Path.Combine(FloraDir(), "MainWindow.xaml.cs")).Length;
        Assert.True(mainLines <= 800, $"MainWindow.xaml.cs must stay <= 800 lines, got {mainLines}.");
    }

    [Fact]
    public void FiveConsolidatedWorkspaces_ViewModels_AndSixCategorySettingsExistWithinLimits()
    {
        var requiredFiles = new[]
        {
            Path.Combine("Workspaces", "RecordsLiveWorkspace.xaml"),
            Path.Combine("Workspaces", "RecordsLiveWorkspace.xaml.cs"),
            Path.Combine("Workspaces", "RecordsLiveWorkspace.Audio.cs"),
            Path.Combine("Workspaces", "RecordsLiveWorkspace.Lines.cs"),
            Path.Combine("Workspaces", "ActionsTodosWorkspace.xaml"),
            Path.Combine("Workspaces", "ActionsTodosWorkspace.xaml.cs"),
            Path.Combine("Workspaces", "KnowledgeReviewWorkspace.xaml"),
            Path.Combine("Workspaces", "KnowledgeReviewWorkspace.xaml.cs"),
            Path.Combine("Workspaces", "SourcesImportWorkspace.xaml"),
            Path.Combine("Workspaces", "SourcesImportWorkspace.xaml.cs"),
            Path.Combine("ViewModels", "WorkspaceViewModelBase.cs"),
            Path.Combine("ViewModels", "RecordsLiveViewModel.cs"),
            Path.Combine("ViewModels", "ActionsTodosViewModel.cs"),
            Path.Combine("ViewModels", "KnowledgeReviewViewModel.cs"),
            Path.Combine("ViewModels", "SourcesImportViewModel.cs"),
            Path.Combine("ViewModels", "SettingsViewModel.cs"),
            "DetachedHostWindow.xaml",
            "DetachedHostWindow.xaml.cs",
            "CommandPaletteOverlay.xaml",
            "CommandPaletteOverlay.xaml.cs",
            "SpeakerRenamePopup.cs",
        };

        foreach (var rel in requiredFiles)
        {
            var full = Path.Combine(FloraDir(), rel);
            Assert.True(File.Exists(full), $"Missing W3-M2 deliverable: {rel}");
            var lines = File.ReadAllLines(full).Length;
            Assert.True(lines <= 800, $"{rel} exceeded 800L limit ({lines}L).");
        }

        // SettingsWindow reorganized into the 6 unified categories with 同声传译 inside Category 2 (字幕与翻译) + SettingsMcpPanel & SettingsPairingPanel inside Category 5.
        var settingsDoc = XDocument.Load(Path.Combine(FloraDir(), "SettingsWindow.xaml"));
        var tabs = settingsDoc.Descendants(Wp + "TabItem").ToList();
        Assert.Equal(6, tabs.Count);
        Assert.Contains("SettingsMcpPanel", File.ReadAllText(Path.Combine(FloraDir(), "SettingsWindow.xaml")));
        Assert.Contains("SettingsPairingPanel", File.ReadAllText(Path.Combine(FloraDir(), "SettingsWindow.xaml")));
        Assert.Contains("SpeakOn", tabs[1].ToString());
    }

    [Fact]
    public void CtrlKCommandPalette_SearchesAllEntitiesAndQuickActions()
    {
        var mainCs = Read("MainWindow.xaml.cs");
        Assert.Contains("key == Key.K && mods == ModifierKeys.Control", mainCs);
        Assert.Contains("CommandPalette.Toggle()", mainCs);

        var paletteCs = Read("CommandPaletteOverlay.xaml.cs");
        Assert.Contains("AddQuickActionResults", paletteCs);
        Assert.Contains("AddSettingResults", paletteCs);
        Assert.Contains("AddMeetingResults", paletteCs);
        Assert.Contains("AddWeChatResults", paletteCs);
        Assert.Contains("AddTodoResults", paletteCs);
        Assert.Contains("AddMemoryResults", paletteCs);
    }

    [Fact]
    public void DetachedHostWindow_AndMainWindow_EnforceTierAPrivacyCoverage()
    {
        var detachedCs = Read("DetachedHostWindow.xaml.cs");
        Assert.Contains("model.FollowCaptureSetting(this, ApplyCapturable);", detachedCs);
        Assert.Contains("ReattachAndClose()", detachedCs);

        var mainCs = Read("MainWindow.xaml.cs");
        Assert.Contains("IsPrivacySensitiveView", mainCs);
        Assert.Contains("RecordsWorkspace.ViewModel.IsPrivacySensitive", mainCs);
        Assert.Contains("ActionsWorkspace.ViewModel.IsPrivacySensitive", mainCs);
        Assert.Contains("KnowledgeWorkspace.ViewModel.IsPrivacySensitive", mainCs);
        Assert.Contains("SourcesWorkspace.ViewModel.IsPrivacySensitive", mainCs);
        Assert.Contains("UpdateNavHighlight();\r\n        RefreshCapture();", mainCs.Replace("\n", "\r\n").Replace("\r\r\n", "\r\n"));
        Assert.Contains("RecordsWorkspace.ShowLibrary();\r\n        RefreshCapture();", mainCs.Replace("\n", "\r\n").Replace("\r\r\n", "\r\n"));

        var recVm = Read("ViewModels", "RecordsLiveViewModel.cs");
        Assert.Contains("PreMeetingMemoryCardVisible", recVm);
        Assert.Contains("ConsistencyRadarVisible", recVm);
        Assert.Contains("preMeetingMemoryCardVisible", recVm);
        Assert.Contains("consistencyRadarVisible", recVm);
    }

    [Fact]
    public void HighRoiWorkflows_CopyMd_OneStepVoiceEnroll_InlineDstDelete_AndCollapsedCoachDrawer()
    {
        var recAudio = Read("Workspaces", "RecordsLiveWorkspace.Audio.cs");
        Assert.Contains("一键复制 Markdown 纪要 (Ctrl+Shift+C)", recAudio);
        Assert.Contains("CopyMarkdownToClipboard()", recAudio);
        Assert.Contains("ShowExportToast(", recAudio);

        var recXaml = Read("Workspaces", "RecordsLiveWorkspace.xaml");
        Assert.Contains("ExportToastOpenFolderBtn", recXaml);
        Assert.Contains("lineInlineDstEditor", recXaml);
        Assert.Contains("DeleteInlineEdit_Click", recXaml);
        Assert.Contains("PopOutInspectorBtn", recXaml);

        var popupCs = Read("SpeakerRenamePopup.cs");
        Assert.Contains("同时记住 TA 的声纹（跨会议自动识别）", popupCs);
        Assert.Contains("model.EnrollVoice(", popupCs);

        var notesCs = Read("NotesWindow.xaml.cs");
        Assert.Contains("coachDrawerOpen = false;", notesCs);
        var coachXaml = Read("NotesWindow.xaml");
        Assert.Contains("CoachUnreadDot", coachXaml);
    }
}

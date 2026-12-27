using System.Text.RegularExpressions;

namespace Flora.Tests;

public sealed class Wave3MacAndroidParityTests
{
    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Flora.sln"))) return dir.FullName;
        throw new DirectoryNotFoundException("Cannot locate Flora.sln");
    }

    [Fact]
    public void Mac_UnifiedSixCategorySettings_Search_And_McpAuthorization()
    {
        var root = RepoRoot();
        var settingsCs = File.ReadAllText(Path.Combine(root, "src", "Flora.Mac", "SettingsWindow.cs"));
        Assert.Contains("SpeechGlossary = 0", settingsCs);
        Assert.Contains("Subtitles = 1", settingsCs);
        Assert.Contains("Meetings = 2", settingsCs);
        Assert.Contains("Speakers = 3", settingsCs);
        Assert.Contains("IntegrationSync = 4", settingsCs);
        Assert.Contains("General = 5", settingsCs);
        Assert.Contains("BuildSearchBar()", settingsCs);
        Assert.Contains("BuildInterpreting()", settingsCs);
        Assert.Contains("BuildMcpSection()", settingsCs);

        var searchCs = File.ReadAllText(Path.Combine(root, "src", "Flora.Mac", "SettingsWindow.Search.cs"));
        Assert.Contains("ApplySettingsSearch", searchCs);
        Assert.Contains("CollectSearchableText", searchCs);

        var mcpCs = File.ReadAllText(Path.Combine(root, "src", "Flora.Mac", "SettingsWindow.Mcp.cs"));
        Assert.Contains("MeetingAccess", mcpCs);
        Assert.Contains("ProjectMemoryAccess", mcpCs);
        Assert.Contains("MeetingMcp.BuildClientConfigJson", mcpCs);
    }

    [Fact]
    public void Mac_ScratchpadTierA_InlineEdit_CopyMarkdown_And_OneStepVoiceEnroll()
    {
        var root = RepoRoot();
        var scratchpad = File.ReadAllText(Path.Combine(root, "src", "Flora.Mac", "ScratchpadWindow.cs"));
        Assert.Contains("class ScratchpadWindow : FloatingWindow", scratchpad);

        var recordsAxaml = File.ReadAllText(Path.Combine(root, "src", "Flora.Mac", "RecordsWindow.axaml"));
        Assert.Contains("IsEditing", recordsAxaml);
        Assert.Contains("EditSrc", recordsAxaml);
        Assert.Contains("EditDst", recordsAxaml);
        Assert.Contains("InlineDeleteLine_Click", recordsAxaml);

        var recordsCs = File.ReadAllText(Path.Combine(root, "src", "Flora.Mac", "RecordsWindow.axaml.cs"));
        Assert.Contains("一键复制 Markdown 纪要", recordsCs);
        Assert.Contains("BeginInlineEdit(vm)", recordsCs);

        var speakerWin = File.ReadAllText(Path.Combine(root, "src", "Flora.Mac", "Dialogs", "SpeakerNameWindow.cs"));
        Assert.Contains("记住声纹（跨会议自动识别）", speakerWin);
        Assert.Contains("EnrollVoice", speakerWin);

        var palette = File.ReadAllText(Path.Combine(root, "src", "Flora.Mac", "Dialogs", "CommandPaletteWindow.cs"));
        Assert.Contains("CommandPaletteWindow", palette);
        Assert.Contains("App.Instance.OpenTodos", palette);
        Assert.DoesNotContain("\"打开待办中心\"), \"\", () => App.Instance.OpenRecords()", palette);

        var appAxamlCs = File.ReadAllText(Path.Combine(root, "src", "Flora.Mac", "App.axaml.cs"));
        Assert.Contains("public void OpenTodos()", appAxamlCs);
        Assert.Contains("TodoCenterWindow", appAxamlCs);
        Assert.Contains("FloatingWindow.RefreshAllCapturable()", appAxamlCs);
        Assert.Contains("meetingPrompt?.ApplyCapturable()", appAxamlCs);

        var floating = File.ReadAllText(Path.Combine(root, "src", "Flora.Mac", "FloatingWindow.cs"));
        Assert.Contains("RefreshAllCapturable", floating);
    }

    [Fact]
    public void Android_SessionDetailActivity_ConvertsNonDestructiveDialogsToBottomSheets()
    {
        var root = RepoRoot();
        var detailPath = Path.Combine(root, "src", "Flora.Android", "UI", "SessionDetailActivity.cs");
        var detail = File.ReadAllText(detailPath);
        var lineCount = detail.Split('\n').Length;
        Assert.True(lineCount < 3900, $"Expected SessionDetailActivity.cs to shrink well below 4293L baseline, got {lineCount}L");

        var alertCount = Regex.Matches(detail, @"\bnew\s+MaterialAlertDialogBuilder\b").Count;
        Assert.Equal(2, alertCount); // Only ConfirmDeleteLocalAudio & ConfirmDeleteLine remain centered AlertDialogs.
        Assert.Contains("ConfirmDeleteLocalAudio", detail);
        Assert.Contains("ConfirmDeleteLine", detail);
        Assert.Contains("SessionDetailSheets.", detail);
        Assert.Contains("SessionDetailEditSheets.", detail);
        Assert.Contains("session_export_copy_md", detail);

        var sheets = File.ReadAllText(Path.Combine(root, "src", "Flora.Android", "UI", "SessionDetailSheets.cs"));
        Assert.Contains("BottomSheetDialog", sheets);
        var editSheets = File.ReadAllText(Path.Combine(root, "src", "Flora.Android", "UI", "SessionDetailEditSheets.cs"));
        Assert.Contains("BottomSheetDialog", editSheets);
    }

    [Fact]
    public void Android_SettingsFragment_HasSearchAndSixUnifiedCategories()
    {
        var root = RepoRoot();
        var searchHelper = File.ReadAllText(Path.Combine(root, "src", "Flora.Android", "UI", "SettingsSearchHelper.cs"));
        Assert.Contains("SettingsSearchController", searchHelper);
        Assert.Contains("BuildEntries", searchHelper);

        var fragment = File.ReadAllText(Path.Combine(root, "src", "Flora.Android", "UI", "SettingsFragment.cs"));
        Assert.Contains("SettingsSearchController.Attach", fragment);
        Assert.Contains("settingsRecognitionPage", fragment);
        Assert.Contains("settingsSubtitlesPage", fragment);
        Assert.Contains("settingsMeetingPage", fragment);
        Assert.Contains("settingsSpeakersPage", fragment);
        Assert.Contains("settingsIntegrationPage", fragment);
        Assert.Contains("settingsGeneralPage", fragment);
    }
}

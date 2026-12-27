namespace Flora.Tests;

public sealed class Wave4CParityFeaturesTests
{
    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Flora.sln"))) return dir.FullName;
        throw new DirectoryNotFoundException("Cannot locate Flora.sln");
    }

    [Fact]
    public void MacParity_AlignsDarkContrastAndEnablesPlaybackRate()
    {
        var root = RepoRoot();
        var palette = File.ReadAllText(Path.Combine(root, "src", "Flora.Mac", "Palette.cs"));
        Assert.DoesNotContain("C(0x6E, 0x74, 0x88)", palette);
        Assert.Contains("C(0x8E, 0x95, 0xAC)", palette);
        Assert.Contains("ControlBorder", palette);
        Assert.Contains("OnPrimaryText", palette);

        var axaml = File.ReadAllText(Path.Combine(root, "src", "Flora.Mac", "App.axaml"));
        Assert.DoesNotContain("#6E7488", axaml);
        Assert.Contains("x:Key=\"OnAirBtnBg\"", axaml);
        Assert.Contains("x:Key=\"ControlBorder\"", axaml);
        Assert.Contains("x:Key=\"OnPrimaryText\"", axaml);

        var swift = File.ReadAllText(Path.Combine(root, "src", "Flora.Platform.Mac", "Native", "FloraMacPlayer.swift"));
        Assert.Contains("p.enableRate = true", swift);
        Assert.Contains("@_cdecl(\"hy_player_set_rate\")", swift);

        var native = File.ReadAllText(Path.Combine(root, "src", "Flora.Platform.Mac", "MacNative.cs"));
        Assert.Contains("hy_player_set_rate", native);

        var player = File.ReadAllText(Path.Combine(root, "src", "Flora.Platform.Mac", "Audio", "MacAudioPlayer.cs"));
        Assert.Contains("SupportedSpeeds", player);
        Assert.Contains("public float PlaybackRate", player);
    }

    [Fact]
    public void Wave4C_Features_ReadyBrief_LiveSearch_InboxFallback_MarkdownBundle()
    {
        var root = RepoRoot();
        var notesXaml = File.ReadAllText(Path.Combine(root, "src", "Flora", "NotesWindow.xaml"));
        Assert.Contains("x:Name=\"ReadyGroupBox\"", notesXaml);
        Assert.Contains("x:Name=\"ReadyBriefCard\"", notesXaml);
        Assert.Contains("x:Name=\"LiveSearchBar\"", notesXaml);
        Assert.Contains("x:Name=\"LiveStarFilterToggle\"", notesXaml);

        var notesCs = File.ReadAllText(Path.Combine(root, "src", "Flora", "NotesWindow.xaml.cs"));
        Assert.Contains("OpenLiveSearch()", notesCs);
        Assert.Contains("RenderReadyBrief()", notesCs);
        Assert.Contains("model.Store.MoveToGroup(liveId, chosenGroup)", notesCs);
        Assert.Contains("model.SetPendingCoachBackground(bgNotes)", notesCs);
        Assert.Contains("ProjectContext.Limit", notesCs);

        var coachCs = File.ReadAllText(Path.Combine(root, "src", "Flora.Core", "AppModelBase.Coach.cs"));
        Assert.Contains("pendingCoachBackground", coachCs);
        Assert.Contains("Settings.AutoCoachTarget == CoachTarget", coachCs);

        var inbox = File.ReadAllText(Path.Combine(root, "src", "Flora", "InboxController.cs"));
        Assert.Contains("QwenImport.IsAvailable()", inbox);
        Assert.Contains("IsRemote: false", inbox);
        Assert.Contains("WindowsMediaImport.Recognize(", inbox);
        Assert.Contains("while (model.IsListening)", inbox);

        var main = File.ReadAllText(Path.Combine(root, "src", "Flora", "MainWindow.xaml.cs"));
        var recAudio = File.ReadAllText(Path.Combine(root, "src", "Flora", "Workspaces", "RecordsLiveWorkspace.Audio.cs"));
        Assert.Contains("\"md-bundle\"", main);
        Assert.Contains("TranscriptExport.WriteMarkdown(fs, s, sessionFolder, speakerDisplay, videos, bundle: true)", main);
        Assert.Contains("MainWindow.ExportSessionFileAsync(format, dlg.FileName, s, model.Store.SessionFolder(s.Id), model.Settings.SpeakerDisplay, model.Store.Videos(s.Id))", recAudio);
        Assert.Contains("InvalidDataException", main);
        Assert.Contains("MeetingPanel?.OpenLiveSearch()", main);
    }

    [Fact]
    public void Wave3_MacParity_Shortcuts_CoachDrawer_And_InlineEdit()
    {
        var root = RepoRoot();
        var shortcuts = File.ReadAllText(Path.Combine(root, "src", "Flora.Mac", "RecordsWindow.Shortcuts.cs"));
        Assert.Contains("Key.F", shortcuts);
        Assert.Contains("Key.B", shortcuts);
        Assert.Contains("Key.K", shortcuts);
        Assert.Contains("Key.Space", shortcuts);
        Assert.Contains("Key.Left", shortcuts);
        Assert.Contains("Key.Right", shortcuts);
        Assert.Contains("CopyMarkdownSummaryAsync", shortcuts);

        var liveAxaml = File.ReadAllText(Path.Combine(root, "src", "Flora.Mac", "LivePanel.axaml"));
        Assert.Contains("x:Name=\"CoachDrawer\"", liveAxaml);
        Assert.Contains("x:Name=\"CoachToggleBtn\"", liveAxaml);
        Assert.Contains("x:Name=\"CoachUnreadDot\"", liveAxaml);

        var liveCoach = File.ReadAllText(Path.Combine(root, "src", "Flora.Mac", "LivePanel.Coach.cs"));
        Assert.Contains("Model.CoachChanged", liveCoach);
        Assert.Contains("Model.EnableCoach", liveCoach);
        Assert.Contains("CommandPaletteWindow.OpenPalette", liveCoach);
    }
}

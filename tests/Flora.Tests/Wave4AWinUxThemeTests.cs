using System.Xml.Linq;

namespace Flora.Tests;

public sealed class Wave4AWinUxThemeTests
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
    public void AppSettings_ClampsDesktopLayoutAndPlaybackPreferences()
    {
        Assert.Equal(200, AppSettings.ClampSidebarWidth(100));
        Assert.Equal(460, AppSettings.ClampSidebarWidth(800));
        Assert.Equal(268, AppSettings.ClampSidebarWidth(double.NaN));

        Assert.Equal(0.22, AppSettings.ClampSplitRatio(0.05));
        Assert.Equal(0.78, AppSettings.ClampSplitRatio(0.95));
        Assert.Equal(0.5, AppSettings.ClampSplitRatio(double.PositiveInfinity));

        Assert.Equal(0.75, AppSettings.ClampPlaybackRate(0.2));
        Assert.Equal(2.0, AppSettings.ClampPlaybackRate(4.0));
        Assert.Equal(1.0, AppSettings.ClampPlaybackRate(double.NaN));
    }

    [Fact]
    public void AppSettings_ClampWindowBounds_RecoversOffscreenSubtitleWindow()
    {
        // Saved on disconnected monitor at x=2500 when virtual desktop is 0..1920.
        var offscreen = new AppSettings.WindowBounds { Left = 2500, Top = 400, Width = 800, Height = 160 };
        var recovered = AppSettings.ClampWindowBounds(offscreen, 0, 0, 1920, 1080, 0, 0, 1920, 1040);
        Assert.InRange(recovered.Left, 0, 1920 - recovered.Width);
        Assert.InRange(recovered.Top, 0, 1040);

        // Saved inside secondary monitor still connected (virtual desktop spans -1920..1920).
        var validSecondary = new AppSettings.WindowBounds { Left = -1200, Top = 820, Width = 900, Height = 150 };
        var kept = AppSettings.ClampWindowBounds(validSecondary, -1920, 0, 3840, 1080, 0, 0, 1920, 1040);
        Assert.Equal(-1200, kept.Left);
        Assert.Equal(820, kept.Top);
        Assert.Equal(900, kept.Width);
    }

    [Fact]
    public void MainWindow_HasRecordsNavButton_NarrowWindowSidebarClamp_AndAudioSliderProtection()
    {
        var xaml = XDocument.Load(Path.Combine(FloraDir(), "MainWindow.xaml"));
        var navRail = xaml.Descendants(Wp + "Border").Single(e => (string?)e.Attribute(X + "Name") == "NavRail");
        var recordsBtn = navRail.Descendants(Wp + "Button").Single(e => (string?)e.Attribute(X + "Name") == "RecordsBtn");
        Assert.False(string.IsNullOrWhiteSpace((string?)recordsBtn.Attribute("ToolTip")));
        Assert.False(string.IsNullOrWhiteSpace((string?)recordsBtn.Attribute("AutomationProperties.Name")));

        var recordsXaml = XDocument.Load(Path.Combine(FloraDir(), "Workspaces", "RecordsLiveWorkspace.xaml"));
        var slider = recordsXaml.Descendants(Wp + "Slider").Single(e => (string?)e.Attribute(X + "Name") == "AudioSlider");
        Assert.Equal("100", (string?)slider.Attribute("MinWidth"));

        var dropOverlay = xaml.Descendants(Wp + "Border").Single(e => (string?)e.Attribute(X + "Name") == "DropOverlay");
        Assert.Equal("{DynamicResource ScrimBg}", (string?)dropOverlay.Attribute("Background"));

        var cs = Read("MainWindow.xaml.cs");
        Assert.Contains("ComputeEffectiveMaxSidebarWidth", cs);
        Assert.Contains("LeaveFollowup()", cs);
        Assert.Contains("followupReturnToLive", cs);

        var recCs = Read(Path.Combine("Workspaces", "RecordsLiveWorkspace.xaml.cs"));
        Assert.Contains("HandleEscape()", recCs);
        Assert.Contains("SnapshotLightboxWindow", Read(Path.Combine("Workspaces", "RecordsLiveWorkspace.Audio.cs")));
        Assert.DoesNotContain(".ShowDialog();", recCs);
    }

    [Fact]
    public void SettingsWindow_HasSearchBar_AndDirtyDraftGuards()
    {
        var xaml = Read("SettingsWindow.xaml");
        Assert.Contains("x:Name=\"SettingsSearchBox\"", xaml);
        Assert.Contains("x:Name=\"AiDirtyHint\"", xaml);
        Assert.Contains("x:Name=\"RemoteAsrDirtyHint\"", xaml);
        Assert.Contains("x:Name=\"SyncDirtyHint\"", xaml);
        Assert.Contains("x:Name=\"CloneKeyDirtyHint\"", xaml);

        var cs = Read("SettingsWindow.xaml.cs");
        Assert.Contains("HasUnsavedExplicitChanges", cs);
        Assert.Contains("ApplySettingsSearch()", cs);
        Assert.Contains("e.Cancel = true;", cs);
    }

    [Fact]
    public void ThemeAndDialogs_UseDynamicScrimAndCardShadow()
    {
        var theme = Read("Theme.cs");
        Assert.Contains("public static readonly SolidColorBrush ScrimBg", theme);
        Assert.Contains("public static readonly SolidColorBrush ControlBorder", theme);
        Assert.Contains("public static readonly SolidColorBrush OnPrimaryText", theme);
        Assert.Contains("public static readonly SolidColorBrush PrimaryBtnHover", theme);
        Assert.Contains("public static readonly SolidColorBrush OnAirBtnHover", theme);
        Assert.Contains("public static readonly SolidColorBrush DangerBtnBg", theme);
        Assert.Contains("public static readonly SolidColorBrush DangerBtnHover", theme);
        Assert.Contains("public static System.Windows.Media.Effects.DropShadowEffect CreateCardShadow", theme);
        Assert.Contains("Put(\"ScrimBg\", ScrimBg);", theme);
        Assert.Contains("Put(\"ControlBorder\", ControlBorder);", theme);
        Assert.Contains("Put(\"OnPrimaryText\", OnPrimaryText);", theme);

        var app = Read("App.xaml");
        Assert.Contains("x:Key=\"ScrimBg\"", app);
        Assert.Contains("x:Key=\"ControlBorder\"", app);
        Assert.Contains("x:Key=\"OnPrimaryText\"", app);

        foreach (var file in new[]
        {
            "Dialog.cs", "InsertLinesWindow.cs", "MergeSessionsWindow.cs",
            "TermFixWindow.cs", "UpdateWindow.cs", "MeetingPromptWindow.cs",
            "SpeakerRenamePopup.cs", "CommandPaletteOverlay.xaml.cs",
        })
        {
            var src = Read(file);
            Assert.Contains("Theme.CreateCardShadow(", src);
            Assert.DoesNotContain("Color.FromRgb(0x0D, 0x10, 0x20)", src);
        }

        Assert.True(File.Exists(Path.Combine(FloraDir(), "SnapshotLightboxWindow.cs")));
        var lightbox = Read("SnapshotLightboxWindow.cs");
        Assert.Contains("Theme.Ground", lightbox);
        Assert.Contains("Clipboard.SetImage", lightbox);
        Assert.Contains("OnCanvasWheel", lightbox);
    }

    [Fact]
    public void ReadingPanes_SupportsExternalSplitRatioPersistenceHooks()
    {
        var cs = Read("ReadingPanes.cs");
        Assert.Contains("public event Action<double>? SplitRatioChanged;", cs);
        Assert.Contains("public void SetSplitRatio(double ratio)", cs);
        Assert.Contains("AppSettings.ClampSplitRatio(ratio)", cs);

        var notes = Read("NotesWindow.xaml.cs");
        Assert.Contains("LivePanes.SetSplitRatio(model.Settings.LiveSplitRatio);", notes);
        Assert.Contains("internal bool HandleEscape()", notes);
    }
}

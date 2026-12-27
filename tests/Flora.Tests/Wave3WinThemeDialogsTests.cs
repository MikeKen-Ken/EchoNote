using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Flora.Tests;

public sealed class Wave3WinThemeDialogsTests
{
    private static readonly XNamespace Wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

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

    private static IEnumerable<string> FloraSourceFiles(string pattern)
    {
        var root = FloraDir();
        return Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories)
            .Where(p =>
            {
                var rel = Path.GetRelativePath(root, p);
                return !rel.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    && !rel.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            });
    }

    private static (byte R, byte G, byte B) ParseHex(string hex)
    {
        var clean = hex.Trim().TrimStart('#');
        if (clean.Length == 8) clean = clean[2..];
        Assert.Equal(6, clean.Length);
        return (
            byte.Parse(clean[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            byte.Parse(clean[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            byte.Parse(clean[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    }

    private static ((byte R, byte G, byte B) Dark, (byte R, byte G, byte B) Light) ParseThemeSetRgb(string themeCs, string brushName)
    {
        var pattern = $@"Set\(\s*{Regex.Escape(brushName)}\s*,\s*dark\s*\?\s*C\(\s*0x([0-9A-Fa-f]{{2}})\s*,\s*0x([0-9A-Fa-f]{{2}})\s*,\s*0x([0-9A-Fa-f]{{2}})\s*\)\s*:\s*C\(\s*0x([0-9A-Fa-f]{{2}})\s*,\s*0x([0-9A-Fa-f]{{2}})\s*,\s*0x([0-9A-Fa-f]{{2}})\s*\)\s*\);";
        var m = Regex.Match(themeCs, pattern);
        Assert.True(m.Success, $"Could not parse Set({brushName}, dark ? C(...) : C(...)) in Theme.cs.");
        byte Hex(int group) => byte.Parse(m.Groups[group].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return ((Hex(1), Hex(2), Hex(3)), (Hex(4), Hex(5), Hex(6)));
    }

    private static double RelativeLuminance((byte R, byte G, byte B) rgb)
    {
        static double Linear(byte channel)
        {
            double s = channel / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(rgb.R) + 0.7152 * Linear(rgb.G) + 0.0722 * Linear(rgb.B);
    }

    private static double WcagContrast((byte R, byte G, byte B) a, (byte R, byte G, byte B) b)
    {
        double la = RelativeLuminance(a);
        double lb = RelativeLuminance(b);
        double lighter = Math.Max(la, lb);
        double darker = Math.Min(la, lb);
        return (lighter + 0.05) / (darker + 0.05);
    }

    [Fact]
    public void FloraSourcesHaveZeroMessageBoxShowCallsAndUnifiedDialogApi()
    {
        var offenders = FloraSourceFiles("*.cs")
            .Where(path => File.ReadAllText(path).Contains("MessageBox.Show", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ToArray();
        Assert.Empty(offenders);

        var dialog = Read("Dialog.cs");
        Assert.Contains("public static void Info(Window? owner, string title, string message, string okText = \"确定\")", dialog);
        Assert.Contains("public static void Warn(Window? owner, string title, string message, string okText = \"确定\")", dialog);
        Assert.Contains("public static bool Confirm(Window? owner, string title, string message, string confirm = \"确定\", bool danger = false, bool defaultCancel = false)", dialog);
        Assert.Contains("public static bool? Choose(Window? owner, string title, string message, string primaryText, string secondaryText, bool primaryDanger = false, bool defaultCancel = false)", dialog);
        Assert.Contains("owner is { IsVisible: true, WindowState: not WindowState.Minimized } ? owner : null", dialog);
        Assert.Contains("bool focusCancel = showCancel && (dangerPrimary || defaultCancel);", dialog);
        Assert.Contains("IsDefault = !focusCancel", dialog);
        Assert.Contains("focusCancel && cancel != null ? cancel : ok", dialog);
        Assert.Contains("SetResourceReference(Border.BackgroundProperty, \"Surface\")", dialog);
        Assert.Contains("SetResourceReference(Border.BorderBrushProperty, \"Line\")", dialog);
        Assert.Contains("SetResourceReference(TextBlock.ForegroundProperty, \"Ink\")", dialog);
        Assert.Contains("SetResourceReference(TextBlock.ForegroundProperty, \"Muted\")", dialog);
        Assert.Contains("Tone.Warn => (\"\\uE7BA\", \"WarnBg\", \"WarnBorder\", \"Warn\")", dialog);
        Assert.Contains("Key.Escape", dialog);
        Assert.Contains("public static Window ForSnapshot(string title, string message, string confirm, bool danger)", dialog);

        // Verify all formerly MessageBox-using panels migrated to themed Dialog helpers and security/paid prompts default to Cancel.
        var timelinePanelCs = Read(Path.Combine("Workspaces", "Inspector", "TimelineTracePanel.xaml.cs"));
        Assert.Contains("Dialog.Confirm(Window.GetWindow(this), L.T(\"时间线与追问\"), confirm, L.T(\"发送\"), defaultCancel: true)", timelinePanelCs);
        var brief = Read(Path.Combine("Workspaces", "Inspector", "DevBriefInspectorPanel.xaml.cs"));
        Assert.Contains("Dialog.Confirm(Window.GetWindow(this), L.T(\"开发需求与任务清单\"),", brief);
        Assert.Contains("danger: true", brief);
        Assert.Contains("Dialog.Confirm(Window.GetWindow(this), L.T(\"开发需求与任务清单\"), prompt, L.T(\"发送\"), defaultCancel: true)", brief);
        var inbox = Read(Path.Combine("Workspaces", "Sources", "InboxPanel.xaml.cs"));
        Assert.Contains("Dialog.Warn(Window.GetWindow(this),", inbox);
        Assert.Contains("defaultCancel: true", inbox);
        Assert.Contains("danger: true", inbox);
        var phone = Read(Path.Combine("Workspaces", "Sources", "PhoneTransferPanel.xaml.cs"));
        Assert.Contains("Dialog.Warn(Window.GetWindow(this), L.T(\"手机直传\"),", phone);
        Assert.Contains("defaultCancel: true", phone);
        Assert.Contains("danger: true", phone);
        var wechat = Read("WeChatLauncher.cs");
        Assert.Contains("Dialog.Warn(", wechat);
        Assert.Contains("Dialog.Choose(", wechat);
        Assert.DoesNotContain("选择否可更换程序", wechat);
    }

    [Fact]
    public void DeadCodeSpeakInputWindowIsDeletedWithZeroReferences()
    {
        Assert.False(File.Exists(Path.Combine(FloraDir(), "SpeakInputWindow.cs")));
        var refs = FloraSourceFiles("*.cs")
            .Concat(FloraSourceFiles("*.xaml"))
            .Where(path => File.ReadAllText(path).Contains("SpeakInputWindow", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ToArray();
        Assert.Empty(refs);
    }

    [Fact]
    public void LegacyModalToolWindowsRetiredIntoEmbeddedWorkspacesAndDetachedHostWindow()
    {
        foreach (var retired in new[]
        {
            "AskMeetingWindow.cs", "ConversationTimelineWindow.xaml.cs", "DeveloperBriefWindow.xaml.cs",
            "InboxWindow.xaml.cs", "MediaImportWindow.cs", "ProjectMemoryWindow.xaml.cs",
            "ResearchWindow.xaml.cs", "ScratchpadWindow.cs", "SpeakersWindow.cs",
            "TodoCenterWindow.cs", "WeChatWindow.xaml.cs",
        })
        {
            Assert.False(File.Exists(Path.Combine(FloraDir(), retired)), $"{retired} should be retired");
        }

        var mainCs = Read("MainWindow.xaml.cs");
        Assert.DoesNotContain(".ShowDialog(", mainCs);
        Assert.Contains("OpenProjectMemory(", mainCs);
        Assert.Contains("OpenMediaImport(", mainCs);
        Assert.Contains("OpenSearchMeeting(id, \"\")", mainCs);

        var convCs = Read("MainWindow.Conversations.cs");
        Assert.DoesNotContain("new ProjectMemoryWindow(", convCs);

        var recCs = Read(Path.Combine("Workspaces", "RecordsLiveWorkspace.xaml.cs"));
        Assert.Contains("DetachedHostWindow", recCs);
        Assert.Contains("OpenInspector(", recCs);

        var mediaPanel = Read(Path.Combine("Workspaces", "Sources", "MediaImportPanel.xaml.cs"));
        Assert.Contains("public bool TryStartFile(string filePath)", mediaPanel);
        Assert.Contains("onImported?.Invoke(importedId);", mediaPanel);
    }

    [Fact]
    public void DarkThemeFaintTextAndOnAirButtonMeetWcagAaContrast()
    {
        var appDoc = XDocument.Load(Path.Combine(FloraDir(), "App.xaml"));
        var onAirBtnBrush = appDoc.Descendants(Wpf + "SolidColorBrush")
            .Single(e => (string?)e.Attribute(Xaml + "Key") == "OnAirBtnBg");
        var appOnAirBtnRgb = ParseHex((string)onAirBtnBrush.Attribute("Color")!);

        var onAirStyle = appDoc.Descendants(Wpf + "Style")
            .Single(e => (string?)e.Attribute(Xaml + "Key") == "OnAirBtn");
        var bgSetter = onAirStyle.Elements(Wpf + "Setter").Single(s => (string?)s.Attribute("Property") == "Background");
        var borderSetter = onAirStyle.Elements(Wpf + "Setter").Single(s => (string?)s.Attribute("Property") == "BorderBrush");
        Assert.Equal("{DynamicResource OnAirBtnBg}", (string?)bgSetter.Attribute("Value"));
        Assert.Equal("{DynamicResource OnAirBtnBg}", (string?)borderSetter.Attribute("Value"));

        var themeCs = Read("Theme.cs");
        Assert.Contains("public static readonly SolidColorBrush OnAirBtnBg", themeCs);
        Assert.Contains("Put(\"OnAirBtnBg\", OnAirBtnBg);", themeCs);

        var white = ((byte)0xFF, (byte)0xFF, (byte)0xFF);
        var (onAirBtnDark, onAirBtnLight) = ParseThemeSetRgb(themeCs, "OnAirBtnBg");
        var (grey2Dark, _) = ParseThemeSetRgb(themeCs, "Grey2");
        var (nightFaintDark, _) = ParseThemeSetRgb(themeCs, "NightFaint");
        var (fieldBgDark, _) = ParseThemeSetRgb(themeCs, "FieldBg");
        var (surfaceDark, _) = ParseThemeSetRgb(themeCs, "Surface");
        var (nightDark, _) = ParseThemeSetRgb(themeCs, "Night");
        var (nightRaisedDark, _) = ParseThemeSetRgb(themeCs, "NightRaised");

        Assert.Equal(onAirBtnLight, appOnAirBtnRgb);
        Assert.True(WcagContrast(white, appOnAirBtnRgb) >= 4.5,
            $"App.xaml OnAirBtnBg contrast with white was {WcagContrast(white, appOnAirBtnRgb):F2}:1 (< 4.5:1).");
        Assert.True(WcagContrast(white, onAirBtnLight) >= 4.5,
            $"Light OnAirBtnBg contrast with white was {WcagContrast(white, onAirBtnLight):F2}:1 (< 4.5:1).");
        Assert.True(WcagContrast(white, onAirBtnDark) >= 4.5,
            $"Dark OnAirBtnBg contrast with white was {WcagContrast(white, onAirBtnDark):F2}:1 (< 4.5:1).");
        Assert.True(WcagContrast(grey2Dark, fieldBgDark) >= 4.5,
            $"Dark Grey2 on FieldBg contrast was {WcagContrast(grey2Dark, fieldBgDark):F2}:1 (< 4.5:1).");
        Assert.True(WcagContrast(grey2Dark, surfaceDark) >= 4.5,
            $"Dark Grey2 on Surface contrast was {WcagContrast(grey2Dark, surfaceDark):F2}:1 (< 4.5:1).");
        Assert.True(WcagContrast(nightFaintDark, nightRaisedDark) >= 4.5,
            $"Dark NightFaint on NightRaised contrast was {WcagContrast(nightFaintDark, nightRaisedDark):F2}:1 (< 4.5:1).");
        Assert.True(WcagContrast(nightFaintDark, nightDark) >= 4.5,
            $"Dark NightFaint on Night contrast was {WcagContrast(nightFaintDark, nightDark):F2}:1 (< 4.5:1).");

        var (controlBorderDark, controlBorderLight) = ParseThemeSetRgb(themeCs, "ControlBorder");
        var (surfaceLight, _) = (ParseHex("#FFFFFF"), 0);
        var (fieldBgLight, _) = (ParseHex("#F7F8FB"), 0);
        Assert.True(WcagContrast(controlBorderLight, surfaceLight) >= 3.0);
        Assert.True(WcagContrast(controlBorderLight, fieldBgLight) >= 3.0);
        Assert.True(WcagContrast(controlBorderDark, surfaceDark) >= 3.0);
        Assert.True(WcagContrast(controlBorderDark, fieldBgDark) >= 3.0);

        for (var i = 1; i <= 6; i++)
        {
            var (spkDark, spkLight) = ParseThemeSetRgb(themeCs, $"Speaker{i}");
            Assert.True(WcagContrast(spkLight, surfaceLight) >= 4.5, $"Light Speaker{i} contrast < 4.5:1.");
            Assert.True(WcagContrast(spkDark, surfaceDark) >= 4.5, $"Dark Speaker{i} contrast < 4.5:1.");
        }
    }

    [Fact]
    public void CaptureHideFailureShowsPersistentWarningAndLivePanelHasAudioActivityIndicator()
    {
        foreach (var file in new[] { "SubtitleWindow.xaml.cs", "NotesWindow.xaml.cs" })
        {
            var cs = Read(file);
            var method = Regex.Match(cs, @"(?s)public void ApplyCapturable\(\)\s*\{(?<body>.*?)\r?\n    \}");
            Assert.True(method.Success, $"Could not locate ApplyCapturable() in {file}.");
            var body = method.Groups["body"].Value;
            Assert.Contains("bool hideFailed = hide && !applied;", body);
            Assert.Contains("Shared.Visibility = applied || hideFailed ? Visibility.Visible : Visibility.Collapsed;", body);
            Assert.Contains("Shared.Background = Theme.WarnBg;", body);
            Assert.Contains("Shared.BorderBrush = Theme.WarnBorder;", body);
            Assert.Contains("SharedText.Foreground = Theme.WarnText;", body);
            Assert.Contains("隐藏失败 · 共享中可见", body);
            Assert.Contains("Shared.Background = Theme.NightPill;", body);
            Assert.Contains("SharedText.Foreground = Theme.NightText;", body);
            Assert.Contains("对方看不到", body);
            Assert.Contains("共享中可见", body);
        }

        // NotesWindow.xaml: valid XML and dual-track PC + Mic RMS meter inside LiveActivityBars.
        var notesDoc = XDocument.Load(Path.Combine(FloraDir(), "NotesWindow.xaml"));
        var onAirPill = notesDoc.Descendants(Wpf + "Border")
            .Single(e => (string?)e.Attribute(Xaml + "Name") == "OnAirPill");
        Assert.Single(onAirPill.Descendants(Wpf + "Ellipse").Where(e => (string?)e.Attribute(Xaml + "Name") == "LiveDot"));
        var bars = onAirPill.Descendants(Wpf + "StackPanel")
            .Single(e => (string?)e.Attribute(Xaml + "Name") == "LiveActivityBars");
        Assert.Equal("Collapsed", (string?)bars.Attribute("Visibility"));
        Assert.Single(bars.Elements(Wpf + "Border").Where(e => (string?)e.Attribute(Xaml + "Name") == "PcLevelBar"));
        Assert.Single(bars.Elements(Wpf + "Border").Where(e => (string?)e.Attribute(Xaml + "Name") == "MicLevelBar"));

        // NotesWindow.xaml.cs: 16fps UI polling of lock-free CurrentAudioLevels and full lifecycle cleanup.
        var notesCs = Read("NotesWindow.xaml.cs");
        Assert.Contains("rmsPollTimer", notesCs);
        Assert.Contains("rmsPollTimer.Stop();", notesCs);
        Assert.Contains("PollAudioLevels();", notesCs);
        Assert.Contains("UpdateRmsMeterBars();", notesCs);
        Assert.Contains("ResetLiveActivity(showBars: false);", notesCs);
        Assert.Contains("CurrentAudioLevels", notesCs);
    }
}

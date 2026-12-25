using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Flora.Tests;

public class Wave3AndroidPolishTests
{
    private static readonly XNamespace Android = "http://schemas.android.com/apk/res/android";

    private static string AndroidProject()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var project = Path.Combine(dir.FullName, "src", "Flora.Android");
            if (File.Exists(Path.Combine(project, "Flora.Android.csproj"))) return project;
        }
        throw new DirectoryNotFoundException("Cannot locate src/Flora.Android in the checkout.");
    }

    private static string ReadAndroid(params string[] relative) =>
        File.ReadAllText(Path.Combine([AndroidProject(), .. relative]));

    private static string? AndroidId(XElement element)
    {
        var raw = (string?)element.Attribute(Android + "id");
        if (raw == null) return null;
        if (raw.StartsWith("@+id/", StringComparison.Ordinal)) return raw["@+id/".Length..];
        if (raw.StartsWith("@id/", StringComparison.Ordinal)) return raw["@id/".Length..];
        return raw;
    }

    [Fact]
    public void EdgeToEdgeHelperCombinesSystemBarsDisplayCutoutAndImeWithoutAccumulatingPadding()
    {
        var helperPath = Path.Combine(AndroidProject(), "Platform", "EdgeToEdgeHelper.cs");
        Assert.True(File.Exists(helperPath), "EdgeToEdgeHelper.cs must exist.");

        var cs = File.ReadAllText(helperPath);
        Assert.Contains("namespace Flora.App.Platform;", cs);
        Assert.Contains("public static void Apply(", cs);
        Assert.Contains("View root,", cs);
        Assert.Contains("View? topBar,", cs);
        Assert.Contains("View? scrollOrContent,", cs);
        Assert.Contains("View? bottomBar = null,", cs);
        Assert.Contains("bool handleIme = true", cs);
        Assert.Contains("IOnApplyWindowInsetsListener", cs);
        Assert.Contains("WindowInsetsCompat.Type.SystemBars() | WindowInsetsCompat.Type.DisplayCutout()", cs);
        Assert.Contains("WindowInsetsCompat.Type.Ime()", cs);
        Assert.Contains("Math.Max(bars.Bottom, imeBottom)", cs);
        Assert.Contains("PaddingLeft", cs);
        Assert.Contains("PaddingTop", cs);
        Assert.Contains("PaddingRight", cs);
        Assert.Contains("PaddingBottom", cs);
        Assert.Contains("bottomBarActive ? rootPadBottom : rootPadBottom + bottomInset", cs);
        Assert.Contains("ViewCompat.RequestApplyInsets(root);", cs);
    }

    [Fact]
    public void CloudSyncActivityUsesAdjustResizeStatusBarAndUnifiedEdgeToEdgeHelper()
    {
        var cs = ReadAndroid("UI", "CloudSyncActivity.cs");

        Assert.Contains("WindowSoftInputMode = SoftInput.AdjustResize", cs);
        Assert.Contains("AndroidTheme.ApplyStatusBar(this);", cs);
        Assert.Contains("EdgeToEdgeHelper.Apply(root, topBar, scroll, handleIme: true);", cs);
        Assert.DoesNotContain("class InsetListener", cs);
    }

    [Fact]
    public void FloatingSubtitleOverlayHasAccessibleSpaciousControlsPersistenceCollapsibleToolsAndBoundsClamp()
    {
        var cs = ReadAndroid("Platform", "FloatingSubtitleOverlay.cs");

        // Spacious touch targets (>= 34dp x 32dp) with accessibility ContentDescription.
        var minWMatch = Regex.Match(cs, @"private const int MinTouchWidthDp = (\d+);");
        var minHMatch = Regex.Match(cs, @"private const int MinTouchHeightDp = (\d+);");
        Assert.True(minWMatch.Success && int.Parse(minWMatch.Groups[1].Value) >= 34, "MinTouchWidthDp must be >= 34dp.");
        Assert.True(minHMatch.Success && int.Parse(minHMatch.Groups[1].Value) >= 32, "MinTouchHeightDp must be >= 32dp.");
        Assert.Contains("SetMinWidth(Dp(MinTouchWidthDp))", cs);
        Assert.Contains("SetMinHeight(Dp(MinTouchHeightDp))", cs);
        Assert.Contains("ContentDescription", cs);
        Assert.True(Regex.Matches(cs, @"\bContentDescription\s*=").Count >= 7,
            "All interactive overlay controls must set ContentDescription.");

        // 4 top controls + collapsible secondary adjustment strip (opacity / A- / A+).
        Assert.Contains("moreMiniBtn = MakeTopBtn(", cs);
        Assert.Contains("ToggleToolsRow", cs);
        Assert.Contains("toolsRow =", cs);
        Assert.Contains("opacityMiniBtn = MakeToolBtn(", cs);
        Assert.Contains("fontDownMiniBtn = MakeToolBtn(", cs);
        Assert.Contains("fontUpMiniBtn = MakeToolBtn(", cs);

        // ISharedPreferences persists position (x, y) & font offset only; AppSettings.OverlayOpacity is sole truth for opacity.
        Assert.Contains("ISharedPreferences", cs);
        Assert.Contains("flora_floating_overlay", cs);
        Assert.Contains("GetSharedPreferences(PrefsName, FileCreationMode.Private)", cs);
        Assert.Contains("SavePositionPreferences", cs);
        Assert.Contains("SaveFontPreferences", cs);
        Assert.Contains("LoadPreferences()", cs);
        Assert.Contains("PutInt(PrefKeyX", cs);
        Assert.Contains("PutInt(PrefKeyY", cs);
        Assert.Contains("PutFloat(PrefKeyFontOffset", cs);
        Assert.DoesNotContain("PrefKeyOpacity", cs);

        var loadPrefsMatch = Regex.Match(cs, @"(?s)private void LoadPreferences\(\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(loadPrefsMatch.Success, "Could not locate LoadPreferences().");
        Assert.DoesNotContain("OverlayOpacity =", loadPrefsMatch.Groups["body"].Value);

        var applyOpacityMatch = Regex.Match(cs, @"(?s)private void ApplyOpacity\(\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(applyOpacityMatch.Success, "Could not locate ApplyOpacity().");
        Assert.DoesNotContain("Edit()", applyOpacityMatch.Groups["body"].Value);
        Assert.DoesNotContain("Save", applyOpacityMatch.Groups["body"].Value);

        // Real layout change listener, API 30+ CurrentWindowMetrics safe bounds (minY = safeTop), and zombie window guard.
        Assert.Contains("IOnLayoutChangeListener", cs);
        Assert.Contains("AddOnLayoutChangeListener(", cs);
        Assert.Contains("RemoveOnLayoutChangeListener(", cs);
        Assert.Contains("OperatingSystem.IsAndroidVersionAtLeast(30)", cs);
        Assert.Contains("CurrentWindowMetrics", cs);
        Assert.Contains("WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout()", cs);
        Assert.Contains("var minY = safe.SafeTop;", cs);
        Assert.Contains("if (addedToWindow)", cs);
        Assert.Contains("windowManager.RemoveViewImmediate(createdShell);", cs);

        var showMatch = Regex.Match(cs, @"(?s)private void ShowOverlay\(\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(showMatch.Success, "Could not locate ShowOverlay().");
        var showBody = showMatch.Groups["body"].Value;
        var catchIdx = showBody.IndexOf("catch (Exception", StringComparison.Ordinal);
        var visChangedIdx = showBody.LastIndexOf("VisibilityChanged?.Invoke();", StringComparison.Ordinal);
        Assert.True(catchIdx > 0 && visChangedIdx > catchIdx,
            "VisibilityChanged?.Invoke() must run outside ShowOverlay()'s try/catch block.");

        // Screen bounds recalculation & clamping across configuration/orientation changes + lifecycle safety.
        Assert.Contains("IComponentCallbacks", cs);
        Assert.Contains("RegisterComponentCallbacks(", cs);
        Assert.Contains("UnregisterComponentCallbacks(", cs);
        Assert.Contains("OnConfigurationChanged(", cs);
        Assert.Contains("ApplyLayoutBounds(", cs);
        Assert.Contains("ComputeOverlayWidthPx(", cs);
        Assert.Contains("Math.Clamp(nextX, -maxX, maxX)", cs);
        Assert.Contains("Math.Clamp(nextY, 0, maxY)", cs);
        Assert.Contains("RemoveViewImmediate(", cs);
    }

    [Fact]
    public void PocketActivityUsesEdgeToEdgeAsyncPlaybackToggleMaterialDialogsCopyAndValidCompactLayout()
    {
        var cs = ReadAndroid("UI", "PocketActivity.cs");
        var mediaCs = ReadAndroid("UI", "PocketActivity.Media.cs");

        // Unified Edge-to-Edge + IME + status bar sync.
        Assert.Contains("AndroidTheme.ApplyStatusBar(this);", cs);
        Assert.Contains("EdgeToEdgeHelper.Apply(root, topBar, scroll, status, handleIme: true);", cs);
        Assert.DoesNotContain("class PocketInsets", cs);

        // MaterialAlertDialogBuilder replaces all legacy Android.App.AlertDialog.Builder calls across PocketActivity*.cs.
        var pocketFiles = Directory.GetFiles(Path.Combine(AndroidProject(), "UI"), "PocketActivity*.cs");
        Assert.True(pocketFiles.Length >= 2, "Expected PocketActivity partial files.");
        foreach (var file in pocketFiles)
        {
            var src = File.ReadAllText(file);
            Assert.DoesNotContain("Android.App.AlertDialog.Builder", src);
            Assert.DoesNotContain("new AlertDialog.Builder", src);
        }
        Assert.True(Regex.Matches(cs, @"new MaterialAlertDialogBuilder\(").Count >= 2,
            "Delete confirmation and ViewResult dialogs in PocketActivity.cs must use MaterialAlertDialogBuilder.");
        Assert.True(Regex.Matches(mediaCs, @"new MaterialAlertDialogBuilder\(").Count >= 3,
            "All 3 dialogs in PocketActivity.Media.cs must use MaterialAlertDialogBuilder.");

        // Non-blocking MediaPlayer.PrepareAsync() + play/pause toggle + SafeDisposePlayer.
        Assert.Contains("mp.PrepareAsync();", cs);
        Assert.DoesNotContain("player.Prepare();", cs);
        Assert.Contains("private string? playingPath;", cs);
        Assert.Contains("private bool isPlaying;", cs);
        Assert.Contains("player.Pause();", cs);
        Assert.Contains("player.Start();", cs);
        Assert.Contains("SafeDisposePlayer(", cs);

        // ViewResult dialog includes hardened clipboard Copy (size cap, try/catch, Android 13+ no duplicate toast).
        Assert.Contains("SetNeutralButton(L.T(\"复制\")", cs);
        Assert.Contains("CopyResultToClipboard(", cs);
        Assert.Contains("MaxClipboardChars", cs);
        Assert.Contains("ClipboardManager", cs);
        Assert.Contains("ClipData.NewPlainText(", cs);
        Assert.Contains("!OperatingSystem.IsAndroidVersionAtLeast(33)", cs);
        var copyMatch = Regex.Match(cs, @"(?s)private void CopyResultToClipboard\(string content\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(copyMatch.Success, "Could not locate CopyResultToClipboard().");
        var copyBody = copyMatch.Groups["body"].Value;
        Assert.Contains("string.IsNullOrEmpty(content)", copyBody);
        Assert.Contains("try", copyBody);
        Assert.Contains("catch (Exception", copyBody);

        // activity_pocket.xml must be valid XML, retain all existing IDs, and default hero recording widgets to gone.
        var layoutPath = Path.Combine(AndroidProject(), "Resources", "layout", "activity_pocket.xml");
        var doc = XDocument.Load(layoutPath);
        var root = doc.Root!;
        Assert.Equal("LinearLayout", root.Name.LocalName);
        Assert.Equal("pocketRoot", AndroidId(root));

        var allIds = root.DescendantsAndSelf().Select(AndroidId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var id in new[]
        {
            "pocketRoot",
            "pocketTopBar",
            "pocketBack",
            "pocketTitle",
            "pocketScroll",
            "pocketHero",
            "pocketMode",
            "pocketElapsed",
            "pocketHint",
            "pocketRecord",
            "pocketMediaBar",
            "pocketMediaSummary",
            "pocketCamera",
            "pocketImport",
            "pocketNote",
            "pocketTransfer",
            "pocketTarget",
            "pocketPair",
            "pocketAutomatic",
            "pocketSyncState",
            "pocketRevoke",
            "pocketLibrary",
            "pocketLibraryTitle",
            "pocketEmpty",
            "pocketRows",
            "pocketStatus",
        })
        {
            Assert.Contains(id, allIds);
        }

        foreach (var hiddenId in new[] { "pocketMode", "pocketElapsed", "pocketRecord" })
        {
            var el = root.Descendants().Single(e => AndroidId(e) == hiddenId);
            Assert.Equal("gone", (string?)el.Attribute(Android + "visibility"));
        }
    }

    [Fact]
    public void Wave3AndroidFilesAvoidHardcodedWhiteSurfaces()
    {
        var whiteSurface = new Regex(
            @"\b(?:SetBackgroundColor|SetCardBackgroundColor|SetColor|SetStroke|MakeRounded|BackgroundTintList)\b[^;]*?\bColor\s*\.\s*White\b");

        var helper = ReadAndroid("Platform", "EdgeToEdgeHelper.cs");
        var cloud = ReadAndroid("UI", "CloudSyncActivity.cs");
        var pocket = ReadAndroid("UI", "PocketActivity.cs");
        var pocketMedia = ReadAndroid("UI", "PocketActivity.Media.cs");
        var overlay = ReadAndroid("Platform", "FloatingSubtitleOverlay.cs");
        var pocketXml = ReadAndroid("Resources", "layout", "activity_pocket.xml");

        Assert.Empty(whiteSurface.Matches(helper));
        Assert.Empty(whiteSurface.Matches(cloud));
        Assert.Empty(whiteSurface.Matches(pocket));
        Assert.Empty(whiteSurface.Matches(pocketMedia));
        Assert.Empty(whiteSurface.Matches(overlay));

        Assert.DoesNotContain("Color.White", helper);
        Assert.DoesNotContain("Color.White", pocket);
        Assert.DoesNotContain("Color.White", pocketMedia);
        Assert.DoesNotContain("Color.White", overlay);
        Assert.DoesNotContain("#FFFFFF", pocketXml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@android:color/white", pocketXml, StringComparison.OrdinalIgnoreCase);
    }
}

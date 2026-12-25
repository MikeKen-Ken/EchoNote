using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Flora.Tests;

public class Wave3AndroidLiveDockTests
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

    private static double ParseDp(string? raw)
    {
        Assert.False(string.IsNullOrWhiteSpace(raw), "Expected a dp dimension attribute.");
        Assert.EndsWith("dp", raw!);
        return double.Parse(raw![..^2], CultureInfo.InvariantCulture);
    }

    [Fact]
    public void FragmentLiveActiveViewUsesTwoLayerHeaderAndBottomOneHandedDock()
    {
        var layoutPath = Path.Combine(AndroidProject(), "Resources", "layout", "fragment_live.xml");
        var doc = XDocument.Load(layoutPath);
        var root = doc.Root!;

        var activeView = root.Descendants().Single(e => AndroidId(e) == "liveActiveView");
        Assert.Equal("LinearLayout", activeView.Name.LocalName);
        Assert.Equal("vertical", (string?)activeView.Attribute(Android + "orientation"));

        var activeIds = activeView.DescendantsAndSelf()
            .Select(AndroidId)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

        // All legacy liveActiveView IDs plus new W3-AND-01 dock/back IDs must remain present.
        foreach (var id in new[]
        {
            "liveActiveView",
            "liveHeader",
            "liveBackToRecordsBtn",
            "liveOnAirPill",
            "liveDot",
            "liveStateText",
            "liveClockText",
            "liveOverlayBtn",
            "liveTranslatePill",
            "liveTranslateLabel",
            "liveTranslateSwitch",
            "liveMicSilencedBadge",
            "liveMicSilencedDot",
            "liveMicSilencedText",
            "liveEndBanner",
            "liveEndBannerText",
            "liveKeepGoingBtn",
            "liveEndNowBtn",
            "liveSubTabRow",
            "liveSubTabGroup",
            "liveTabLines",
            "liveTabFocus",
            "liveTabNotes",
            "liveNotesStateText",
            "liveFocusPane",
            "liveFocusStatus",
            "liveFocusAction",
            "liveFocusOff",
            "liveFocusSummary",
            "liveFocusDetails",
            "liveLinesPane",
            "liveLinesRecycler",
            "liveLinesEmptyHint",
            "liveNotesPane",
            "liveNotesContainer",
            "liveDraftBar",
            "liveDraftDot",
            "liveDraftWho",
            "liveDraftSrc",
            "liveDraftDst",
            "liveBottomDock",
            "liveBottomDockDivider",
            "liveCaptureBar",
            "liveSnapshotBtn",
            "liveVideoBtn",
            "liveGalleryBtn",
            "liveScratchpadBtn",
            "livePrimaryControlsRow",
            "liveMicBtn",
            "livePauseBtn",
            "liveStopBtn",
            "liveMoreCaptureBtn",
        })
        {
            Assert.Contains(id, activeIds);
        }

        // Top liveHeader must contain back-to-records, status pill, overlay & translate,
        // and must NOT contain primary thumb controls or capture bar.
        var header = activeView.Descendants().Single(e => AndroidId(e) == "liveHeader");
        var headerIds = header.Descendants().Select(AndroidId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        Assert.Contains("liveBackToRecordsBtn", headerIds);
        Assert.Contains("liveOnAirPill", headerIds);
        Assert.Contains("liveOverlayBtn", headerIds);
        Assert.Contains("liveTranslatePill", headerIds);
        Assert.Contains("liveTranslateSwitch", headerIds);
        Assert.DoesNotContain("livePauseBtn", headerIds);
        Assert.DoesNotContain("liveStopBtn", headerIds);
        Assert.DoesNotContain("liveMicBtn", headerIds);
        Assert.DoesNotContain("liveCaptureBar", headerIds);

        var backBtn = header.Descendants().Single(e => AndroidId(e) == "liveBackToRecordsBtn");
        Assert.True(ParseDp((string?)backBtn.Attribute(Android + "minWidth")) >= 40);
        Assert.True(ParseDp((string?)backBtn.Attribute(Android + "minHeight")) >= 40);

        // liveBottomDock must sit at the very bottom of liveActiveView (after main content and draft bar).
        var directChildren = activeView.Elements().ToList();
        var contentIndex = directChildren.FindIndex(e =>
            e.Name.LocalName == "FrameLayout" && e.Descendants().Any(d => AndroidId(d) == "liveLinesPane"));
        var draftIndex = directChildren.FindIndex(e => AndroidId(e) == "liveDraftBar");
        var dockIndex = directChildren.FindIndex(e => AndroidId(e) == "liveBottomDock");
        Assert.True(contentIndex >= 0, "Main content FrameLayout not found.");
        Assert.True(draftIndex > contentIndex, "liveDraftBar must appear below main content.");
        Assert.True(dockIndex > draftIndex, "liveBottomDock must appear below liveDraftBar.");
        Assert.Equal(directChildren.Count - 1, dockIndex);

        var dock = directChildren[dockIndex];
        Assert.Equal("@color/flora_night_raised", (string?)dock.Attribute(Android + "background"));
        var dockDivider = dock.Elements().First();
        Assert.Equal("liveBottomDockDivider", AndroidId(dockDivider));
        Assert.Equal("@color/flora_night_border", (string?)dockDivider.Attribute(Android + "background"));

        // Dock contains compact quick-capture bar (minHeight 38dp) and equal-weight >=44dp thumb controls.
        var dockIds = dock.Descendants().Select(AndroidId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var id in new[]
        {
            "liveCaptureBar",
            "liveSnapshotBtn",
            "liveVideoBtn",
            "liveGalleryBtn",
            "liveScratchpadBtn",
            "liveMicBtn",
            "livePauseBtn",
            "liveStopBtn",
        })
        {
            Assert.Contains(id, dockIds);
        }

        foreach (var captureId in new[] { "liveSnapshotBtn", "liveVideoBtn", "liveGalleryBtn", "liveScratchpadBtn" })
        {
            var el = dock.Descendants().Single(e => AndroidId(e) == captureId);
            Assert.Equal("38dp", (string?)el.Attribute(Android + "minHeight"));
        }

        var primaryRow = dock.Descendants().Single(e => AndroidId(e) == "livePrimaryControlsRow");
        var primaryOrder = primaryRow.Elements().Select(AndroidId).ToArray();
        Assert.Equal(new string?[] { "liveMicBtn", "livePauseBtn", "liveStopBtn", "liveMoreCaptureBtn" }, primaryOrder);
        foreach (var primaryBtn in primaryRow.Elements())
        {
            Assert.True(ParseDp((string?)primaryBtn.Attribute(Android + "minHeight")) >= 44);
        }
        var moreCaptureBtn = primaryRow.Elements().Single(e => AndroidId(e) == "liveMoreCaptureBtn");
        Assert.Equal("gone", (string?)moreCaptureBtn.Attribute(Android + "visibility"));
        Assert.True(ParseDp((string?)moreCaptureBtn.Attribute(Android + "minWidth")) >= 44);

        // All color attributes inside liveActiveView must use @color/flora_* semantic tokens or ?attr/*.
        foreach (var el in activeView.DescendantsAndSelf())
        {
            foreach (var attr in el.Attributes())
            {
                if (attr.Name.LocalName is "background" or "textColor" or "backgroundTint" or "strokeColor" or "tint")
                {
                    var val = attr.Value;
                    if (val.StartsWith("?attr/", StringComparison.Ordinal)) continue;
                    Assert.StartsWith("@color/flora_", val);
                }
            }
        }
    }

    [Fact]
    public void MainActivityHidesBottomNavInLiveChromeAppliesDisplayCutoutAndSupportsOpenRecordsFromLive()
    {
        var main = ReadAndroid("MainActivity.cs");

        var chromeMatch = Regex.Match(main, @"(?s)private void CoordinateChrome\(\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(chromeMatch.Success, "Could not locate CoordinateChrome in MainActivity.cs.");
        var chromeBody = chromeMatch.Groups["body"].Value;
        Assert.Contains("var darkLiveChrome = currentTabId == Resource.Id.nav_meeting && Model.IsListening;", chromeBody);
        Assert.Contains("if (bottomNav != null) bottomNav.Visibility = darkLiveChrome ? ViewStates.Gone : ViewStates.Visible;", chromeBody);
        Assert.Contains("if (bottomNavDivider != null) bottomNavDivider.Visibility = darkLiveChrome ? ViewStates.Gone : ViewStates.Visible;", chromeBody);
        Assert.Contains("insetsListener?.ApplyCurrentPadding(darkLiveChrome);", chromeBody);

        var listenerMatch = Regex.Match(main, @"(?s)private sealed class EdgeToEdgeInsetsListener\b(?<body>.*)\z");
        Assert.True(listenerMatch.Success, "Could not locate EdgeToEdgeInsetsListener in MainActivity.cs.");
        var listenerBody = listenerMatch.Groups["body"].Value;
        Assert.Contains("WindowInsetsCompat.Type.SystemBars() | WindowInsetsCompat.Type.DisplayCutout()", listenerBody);
        var tabPadMatch = Regex.Match(listenerBody, @"(?s)tabContainer\?\.SetPadding\((?<args>[^)]*)\);");
        Assert.True(tabPadMatch.Success, "Could not locate tabContainer?.SetPadding in EdgeToEdgeInsetsListener.");
        var tabPadArgs = tabPadMatch.Groups["args"].Value.Split(',').Select(s => s.Trim()).ToArray();
        Assert.Equal(4, tabPadArgs.Length);
        Assert.Equal("barLeft", tabPadArgs[0]);
        Assert.Equal("darkLiveChrome ? barTop : 0", tabPadArgs[1]);
        Assert.Equal("barRight", tabPadArgs[2]);
        Assert.Equal("0", tabPadArgs[3]);
        Assert.Contains("owner.DispatchLiveBottomInset(darkLiveChrome ? barBottom : 0);", listenerBody);

        // Seamless bottom dock inset handoff avoids a two-tone seam above the system gesture bar.
        Assert.Contains("internal int LiveBottomInset { get; private set; }", main);
        var dispatchMatch = Regex.Match(main, @"(?s)private void DispatchLiveBottomInset\(int bottomPx\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(dispatchMatch.Success, "Could not locate DispatchLiveBottomInset in MainActivity.cs.");
        var dispatchBody = dispatchMatch.Groups["body"].Value;
        Assert.Contains("LiveBottomInset = bottomPx;", dispatchBody);
        Assert.Contains("live.ApplyBottomInset(bottomPx);", dispatchBody);

        var openRecordsMatch = Regex.Match(main, @"(?s)internal void OpenRecordsFromLive\(\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(openRecordsMatch.Success, "Could not locate OpenRecordsFromLive in MainActivity.cs.");
        var openRecordsBody = openRecordsMatch.Groups["body"].Value;
        Assert.Contains("SelectTab(Resource.Id.nav_records);", openRecordsBody);
        Assert.Contains("ShowTab(Resource.Id.nav_records);", openRecordsBody);
        Assert.Contains("CoordinateChrome();", openRecordsBody);
        Assert.DoesNotContain("StopMeeting", openRecordsBody);
        Assert.DoesNotContain("TogglePaused", openRecordsBody);
    }

    [Fact]
    public void LiveFragmentRefreshesCaptureAndBackLocalizationPreservesNotesDirtyAndAvoidsFixedWhite()
    {
        var live = ReadAndroid("UI", "LiveFragment.cs");
        var main = ReadAndroid("MainActivity.cs");

        // Back button & capture buttons are bound as fields, wired cleanly, and cleared in OnDestroyView.
        Assert.Contains("private ImageButton? liveBackToRecordsBtn;", live);
        Assert.Contains("private TextView? liveVideoBtn;", live);
        Assert.Contains("private TextView? liveGalleryBtn;", live);
        Assert.Contains("liveBackToRecordsBtn = root.FindViewById<ImageButton>(Resource.Id.liveBackToRecordsBtn);", live);
        Assert.Contains("liveVideoBtn = root.FindViewById<TextView>(Resource.Id.liveVideoBtn);", live);
        Assert.Contains("liveGalleryBtn = root.FindViewById<TextView>(Resource.Id.liveGalleryBtn);", live);
        Assert.Contains("(Activity as MainActivity)?.OpenRecordsFromLive();", live);
        Assert.Contains("liveBackToRecordsBtn = null;", live);
        Assert.Contains("liveVideoBtn = null;", live);
        Assert.Contains("liveGalleryBtn = null;", live);

        // RenderActiveState updates back button a11y label and invokes RenderLiveActionButtons.
        var activeMatch = Regex.Match(live, @"(?s)private void RenderActiveState\(\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(activeMatch.Success, "Could not locate RenderActiveState in LiveFragment.cs.");
        var activeBody = activeMatch.Groups["body"].Value;
        Assert.Contains("liveBackToRecordsBtn.ContentDescription", activeBody);
        Assert.Contains("RenderLiveActionButtons();", activeBody);

        // RenderLiveActionButtons refreshes liveSnapshotBtn, liveVideoBtn, liveGalleryBtn, and liveScratchpadBtn
        // text & ContentDescription on every active render and language switch.
        var actionBtnsMatch = Regex.Match(live, @"(?s)private void RenderLiveActionButtons\(\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(actionBtnsMatch.Success, "Could not locate RenderLiveActionButtons in LiveFragment.cs.");
        var actionBody = actionBtnsMatch.Groups["body"].Value;
        Assert.Contains("liveSnapshotBtn.Text =", actionBody);
        Assert.Contains("liveSnapshotBtn.ContentDescription =", actionBody);
        Assert.Contains("liveVideoBtn.Text =", actionBody);
        Assert.Contains("liveVideoBtn.ContentDescription =", actionBody);
        Assert.Contains("L.T(\"录像\")", actionBody);
        Assert.Contains("liveGalleryBtn.Text =", actionBody);
        Assert.Contains("liveGalleryBtn.ContentDescription =", actionBody);
        Assert.Contains("L.T(\"相册\")", actionBody);
        Assert.Contains("liveScratchpadBtn.Text =", actionBody);
        Assert.Contains("liveScratchpadBtn.ContentDescription =", actionBody);

        // RefreshLocalization routes through SyncAll() so language switches refresh active state immediately.
        var refreshMatch = Regex.Match(live, @"(?s)public void RefreshLocalization\(\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(refreshMatch.Success, "Could not locate RefreshLocalization in LiveFragment.cs.");
        Assert.Contains("SyncAll();", refreshMatch.Groups["body"].Value);

        // Wave 1 notesDirty / renderKey guard preserved intact.
        Assert.Contains("private bool notesDirty = true;", live);
        Assert.Contains("private string? lastNotesRenderKey;", live);
        Assert.Contains("if (tab == LiveTab.Notes && notesDirty)", live);
        var renderNotesMatch = Regex.Match(live, @"(?s)private void RenderNotes\(\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(renderNotesMatch.Success, "Could not locate RenderNotes in LiveFragment.cs.");
        var notesBody = renderNotesMatch.Groups["body"].Value;
        Assert.Contains("if (selectedTab != LiveTab.Notes)", notesBody);
        Assert.Contains("notesDirty = true;", notesBody);
        Assert.Contains("if (string.Equals(renderKey, lastNotesRenderKey, StringComparison.Ordinal))", notesBody);

        // Theme compliance: zero hardcoded Color.White backgrounds/strokes/tints.
        var whiteBackground = new Regex(
            @"\b(?:SetBackgroundColor|SetCardBackgroundColor|SetColor|SetStroke|MakeRounded|BackgroundTintList)\b[^;]*?\bColor\s*\.\s*White\b");
        Assert.Empty(whiteBackground.Matches(live));
        Assert.Empty(whiteBackground.Matches(main));
    }

    [Fact]
    public void LiveFragmentSupportsCompactLandscapeDensityAndSeamlessBottomDockInset()
    {
        var live = ReadAndroid("UI", "LiveFragment.cs");

        // OnViewCreated and OnConfigurationChanged keep orientation density and bottom inset synced.
        var onViewCreatedMatch = Regex.Match(live, @"(?s)public override void OnViewCreated\([^)]*\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(onViewCreatedMatch.Success, "Could not locate OnViewCreated in LiveFragment.cs.");
        var onViewCreatedBody = onViewCreatedMatch.Groups["body"].Value;
        Assert.Contains("ApplyOrientationDensity();", onViewCreatedBody);
        Assert.Contains("ApplyBottomInset((Activity as MainActivity)?.LiveBottomInset ?? 0);", onViewCreatedBody);

        var onConfigMatch = Regex.Match(live, @"(?s)public override void OnConfigurationChanged\(Configuration newConfig\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(onConfigMatch.Success, "Could not locate OnConfigurationChanged in LiveFragment.cs.");
        Assert.Contains("ApplyOrientationDensity(newConfig);", onConfigMatch.Groups["body"].Value);

        // ApplyOrientationDensity detects landscape / short-height screens, tightens header/tabs/dock,
        // collapses secondary capture bar behind liveMoreCaptureBtn, and clamps draft lines to 1 in compact mode.
        var densityMatch = Regex.Match(live, @"(?s)private void ApplyOrientationDensity\(Configuration\? config = null\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(densityMatch.Success, "Could not locate ApplyOrientationDensity in LiveFragment.cs.");
        var densityBody = densityMatch.Groups["body"].Value;
        Assert.Contains("Android.Content.Res.Orientation.Landscape", densityBody);
        Assert.Contains("config.ScreenHeightDp < 500", densityBody);
        Assert.Contains("liveHeader?.SetPadding(", densityBody);
        Assert.Contains("liveSubTabRow?.SetPadding(", densityBody);
        Assert.Contains("livePrimaryControlsRow?.SetPadding(", densityBody);
        Assert.Contains("tv.SetMaxLines(1);", densityBody);
        Assert.Contains("tv.Ellipsize = TextUtils.TruncateAt.End;", densityBody);
        Assert.Contains("tv.SetMaxLines(int.MaxValue);", densityBody);
        Assert.Contains("ApplyBottomDockPadding();", densityBody);
        Assert.Contains("RenderCaptureBarVisibility();", densityBody);

        // liveMoreCaptureBtn toggles liveCaptureBar in compact landscape and stays hidden in portrait.
        var captureVisMatch = Regex.Match(live, @"(?s)private void RenderCaptureBarVisibility\(\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(captureVisMatch.Success, "Could not locate RenderCaptureBarVisibility in LiveFragment.cs.");
        var captureVisBody = captureVisMatch.Groups["body"].Value;
        Assert.Contains("var showCapture = !compactLandscape || landscapeCaptureExpanded;", captureVisBody);
        Assert.Contains("liveMoreCaptureBtn.Visibility = compactLandscape ? ViewStates.Visible : ViewStates.Gone;", captureVisBody);
        Assert.Contains("liveMoreCaptureBtn.ContentDescription =", captureVisBody);

        // Non-accumulating bottom dock inset uses captured base padding + liveBottomInsetPx.
        Assert.Contains("dockBasePadBottom = liveBottomDock.PaddingBottom;", live);
        var applyInsetMatch = Regex.Match(live, @"(?s)internal void ApplyBottomInset\(int bottomPx\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(applyInsetMatch.Success, "Could not locate ApplyBottomInset in LiveFragment.cs.");
        Assert.Contains("liveBottomInsetPx = Math.Max(0, bottomPx);", applyInsetMatch.Groups["body"].Value);
        Assert.Contains("ApplyBottomDockPadding();", applyInsetMatch.Groups["body"].Value);

        var dockPadMatch = Regex.Match(live, @"(?s)private void ApplyBottomDockPadding\(\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(dockPadMatch.Success, "Could not locate ApplyBottomDockPadding in LiveFragment.cs.");
        Assert.Contains("dockBasePadBottom + liveBottomInsetPx", dockPadMatch.Groups["body"].Value);
    }
}

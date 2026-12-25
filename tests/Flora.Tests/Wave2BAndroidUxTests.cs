using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Flora.Tests;

public class Wave2BAndroidUxTests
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
    public void SessionDetailAudioBarIsPersistentBottomRootChildWithTransportAndSpeedControls()
    {
        var layoutPath = Path.Combine(AndroidProject(), "Resources", "layout", "activity_session_detail.xml");
        var doc = XDocument.Load(layoutPath);
        var root = doc.Root!;
        Assert.Equal("LinearLayout", root.Name.LocalName);
        Assert.Equal("detailRoot", AndroidId(root));

        var directChildren = root.Elements().ToList();
        var divider = directChildren.Single(e => AndroidId(e) == "detailAudioDivider");
        var audioBar = directChildren.Single(e => AndroidId(e) == "detailAudioBar");

        // Must sit at the bottom of the root container (after the Notes/Transcript FrameLayout),
        // not inside detailLinesPane, so playback persists across both tabs.
        var linesPane = root.Descendants().Single(e => AndroidId(e) == "detailLinesPane");
        Assert.DoesNotContain(linesPane.Descendants(), e => AndroidId(e) is "detailAudioBar" or "detailAudioDivider");

        var contentFrameIndex = directChildren.FindIndex(e => e.Name.LocalName == "FrameLayout" && e.Descendants().Any(d => AndroidId(d) == "detailLinesPane"));
        var dividerIndex = directChildren.IndexOf(divider);
        var barIndex = directChildren.IndexOf(audioBar);
        Assert.True(contentFrameIndex >= 0, "Main content FrameLayout not found.");
        Assert.True(dividerIndex > contentFrameIndex, "detailAudioDivider must come after the main content FrameLayout.");
        Assert.Equal(dividerIndex + 1, barIndex);
        Assert.Equal(directChildren.Count - 1, barIndex);

        // Required compact controls inside detailAudioBar.
        var barDescendantIds = audioBar.Descendants().Select(AndroidId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var id in new[]
        {
            "detailAudioPlayBtn",
            "detailAudioSeekBar",
            "detailAudioTimeText",
            "detailAudioBackBtn",
            "detailAudioFwdBtn",
            "detailAudioSpeedBtn",
            "detailAudioDeleteBtn",
        })
        {
            Assert.Contains(id, barDescendantIds);
        }

        // All colors in the persistent audio bar and divider must use @color/flora_* semantic tokens.
        foreach (var el in audioBar.DescendantsAndSelf().Append(divider))
        {
            foreach (var attr in el.Attributes())
            {
                if (attr.Name.LocalName is "background" or "textColor")
                {
                    var val = attr.Value;
                    if (val.StartsWith("?attr/", StringComparison.Ordinal)) continue;
                    Assert.StartsWith("@color/flora_", val);
                }
            }
        }
    }

    [Fact]
    public void SessionDetailActivitySupportsPlaybackSpeedPausedGuardDeltaSeekAndLocalPlayingFollow()
    {
        var cs = ReadAndroid("UI", "SessionDetailActivity.cs");

        // Wave 1 PrepareAsync safe state machine invariants preserved.
        Assert.Contains("private volatile bool audioPlayerPrepared;", cs);
        Assert.Contains("mp.PrepareAsync();", cs);
        Assert.Contains("SafeDisposePlayer(", cs);

        // Bottom navigation bar inset adaptation for persistent audioBar.
        Assert.Contains("new DetailInsetsListener(", cs);
        Assert.Contains("View? audioBar)", cs);
        Assert.Contains("audioBar?.SetPadding(audioPadLeft + lastLeft, audioPadTop, audioPadRight + lastRight, audioPadBottom + lastBottom);", cs);
        Assert.Contains("insetsListener?.Reapply();", cs);

        // Speed cycle 1x -> 1.25x -> 1.5x -> 2x -> 0.75x and default 1.0f.
        Assert.Contains("AudioPlaybackRates = [1.0f, 1.25f, 1.5f, 2.0f, 0.75f];", cs);
        Assert.Contains("private float audioPlaybackRate = 1.0f;", cs);
        Assert.Contains("private float appliedPlaybackRate = 1.0f;", cs);
        Assert.Contains("CycleAudioPlaybackRate()", cs);

        // ApplyAudioPlaybackRate never calls setPlaybackParams when not actively playing, avoids CS8601,
        // and rolls back audioPlaybackRate to appliedPlaybackRate on failure.
        var applyRateMatch = Regex.Match(cs, @"(?s)private void ApplyAudioPlaybackRate\(MediaPlayer mp\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(applyRateMatch.Success, "Could not locate ApplyAudioPlaybackRate method.");
        var applyBody = applyRateMatch.Groups["body"].Value;
        Assert.Contains("try", applyBody);
        Assert.Contains("catch", applyBody);
        Assert.Contains("if (!mp.IsPlaying || audioPlaybackCompleted) return;", applyBody);
        Assert.Contains("mp.PlaybackParams = playbackParams.SetSpeed(audioPlaybackRate) ?? playbackParams;", applyBody);
        Assert.Contains("appliedPlaybackRate = audioPlaybackRate;", applyBody);
        Assert.Contains("audioPlaybackRate = appliedPlaybackRate;", applyBody);

        // Prepared only applies playback rate after mp.Start() when wantPlay && isStarted (never in paused prepare).
        var preparedMatch = Regex.Match(cs, @"(?s)mp\.Prepared \+= \(_, _\) =>(?<body>.*?)mp\.SeekComplete \+=");
        Assert.True(preparedMatch.Success, "Could not locate mp.Prepared handler.");
        var preparedBody = preparedMatch.Groups["body"].Value;
        Assert.Single(Regex.Matches(preparedBody, @"ApplyAudioPlaybackRate\(mp\);"));
        Assert.True(preparedBody.IndexOf("ApplyAudioPlaybackRate(mp);", StringComparison.Ordinal)
            > preparedBody.IndexOf("mp.Start();", StringComparison.Ordinal));

        // Starting/resuming playback unconditionally applies playback rate (including switching back to 1.0f).
        var toggleMatch = Regex.Match(cs, @"(?s)private void ToggleAudioPlayback\(\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(toggleMatch.Success, "Could not locate ToggleAudioPlayback method.");
        var toggleBody = toggleMatch.Groups["body"].Value;
        Assert.Contains("ApplyAudioPlaybackRate(audioPlayer);", toggleBody);
        Assert.DoesNotContain("audioPlaybackRate - 1.0f", toggleBody);

        var playFromMatch = Regex.Match(cs, @"(?s)private void PlayAudioFrom\(double seconds\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(playFromMatch.Success, "Could not locate PlayAudioFrom method.");
        var playFromBody = playFromMatch.Groups["body"].Value;
        Assert.Contains("ApplyAudioPlaybackRate(audioPlayer);", playFromBody);
        Assert.DoesNotContain("audioPlaybackRate - 1.0f", playFromBody);

        // -10s / +10s delta seek safely clamps to [0, duration], tracks pendingSeekSeq, and updates UI.
        Assert.Contains("SeekAudioByDeltaMs(-AudioSeekStepMs)", cs);
        Assert.Contains("SeekAudioByDeltaMs(AudioSeekStepMs)", cs);
        Assert.Contains("private int pendingSeekSeq;", cs);
        Assert.Contains("private int completedSeekSeq;", cs);
        var seekPlayerMatch = Regex.Match(cs, @"(?s)private void SeekPlayerTo\(MediaPlayer mp, int targetMs\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(seekPlayerMatch.Success, "Could not locate SeekPlayerTo method.");
        Assert.Contains("pendingSeekSeq++;", seekPlayerMatch.Groups["body"].Value);
        Assert.Contains("mp.SeekTo(targetMs);", seekPlayerMatch.Groups["body"].Value);

        var seekCompleteMatch = Regex.Match(cs, @"(?s)mp\.SeekComplete \+= \(_, _\) =>(?<body>.*?)mp\.Completion \+=");
        Assert.True(seekCompleteMatch.Success, "Could not locate mp.SeekComplete handler.");
        Assert.Contains("completedSeekSeq >= pendingSeekSeq", seekCompleteMatch.Groups["body"].Value);

        var deltaSeekMatch = Regex.Match(cs, @"(?s)private void SeekAudioByDeltaMs\(int deltaMs\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(deltaSeekMatch.Success, "Could not locate SeekAudioByDeltaMs method.");
        var deltaBody = deltaSeekMatch.Groups["body"].Value;
        Assert.Contains("Math.Clamp(", deltaBody);
        Assert.Contains("SeekPlayerTo(audioPlayer, targetMs);", deltaBody);
        Assert.Contains("UpdateAudioBarUi(", deltaBody);

        // Highlight refresh always runs AFTER BuildLineItems + linesAdapter.Submit(items), and stale IDs are cleared on Submit.
        var renderLinesMatch = Regex.Match(cs, @"(?s)private void RenderLines\(Session session\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(renderLinesMatch.Success, "Could not locate RenderLines method.");
        var renderLinesBody = renderLinesMatch.Groups["body"].Value;
        Assert.Contains("RefreshAudioBar(updateUi: false);", renderLinesBody);
        Assert.True(renderLinesBody.IndexOf("UpdateAudioBarUi();", StringComparison.Ordinal)
            > renderLinesBody.IndexOf("linesAdapter.Submit(items);", StringComparison.Ordinal));

        var probeResultMatch = Regex.Match(cs, @"(?s)private void ApplyAudioProbeResult\(string\? path, int durationMs\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(probeResultMatch.Success, "Could not locate ApplyAudioProbeResult method.");
        var probeBody = probeResultMatch.Groups["body"].Value;
        Assert.True(probeBody.IndexOf("UpdateAudioBarUi();", StringComparison.Ordinal)
            > probeBody.IndexOf("linesAdapter?.Submit(items);", StringComparison.Ordinal));

        var submitMatch = Regex.Match(cs, @"(?s)public void Submit\(List<DetailLineItem> next\)\s*\{(?<body>.*?)\r?\n        \}");
        Assert.True(submitMatch.Success, "Could not locate DetailLineAdapter.Submit method.");
        var submitBody = submitMatch.Groups["body"].Value;
        Assert.Contains("!idToPosition.ContainsKey(activePlayingLineId)", submitBody);
        Assert.Contains("activePlayingLineId = null;", submitBody);

        // SelectTab reads ActivePlayingLinePosition inside Post callback (never captures stale index).
        var selectTabMatch = Regex.Match(cs, @"(?s)private void SelectTab\(bool notes, bool byUser\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(selectTabMatch.Success, "Could not locate SelectTab method.");
        var selectTabBody = selectTabMatch.Groups["body"].Value;
        var postIdx = selectTabBody.IndexOf("linesRecycler?.Post(", StringComparison.Ordinal);
        var activePosIdx = selectTabBody.IndexOf("ActivePlayingLinePosition", StringComparison.Ordinal);
        Assert.True(postIdx >= 0 && activePosIdx > postIdx, "SelectTab must read ActivePlayingLinePosition inside Post callback.");

        // Active playing line highlight & binary-search follow with local NotifyItemChanged only.
        Assert.Contains("private string? activePlayingLineId;", cs);
        Assert.Contains("private string? locatedLineId;", cs);
        Assert.Contains("Resource.Color.flora_primary_soft", cs);
        Assert.Contains("FindPlayingLineIndex(", cs);
        Assert.Contains("posMs / 1000.0", cs);
        Assert.Contains("ScrollStateDragging", cs);
        Assert.Contains("audioFollowPausedByUser = true;", cs);
        Assert.Contains("audioFollowPausedByUser = false;", cs);
        Assert.Contains("SmoothScrollToPosition(", cs);

        var setPlayingMatch = Regex.Match(cs, @"(?s)public bool TrySetActivePlayingLine\(string\? lineId, out int newPosition\)\s*\{(?<body>.*?)\r?\n        \}");
        Assert.True(setPlayingMatch.Success, "Could not locate TrySetActivePlayingLine method.");
        var setPlayingBody = setPlayingMatch.Groups["body"].Value;
        Assert.Contains("NotifyItemChanged(oldPos);", setPlayingBody);
        Assert.Contains("NotifyItemChanged(newPosition);", setPlayingBody);
        Assert.DoesNotContain("NotifyDataSetChanged", setPlayingBody);
        Assert.DoesNotContain("NotifyItemRangeChanged", setPlayingBody);
    }

    [Fact]
    public void RecordsFragmentLongPressOpensSafeActionMenuInsteadOfDirectDeleteAndAvoidsFixedWhite()
    {
        var records = ReadAndroid("UI", "RecordsFragment.cs");
        var detail = ReadAndroid("UI", "SessionDetailActivity.cs");

        // SetupRecycler must route long-press through OnSessionCardLongPressed rather than ShowDeleteSessionDialog directly.
        var setupRecyclerMatch = Regex.Match(records, @"(?s)private void SetupRecycler\(\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(setupRecyclerMatch.Success, "Could not locate SetupRecycler in RecordsFragment.");
        var setupBody = setupRecyclerMatch.Groups["body"].Value;
        Assert.Contains("OnSessionCardLongPressed", setupBody);
        Assert.DoesNotContain("ShowDeleteSessionDialog", setupBody);

        // Long-press quick-action menu uses MaterialAlertDialogBuilder with safe actions and delete kept last behind confirmation.
        var menuMatch = Regex.Match(records, @"(?s)private void ShowSessionLongPressMenu\(Session session\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(menuMatch.Success, "Could not locate ShowSessionLongPressMenu in RecordsFragment.");
        var menuBody = menuMatch.Groups["body"].Value;
        Assert.Contains("new MaterialAlertDialogBuilder(", menuBody);
        Assert.Contains("多选合并", menuBody);
        Assert.Contains("打开会议", menuBody);
        Assert.Contains("归档", menuBody);
        Assert.Contains("isArchived ? L.T(\"恢复\") : L.T(\"归档\")", menuBody);
        Assert.Contains("删除整场会议", menuBody);
        Assert.Contains("ShowDeleteSessionDialog(session)", menuBody);

        // Delete entry must be appended last among actions.
        var mergeIdx = menuBody.IndexOf("多选合并", StringComparison.Ordinal);
        var detailIdx = menuBody.IndexOf("打开会议", StringComparison.Ordinal);
        var archiveIdx = menuBody.IndexOf("L.T(\"恢复\")", StringComparison.Ordinal);
        var deleteIdx = menuBody.IndexOf("删除整场会议", StringComparison.Ordinal);
        Assert.True(deleteIdx > mergeIdx && deleteIdx > detailIdx && deleteIdx > archiveIdx,
            "Delete action should appear last in the long-press action menu.");

        // Card overflow (⋮) menu delete entry and detail top-right trash button must remain intact.
        var moreMatch = Regex.Match(records, @"(?s)private void OnSessionMoreClicked\(View anchor, SessionCardItem item\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(moreMatch.Success, "Could not locate OnSessionMoreClicked.");
        Assert.Contains("ShowDeleteSessionDialog(session);", moreMatch.Groups["body"].Value);
        Assert.Contains("detailDeleteMeetingBtn", detail);

        // Theme compliance: neither file may hardcode Color.White on dynamic surface backgrounds/strokes/tints.
        var whiteBackground = new Regex(
            @"\b(?:SetBackgroundColor|SetCardBackgroundColor|SetColor|SetStroke|MakeRounded|BackgroundTintList)\b[^;]*?\bColor\s*\.\s*White\b");
        Assert.Empty(whiteBackground.Matches(records));
        Assert.Empty(whiteBackground.Matches(detail));
    }
}

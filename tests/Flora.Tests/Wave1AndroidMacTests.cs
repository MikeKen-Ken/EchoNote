using System.Xml.Linq;

namespace Flora.Tests;

public sealed class Wave1AndroidMacTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "Flora.Android"))
                && Directory.Exists(Path.Combine(dir.FullName, "src", "Flora.Mac")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    private static string ReadRepoFile(params string[] relativeParts) =>
        File.ReadAllText(Path.Combine([RepoRoot(), .. relativeParts]));

    [Fact]
    public void Android_Strings_ContainScreenPrivacyKeysInAllFiveLocales()
    {
        string[] folders = ["values", "values-en", "values-ja", "values-ko", "values-zh-rTW"];
        foreach (var folder in folders)
        {
            var path = Path.Combine(RepoRoot(), "src", "Flora.Android", "Resources", folder, "strings.xml");
            var doc = XDocument.Load(path);
            var keys = doc.Root!.Elements("string")
                .ToDictionary(e => (string)e.Attribute("name")!, e => e.Value);

            Assert.True(keys.TryGetValue("settings_screen_privacy_title", out var title) && !string.IsNullOrWhiteSpace(title),
                $"{folder}/strings.xml missing settings_screen_privacy_title");
            Assert.True(keys.TryGetValue("settings_screen_privacy_sub", out var sub) && !string.IsNullOrWhiteSpace(sub),
                $"{folder}/strings.xml missing settings_screen_privacy_sub");
        }
    }

    [Fact]
    public void Android_SettingsGeneralLayout_ValidXmlWithPrivacySwitch()
    {
        var path = Path.Combine(RepoRoot(), "src", "Flora.Android", "Resources", "layout", "settings_general.xml");
        var doc = XDocument.Load(path);
        var ids = doc.Descendants()
            .Select(e => e.Attributes().FirstOrDefault(a => a.Name.LocalName == "id")?.Value)
            .Where(v => v != null)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("@+id/settingsRowScreenPrivacy", ids);
        Assert.Contains("@+id/settingsScreenPrivacySwitch", ids);
        Assert.Contains("@+id/settingsScreenPrivacyTitle", ids);
        Assert.Contains("@+id/settingsScreenPrivacySub", ids);
    }

    [Fact]
    public void Android_AppModel_WiresAiSettingsAndOptInFlagSecure()
    {
        var model = ReadRepoFile("src", "Flora.Android", "Core", "AndroidAppModel.cs");
        Assert.Contains("Ai.Settings = () => Settings;", model);
        Assert.Contains("GetBoolean(KeyBlockScreenCapture, false)", model);
        Assert.Contains("WindowManagerFlags.Secure", model);

        var main = ReadRepoFile("src", "Flora.Android", "MainActivity.cs");
        var detail = ReadRepoFile("src", "Flora.Android", "UI", "SessionDetailActivity.cs");
        Assert.Contains("Model.ApplyScreenSecurity(this);", main);
        Assert.Contains("Model.ApplyScreenSecurity(this);", detail);
    }

    [Fact]
    public void Android_ForegroundService_UsesChronometerWithout1HzTick()
    {
        var fgs = ReadRepoFile("src", "Flora.Android", "Platform", "MeetingForegroundService.cs");
        Assert.Contains("SetUsesChronometer(true)", fgs);
        Assert.Contains("SetShowWhen(true)", fgs);
        Assert.Contains("JavaSystem.CurrentTimeMillis() - elapsedMs", fgs);
        Assert.Contains("SetUsesChronometer(false)", fgs);
        Assert.Contains("SetShowWhen(false)", fgs);
        Assert.Contains("totalPausedMs", fgs);
        Assert.DoesNotContain("PostDelayed(OnDurationTick, 1000)", fgs);
    }

    [Fact]
    public void Android_LiveAndRecordsAndDetail_PerfAndStopGuard()
    {
        var live = ReadRepoFile("src", "Flora.Android", "UI", "LiveFragment.cs");
        Assert.Contains("OnStopMeetingClicked", live);
        Assert.Contains("if (elapsed > 30)", live);
        Assert.Contains("ScheduleLiveSync", live);
        Assert.Contains("LiveLinesThrottleMs", live);
        Assert.Contains("Task.Run(", live);

        var records = ReadRepoFile("src", "Flora.Android", "UI", "RecordsFragment.cs");
        Assert.Contains("RefreshLiveTick()", records);
        Assert.Contains("adapter.UpdateItem(idx, updated)", records);
        Assert.Contains("DiffUtil.CalculateDiff", records);
        Assert.Contains("Task.Run(", records);

        var detail = ReadRepoFile("src", "Flora.Android", "UI", "SessionDetailActivity.cs");
        var cacheCheckIdx = detail.IndexOf("if (key == notesRenderKey)", StringComparison.Ordinal);
        var asyncVideosIdx = detail.IndexOf("EnsureVideosLoadedAsync", StringComparison.Ordinal);
        Assert.True(cacheCheckIdx > 0 && asyncVideosIdx > cacheCheckIdx, "Videos scan should happen after notesRenderKey check");
        var renderNotesBlock = detail.Substring(detail.IndexOf("private void RenderNotes(", StringComparison.Ordinal), 1500);
        Assert.DoesNotContain("Model.Store.Videos(session.Id)", renderNotesBlock);
    }

    [Fact]
    public void Mac_AppModel_PreservesCrashRecordingsAndSerializesSettings()
    {
        var model = ReadRepoFile("src", "Flora.Mac", "MacAppModel.cs");
        Assert.DoesNotContain("Directory.Delete(Paths.Recordings, true)", model);
        Assert.Contains("RecoverOrphanedRecordings", model);
        Assert.Contains("SaveSettingsDebounced", model);
        Assert.Contains("settingsIoGate", model);
        Assert.Contains("FlushPendingSettingsSave", model);
    }

    [Fact]
    public void Mac_UiFixes_StreamingVirtualizationLeakFixAndPrivacy()
    {
        var ask = ReadRepoFile("src", "Flora.Mac", "AskMeetingWindow.cs");
        Assert.Contains("AskSessionStreamAsync", ask);
        Assert.Contains("AskGroupStreamAsync", ask);
        Assert.DoesNotContain("AskSessionAsync(", ask);
        Assert.DoesNotContain("AskGroupAsync(", ask);

        var liveAxaml = ReadRepoFile("src", "Flora.Mac", "LivePanel.axaml");
        var liveDoc = XDocument.Parse(liveAxaml);
        Assert.Contains(liveDoc.Descendants(), e => e.Name.LocalName == "ListBox");
        Assert.Contains(liveDoc.Descendants(), e => e.Name.LocalName == "VirtualizingStackPanel");

        var liveCs = ReadRepoFile("src", "Flora.Mac", "LivePanel.axaml.cs");
        Assert.Contains("model.LineChanged -= OnLine;", liveCs);
        Assert.Contains("model.Store.Changed -= OnStoreChanged;", liveCs);
        Assert.Contains("model.Subtitle -= OnSubtitle;", liveCs);
        Assert.Contains("model.NotesChanged -= RenderNotes;", liveCs);
        Assert.Contains("model.StateChanged -= OnModelStateChanged;", liveCs);
        Assert.Contains("model.SpeakChanged -= RenderSpeak;", liveCs);
        Assert.Contains("lastNotesKey", liveCs);
        Assert.Contains("Task.Run(() =>", liveCs);
        Assert.Contains("共享中可见", liveCs);
        Assert.Contains("Shared.IsVisible = false;", liveCs);

        var scratchpad = ReadRepoFile("src", "Flora.Mac", "ScratchpadWindow.cs");
        Assert.Contains("MacWindows.SetCapturable", scratchpad);

        var records = ReadRepoFile("src", "Flora.Mac", "RecordsWindow.axaml.cs");
        Assert.DoesNotContain("JsonSerializer.Serialize(s.Notes)", records);
        Assert.Contains("GetNotesRevision(s.Id)", records);
        Assert.Contains("Task.Run(() => WordExport.Create", records);
        Assert.Contains("MaxThumbCacheEntries", records);
        Assert.Contains("if (elapsed > 30)", records);
        Assert.Contains("full.Dispose()", records);

        var settings = ReadRepoFile("src", "Flora.Mac", "SettingsWindow.cs");
        Assert.DoesNotContain("默认关闭，可以正常截图", settings);
        Assert.Contains("默认开启", settings);

        var setup = ReadRepoFile("src", "Flora.Mac", "SetupWindow.axaml.cs");
        Assert.Contains("savedTranslationOn", setup);
        Assert.Contains("RestoreTryTranslation", setup);
    }
}

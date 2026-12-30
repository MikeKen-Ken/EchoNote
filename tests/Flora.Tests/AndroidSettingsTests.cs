using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Flora.Tests;

public class AndroidSettingsTests
{
    private static readonly XNamespace Android = "http://schemas.android.com/apk/res/android";

    private static string Project()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "Flora.Android")))
                return Path.Combine(dir.FullName, "src", "Flora.Android");
        throw new DirectoryNotFoundException("Cannot locate src/Flora.Android.");
    }

    [Fact]
    public void MainActivityKeepsScreenOnOnlyWhileResumedAndRecording()
    {
        var main = File.ReadAllText(Path.Combine(Project(), "MainActivity.cs"));
        Assert.Contains("rootLayout.KeepScreenOn = isResumed && Model.IsListening && !Model.IsPaused;", main);
        Assert.Matches(@"protected override void OnPause\(\)[^}]*rootLayout\.KeepScreenOn = false;", main);
    }

    [Fact]
    public void BackgroundingMeetingLeavesCaptureToMicrophoneService()
    {
        var dir = Project();
        foreach (var page in new[] { "MainActivity.cs", "UI/LiveFragment.cs" })
        {
            var source = File.ReadAllText(Path.Combine(dir, page));
            var callbacks = Regex.Matches(source, @"(?ms)override void On(?:Pause|Stop)\(\).*?^    \}");
            Assert.NotEmpty(callbacks);
            foreach (Match callback in callbacks)
                Assert.DoesNotMatch(@"Model\.(Stop|Pause)|MeetingForegroundService\.(Stop|Pause)|StopService\(", callback.Value);
        }

        var manifest = XDocument.Load(Path.Combine(dir, "AndroidManifest.xml"));
        Assert.Contains(manifest.Descendants("uses-permission"),
            p => (string?)p.Attribute(Android + "name") == "android.permission.WAKE_LOCK");
        var service = manifest.Descendants("service").Single(s =>
            ((string?)s.Attribute(Android + "name"))?.EndsWith(".MeetingForegroundService") == true);
        Assert.Contains("microphone", service.Attribute(Android + "foregroundServiceType")!.Value.Split('|'));
        var capture = File.ReadAllText(Path.Combine(dir, "Platform", "MeetingForegroundService.cs"));
        Assert.Contains("StartForeground(NotificationId, notification, ForegroundService.TypeMicrophone)", capture);
        Assert.Contains("NewWakeLock(WakeLockFlags.Partial,", capture);
    }

    [Fact]
    public void AndroidMeetingsHaveOneCaptureFlowAndNoRecordingOrSpeakerOptOut()
    {
        var dir = Project();
        var layouts = Path.Combine(dir, "Resources", "layout");
        var live = File.ReadAllText(Path.Combine(layouts, "fragment_live.xml"));
        foreach (var button in new[] { "liveSnapshotBtn", "liveGalleryBtn", "liveVideoBtn", "liveScratchpadBtn" })
            Assert.Contains("@+id/" + button, live);
        Assert.DoesNotContain("readySpeakersSwitch", live);
        Assert.DoesNotContain("readyKeepAudio", live);
        Assert.DoesNotContain("settingsSpeakerVoicesSwitch", File.ReadAllText(Path.Combine(layouts, "settings_speakers.xml")));
        Assert.DoesNotContain("settingsKeepAudioSwitch", File.ReadAllText(Path.Combine(layouts, "settings_meeting.xml")));
        foreach (var page in new[] { "SetupActivity", "LiveFragment", "PocketActivity" })
            Assert.DoesNotContain("纯录音", File.ReadAllText(Path.Combine(dir, "UI", page + ".cs")));
        var model = File.ReadAllText(Path.Combine(dir, "Core", "AndroidAppModel.cs"));
        Assert.Contains("KeepLocalWav = true", model);
        Assert.Contains("Settings.SpeakerVoices = true", model);
        Assert.DoesNotContain("PruneExpired(", model);
    }

    [Fact]
    public void AllSettingsHaveOneHomeAndEachCategoryHasAnEntry()
    {
        var layouts = Path.Combine(Project(), "Resources", "layout");
        var main = XDocument.Load(Path.Combine(layouts, "fragment_settings.xml"));
        var fragment = File.ReadAllText(Path.Combine(Project(), "UI", "SettingsFragment.cs"));
        var sections = new Dictionary<string, string[]>
        {
            ["recognition"] = ["ModelsTitle", "MirrorTitle", "GlossaryTitle"],
            ["subtitles"] = ["TargetLangTitle", "TranslatorTitle", "FloatingSubTitle", "FloatingOpacityTitle", "ScreenPrivacyTitle"],
            ["meeting"] = ["LiveNotesTitle", "NotesInterval", "LiveFocusTitle", "FocusInterval", "NotesLangTitle", "TemplatesTitle", "KeepAudioTitle", "SilenceEndTitle", "SilenceMinutesTitle"],
            ["speakers"] = ["SpeakerVoicesTitle", "RedoSpeakersTitle", "SpeakerDisplayTitle", "SpeakerKeywordsTitle", "VoiceLibraryTitle"],
            ["integration"] = ["AiTitle", "SyncTitle"],
            ["general"] = ["UiLangTitle", "ThemeTitle", "BatteryTitle", "UpdateTitle", "ExportLogTitle", "GitHubTitle"],
        };
        static IEnumerable<string> Entries(XDocument document) => document.Descendants()
            .Select(e => (string?)e.Attribute(Android + "id"))
            .OfType<string>().Where(id => id.StartsWith("@+id/settings", StringComparison.Ordinal)
                && (id.EndsWith("Title", StringComparison.Ordinal) || id.EndsWith("Interval", StringComparison.Ordinal)))
            .Select(id => id["@+id/settings".Length..]);

        Assert.Empty(Entries(main));
        Assert.Contains(main.Descendants().Select(e => (string?)e.Attribute(Android + "id")), id => id == "@+id/settingsSearchInput");
        var includes = main.Descendants("include").Select(e => (string?)e.Attribute("layout")).ToArray();
        Assert.Equal(sections.Count, includes.Length);
        var entries = Regex.Matches(fragment, @"\bAdd\(Resource\.Id\.(settings\w+Page)")
            .Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(sections.Count, entries.Length);
        foreach (var (name, expected) in sections)
        {
            Assert.Contains("@layout/settings_" + name, includes);
            var page = XDocument.Load(Path.Combine(layouts, $"settings_{name}.xml"));
            var id = page.Root!.Attribute(Android + "id")!.Value["@+id/".Length..];
            Assert.Single(entries, entry => entry == id);
            Assert.Equal(expected.Order(), Entries(page).Order());
        }
    }
}

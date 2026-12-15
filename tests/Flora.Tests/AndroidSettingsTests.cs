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
    public void AllSettingsHaveOneHomeAndEachCategoryHasAnEntry()
    {
        var layouts = Path.Combine(Project(), "Resources", "layout");
        var main = XDocument.Load(Path.Combine(layouts, "fragment_settings.xml"));
        var fragment = File.ReadAllText(Path.Combine(Project(), "UI", "SettingsFragment.cs"));
        var sections = new Dictionary<string, string[]>
        {
            ["meeting"] = ["LiveNotesTitle", "NotesInterval", "FocusInterval", "NotesLangTitle", "TemplatesTitle"],
            ["subtitles"] = ["TargetLangTitle", "TranslatorTitle", "FloatingSubTitle", "FloatingOpacityTitle"],
            ["speakers"] = ["SpeakerVoicesTitle", "RedoSpeakersTitle", "SpeakerDisplayTitle", "SpeakerKeywordsTitle", "VoiceLibraryTitle"],
            ["recording"] = ["KeepAudioTitle", "SilenceEndTitle", "SilenceMinutesTitle", "BatteryTitle"],
            ["recognition"] = ["ModelsTitle", "MirrorTitle", "GlossaryTitle"],
            ["general"] = ["UiLangTitle", "ThemeTitle", "UpdateTitle", "ExportLogTitle", "GitHubTitle"]
        };
        static IEnumerable<string> Entries(XDocument document) => document.Descendants()
            .Select(e => (string?)e.Attribute(Android + "id"))
            .OfType<string>().Where(id => id.StartsWith("@+id/settings", StringComparison.Ordinal)
                && (id.EndsWith("Title", StringComparison.Ordinal) || id.EndsWith("Interval", StringComparison.Ordinal)))
            .Select(id => id["@+id/settings".Length..]);

        Assert.Equal(new[] { "AiTitle", "SyncTitle" }, Entries(main));
        var includes = main.Descendants("include").Select(e => (string?)e.Attribute("layout")).ToArray();
        Assert.Equal(sections.Count, includes.Length);
        var entries = Regex.Matches(fragment, @"\bAdd\(Resource\.Id\.(settings\w+Page),")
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

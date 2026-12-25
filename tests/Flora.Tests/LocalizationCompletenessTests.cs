using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Flora.Tests;

public sealed class LocalizationCompletenessTests
{
    private static readonly string[] ResxFiles =
    [
        "Strings.resx",
        "Strings.en.resx",
        "Strings.zh-TW.resx",
        "Strings.ja.resx",
        "Strings.ko.resx",
    ];

    private static readonly Regex CallLtOrLf = new(
        @"\bL\.(?:T|F)\(\s*""((?:\\.|[^""\\])*)""",
        RegexOptions.Compiled);

    private static readonly Regex XamlLoc = new(
        @"\{[^}]*\bLoc\s+(?:Key=)?([^,}]+)",
        RegexOptions.Compiled);

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Flora.sln")))
                return dir.FullName;
        }
        throw new DirectoryNotFoundException("Cannot locate Flora.sln in the checkout.");
    }

    private static (List<string> Keys, Dictionary<string, string> Values) ReadResx(string path)
    {
        var doc = XDocument.Load(path);
        var keys = new List<string>();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var data in doc.Root!.Elements("data"))
        {
            var name = (string?)data.Attribute("name");
            if (string.IsNullOrEmpty(name)) continue;
            keys.Add(name);
            values[name] = (string?)data.Element("value") ?? "";
        }
        return (keys, values);
    }

    private static string UnescapeCSharpString(string raw) =>
        raw.Replace(@"\""", "\"")
            .Replace(@"\\", "\\")
            .Replace(@"\n", "\n")
            .Replace(@"\r", "\r")
            .Replace(@"\t", "\t");

    [Fact]
    public void AllLanguageResxFiles_HaveIdenticalKeys_NoDuplicates_AndNoBlankValues()
    {
        var locDir = Path.Combine(RepoRoot(), "src", "Flora.Core", "Localization");
        HashSet<string>? baseline = null;
        string? baselineFile = null;

        foreach (var file in ResxFiles)
        {
            var path = Path.Combine(locDir, file);
            Assert.True(File.Exists(path), $"Missing localization file: {file}");
            var (keys, values) = ReadResx(path);

            var dupes = keys.GroupBy(k => k, StringComparer.Ordinal)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToList();
            Assert.True(dupes.Count == 0, $"{file} has duplicate keys: {string.Join(", ", dupes.Take(10))}");

            var blanks = values.Where(kv => string.IsNullOrWhiteSpace(kv.Value))
                .Select(kv => kv.Key)
                .ToList();
            Assert.True(blanks.Count == 0, $"{file} has blank values for keys: {string.Join(", ", blanks.Take(10))}");

            var set = new HashSet<string>(keys, StringComparer.Ordinal);
            if (baseline == null)
            {
                baseline = set;
                baselineFile = file;
            }
            else
            {
                var missing = baseline.Except(set, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
                var extra = set.Except(baseline, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
                Assert.True(missing.Count == 0 && extra.Count == 0,
                    $"{file} differs from {baselineFile}: missing={missing.Count} [{string.Join(", ", missing.Take(10))}], extra={extra.Count} [{string.Join(", ", extra.Take(10))}]");
            }
        }
    }

    [Fact]
    public void AllLiteralLocalizationKeysInSrc_ExistInDefaultStringsResx()
    {
        var root = RepoRoot();
        var srcDir = Path.Combine(root, "src");
        var (_, baseValues) = ReadResx(Path.Combine(srcDir, "Flora.Core", "Localization", "Strings.resx"));
        var baseKeys = new HashSet<string>(baseValues.Keys, StringComparer.Ordinal);

        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(srcDir, "*.*", SearchOption.AllDirectories))
        {
            var ext = Path.GetExtension(file);
            if (ext is not (".cs" or ".xaml" or ".axaml")) continue;
            if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") ||
                file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
                continue;

            var text = File.ReadAllText(file);
            var rel = Path.GetRelativePath(root, file);
            if (ext == ".cs")
            {
                foreach (Match m in CallLtOrLf.Matches(text))
                {
                    var key = UnescapeCSharpString(m.Groups[1].Value);
                    if (key.Length > 0) found.TryAdd(key, rel);
                }
            }
            else
            {
                foreach (Match m in XamlLoc.Matches(text))
                {
                    var key = m.Groups[1].Value.Trim().Trim('\'', '"');
                    if (key.Length > 0) found.TryAdd(key, rel);
                }
            }
        }

        var missing = found.Keys.Where(k => !baseKeys.Contains(k))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();

        Assert.True(missing.Count == 0,
            $"Found {missing.Count} literal localization key(s) missing from Strings.resx:\n" +
            string.Join("\n", missing.Take(50).Select(k => $"  - \"{k}\" (e.g. {found[k]})")));
    }
}

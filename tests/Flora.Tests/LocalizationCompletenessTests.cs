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

    private static readonly Regex CSharpPlaceholder = new(
        @"(?<!\{)\{(\d+)(?:,[^}:]+)?(?::[^}]+)?\}(?!\})",
        RegexOptions.Compiled);

    private static readonly Regex AndroidPrintfPlaceholder = new(
        @"%(?:\d+\$)?[-+# 0,(]*\d*(?:\.\d+)?[sdifuxXeEgGc]",
        RegexOptions.Compiled);

    private static readonly Regex AndroidXmlTextAttr = new(
        @"android:(text|hint|contentDescription|shortcutShortLabel|shortcutLongLabel)=""([^""]*)""",
        RegexOptions.Compiled);

    private static readonly Regex AndroidIdAttr = new(
        @"android:id=""@\+id/([^""]+)""",
        RegexOptions.Compiled);

    private static readonly Regex UiLettersOrCjk = new(
        @"[\u4e00-\u9fffA-Za-z]{2,}",
        RegexOptions.Compiled);

    private static readonly string[] AndroidStringDirs =
    [
        "values",
        "values-en",
        "values-zh-rTW",
        "values-ja",
        "values-ko",
    ];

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

    [Fact]
    public void AllLanguageResxFiles_HaveMatchingFormatPlaceholders()
    {
        var locDir = Path.Combine(RepoRoot(), "src", "Flora.Core", "Localization");
        var (_, baseValues) = ReadResx(Path.Combine(locDir, ResxFiles[0]));

        foreach (var file in ResxFiles.Skip(1))
        {
            var (_, values) = ReadResx(Path.Combine(locDir, file));
            var mismatches = new List<string>();
            foreach (var (key, baseVal) in baseValues)
            {
                if (!values.TryGetValue(key, out var translated)) continue;
                var expected = CSharpPlaceholder.Matches(baseVal).Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray();
                var actual = CSharpPlaceholder.Matches(translated).Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray();
                if (!expected.SequenceEqual(actual, StringComparer.Ordinal))
                    mismatches.Add($"{key}: base=[{string.Join(",", expected)}] vs {file}=[{string.Join(",", actual)}]");
            }
            Assert.True(mismatches.Count == 0,
                $"{file} has format placeholder mismatches:\n" + string.Join("\n", mismatches.Take(20)));
        }
    }

    [Fact]
    public void AllAndroidStringsXmlFiles_HaveIdenticalKeys_NoBlankValues_AndMatchingPlaceholders()
    {
        var resDir = Path.Combine(RepoRoot(), "src", "Flora.Android", "Resources");
        Dictionary<string, string>? baseline = null;
        string? baselineDir = null;

        foreach (var dirName in AndroidStringDirs)
        {
            var path = Path.Combine(resDir, dirName, "strings.xml");
            Assert.True(File.Exists(path), $"Missing Android localization file: {dirName}/strings.xml");

            var doc = XDocument.Load(path);
            var keys = new List<string>();
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var el in doc.Root!.Elements("string"))
            {
                var name = (string?)el.Attribute("name");
                if (string.IsNullOrEmpty(name)) continue;
                keys.Add(name);
                values[name] = el.Value ?? "";
            }

            var dupes = keys.GroupBy(k => k, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            Assert.True(dupes.Count == 0, $"{dirName}/strings.xml has duplicate keys: {string.Join(", ", dupes)}");

            var blanks = values.Where(kv => string.IsNullOrWhiteSpace(kv.Value)).Select(kv => kv.Key).ToList();
            Assert.True(blanks.Count == 0, $"{dirName}/strings.xml has blank values: {string.Join(", ", blanks)}");

            if (baseline == null)
            {
                baseline = values;
                baselineDir = dirName;
            }
            else
            {
                var missing = baseline.Keys.Except(values.Keys, StringComparer.Ordinal).ToList();
                var extra = values.Keys.Except(baseline.Keys, StringComparer.Ordinal).ToList();
                Assert.True(missing.Count == 0 && extra.Count == 0,
                    $"{dirName}/strings.xml differs from {baselineDir}/strings.xml: missing=[{string.Join(", ", missing)}], extra=[{string.Join(", ", extra)}]");

                foreach (var (k, baseVal) in baseline)
                {
                    var trans = values[k];
                    var expP = AndroidPrintfPlaceholder.Matches(baseVal).Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal)
                        .Concat(CSharpPlaceholder.Matches(baseVal).Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x, StringComparer.Ordinal)).ToArray();
                    var actP = AndroidPrintfPlaceholder.Matches(trans).Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal)
                        .Concat(CSharpPlaceholder.Matches(trans).Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x, StringComparer.Ordinal)).ToArray();
                    Assert.True(expP.SequenceEqual(actP, StringComparer.Ordinal),
                        $"{dirName}/strings.xml placeholder mismatch for '{k}': expected=[{string.Join(",", expP)}], actual=[{string.Join(",", actP)}]");
                }
            }
        }
    }

    [Fact]
    public void AndroidXmls_HaveNoOrphanedHardcodedUiText()
    {
        var root = RepoRoot();
        var androidDir = Path.Combine(root, "src", "Flora.Android");
        var resDir = Path.Combine(androidDir, "Resources");

        // 1. Widgets and shortcuts are read directly by the OS without C# L.T(...) binding.
        var osFiles = Directory.EnumerateFiles(Path.Combine(resDir, "layout"), "widget_*.xml")
            .Concat(Directory.EnumerateFiles(Path.Combine(resDir, "xml"), "shortcuts.xml"));
        var osViolations = new List<string>();
        foreach (var file in osFiles)
        {
            var rel = Path.GetRelativePath(root, file);
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (Match m in AndroidXmlTextAttr.Matches(lines[i]))
                {
                    var val = m.Groups[2].Value;
                    if (val.Length > 0 && !val.StartsWith("@string/", StringComparison.Ordinal) && !val.StartsWith("@null", StringComparison.Ordinal))
                        osViolations.Add($"{rel}:{i + 1} {m.Groups[1].Value}=\"{val}\"");
                }
            }
        }
        Assert.True(osViolations.Count == 0,
            "Android OS surface XMLs must use @string/...:\n" + string.Join("\n", osViolations));

        // 2. Layout views with hardcoded UI text must either use @string/... or bind Resource.Id.<id> in C#.
        var boundIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cs in Directory.EnumerateFiles(androidDir, "*.cs", SearchOption.AllDirectories))
        {
            if (cs.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") ||
                cs.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
                continue;
            foreach (Match m in Regex.Matches(File.ReadAllText(cs), @"Resource\.Id\.([A-Za-z0-9_]+)"))
                boundIds.Add(m.Groups[1].Value);
        }

        var unbound = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(resDir, "layout"), "*.xml"))
        {
            var rel = Path.GetRelativePath(root, file);
            var lines = File.ReadAllLines(file);
            string? curId = null;
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var idm = AndroidIdAttr.Match(line);
                if (idm.Success) curId = idm.Groups[1].Value;

                foreach (Match m in AndroidXmlTextAttr.Matches(line))
                {
                    var val = m.Groups[2].Value;
                    if (val.Length == 0
                        || val.StartsWith("@string/", StringComparison.Ordinal)
                        || val.StartsWith("@null", StringComparison.Ordinal)
                        || val.StartsWith("?", StringComparison.Ordinal)
                        || !UiLettersOrCjk.IsMatch(val))
                        continue;

                    if (curId == null || !boundIds.Contains(curId))
                        unbound.Add($"{rel}:{i + 1} {m.Groups[1].Value}=\"{val}\"");
                }

                if (line.Contains("/>", StringComparison.Ordinal) || line.Contains("</", StringComparison.Ordinal))
                    curId = null;
            }
        }
        Assert.True(unbound.Count == 0,
            "Found Android layout UI text not localized via @string/... or C# Resource.Id binding:\n" + string.Join("\n", unbound));
    }
}

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Flora;

/// One word the user wants heard, written and translated their way: a person's name, a product,
/// an in-house term the recognizer gets wrong.
public sealed class GlossaryTerm
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    /// How it is written ("伊丽静", "Kubernetes", "网关").
    public string Text { get; set; } = "";
    /// What the recognizer writes instead ("毕丽静", "伊利静"): always replaced.
    public List<string> Misheard { get; set; } = [];
    /// Its fixed translation per language code ("en" → "gateway").
    public Dictionary<string, string> Translations { get; set; } = [];
    public string Note { get; set; } = "";
    /// Only the listed misheard spellings are replaced, never sound-alikes.
    public bool ExactOnly { get; set; }
    public bool Enabled { get; set; } = true;
    /// A word list of its own ("支付项目", "医疗"): a group can be limited to some notes templates'
    /// meetings. Empty: 通用, every meeting.
    public string Group { get; set; } = "";

    public GlossaryTerm Clone() => new()
    {
        Id = Id, Text = Text, Misheard = [.. Misheard], Translations = new(Translations), Note = Note,
        ExactOnly = ExactOnly, Enabled = Enabled, Group = Group,
    };

    /// "gateway；ja=ゲートウェイ": a bare value is English, others carry their language code.
    public static Dictionary<string, string> ParseTranslations(string s)
    {
        var d = new Dictionary<string, string>();
        foreach (var part in s.Split([';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var m = Regex.Match(part, @"^([a-zA-Z]{2,3}(?:-[A-Za-z]{2,4})?)\s*[=＝:：]\s*(.+)$");
            if (m.Success) d[m.Groups[1].Value.ToLowerInvariant()] = m.Groups[2].Value.Trim();
            else d["en"] = part;
        }
        return d;
    }

    public static string FormatTranslations(Dictionary<string, string> d) =>
        string.Join("; ", d.OrderBy(kv => kv.Key == "en" ? 0 : 1).ThenBy(kv => kv.Key)
            .Select(kv => kv.Key == "en" ? kv.Value : $"{kv.Key}={kv.Value}"));

    public static List<string> ParseList(string s) =>
        s.Split([',', '，', '、', '|', ';', '；', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct().ToList();

    /// Its translation for a target language ("en-US" finds "en").
    public string? TranslationFor(string target)
    {
        if (Translations.Count == 0 || target.Length == 0) return null;
        var t = target.ToLowerInvariant();
        if (Translations.TryGetValue(t, out var v)) return v;
        var head = t.Split('-')[0];
        return Translations.FirstOrDefault(kv => kv.Key.Split('-')[0] == head).Value;
    }
}

/// The user's glossary, kept in %APPDATA%\Flora\glossary.json for every meeting. Recognized text is
/// corrected against it (TermFixer), translations keep its spellings and fixed translations, and
/// notes are written with its words. Thread-safe.
public sealed class Glossary
{
    private readonly object gate = new();
    private readonly string path;
    private List<GlossaryTerm> terms = [];
    /// Per group, the notes templates whose meetings use it (none listed: every meeting).
    private Dictionary<string, List<string>> scopes = [];
    /// Correctors per template id ("" when none is known), built on first use.
    private readonly Dictionary<string, TermFixer> fixers = [];
    private Exception? loadError;
    public event Action? Changed;

    /// The template of the meeting being heard now (the app sets it); groups limited to other
    /// templates stay out of corrections, translations and notes.
    public Func<string?> CurrentTemplate { get; set; } = () => null;

    public Glossary(string? path = null)
    {
        this.path = path ?? Path.Combine(Paths.Roaming, "glossary.json");
        Load();
    }

    private string ScopesPath => Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + "-groups.json");

    /// The groups in use, in the order first met.
    public IReadOnlyList<string> Groups { get { lock (gate) return terms.Select(t => t.Group).Where(g => g.Length > 0).Distinct().ToList(); } }

    /// The templates a group is limited to (empty: every meeting).
    public IReadOnlyList<string> TemplatesOf(string group) { lock (gate) return scopes.TryGetValue(group, out var l) ? [.. l] : []; }

    public void SetTemplates(string group, IEnumerable<string> templateIds)
    {
        lock (gate)
        {
            if (loadError != null) return;
            var list = templateIds.Distinct().ToList();
            if (list.Count == 0) scopes.Remove(group); else scopes[group] = list;
            Commit();
        }
        Changed?.Invoke();
    }

    /// Whether a term counts in a meeting with this template.
    private bool Active(GlossaryTerm t, string? template) =>
        t.Enabled && (t.Group.Length == 0 || !scopes.TryGetValue(t.Group, out var only) || only.Count == 0
                      || (template != null && only.Contains(template)));

    private TermFixer FixerFor(string? template)
    {
        lock (gate)
        {
            var key = template ?? "";
            if (!fixers.TryGetValue(key, out var f)) fixers[key] = f = new TermFixer(terms.Where(t => Active(t, template)));
            return f;
        }
    }

    public IReadOnlyList<GlossaryTerm> Terms { get { lock (gate) return terms.Select(t => t.Clone()).ToList(); } }

    private void Load()
    {
        try
        {
            if (File.Exists(path))
            {
                var loadedTerms = JsonSerializer.Deserialize<List<GlossaryTerm>>(File.ReadAllText(path), Json.Options)
                    ?? throw new JsonException("Missing glossary terms.");
                if (loadedTerms.Any(t => t == null))
                    throw new JsonException("Invalid glossary term.");
                terms = loadedTerms;
            }
            if (File.Exists(ScopesPath))
            {
                var loadedScopes = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(ScopesPath), Json.Options)
                    ?? throw new JsonException("Missing glossary scopes.");
                scopes = loadedScopes;
            }
        }
        catch (Exception e)
        {
            loadError = e;
            Log.Debug($"glossary: can't read ({e.GetType().Name})");
            terms = [];
            scopes = [];
        }
    }

    private void Commit()
    {
        if (loadError != null)
        {
            Log.Debug($"glossary: save blocked because load failed ({loadError.GetType().Name})");
            return;
        }
        fixers.Clear();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            Write(path, JsonSerializer.Serialize(terms, Json.Options));
            // Scopes of groups no term uses any more are forgotten.
            foreach (var g in scopes.Keys.Where(g => terms.All(t => t.Group != g)).ToList()) scopes.Remove(g);
            Write(ScopesPath, JsonSerializer.Serialize(scopes, Json.Options));
        }
        catch (Exception e) { Log.Debug($"glossary: can't save ({e.GetType().Name})"); }
    }

    private static void Write(string file, string json)
    {
        var tmp = $"{file}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, json);
            File.Move(tmp, file, true);
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    /// Adds or replaces a term (by id; a new term with the same text merges into the old one).
    public void Save(GlossaryTerm term)
    {
        term = term.Clone();
        term.Text = term.Text.Trim();
        term.Misheard = term.Misheard.Select(m => m.Trim()).Where(m => m.Length > 0 && m != term.Text).Distinct().ToList();
        if (term.Text.Length == 0) return;
        lock (gate)
        {
            if (loadError != null) return;
            var at = terms.FindIndex(t => t.Id == term.Id);
            if (at < 0) at = terms.FindIndex(t => t.Text == term.Text);
            if (at >= 0) { term.Id = terms[at].Id; terms[at] = term; }
            else terms.Add(term);
            Commit();
        }
        Changed?.Invoke();
    }

    /// Learns a spelling: the term gains the misheard spellings it lacks, or is added. From the
    /// transcript ("改正并加入词库") and from the AI's notes ("加入词库").
    public void Learn(string text, IEnumerable<string> misheard, string note = "")
    {
        text = text.Trim();
        if (text.Length == 0) return;
        var heard = misheard.Select(m => m.Trim()).Where(m => m.Length > 0 && m != text).Distinct().ToList();
        lock (gate)
        {
            if (loadError != null) return;
            var known = terms.FirstOrDefault(t => t.Text == text);
            if (known == null) terms.Add(new GlossaryTerm { Text = text, Misheard = heard, Note = note.Trim() });
            else
            {
                foreach (var m in heard) if (!known.Misheard.Contains(m)) known.Misheard.Add(m);
                if (known.Note.Length == 0) known.Note = note.Trim();
                known.Enabled = true;
            }
            // A spelling learned as right is no longer anyone's misheard one.
            foreach (var t in terms) if (t.Text != text) t.Misheard.Remove(text);
            Commit();
        }
        Changed?.Invoke();
    }

    /// Whether the glossary already has this spelling with all these misheard ones.
    public bool Knows(string text, IEnumerable<string> misheard)
    {
        lock (gate)
            return terms.FirstOrDefault(t => t.Text == text) is { } known && misheard.All(m => m == text || known.Misheard.Contains(m));
    }

    public void Remove(string id)
    {
        lock (gate)
        {
            if (loadError != null) return;
            if (terms.RemoveAll(t => t.Id == id) == 0) return;
            Commit();
        }
        Changed?.Invoke();
    }

    /// Thread-safe snapshot of terms and group template scopes for cloud sync.
    public (List<GlossaryTerm> Terms, Dictionary<string, List<string>> Scopes) ExportSnapshot()
    {
        lock (gate)
        {
            return (
                terms.Select(t => t.Clone()).ToList(),
                scopes.ToDictionary(kv => kv.Key, kv => kv.Value.ToList())
            );
        }
    }

    /// Replaces terms and group scopes with a merged cloud sync snapshot.
    public void ApplySynced(IEnumerable<GlossaryTerm> syncedTerms, IReadOnlyDictionary<string, List<string>> syncedScopes)
    {
        lock (gate)
        {
            if (loadError != null) return;
            terms = syncedTerms.Select(t => t.Clone()).Where(t => !string.IsNullOrWhiteSpace(t.Text)).ToList();
            scopes = syncedScopes.ToDictionary(kv => kv.Key, kv => kv.Value.Distinct().ToList());
            Commit();
        }
        Changed?.Invoke();
    }

    /// How often `part` occurs in `text` (not overlapping).
    public static int CountOf(string text, string part)
    {
        if (part.Length == 0) return 0;
        int n = 0, at = 0;
        while ((at = text.IndexOf(part, at, StringComparison.Ordinal)) >= 0) { n++; at += part.Length; }
        return n;
    }

    /// Recognized text with the glossary's spellings (for the current meeting's template).
    public string Fix(string text) => FixerFor(CurrentTemplate()).Fix(text).Text;
    public (string Text, IReadOnlyList<TermFix> Fixes) FixWithDetails(string text) => FixerFor(CurrentTemplate()).Fix(text);
    public (string Text, IReadOnlyList<TermFix> Fixes) FixWithDetails(string text, string? template) => FixerFor(template).Fix(text);

    /// Words that sound close to a term but not close enough to be replaced ("犯成" for 帆船):
    /// what the AI check looks at.
    public IReadOnlyList<(string Heard, string Term)> Suspects(string text, string? template) => FixerFor(template).Suspects(text);

    /// The terms active for this template (all of them, enabled).
    public List<GlossaryTerm> ActiveTerms(string? template) { lock (gate) return terms.Where(t => Active(t, template)).Select(t => t.Clone()).ToList(); }

    /// Up to `maxCount` active term spellings for ASR prompt biasing (e.g. OpenAI/Whisper `prompt`).
    public List<string> ActivePromptTerms(string? template = null, int maxCount = 40)
    {
        var effectiveTemplate = template ?? CurrentTemplate();
        lock (gate)
            return terms.Where(t => Active(t, effectiveTemplate) && !string.IsNullOrWhiteSpace(t.Text))
                .Select(t => t.Text.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(Math.Max(0, maxCount))
                .ToList();
    }

    /// The active terms that occur in `text` (by their spelling), longest first.
    public List<GlossaryTerm> In(string text) => In(text, CurrentTemplate());

    public List<GlossaryTerm> In(string text, string? template)
    {
        lock (gate)
            return terms.Where(t => Active(t, template) && t.Text.Length > 0 && text.Contains(t.Text, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(t => t.Text.Length).Select(t => t.Clone()).ToList();
    }

    /// For the AI translator, one hint per term in the text: its fixed translation ("网关 → gateway");
    /// else the meaning from another language's translation; else that it is a name to render the
    /// same way every time. Never "keep this spelling": the model then left 伊丽静 in Chinese in an
    /// English subtitle, and 压测 in Chinese in a Japanese one (2026-11-14, deepseek-chat).
    public List<string> Hints(string text, string target) =>
        In(text).Select(t => t.TranslationFor(target) is { } tr ? $"{t.Text} → {tr}"
            : t.Translations.Values.FirstOrDefault() is { } meaning ? $"{t.Text} (means \"{meaning}\": translate it with that meaning)"
            : t.Text.Any(Pinyin.IsHan) && !(target.StartsWith("zh") || target.StartsWith("ja"))
                ? $"{t.Text} (a name or term: never leave Chinese characters in the translation — spell a name in pinyin, translate a term; the same way every time)"
                : $"{t.Text} (a name or term: write it the same way every time, in the target language's script)").ToList();

    /// For a translator that takes no instructions (Google): each term with a fixed translation for
    /// the target is put in already translated, so it comes back as written.
    public string Pretranslate(string text, string target)
    {
        foreach (var t in In(text))
            if (t.TranslationFor(target) is { } tr) text = Replace(text, t.Text, tr);
        return text;
    }

    /// For the notes: every active term the transcript mentions — spelled right, or still the way
    /// it was misheard (a meeting recorded before the term was added, a sound-alike), then with how
    /// the transcript writes it, so the notes use the right spelling.
    public List<string> ForNotes(string transcript, string? template)
    {
        var heard = FixerFor(template).Fix(transcript).Fixes.GroupBy(f => f.To)
            .ToDictionary(g => g.Key, g => g.Select(f => f.From).Distinct().ToList());
        List<GlossaryTerm> active;
        lock (gate) active = terms.Where(t => Active(t, template)).Select(t => t.Clone()).ToList();
        return active.Where(t => transcript.Contains(t.Text, StringComparison.OrdinalIgnoreCase) || heard.ContainsKey(t.Text))
            .OrderByDescending(t => heard.ContainsKey(t.Text)).ThenByDescending(t => t.Text.Length).Take(40)
            .Select(t =>
            {
                var parts = new List<string>();
                if (t.Note.Length > 0) parts.Add(t.Note);
                if (heard.TryGetValue(t.Text, out var as_)) parts.Add("the transcript writes it " + string.Join(" / ", as_));
                return parts.Count > 0 ? $"{t.Text} ({string.Join("; ", parts)})" : t.Text;
            }).ToList();
    }

    private static string Replace(string text, string from, string to)
    {
        if (from.Length == 0) return text;
        if (TermFixer.HasAsciiLetter(from))
        {
            var leftBound = char.IsAsciiLetterOrDigit(from[0]) ? @"(?<![A-Za-z0-9])" : "";
            var rightBound = char.IsAsciiLetterOrDigit(from[^1]) ? @"(?![A-Za-z0-9])" : "";
            return Regex.Replace(text, leftBound + Regex.Escape(from) + rightBound, to.Replace("$", "$$"), RegexOptions.IgnoreCase);
        }
        return text.Replace(from, to);
    }

    // ── import / export: one term per line ──
    //   正确写法<TAB>常被听成（用 | 分隔）<TAB>译法<TAB>说明    (lines starting with # are comments)
    //   "正确写法=常被听成1|常被听成2" also works, and a line with only the spelling.

    public string Export()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 拾声词库：正确写法<TAB>常被听成（| 分隔）<TAB>译法（gateway; ja=ゲートウェイ）<TAB>说明<TAB>分组");
        lock (gate)
            foreach (var t in terms)
                sb.AppendLine(string.Join('\t', t.Text, string.Join('|', t.Misheard), GlossaryTerm.FormatTranslations(t.Translations),
                    t.Note.Replace('\t', ' ').Replace('\n', ' '), t.Group));
        return sb.ToString();
    }

    /// Reads exported lines into the glossary: new spellings are added, known ones gain the
    /// misheard spellings and translations they did not have. Returns (added, updated).
    public (int Added, int Updated) Import(string text)
    {
        int added = 0, updated = 0;
        lock (gate)
        {
            if (loadError != null) return (0, 0);
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.TrimEnd('\r').Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                string[] cols = line.Contains('\t') ? line.Split('\t')
                    : line.Split('=', 2) is { Length: 2 } eq ? [eq[0], eq[1]] : [line];
                var spelling = cols[0].Trim();
                if (spelling.Length == 0) continue;
                var misheard = cols.Length > 1 ? GlossaryTerm.ParseList(cols[1]) : [];
                var tr = cols.Length > 2 ? GlossaryTerm.ParseTranslations(cols[2]) : [];
                var note = cols.Length > 3 ? cols[3].Trim() : "";
                var group = cols.Length > 4 ? cols[4].Trim() : "";
                var known = terms.FirstOrDefault(t => t.Text == spelling);
                if (known == null)
                {
                    terms.Add(new GlossaryTerm { Text = spelling, Misheard = misheard.Where(m => m != spelling).ToList(), Translations = tr, Note = note, Group = group });
                    added++;
                    continue;
                }
                var before = JsonSerializer.Serialize(known, Json.Options);
                foreach (var m in misheard) if (m != spelling && !known.Misheard.Contains(m)) known.Misheard.Add(m);
                foreach (var kv in tr) known.Translations.TryAdd(kv.Key, kv.Value);
                if (known.Note.Length == 0) known.Note = note;
                if (known.Group.Length == 0) known.Group = group;
                if (JsonSerializer.Serialize(known, Json.Options) != before) updated++;
            }
            if (added + updated > 0) Commit();
        }
        if (added + updated > 0) Changed?.Invoke();
        return (added, updated);
    }
}

/// A correction made to recognized text: `From` at `At` became `To`.
public sealed record TermFix(string From, string To, int At);

/// Corrects recognized text against the glossary, in one pass so a correction is never corrected
/// again: first the misheard spellings the user listed (and, for Latin words, any letter case),
/// then Chinese sound-alikes — a run of characters read like a term but written otherwise. Two-
/// character terms must sound exactly the same (tones aside); longer ones may differ the way
/// speakers and recognizers blur Mandarin (z/zh, c/ch, s/sh, n/l, -n/-ng).
public sealed class TermFixer
{
    private sealed record Rule(string From, string To, bool CaseInsensitive, bool LeftAsciiBoundary, bool RightAsciiBoundary);
    private sealed record FlexRule(string Compact, string To, bool LeftAsciiBoundary, bool RightAsciiBoundary);
    private sealed record MixedAlikeRule(string AsciiPrefix, string HanSuffix, Pinyin.CharSound[] Sounds, bool Loose, string To, bool LeftAsciiBoundary);

    /// Built-in Chinese ASR transliterations for common English tech terms. Only activated when the
    /// user has enabled that exact English term (and ExactOnly == false) in their Glossary.
    private static readonly Dictionary<string, string[]> BuiltInTransliterations = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Kubernetes"] = ["库伯内蒂斯", "库伯尼蒂斯", "库博内蒂斯", "酷伯奈提斯"],
        ["Redis"] = ["瑞迪斯", "雷迪斯", "莱迪斯"],
        ["Docker"] = ["道克尔", "多克尔"],
        ["Python"] = ["派森", "帕森"],
        ["Nginx"] = ["恩金克斯"],
        ["Kafka"] = ["卡夫卡"],
        ["GitHub"] = ["吉特哈布", "给特哈布"],
        ["Claude"] = ["克劳德"],
        ["Whisper"] = ["维斯珀"],
        ["Prometheus"] = ["普罗米修斯"],
        ["Grafana"] = ["格拉法纳"],
        ["Linux"] = ["利纳克斯", "林纳克斯"],
        ["TypeScript"] = ["泰普斯克里普特"],
        ["PostgreSQL"] = ["波斯特格雷"],
        ["MySQL"] = ["迈斯克尔"],
        ["CUDA"] = ["库达"],
        ["RAG"] = ["拉格"],
    };

    private readonly Dictionary<char, List<Rule>> exactByFirst;   // each bucket longest first
    private readonly Dictionary<char, List<FlexRule>> flexByFirst; // space/hyphen-tolerant ASCII & mixed rules
    private readonly List<(string Text, Pinyin.CharSound[] Sounds, bool Loose)> alike;   // longest first
    private readonly List<MixedAlikeRule> mixedAlike;
    private readonly List<string> latinSuspectTerms;

    public TermFixer(IEnumerable<GlossaryTerm> terms)
    {
        var on = terms.Where(t => t.Enabled && t.Text.Trim().Length > 0).ToList();
        var exact = new List<Rule>();
        var flex = new List<FlexRule>();
        mixedAlike = [];
        latinSuspectTerms = [];

        static Rule MakeRule(string from, string to)
        {
            var hasAscii = HasAsciiLetter(from);
            var leftAscii = hasAscii && char.IsAsciiLetterOrDigit(from[0]);
            var rightAscii = hasAscii && char.IsAsciiLetterOrDigit(from[^1]);
            return new Rule(from, to, hasAscii, leftAscii, rightAscii);
        }

        foreach (var t in on)
        {
            foreach (var m in t.Misheard.Where(m => m.Length > 0 && m != t.Text))
                exact.Add(MakeRule(m, t.Text));

            var hasAscii = HasAsciiLetter(t.Text);
            if (hasAscii)
            {
                // Both pure Latin ("Kubernetes", "API") and mixed CJK+Latin ("AI参谋", "K8s集群", "MCP协议")
                // normalize ASCII case cleanly while keeping whole-word boundaries on ASCII edges.
                exact.Add(MakeRule(t.Text, t.Text));

                // Space/hyphen-tolerant matching for mixed CJK+Latin ("ai 参谋" -> "AI参谋") and multi-segment
                // Latin terms ("git hub" -> "GitHub", "fast api" -> "FastAPI", "spring-boot" -> "Spring Boot").
                var compact = CompactForFlex(t.Text);
                if (compact.Length >= 2 && (HasBoundarySplit(t.Text) || compact.Length != t.Text.Length))
                {
                    flex.Add(new FlexRule(
                        compact,
                        t.Text,
                        char.IsAsciiLetterOrDigit(t.Text[0]),
                        char.IsAsciiLetterOrDigit(t.Text[^1])));
                }

                // Mixed term pinyin-alike matching on the Han suffix (e.g. "k8s集裙" -> "K8s集群", "mcp 协义" -> "MCP协议").
                if (!t.ExactOnly && TrySplitAsciiPrefixHanSuffix(t.Text, out var asciiPart, out var hanPart) && hanPart.Length >= 2)
                {
                    var hanSounds = hanPart.Select(Pinyin.SoundOf).ToArray();
                    if (hanSounds.All(s => s.Exact.Length > 0))
                    {
                        mixedAlike.Add(new MixedAlikeRule(
                            asciiPart, hanPart, hanSounds, hanPart.Length >= 3, t.Text, char.IsAsciiLetterOrDigit(asciiPart[0])));
                    }
                }

                if (!t.ExactOnly && IsLatin(t.Text) && t.Text.Length >= 5 && t.Text.All(char.IsAsciiLetter))
                    latinSuspectTerms.Add(t.Text);
            }

            if (!t.ExactOnly && BuiltInTransliterations.TryGetValue(t.Text, out var translits))
            {
                foreach (var tr in translits)
                    exact.Add(new Rule(tr, t.Text, CaseInsensitive: false, LeftAsciiBoundary: false, RightAsciiBoundary: false));
            }
        }

        exact = exact.OrderByDescending(r => r.From.Length).ToList();
        exactByFirst = new Dictionary<char, List<Rule>>();
        foreach (var r in exact)
        {
            var key = char.ToUpperInvariant(r.From[0]);
            if (!exactByFirst.TryGetValue(key, out var bucket)) exactByFirst[key] = bucket = [];
            bucket.Add(r);
        }

        flex = flex.OrderByDescending(r => r.Compact.Length).ToList();
        flexByFirst = new Dictionary<char, List<FlexRule>>();
        foreach (var r in flex)
        {
            var key = char.ToUpperInvariant(r.Compact[0]);
            if (!flexByFirst.TryGetValue(key, out var bucket)) flexByFirst[key] = bucket = [];
            bucket.Add(r);
        }

        var alikeList = on.Where(t => !t.ExactOnly && t.Text.Length >= 2 && t.Text.All(Pinyin.IsHan))
            .Select(t => (t.Text, t.Text.Select(Pinyin.SoundOf).ToArray(), t.Text.Length >= 3))
            .Where(x => x.Item2.All(s => s.Exact.Length > 0))
            .ToList();
        // Also allow pinyin-alike variants of active English transliterations (e.g. "库博内迪斯" -> "Kubernetes").
        foreach (var t in on.Where(t => !t.ExactOnly))
        {
            if (!BuiltInTransliterations.TryGetValue(t.Text, out var translits)) continue;
            foreach (var tr in translits.Where(x => x.Length >= 3 && x.All(Pinyin.IsHan)))
            {
                var trSounds = tr.Select(Pinyin.SoundOf).ToArray();
                if (trSounds.All(s => s.Exact.Length > 0))
                    alikeList.Add((t.Text, trSounds, true));
            }
        }
        alike = alikeList.OrderByDescending(x => x.Item2.Length).ThenByDescending(x => x.Text.Length).ToList();
        mixedAlike = mixedAlike.OrderByDescending(x => x.To.Length).ToList();
        spellings = on.Select(t => t.Text).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private readonly HashSet<string> spellings;

    public static bool HasAsciiLetter(string s)
    {
        for (var i = 0; i < s.Length; i++)
            if (char.IsAsciiLetter(s[i])) return true;
        return false;
    }

    public static bool IsLatin(string s)
    {
        var hasAscii = false;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (Pinyin.IsHan(c)) return false;
            if (char.IsAsciiLetter(c)) hasAscii = true;
        }
        return hasAscii;
    }

    private static string CompactForFlex(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c is ' ' or '\t' or '-' or '_') continue;
            sb.Append(char.ToUpperInvariant(c));
        }
        return sb.ToString();
    }

    private static bool HasBoundarySplit(string s)
    {
        for (var i = 1; i < s.Length; i++)
        {
            var prev = s[i - 1];
            var cur = s[i];
            if (prev is ' ' or '-' or '_') return true;
            if (Pinyin.IsHan(prev) != Pinyin.IsHan(cur)) return true;
            if (char.IsAsciiLetterLower(prev) && char.IsAsciiLetterUpper(cur)) return true;
            if (char.IsAsciiDigit(prev) && char.IsAsciiLetter(cur)) return true;
            if (char.IsAsciiLetter(prev) && char.IsAsciiDigit(cur)) return true;
        }
        return false;
    }

    private static bool TrySplitAsciiPrefixHanSuffix(string s, out string asciiPrefix, out string hanSuffix)
    {
        asciiPrefix = "";
        hanSuffix = "";
        var split = 0;
        while (split < s.Length && (char.IsAsciiLetterOrDigit(s[split]) || s[split] is '-' or '_' or '.')) split++;
        if (split == 0 || split >= s.Length) return false;
        var restStart = split;
        while (restStart < s.Length && char.IsWhiteSpace(s[restStart])) restStart++;
        if (restStart >= s.Length) return false;
        var tail = s[restStart..];
        if (!tail.All(Pinyin.IsHan)) return false;
        asciiPrefix = s[..split];
        hanSuffix = tail;
        return HasAsciiLetter(asciiPrefix);
    }

    private static Pinyin.CharSound[] BuildSounds(string text)
    {
        var sounds = new Pinyin.CharSound[text.Length];
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            sounds[i] = Pinyin.IsHan(c) ? Pinyin.SoundOf(c) : Pinyin.EmptySound;
        }
        return sounds;
    }

    public (string Text, IReadOnlyList<TermFix> Fixes) Fix(string text)
    {
        if (text.Length == 0 || (exactByFirst.Count == 0 && flexByFirst.Count == 0 && alike.Count == 0 && mixedAlike.Count == 0))
            return (text, []);
        var sounds = alike.Count > 0 || mixedAlike.Count > 0 ? BuildSounds(text) : null;
        var sb = new StringBuilder(text.Length + 8);
        var fixes = new List<TermFix>();
        var i = 0;
        while (i < text.Length)
        {
            var hit = Exact(text, i)
                ?? Flex(text, i)
                ?? (sounds != null ? MixedAlike(text, sounds, i) : null)
                ?? (sounds != null ? Alike(text, sounds, i) : null);
            if (hit is { } h)
            {
                if (!text.AsSpan(i, h.Length).SequenceEqual(h.To.AsSpan()))
                    fixes.Add(new TermFix(text.Substring(i, h.Length), h.To, sb.Length));
                sb.Append(h.To);
                i += h.Length;
                continue;
            }
            sb.Append(text[i]);
            i++;
        }
        return (sb.ToString(), fixes);
    }

    /// Runs that sound close to a term but were not replaced: a two-character term with the
    /// common blurs, a longer Chinese or mixed CJK+English term with one character off, or an
    /// English term within edit distance 1. Each window is reported once.
    public IReadOnlyList<(string Heard, string Term)> Suspects(string text)
    {
        var found = new List<(string, string)>();
        if (text.Length == 0 || (alike.Count == 0 && mixedAlike.Count == 0 && latinSuspectTerms.Count == 0)) return found;
        var sounds = alike.Count > 0 || mixedAlike.Count > 0 ? BuildSounds(text) : null;
        var seen = new HashSet<(string, string)>();
        if (sounds != null)
        {
            foreach (var (term, termSounds, _) in alike)
            {
                var n = termSounds.Length;
                for (var i = 0; i + n <= text.Length; i++)
                {
                    if (sounds[i].Exact.Length == 0) continue;
                    // Per character: alike (loosely the same sound), near (same initial or final), or off.
                    int alikeCount = 0, near = 0, off = 0;
                    for (var k = 0; k < n; k++)
                    {
                        ref readonly var ch = ref sounds[i + k];
                        if (ch.Exact.Length == 0) { off = 9; break; }
                        if (Pinyin.Alike(in ch, in termSounds[k], true)) alikeCount++;
                        else if (Pinyin.Near(in ch, in termSounds[k]))
                        {
                            if (++near > 1) break;
                        }
                        else { off = 1; break; }
                    }
                    // Every character at least near, and at most one of them only near.
                    if (off != 0 || near > 1 || alikeCount < 1) continue;
                    if (text.AsSpan(i, n).SequenceEqual(term.AsSpan())) continue;
                    var window = text.Substring(i, n);
                    if (spellings.Contains(window)) continue;
                    if (seen.Add((window, term))) found.Add((window, term));
                }
            }

            foreach (var rule in mixedAlike)
            {
                var pLen = rule.AsciiPrefix.Length;
                var hLen = rule.Sounds.Length;
                for (var i = 0; i + pLen + hLen <= text.Length; i++)
                {
                    if (rule.LeftAsciiBoundary && i > 0 && char.IsAsciiLetterOrDigit(text[i - 1])) continue;
                    if (string.Compare(text, i, rule.AsciiPrefix, 0, pLen, StringComparison.OrdinalIgnoreCase) != 0) continue;
                    var hStart = i + pLen;
                    if (hStart < text.Length && text[hStart] == ' ') hStart++;
                    if (hStart + hLen > text.Length) continue;
                    int alikeCount = 0, near = 0, off = 0;
                    for (var k = 0; k < hLen; k++)
                    {
                        ref readonly var ch = ref sounds[hStart + k];
                        if (ch.Exact.Length == 0) { off = 9; break; }
                        if (Pinyin.Alike(in ch, in rule.Sounds[k], true)) alikeCount++;
                        else if (Pinyin.Near(in ch, in rule.Sounds[k]))
                        {
                            if (++near > 1) break;
                        }
                        else { off = 1; break; }
                    }
                    if (off != 0 || near > 1 || alikeCount < 1) continue;
                    var totalLen = hStart + hLen - i;
                    var window = text.Substring(i, totalLen);
                    if (string.Equals(window, rule.To, StringComparison.OrdinalIgnoreCase) || spellings.Contains(window)) continue;
                    if (seen.Add((window, rule.To))) found.Add((window, rule.To));
                }
            }
        }

        if (latinSuspectTerms.Count > 0)
        {
            var i = 0;
            while (i < text.Length)
            {
                if (!char.IsAsciiLetter(text[i])) { i++; continue; }
                var start = i;
                while (i < text.Length && char.IsAsciiLetter(text[i])) i++;
                var len = i - start;
                if (len < 4) continue;
                var word = text.Substring(start, len);
                if (spellings.Contains(word)) continue;
                foreach (var term in latinSuspectTerms)
                {
                    if (Math.Abs(term.Length - len) > 1) continue;
                    if (char.ToUpperInvariant(word[0]) != char.ToUpperInvariant(term[0])) continue;
                    if (IsEditDistanceOne(word, term) && seen.Add((word, term)))
                        found.Add((word, term));
                }
            }
        }
        return found;
    }

    private static bool IsEditDistanceOne(string a, string b)
    {
        var la = a.Length;
        var lb = b.Length;
        if (Math.Abs(la - lb) > 1) return false;
        int i = 0, j = 0, edits = 0;
        while (i < la && j < lb)
        {
            if (char.ToUpperInvariant(a[i]) == char.ToUpperInvariant(b[j])) { i++; j++; continue; }
            if (++edits > 1) return false;
            if (la > lb) i++;
            else if (lb > la) j++;
            else { i++; j++; }
        }
        if (i < la || j < lb) edits++;
        return edits == 1;
    }

    private (int Length, string To)? Exact(string text, int i)
    {
        if (!exactByFirst.TryGetValue(char.ToUpperInvariant(text[i]), out var bucket)) return null;
        for (var idx = 0; idx < bucket.Count; idx++)
        {
            var r = bucket[idx];
            if (i + r.From.Length > text.Length) continue;
            if (r.CaseInsensitive)
            {
                if (string.Compare(text, i, r.From, 0, r.From.Length, StringComparison.OrdinalIgnoreCase) != 0) continue;
                // Whole words only on ASCII edges: "API" inside "rapid" or "APIs" is not the term.
                if (r.LeftAsciiBoundary && i > 0 && char.IsAsciiLetterOrDigit(text[i - 1])) continue;
                var end = i + r.From.Length;
                if (r.RightAsciiBoundary && end < text.Length && char.IsAsciiLetterOrDigit(text[end])) continue;
                return (r.From.Length, r.To);
            }
            if (string.CompareOrdinal(text, i, r.From, 0, r.From.Length) == 0) return (r.From.Length, r.To);
        }
        return null;
    }

    private (int Length, string To)? Flex(string text, int i)
    {
        if (flexByFirst.Count == 0 || !flexByFirst.TryGetValue(char.ToUpperInvariant(text[i]), out var bucket)) return null;
        for (var idx = 0; idx < bucket.Count; idx++)
        {
            var r = bucket[idx];
            if (r.LeftAsciiBoundary && i > 0 && char.IsAsciiLetterOrDigit(text[i - 1])) continue;
            var pos = i;
            var matched = 0;
            var separators = 0;
            while (matched < r.Compact.Length && pos < text.Length)
            {
                var c = text[pos];
                if (matched > 0 && (c is ' ' or '\t' or '-' or '_'))
                {
                    if (++separators > 3) break;
                    pos++;
                    continue;
                }
                if (char.ToUpperInvariant(c) != r.Compact[matched]) break;
                matched++;
                pos++;
            }
            if (matched != r.Compact.Length) continue;
            if (r.RightAsciiBoundary && pos < text.Length && char.IsAsciiLetterOrDigit(text[pos])) continue;
            return (pos - i, r.To);
        }
        return null;
    }

    private (int Length, string To)? MixedAlike(string text, Pinyin.CharSound[] sounds, int i)
    {
        if (mixedAlike.Count == 0) return null;
        for (var idx = 0; idx < mixedAlike.Count; idx++)
        {
            var r = mixedAlike[idx];
            var pLen = r.AsciiPrefix.Length;
            if (i + pLen >= text.Length) continue;
            if (r.LeftAsciiBoundary && i > 0 && char.IsAsciiLetterOrDigit(text[i - 1])) continue;
            if (string.Compare(text, i, r.AsciiPrefix, 0, pLen, StringComparison.OrdinalIgnoreCase) != 0) continue;
            var hStart = i + pLen;
            if (hStart < text.Length && text[hStart] == ' ') hStart++;
            var hLen = r.Sounds.Length;
            if (hStart + hLen > text.Length) continue;
            var ok = true;
            for (var k = 0; k < hLen; k++)
            {
                ref readonly var ch = ref sounds[hStart + k];
                if (ch.Exact.Length == 0 || !Pinyin.Alike(in ch, in r.Sounds[k], r.Loose))
                {
                    ok = false;
                    break;
                }
            }
            if (!ok) continue;
            var totalLen = hStart + hLen - i;
            if (spellings.Contains(text.Substring(i, totalLen)) && !string.Equals(text.Substring(i, totalLen), r.To, StringComparison.OrdinalIgnoreCase))
                continue;
            return (totalLen, r.To);
        }
        return null;
    }

    private (int Length, string To)? Alike(string text, Pinyin.CharSound[] sounds, int i)
    {
        ref readonly var first = ref sounds[i];
        if (first.Exact.Length == 0) return null;
        for (var idx = 0; idx < alike.Count; idx++)
        {
            var (term, termSounds, loose) = alike[idx];
            var n = termSounds.Length;
            if (i + n > text.Length) continue;
            if (!Pinyin.Alike(in first, in termSounds[0], loose)) continue;
            var ok = true;
            for (var k = 1; k < n; k++)
            {
                ref readonly var ch = ref sounds[i + k];
                if (ch.Exact.Length == 0 || !Pinyin.Alike(in ch, in termSounds[k], loose))
                {
                    ok = false;
                    break;
                }
            }
            if (!ok) continue;
            if (text.AsSpan(i, n).SequenceEqual(term.AsSpan())) return (n, term);
            // Another term of the user's, written right: leave it.
            if (spellings.Contains(text.Substring(i, n))) continue;
            return (n, term);
        }
        return null;
    }
}

/// Toneless pinyin for Chinese characters (mozillazg/pinyin-data, MIT), loaded on first use.
public static class Pinyin
{
    internal readonly record struct CharSound(string[] Exact, string[] Loose, string FirstLooseInitial);
    internal static readonly CharSound EmptySound = new([], [], "");

    private static readonly Lazy<Dictionary<char, CharSound>> Table = new(Load);

    public static bool IsHan(char c) => c is >= '㐀' and <= '䶿' or >= '一' and <= '鿿';

    /// All readings of a character, most common first; empty when not a known character.
    public static string[] Of(char c) => Table.Value.TryGetValue(c, out var r) ? r.Exact : [];

    internal static CharSound SoundOf(char c) => Table.Value.TryGetValue(c, out var r) ? r : EmptySound;

    internal static bool Alike(in CharSound a, in CharSound b, bool loose)
    {
        var xs = loose ? a.Loose : a.Exact;
        var ys = loose ? b.Loose : b.Exact;
        for (var i = 0; i < xs.Length; i++)
        {
            var x = xs[i];
            for (var j = 0; j < ys.Length; j++)
                if (string.Equals(x, ys[j], StringComparison.Ordinal)) return true;
        }
        return false;
    }

    internal static bool Near(in CharSound a, in CharSound b) =>
        a.FirstLooseInitial.Length > 0 && string.Equals(a.FirstLooseInitial, b.FirstLooseInitial, StringComparison.Ordinal);

    /// Whether any reading of one matches any reading of the other; `loose` forgives the
    /// common blurs (zh/z ch/c sh/s, l/n, -ng/-n).
    public static bool Alike(string[] a, string[] b, bool loose)
    {
        for (var i = 0; i < a.Length; i++)
        {
            var x = a[i];
            var lx = loose ? Loose(x) : null;
            for (var j = 0; j < b.Length; j++)
            {
                var y = b[j];
                if (string.Equals(x, y, StringComparison.Ordinal) || (loose && string.Equals(lx, Loose(y), StringComparison.Ordinal)))
                    return true;
            }
        }
        return false;
    }

    private static readonly string[] Initials = ["zh", "ch", "sh", "b", "p", "m", "f", "d", "t", "n", "l", "g", "k", "h", "j", "q", "x", "r", "z", "c", "s", "y", "w"];

    /// A syllable's initial and final ("chuan" → "ch", "uan").
    public static (string Initial, string Final) Split(string s)
    {
        var i = Initials.FirstOrDefault(s.StartsWith) ?? "";
        return (i, s[i.Length..]);
    }

    /// Sounds near: the common readings share the initial, blurs forgiven (成 cheng / 船 chuan,
    /// 拉 la / 娜 na). Only the first reading: rare ones (式 te) and shared finals (碗 wan / 谈 tan)
    /// flagged ordinary words on a two-hour test transcript.
    public static bool Near(string[] a, string[] b)
    {
        if (a.Length == 0 || b.Length == 0) return false;
        var (xi, _) = Split(Loose(a[0]));
        var (yi, _) = Split(Loose(b[0]));
        return xi.Length > 0 && xi == yi;
    }

    public static string Loose(string s)
    {
        if (s.StartsWith("zh")) s = "z" + s[2..];
        else if (s.StartsWith("ch")) s = "c" + s[2..];
        else if (s.StartsWith("sh")) s = "s" + s[2..];
        else if (s.StartsWith('l')) s = "n" + s[1..];
        if (s.EndsWith("ng") && !s.EndsWith("ong")) s = s[..^1];
        return s;
    }

    private static Dictionary<char, CharSound> Load()
    {
        var d = new Dictionary<char, CharSound>(30000);
        using var stream = typeof(Pinyin).Assembly.GetManifestResourceStream("Flora.pinyin.txt");
        if (stream == null) return d;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length <= 1) continue;
            var exact = line[1..].Split(',');
            var loose = exact.Length == 1
                ? [Loose(exact[0])]
                : exact.Select(Loose).Distinct(StringComparer.Ordinal).ToArray();
            var initial = exact.Length > 0 ? Split(loose[0]).Initial : "";
            d[line[0]] = new CharSound(exact, loose, initial);
        }
        return d;
    }
}

/// The optional AI check (设置 › 词库): a line with words that sound close to a glossary term goes
/// to the AI, which only judges, word by word, whether the word as written fits the sentence. The
/// words it says don't fit are replaced here with the term. Asking it to rewrite the line instead,
/// it changed 巨大的反弹 (a backlash) into 巨大的访谈 even when told that exact case was right
/// (deepseek-chat, 2026-11-14); as a yes/no judgement it kept it.
public static class GlossaryAiCheck
{
    public static string Prompt(string line, IReadOnlyList<(string Heard, string Term)> suspects, IEnumerable<GlossaryTerm> terms)
    {
        // Each candidate as the whole line before and after: a window cut by sound can straddle two
        // words (采访他 holds 访他), so a word asked about alone looks wrong when the line is fine.
        var names = terms.Select(t => t.Note.Length > 0 ? $"{t.Text} ({t.Note})" : t.Text).Take(60);
        var items = suspects.Select((s, i) => $"{i + 1}. as heard: {line}\n   changed:  {Replace1(line, s.Heard, s.Term)}");
        return "A line of a meeting transcript from speech recognition, which sometimes writes a glossary term as another word that sounds alike.\n"
               + "The user's glossary: " + string.Join("; ", names) + "\n"
               + "These candidates were picked only because a few syllables sound alike; in real meetings nine in ten are NOT mishearings, "
               + "just ordinary words that happen to sound a little like a term. "
               + "For each pair below, answer misheard = true ONLY if you are certain the speaker said the glossary term: the line as heard is nonsense there "
               + "and the changed line is obviously what was meant. Otherwise misheard = false.\n"
               + string.Join("\n", items) + "\n"
               + "Reply with JSON only: {\"words\":[{\"n\":1,\"misheard\":false}, ...]}";
    }

    private static string Replace1(string text, string from, string to)
    {
        var at = text.IndexOf(from, StringComparison.Ordinal);
        return at < 0 ? text : text[..at] + to + text[(at + from.Length)..];
    }

    /// Runs the AI binary suspect check with explicit Low reasoning effort and strict JSON schema when supported.
    public static async Task<List<LineFix>?> CheckAsync(AiClient ai, string line,
        IReadOnlyList<(string Heard, string Term)> suspects, IEnumerable<GlossaryTerm> terms, CancellationToken ct = default)
    {
        if (suspects.Count == 0 || !ai.Usable) return null;
        var reply = await ai.ChatStructured(Prompt(line, suspects, terms), "Judge each word.", AiClient.Priority.Notes,
            AiJsonSchemas.GlossaryAiCheck, timeout: TimeSpan.FromSeconds(20), ct: ct, temperature: 0,
            reasoning: AiClient.ReasoningHint.Low);
        return Corrections(reply, suspects);
    }

    /// The corrections the AI's verdicts allow: each suspect it judged not to fit becomes its term.
    public static List<LineFix>? Corrections(string reply, IReadOnlyList<(string Heard, string Term)> suspects)
    {
        var root = AiJson.ParseObject(reply);
        if (root?["words"] is not JsonArray words) return null;
        var fixes = new List<LineFix>();
        foreach (var item in words)
        {
            if (item is not JsonObject w) continue;
            if (!AiJson.TryReadInt(w["n"], out var n) || n < 1 || n > suspects.Count) continue;
            // Only a clear "misheard": true changes the word.
            if (AiJson.TryReadBool(w["misheard"], out var misheard) && misheard)
            {
                var (heard, term) = suspects[n - 1];
                if (!fixes.Any(f => f.From == heard)) fixes.Add(new LineFix { From = heard, To = term });
            }
        }
        return fixes.Count > 0 ? fixes : null;
    }

    /// The AI's corrections, if every change it made turns a stretch into a glossary term; null when
    /// it changed anything else (or nothing). (For a reply that rewrites the line.)
    public static List<LineFix>? Accept(string before, string after, IEnumerable<string> termTexts)
    {
        after = after.Trim().Trim('"', '“', '”', '「', '」');
        if (after.Length == 0 || after == before) return null;
        var spellings = termTexts.Where(t => t.Length > 0).ToList();
        var fixes = new List<LineFix>();
        foreach (var (i1, i2, j1, j2) in Changes(before, after))
        {
            // The change must sit inside an occurrence of a term in the corrected line.
            var hit = spellings.SelectMany(t => Occurrences(after, t).Select(p => (Start: p, End: p + t.Length, Term: t)))
                .Where(o => o.Start <= j1 && j2 <= o.End).OrderBy(o => o.End - o.Start).FirstOrDefault();
            if (hit.Term == null) return null;
            // What was heard: the changed part plus the unchanged characters of the term around it.
            var start = i1 - (j1 - hit.Start);
            var len = (i2 - i1) + (j1 - hit.Start) + (hit.End - j2);
            if (start < 0 || len < 0 || start + len > before.Length) return null;
            var from = before.Substring(start, len);
            // A word for a word: dropping or adding words around the term is not a correction.
            if (Math.Abs(from.Length - hit.Term.Length) > 1) return null;
            if (!fixes.Any(f => f.From == from && f.To == hit.Term)) fixes.Add(new LineFix { From = from, To = hit.Term });
        }
        return fixes.Count > 0 ? fixes : null;
    }

    private static IEnumerable<int> Occurrences(string text, string part)
    {
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + 1, StringComparison.Ordinal))
            yield return at;
    }

    /// The differing stretches of two strings (by a longest common subsequence), as
    /// (before start, before end, after start, after end).
    public static List<(int, int, int, int)> Changes(string a, string b)
    {
        var n = a.Length; var m = b.Length;
        var l = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
            for (var j = m - 1; j >= 0; j--)
                l[i, j] = a[i] == b[j] ? l[i + 1, j + 1] + 1 : Math.Max(l[i + 1, j], l[i, j + 1]);
        var result = new List<(int, int, int, int)>();
        int x = 0, y = 0, sx = -1, sy = -1;
        while (x < n || y < m)
        {
            if (x < n && y < m && a[x] == b[y])
            {
                if (sx >= 0) { result.Add((sx, x, sy, y)); sx = -1; }
                x++; y++;
                continue;
            }
            if (sx < 0) { sx = x; sy = y; }
            if (y < m && (x == n || l[x, y + 1] >= l[x + 1, y])) y++; else x++;
        }
        if (sx >= 0) result.Add((sx, n, sy, m));
        return result;
    }
}

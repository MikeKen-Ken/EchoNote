using System.Text.RegularExpressions;

namespace Flora;

/// The other side's finished lines before they are recorded and translated: tidied, and joined to
/// the line before when a pause cut one sentence in two.
public static partial class HeardText
{
    private static readonly HashSet<char> Lead =
        ['.', ',', ';', ':', '!', '?', '…', '、', '，', '。', '；', '：', '！', '？', '-', '–', '—'];

    // Non-speech stage directions emitted by Whisper (e.g. "[laughter]", "(static buzzing)", "(music)", "♪ ... ♪").
    private static readonly Regex WhisperTags = new(
        @"(?:\s*[\[\(]\s*(?:laughter|laughing|laughs|music(?:\s+playing)?|(?:upbeat|soft|background)\s+music|applause|applauding|cheering|cough|coughing|sigh|sighs|sighing|silence|blank[_ ]audio|inaudible|indistinct|unintelligible|noise|static(?:\s+(?:buzzing|noise))?|buzz|buzzing|hum|humming|click|clicking|popping|crackle|crackling|hiss|hissing|whirring|beep|beeping|chime|groan|groaning|gasp|gasping|snicker|snickering|chuckle|chuckling|giggling|snort|bell|ringing|panting|breathing|inhales?|exhales?|sniffling|snoring|yawning|clearing\s+throat|throat\s+clearing|screaming|crying|sobbing|clapping|chewing|footsteps|door|typing|background\s+noise|mic\s+noise|feedback|distortion|sound\s+effect|video\s+play(?:ing)?|audio\s+cuts?\s+out|mumbling|whispering|foreign|speaking\s+[a-z]+)\s*[\]\)]\s*)|(?:\s*\[\s*(?:video\s+play(?:ing)?|blank[_ ]audio|music(?:\s+playing)?|static(?:\s+buzzing)?|noise)\s*(?:\]|(?=\s|$))\s*)|♪[^♪]*♪|🎵",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Lazy<Dictionary<char, char>> TradToSimp = new(() =>
    {
        var map = new Dictionary<char, char>(3000);
        using var stream = typeof(HeardText).Assembly.GetManifestResourceStream("Flora.t2s.txt");
        if (stream == null) return map;
        using var reader = new StreamReader(stream);
        string? line;
        while ((line = reader.ReadLine()) != null)
            if (line.Length >= 2) map[line[0]] = line[1];
        return map;
    });

    /// Converts Traditional Chinese characters to Simplified using the embedded table (zero-alloc when unchanged).
    public static string ToSimplified(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var map = TradToSimp.Value;
        if (map.Count == 0) return text;
        char[]? buf = null;
        for (var i = 0; i < text.Length; i++)
        {
            if (map.TryGetValue(text[i], out var simp))
            {
                buf ??= text.ToCharArray();
                buf[i] = simp;
            }
        }
        return buf == null ? text : new string(buf);
    }

    [GeneratedRegex(@"\s*[.。]{2,}|\s*…+")]
    private static partial Regex EllipsisRunsRegex();

    [GeneratedRegex(@"…(?:[\s,，]*…)+")]
    private static partial Regex RepeatedEllipsisRegex();

    [GeneratedRegex(@"([,，])(?:\s*[,，])+")]
    private static partial Regex RepeatedCommaRegex();

    [GeneratedRegex(@"[,，]\s*…|…\s*[,，]")]
    private static partial Regex CommaEllipsisRegex();

    [GeneratedRegex(@"\s+([,，.。…?？!！;；:：])")]
    private static partial Regex SpaceBeforePunctRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpaceRegex();

    /// Speech recognition leaves stray marks where it hears breaths and hesitations: "in..........",
    /// ", , that", or Whisper sound-effect markers like "[laughter]". Strip them before display/translation.
    public static string Clean(string text)
    {
        var s = WhisperTags.Replace(text, " ");
        s = EllipsisRunsRegex().Replace(s, "…");
        s = RepeatedEllipsisRegex().Replace(s, "…");
        s = RepeatedCommaRegex().Replace(s, "$1");
        s = CommaEllipsisRegex().Replace(s, "…");
        s = SpaceBeforePunctRegex().Replace(s, "$1");
        s = MultiSpaceRegex().Replace(s, " ");
        var i = 0;
        while (i < s.Length && (Lead.Contains(s[i]) || char.IsWhiteSpace(s[i]))) i++;
        return s[i..].Trim();
    }

    /// The longest pause, in seconds, that still joins two pieces of one sentence.
    public const double JoinGap = 1.5;
    /// A line this long takes nothing more: past it a translation is slow and the line hard to read.
    public const int JoinWords = 40;

    public static bool IsCjk(string s) => s.Any(c => c is >= '぀' and <= '鿿' or >= '가' and <= '힯');

    /// Whether `next` carries on `previous`, from the same voice, rather than starting a sentence.
    /// `cut`: the recognizer ended `previous` at a short pause, so its closing "." is a guess, not the
    /// speaker's: it is ignored when `next` starts in lower case.
    public static bool Continues(string previous, string next, double gap, bool cut)
    {
        if (gap < -0.5 || gap > JoinGap || previous.Length == 0 || next.Length == 0) return false;
        var size = IsCjk(previous) ? previous.Length / 2 : previous.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        if (size >= JoinWords) return false;
        return previous[^1] switch
        {
            '?' or '!' or '？' or '！' => false,
            '.' or '。' => cut && char.IsLower(next[0]),
            _ => true,
        };
    }

    // A short introductory clause in Chinese can get its own full stop at a comma
    // pause. Only repair one when the next clause has the same measured voice.
    private static readonly Regex Intro = new(
        @"^(?:(?:关于|關於|对于|對於|针对|針對|至于|至於|根据|根據|按照)[\p{IsCJKUnifiedIdeographs}\w ]+|[\p{IsCJKUnifiedIdeographs}\w ]+(?:会上|會上|会议中|會議中|过程中|過程中|的时候|的時候|情况下|情況下))。$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex MainClause = new(@"^(?:我|大家|咱们|咱們|他们|他們|对方|對方|客户|客戶|公司|需要|接下来|接下來|我们|我們|主要)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static bool IntroCandidate(string text) =>
        text.Length is >= 4 and <= 24 && text.EndsWith('。') && text[^2] is not ('了' or '吧' or '的' or '呢') && Intro.IsMatch(text);

    internal static string? JoinIntro(TranscriptLine previous, string next, int? voice, double gap,
        float[]? opening = null, float[]? continuation = null)
    {
        if (voice is not >= 0 || previous.ManualSpeaker || previous.Speaker != "them" ||
            gap is < -.1 or > .5 || !previous.SrcLang.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ||
            next.Length is < 4 or > 120 || !IntroCandidate(previous.Src) || !MainClause.IsMatch(next)) return null;
        // A sub-two-second opener may have a usable voiceprint but no cluster yet.
        if (previous.Voice != voice && (previous.Voice != null || !VoiceClusterer.Similar(opening, continuation))) return null;
        return previous.Src[..^1] + "，" + next;
    }

    /// The line being said, as shown: the recognizer re-hears only the last few seconds, so each new
    /// partial drops words from its start. Laid over what is already shown where they overlap, those
    /// words stay on screen instead of vanishing from the middle of the subtitle. With no overlap
    /// found the new partial is taken as it is.
    public static string Stitch(string shown, string next)
    {
        if (shown.Length == 0 || next.Length == 0) return next;
        var (s, sAt) = Letters(shown);
        var (n, nAt) = Letters(next);
        var size = IsCjk(next) ? 4 : 8;
        if (n.Length < size) return next;
        // The overlap may begin a word or two into the new partial (its first word misheard).
        for (var skip = 0; skip <= 3 && skip + size <= n.Length; skip++)
        {
            var at = s.LastIndexOf(n.Substring(skip, size), StringComparison.Ordinal);
            if (at < 0) continue;
            return at == 0 && skip == 0 ? next : shown[..sAt[at]] + next[nAt[skip]..];
        }
        return next;
    }

    /// Letters and digits only, lower case, with where each came from in the text.
    private static (string Text, int[] At) Letters(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        var at = new List<int>(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsLetterOrDigit(text[i])) continue;
            sb.Append(char.ToLowerInvariant(text[i]));
            at.Add(i);
        }
        return (sb.ToString(), at.ToArray());
    }

    public static string Join(string previous, string next, bool stripEllipsis = false)
    {
        var head = previous;
        if (stripEllipsis && head.EndsWith('…')) head = head[..^1].TrimEnd();
        if (head.EndsWith('.') && !head.EndsWith('…')) head = head[..^1];
        if (head.EndsWith('。')) head = head[..^1];
        return IsCjk(previous) ? head + next : head + " " + next;
    }
}

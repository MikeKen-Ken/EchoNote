using Flora.Localization;
using System.Text;

namespace Flora;

public sealed record Lang(string Name, string Code);

/// Language codes follow the translation endpoint's convention ("zh-CN", "en", "ja"…).
public static class Languages
{
    /// What the on-device recognizer (SenseVoice) can hear.
    public static readonly Lang[] Source =
    [
        new("中文", "zh-CN"),
        new("English", "en"),
        new("日本語", "ja"),
        new("한국어", "ko"),
        new("粤语", "yue"),
    ];

    public static readonly Lang[] Target =
    [
        new("简体中文", "zh-CN"),
        new("繁體中文", "zh-TW"),
        new("English", "en"),
        new("日本語", "ja"),
        new("한국어", "ko"),
        new("Русский", "ru"),
        new("Español", "es"),
        new("Français", "fr"),
        new("Deutsch", "de"),
        new("Português", "pt"),
    ];

    /// Spoken language choices for multilingual Whisper models ("auto" lets Whisper detect per clip).
    public static readonly Lang[] WhisperSource =
    [
        new("自动检测", "auto"),
        new("Русский (俄语)", "ru"),
        new("Deutsch (德语)", "de"),
        new("Français (法语)", "fr"),
        new("Español (西班牙语)", "es"),
        new("Português (葡萄牙语)", "pt"),
        new("Italiano (意大利语)", "it"),
        new("العربية (阿拉伯语)", "ar"),
        new("ไทย (泰语)", "th"),
        new("Tiếng Việt (越南语)", "vi"),
        new("Bahasa Indonesia (印尼语)", "id"),
        new("Türkçe (土耳其语)", "tr"),
        new("Polski (波兰语)", "pl"),
        new("Nederlands (荷兰语)", "nl"),
        new("Українська (乌克兰语)", "uk"),
        new("हिन्दी (印地语)", "hi"),
        new("English", "en"),
        new("中文", "zh-CN"),
        new("日本語", "ja"),
        new("한국어", "ko"),
    ];

    /// Maps a system language tag ("zh-Hans-CN", "en-US", "zh-TW") to a translation code.
    public static string TranslationCode(string systemTag)
    {
        var parts = systemTag.Split('-');
        var lang = parts[0].ToLowerInvariant();
        if (lang != "zh") return lang;
        if (parts.Any(p => p.Equals("Hant", StringComparison.OrdinalIgnoreCase))) return "zh-TW";
        if (parts.Any(p => p.Equals("Hans", StringComparison.OrdinalIgnoreCase))) return "zh-CN";
        if (parts.Any(p => p is "TW" or "HK" or "MO")) return "zh-TW";
        return "zh-CN";
    }

    /// The reader's own language under "follow system": Chinese when the system list has it,
    /// otherwise the first system language. Subtitles, notes and speak-back all start from it.
    public static string MyLanguage(IReadOnlyList<string> prefs) =>
        Supported(prefs).FirstOrDefault(c => c.StartsWith("zh")) ?? Supported(prefs).FirstOrDefault() ?? "zh-CN";

    /// What "follow system" translates into: my language, unless that is what they speak; then the
    /// next system language, or between Chinese and English when the system has no other.
    public static string FollowSystemTarget(string? source, IReadOnlyList<string> prefs)
    {
        var mine = MyLanguage(prefs);
        if (source == null || !SameLanguage(source, mine)) return mine;
        return Supported(prefs).FirstOrDefault(c => !SameLanguage(c, mine))
               ?? (mine.StartsWith("zh") ? "en" : "zh-CN");
    }

    /// The system languages we can translate into, in the system's order. A language added for a
    /// keyboard or by accident (Albanian, say) must never become what the subtitles are written in.
    private static IEnumerable<string> Supported(IReadOnlyList<string> prefs) =>
        prefs.Select(TranslationCode).Where(c => Target.Any(t => t.Code == c));

    /// "zh-CN" and "zh-TW" are one spoken language: Chinese speech is never "translated" into Chinese.
    public static bool SameLanguage(string a, string b)
    {
        static string Base(string c) => c.StartsWith("zh") || c == "yue" ? "zh" : c.Split('-')[0];
        return Base(a) == Base(b);
    }

    public static string TargetName(string code) =>
        Target.FirstOrDefault(l => l.Code == code)?.Name ?? Source.FirstOrDefault(l => l.Code == code)?.Name ?? code;

    /// The language's name inside Chinese UI copy ("系统里没有英语语音").
    public static string ChineseName(string code) => L.T(code switch
    {
        "zh-CN" => "简体中文",
        "zh-TW" => "繁体中文",
        "yue" => "粤语",
        "en" => "英语",
        "ja" => "日语",
        "ko" => "韩语",
        "es" => "西班牙语",
        "fr" => "法语",
        "de" => "德语",
        "pt" => "葡萄牙语",
        "ru" => "俄语",
        _ => code,
    });

    /// CJK text is joined without spaces.
    public static string Joiner(string code) => code.StartsWith("zh") || code is "ja" or "yue" ? "" : " ";

    public static string EnglishName(string code) => code switch
    {
        "zh-CN" => "Simplified Chinese",
        "zh-TW" => "Traditional Chinese",
        "yue" => "Cantonese",
        "en" => "English",
        "ja" => "Japanese",
        "ko" => "Korean",
        "es" => "Spanish",
        "fr" => "French",
        "de" => "German",
        "pt" => "Portuguese",
        "ru" => "Russian",
        "it" => "Italian",
        "ar" => "Arabic",
        "th" => "Thai",
        "vi" => "Vietnamese",
        "hi" => "Hindi",
        "uk" => "Ukrainian",
        "tr" => "Turkish",
        "pl" => "Polish",
        "nl" => "Dutch",
        "id" => "Indonesian",
        "auto" => "the spoken language",
        _ => code,
    };

    /// The language a recognized line is in, from the recognizer's tag (or forced Whisper language)
    /// when there is one, else from its script. In multilingual mode (Whisper), non-CJK scripts like
    /// Cyrillic/Arabic/Thai are detected directly and accented Latin falls back to "auto" rather than "en".
    public static string FromRecognizer(string? tag, string text, bool multilingual = false)
    {
        var cleanTag = tag?.Trim('<', '|', '>', ' ').ToLowerInvariant();
        switch (cleanTag)
        {
            case "zh" or "zh-cn": return "zh-CN";
            case "zh-tw": return "zh-TW";
            case "en": return "en";
            case "ja": return "ja";
            case "ko": return "ko";
            case "yue": return "yue";
            case "ru" or "fr" or "de" or "es" or "pt" or "it" or "ar" or "th" or "vi" or "hi" or "uk" or "tr" or "pl" or "nl" or "id":
                return cleanTag;
        }
        int kana = 0, hangul = 0, han = 0, cyrillic = 0, arabic = 0, thai = 0, devanagari = 0, latin = 0;
        foreach (var ch in text)
        {
            if (ch is >= '぀' and <= 'ヿ') kana++;
            else if (ch is >= '가' and <= '힯') hangul++;
            else if (ch is >= '一' and <= '鿿') han++;
            else if (ch is >= '\u0400' and <= '\u04FF') cyrillic++;
            else if (ch is >= '\u0600' and <= '\u06FF') arabic++;
            else if (ch is >= '\u0E00' and <= '\u0E7F') thai++;
            else if (ch is >= '\u0900' and <= '\u097F') devanagari++;
            else if (char.IsLetter(ch)) latin++;
        }
        if (kana > 0 && kana * 4 >= han) return "ja";
        if (hangul > 0) return "ko";
        if (han > 0 && han * 2 >= latin / 4) return "zh-CN";
        if (cyrillic > 0) return "ru";
        if (arabic > 0) return "ar";
        if (thai > 0) return "th";
        if (devanagari > 0) return "hi";
        // Under multilingual Whisper auto-detect, pure Latin text may be German/French/Spanish without
        // diacritics: return "auto" so translators detect it instead of skipping English targets.
        if (multilingual) return "auto";
        return "en";
    }

    /// CJK share of the letters in `text`, for checking a reply is in the language asked for.
    public static (int Cjk, int Letters) CjkShare(string text)
    {
        int cjk = 0, letters = 0;
        foreach (var r in text.EnumerateRunes())
        {
            if (!Rune.IsLetter(r)) continue;
            letters++;
            if (r.Value is >= 0x3040 and <= 0x9FFF or >= 0xAC00 and <= 0xD7AF) cjk++;
        }
        return (cjk, letters);
    }
}

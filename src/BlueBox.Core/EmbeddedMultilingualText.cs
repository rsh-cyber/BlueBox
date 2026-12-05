namespace BlueBox.Core;

public static partial class EmbeddedMultilingualText
{
    public const string EmbeddedMultilingualEvidence = "内嵌多语槽位";
    public const string SystemLanguageConfigEvidence = "系统界面多语配置";

    public static string? CanonicalLanguageBucket(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return null;
        string key = language.Trim().Replace('_', '-').ToLowerInvariant();
        return key switch
        {
            "zh" or "zh-hans" or "zh-cn" or "zh-sg" or "cn" or "chs" or "schinese" or "chinese" or
                "simplified-chinese" or "简体中文" => "zh-Hans",
            "zh-hant" or "zh-tw" or "zh-hk" or "zh-mo" or "tw" or "cht" or "tchinese" or "traditional-chinese" or
                "繁体中文" or "繁體中文" => "zh-Hant",
            "ja" or "jp" or "japanese" or "日语" => "ja",
            "en" or "english" or "英语" => "en",
            _ when key.StartsWith("zh-hans-", StringComparison.Ordinal) => "zh-Hans",
            _ when key.StartsWith("zh-hant-", StringComparison.Ordinal) => "zh-Hant",
            _ when key.StartsWith("ja-", StringComparison.Ordinal) => "ja",
            _ when key.StartsWith("en-", StringComparison.Ordinal) => "en",
            _ => "other",
        };
    }

    public static int LanguagePriority(string? language) => CanonicalLanguageBucket(language) switch
    {
        "zh-Hans" => 0,
        "zh-Hant" => 1,
        "en" => 2,
        "ja" => 3,
        "other" => 4,
        _ => 5,
    };

    public static string LanguageDisplayName(string? language) => CanonicalLanguageBucket(language) switch
    {
        "zh-Hans" => "简体中文",
        "zh-Hant" => "繁体中文",
        "en" => "英语",
        "ja" => "日语",
        "other" => "其他",
        _ => "未标语种",
    };

    public static bool IsEmbeddedReading(PatchReading reading) => HasEvidence(reading.Evidence, EmbeddedMultilingualEvidence) ||
        HasEvidence(reading.Evidence, SystemLanguageConfigEvidence);

    public static bool IsCoveredVariant(DialogueLine line, ScriptTextVariant variant) => line.PatchReadings?.Any(reading =>
        reading.Script == line.SourceScript && CanonicalLanguageBucket(reading.Language) != null && IsEmbeddedReading(reading) &&
        reading.Text == variant.Text && reading.Speaker == variant.Speaker &&
        (!reading.Evidence.StartsWith(EmbeddedMultilingualEvidence + " · PSB slot ", StringComparison.Ordinal) ||
            reading.Location == $"{line.SourceScope}.slots[{variant.Slot}]")) == true;

    public static string? PreferredChinese(IEnumerable<PatchReading> readings)
    {
        string? traditional = null;
        foreach (var reading in readings)
        {
            if (string.IsNullOrWhiteSpace(reading.Text)) continue;
            switch (CanonicalLanguageBucket(reading.Language))
            {
                case "zh-Hans": return reading.Text;
                case "zh-Hant": traditional ??= reading.Text; break;
            }
        }
        return traditional;
    }

    internal static bool IsLanguageKey(string? key)
    {
        if (key is not { Length: > 0 and <= 32 }) return false;
        if (key == "other" || CanonicalLanguageBucket(key) is not (null or "other")) return true;
        string[] parts = key.Split('-', '_');
        return parts[0].Length is 2 or 3 && parts[0].All(char.IsAsciiLetter) &&
            parts.Skip(1).All(part => part.Length is >= 2 and <= 8 && part.All(char.IsAsciiLetterOrDigit));
    }

    private static bool HasEvidence(string evidence, string marker) => evidence == marker ||
        evidence.StartsWith(marker + " · ", StringComparison.Ordinal);
}

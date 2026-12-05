using System.Globalization;

namespace BlueBox.Core;

internal static class UnityDialogueNames
{
    internal const int MaxBytes = 16 * 1024 * 1024;
    internal const int MaxRows = 200_000;
    internal const int MaxText = 128 * 1024;

    private static readonly HashSet<string> LanguageCodes = CultureInfo.GetCultures(CultureTypes.NeutralCultures)
        .SelectMany(culture => new[] { culture.TwoLetterISOLanguageName, culture.ThreeLetterISOLanguageName })
        .Where(code => code.Length is 2 or 3).ToHashSet(StringComparer.Ordinal);

    internal static string Field(string value)
    {
        if (value.StartsWith("m_", StringComparison.OrdinalIgnoreCase)) value = value[2..];
        return string.Concat(value.Where(char.IsAsciiLetterOrDigit)).ToLowerInvariant();
    }

    internal static bool IsLabel(string value) => value is "label" or "section" or "scene" or "chapter" or "route" or "sceneid";
    internal static bool IsKey(string value) => value is "key" or "id" or "lineid" or "linekey" or "stringid";
    internal static bool IsSpeaker(string value) => value is "speaker" or "character" or "actor" or "name";
    internal static bool IsText(string value) => value is "text" or "line" or "content" or "dialogue" or "translation" or "value";
    internal static bool IsSourceLocale(string value) => value is "sourcelanguage" or "sourcelocale" or
        "defaultlanguage" or "defaultlocale" or "originallanguage" or "originallocale";
    internal static bool IsLanguageCode(string value) => value is "code" or "locale" or "language" or "languageid" or "localeid" or "suffix" or "postfix" ||
        value.EndsWith("languagepostfix", StringComparison.Ordinal) || value.EndsWith("languagecode", StringComparison.Ordinal) ||
        value.EndsWith("localecode", StringComparison.Ordinal) || value.EndsWith("localesuffix", StringComparison.Ordinal);

    internal static bool IsDialogue(string value)
    {
        string name = Field(value);
        return name is "lines" or "story" or "stories" or "scenario" or "scripts" or "utterances" or "translations" or "messages" ||
            name.Contains("dialogue", StringComparison.Ordinal) || name.Contains("localization", StringComparison.Ordinal) ||
            name.Contains("localisation", StringComparison.Ordinal) || name.Contains("dialogrecord", StringComparison.Ordinal) ||
            name is "dialog" or "dialogs" or "storylines" or "storytext" or "scenariotext" or "scriptlines";
    }

    internal static bool Technical(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        foreach (string segment in path.Replace('\\', '/').Split('/'))
        {
            string name = Field(segment);
            if (name.StartsWith("license", StringComparison.Ordinal) || name.StartsWith("licence", StringComparison.Ordinal) ||
                name.StartsWith("readme", StringComparison.Ordinal) || name.StartsWith("linebreaking", StringComparison.Ordinal) ||
                name.StartsWith("tmpsettings", StringComparison.Ordinal) || name.StartsWith("textmeshpro", StringComparison.Ordinal) ||
                name.StartsWith("shader", StringComparison.Ordinal) || name.StartsWith("font", StringComparison.Ordinal) ||
                name.StartsWith("copyright", StringComparison.Ordinal) || name.StartsWith("notice", StringComparison.Ordinal) ||
                name is "settings" or "config" or "configuration" or "manifest" or "typography" ||
                name is "settingsjson" or "configjson" or "configurationjson" or "manifestjson") return true;
        }
        return false;
    }

    internal static bool DialogueText(string value) => value.Length <= MaxText &&
        !value.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t'));

    internal static bool KeyToken(string value) => value.Length <= 1024 && !string.IsNullOrWhiteSpace(value) &&
        !value.Any(char.IsControl);

    internal static string? LocaleToken(string value)
    {
        if (value.Length is < 2 or > 35) return null;
        string[] parts = value.Replace('_', '-').Split('-');
        if (parts.Length > 5 || parts[0].Length is < 2 or > 3 || !parts[0].All(char.IsAsciiLetter) ||
            parts.Skip(1).Any(part => part.Length is < 2 or > 8 || !part.All(char.IsAsciiLetterOrDigit))) return null;
        return string.Join('-', parts).ToLowerInvariant();
    }

    internal static string? KnownLocale(string value, IReadOnlySet<string> declared)
    {
        string? token = LocaleToken(value);
        if (token == null || declared.Contains(token)) return token;
        string[] parts = token.Split('-');
        if (!LanguageCodes.Contains(parts[0])) return null;
        // Name-derived locale suffixes require ISO-style language / script / region spelling.
        if (parts.Length > 3 || parts.Skip(1).Any(part =>
            !(part.Length is 2 or 4 && part.All(char.IsAsciiLetter) || part.Length == 3 && part.All(char.IsAsciiDigit)))) return null;
        return token;
    }

    internal static (string Stem, string? Locale) Unlocalize(string name, IReadOnlySet<string> declared)
    {
        name = WithoutTextExtension(name);
        if (KnownLocale(name, declared) is { } only) return ("", only);
        foreach (string prefix in new[] { "language", "locale", "lang" })
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                KnownLocale(name[prefix.Length..], declared) is { } locale) return (prefix, locale);
        for (int i = Math.Max(1, name.Length - 36); i < name.Length - 2; i++)
        {
            if (name[i] is not ('_' or '-' or '.' or ' ' or '(')) continue;
            int end = name.EndsWith(')') && name[i] == '(' ? name.Length - 1 : name.Length;
            if (KnownLocale(name[(i + 1)..end], declared) is { } suffix) return (name[..i], suffix);
        }
        return (name, null);
    }

    internal static string WithoutTextExtension(string path)
    {
        int dot = path.LastIndexOf('.');
        return dot >= 0 && path[dot..].ToLowerInvariant() is ".json" or ".csv" or ".tsv" or ".txt" or ".asset" or ".bytes" or
            ".cy" or ".unity3d" or ".bundle" or ".assets" ? path[..dot] : path;
    }

    internal static bool IsChinese(string? locale) => locale == "zh" || locale?.StartsWith("zh-", StringComparison.Ordinal) == true;
}

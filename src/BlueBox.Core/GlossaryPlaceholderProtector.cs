using System.Text;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

public sealed partial class GlossaryPlaceholderProtector
{
    public sealed record ProtectedText(string MaskedText, IReadOnlyList<string> Replacements, bool XmlMode, string Prefix)
    {
        public bool HasReplacements => Replacements.Count > 0;

        public string Restore(string translated)
        {
            if (string.IsNullOrEmpty(translated)) return translated;
            if (!HasReplacements) return translated;

            if (XmlMode)
            {
                var restored = new StringBuilder(translated.Length);
                int cursor = 0;
                foreach (Match match in XmlTagPattern().Matches(translated))
                {
                    restored.Append(UnescapeXml(translated[cursor..match.Index]));
                    if (int.TryParse(match.Groups[1].Value, out int index) && (uint)index < (uint)Replacements.Count)
                        restored.Append(Replacements[index]);
                    else
                        restored.Append(match.Value);
                    cursor = match.Index + match.Length;
                }
                restored.Append(UnescapeXml(translated[cursor..]));
                return restored.ToString();
            }

            string pattern = $@"(?<![A-Za-z0-9]){Regex.Escape(Prefix)}(\d+)X(?![A-Za-z0-9])";
            return Regex.Replace(translated, pattern, match =>
            {
                if (int.TryParse(match.Groups[1].Value, out int index) && (uint)index < (uint)Replacements.Count)
                    return Replacements[index];
                return match.Value;
            }, RegexOptions.IgnoreCase);
        }
    }

    public static ProtectedText Protect(string original, IReadOnlyList<GlossaryEntry>? glossary, bool xmlMode)
    {
        if (string.IsNullOrEmpty(original) || glossary is not { Count: > 0 })
            return new(original, [], xmlMode, "");

        var candidates = glossary
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Source) && !string.IsNullOrWhiteSpace(entry.Target) &&
                original.Contains(entry.Source, StringComparison.Ordinal))
            .OrderByDescending(entry => entry.Source.Length)
            .ThenBy(entry => entry.Source, StringComparer.Ordinal)
            .ToArray();
        if (candidates.Length == 0)
            return new(original, [], xmlMode, "");

        string prefix = xmlMode ? "" : ChooseSafePrefix(original);
        var replacements = new List<string>();
        var output = new StringBuilder(original.Length + 32);
        int cursor = 0;

        while (cursor < original.Length)
        {
            GlossaryEntry? matched = null;
            foreach (var candidate in candidates)
            {
                if (original.AsSpan(cursor).StartsWith(candidate.Source.AsSpan(), StringComparison.Ordinal))
                {
                    matched = candidate;
                    break;
                }
            }

            if (matched != null)
            {
                int index = replacements.Count;
                replacements.Add(matched.Target);
                if (xmlMode) output.Append("<x id=\"").Append(index).Append("\"/>");
                else output.Append(prefix).Append(index).Append('X');
                cursor += matched.Source.Length;
            }
            else
            {
                char ch = original[cursor++];
                if (xmlMode) AppendXmlEscaped(output, ch);
                else output.Append(ch);
            }
        }

        if (replacements.Count == 0)
            return new(original, [], xmlMode, "");

        return new(output.ToString(), replacements, xmlMode, prefix);
    }

    private static string ChooseSafePrefix(string original)
    {
        string prefix = "BBTRM";
        int attempt = 0;
        while (original.Contains(prefix, StringComparison.OrdinalIgnoreCase))
        {
            attempt++;
            prefix = $"BBTRM{attempt}Q";
        }
        return prefix;
    }

    private static void AppendXmlEscaped(StringBuilder builder, char ch)
    {
        switch (ch)
        {
            case '&': builder.Append("&amp;"); break;
            case '<': builder.Append("&lt;"); break;
            case '>': builder.Append("&gt;"); break;
            default: builder.Append(ch); break;
        }
    }

    private static string UnescapeXml(string value)
    {
        if (!value.Contains('&', StringComparison.Ordinal)) return value;
        return value
            .Replace("&lt;", "<", StringComparison.Ordinal)
            .Replace("&gt;", ">", StringComparison.Ordinal)
            .Replace("&quot;", "\"", StringComparison.Ordinal)
            .Replace("&apos;", "'", StringComparison.Ordinal)
            .Replace("&#39;", "'", StringComparison.Ordinal)
            .Replace("&amp;", "&", StringComparison.Ordinal);
    }

    [GeneratedRegex(@"<\s*x\b[^>]*?\bid\s*=\s*[""']?(\d+)[""']?[^>]*/?\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex XmlTagPattern();
}

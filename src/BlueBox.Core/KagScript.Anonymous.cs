using System.Text;

namespace BlueBox.Core;

internal static partial class KagScript
{
    internal const int AnonymousLimit = MaxScript;

    // A TextStream is an encoding, not a script signature. Keep the original line
    // numbers for the dialogue witness and run the parser over the same view we vetted.
    internal static bool TryAnonymous(string source, CancellationToken token, out string script)
    {
        script = "";
        if (source.AsSpan().IndexOfAny('[', '@') < 0) return false;
        bool inComment = false, inScript = false, cue = false;
        int code = 0, active = 0, flow = 0, labels = 0, pages = 0, body = 0;
        var clean = new StringBuilder(source.Length);
        using var reader = new StringReader(source);
        while (reader.ReadLine() is { } raw)
        {
            token.ThrowIfCancellationRequested();
            string line = WithoutComments(raw, ref inComment).Trim();
            if (line.Length > 0)
            {
                if (inScript)
                {
                    if (line.Equals("@endscript", StringComparison.OrdinalIgnoreCase) ||
                        line.Equals("[endscript]", StringComparison.OrdinalIgnoreCase))
                        inScript = false;
                    line = "";
                }
                else if (line.Equals("@iscript", StringComparison.OrdinalIgnoreCase) ||
                         line.Equals("[iscript]", StringComparison.OrdinalIgnoreCase))
                {
                    inScript = true;
                    line = "";
                }
                else if (LooksLikeCode(line))
                {
                    code++;
                    line = "";
                }
                else
                {
                    active++;
                    if (line.StartsWith('*') && line.Length > 1 && !char.IsWhiteSpace(line[1]))
                        labels++;
                    else
                    {
                        bool words = false;
                        foreach (var tag in Tokens(line))
                        {
                            switch (tag.Name)
                            {
                                case "":
                                    words |= tag.Data.Any(char.IsLetterOrDigit);
                                    break;
                                case "p" or "pl" or "l":
                                    pages++;
                                    break;
                                case "name" or "speaker" or "voice" or "playse":
                                    if (Value(tag, tag.Name is "name" or "speaker" ? "name" : "storage").Length > 0)
                                    {
                                        cue = true;
                                        flow++;
                                    }
                                    break;
                                case "jump" or "call" or "link" or "select" or "choice" or "button":
                                    if (tag.Data.Contains('=')) flow++;
                                    break;
                                case "endlink" or "return" or "endif" or "cm" or "ct":
                                    flow++;
                                    break;
                            }
                        }
                        if (words) body++;
                    }
                }
            }
            clean.Append(line).Append('\n');
        }
        // Jump/call, link/button and [r] are common in system menus and macros.
        // Control flow can corroborate a message boundary, never establish one.
        // Named .ks files keep the normal KAG path.
        if (code >= 2 && code >= active || body == 0 ||
            !cue && (pages == 0 || flow + pages + labels < 2)) return false;
        script = clean.ToString();
        return true;
    }

    private static bool LooksLikeCode(string line)
    {
        if (line[0] is '@' or '[' or '*') return false;
        if (line[0] is '{' or '}' or '#' || line.EndsWith('{') || line.EndsWith(");", StringComparison.Ordinal))
            return true;
        int end = line.AsSpan().IndexOfAny(" \t({");
        if ((end < 0 ? line : line[..end]) is "var" or "const" or "function" or "class" or "property" or "return" or
            "if" or "else" or "for" or "while" or "switch" or "case" or "break" or "try" or "catch" or "throw")
            return true;
        int equals = line.IndexOf('=');
        if (equals <= 0) return false;
        // Attributes inside a KAG command are not top-level assignments.
        int bracket = line.IndexOf('[');
        return bracket < 0 || equals < bracket || line.AsSpan(0, equals).Contains(']');
    }

    private static string WithoutComments(string line, ref bool inBlock)
    {
        if (!inBlock && line.AsSpan().TrimStart().StartsWith(";")) return "";
        int start = 0;
        char quote = '\0';
        StringBuilder? result = null;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i], next = i + 1 < line.Length ? line[i + 1] : '\0';
            if (inBlock)
            {
                if (c == '*' && next == '/') { inBlock = false; start = i + 2; i++; }
                continue;
            }
            if (quote != '\0')
            {
                if (c == '\\') i++;
                else if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'' && (i == 0 || !char.IsLetterOrDigit(line[i - 1]))) quote = c;
            bool semicolon = c == ';' && (i == start || char.IsWhiteSpace(line[i - 1]));
            if (!semicolon && (c != '/' || next is not ('/' or '*'))) continue;
            result ??= new StringBuilder(line.Length);
            result.Append(line, start, i - start);
            if (semicolon || next == '/') return result.ToString();
            inBlock = true;
            i++;
        }
        if (inBlock) return result?.ToString() ?? "";
        return result?.Append(line, start, line.Length - start).ToString() ?? line[start..];
    }
}

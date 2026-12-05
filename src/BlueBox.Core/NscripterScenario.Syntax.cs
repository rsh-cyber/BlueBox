using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static partial class NscripterScenario
{
    private enum StatementKind { Label, Display, Command, Barrier }

    private readonly record struct Statement(Script Script, StatementKind Kind, int Offset, int Line, string Name, string Value)
    {
        internal bool IsLabel(string name) => Kind == StatementKind.Label && Name == name;
        internal bool IsCommand(string name, string value) => Kind == StatementKind.Command &&
            BuiltIn(Name) == name && Value == value;
    }

    private sealed record Settings(HashSet<string> Shadowed, bool English, bool UnknownSubroutines);
    private sealed record Fragment(string Text, int Offset);

    private static readonly HashSet<string> DelimitedCommands = new(Names)
    {
        "nsa", "arc", "game", "defsub", "luasub", "luacall", "english", "clickstr", "textgosub", "pretextgosub",
        "linepage", "autoclick", "pagetag", "zenkakko", "voicevol", "defvoicevol", "mov", "numalias", "stralias",
        "bg", "ld", "lsp", "lsph", "spbtn", "btndef", "setwindow2", "bgm", "wave", "dwave", "dwaveloop",
        "dwaveplay", "dwaveplayloop", "dwaveload", "dwavestop", "waveloop", "wavestop", "wait", "print",
    };

    private static readonly HashSet<string> ControlFlow = new(Names)
    {
        "if", "notif", "for", "next", "break", "goto", "gosub", "jumpf", "jumpb", "return", "end", "reset",
    };

    private static IEnumerable<Statement> Scan(Script script, CancellationToken token)
    {
        string text = script.Text;
        int offset = script.BomLength;
        int line = 1;
        for (int start = 0; start < text.Length; line++)
        {
            token.ThrowIfCancellationRequested();
            int end = text.AsSpan(start).IndexOfAny('\r', '\n');
            end = end < 0 ? text.Length : start + end;
            foreach (var statement in ScanLine(script, text[start..end], offset, line)) yield return statement;
            int next = end;
            if (next < text.Length && text[next++] == '\r' && next < text.Length && text[next] == '\n') next++;
            offset += script.Encoding.GetByteCount(text.AsSpan(start, next - start));
            start = next;
        }
    }

    private static IEnumerable<Statement> ScanLine(Script script, string text, int offset, int line)
    {
        int counted = 0;
        int position = SkipSpace(text, 0);
        bool first = true;
        while (position < text.Length && text[position] != ';')
        {
            offset += script.Encoding.GetByteCount(text.AsSpan(counted, position - counted));
            counted = position;
            char heading = text[position];
            if (heading == '*')
            {
                int stars = position + 1;
                while (stars < text.Length && text[stars] == '*') stars++;
                int begin = SkipSpace(text, stars);
                int end = IdentifierEnd(text, begin);
                int suffix = SkipSpace(text, end);
                if (!first || begin == end)
                {
                    yield return new(script, StatementKind.Barrier, offset, line, "label", text[position..]);
                    yield break;
                }
                yield return new(script, StatementKind.Label, offset, line, text[begin..end].ToLowerInvariant(), "");
                if (suffix == text.Length || text[suffix] == ';') yield break;
                position = text[suffix] == ':' ? SkipSpace(text, suffix + 1) : suffix;
            }
            else if (IsDisplayHeading(heading))
            {
                // A display token consumes the physical line. Colons and semicolons can be text here.
                yield return new(script, StatementKind.Display, offset, line, "", text[position..]);
                yield break;
            }
            else if (char.IsAsciiLetter(heading) || heading == '_')
            {
                int nameEnd = IdentifierEnd(text, position);
                string name = text[position..nameEnd].ToLowerInvariant();
                if (!DelimitedCommands.Contains(BuiltIn(name)) && !IsNumberedVoice(name))
                {
                    yield return new(script, StatementKind.Barrier, offset, line, name, text[nameEnd..].Trim());
                    yield break;
                }
                int end = FindDelimiter(text, nameEnd);
                if (end < 0)
                {
                    yield return new(script, StatementKind.Barrier, offset, line, name, text[nameEnd..].Trim());
                    yield break;
                }
                if (IsNumberedVoice(name) && (end == text.Length || text[end] != ':'))
                {
                    yield return new(script, StatementKind.Barrier, offset, line, name, text[nameEnd..].Trim());
                    yield break;
                }
                yield return new(script, StatementKind.Command, offset, line, name, text[nameEnd..end].Trim());
                if (end == text.Length || text[end] == ';') yield break;
                position = SkipSpace(text, end + 1);
            }
            else
            {
                yield return new(script, StatementKind.Barrier, offset, line, "", text[position..]);
                yield break;
            }
            first = false;
        }
    }

    private static bool IsDisplayHeading(char value) => value >= 0x80 || char.IsAsciiDigit(value) ||
        value is '@' or '\\' or '/' or '$' or '%' or '?' or '[' or '(' or '<' or '`' or '>' or '!' or '#';

    private static int SkipSpace(string text, int position)
    {
        while (position < text.Length && text[position] is ' ' or '\t') position++;
        return position;
    }

    private static int IdentifierEnd(string text, int position)
    {
        while (position < text.Length && (char.IsAsciiLetterOrDigit(text[position]) || text[position] == '_')) position++;
        return position;
    }

    private static string BuiltIn(string command) => command.StartsWith('_') ? command[1..] : command;

    private static bool IsNumberedVoice(string name) => name.Length is > 2 and <= 18 &&
        name.StartsWith("dv", StringComparison.Ordinal) && name.AsSpan(2).IndexOfAnyExceptInRange('0', '9') < 0;

    private static int FindDelimiter(string text, int offset)
    {
        char quote = '\0';
        for (int i = offset; i < text.Length; i++)
        {
            char value = text[i];
            if (quote != '\0')
            {
                if (value == quote) quote = '\0';
            }
            else if (value is '"' or '`') quote = value;
            else if (value is ':' or ';') return i;
        }
        return quote == '\0' ? text.Length : -1;
    }

    private static bool IsProgramStatement(Statement statement, Settings settings) => statement.Kind switch
    {
        StatementKind.Display => TryText(statement, settings, out var fragments, out _) && fragments.Count > 0,
        StatementKind.Command => IsResourceCommand(BuiltIn(statement.Name)) && IsBuiltInCall(statement, settings) &&
            TryResource(statement, out _),
        StatementKind.Barrier => IsBuiltInCall(statement, settings) && (EndsSection(statement) ||
            BuiltIn(statement.Name) == "gosub" && IsStaticLabelArgument(statement.Value)),
        _ => false,
    };

    private static bool EndsSection(Statement statement) => BuiltIn(statement.Name) switch
    {
        "end" or "return" => EndOfArguments(statement.Value) ||
            BuiltIn(statement.Name) == "return" && IsStaticLabelArgument(statement.Value),
        "goto" => IsStaticLabelArgument(statement.Value),
        _ => false,
    };

    private static bool IsStaticLabelArgument(string text)
    {
        if (!text.StartsWith('*')) return false;
        int start = SkipSpace(text, 1);
        int end = IdentifierEnd(text, start);
        return end > start && EndOfArguments(text[SkipSpace(text, end)..]);
    }

    private static bool EndOfArguments(string remaining) => remaining.Length == 0 || remaining[0] is ':' or ';';

    private static Settings ReadSettings(ReadOnlySpan<Statement> definition)
    {
        var shadowed = new HashSet<string>(Names);
        bool english = false;
        bool unknownSubroutines = false;
        foreach (var statement in definition)
        {
            if (statement.IsCommand("english", "") && !shadowed.Contains("english")) english = true;
            if (BuiltIn(statement.Name) is "defsub" or "luasub")
            {
                if (statement.Kind == StatementKind.Command && statement.Value.Length > 0 &&
                    (char.IsAsciiLetter(statement.Value[0]) || statement.Value[0] == '_') &&
                    IdentifierEnd(statement.Value, 0) == statement.Value.Length)
                    shadowed.Add(statement.Value);
                else unknownSubroutines = true;
            }
            else if (ControlFlow.Contains(BuiltIn(statement.Name)) &&
                (statement.Value.Contains("defsub", StringComparison.OrdinalIgnoreCase) ||
                statement.Value.Contains("luasub", StringComparison.OrdinalIgnoreCase))) unknownSubroutines = true;
        }
        return new(shadowed, english, unknownSubroutines);
    }

    private static bool TryText(Statement statement, Settings settings, out List<Fragment> fragments, out bool oneWait)
    {
        string source = statement.Value;
        var result = new List<Fragment>();
        fragments = result;
        oneWait = false;
        bool singleByte = source[0] == '`' || source[0] == '>' && settings.English;
        if (source[0] == '>' && !singleByte) return false;
        int start = singleByte ? 1 : 0;
        int close = source[0] == '`' ? source.IndexOf('`', start) : -1;
        if (close >= 0 && source.AsSpan(close + 1).Trim().IndexOfAnyExcept('@', '\\') >= 0) return false;

        int waits = 0;
        int lastWait = -1;
        int textStart = -1;
        int counted = 0;
        int byteOffset = statement.Offset;
        var text = new StringBuilder();
        void Flush()
        {
            string display = text.ToString().Trim(' ', '\t');
            if (!string.IsNullOrWhiteSpace(display))
            {
                byteOffset += statement.Script.Encoding.GetByteCount(source.AsSpan(counted, textStart - counted));
                counted = textStart;
                result.Add(new(display, byteOffset));
            }
            text.Clear();
            textStart = -1;
        }

        for (int i = start; i < source.Length; i++)
        {
            char value = source[i];
            if (i == close) continue;
            if (value == '\\' || value == '@')
            {
                waits++;
                lastWait = i;
                Flush();
                continue;
            }
            if (value is '$' or '%' or '`' || !singleByte && value is ('?' or '[' or ']' or '(' or ')' or '<' or '>' or '{' or '}' or '〖' or '〗') ||
                value == '_' && i + 1 < source.Length && source[i + 1] is ('@' or '\\')) return false;
            if (value == '#')
            {
                if (i + 7 > source.Length || !IsColor(source.AsSpan(i, 7))) return false;
                i += 6;
                continue;
            }
            if (value == '/')
            {
                if (source.AsSpan(i + 1).Trim().IsEmpty) break;
                return false;
            }
            if (value == '!' && i + 1 < source.Length && source[i + 1] is 'w' or 'd' or 's')
            {
                i += 2;
                if (i < source.Length && source[i - 1] == 's' && source[i] == 'd') continue;
                if (i == source.Length || !char.IsAsciiDigit(source[i])) return false;
                while (i + 1 < source.Length && char.IsAsciiDigit(source[i + 1])) i++;
                continue;
            }
            if (textStart < 0 && value is not (' ' or '\t')) textStart = i;
            text.Append(value);
        }
        Flush();
        oneWait = waits == 1 && fragments.Count == 1 &&
            (source.AsSpan(lastWait + 1).Trim().IsEmpty || close == lastWait + 1 && source.AsSpan(close + 1).Trim().IsEmpty);
        return true;
    }

    private static bool IsColor(ReadOnlySpan<char> text) => text.Length == 7 && text[0] == '#' &&
        text[1..].IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;

    private static bool Int(string text, out int value) =>
        int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
}

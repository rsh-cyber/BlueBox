using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static partial class RenpyScenario
{
    private static readonly HashSet<string> StoryStatements = new(StringComparer.Ordinal)
    {
        "call", "camera", "default", "define", "elif", "else", "extend", "hide", "if", "image", "init", "jump", "label",
        "menu", "nvl", "pass", "pause", "play", "python", "queue", "return", "rpy", "scene", "screen", "show", "stop",
        "style", "transform", "translate", "voice", "while", "window", "with",
    };

    private static bool IsName(Lexeme token) => token.Kind == TokenKind.Word && IsName(token.Value);

    private static bool IsName(string name) => IsImageComponent(name) && (name[0] == '_' || char.IsLetter(name[0]));

    private static bool IsImageComponent(string name) => name.Length != 0 && !name.StartsWith("__", StringComparison.Ordinal) &&
        name.All(IsWordPart);

    private static bool IsLiteral(Lexeme token) => token.Kind is TokenKind.Literal or TokenKind.RenpyLiteral or TokenKind.OpaqueLiteral;

    private static bool TryText(Lexeme token, bool python, out string value)
    {
        value = "";
        if (!TryLiteral(token, python, out string literal)) return false;
        var text = new StringBuilder(literal.Length);
        for (int index = 0; index < literal.Length; index++)
        {
            char c = literal[index];
            if (c is '[' or '{' or '%' or '〖')
            {
                if (index + 1 < literal.Length && literal[index + 1] == c)
                {
                    index++;
                }
                else if (c == '[' || c == '〖' || c == '%' && index + 1 < literal.Length && literal[index + 1] == '(')
                {
                    return false;
                }
                else if (c == '{')
                {
                    int end = literal.IndexOf('}', index + 1);
                    if (end < 0 || literal[(index + 1)..end] is not ("b" or "/b" or "i" or "/i" or "u" or "/u" or "s" or "/s"))
                        return false;
                    text.Append(literal.AsSpan(index, end + 1 - index));
                    index = end;
                    continue;
                }
            }
            if (char.IsControl(c) && c != '\n') return false;
            text.Append(c);
        }
        value = text.ToString();
        return true;
    }

    private static bool TryLiteral(Lexeme token, bool python, out string value)
    {
        value = "";
        if (token.Kind != TokenKind.Literal && (python || token.Kind != TokenKind.RenpyLiteral)) return false;
        string input = token.Value;
        var result = new StringBuilder(input.Length);
        for (int index = 0; index < input.Length; index++)
        {
            char current = input[index];
            if (current == '\\')
            {
                if (++index == input.Length) return false;
                char escape = input[index];
                switch (escape)
                {
                    case '\\': case '\'': case '"':
                        result.Append(escape);
                        break;
                    case 'n':
                        result.Append('\n');
                        break;
                    case ' ' or '`' when !python:
                        result.Append(escape);
                        break;
                    case '[' or '{' or '%' when !python:
                        result.Append(escape, 2);
                        break;
                    case 'u':
                    case 'x' or 'U' when python:
                        int maximum = escape switch { 'x' => 2, 'U' => 8, _ => 4 };
                        int count = 0;
                        while (count < maximum && index + 1 + count < input.Length && char.IsAsciiHexDigit(input[index + 1 + count]))
                            count++;
                        if (count == 0 || python && count != maximum ||
                            !int.TryParse(input.AsSpan(index + 1, count), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int scalar) ||
                            !Rune.TryCreate(scalar, out var rune)) return false;
                        result.Append(rune.ToString());
                        index += count;
                        break;
                    default:
                        return false;
                }
            }
            else if (!python && IsCollapsibleSpace(current))
            {
                while (index + 1 < input.Length && IsCollapsibleSpace(input[index + 1])) index++;
                result.Append(' ');
            }
            else
            {
                if (char.IsControl(current)) return false;
                result.Append(current);
            }
        }
        value = result.ToString();
        return true;
    }

    private static bool IsCollapsibleSpace(char c) => c is ' ' or '\r' or '\n';

    private static bool TryPath(Lexeme token, out string path) => TryLiteral(token, python: true, out path) && IsPath(path);

    private static bool IsPath(string path) => path.Length > 0 && !path.Any(char.IsControl) &&
        path.AsSpan().IndexOfAny("\\:<>\"|?*[]{}") < 0 && !path.StartsWith('#') &&
        path.Split('/').All(part => part.Length > 0 && part is not ("." or "..") && part.Trim() == part) &&
        Path.HasExtension(path);

    private static bool TryNumber(Lexeme[] tokens, ref int cursor, bool integer = false)
    {
        if (cursor >= tokens.Length) return false;
        int end = cursor + 1;
        while (end < tokens.Length && tokens[end - 1].End == tokens[end].Start &&
            (tokens[end].Kind == TokenKind.Word || tokens[end].Value is "." or "+" or "-")) end++;
        var number = new StringBuilder();
        for (int index = cursor; index < end; index++)
        {
            if (IsLiteral(tokens[index])) return false;
            number.Append(tokens[index].Value);
        }
        string text = number.ToString();
        bool valid = integer ? int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _) :
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && double.IsFinite(value);
        if (valid) cursor = end;
        return valid;
    }

    private static int MatchingClose(Lexeme[] tokens, int open)
    {
        int depth = 0;
        for (int index = open; index < tokens.Length; index++)
        {
            if (tokens[index].Is("(")) depth++;
            if (tokens[index].Is(")") && --depth == 0) return index;
        }
        return -1;
    }

    private static string ImageName(Lexeme[] tokens, int start, int end) => string.Join(" ",
        tokens.Skip(start).Take(end - start).Select(token => token.Value));

    private static bool IsImageComponent(Lexeme token) => token.Kind == TokenKind.Word && IsImageComponent(token.Value);

    private static bool IsImageClause(Lexeme token) => token.Kind == TokenKind.Word &&
        token.Value is "at" or "as" or "with" or "onlayer" or "behind" or "zorder";

    private static bool IsImageNameComponent(Lexeme token) => IsImageComponent(token) && !IsImageClause(token) &&
        token.Value is not ("if" or "in" or "return" or "while" or "transform");

    private static bool TryImageCall(Statement statement, out string name, out bool mainLayer)
    {
        name = "";
        mainLayer = true;
        var tokens = statement.Tokens;
        if (statement.HasBlock || tokens.Length < 2 || tokens[1].Is("expression") || tokens[1].Is("image")) return false;
        int cursor = 1;
        while (cursor < tokens.Length && IsImageNameComponent(tokens[cursor])) cursor++;
        if (cursor == 1) return false;
        name = ImageName(tokens, 1, cursor);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (cursor < tokens.Length)
        {
            var clause = tokens[cursor++];
            if (!IsImageClause(clause) || !seen.Add(clause.Value) || cursor == tokens.Length) return false;
            if (clause.Is("zorder"))
            {
                if (!TryNumber(tokens, ref cursor, integer: true)) return false;
                continue;
            }
            if (!IsName(tokens[cursor]) || IsImageClause(tokens[cursor])) return false;
            if (clause.Is("onlayer")) mainLayer = tokens[cursor].Is("master");
            cursor++;
            if (clause.Is("with")) return cursor == tokens.Length;
            if (clause.Value is "at" or "behind")
            {
                while (cursor < tokens.Length && tokens[cursor].Is(","))
                {
                    if (++cursor >= tokens.Length || !IsName(tokens[cursor]) || IsImageClause(tokens[cursor])) return false;
                    cursor++;
                }
            }
        }
        return true;
    }

    private static bool TryScreenAdd(Statement statement, out string literal)
    {
        literal = "";
        var words = statement.Tokens;
        if (statement.HasBlock || words.Length < 2 || !TryLiteral(words[1], python: true, out literal)) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int cursor = 2; cursor < words.Length;)
        {
            var property = words[cursor++];
            if (property.Kind != TokenKind.Word || property.Value is not ("xalign" or "yalign" or "xpos" or "ypos" or "xoffset" or
                "yoffset" or "xanchor" or "yanchor" or "alpha" or "zoom" or "rotate") ||
                !seen.Add(property.Value) || !TryNumber(words, ref cursor)) return false;
        }
        return true;
    }

    private static bool TryPlay(Statement statement, out string path, out string category)
    {
        path = "";
        category = "";
        var words = statement.Tokens;
        if (statement.HasBlock || words.Length < 3 || !TryPath(words[2], out path)) return false;
        if (words[1].Is("music")) category = "音乐";
        else if (words[1].Is("sound")) category = "音效";
        else return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int cursor = 3; cursor < words.Length;)
        {
            var argument = words[cursor++];
            if (argument.Kind != TokenKind.Word || !seen.Add(argument.Value)) return false;
            if (argument.Value is "loop" or "noloop")
            {
                if (seen.Contains("loop") && seen.Contains("noloop")) return false;
            }
            else if (argument.Value is not ("fadein" or "fadeout" or "volume") || !TryNumber(words, ref cursor)) return false;
        }
        return true;
    }

    private sealed record Character(string Name, string? ImageTag);

    private static Character? ReadCharacter(Lexeme[] tokens, int start)
    {
        if (tokens.Length < start + 4 || !tokens[start].Is("Character") || !tokens[start + 1].Is("(") ||
            MatchingClose(tokens, start + 1) != tokens.Length - 1) return null;
        int cursor = start + 2;
        string name = "";
        if (!tokens[cursor].Is("None") && !TryText(tokens[cursor], python: true, out name)) return null;
        cursor++;
        string? imageTag = null;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        int end = tokens.Length - 1;
        while (cursor < end)
        {
            if (!tokens[cursor++].Is(",")) return null;
            if (cursor == end) break;
            if (cursor + 2 >= end || !IsName(tokens[cursor]) || !keys.Add(tokens[cursor].Value) || !tokens[cursor + 1].Is("=")) return null;
            string key = tokens[cursor].Value;
            cursor += 2;
            var argument = tokens[cursor];
            if (key == "image")
            {
                if (!argument.Is("None"))
                {
                    if (!TryLiteral(argument, python: true, out string tag) || !IsImageComponent(tag)) return null;
                    imageTag = tag;
                }
            }
            else if (key is "dynamic" or "interact" or "kind" or "condition" or "callback" or "show_function" or "name")
            {
                bool staticOption = key switch
                {
                    "dynamic" => argument.Is("False"),
                    "interact" => argument.Is("True"),
                    "kind" => argument.Is("adv") || argument.Is("nvl"),
                    "name" => false,
                    _ => argument.Is("None"),
                };
                if (!staticOption) return null;
            }
            else if (!(TryText(argument, python: true, out _) || argument.Is("True") || argument.Is("False") || argument.Is("None")))
            {
                if (!TryNumber(tokens, ref cursor)) return null;
                continue;
            }
            cursor++;
        }
        return new(name, imageTag);
    }
}

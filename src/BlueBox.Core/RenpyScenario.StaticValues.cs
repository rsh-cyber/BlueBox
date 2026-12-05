namespace BlueBox.Core;

internal static partial class RenpyScenario
{
    internal enum StaticValueKind { Literal, Reference, Character, DynamicCharacter }
    internal sealed record StaticValue(StaticValueKind Kind, string Value)
    {
        internal bool Localized { get; init; }
    }

    internal static StaticValue? ReadStaticValue(string expression, CancellationToken token = default)
    {
        var statements = LexStoredSource(expression, token);
        return statements is [{ HasBlock: false } statement] ? ReadStaticValue(statement.Tokens) : null;
    }

    private static List<Statement>? LexStoredSource(string expression, CancellationToken token)
    {
        try { return Lex(StrictUtf8.GetBytes(expression), token); }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.EncoderFallbackException) { return null; }
    }

    private static StaticValue? ReadStaticValue(ReadOnlySpan<Lexeme> tokens)
    {
        if (TryDeclaredName(tokens, out string name, out bool localized))
            return new(StaticValueKind.Literal, name) { Localized = localized };
        if (TryVariable(tokens, out string reference)) return new(StaticValueKind.Reference, reference);
        if (tokens is not [var type, var open, .., var close] || !(type.Is("Character") || type.Is("DynamicCharacter")) ||
            !open.Is("(") || !close.Is(")")) return null;

        var arguments = tokens[2..^1];
        int comma = ArgumentEnd(arguments);
        var first = arguments[..comma];
        if (first is [var key, var equal, ..] && key.Is("name") && equal.Is("=")) first = first[2..];
        bool named = TryDeclaredName(first, out name, out localized);
        if (!named && (first is not [var none] || !none.Is("None"))) return null;

        bool dynamic = type.Is("DynamicCharacter");
        if (comma < arguments.Length)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int cursor = comma + 1; cursor < arguments.Length;)
            {
                int end = cursor + ArgumentEnd(arguments[cursor..]);
                if (arguments[cursor..end] is not [var option, var separator, .. var value] || !IsName(option) ||
                    !separator.Is("=") || value.IsEmpty || !seen.Add(option.Value) || option.Is("name")) return null;
                if (option.Is("dynamic"))
                {
                    if (type.Is("DynamicCharacter")) return null;
                    if (value is [var flag] && flag.Is("True")) dynamic = true;
                    else if (value is not [var disabled] || !disabled.Is("False")) return null;
                }
                cursor = end + 1;
            }
        }
        if (!dynamic) return new(StaticValueKind.Character, name) { Localized = localized };
        return named && !localized && IsStoreVariable(name) ? new(StaticValueKind.DynamicCharacter, StoreVariable(name)) : null;
    }

    private static bool TryDeclaredName(ReadOnlySpan<Lexeme> tokens, out string name, out bool localized)
    {
        name = "";
        localized = tokens is [var underscore, var open, _, var close] && underscore.Is("_") && open.Is("(") && close.Is(")");
        if (localized) tokens = tokens[2..3];
        return tokens is [var literal] && TryText(literal, python: true, out name) &&
            name.Length <= 256 && !name.Any(char.IsControl);
    }

    private static int ArgumentEnd(ReadOnlySpan<Lexeme> tokens)
    {
        int depth = 0;
        for (int i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.Is(",") && depth == 0) return i;
            if (token.Is("(") || token.Is("[") || token.Is("{")) depth++;
            else if (token.Is(")") || token.Is("]") || token.Is("}")) depth--;
        }
        return tokens.Length;
    }

    private static bool TryVariable(ReadOnlySpan<Lexeme> tokens, out string name)
    {
        name = "";
        if (tokens.Length is 0 or > 15 || (tokens.Length & 1) == 0 || !IsName(tokens[0])) return false;
        for (int i = 1; i < tokens.Length; i += 2)
            if (!tokens[i].Is(".") || !IsName(tokens[i + 1])) return false;
        name = StoreVariable(string.Concat(tokens.ToArray().Select(token => token.Value)));
        return IsStoreVariable(name);
    }

    private static bool IsStoreVariable(string value) => value is { Length: > 0 and <= 256 } &&
        value.Split('.').All(IsName);

    private static string StoreVariable(string name) => name.StartsWith("store.", StringComparison.Ordinal) ? name[6..] : name;
}

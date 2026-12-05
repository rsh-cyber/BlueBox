using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace BlueBox.Core;

internal sealed record MetaDrop(string Target, string? SourcePath, byte[]? Literal, int Offset, int Line, string Operation)
{
    internal bool PhysicalSource { get; init; }
    internal bool Utf16Text { get; init; }
}

// The accepted expressions form a small allowlist of file-writing calls. Paths are logical
// names here, and are resolved against the extracted project by the caller.
internal static class MetaDropSyntax
{
    private const int MaxSourceChars = 8 * 1024 * 1024;
    private const int MaxTokens = 350_000;
    private const int MaxNesting = 32;
    private const int MaxArguments = 8;
    private const int MaxLiteralBytes = 2 * 1024 * 1024;
    private const int MaxDrops = 512;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Encoding Utf16 = new UnicodeEncoding(false, false, true);

    private enum Language { None, Renpy, Python, Tjs, Kag, CSharp, JavaScript, Lua }
    private enum Kind { Symbol, Name, Number, String, Octet, Break }

    [Flags]
    private enum Style { Normal = 0, Raw = 1, Verbatim = 2, Bytes = 4, Unicode = 8, Opaque = 16, CSharpRaw = 32, LuaLong = 64 }

    private readonly record struct Token(Kind Kind, string Text, int Offset, int Line, int Indent, Style Style = Style.Normal)
    {
        internal bool Is(string value) => Kind is Kind.Symbol or Kind.Name && Text == value;
    }

    private readonly record struct Call(string Name, Range[] Arguments, int End);
    private readonly record struct Quote(int Start, int Width, char Delimiter, Style Style, int InterpolationWidth, bool Multiline);

    internal static IReadOnlyList<MetaDrop> Find(string source, string language, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string suffix = language.TrimStart('.').ToLowerInvariant();
        var syntax = suffix switch
        {
            "rpy" or "rpyc" or "renpy" or "ren'py" => Language.Renpy,
            "py" or "python" => Language.Python,
            "tjs" or "kirikiri" => Language.Tjs,
            "ks" or "kag" => Language.Kag,
            "cs" or "csharp" or "c#" => Language.CSharp,
            "js" or "javascript" => Language.JavaScript,
            "lua" => Language.Lua,
            _ => Language.None
        };
        if (syntax == Language.None || source.Length is 0 or > MaxSourceChars || !MayContainWrite(source, syntax)) return [];
        var tokens = new Lexer(source, syntax, token).Read();
        return tokens != null ? new Scanner(syntax, suffix == "rpy", token).Read(tokens) : [];
    }

    private static bool MayContainWrite(string source, Language language) => language switch
    {
        Language.Renpy or Language.Python => source.Contains("write", StringComparison.Ordinal) || source.Contains("copy", StringComparison.Ordinal),
        Language.Tjs or Language.Kag => source.Contains("write", StringComparison.Ordinal) ||
            source.Contains("copyFile", StringComparison.Ordinal) || source.Contains("exportFile", StringComparison.Ordinal),
        Language.CSharp => source.Contains("WriteAll", StringComparison.Ordinal) || source.Contains("Copy", StringComparison.Ordinal),
        Language.JavaScript => source.Contains("writeFileSync", StringComparison.Ordinal),
        Language.Lua => source.Contains("write", StringComparison.Ordinal),
        _ => false
    };

    private static bool IsPython(Language language) => language is Language.Renpy or Language.Python;
    private static bool IsTjs(Language language) => language is Language.Kag or Language.Tjs;
    private static bool At(ReadOnlySpan<Token> code, int index, string value) =>
        (uint)index < (uint)code.Length && code[index].Is(value);
    private static bool IsName(ReadOnlySpan<Token> code, int index) =>
        (uint)index < (uint)code.Length && code[index].Kind == Kind.Name;

    private static bool TryName(ReadOnlySpan<Token> code, out string name, out int end)
    {
        name = "";
        end = At(code, 0, "global") && At(code, 1, "::") ? 2 : 0;
        if (!IsName(code, end)) return false;
        name = code[end++].Text;
        int parts = 1;
        while (At(code, end, ".") && IsName(code, end + 1))
        {
            if (++parts > 4) return false;
            name += "." + code[end + 1].Text;
            end += 2;
        }
        return true;
    }

    private static bool TryCall(ReadOnlySpan<Token> code, out Call call)
    {
        call = default;
        if (!TryName(code, out string name, out int start) || !TryArguments(code, start, out var args, out int next))
            return false;
        call = new Call(name, args, next);
        return true;
    }

    private static bool TryArguments(ReadOnlySpan<Token> code, int open, out Range[] arguments, out int next)
    {
        arguments = [];
        next = 0;
        if (!At(code, open, "(")) return false;
        Span<char> groups = stackalloc char[MaxNesting];
        var ranges = new List<Range>(3);
        int depth = 0, start = open + 1;
        for (int i = start; i < code.Length; i++)
        {
            if (depth == 0 && (At(code, i, ")") || At(code, i, ",")))
            {
                if (i > start)
                {
                    if (ranges.Count == MaxArguments) return false;
                    ranges.Add(start..i);
                }
                else if (At(code, i, ",")) return false;
                if (At(code, i, ")"))
                {
                    arguments = [.. ranges];
                    next = i + 1;
                    return true;
                }
                start = i + 1;
            }
            else if (!UpdateGroups(code[i], groups, ref depth, braces: true)) return false;
        }
        return false;
    }

    private static bool UpdateGroups(Token token, Span<char> groups, ref int depth, bool braces)
    {
        if (token.Kind != Kind.Symbol || token.Text.Length != 1) return true;
        char value = token.Text[0];
        if (value is '(' or '[' || braces && value == '{')
        {
            if (depth == groups.Length) return false;
            groups[depth++] = value switch { '(' => ')', '[' => ']', _ => '}' };
        }
        else if (value is ')' or ']' || braces && value == '}')
        {
            if (depth == 0 || groups[--depth] != value) return false;
        }
        return true;
    }

    private sealed class Scanner(Language language, bool renpySource, CancellationToken cancellation)
    {
        private readonly List<MetaDrop> drops = [];
        private readonly Dictionary<string, Handle> handles = new(StringComparer.Ordinal);
        private readonly HashSet<string> shadows = new(StringComparer.Ordinal);
        private int renpyBlock = -1, renpyInline = -1;
        private bool Python => IsPython(language);
        private bool NeedsSemicolon => language == Language.CSharp || IsTjs(language);

        private sealed class Handle(string path, bool binary, int indent, int line, bool scope, bool inline)
        {
            internal readonly string Path = path;
            internal readonly bool Binary = binary;
            internal readonly int Indent = indent;
            internal readonly int Line = line;
            internal readonly bool Scoped = scope;
            internal readonly bool Inline = inline;
            internal int BodyIndent = -1;
            internal MetaDrop? Drop;
        }

        internal IReadOnlyList<MetaDrop> Read(List<Token> tokens)
        {
            FindShadowedNames(CollectionsMarshal.AsSpan(tokens));
            var statement = new List<Token>();
            Span<char> groups = stackalloc char[MaxNesting];
            int depth = 0, total = 0;
            bool valid = true;
            foreach (var token in tokens)
            {
                if ((total++ & 0x3fff) == 0) cancellation.ThrowIfCancellationRequested();
                bool braces = depth > 0 || Python || language == Language.Lua;
                bool semicolon = token.Is(";");
                bool startsBlock = !braces && (token.Is("{") || token.Is("}"));
                if (depth == 0 && (semicolon || startsBlock || token.Kind == Kind.Break && !NeedsSemicolon))
                {
                    if (valid && (!NeedsSemicolon || semicolon))
                        Inspect(CollectionsMarshal.AsSpan(statement));
                    statement.Clear();
                    valid = true;
                    if (drops.Count >= MaxDrops) break;
                    continue;
                }
                if (token.Kind == Kind.Break) continue;
                if (!UpdateGroups(token, groups, ref depth, braces))
                {
                    handles.Clear();
                    return [];
                }
                if (statement.Count < 100_000) statement.Add(token);
                else valid = false;
            }
            if (depth == 0 && valid && !NeedsSemicolon) Inspect(CollectionsMarshal.AsSpan(statement));
            if (depth == 0)
                foreach (var handle in handles.Values) Add(handle.Drop);
            return drops.OrderBy(drop => drop.Offset).ToArray();
        }

        private void Inspect(ReadOnlySpan<Token> code)
        {
            if (code.IsEmpty) return;
            int indent = code[0].Indent, line = code[0].Line;
            if (Python) EndScopes(indent, line);
            if (renpySource && !IsRenpyPython(code, indent, line)) return;
            if (language == Language.Lua && code[0].Text is "end" or "else" or "elseif" or "until" or "function")
            {
                foreach (var handle in handles.Values) Add(handle.Drop);
                handles.Clear();
            }
            if (Python && At(code, 0, "$")) code = code[1..];
            if (code.IsEmpty) return;
            if (Python && At(code, 0, "with") && BindWith(code, indent, line)) return;
            if (UseHandle(code, indent, line)) return;
            RemoveUnprovedHandles(code);
            if (Python || language == Language.Lua)
            {
                int variable = language == Language.Lua && At(code, 0, "local") ? 1 : 0;
                if (IsName(code, variable) && At(code, variable + 1, "=") && !At(code, variable + 2, "=") &&
                    TryOpen(code[(variable + 2)..], true, out int end, out var path, out bool binary) && end == code.Length - variable - 2)
                {
                    Bind(code[variable].Text, new Handle(path, binary, indent, line, false, false));
                    return;
                }
            }
            if (Python && code[0].Kind == Kind.Name && code[0].Text is "except" or "try" or "else" or "elif" or "if" or "finally")
            {
                int suite = SuiteColon(code);
                if (suite >= 0) code = code[(suite + 1)..];
            }
            if (code.IsEmpty) return;
            if ((Python || language == Language.Lua) && code[0].Kind == Kind.Name && code[0].Text is "open" or "io")
            {
                if (TryOpen(code, true, out int end, out var path, out bool binary))
                    Add(Write(code[end..], language == Language.Lua ? ":" : ".", code[0], path, binary, "open().write"));
                return;
            }
            if (IsTjs(language) && (At(code, 0, "(") || At(code, 0, "new")))
            {
                Add(BinaryStreamWrite(code));
                return;
            }
            if (!IsName(code, 0) || code[0].Text is not ("shutil" or "Storages" or "File" or "System" or "global" or "fs"))
                return;
            if (TryTrustedCall(code, out var call) && call.End == code.Length) Add(DirectWrite(code, call));
        }

        private bool IsRenpyPython(ReadOnlySpan<Token> code, int indent, int line)
        {
            if (renpyBlock >= 0 && indent > renpyBlock) return true;
            renpyBlock = -1;
            if (At(code, 0, "$")) renpyInline = line;
            if (renpyInline == line) return true;
            if (!At(code, code.Length - 1, ":")) return false;
            int keyword = 0;
            if (At(code, 0, "translate") && IsName(code, 1)) keyword = 2;
            else if (At(code, 0, "init"))
            {
                keyword = At(code, 1, "-") || At(code, 1, "+") ? 2 : 1;
                if (keyword < code.Length && code[keyword].Kind == Kind.Number) keyword++;
            }
            if (At(code, keyword, "python")) renpyBlock = indent;
            return false;
        }

        private void FindShadowedNames(ReadOnlySpan<Token> code)
        {
            for (int i = 0; i < code.Length; i++)
            {
                if ((i & 0x3fff) == 0) cancellation.ThrowIfCancellationRequested();
                if (Python && At(code, i, "def") && IsName(code, i + 1) &&
                    TryArguments(code, i + 2, out var parameters, out _))
                {
                    foreach (var range in parameters)
                    {
                        var parameter = code[range];
                        int nameIndex = 0;
                        while (nameIndex < parameter.Length &&
                            (parameter[nameIndex].Kind == Kind.Break || parameter[nameIndex].Text is "*" or "**"))
                            nameIndex++;
                        if (nameIndex < parameter.Length && IsTrackedApi(parameter[nameIndex]))
                            shadows.Add(parameter[nameIndex].Text);
                    }
                }
                if (!IsTrackedApi(code[i]) || At(code, i - 1, ".")) continue;
                string name = code[i].Text;
                bool assigned = At(code, i + 1, "=") && !At(code, i + 2, "=");
                bool declared = At(code, i - 1, "def") || At(code, i - 1, "class") || At(code, i - 1, "function") ||
                    At(code, i - 1, "as") || Python && name == "open" && At(code, i - 1, "import");
                if (assigned && IsKnownAlias(code[(i + 2)..], name)) continue;
                if (assigned || declared) shadows.Add(name);
            }
        }

        private static bool IsTrackedApi(Token token) => token.Kind == Kind.Name &&
            token.Text is "open" or "io" or "renpy" or "shutil" or "os" or "config" or "File" or "System" or
                "Path" or "Convert" or "Storages" or "BinaryStream" or "fs" or "Buffer";

        private bool IsKnownAlias(ReadOnlySpan<Token> value, string name)
        {
            if (language == Language.CSharp)
                return TryName(value, out string original, out int end) && At(value, end, ";") &&
                    (name is "File" or "Path" && original == "System.IO." + name || name == "Convert" && original == "System.Convert");
            return language == Language.JavaScript && name == "fs" && TryCall(value, out var require) &&
                require.Name == "require" && require.Arguments.Length == 1 &&
                (require.End == value.Length || At(value, require.End, ";") || value[require.End].Kind == Kind.Break) &&
                TextLiteral(value[require.Arguments[0]], language) is "node:fs" or "fs";
        }

        private bool Trusts(string name) =>
            shadows.Count == 0 || !shadows.Contains(name.Split('.', 2)[0]);

        private bool TryTrustedCall(ReadOnlySpan<Token> code, out Call call)
        {
            return TryCall(code, out call) && Trusts(call.Name) && (!NeedsSemicolon || !At(code, call.End - 2, ","));
        }

        private bool TryOpen(ReadOnlySpan<Token> code, bool write, out int end, out string path, out bool binary)
        {
            end = 0;
            path = "";
            binary = false;
            if (!(At(code, 0, "open") || At(code, 0, "io")) || !TryTrustedCall(code, out var call)) return false;
            if (call.Name != "io.open" && (!Python || call.Name != "open")) return false;
            if (call.Arguments.Length is < 1 or > 2 || write && call.Arguments.Length != 2) return false;
            var target = PathLiteral(code[call.Arguments[0]]);
            if (target == null) return false;
            string? mode = "r";
            if (call.Arguments.Length == 2)
            {
                var argument = code[call.Arguments[1]];
                if (Python && At(argument, 0, "mode") && At(argument, 1, "="))
                    argument = argument[2..];
                mode = TextLiteral(argument, language);
            }
            bool accepted = write
                ? mode is "w" or "wb" or "wt" or "w+" or "wb+" or "wt+" or "w+b" or "w+t" or "x" or "xb" or "xt" or "x+" or "xb+" or "xt+" or "x+b" or "x+t"
                : mode is "r" or "rb" or "rt";
            if (!accepted) return false;
            end = call.End;
            path = target;
            binary = mode!.Contains('b');
            return true;
        }

        private MetaDrop? Write(ReadOnlySpan<Token> code, string separator, Token origin, string target, bool binary, string operation)
        {
            if (!At(code, 0, separator) || !At(code, 1, "write") ||
                !TryArguments(code, 2, out var args, out int next) || next != code.Length || args.Length != 1)
                return null;
            var value = code[args[0]];
            if (Python && ReadSource(value, binary) is { } source)
                return Drop(origin, target, source.Path, null, operation) with { PhysicalSource = source.Physical };
            byte[]? literal = Python || language == Language.Lua ? ByteString(value, language, binary || language == Language.Lua) : null;
            return literal is { Length: > 0 } ? new MetaDrop(target, null, literal, origin.Offset, origin.Line, operation) : null;
        }

        private (string Path, bool Physical)? ReadSource(ReadOnlySpan<Token> code, bool binary)
        {
            int end;
            string? path;
            bool physical;
            if (language == Language.Renpy && At(code, 0, "renpy") && TryTrustedCall(code, out var archived) &&
                archived.Name == "renpy.file" && archived.Arguments.Length == 1)
            {
                end = archived.End;
                path = PathLiteral(code[archived.Arguments[0]]);
                physical = false;
            }
            else if (TryOpen(code, false, out end, out var plain, out bool readBinary) && readBinary == binary)
            {
                path = plain;
                physical = true;
            }
            else return null;
            return path != null && At(code, end, ".") && At(code, end + 1, "read") && At(code, end + 2, "(") &&
                At(code, end + 3, ")") && end + 4 == code.Length ? (path, physical) : null;
        }

        private string? PathLiteral(ReadOnlySpan<Token> code)
        {
            if (TextLiteral(code, language) is { Length: > 0 and <= 1024 } literal) return literal;
            if ((language == Language.Renpy || IsTjs(language)) && TryName(code, out string anchor, out int end) && Trusts(anchor) &&
                At(code, end, "+") && TextLiteral(code[(end + 1)..], language) is { Length: > 0 and <= 1024 } qualified)
            {
                if (language == Language.Renpy && IsBaseDirectory(anchor) && qualified.Length > 1 &&
                    IsSeparator(qualified[0]) && !IsSeparator(qualified[1])) return qualified[1..];
                if (IsTjs(language) && anchor == "System.exePath" && !IsSeparator(qualified[0]) && !qualified.Contains(':'))
                    return qualified;
            }
            if (!TryTrustedCall(code, out var join) || join.End != code.Length || join.Arguments.Length < 1) return null;
            if (!(Python && join.Name == "os.path.join" ||
                language == Language.CSharp && join.Name is "Path.Combine" or "System.IO.Path.Combine"))
                return null;
            var parts = new List<string>();
            for (int i = 0; i < join.Arguments.Length; i++)
            {
                var part = code[join.Arguments[i]];
                if (language == Language.Renpy && i == 0 && TryName(part, out anchor, out end) &&
                    end == part.Length && IsBaseDirectory(anchor) && Trusts(anchor)) continue;
                if (TextLiteral(part, language) is not { Length: > 0 and <= 1024 } segment ||
                    IsSeparator(segment[0]) || segment.Contains(':')) return null;
                parts.Add(segment);
            }
            string path = string.Join('/', parts);
            return path.Length is > 0 and <= 1024 ? path : null;
        }

        private static bool IsBaseDirectory(string name) => name is "config.basedir" or "renpy.config.basedir";
        private static bool IsSeparator(char value) => value is '/' or '\\';

        private MetaDrop? DirectWrite(ReadOnlySpan<Token> code, Call call)
        {
            int count = call.Arguments.Length;
            if (count is < 2 or > 3) return null;
            var first = code[call.Arguments[0]];
            var second = code[call.Arguments[1]];
            bool optionalBoolean = count == 2 || IsBoolean(code[call.Arguments[2]]);
            bool copy = Python && count == 2 && call.Name is "shutil.copy" or "shutil.copy2" or "shutil.copyfile" ||
                IsTjs(language) && (call.Name == "Storages.copyFile" && optionalBoolean || call.Name == "Storages.exportFile" && count == 2) ||
                language == Language.CSharp && optionalBoolean && call.Name is "File.Copy" or "System.IO.File.Copy";
            if (copy)
                return PathLiteral(first) is { } from && PathLiteral(second) is { } to
                    ? Drop(code[0], to, from, null, call.Name) with { PhysicalSource = !IsTjs(language) } : null;
            if (PathLiteral(first) is not { } target) return null;
            byte[]? bytes = null;
            if (language == Language.CSharp && count == 2)
            {
                if (call.Name is "File.WriteAllText" or "System.IO.File.WriteAllText") bytes = TextBytes(second, language);
                else if (call.Name is "File.WriteAllBytes" or "System.IO.File.WriteAllBytes") bytes = CSharpBytes(second, shadows);
            }
            else if (language == Language.JavaScript && call.Name == "fs.writeFileSync" &&
                (count == 2 || TextLiteral(code[call.Arguments[2]], language) is "utf8" or "utf-8"))
                bytes = TextBytes(second, language) ?? DecodeBase64(second, language, shadows);
            return bytes is { Length: > 0 } ? Drop(code[0], target, null, bytes, call.Name) : null;
        }

        private static bool IsBoolean(ReadOnlySpan<Token> code) => code.Length == 1 && (code[0].Is("true") || code[0].Is("false"));
        private static MetaDrop Drop(Token origin, string target, string? source, byte[]? bytes, string operation) =>
            new(target, source, bytes, origin.Offset, origin.Line, operation);

        private MetaDrop? BinaryStreamWrite(ReadOnlySpan<Token> code)
        {
            bool wrapped = At(code, 0, "(");
            int start = wrapped ? 1 : 0;
            if (!At(code, start, "new")) return null;
            var creation = code[(start + 1)..];
            if (!TryTrustedCall(creation, out var call) || call.Name != "BinaryStream" || call.Arguments.Length != 2 ||
                PathLiteral(creation[call.Arguments[0]]) is not { } target) return null;
            var mode = creation[call.Arguments[1]];
            if (mode.Length != 3 || !At(mode, 0, "BinaryStream") || !At(mode, 1, ".") || !At(mode, 2, "bsWrite")) return null;
            int end = start + 1 + call.End;
            if (wrapped && !At(code, end++, ")")) return null;
            if (!At(code, end, ".") || !At(code, end + 1, "write") ||
                !TryArguments(code, end + 2, out var args, out int finish) || finish != code.Length || args.Length != 1)
                return null;
            var payload = code[args[0]];
            string? text = TextLiteral(payload, language);
            byte[]? bytes = payload.Length == 1 && payload[0].Kind == Kind.Octet ? Octets(payload[0].Text) :
                text is { } && !text.Contains('\0') ? Encode(text, Utf16) : null;
            return bytes is { Length: > 0 }
                ? Drop(code[start], target, null, bytes, "BinaryStream.write") with { Utf16Text = text != null }
                : null;
        }

        private bool BindWith(ReadOnlySpan<Token> code, int indent, int line)
        {
            if (!TryOpen(code[1..], true, out int end, out var path, out bool binary)) return false;
            int variable = end + 2;
            if (!At(code, end + 1, "as") || !IsName(code, variable) || !At(code, variable + 1, ":")) return false;
            var tail = code[(variable + 2)..];
            string name = code[variable].Text;
            var handle = new Handle(path, binary, indent, line, true, !tail.IsEmpty);
            Bind(name, handle);
            if (!tail.IsEmpty && !UseHandle(tail, indent, line)) RemoveUnprovedHandles(tail);
            return true;
        }

        private void Bind(string name, Handle handle)
        {
            handles.Remove(name);
            if (handles.Count < 32) handles.Add(name, handle);
        }

        private void EndScopes(int indent, int line)
        {
            if (handles.Count == 0) return;
            foreach (var entry in handles.ToArray())
            {
                var handle = entry.Value;
                if (handle.Inline ? line == handle.Line : handle.Scoped ? indent > handle.Indent : indent >= handle.Indent)
                {
                    if (handle.Scoped && !handle.Inline && handle.BodyIndent == -1) handle.BodyIndent = indent;
                    continue;
                }
                Add(handle.Drop);
                handles.Remove(entry.Key);
            }
        }

        private bool UseHandle(ReadOnlySpan<Token> code, int indent, int line)
        {
            if (!IsName(code, 0) || !handles.TryGetValue(code[0].Text, out var handle)) return false;
            string separator = language == Language.Lua ? ":" : ".";
            if (!At(code, 1, separator) || Python && !(handle.Inline && line == handle.Line ||
                handle.Scoped && indent == handle.BodyIndent || !handle.Scoped && indent == handle.Indent))
                return false;
            if (code.Length == 5 && At(code, 3, "(") && At(code, 4, ")"))
            {
                if (At(code, 2, "close"))
                {
                    Add(handle.Drop);
                    handles.Remove(code[0].Text);
                    return true;
                }
                if (At(code, 2, "flush")) return true;
            }
            if (handle.Drop == null && Write(code[1..], separator, code[0], handle.Path, handle.Binary, "file handle write") is { } drop)
            {
                handle.Drop = drop;
                return true;
            }
            return false;
        }

        private void RemoveUnprovedHandles(ReadOnlySpan<Token> code)
        {
            if (handles.Count == 0) return;
            foreach (var token in code)
                if (token.Kind == Kind.Name) handles.Remove(token.Text);
        }

        private void Add(MetaDrop? drop)
        {
            if (drop != null && drops.Count < MaxDrops) drops.Add(drop);
        }

        private static int SuiteColon(ReadOnlySpan<Token> code)
        {
            Span<char> groups = stackalloc char[MaxNesting];
            int depth = 0;
            for (int i = 1; i < code.Length; i++)
            {
                if (depth == 0 && code[i].Is(":")) return i;
                if (!UpdateGroups(code[i], groups, ref depth, braces: true)) break;
            }
            return -1;
        }
    }

    private static byte[]? CSharpBytes(ReadOnlySpan<Token> code, HashSet<string> shadows)
    {
        if (DecodeBase64(code, Language.CSharp, shadows) is { } base64) return base64;
        int start = 0;
        if (At(code, 0, "new") && At(code, 1, "byte") && At(code, 2, "[") && At(code, 3, "]"))
            start = 4;
        string open = start == 0 ? "[" : "{";
        string close = start == 0 ? "]" : "}";
        if (!At(code, start, open) || !At(code, code.Length - 1, close)) return null;
        var bytes = new List<byte>();
        for (int i = start + 1; i < code.Length - 1; i += 2)
        {
            if (code[i].Kind != Kind.Number || !ByteNumber(code[i].Text, out byte value) ||
                i + 1 < code.Length - 1 && !At(code, i + 1, ",")) return null;
            bytes.Add(value);
        }
        return [.. bytes];
    }

    private static bool ByteNumber(string text, out byte value) =>
        text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? byte.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value)
            : byte.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    private static byte[]? DecodeBase64(ReadOnlySpan<Token> code, Language language, HashSet<string> shadows)
    {
        if (!TryCall(code, out var call) || call.End != code.Length || shadows.Contains(call.Name.Split('.', 2)[0])) return null;
        if (language == Language.CSharp && !(call.Arguments.Length == 1 && call.Name is "Convert.FromBase64String" or "System.Convert.FromBase64String") ||
            language == Language.JavaScript && !(call.Arguments.Length == 2 && call.Name == "Buffer.from" &&
                TextLiteral(code[call.Arguments[1]], language) == "base64")) return null;
        if (TextLiteral(code[call.Arguments[0]], language) is not { Length: > 0 } text) return null;
        byte[] buffer = new byte[text.Length / 4 * 3];
        return Convert.TryFromBase64String(text, buffer, out int written) && written <= MaxLiteralBytes ? buffer[..written] : null;
    }

    private static byte[]? Octets(string text)
    {
        var bytes = new List<byte>();
        int i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i])) { i++; continue; }
            if (i + 1 >= text.Length || !byte.TryParse(text.AsSpan(i, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte value))
                return null;
            bytes.Add(value);
            i += 2;
        }
        return [.. bytes];
    }

    private static byte[]? TextBytes(ReadOnlySpan<Token> code, Language language) =>
        TextLiteral(code, language) is { } text ? Encode(text, Utf8) : null;

    private static byte[]? Encode(string text, Encoding encoding)
    {
        try
        {
            return encoding.GetByteCount(text) <= MaxLiteralBytes ? encoding.GetBytes(text) : null;
        }
        catch (EncoderFallbackException) { return null; }
    }

    private static string? TextLiteral(ReadOnlySpan<Token> code, Language language) =>
        Literal(code, language, binary: false);

    private static byte[]? ByteString(ReadOnlySpan<Token> code, Language language, bool binary) =>
        Literal(code, language, binary) is { } text ? Encode(text, binary ? Encoding.Latin1 : Utf8) : null;

    private static string? Literal(ReadOnlySpan<Token> code, Language language, bool binary)
    {
        if (code.IsEmpty) return null;
        var result = new StringBuilder();
        for (int i = 0; i < code.Length; i++)
        {
            var token = code[i];
            if (token.Kind != Kind.String || (token.Style & Style.Opaque) != 0) return null;
            bool bytes = (token.Style & Style.Bytes) != 0;
            if (binary && ((token.Style & Style.Unicode) != 0 || language == Language.Python && !bytes) ||
                !binary && bytes) return null;
            if (!AppendLiteral(token, language, binary, result) || result.Length > MaxLiteralBytes) return null;
            if (i + 1 == code.Length) break;
            if ((IsPython(language) || IsTjs(language)) && code[i + 1].Kind == Kind.String) continue;
            if (!At(code, i + 1, language == Language.Lua ? ".." : "+") || i + 2 == code.Length) return null;
            i++;
        }
        return result.ToString();
    }

    private static bool AppendLiteral(Token token, Language language, bool binary, StringBuilder result)
    {
        string text = token.Text;
        if ((token.Style & Style.Verbatim) != 0)
        {
            result.Append(text.Replace("\"\"", "\"", StringComparison.Ordinal));
            return true;
        }
        if ((token.Style & Style.CSharpRaw) != 0)
        {
            if (text.Contains('\n') || text.Contains('\r')) return false;
            result.Append(text);
            return true;
        }
        bool luaLong = (token.Style & Style.LuaLong) != 0;
        bool raw = (token.Style & Style.Raw) != 0;
        int first = luaLong && text.Length > 0 && text[0] is '\r' or '\n' ?
            text[0] == '\r' && text.Length > 1 && text[1] == '\n' ? 2 : 1 : 0;
        Span<byte> utf8 = stackalloc byte[4];
        for (int i = first; i < text.Length; i++)
        {
            char current = text[i];
            if (current == '\r' && (luaLong || IsPython(language)))
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                current = '\n';
            }
            if (current == '\\' && !raw)
            {
                if (!AppendEscape(text, ref i, language, binary, result)) return false;
            }
            else if (binary && current > 0x7f)
            {
                if (language is not (Language.Renpy or Language.Lua) || !Rune.TryGetRuneAt(text, i, out var rune)) return false;
                int count = rune.EncodeToUtf8(utf8);
                for (int j = 0; j < count; j++) result.Append((char)utf8[j]);
                i += rune.Utf16SequenceLength - 1;
            }
            else result.Append(current);
        }
        return true;
    }

    private static bool AppendEscape(string text, ref int i, Language language, bool binary, StringBuilder result)
    {
        if (++i == text.Length) return false;
        char value = text[i];
        if (value is '\r' or '\n')
        {
            if (language == Language.CSharp) return false;
            if (value == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            if (language == Language.Lua) result.Append('\n');
            return true;
        }
        bool hex = value == 'x' || IsTjs(language) && value == 'X';
        bool flexibleHex = hex && (language == Language.CSharp || IsTjs(language));
        if (hex || !binary && value is 'u' or 'U' && !IsTjs(language) && language != Language.Lua)
        {
            int width = hex ? flexibleHex ? 4 : 2 : value == 'u' ? 4 : 8;
            uint code = 0;
            int count = 0;
            while (count < width && i + 1 < text.Length && char.IsAsciiHexDigit(text[i + 1]))
            {
                char digit = text[++i];
                code = code * 16 + (uint)(char.IsAsciiDigit(digit) ? digit - '0' : char.ToLowerInvariant(digit) - 'a' + 10);
                count++;
            }
            if ((flexibleHex ? count == 0 : count != width) || code > 0x10ffff ||
                language == Language.Lua && !binary && code > 127) return false;
            if (code <= 0xffff) result.Append((char)code);
            else result.Append(char.ConvertFromUtf32((int)code));
            return true;
        }
        if ((IsPython(language) && value is >= '0' and <= '7') || language == Language.Lua && char.IsAsciiDigit(value))
        {
            int radix = language == Language.Lua ? 10 : 8;
            int code = value - '0';
            for (int count = 1; count < 3 && i + 1 < text.Length &&
                text[i + 1] >= '0' && text[i + 1] < '0' + radix; count++)
                code = code * radix + text[++i] - '0';
            if ((binary || language == Language.Lua) && code > 255) return false;
            if (language == Language.Lua && !binary && code > 127) return false;
            result.Append((char)code);
            return true;
        }
        if (language == Language.Lua && value == 'z')
        {
            while (i + 1 < text.Length && char.IsWhiteSpace(text[i + 1])) i++;
            return true;
        }
        char? simple = value switch
        {
            '\\' or '"' or '\'' => value,
            'a' when language != Language.JavaScript => '\a',
            'b' => '\b',
            'f' => '\f',
            'n' => '\n',
            'r' => '\r',
            't' => '\t',
            'v' => '\v',
            '0' when !IsPython(language) && (i + 1 == text.Length || !char.IsAsciiDigit(text[i + 1])) => '\0',
            _ => null
        };
        if (simple != null) result.Append(simple.Value);
        else if (IsPython(language) && (binary || value != 'N')) result.Append('\\').Append(value);
        else return false;
        return true;
    }

    private sealed class Lexer(string source, Language language, CancellationToken cancellation)
    {
        private readonly List<Token> tokens = [];
        private readonly Stack<bool> controlParens = new();
        private int position, line = 1, lineStart, indent = -1, conditionalDepth;
        private bool inKagScript, afterControlParen;
        private Token lastCode;
        private bool Python => IsPython(language);
        private bool CSharp => language == Language.CSharp;
        private bool Js => language == Language.JavaScript;
        private bool Lua => language == Language.Lua;
        private bool CStyle => IsTjs(language) || CSharp || Js;
        private bool HasRegex => IsTjs(language) || Js;
        private char Ch(int index) => (uint)index < (uint)source.Length ? source[index] : '\0';
        private bool Has(int index, string value) => source.AsSpan(index).StartsWith(value, StringComparison.Ordinal);
        private static bool Newline(char value) => value is '\r' or '\n';
        private static bool NameStart(char value) => value == '_' || char.IsLetter(value);
        private static bool NamePart(char value) => value == '_' || char.IsLetterOrDigit(value);

        internal List<Token>? Read()
        {
            int iterations = 0;
            while (position < source.Length)
            {
                if ((iterations++ & 0xfff) == 0) cancellation.ThrowIfCancellationRequested();
                if (tokens.Count == MaxTokens) return null;
                if (position == lineStart && (language == Language.Kag || CSharp) && SpecialLine()) continue;
                char current = Ch(position);
                if (Newline(current))
                {
                    Save(Kind.Break, "");
                    Advance(position + (current == '\r' && Ch(position + 1) == '\n' ? 2 : 1));
                }
                else if (current is ' ' or '\t' or '\f' || position == 0 && current == '\uFEFF')
                    position++;
                else if (Python && current == '\\' && Newline(Ch(position + 1)))
                    Advance(LineEnd(position + 1, false));
                else if (Python && current == '#' || CStyle && Has(position, "//"))
                    Advance(LineEnd(position, true));
                else if (CStyle && Has(position, "/*"))
                {
                    int end = source.IndexOf("*/", position + 2, StringComparison.Ordinal);
                    if (end < 0) return null;
                    SkipComment(end + 2);
                }
                else if (Lua && Has(position, "--"))
                {
                    if (!LuaLong(position + 2, out int start, out string close))
                        Advance(LineEnd(position, true));
                    else
                    {
                        int end = source.IndexOf(close, start, StringComparison.Ordinal);
                        if (end < 0) return null;
                        SkipComment(end + close.Length);
                    }
                }
                else if (Lua && current == '[' && LuaLong(position, out int start, out string close))
                {
                    int end = source.IndexOf(close, start, StringComparison.Ordinal);
                    if (end < 0) return null;
                    SaveLiteral(Kind.String, start, end, Style.LuaLong | Style.Raw);
                    Advance(end + close.Length);
                }
                else if (IsTjs(language) && Has(position, "<%"))
                {
                    int end = source.IndexOf("%>", position + 2, StringComparison.Ordinal);
                    if (end < 0) return null;
                    SaveLiteral(Kind.Octet, position + 2, end, Style.Raw);
                    Advance(end + 2);
                }
                else if (QuoteAt(position, out var quote))
                {
                    int end = QuotedEnd(quote, 0);
                    if (end < 0) return null;
                    SaveLiteral(Kind.String, quote.Start + quote.Width, end, quote.Style);
                    Advance(end + quote.Width);
                }
                else if (HasRegex && current == '/' && RegexMayStart())
                {
                    int end = RegexEnd(position);
                    if (end < 0) return null;
                    Save(Kind.String, "", Style.Opaque);
                    Advance(end);
                }
                else if (NameStart(current) || char.IsAsciiDigit(current))
                {
                    int end = position + 1;
                    while (NamePart(Ch(end))) end++;
                    Save(NameStart(current) ? Kind.Name : Kind.Number, source[position..end]);
                    position = end;
                }
                else if (CSharp && Has(position, "::") || Lua && Has(position, ".."))
                {
                    Save(Kind.Symbol, source.Substring(position, 2));
                    position += 2;
                }
                else
                {
                    Save(Kind.Symbol, current.ToString());
                    position++;
                }
            }
            return inKagScript || conditionalDepth != 0 ? null : tokens;
        }

        private bool SpecialLine()
        {
            int end = LineEnd(position, true);
            var row = source.AsSpan(position, end - position).Trim();
            if (position == 0 && row.StartsWith("\uFEFF")) row = row[1..].TrimStart();
            if (language == Language.Kag)
            {
                if (row.Equals("[iscript]", StringComparison.OrdinalIgnoreCase) || row.Equals("@iscript", StringComparison.OrdinalIgnoreCase))
                    inKagScript = true;
                else if (row.Equals("[endscript]", StringComparison.OrdinalIgnoreCase) || row.Equals("@endscript", StringComparison.OrdinalIgnoreCase))
                {
                    inKagScript = false;
                    Save(Kind.Symbol, "}");
                }
                else if (inKagScript) return false;
                Advance(LineEnd(end, false));
                return true;
            }
            if (row.StartsWith("#"))
            {
                row = row[1..].TrimStart();
                int word = 0;
                while (word < row.Length && NamePart(row[word])) word++;
                if (row[..word].SequenceEqual("if")) conditionalDepth++;
                if (row[..word].SequenceEqual("endif") && conditionalDepth > 0) conditionalDepth--;
            }
            else if (conditionalDepth == 0) return false;
            Advance(LineEnd(end, false));
            return true;
        }

        private void SaveLiteral(Kind kind, int start, int end, Style style)
        {
            if (end - start > MaxLiteralBytes || (style & Style.Opaque) != 0) Save(kind, "", Style.Opaque);
            else Save(kind, source[start..end], style);
        }

        private void Save(Kind kind, string value, Style style = Style.Normal)
        {
            if (indent < 0)
            {
                indent = 0;
                for (int i = lineStart; i < position; i++)
                {
                    if (source[i] == ' ') indent++;
                    else if (source[i] == '\t') indent = (indent + 8) & ~7;
                    else if (source[i] != '\uFEFF') break;
                }
            }
            var token = new Token(kind, value, position, line, indent, style);
            if (HasRegex && kind != Kind.Break)
            {
                if (token.Is("(")) controlParens.Push(lastCode.Kind == Kind.Name &&
                    lastCode.Text is "if" or "while" or "for" or "with" or "switch" or "catch");
                afterControlParen = token.Is(")") && controlParens.TryPop(out bool precedingControl) && precedingControl;
                lastCode = token;
            }
            tokens.Add(token);
        }

        private void SkipComment(int end)
        {
            if ((Js || Lua) && source.AsSpan(position, end - position).IndexOfAny('\r', '\n') >= 0)
                Save(Kind.Break, "");
            Advance(end);
        }

        private void Advance(int end)
        {
            while (position < end)
            {
                if (!Newline(source[position++])) continue;
                if (source[position - 1] == '\r' && position < end && source[position] == '\n') position++;
                line++;
                lineStart = position;
                indent = -1;
            }
        }

        private int LineEnd(int start, bool excludeNewline)
        {
            int end = source.AsSpan(start).IndexOfAny('\r', '\n');
            if (end < 0) return source.Length;
            end += start;
            return excludeNewline ? end : end + (Ch(end) == '\r' && Ch(end + 1) == '\n' ? 2 : 1);
        }

        private bool LuaLong(int start, out int content, out string close)
        {
            content = 0;
            close = "";
            if (Ch(start) != '[') return false;
            int marker = start + 1;
            while (Ch(marker) == '=') marker++;
            if (Ch(marker) != '[') return false;
            content = marker + 1;
            close = "]" + source.AsSpan(start + 1, marker - start - 1).ToString() + "]";
            return true;
        }

        private bool QuoteAt(int start, out Quote quote)
        {
            int q = start;
            int interpolation = 0;
            bool verbatim = false;
            var style = Style.Normal;
            if (Python && Ch(q) is not ('"' or '\''))
            {
                while (q - start < 2 && char.IsAsciiLetter(Ch(q))) q++;
                if (Ch(q) is not ('"' or '\'') || q == start)
                {
                    quote = default;
                    return false;
                }
                string prefix = source[start..q].ToLowerInvariant();
                if (prefix is not ("r" or "u" or "ur" or "ru" or "b" or "br" or "rb" or "f" or "fr" or "rf"))
                {
                    quote = default;
                    return false;
                }
                if (prefix.Contains('r')) style |= Style.Raw;
                if (prefix.Contains('u')) style |= Style.Unicode;
                if (prefix.Contains('b')) style |= Style.Bytes;
                if (prefix.Contains('f')) interpolation = 1;
            }
            else if (CSharp && Ch(q) is '@' or '$')
            {
                if (Ch(q) == '@') { verbatim = true; q++; }
                while (Ch(q) == '$') { interpolation++; q++; }
                if (!verbatim && Ch(q) == '@') { verbatim = true; q++; }
                if (Ch(q) != '"')
                {
                    quote = default;
                    return false;
                }
                if (verbatim) style |= Style.Verbatim;
            }
            else if (IsTjs(language) && Ch(q) == '@' && Ch(q + 1) is '\'' or '"')
            {
                interpolation = 1;
                q++;
            }
            char delimiter = Ch(q);
            bool template = Js && delimiter == '`';
            if (delimiter is not ('"' or '\'') && !template)
            {
                quote = default;
                return false;
            }
            int width = 1;
            if (Python && Ch(q + 1) == delimiter && Ch(q + 2) == delimiter) width = 3;
            if (CSharp && !verbatim && delimiter == '"' && Ch(q + 1) == '"' && Ch(q + 2) == '"')
            {
                width = 3;
                while (Ch(q + width) == '"') width++;
                style |= Style.CSharpRaw;
            }
            if (template) interpolation = 1;
            if (interpolation > 0 || CSharp && delimiter == '\'') style |= Style.Opaque;
            quote = new Quote(q, width, delimiter, style, interpolation, template || verbatim || width > 1);
            return true;
        }

        private int QuotedEnd(Quote quote, int nesting)
        {
            if (nesting == MaxNesting) return -1;
            bool verbatim = (quote.Style & Style.Verbatim) != 0;
            bool raw = (quote.Style & Style.CSharpRaw) != 0;
            for (int i = quote.Start + quote.Width; i < source.Length; i++)
            {
                char current = Ch(i);
                if (current == quote.Delimiter)
                {
                    if (verbatim && Ch(i + 1) == current) { i++; continue; }
                    int width = 1;
                    while (width < quote.Width && Ch(i + width) == current) width++;
                    if (width == quote.Width) return i;
                    i += width - 1;
                }
                else if (current == '\\' && !raw && !verbatim)
                {
                    i++;
                    if (Ch(i) == '\r' && Ch(i + 1) == '\n') i++;
                    if (Lua && Ch(i) == 'z')
                        while (char.IsWhiteSpace(Ch(i + 1))) i++;
                }
                else if (quote.InterpolationWidth > 0)
                {
                    int body = 0, required = 1;
                    char end = '}';
                    if (IsTjs(language) && current == '&') { body = i + 1; end = ';'; }
                    else if (HasRegex && current == '$' && Ch(i + 1) == '{') body = i + 2;
                    else if (!HasRegex && current == '{')
                    {
                        if (raw)
                        {
                            int width = 1;
                            while (Ch(i + width) == '{') width++;
                            if (width >= quote.InterpolationWidth) { body = i + width; required = quote.InterpolationWidth; }
                            else i += width - 1;
                        }
                        else if (Ch(i + 1) == '{') i++;
                        else body = i + 1;
                    }
                    if (body > 0)
                    {
                        i = InterpolationEnd(body, nesting + 1, end, required);
                        if (i < 0) return -1;
                    }
                    else if (!quote.Multiline && Newline(current)) return -1;
                }
                else if (!quote.Multiline && Newline(current)) return -1;
            }
            return -1;
        }

        private int InterpolationEnd(int start, int nesting, char terminal, int terminalWidth)
        {
            Span<char> groups = stackalloc char[MaxNesting];
            int depth = 0;
            char previous = '\0';
            for (int i = start; i < source.Length; i++)
            {
                char current = Ch(i);
                if (current == terminal && depth == 0)
                {
                    for (int j = 1; j < terminalWidth; j++)
                        if (Ch(i + j) != terminal) return -1;
                    return i + terminalWidth - 1;
                }
                if (current is '{' or '(' or '[')
                {
                    if (depth == MaxNesting) return -1;
                    groups[depth++] = current switch { '{' => '}', '(' => ')', _ => ']' };
                }
                else if (current is '}' or ')' or ']')
                {
                    if (depth == 0 || groups[--depth] != current) return -1;
                }
                else if (QuoteAt(i, out var nested))
                {
                    int end = QuotedEnd(nested, nesting);
                    if (end < 0) return -1;
                    i = end + nested.Width - 1;
                }
                else if (CStyle && Has(i, "/*"))
                {
                    int end = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    if (end < 0) return -1;
                    i = end + 1;
                }
                else if (CStyle && Has(i, "//") || Python && current == '#') i = LineEnd(i, true);
                else if (HasRegex && current == '/' && previous is '\0' or '(' or '[' or '{' or '=' or ',' or ':' or '?')
                {
                    int end = RegexEnd(i);
                    if (end < 0) return -1;
                    i = end - 1;
                }
                if (!char.IsWhiteSpace(current)) previous = current;
            }
            return -1;
        }

        private bool RegexMayStart()
        {
            return lastCode.Text == null || afterControlParen || (lastCode.Kind is Kind.Symbol or Kind.Name &&
                lastCode.Text is "=" or "(" or "[" or "{" or "}" or "," or ";" or ":" or "?" or "!" or ">" or
                    "+" or "-" or "*" or "%" or "&" or "|" or "~" or "^" or "return" or "yield" or "throw" or "case" or "else" or "do");
        }

        private int RegexEnd(int start)
        {
            bool charClass = false;
            for (int i = start + 1; i < source.Length && !Newline(Ch(i)); i++)
            {
                if (Ch(i) == '\\') i++;
                else if (Ch(i) == '[') charClass = true;
                else if (Ch(i) == ']') charClass = false;
                else if (Ch(i) == '/' && !charClass)
                {
                    while (char.IsAsciiLetter(Ch(i + 1))) i++;
                    return i + 1;
                }
            }
            return -1;
        }
    }
}

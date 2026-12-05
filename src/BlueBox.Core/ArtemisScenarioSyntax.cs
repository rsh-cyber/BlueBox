using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace BlueBox.Core;

internal static partial class ArtemisScenario
{
    private const int MaxDepth = 64;
    private const int MaxNodes = 250_000;
    private const int MaxLiteralCharacters = 256 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Encoding Japanese = Encoding.GetEncoding(DataJson.Japanese.CodePage,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    private readonly record struct Position(int Offset, int Line);
    private readonly record struct LuaKey(string? Name, int Index = 0);
    private readonly record struct LuaField(LuaKey Key, LuaValue Value);

    private sealed record LuaValue(Position At, LuaTable? Table = null, string? Text = null,
        double? Number = null, bool IsNil = false);

    private sealed class LuaTable(Position at)
    {
        private readonly Dictionary<LuaKey, LuaValue> index = [];
        internal Position At { get; } = at;
        internal List<LuaField> Fields { get; } = [];
        internal LuaValue? this[string name] => index.GetValueOrDefault(new(name));
        internal LuaValue? this[int number] => index.GetValueOrDefault(new(null, number));

        internal void Add(LuaKey key, LuaValue value)
        {
            if (!index.TryAdd(key, value)) throw Bad(value.At, "Lua 表含重复键");
            Fields.Add(new(key, value));
        }
    }

    private enum TokenKind
    {
        End, Identifier, Number, String, TableOpen, TableClose, KeyOpen, KeyClose, Equals, Comma, Semicolon
    }

    private readonly record struct LuaToken(TokenKind Kind, Position At, string Text = "", double Number = 0);

    private static InvalidDataException Bad(Position where, string reason) =>
        new($"Artemis AST 第 {where.Line} 行 @0x{where.Offset:X} · {reason}");

    private static LuaTable Parse(byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Encoding encoding = Utf8;
        int bom = 0;
        if (bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) bom = 3;
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE }))
        {
            encoding = new UnicodeEncoding(false, false, true);
            bom = 2;
        }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xFE, 0xFF }))
        {
            encoding = new UnicodeEncoding(true, false, true);
            bom = 2;
        }

        string text;
        try { text = encoding.GetString(bytes.AsSpan(bom)); }
        catch (DecoderFallbackException) when (bom == 0)
        {
            encoding = Japanese;
            text = encoding.GetString(bytes);
        }
        return new LuaParser(new LuaLexer(text, encoding, bom, token)).Read();
    }

    private sealed class LuaParser
    {
        private readonly LuaLexer lexer;
        private LuaToken current;
        private int nodes;

        internal LuaParser(LuaLexer lexer)
        {
            this.lexer = lexer;
            current = lexer.Next();
        }

        internal LuaTable Read()
        {
            if (ReadIdentifier("astver"))
            {
                Expect(TokenKind.Equals);
                LuaToken version = Expect(TokenKind.Number);
                if (version.Number is not (1 or 2)) throw Bad(version.At, "未知 AST 版本");
                ReadIf(TokenKind.Semicolon);
            }
            if (ReadIdentifier("astname"))
            {
                Expect(TokenKind.Equals);
                Expect(TokenKind.String);
                ReadIf(TokenKind.Semicolon);
            }
            if (!ReadIdentifier("ast")) throw Bad(current.At, "缺少 ast 表赋值");
            Expect(TokenKind.Equals);
            LuaTable table = ReadTable(Expect(TokenKind.TableOpen).At, 0);
            ReadIf(TokenKind.Semicolon);
            if (ReadIdentifier("return"))
            {
                if (!ReadIdentifier("ast")) throw Bad(current.At, "只接受 return ast");
                ReadIf(TokenKind.Semicolon);
            }
            if (current.Kind != TokenKind.End) throw Bad(current.At, "ast 表后含不支持的语句");
            return table;
        }

        private LuaTable ReadTable(Position at, int depth)
        {
            if (depth >= MaxDepth) throw Bad(at, "Lua 表嵌套超出上限");
            var table = new LuaTable(at);
            int implicitIndex = 1;
            while (!ReadIf(TokenKind.TableClose))
            {
                LuaKey key;
                LuaToken first;
                if (ReadIf(TokenKind.KeyOpen))
                {
                    LuaToken literal = current;
                    key = literal.Kind switch
                    {
                        TokenKind.String => new(literal.Text),
                        TokenKind.Number when literal.Number is >= int.MinValue and <= int.MaxValue &&
                            literal.Number == Math.Truncate(literal.Number) => new(null, (int)literal.Number),
                        _ => throw Bad(literal.At, "Lua 表键需为静态字符串或整数"),
                    };
                    Take();
                    Expect(TokenKind.KeyClose);
                    Expect(TokenKind.Equals);
                    first = Take();
                }
                else
                {
                    first = Take();
                    if (first.Kind == TokenKind.Identifier && ReadIf(TokenKind.Equals))
                    {
                        if (IsReserved(first.Text)) throw Bad(first.At, "Lua 保留字不能作为裸键");
                        key = new(first.Text);
                        first = Take();
                    }
                    else key = new(null, implicitIndex++);
                }

                if (++nodes > MaxNodes) throw Bad(first.At, "Lua 表节点数超出上限");
                LuaValue value = first.Kind switch
                {
                    TokenKind.TableOpen => new(first.At, Table: ReadTable(first.At, depth + 1)),
                    TokenKind.String => new(first.At, Text: first.Text),
                    TokenKind.Number => new(first.At, Number: first.Number),
                    TokenKind.Identifier when first.Text == "nil" => new(first.At, IsNil: true),
                    TokenKind.Identifier when first.Text is "true" or "false" => new(first.At),
                    _ => throw Bad(first.At, "Lua 值需为字面量，表达式和语句待核"),
                };
                table.Add(key, value);
                if (current.Kind != TokenKind.TableClose && !ReadIf(TokenKind.Comma) && !ReadIf(TokenKind.Semicolon))
                    throw Bad(current.At, "缺少 Lua 表字段分隔符");
            }
            return table;
        }

        private static bool IsReserved(string identifier) => identifier is "and" or "break" or "do" or "else" or "elseif" or
            "end" or "false" or "for" or "function" or "goto" or "if" or "in" or "local" or "nil" or "not" or "or" or
            "repeat" or "return" or "then" or "true" or "until" or "while";

        private bool ReadIdentifier(string identifier)
        {
            if (current.Kind != TokenKind.Identifier || current.Text != identifier) return false;
            Take();
            return true;
        }

        private bool ReadIf(TokenKind kind)
        {
            if (current.Kind != kind) return false;
            Take();
            return true;
        }

        private LuaToken Expect(TokenKind kind) => current.Kind == kind ? Take() :
            throw Bad(current.At, $"不符合 Lua 字面量语法（需要 {kind}）");

        private LuaToken Take()
        {
            LuaToken previous = current;
            current = lexer.Next();
            return previous;
        }
    }

    private sealed class LuaLexer(string text, Encoding encoding, int bom, CancellationToken token)
    {
        private int pos, previous, checkpoint;
        private int byteOffset = bom, line = 1;

        internal LuaToken Next()
        {
            SkipTrivia();
            Position at = Here();
            if (pos == text.Length) return new(TokenKind.End, at);
            char c = Peek();
            if (c is '"' or '\'') return new(TokenKind.String, at, ReadQuoted(at));
            if (c == '[' && LongOpen() is int level)
                return new(TokenKind.String, at, ReadLong(level, capture: true, at));
            if (char.IsAsciiLetter(c) || c == '_')
            {
                int start = pos;
                do Move(); while (char.IsAsciiLetterOrDigit(Peek()) || Peek() == '_');
                if (pos - start > MaxLiteralCharacters) throw Bad(at, "Lua 标识符超出长度上限");
                return new(TokenKind.Identifier, at, text[start..pos]);
            }
            if (char.IsAsciiDigit(c) || c == '-' || (c == '.' && char.IsAsciiDigit(Peek(1))))
                return new(TokenKind.Number, at, Number: ReadNumber(at));

            Move();
            return c switch
            {
                '{' => new(TokenKind.TableOpen, at),
                '}' => new(TokenKind.TableClose, at),
                '[' => new(TokenKind.KeyOpen, at),
                ']' => new(TokenKind.KeyClose, at),
                '=' => new(TokenKind.Equals, at),
                ',' => new(TokenKind.Comma, at),
                ';' => new(TokenKind.Semicolon, at),
                _ => throw Bad(at, "Lua 含不支持的标点或表达式"),
            };
        }

        private double ReadNumber(Position at)
        {
            int start = pos;
            if (Peek() == '-') Move();
            while (char.IsAsciiDigit(Peek())) Move();
            if (Peek() == '.' && Peek(1) != '.')
            {
                Move();
                while (char.IsAsciiDigit(Peek())) Move();
            }
            if (Peek() is 'e' or 'E')
            {
                Move();
                if (Peek() is '+' or '-') Move();
                while (char.IsAsciiDigit(Peek())) Move();
            }
            if (pos - start > 64 ||
                !double.TryParse(text.AsSpan(start, pos - start), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
                !double.IsFinite(value))
                throw Bad(at, "Lua 数值格式不受支持");
            return value;
        }

        private string ReadQuoted(Position at)
        {
            char quote = Peek();
            Move();
            int start = pos, literalStart = pos;
            StringBuilder? result = null;
            while (pos < text.Length && pos - literalStart <= MaxLiteralCharacters)
            {
                char c = Peek();
                if (c == quote)
                {
                    string value = result == null ? text[start..pos] : result.Append(text.AsSpan(start, pos - start)).ToString();
                    Move();
                    return value;
                }
                if (c is '\0' or '\r' or '\n') throw Bad(at, "Lua 引号字符串未结束");
                if (c != '\\') { Move(); continue; }
                result ??= new StringBuilder();
                result.Append(text.AsSpan(start, pos - start));
                ReadEscape(result, at);
                start = pos;
            }
            throw Bad(at, "Lua 引号字符串截断或超出长度上限");
        }

        private void ReadEscape(StringBuilder result, Position at)
        {
            Move();
            char escaped = Peek();
            if (escaped == 'x' || char.IsAsciiDigit(escaped))
            {
                var bytes = new List<byte>();
                while (true)
                {
                    int value;
                    if (Peek() == 'x')
                    {
                        Move();
                        if (Hex(Peek()) is not int high || Hex(Peek(1)) is not int low)
                            throw Bad(at, "Lua 十六进制转义不完整");
                        value = high * 16 + low;
                        Move(2);
                    }
                    else
                    {
                        value = 0;
                        for (int i = 0; i < 3 && char.IsAsciiDigit(Peek()); i++, Move())
                            value = value * 10 + Peek() - '0';
                        if (value > byte.MaxValue) throw Bad(at, "Lua 十进制转义超出单字节范围");
                    }
                    bytes.Add((byte)value);
                    if (bytes.Count > MaxLiteralCharacters / 2) throw Bad(at, "Lua 转义序列超出长度上限");
                    if (Peek() != '\\' || (Peek(1) != 'x' && !char.IsAsciiDigit(Peek(1)))) break;
                    Move();
                }
                var byteEncoding = encoding is UnicodeEncoding ? Utf8 : encoding;
                result.Append(byteEncoding.GetString(CollectionsMarshal.AsSpan(bytes)));
                return;
            }
            if (escaped is '\r' or '\n')
            {
                Newline();
                result.Append('\n');
                return;
            }

            if (pos == text.Length) throw Bad(at, "Lua 转义截断");
            Move();
            if (escaped == 'z')
            {
                SkipSpace();
                return;
            }
            if (escaped == 'u')
            {
                if (Peek() != '{') throw Bad(at, "Lua Unicode 转义缺少花括号");
                Move();
                int value = 0, digits = 0;
                while (Hex(Peek()) is int hex && digits < 6)
                {
                    value = value * 16 + hex;
                    digits++;
                    Move();
                }
                if (digits == 0 || Peek() != '}' || !Rune.TryCreate(value, out var rune))
                    throw Bad(at, "Lua Unicode 转义无效");
                result.Append(rune.ToString());
                Move();
                return;
            }
            result.Append(escaped switch
            {
                '\\' or '"' or '\'' => escaped,
                'a' => '\a', 'b' => '\b', 'f' => '\f', 'n' => '\n', 'r' => '\r', 't' => '\t', 'v' => '\v',
                _ => throw Bad(at, "Lua 含未知转义"),
            });
        }

        private int? LongOpen()
        {
            if (Peek() != '[') return null;
            int level = 0;
            while (level < 32 && Peek(level + 1) == '=') level++;
            return Peek(level + 1) == '[' ? level : null;
        }

        private string ReadLong(int level, bool capture, Position at)
        {
            Move(level + 2);
            if (Peek() is '\r' or '\n') Newline();
            int start = pos;
            StringBuilder? result = capture ? new StringBuilder() : null;
            while (pos < text.Length)
            {
                if (Peek() == ']' && Peek(level + 1) == ']' &&
                    text.AsSpan(pos + 1, level).IndexOfAnyExcept('=') < 0)
                {
                    Move(level + 2);
                    return result?.ToString() ?? "";
                }
                if (capture && pos - start >= MaxLiteralCharacters) throw Bad(at, "Lua 长字符串超出长度上限");
                if (Peek() is '\r' or '\n')
                {
                    result?.Append('\n');
                    Newline();
                }
                else
                {
                    result?.Append(Peek());
                    Move();
                }
            }
            throw Bad(at, "Lua 长字符串或块注释未结束");
        }

        private void SkipTrivia()
        {
            while (true)
            {
                SkipSpace();
                if (Peek() != '-' || Peek(1) != '-') return;
                Move(2);
                if (LongOpen() is int level)
                    ReadLong(level, capture: false, Here());
                else
                    while (pos < text.Length && Peek() is not ('\r' or '\n')) Move();
            }
        }

        private void SkipSpace()
        {
            while (true)
            {
                if (Peek() is '\r' or '\n') Newline();
                else if (Peek() is ' ' or '\t' or '\f' or '\v') Move();
                else return;
            }
        }

        private void Newline()
        {
            char first = Peek();
            Move();
            if (Peek() is '\r' or '\n' && Peek() != first) Move();
            line++;
        }

        private void Move(int count = 1)
        {
            pos += count;
            if (pos - checkpoint < 4096) return;
            token.ThrowIfCancellationRequested();
            checkpoint = pos;
        }

        private Position Here()
        {
            byteOffset += encoding.GetByteCount(text.AsSpan(previous, pos - previous));
            previous = pos;
            return new(byteOffset, line);
        }

        private char Peek(int lookahead = 0) => pos + lookahead < text.Length ? text[pos + lookahead] : '\0';

        private static int? Hex(char c) => c switch
        {
            >= '0' and <= '9' => c - '0',
            >= 'a' and <= 'f' => c - 'a' + 10,
            >= 'A' and <= 'F' => c - 'A' + 10,
            _ => null,
        };
    }
}

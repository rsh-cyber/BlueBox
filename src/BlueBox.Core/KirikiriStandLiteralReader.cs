using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

// Converts only literals from loose JSON and Kirikiri saveStruct dumps into JSON tokens.
internal sealed class KirikiriStandLiteralReader(string text, Utf8JsonWriter output, CancellationToken token)
{
    internal const int MaxDepth = 64;
    private int position;

    internal static JsonDocument Parse(string text, CancellationToken token)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer, new() { MaxDepth = MaxDepth });
        var reader = new KirikiriStandLiteralReader(text, writer, token);
        reader.ReadValue(0);
        reader.Take(';');
        reader.SkipTrivia();
        if (reader.position != text.Length) throw reader.BadLiteral();
        writer.Flush();
        return JsonDocument.Parse(buffer.WrittenMemory, new() { MaxDepth = MaxDepth });
    }

    private void ReadValue(int depth)
    {
        token.ThrowIfCancellationRequested();
        SkipTrivia();
        if (depth >= MaxDepth) throw BadLiteral();
        if (text.AsSpan(position).StartsWith("(const)", StringComparison.Ordinal))
        {
            position += "(const)".Length;
            SkipTrivia();
            if (Current is not ('[' or '%')) throw BadLiteral();
        }

        switch (Current)
        {
            case '{':
                position++;
                ReadContainer('}', isObject: true, depth);
                break;
            case '%':
                position++;
                Require('[');
                ReadContainer(']', isObject: true, depth);
                break;
            case '[':
                position++;
                ReadContainer(']', isObject: false, depth);
                break;
            case '"' or '\'':
                output.WriteStringValue(ReadString());
                break;
            case '+' or '-' or >= '0' and <= '9':
                ReadNumber();
                break;
            default:
                switch (ReadIdentifier())
                {
                    case "true": output.WriteBooleanValue(true); break;
                    case "false": output.WriteBooleanValue(false); break;
                    case "null" or "void": output.WriteNullValue(); break;
                    default: throw BadLiteral();
                }
                break;
        }
    }

    private void ReadContainer(char closing, bool isObject, int depth)
    {
        if (isObject) output.WriteStartObject();
        else output.WriteStartArray();
        while (!Take(closing))
        {
            if (isObject)
            {
                string key = Current is '"' or '\'' ? ReadString() : ReadIdentifier();
                if (!Take(':'))
                {
                    Require('=');
                    Require('>');
                }
                output.WritePropertyName(key);
            }
            ReadValue(depth + 1);
            if (Take(closing)) break;
            Require(',');
        }
        if (isObject) output.WriteEndObject();
        else output.WriteEndArray();
    }

    private string ReadIdentifier()
    {
        int start = position;
        while (char.IsLetterOrDigit(Current) || Current is '_' or '$') position++;
        if (start == position) throw BadLiteral();
        return text[start..position];
    }

    private void ReadNumber()
    {
        int start = position;
        while (char.IsAsciiDigit(Current) || Current is '+' or '-' or '.' or 'E' or 'e') position++;
        var literal = text.AsSpan(start, position - start);
        if (!double.TryParse(literal, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) || !double.IsFinite(number))
            throw BadLiteral();
        // Keep exporter spellings such as 001, which can be significant in matching image basenames.
        output.WriteStringValue(literal);
    }

    private string ReadString()
    {
        char quote = text[position++];
        var result = new StringBuilder();
        while (position < text.Length)
        {
            char c = text[position++];
            if (c == quote) return result.ToString();
            if (c < ' ') throw BadLiteral();
            if (c == '\\')
            {
                if (position == text.Length) throw BadLiteral();
                c = text[position++] switch
                {
                    'n' => '\n', 'r' => '\r', 't' => '\t', 'b' => '\b', 'f' => '\f',
                    'v' => '\v', '0' => '\0', 'u' => ReadHex(4), 'x' => ReadHex(2),
                    '\'' => '\'', '"' => '"', '\\' => '\\', '/' => '/',
                    _ => throw BadLiteral()
                };
            }
            result.Append(c);
        }
        throw BadLiteral();
    }

    private char ReadHex(int length)
    {
        if (position > text.Length - length || !ushort.TryParse(text.AsSpan(position, length), NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture, out ushort code)) throw BadLiteral();
        position += length;
        return (char)code;
    }

    private char Current => position < text.Length ? text[position] : '\0';

    private bool Take(char expected)
    {
        SkipTrivia();
        if (Current != expected) return false;
        position++;
        return true;
    }

    private void Require(char expected)
    {
        if (!Take(expected)) throw BadLiteral();
    }

    private void SkipTrivia()
    {
        while (position < text.Length)
        {
            if (char.IsWhiteSpace(Current)) { position++; continue; }
            if (Current != '/' || position + 1 == text.Length) return;
            if (text[position + 1] == '/')
            {
                position += 2;
                while (position < text.Length && Current is not ('\r' or '\n')) position++;
            }
            else if (text[position + 1] == '*')
            {
                int end = text.IndexOf("*/", position + 2, StringComparison.Ordinal);
                if (end < 0) throw BadLiteral();
                position = end + 2;
            }
            else return;
        }
    }

    private JsonException BadLiteral() => new("宽松立绘元数据含无效字符，位置 " + position.ToString(CultureInfo.InvariantCulture) + "。");
}

using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace BlueBox.Core;

// Format layout follows GARbro2 ExScriptFormat (MIT). See Licenses/garbro2.txt.
internal static partial class ScriptPayloads
{
    private static readonly byte[] ExDecodeTable = CreateExDecodeTable();

    private static int ExDataOffset(ReadOnlySpan<byte> header)
    {
        if (header.Length < 32 || !header.StartsWith("HEAD"u8) || !header[8..].StartsWith("EXTF"u8))
            return 0;
        if (header[20..].StartsWith("DATA"u8)) return 32;
        return header.Length >= 36 && header[24..].StartsWith("DATA"u8) ? 36 : 0;
    }

    private static Output ReadAliceEx(byte[] source, CancellationToken token)
    {
        int start = ExDataOffset(source);
        Check(start != 0);
        int packed = BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(start - 8));
        int expanded = BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(start - 4));
        Check(packed is > 0 && packed == source.Length - start && expanded is > 0 and <= Limit);
        Span<byte> body = source.AsSpan(start);
        for (int i = 0; i < body.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            body[i] = ExDecodeTable[body[i]];
        }
        var data = LegacyCompression.Inflate(body, token, expanded);
        return new(WriteExJson(data, token), ".json");
    }

    private static byte[] CreateExDecodeTable()
    {
        var table = new byte[256];
        for (int i = 0; i < table.Length; i++)
        {
            int count = BitOperations.PopCount((uint)i);
            int right = count % 2 == 0 ? count : 8 - count;
            table[i] = (byte)((i >> right) | (i << (8 - right)));
        }
        return table;
    }

    private static byte[] WriteExJson(byte[] data, CancellationToken token)
    {
        var parser = new ExDocument(data, token);
        using var result = new MemoryStream();
        using (var writer = new Utf8JsonWriter(result, new() { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            parser.Write(writer);
        return result.ToArray();
    }

    private sealed class ExDocument(byte[] data, CancellationToken token)
    {
        private int position;
        private int items;

        internal void Write(Utf8JsonWriter json)
        {
            json.WriteStartObject();
            json.WriteStartArray("blocks");
            int blocks = 0;
            while (position < data.Length)
            {
                Check(data.Length - position >= 8);
                int type = Number(data.Length);
                int end = BlockEnd(data.Length);
                string name = String(end);
                json.WriteStartObject();
                json.WriteString("name", name);
                json.WriteString("type", TypeName(type));
                json.WritePropertyName("value");
                Value(json, type, end, 0);
                json.WriteEndObject();
                FinishBlock(end);
                blocks++;
            }
            Check(blocks > 0);
            json.WriteEndArray();
            json.WriteEndObject();
        }

        private void Value(Utf8JsonWriter json, int type, int end, int depth)
        {
            Item(json, depth);
            switch (type)
            {
                case 1:
                    json.WriteNumberValue(Number(end));
                    break;
                case 2:
                    float value = BitConverter.Int32BitsToSingle(Number(end));
                    if (float.IsFinite(value)) json.WriteNumberValue(value);
                    else json.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
                    break;
                case 3:
                    json.WriteStringValue(String(end));
                    break;
                case 4:
                    Table(json, end, depth + 1);
                    break;
                case 5:
                    List(json, end, depth + 1);
                    break;
                case 6:
                    Tree(json, end, depth + 1);
                    break;
                default:
                    throw new InvalidDataException("Unknown PACTEX value type.");
            }
        }

        private void Table(Utf8JsonWriter json, int end, int depth)
        {
            json.WriteStartObject();
            json.WriteStartArray("fields");
            int fields = Count(end);
            for (int i = 0; i < fields; i++) Field(json, end, depth);
            json.WriteEndArray();
            int columns = Count(end), rows = Count(end);
            if (fields > 0 && columns != fields && rows == fields)
                (columns, rows) = (rows, columns);
            Check((long)columns * rows <= 200000 - items && 4L * columns * rows <= end - position);
            json.WriteStartArray("rows");
            for (int y = 0; y < rows; y++)
            {
                Item(json, depth);
                json.WriteStartArray();
                for (int x = 0; x < columns; x++) Value(json, Number(end), end, depth);
                json.WriteEndArray();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }

        private void Field(Utf8JsonWriter json, int end, int depth)
        {
            Item(json, depth);
            int type = Number(end);
            string name = String(end);
            bool hasDefault = Number(end) != 0, indexed = Number(end) != 0;
            json.WriteStartObject();
            json.WriteString("name", name);
            json.WriteString("type", TypeName(type));
            json.WriteBoolean("indexed", indexed);
            if (hasDefault)
            {
                json.WritePropertyName("default");
                Value(json, type, end, depth + 1);
            }
            if (type == 4)
            {
                json.WriteStartArray("fields");
                int fields = Count(end);
                for (int i = 0; i < fields; i++) Field(json, end, depth + 1);
                json.WriteEndArray();
            }
            json.WriteEndObject();
        }

        private void List(Utf8JsonWriter json, int end, int depth)
        {
            int count = Count(end);
            json.WriteStartArray();
            for (int i = 0; i < count; i++)
            {
                int type = Number(end);
                int itemEnd = BlockEnd(end);
                json.WriteStartObject();
                json.WriteString("type", TypeName(type));
                json.WritePropertyName("value");
                Value(json, type, itemEnd, depth);
                json.WriteEndObject();
                FinishBlock(itemEnd);
            }
            json.WriteEndArray();
        }

        private void Tree(Utf8JsonWriter json, int end, int depth)
        {
            Item(json, depth);
            json.WriteStartObject();
            json.WriteString("name", String(end));
            if (Number(end) == 0)
            {
                int count = Count(end);
                json.WriteStartArray("children");
                for (int i = 0; i < count; i++) Tree(json, end, depth + 1);
                json.WriteEndArray();
            }
            else
            {
                int type = Number(end);
                int leafEnd = BlockEnd(end);
                json.WriteString("valueName", String(leafEnd));
                json.WriteString("type", TypeName(type));
                json.WritePropertyName("value");
                Value(json, type, leafEnd, depth);
                FinishBlock(leafEnd);
                json.WriteNumber("leafFooter", Number(end));
            }
            json.WriteEndObject();
        }

        private static string TypeName(int type) => type switch
        {
            1 => "int", 2 => "float", 3 => "string", 4 => "table", 5 => "list", 6 => "tree",
            _ => throw new InvalidDataException("Unknown PACTEX value type.")
        };

        private void Item(Utf8JsonWriter json, int depth)
        {
            token.ThrowIfCancellationRequested();
            Check(depth <= 32 && ++items <= 200000 && json.BytesPending + json.BytesCommitted <= Limit);
        }

        private int BlockEnd(int end)
        {
            int length = Number(end);
            Check(length > 0 && length <= end - position);
            return position + length;
        }

        private void FinishBlock(int end)
        {
            Check(end >= position && end - position <= 3 &&
                data.AsSpan(position, end - position).IndexOfAnyExcept((byte)0) < 0);
            position = end;
        }

        private int Count(int end)
        {
            int count = Number(end);
            Check(count is >= 0 and <= 200000);
            return count;
        }

        private int Number(int end)
        {
            Check(position <= end - 4);
            int value = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(position));
            position += 4;
            return value;
        }

        private string String(int end)
        {
            int length = Number(end);
            Check(length >= 0 && length <= 10000 && length <= end - position);
            var text = data.AsSpan(position, length);
            position += length;
            int zero = text.IndexOf((byte)0);
            if (zero >= 0) text = text[..zero];
            try { return Japanese.GetString(text); }
            catch (DecoderFallbackException) { return Utf8.GetString(text); }
        }
    }
}

using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal sealed record RpgDataNode(int Offset, object? Value, string? ClassName = null);

internal sealed class RubyMarshalReader
{
    internal const int MaximumBytes = 32 * 1024 * 1024;
    private const int MaximumDepth = 64;
    private const int MaximumNodes = 1_000_000;
    private const int MaximumSymbolBytes = 512;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Encoding Ascii = Encoding.GetEncoding(20127,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    private static readonly Encoding Windows31J = CodePagesEncodingProvider.Instance.GetEncoding(932,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;

    private readonly byte[] bytes;
    private readonly CancellationToken token;
    // CRuby uses separate zero-based symbol and object tables. Pending entries also detect cycles.
    private readonly List<string?> symbols = [];
    private readonly List<RpgDataNode?> objects = [];
    private int position = 2;
    private int nodes;
    private bool hasObjectLinks;

    private RubyMarshalReader(byte[] bytes, CancellationToken token)
    {
        this.bytes = bytes;
        this.token = token;
    }

    internal static RpgDataNode Read(byte[] data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (data.Length > MaximumBytes)
            throw Invalid(0, "输入超出字节预算");
        if (data.Length < 2 || data[0] != 4 || data[1] != 8)
            throw Invalid(0, "需要版本 4.8");

        var reader = new RubyMarshalReader(data, token);
        var root = reader.ReadValue(0);
        if (reader.position != data.Length)
            throw Invalid(reader.position, "根对象后存在尾随数据");
        if (reader.hasObjectLinks)
        {
            int remainingNodes = MaximumNodes;
            int remainingText = MaximumBytes;
            reader.CheckExpandedTree(root, 0, ref remainingNodes, ref remainingText);
        }
        return root;
    }

    private RpgDataNode ReadValue(int depth)
    {
        int offset = BeginNode(depth);
        byte tag = ReadByte();
        return tag switch
        {
            (byte)'0' => new(offset, null),
            (byte)'T' => new(offset, true),
            (byte)'F' => new(offset, false),
            (byte)'i' => new(offset, (long)ReadPackedInt()),
            (byte)'l' => ReadBigInteger(offset),
            (byte)'f' => ReadFloat(offset),
            (byte)'"' => ReadString(offset, depth, false),
            (byte)':' or (byte)';' => ReadSymbolValue(offset, depth, tag, false),
            (byte)'I' => ReadWrappedValue(offset, depth),
            (byte)'@' => ReadObjectLink(offset),
            (byte)'[' => ReadArray(offset, depth),
            (byte)'{' or (byte)'}' => ReadHash(offset, depth, tag == '}'),
            (byte)'o' => ReadRpgObject(offset, depth),
            (byte)'u' => ReadRgssPayload(offset, depth),
            _ => throw Invalid(offset, $"不支持的对象类型 0x{tag:X2}"),
        };
    }

    private RpgDataNode ReadWrappedValue(int offset, int depth) => ReadByte() switch
    {
        (byte)'"' => ReadString(offset, depth, true),
        (byte)':' => ReadSymbolValue(offset, depth, (byte)':', true),
        _ => throw Invalid(offset, "不支持此实例变量包装"),
    };

    private RpgDataNode ReadArray(int offset, int depth)
    {
        int slot = ReserveObject();
        int count = ReadCollectionCount(1);
        var items = new List<RpgDataNode>();
        for (int index = 0; index < count; index++)
            items.Add(ReadValue(depth + 1));
        return FinishObject(slot, new(offset, items.AsReadOnly()));
    }

    private RpgDataNode ReadHash(int offset, int depth, bool hasDefault)
    {
        int slot = ReserveObject();
        int count = ReadCollectionCount(2);
        var fields = new Dictionary<string, RpgDataNode>(StringComparer.Ordinal);
        for (int index = 0; index < count; index++)
        {
            var key = ReadValue(depth + 1);
            if (key.Value is not long number)
                throw Invalid(key.Offset, "RPG 数据哈希需要整数键");
            if (!fields.TryAdd(number.ToString(CultureInfo.InvariantCulture), ReadValue(depth + 1)))
                throw Invalid(key.Offset, "重复的哈希键");
        }
        if (hasDefault)
            ReadValue(depth + 1);
        return FinishObject(slot, new(offset, new ReadOnlyDictionary<string, RpgDataNode>(fields)));
    }

    private RpgDataNode ReadRpgObject(int offset, int depth)
    {
        int slot = ReserveObject();
        string className = ReadSymbol(depth + 1);
        if (!IsRpgClass(className))
            throw Invalid(offset, "不支持的 RPG 数据类");

        int count = ReadCollectionCount(2);
        var fields = new Dictionary<string, RpgDataNode>(StringComparer.Ordinal);
        for (int index = 0; index < count; index++)
        {
            int keyOffset = position;
            string key = ReadSymbol(depth + 1);
            if (!key.StartsWith('@') || !IsIdentifier(key.AsSpan(1), constant: false))
                throw Invalid(keyOffset, "实例变量名称无效");
            if (!fields.TryAdd(key[1..], ReadValue(depth + 1)))
                throw Invalid(keyOffset, "重复的实例变量");
        }
        return FinishObject(slot, new(offset, new ReadOnlyDictionary<string, RpgDataNode>(fields), className));
    }

    private RpgDataNode ReadRgssPayload(int offset, int depth)
    {
        string className = ReadSymbol(depth + 1);
        if (className is not ("Table" or "Color" or "Tone"))
            throw Invalid(offset, "不支持的 RGSS 扩展载荷");

        var payload = ReadPayload(ReadPackedInt());
        bool valid = className == "Table" ? ValidTable(payload) : ValidChannels(payload);
        if (!valid)
            throw Invalid(offset, $"{className} 载荷形状无效");
        var node = new RpgDataNode(offset, null, className);
        objects.Add(node);
        return node;
    }

    private static bool ValidTable(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 20 || (payload.Length - 20) % 2 != 0)
            return false;

        int dimensions = BinaryPrimitives.ReadInt32LittleEndian(payload);
        int x = BinaryPrimitives.ReadInt32LittleEndian(payload[4..]);
        int y = BinaryPrimitives.ReadInt32LittleEndian(payload[8..]);
        int z = BinaryPrimitives.ReadInt32LittleEndian(payload[12..]);
        int count = BinaryPrimitives.ReadInt32LittleEndian(payload[16..]);
        if (dimensions is < 1 or > 3 || x < 0 || y < 0 || z < 0 ||
            (dimensions == 1 && y != 1) || (dimensions < 3 && z != 1) ||
            count != (payload.Length - 20) / 2)
            return false;

        long area = (long)x * y;
        return z == 0 ? count == 0 : area <= count && area * z == count;
    }

    private static bool ValidChannels(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != 4 * sizeof(double))
            return false;
        for (int index = 0; index < payload.Length; index += sizeof(double))
            if (!double.IsFinite(BinaryPrimitives.ReadDoubleLittleEndian(payload[index..])))
                return false;
        return true;
    }

    private RpgDataNode ReadBigInteger(int offset)
    {
        byte sign = ReadByte();
        int words = ReadPackedInt();
        if (sign is not ((byte)'+' or (byte)'-') || words is < 1 or > 4)
            throw Invalid(offset, "扩展整数超出支持范围");
        var payload = ReadPayload(words * 2);
        ulong magnitude = 0;
        for (int index = 0; index < payload.Length; index++)
            magnitude |= (ulong)payload[index] << (8 * index);
        if (magnitude > (sign == '-' ? 1ul << 63 : long.MaxValue))
            throw Invalid(offset, "扩展整数超出支持范围");
        long value = sign == '-' ? unchecked(-(long)magnitude) : (long)magnitude;
        var node = new RpgDataNode(offset, value);
        objects.Add(node);
        return node;
    }

    private RpgDataNode ReadFloat(int offset)
    {
        int length = ReadPackedInt();
        if (length is < 1 or > 100)
            throw Invalid(offset, "浮点值长度无效");
        var payload = ReadPayload(length);
        int separator = payload.IndexOf((byte)0);
        var number = separator < 0 ? payload : payload[..separator];
        double value;
        if (number.SequenceEqual("nan"u8))
            value = double.NaN;
        else if (number.SequenceEqual("inf"u8))
            value = double.PositiveInfinity;
        else if (number.SequenceEqual("-inf"u8))
            value = double.NegativeInfinity;
        else if (!double.TryParse(number, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint |
            NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out value) || !double.IsFinite(value))
            throw Invalid(offset, "浮点值无效");

        if (separator >= 0)
            value = RestoreLegacyMantissa(value, payload[(separator + 1)..], offset);
        var node = new RpgDataNode(offset, value);
        objects.Add(node);
        return node;
    }

    private static double RestoreLegacyMantissa(double value, ReadOnlySpan<byte> lowBits, int offset)
    {
        // Ruby 1.8 optionally appended up to 16 mantissa bits after the decimal value.
        if (lowBits.Length is < 1 or > 2 || value == 0 || !double.IsFinite(value))
            throw Invalid(offset, "浮点尾数无效");
        int exponent = Math.ILogB(value) + 1 - 37;
        double mantissa = Math.Floor(Math.ScaleB(Math.Abs(value), -exponent));
        for (int index = 0; index < lowBits.Length; index++)
            mantissa += Math.ScaleB(lowBits[index], -8 * (index + 1));
        return Math.CopySign(Math.ScaleB(mantissa, exponent), value);
    }

    private RpgDataNode ReadString(int offset, int depth, bool wrapped)
    {
        var payload = ReadPayload(ReadPackedInt());
        int slot = ReserveObject();
        var encoding = wrapped ? ReadEncoding(depth + 1) : null;
        return FinishObject(slot, new(offset, Decode(payload, encoding, offset)));
    }

    private string ReadSymbol(int depth)
    {
        int offset = BeginNode(depth);
        byte tag = ReadByte();
        return tag == 'I' ? ReadSymbolBody(offset, depth, ReadByte(), true) : ReadSymbolBody(offset, depth, tag, false);
    }

    private RpgDataNode ReadSymbolValue(int offset, int depth, byte tag, bool wrapped)
    {
        ReadSymbolBody(offset, depth, tag, wrapped);
        // Symbol-typed event parameters must stay distinct from text and asset names.
        return new(offset, null, "Symbol");
    }

    private string ReadSymbolBody(int offset, int depth, byte tag, bool wrapped)
    {
        if (tag == ';' && !wrapped)
        {
            int link = ReadPackedInt();
            if ((uint)link >= (uint)symbols.Count || symbols[link] is not { } symbol)
                throw Invalid(offset, "无效的符号链接");
            return symbol;
        }
        if (tag != ':')
            throw Invalid(offset, "需要符号");

        int length = ReadPackedInt();
        if (length > MaximumSymbolBytes)
            throw Invalid(offset, "符号超出字节预算");
        var payload = ReadPayload(length);
        int slot = symbols.Count;
        symbols.Add(null);
        var encoding = wrapped ? ReadEncoding(depth + 1) : null;
        string value = Decode(payload, encoding, offset);
        symbols[slot] = value;
        return value;
    }

    private Encoding? ReadEncoding(int depth)
    {
        int offset = position;
        if (ReadCollectionCount(2) != 1)
            throw Invalid(offset, "需要唯一的编码标记");
        string key = ReadSymbol(depth);
        var encodingValue = ReadValue(depth);
        if (key == "E" && encodingValue.Value is bool utf8)
            return utf8 ? Utf8 : Ascii;
        if (key != "encoding" || encodingValue.Value is not string { Length: <= 32 } name)
            throw Invalid(offset, "未知的编码标记");
        return name.ToUpperInvariant() switch
        {
            "UTF-8" or "UTF8" => Utf8,
            "US-ASCII" or "ASCII" => Ascii,
            "WINDOWS-31J" or "CP932" or "SHIFT_JIS" or "SHIFT-JIS" or "SJIS" => Windows31J,
            "ASCII-8BIT" or "BINARY" => null,
            _ => throw Invalid(offset, "不支持的字符串编码"),
        };
    }

    private static string Decode(ReadOnlySpan<byte> payload, Encoding? encoding, int offset)
    {
        try
        {
            return (encoding ?? Utf8).GetString(payload);
        }
        catch (DecoderFallbackException) when (encoding is null)
        {
            // RGSS1 did not store a Ruby Encoding tag. Untagged files may use the Windows Japanese code page.
            try
            {
                return Windows31J.GetString(payload);
            }
            catch (DecoderFallbackException)
            {
                throw Invalid(offset, "未标记字符串的 UTF-8 和 Windows-31J 解码均失败");
            }
        }
        catch (DecoderFallbackException)
        {
            throw Invalid(offset, "字符串与编码标记不符");
        }
    }

    private int ReserveObject()
    {
        int slot = objects.Count;
        objects.Add(null);
        return slot;
    }

    private RpgDataNode FinishObject(int slot, RpgDataNode node)
    {
        objects[slot] = node;
        return node;
    }

    private RpgDataNode ReadObjectLink(int offset)
    {
        int link = ReadPackedInt();
        if ((uint)link >= (uint)objects.Count || objects[link] is not { } node)
            throw Invalid(offset, "无效或循环的对象链接");
        hasObjectLinks = true;
        return node with { Offset = offset };
    }

    private int BeginNode(int depth)
    {
        token.ThrowIfCancellationRequested();
        if (depth >= MaximumDepth || ++nodes > MaximumNodes)
            throw Invalid(position, "超出节点或嵌套预算");
        return position;
    }

    private void CheckExpandedTree(RpgDataNode node, int depth, ref int remainingNodes, ref int remainingText)
    {
        token.ThrowIfCancellationRequested();
        if (depth >= MaximumDepth || --remainingNodes < 0)
            throw Invalid(node.Offset, "对象链接展开超出节点或嵌套预算");
        if (node.Value is string text && (remainingText -= text.Length) < 0)
            throw Invalid(node.Offset, "对象链接展开超出文本预算");
        if (node.Value is IReadOnlyList<RpgDataNode> list)
            foreach (var child in list)
                CheckExpandedTree(child, depth + 1, ref remainingNodes, ref remainingText);
        if (node.Value is IReadOnlyDictionary<string, RpgDataNode> fields)
            foreach (var child in fields.Values)
                CheckExpandedTree(child, depth + 1, ref remainingNodes, ref remainingText);
    }

    private int ReadCollectionCount(int nodesPerEntry)
    {
        // This checks feasibility. Container storage grows as child nodes spend the shared budget.
        int offset = position;
        int count = ReadPackedInt();
        if (count < 0 || count > (bytes.Length - position) / nodesPerEntry || count > (MaximumNodes - nodes) / nodesPerEntry)
            throw Invalid(offset, "集合长度超出剩余字节或节点预算");
        return count;
    }

    private int ReadPackedInt()
    {
        int offset = position;
        int marker = unchecked((sbyte)ReadByte());
        if (marker == 0)
            return 0;
        if (marker > 4)
            return marker - 5;
        if (marker < -4)
            return marker + 5;

        long value = marker > 0 ? 0 : -1;
        int length = Math.Abs(marker);
        for (int index = 0; index < length; index++)
        {
            int shift = 8 * index;
            value = (value & ~(0xFFL << shift)) | ((long)ReadByte() << shift);
        }
        if (value is < int.MinValue or > int.MaxValue)
            throw Invalid(offset, "压缩整数超出 32 位范围");
        return (int)value;
    }

    private byte ReadByte()
    {
        if (position >= bytes.Length)
            throw Invalid(position, "数据截断");
        return bytes[position++];
    }

    private ReadOnlySpan<byte> ReadPayload(int length)
    {
        if (length < 0 || length > bytes.Length - position)
            throw Invalid(position, "载荷长度无效或数据截断");
        var payload = bytes.AsSpan(position, length);
        position += length;
        return payload;
    }

    private static bool IsRpgClass(string name)
    {
        if (!name.StartsWith("RPG::", StringComparison.Ordinal))
            return false;
        var path = name.AsSpan(5);
        int separator;
        while ((separator = path.IndexOf("::", StringComparison.Ordinal)) >= 0)
        {
            if (!IsIdentifier(path[..separator], constant: true))
                return false;
            path = path[(separator + 2)..];
        }
        return IsIdentifier(path, constant: true);
    }

    private static bool IsIdentifier(ReadOnlySpan<char> name, bool constant)
    {
        if (name.IsEmpty || !(constant ? char.IsAsciiLetterUpper(name[0]) : char.IsAsciiLetter(name[0]) || name[0] == '_'))
            return false;
        foreach (char character in name[1..])
            if (character != '_' && !char.IsAsciiLetterOrDigit(character))
                return false;
        return true;
    }

    private static InvalidDataException Invalid(int offset, string detail) =>
        new($"Ruby Marshal 4.8 在字节 0x{offset:X} 处读取失败（{detail}）。");
}

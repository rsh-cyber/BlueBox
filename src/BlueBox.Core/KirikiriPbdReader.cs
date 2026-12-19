using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static class KirikiriPbdReader
{
    // Include space for IV and framing overhead on top of the decoded byte limit.
    internal const int MaxInputBytes = 17 * 1024 * 1024;
    internal const int MaxDecodedBytes = 16 * 1024 * 1024;
    private const int HeaderSize = 16;
    private const int MaxDepth = 64;
    private static readonly Encoding Utf16 = new UnicodeEncoding(false, false, true);

    internal static bool HasHeader(ReadOnlySpan<byte> header) =>
        header.StartsWith("TJS/4s0\0"u8) || header.StartsWith("TJS/ns0\0"u8);

    internal static object? Read(Stream input, CancellationToken token)
    {
        if (input.Length is < HeaderSize or > MaxInputBytes) throw Invalid("文件长度不在支持范围内。");
        input.Position = 0;
        byte[] bytes = new byte[(int)input.Length];
        for (int i = 0; i < bytes.Length; i += 65536)
        {
            token.ThrowIfCancellationRequested();
            input.ReadExactly(bytes.AsSpan(i, Math.Min(65536, bytes.Length - i)));
        }
        return Read(bytes, token);
    }

    internal static object? Read(ReadOnlySpan<byte> bytes, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Length is < HeaderSize or > MaxInputBytes)
            throw Invalid("文件长度不在支持范围内。");
        bool packinOne = bytes.StartsWith("TJS/4s0\0"u8);
        if (!packinOne && !bytes.StartsWith("TJS/ns0\0"u8))
            throw Invalid("格式标记不正确。");

        uint seed = BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..]);
        ushort mode = BinaryPrimitives.ReadUInt16LittleEndian(bytes[12..]);
        int ivLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes[14..]);
        ReadOnlySpan<byte> body = bytes[HeaderSize..];
        if (packinOne)
        {
            if (ivLength > body.Length) throw Invalid("PackinOne IV 被截断。");
            body = KirikiriPbdPackinOne.Decode(body[ivLength..], seed, body[..ivLength], mode, token);
        }
        else if (mode != 0 || ivLength != 0 || body.Length > MaxDecodedBytes)
        {
            throw Invalid("NS0 文件的加密标志、IV 或内容长度无效。");
        }

        const int trailerSize = sizeof(uint);
        if (body.Length < 2 + trailerSize) throw Invalid("Variant 或尾部校验被截断。");
        // PackinOne folds the high seed byte into the low byte and checks a 24-bit state.
        uint state = packinOne ? (seed ^ (seed >> 24)) & 0xFFFFFFu : seed;
        var reader = new VariantReader(body[..^trailerSize], state, token);
        object? value = reader.ReadValue(0);
        if (reader.HasRemaining) throw Invalid("Variant 结束后有多余数据。");
        if (BinaryPrimitives.ReadUInt32LittleEndian(body[^trailerSize..]) != reader.FinalCheck())
            throw Invalid("尾部校验不符。");
        return value;
    }

    private ref struct VariantReader(ReadOnlySpan<byte> bytes, uint state, CancellationToken token)
    {
        private ReadOnlySpan<byte> _remaining = bytes;
        private uint _state = state;

        internal bool HasRemaining => !_remaining.IsEmpty;

        internal object? ReadValue(int depth)
        {
            token.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> tag = Take(2);
            if (tag[0] != 0) _state = Advance(_state);
            if (tag[1] != ((_state >> 16) & 0xFFu)) throw Invalid("Variant 类型校验不符。");
            if (depth == MaxDepth && tag[0] is 0x81 or 0xC1)
                throw Invalid("Variant 容器嵌套超过上限。");

            return tag[0] switch
            {
                0x00 => null,
                0x02 => ReadString(),
                0x04 => BinaryPrimitives.ReadInt64LittleEndian(Take(8)),
                0x05 => BinaryPrimitives.ReadDoubleLittleEndian(Take(8)),
                0x81 => ReadList(depth),
                0xC1 => ReadDictionary(depth),
                _ => throw Invalid($"未知 Variant 类型 0x{tag[0]:X2}。"),
            };
        }

        internal uint FinalCheck()
        {
            // Three more steps, with the first and third bytes exchanged in the trailer.
            uint next = Advance(Advance(Advance(_state)));
            return (next & 0xFF00FF00u) | ((next & 0xFFu) << 16) | ((next >> 16) & 0xFFu);
        }

        private static uint Advance(uint state)
        {
            uint a = (state ^ (state << 1)) & 0xFFu;
            uint c = (state >> 16) & 0xFFu;
            uint next = a ^ (a >> 5) ^ c ^ (c >> 3);
            return (state & 0xFF000000u) | ((state >> 8) & 0xFFFFu) | (next << 16);
        }

        private ReadOnlySpan<byte> Take(int length)
        {
            if (length > _remaining.Length) throw Invalid("Variant 内容被截断。");
            ReadOnlySpan<byte> value = _remaining[..length];
            _remaining = _remaining[length..];
            return value;
        }

        private string ReadString()
        {
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
            if (length > _remaining.Length / 2) throw Invalid("UTF-16 字符串长度越界。");
            try { return Utf16.GetString(Take((int)length * 2)); }
            catch (DecoderFallbackException ex) { throw new InvalidDataException("PBD 含无效 UTF-16 字符串。", ex); }
        }

        private int ReadCount(int minimumItemBytes)
        {
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
            if (count > _remaining.Length / minimumItemBytes) throw Invalid("Variant 容器元素计数越界。");
            return (int)count;
        }

        private List<object?> ReadList(int depth)
        {
            int count = ReadCount(2);
            var value = new List<object?>(Math.Min(count, 256));
            for (int entry = 0; entry < count; entry++) value.Add(ReadValue(depth + 1));
            return value;
        }

        private Dictionary<string, object?> ReadDictionary(int depth)
        {
            int count = ReadCount(6);
            var value = new Dictionary<string, object?>(Math.Min(count, 256), StringComparer.Ordinal);
            for (int entry = 0; entry < count; entry++)
            {
                string key = ReadString();
                if (!value.TryAdd(key, ReadValue(depth + 1))) throw Invalid("Variant 字典包含重复的键。");
            }
            return value;
        }
    }

    private static InvalidDataException Invalid(string message) => new("PBD " + message);
}

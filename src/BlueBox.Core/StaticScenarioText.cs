using System.Buffers;
using System.Text;

namespace BlueBox.Core;

internal sealed class StaticScenarioText
{
    private const int MaxBytes = 8 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly UnicodeEncoding Utf16Le = new(false, false, true);
    private readonly int start;
    private readonly int width;
    private readonly int[]? byteOffsets;
    internal string Text { get; }

    private StaticScenarioText(string text, int start, int width, int[]? byteOffsets)
    {
        Text = text;
        this.start = start;
        this.width = width;
        this.byteOffsets = byteOffsets;
    }

    internal int ByteOffset(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(index, Text.Length);
        return byteOffsets == null ? start + index * width : byteOffsets[index];
    }

    internal static StaticScenarioText Decode(byte[] data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (data.Length is <= 0 or > MaxBytes)
            throw new InvalidDataException("静态明文长度超出核验范围。");
        var bytes = data.AsSpan();
        int start = bytes.StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
        bool wide = bytes.StartsWith(new byte[] { 0xff, 0xfe });
        Encoding encoding = Utf8;
        if (wide || LooksWideAscii(bytes))
        {
            encoding = Utf16Le;
            start = wide ? 2 : 0;
        }
        if (bytes.StartsWith(new byte[] { 0xfe, 0xff }) ||
            bytes.StartsWith(new byte[] { 0xff, 0xfe, 0, 0 }) ||
            bytes.StartsWith(new byte[] { 0, 0, 0xfe, 0xff }))
            throw new InvalidDataException("静态明文的字节序或编码未接入。");

        string text;
        try
        {
            try { text = encoding.GetString(bytes[start..]); }
            catch (DecoderFallbackException) when (start == 0 && encoding == Utf8)
            {
                encoding = DataJson.Japanese;
                text = encoding.GetString(bytes);
            }
        }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException("静态明文未通过严格编码校验。", error);
        }
        if (text.Length == 0) throw new InvalidDataException("静态明文为空。");
        for (int index = 0; index < text.Length; index++)
        {
            if ((index & 0xffff) == 0) token.ThrowIfCancellationRequested();
            char value = text[index];
            if (char.IsControl(value) && value is not ('\t' or '\r' or '\n'))
                throw new InvalidDataException("静态明文包含二进制控制字符。");
        }

        if (encoding == Utf16Le) return new(text, start, 2, null);
        if (text.Length == bytes.Length - start) return new(text, start, 1, null);

        var offsets = new int[text.Length + 1];
        int current = 0;
        for (int at = start; at < bytes.Length;)
        {
            if ((current & 0xffff) == 0) token.ThrowIfCancellationRequested();
            int count = 1, chars = 1;
            if (encoding == Utf8)
            {
                if (Rune.DecodeFromUtf8(bytes[at..], out var rune, out count) != OperationStatus.Done)
                    throw new InvalidDataException("UTF-8 原始字节位置无法核验。");
                chars = rune.Utf16SequenceLength;
            }
            else if (bytes[at] is >= 0x81 and <= 0x9f or >= 0xe0 and <= 0xfc)
                count = 2;
            if (chars > text.Length - current || count > bytes.Length - at)
                throw new InvalidDataException("静态明文字符与实际字节边界不一致。");
            for (int index = 0; index < chars; index++) offsets[current++] = at;
            at += count;
        }
        if (current != text.Length) throw new InvalidDataException("静态明文的字节位置不完整。");
        offsets[current] = data.Length;
        return new(text, start, 1, offsets);
    }

    private static bool LooksWideAscii(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 8 || (bytes.Length & 1) != 0) return false;
        for (int index = 0; index < 8; index += 2)
            if (bytes[index + 1] != 0 || bytes[index] is not (>= 0x20 and <= 0x7e or 9 or 10 or 13))
                return false;
        return true;
    }
}

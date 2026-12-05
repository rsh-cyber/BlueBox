using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace BlueBox.Core;

internal static class KirikiriTextStream
{
    private const int HeaderLength = 5;
    private const int CompressedHeaderLength = HeaderLength + 2 * sizeof(long);
    private static readonly Encoding Utf16 = new UnicodeEncoding(false, false, true);

    internal static bool IsEncoded(ReadOnlySpan<byte> bytes) => bytes is [0xfe, 0xfe, ..];

    internal static string Decode(byte[] bytes, int maxBytes, out int mode)
    {
        if (bytes.Length < HeaderLength || bytes.Length > maxBytes || !IsEncoded(bytes) ||
            bytes[3] != 0xff || bytes[4] != 0xfe)
            throw new InvalidDataException("TextStream 标记或输入长度无效。");

        mode = bytes[2];
        if (mode == 2) return DecodeCompressed(bytes, maxBytes);
        if (mode > 1 || ((bytes.Length - HeaderLength) & 1) != 0)
            throw new InvalidDataException("TextStream 模式或长度不受支持。");

        byte[] plain = bytes[HeaderLength..];
        for (int i = 0; i < plain.Length; i += sizeof(ushort))
        {
            int unit = BinaryPrimitives.ReadUInt16LittleEndian(plain.AsSpan(i));
            if (mode == 1) unit = ((unit & 0x5555) << 1) | ((unit & 0xaaaa) >> 1);
            else if (unit >= 32) unit ^= ((unit & 0xfe) << 8) | 1;
            BinaryPrimitives.WriteUInt16LittleEndian(plain.AsSpan(i), (ushort)unit);
        }
        return Utf16.GetString(plain);
    }

    private static string DecodeCompressed(byte[] bytes, int maxBytes)
    {
        if (bytes.Length < CompressedHeaderLength ||
            BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(HeaderLength)) != bytes.Length - CompressedHeaderLength)
            throw new InvalidDataException("TextStream 压缩段越界。");

        long unpacked = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(HeaderLength + sizeof(long)));
        if (unpacked < 0 || unpacked > maxBytes || (unpacked & 1) != 0)
            throw new InvalidDataException("TextStream 解压长度无效。");

        var plain = new byte[(int)unpacked];
        using var compressed = new MemoryStream(bytes, CompressedHeaderLength, bytes.Length - CompressedHeaderLength, false);
        using var zip = new ZLibStream(compressed, CompressionMode.Decompress);
        try { zip.ReadExactly(plain); }
        catch (EndOfStreamException ex) { throw new InvalidDataException("TextStream 展开不足。", ex); }
        if (zip.ReadByte() != -1) throw new InvalidDataException("TextStream 展开超长。");
        return Utf16.GetString(plain);
    }
}

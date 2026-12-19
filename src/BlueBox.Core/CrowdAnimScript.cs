// Format reference: GARbro2 v2.0.0, GameRes.Formats.Crowd.AnimScriptFormat (MIT).
using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static class CrowdAnimScript
{
    private const int HeaderSize = 20;
    private const int ProgramHeaderSize = 8;
    private const int MaxBytes = 32 * 1024 * 1024;

    internal static bool HasHeader(ReadOnlySpan<byte> header, long length)
    {
        if (header.Length < HeaderSize + ProgramHeaderSize || length is <= HeaderSize + ProgramHeaderSize or > MaxBytes ||
            BinaryPrimitives.ReadUInt32BigEndian(header) != 1)
            return false;
        uint textStart = BinaryPrimitives.ReadUInt32LittleEndian(header[24..]) ^
            BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        return textStart >= ProgramHeaderSize && textStart < length - HeaderSize;
    }

    internal static string Decode(byte[] source, CancellationToken token)
    {
        if (!HasHeader(source, source.Length)) throw new InvalidDataException("ANIM 脚本的头部或文本偏移超出边界。");
        Span<byte> key = stackalloc byte[16];
        source.AsSpan(4, key.Length).CopyTo(key);
        byte[] script = source.AsSpan(HeaderSize).ToArray();
        LegacyPictures.DecryptCrowdData(key, script, token);
        int start = BinaryPrimitives.ReadInt32LittleEndian(script.AsSpan(4));
        try
        {
            string text = DataJson.Japanese.GetString(script.AsSpan(start));
            if (string.IsNullOrWhiteSpace(text) || text.Any(ch => char.IsControl(ch) && ch is not ('\r' or '\n' or '\t' or '\f')))
                throw new InvalidDataException("ANIM 脚本的文本区缺少可读文本或含有无效控制字符。");
            return text;
        }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException("ANIM 脚本的 CP932 文本编码无效。", error);
        }
    }
}

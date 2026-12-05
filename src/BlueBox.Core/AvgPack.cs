using System.Buffers.Binary;

namespace BlueBox.Core;

internal static class AvgPack
{
    private const int HeaderSize = 16;
    private const int MaximumOutputBytes = 32 * 1024 * 1024;
    private const int MaximumMatchLength = 17;
    internal const int MaximumPackedBytes = HeaderSize + MaximumOutputBytes + MaximumOutputBytes / 8;
    internal const int ScenarioPrefixSize = HeaderSize + 6;
    internal const string RetainedPackState = "PACK 原件已保留";
    internal const string UncompressedPaclLayout = "PACL/raw";

    internal static bool HasScenarioPrefix(ReadOnlySpan<byte> data) =>
        data.Length >= ScenarioPrefixSize && data.StartsWith("PACK"u8) && (data[HeaderSize] & 0xF8) == 0xF8 &&
        data[(HeaderSize + 1)..].StartsWith("TPC32"u8);

    internal static byte[] Expand(ReadOnlySpan<byte> data, CancellationToken token = default,
        uint? directoryUnpackedSize = null, long? directoryPackedSize = null, long? bytesToNextEntry = null)
    {
        if (data.Length < HeaderSize || !data.StartsWith("PACK"u8))
            throw new InvalidDataException("PACK 表头缺失或截断。");
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
        uint stored = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        if (length > MaximumOutputBytes || data.Length > MaximumPackedBytes)
            throw new InvalidDataException("PACK 存储或展开长度超限。");
        if (length < AvgScenario.HeaderSize)
            throw new InvalidDataException("PACK 展开长度不足以容纳 TPC32 表头。");
        if (directoryUnpackedSize is uint unpackedSize && length != unpackedSize ||
            directoryPackedSize is long packedSize && stored != packedSize)
            throw new InvalidDataException("PACK 声明尺寸与 PACL 目录不一致。");
        if ((long)stored - data.Length is < 0 or > 2)
            throw new InvalidDataException("PACK 存储尺寸与条目不一致。");
        int inputEnd = (int)Math.Min(data.Length, bytesToNextEntry ?? data.Length);
        if (inputEnd < HeaderSize)
            throw new InvalidDataException("PACK 表头跨过 PACL 下一条目的起点。");
        if ((long)(inputEnd - HeaderSize) * MaximumMatchLength < 2L * length)
            throw new InvalidDataException("PACK 压缩流截断，无法产生声明的展开长度。");

        token.ThrowIfCancellationRequested();
        var output = new byte[length];
        int input = HeaderSize, written = 0;
        bool allLiteralGroups = true;
        while (written < output.Length)
        {
            token.ThrowIfCancellationRequested();
            if (input == inputEnd)
                throw new InvalidDataException("PACK 标志截断。");
            byte flags = data[input++];
            allLiteralGroups &= flags == 0xFF;
            for (int mask = 0x80; mask != 0 && written < output.Length; mask >>= 1)
            {
                if ((flags & mask) != 0)
                {
                    if (input == inputEnd)
                        throw new InvalidDataException("PACK 字面量截断。");
                    output[written++] = data[input++];
                    continue;
                }

                if (inputEnd - input < 2)
                    throw new InvalidDataException("PACK 回溯项截断。");
                // AVG32 PACL uses a distance and length biased by 1 and 2 respectively.
                int match = BinaryPrimitives.ReadUInt16LittleEndian(data[input..]);
                input += 2;
                int distance = (match >> 4) + 1;
                int count = (match & 0x0F) + 2;
                if (distance > written || count > output.Length - written)
                    throw new InvalidDataException("PACK 回溯超出已展开历史或声明的输出长度。");
                for (int i = 0; i < count; i++, written++)
                    output[written] = output[written - distance];
            }
        }

        if (input != stored)
        {
            // Older literal packs round the final flag group up to eight bytes. Its unused
            // bytes cover the next PACK header, or are absent at the end of the archive.
            int padding = (8 - (output.Length & 7)) & 7;
            int remaining = data.Length - input;
            bool missingAtEnd = remaining == 0 && bytesToNextEntry == null;
            bool nextHeader = remaining == padding && (directoryPackedSize == null || bytesToNextEntry == input) &&
                "PACK\0\0\0"u8[..remaining].SequenceEqual(data[input..]);
            if (!allLiteralGroups || stored - input != padding || !(missingAtEnd || nextHeader))
                throw new InvalidDataException("PACK 尾部数据或存储尺寸不一致。");
        }

        AvgScenario.ReadBookmarkCount(output);
        return output;
    }
}

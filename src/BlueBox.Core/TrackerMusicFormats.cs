namespace BlueBox.Core;

internal static partial class MusicSequenceFormats
{
    private static int ModChannels(ReadOnlySpan<byte> marker)
    {
        if (marker.Length != 4) return 0;
        if (marker.SequenceEqual("M.K."u8) || marker.SequenceEqual("M!K!"u8) || marker.SequenceEqual("M&K!"u8) ||
            marker.SequenceEqual("N.T."u8) || marker.SequenceEqual("FLT4"u8)) return 4;
        if (marker.SequenceEqual("FLT8"u8)) return -1; // Startrekker stores split four-channel patterns.
        if (marker[0] is >= (byte)'1' and <= (byte)'9' && marker[1..].SequenceEqual("CHN"u8)) return marker[0] - '0';
        if (marker[0] is >= (byte)'1' and <= (byte)'3' && marker[1] is >= (byte)'0' and <= (byte)'9' &&
            marker[2..].SequenceEqual("CH"u8))
        {
            int count = (marker[0] - '0') * 10 + marker[1] - '0';
            return count <= 32 ? count : 0;
        }
        return 0;
    }

    private static MusicInfo Mod(Stream input, CancellationToken token)
    {
        Span<byte> header = stackalloc byte[1084];
        ReadAt(input, 0, header, "MOD 文件头");
        int channels = ModChannels(header[1080..]);
        if (channels == -1) throw new NotSupportedException("MOD FLT8 分离模式尚未验证。");
        int orders = header[950], patterns = 0, samples = 0;
        Require(channels > 0 && orders is >= 1 and <= 128, "MOD 声道或顺序表");
        foreach (byte pattern in header.Slice(952, orders))
        {
            Require(pattern <= 127, "MOD 模式编号");
            patterns = Math.Max(patterns, pattern + 1);
        }
        long sampleBytes = 0;
        for (int i = 0; i < 31; i++)
        {
            token.ThrowIfCancellationRequested();
            var sample = header.Slice(20 + i * 30, 30);
            int size = 2 * Big16(sample[22..]);
            int start = 2 * Big16(sample[26..]), loop = 2 * Big16(sample[28..]);
            Require(sample[24] <= 15 && sample[25] <= 64 && (loop <= 2 || (long)start + loop <= size),
                $"MOD 样本 #{i + 1}");
            sampleBytes += size;
            if (size > 0) samples++;
        }
        Region(input, 1084, 1084L + patterns * 64L * channels * 4, sampleBytes, "MOD 模式或样本");
        return new("MOD", Title(header[..20]), channels, Orders: orders, Patterns: patterns, Samples: samples);
    }

    private static MusicInfo S3m(Stream input, CancellationToken token)
    {
        Span<byte> header = stackalloc byte[96];
        ReadAt(input, 0, header, "S3M 文件头");
        Require(header[28] == 0x1a && header[29] == 16 && header[44..48].SequenceEqual("SCRM"u8), "S3M 文件头");
        int orders = U16(header[32..]), instruments = U16(header[34..]), patterns = U16(header[36..]);
        Require(orders is >= 1 and <= 256 && instruments <= 255 && patterns <= 255 && U16(header[42..]) is 1 or 2,
            "S3M 表计数");
        int channels = 0;
        foreach (byte entry in header[64..]) if (entry < 32) channels++;
        Require(channels > 0, "S3M 声道表");
        int tableEnd = 96 + orders + (instruments + patterns) * 2 + (header[53] == 252 ? 32 : 0);
        var table = new byte[tableEnd - 96];
        ReadAt(input, 96, table, "S3M 顺序或指针表");
        CheckOrders(table.AsSpan(0, orders), patterns, "S3M");
        Span<byte> record = stackalloc byte[80];
        int samples = 0;
        for (int i = 0; i < instruments; i++)
        {
            token.ThrowIfCancellationRequested();
            long at = U16(table.AsSpan(orders + i * 2)) * 16L;
            if (at == 0) continue;
            Region(input, tableEnd, at, 80, $"S3M 乐器 #{i + 1}");
            ReadAt(input, at, record, "S3M 乐器");
            int kind = record[0];
            if (kind == 0) continue;
            Require(kind <= 7 && record[76..].SequenceEqual(kind == 1 ? "SCRS"u8 : "SCRI"u8), "S3M 乐器签名");
            if (kind != 1) continue;
            long start = (record[13] << 16 | U16(record[14..])) * 16L;
            uint frames = U32(record[16..]);
            if (frames == 0) continue;
            int multiplier = SampleWidth(record[31], stereo: 2, sixteenBit: 4);
            long length = record[30] switch
            {
                0 => (long)frames * multiplier,
                4 when multiplier == 1 => 16 + ((long)frames + 1) / 2,
                _ => throw new NotSupportedException("S3M 样本压缩布局尚未验证。")
            };
            Region(input, tableEnd, start, length, $"S3M 样本 #{i + 1}");
            samples++;
        }
        for (int i = 0; i < patterns; i++)
        {
            token.ThrowIfCancellationRequested();
            long at = U16(table.AsSpan(orders + (instruments + i) * 2)) * 16L;
            if (at == 0) continue;
            Region(input, tableEnd, at, 2, $"S3M 模式 #{i}");
            ReadAt(input, at, record[..2], "S3M 模式长度");
            int length = U16(record);
            Require(length >= 2, "S3M 模式长度");
            Region(input, tableEnd, at, length, $"S3M 模式 #{i}");
            var pattern = new byte[length - 2];
            ReadAt(input, at + 2, pattern, "S3M 模式数据");
            CheckS3mPattern(pattern);
        }
        return new("S3M", Title(header[..28]), channels, Orders: orders, Patterns: patterns, Instruments: instruments, Samples: samples);
    }

    private static void CheckS3mPattern(ReadOnlySpan<byte> pattern)
    {
        int cursor = 0, rows = 0;
        while (cursor < pattern.Length && rows < 64)
        {
            int token = pattern[cursor++];
            if (token == 0) { rows++; continue; }
            int length = ((token & 0x20) != 0 ? 2 : 0) + ((token & 0x40) != 0 ? 1 : 0) + ((token & 0x80) != 0 ? 2 : 0);
            Require(length > 0 && length <= pattern.Length - cursor, "S3M 模式事件");
            cursor += length;
        }
        Require(rows == 64 && pattern[cursor..].IndexOfAnyExcept((byte)0) < 0, "S3M 64 行模式末尾");
    }

    private static MusicInfo Xm(Stream input, CancellationToken token)
    {
        Span<byte> header = stackalloc byte[80];
        ReadAt(input, 0, header, "XM 文件头");
        Require(header.StartsWith("Extended Module: "u8) && header[37] == 0x1a, "XM 文件头");
        int version = U16(header[58..]);
        if (version != 0x0104) throw new NotSupportedException($"XM 文件版本 0x{version:X4} 的布局尚未验证。");
        uint headerBytes = U32(header[60..]);
        int orders = U16(header[64..]), channels = U16(header[68..]), patterns = U16(header[70..]), instruments = U16(header[72..]);
        Require(orders is >= 1 and <= 256 && channels is >= 1 and <= 32 && patterns is >= 1 and <= 256 && instruments <= 256 &&
            headerBytes >= 20 + orders && headerBytes <= input.Length - 60, "XM 表计数");
        byte[] orderTable = new byte[orders];
        ReadAt(input, 80, orderTable, "XM 顺序表");
        Require(orderTable.All(entry => entry < patterns), "XM 顺序表");
        long position = 60 + headerBytes;
        Span<byte> row = stackalloc byte[40];
        for (int i = 0; i < patterns; i++)
        {
            token.ThrowIfCancellationRequested();
            ReadAt(input, position, row[..9], $"XM 模式 #{i}");
            uint size = U32(row);
            int rows = U16(row[5..]), length = U16(row[7..]);
            Require(size >= 9 && row[4] == 0 && rows is >= 1 and <= 256, $"XM 模式 #{i} 描述");
            Region(input, position, position + size, length, $"XM 模式 #{i} 数据");
            if (length != 0)
            {
                var pattern = new byte[length];
                ReadAt(input, position + size, pattern, "XM 模式");
                CheckXmPattern(pattern, rows * channels, token);
            }
            position += size + length;
        }
        int samples = 0;
        for (int i = 0; i < instruments; i++)
        {
            token.ThrowIfCancellationRequested();
            ReadAt(input, position, row[..29], $"XM 乐器 #{i + 1}");
            uint size = U32(row);
            int count = U16(row[27..]);
            Require(size >= 29 && count <= 64, "XM 乐器/样本头大小");
            Region(input, position, position, size, "XM 乐器头");
            long sampleHeaders = position + size;
            if (count == 0) { position = sampleHeaders; continue; }
            Require(size >= 33, "XM 样本头大小字段");
            ReadAt(input, position + 29, row[..4], "XM 样本头大小");
            uint width = U32(row);
            Require(width >= 40, "XM 样本头");
            position = sampleHeaders + (long)count * width;
            Region(input, sampleHeaders, position, 0, "XM 样本目录");
            for (int j = 0; j < count; j++)
            {
                ReadAt(input, sampleHeaders + j * (long)width, row, "XM 样本");
                uint length = U32(row), loopStart = U32(row[4..]), loopBytes = U32(row[8..]);
                Require(row[12] <= 64 && ((row[14] & 3) == 0 || (long)loopStart + loopBytes <= length), "XM 样本循环字段");
                Region(input, sampleHeaders, position, length, "XM 样本数据");
                position += length;
                samples++;
            }
        }
        return new("XM", Title(header.Slice(17, 20)), channels, Orders: orders, Patterns: patterns, Instruments: instruments, Samples: samples);
    }

    private static void CheckXmPattern(byte[] bytes, int cells, CancellationToken token)
    {
        int cursor = 0;
        for (int i = 0; i < cells; i++)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            Require(cursor < bytes.Length, "XM 模式事件");
            int tag = bytes[cursor++];
            int length = tag < 128 ? 4 : System.Numerics.BitOperations.PopCount((uint)(tag & 31));
            Require((tag < 128 || (tag & 0x60) == 0) && length <= bytes.Length - cursor, "XM 模式事件");
            cursor += length;
        }
        Require(cursor == bytes.Length, "XM 模式末尾");
    }

    private static MusicInfo It(Stream input, CancellationToken token)
    {
        Span<byte> header = stackalloc byte[192];
        ReadAt(input, 0, header, "IT 文件头");
        Require(header.StartsWith("IMPM"u8), "IT 文件头");
        int orders = U16(header[32..]), instruments = U16(header[34..]), samples = U16(header[36..]), patterns = U16(header[38..]);
        Require(orders is >= 1 and <= 256 && instruments <= 256 && samples <= 256 && patterns <= 256, "IT 表计数");
        int tableEnd = 192 + orders + (instruments + samples + patterns) * 4;
        var table = new byte[tableEnd - 192];
        ReadAt(input, 192, table, "IT 顺序或指针表");
        CheckOrders(table.AsSpan(0, orders), patterns, "IT");
        int channels = 0;
        foreach (byte pan in header[64..128]) if (pan <= 64 || pan == 100) channels++;
        Span<byte> row = stackalloc byte[80];
        for (int index = 0; index < instruments + samples + patterns; index++)
        {
            token.ThrowIfCancellationRequested();
            long at = U32(table.AsSpan(orders + index * 4));
            if (at == 0) continue;
            if (index < instruments)
            {
                Region(input, tableEnd, at, 550, "IT 乐器头");
                ReadAt(input, at, row[..4], "IT 乐器签名");
                Require(row[..4].SequenceEqual("IMPI"u8), "IT 乐器签名");
            }
            else if (index < instruments + samples)
            {
                Region(input, tableEnd, at, 80, "IT 样本头");
                ReadAt(input, at, row, "IT 样本");
                Require(row.StartsWith("IMPS"u8), "IT 样本签名");
                uint frames = U32(row[48..]);
                int flags = row[18];
                if (frames == 0 || (flags & 1) == 0) continue;
                long start = U32(row[72..]);
                int width = SampleWidth(flags, stereo: 4, sixteenBit: 2);
                if ((flags & 8) == 0) Region(input, tableEnd, start, frames * (long)width, "IT 样本数据");
                else CheckItPackedSample(input, tableEnd, start, frames, flags, token);
            }
            else
            {
                Region(input, tableEnd, at, 8, "IT 模式头");
                ReadAt(input, at, row[..8], "IT 模式");
                Require(U16(row[2..]) is >= 1 and <= 1024, "IT 模式行数");
                Region(input, tableEnd, at + 8, U16(row), "IT 模式数据");
            }
        }
        return new("IT", Title(header.Slice(4, 26)), channels, Orders: orders, Patterns: patterns, Instruments: instruments, Samples: samples);
    }

    private static void CheckItPackedSample(Stream input, long tableEnd, long offset, uint frames, int flags, CancellationToken token)
    {
        int blockFrames = (flags & 2) == 0 ? 0x8000 : 0x4000;
        long blocks = ((long)frames + blockFrames - 1) / blockFrames * ((flags & 4) == 0 ? 1 : 2);
        Require(blocks <= 16384, "IT 样本压缩块数量");
        Span<byte> field = stackalloc byte[2];
        for (int block = 0; block < blocks; block++)
        {
            token.ThrowIfCancellationRequested();
            Region(input, tableEnd, offset, 2, "IT 样本压缩头");
            ReadAt(input, offset, field, "IT 样本压缩块");
            int bytes = U16(field);
            Require(bytes > 0, "IT 样本压缩块大小");
            Region(input, tableEnd, offset + 2, bytes, "IT 样本压缩块数据");
            offset += 2 + bytes;
        }
    }

    private static void CheckOrders(ReadOnlySpan<byte> table, int patterns, string tag)
    {
        foreach (byte pattern in table)
        {
            if (pattern == 255) break;
            Require(pattern == 254 || pattern < patterns, $"{tag} 顺序表模式编号");
        }
    }

    private static int SampleWidth(int flags, int stereo, int sixteenBit) =>
        ((flags & stereo) == 0 ? 1 : 2) * ((flags & sixteenBit) == 0 ? 1 : 2);

    private static void Region(Stream input, long minimum, long offset, long length, string area) =>
        Require(offset >= minimum && offset <= input.Length && length >= 0 && length <= input.Length - offset, area);
}

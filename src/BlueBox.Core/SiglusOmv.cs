using System.Buffers.Binary;

namespace BlueBox.Core;

public sealed record SiglusOmvInfo(
    int Mode, int Width, int Height, int PictureWidth, int PictureHeight, string PixelFormat,
    uint FrameRateNumerator, uint FrameRateDenominator, uint FramePeriodMicroseconds,
    int PageCount, int FrameCount, long PayloadOffset, long PayloadLength)
{
    public string PreviewIssue => Mode == 1 ? SiglusOmv.AlphaPreviewIssue : "";
}

public static class SiglusOmv
{
    internal const string AlphaPreviewIssue =
        "Siglus OMV 模式 1 将 B、G、R 和分段透明度存于 Theora 4:4:4 平面。生成可正确显示的预览需要重建颜色和透明度。";
    // OMV 1.1 index layout: SiglusSceneScriptUtility src/siglus_ssu/video.py.
    // Pixel layout: its video manual and omvdecoder src/main.rs. Ogg and Theora framing: Xiph.
    private const int HeaderSize = 0xa8;
    private const int PageRecordSize = 28;
    private const int FrameRecordSize = 32;
    private const int OggHeaderSize = 27;
    private const int MaxPageSize = OggHeaderSize + 255 + 255 * 255;
    private static readonly uint[] OggCrc = BuildCrcTable();

    private readonly record struct Header(int Mode, int Width, int Height, uint Period, uint Serial,
        int FollowingHeaderPage, int PageCount, int FrameCount, long PayloadOffset, long PayloadLength);
    private readonly record struct PageRecord(uint Offset, int Size, byte Flags, int Frames, int FirstFrame);
    private readonly record struct OggPage(int Size, int Laces, uint Serial, uint Sequence, byte Flags, long Granule);

    private sealed class LogicalStream
    {
        public uint NextSequence;
        public long Granule = -1;
        public bool Continued;
        public bool Ended;
    }

    public static bool LooksLike(string path)
    {
        try
        {
            _ = Inspect(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static SiglusOmvInfo Inspect(string path)
    {
        using var source = File.OpenRead(path);
        var header = ReadHeader(source);
        return ReadIdentification(source, header, new byte[MaxPageSize]);
    }

    public static SiglusOmvInfo Analyze(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var source = File.OpenRead(path);
        return Verify(source, null, token);
    }

    public static SiglusOmvInfo ExportOgg(string sourcePath, string destination, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        destination = Path.GetFullPath(destination);
        if (string.Equals(Path.GetFullPath(sourcePath), destination, StringComparison.OrdinalIgnoreCase))
            throw new IOException("请选择与 OMV 原件不同的 Ogg 导出位置。");

        using var source = File.OpenRead(sourcePath);
        string directory = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".part");
        try
        {
            SiglusOmvInfo result;
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                result = Verify(source, output, token);
            token.ThrowIfCancellationRequested();
            try { File.Move(temporary, destination); }
            catch (IOException) when (File.Exists(destination))
            {
                if (!SameFileContents(temporary, destination, token))
                    throw new IOException("Ogg 目标位置已有不同文件，已保留。");
            }
            return result;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static Header ReadHeader(Stream source)
    {
        Span<byte> data = stackalloc byte[HeaderSize];
        Read(source, data, "Siglus OMV 文件头不完整。");
        if (UInt32(data) != HeaderSize || UInt32(data[4..]) != 0x0101)
            throw new InvalidDataException("Siglus OMV 文件头长度或版本无效，支持版本 1.1。");

        uint mode = UInt32(data[0x28..]), width = UInt32(data[0x2c..]), height = UInt32(data[0x30..]);
        uint period = UInt32(data[0x3c..]), first = UInt32(data[0x44..]), following = UInt32(data[0x48..]);
        uint pages = UInt32(data[0x4c..]), frames = UInt32(data[0x50..]);
        if (mode > 2 || !ValidDimensions(width, height) || period == 0)
            throw new InvalidDataException("Siglus OMV 像素布局、显示尺寸或帧周期无效。");
        if (pages is < 3 or > 1_000_000 || frames is < 1 or > 10_000_000 || first != 0 || following == 0 || following >= pages)
            throw new InvalidDataException("Siglus OMV 页或帧索引计数无效。");

        long offset = HeaderSize + pages * (long)PageRecordSize + frames * (long)FrameRecordSize;
        long length = source.Length - offset;
        if (length is < OggHeaderSize or > uint.MaxValue)
            throw new InvalidDataException("Siglus OMV 索引推导的 Ogg 范围越界。");
        return new((int)mode, (int)width, (int)height, period, UInt32(data[0x40..]), (int)following,
            (int)pages, (int)frames, offset, length);
    }

    private static SiglusOmvInfo ReadIdentification(Stream source, Header header, byte[] buffer)
    {
        source.Position = HeaderSize;
        Span<byte> index = stackalloc byte[PageRecordSize];
        Read(source, index, "Siglus OMV 首个 Ogg 页索引不完整。");
        uint pageSize = UInt32(index[8..]), pageOffset = UInt32(index[12..]);
        if (UInt32(index) != 0 || index[4] != 0 || index[5] != 1 || pageSize != 70 ||
            pageSize + (long)pageOffset > header.PayloadLength)
            throw new InvalidDataException("Siglus OMV 首个 Theora 页索引无效。");

        source.Position = header.PayloadOffset + pageOffset;
        OggPage page = ReadPage(source, buffer);
        if (page.Serial != header.Serial || page.Sequence != 0 || page.Flags != 2 || page.Granule != 0 ||
            page.Size != pageSize || page.Laces != 1 || buffer[OggHeaderSize] != 42)
            throw new InvalidDataException("Siglus OMV 首个 Theora 页与索引不符。");

        var packet = buffer.AsSpan(OggHeaderSize + 1, 42);
        if (packet[0] != 0x80 || !packet[1..7].SequenceEqual("theora"u8) || packet[7] != 3 || packet[8] != 2)
            throw new InvalidDataException("Siglus OMV 缺少受支持的 Theora 标识头。");

        int frameWidth = BinaryPrimitives.ReadUInt16BigEndian(packet[10..]) * 16;
        int frameHeight = BinaryPrimitives.ReadUInt16BigEndian(packet[12..]) * 16;
        int width = BigEndian24(packet[14..]), height = BigEndian24(packet[17..]);
        uint rate = BinaryPrimitives.ReadUInt32BigEndian(packet[22..]), denominator = BinaryPrimitives.ReadUInt32BigEndian(packet[26..]);
        int pixelFormat = (packet[41] >> 3) & 3;
        string format = pixelFormat switch { 0 => "yuv420p", 2 => "yuv422p", 3 => "yuv444p", _ => "" };
        int layoutHeight = header.Mode == 1 ? header.Height + (header.Height + 2) / 3 : header.Height;
        if (width != header.Width || height != layoutHeight || !ValidDimensions((uint)frameWidth, (uint)frameHeight) ||
            width + packet[20] > frameWidth || height + packet[21] > frameHeight ||
            rate == 0 || denominator == 0 || (packet[41] & 7) != 0 || format.Length == 0 ||
            (header.Mode is 0 or 1 && pixelFormat != 3))
            throw new InvalidDataException("Siglus OMV 显示尺寸、Theora 图片尺寸、帧率或像素格式不匹配。");

        return new(header.Mode, header.Width, header.Height, width, height, format, rate, denominator,
            header.Period, header.PageCount, header.FrameCount, header.PayloadOffset, header.PayloadLength);
    }

    private static SiglusOmvInfo Verify(Stream source, Stream? output, CancellationToken token)
    {
        var header = ReadHeader(source);
        byte[] buffer = new byte[MaxPageSize];
        var info = ReadIdentification(source, header, buffer);
        var pages = ReadPageIndex(source, header, token);
        VerifyPayload(source, output, header, pages, buffer, token);
        VerifyFrameIndex(source, header, pages, token);
        return info;
    }

    private static PageRecord[] ReadPageIndex(Stream source, Header header, CancellationToken token)
    {
        source.Position = HeaderSize;
        var pages = new PageRecord[header.PageCount];
        Span<byte> data = stackalloc byte[PageRecordSize];
        long previousEnd = 0;
        for (int i = 0; i < pages.Length; i++)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            Read(source, data, "Siglus OMV Ogg 页索引不完整。");
            uint size = UInt32(data[8..]), offset = UInt32(data[12..]);
            if (UInt32(data) != i || data[4] > 1 || data[5] > 1 || UInt32(data[16..]) > i ||
                size is < OggHeaderSize or > MaxPageSize || offset < previousEnd ||
                (previousEnd = offset + (long)size) > header.PayloadLength)
                throw new InvalidDataException("Siglus OMV Ogg 页索引越界或重叠。");
            byte flags = (byte)((data[4] << 2) | (1 - data[5]));
            pages[i] = new(offset, (int)size, flags, 0, 0);
        }
        return pages;
    }

    private static void VerifyPayload(Stream source, Stream? output, Header header, PageRecord[] pages, byte[] buffer,
        CancellationToken token)
    {
        source.Position = header.PayloadOffset;
        var streams = new Dictionary<uint, LogicalStream>();
        bool bosComplete = false;
        int pageIndex = 0, frameIndex = 0, packetIndex = 0, prefixLength = 0, packetStartPage = 0;
        long packetLength = 0;
        Span<byte> prefix = stackalloc byte[11];
        while (source.Position < source.Length)
        {
            token.ThrowIfCancellationRequested();
            long offset = source.Position - header.PayloadOffset;
            OggPage page = ReadPage(source, buffer);
            bool bos = (page.Flags & 2) != 0, continued = (page.Flags & 1) != 0, eos = (page.Flags & 4) != 0;
            if (!streams.TryGetValue(page.Serial, out var logical))
            {
                if (!bos || bosComplete || streams.Count >= 32)
                    throw new InvalidDataException("Siglus OMV Ogg 逻辑流的起始页异常。");
                streams.Add(page.Serial, logical = new());
            }
            else if (bos || logical.Ended)
                throw new InvalidDataException("Siglus OMV Ogg 逻辑流存在重复起始页或结束后仍有数据。");
            bosComplete |= !bos;
            if (page.Sequence != logical.NextSequence++ || continued != logical.Continued ||
                (page.Granule >= 0 && page.Granule < logical.Granule))
                throw new InvalidDataException("Siglus OMV Ogg 页序号、分包标记或 granule position 不连续。");
            if (page.Granule >= 0) logical.Granule = page.Granule;
            var laces = buffer.AsSpan(OggHeaderSize, page.Laces);
            if (!laces.IsEmpty) logical.Continued = laces[^1] == 255;
            if (eos && logical.Continued)
                throw new InvalidDataException("Siglus OMV Ogg 结束页留下未完成的分包。");
            logical.Ended = eos;

            if (page.Serial == header.Serial)
            {
                if (pageIndex >= pages.Length || pages[pageIndex].Offset != offset || pages[pageIndex].Size != page.Size ||
                    pages[pageIndex].Flags != (page.Flags & 5))
                    throw new InvalidDataException("Siglus OMV 页索引与实际 Ogg 页不符。");

                int firstFrame = frameIndex, firstPacket = packetIndex;
                var body = buffer.AsSpan(OggHeaderSize + page.Laces, page.Size - OggHeaderSize - page.Laces);
                foreach (int length in laces)
                {
                    if (packetLength == 0) packetStartPage = pageIndex;
                    packetLength += length;
                    int take = Math.Min(prefix.Length - prefixLength, length);
                    body[..take].CopyTo(prefix[prefixLength..]);
                    prefixLength += take;
                    body = body[length..];
                    if (length == 255) continue;
                    if (packetIndex < 3)
                    {
                        if (packetLength <= 7 || prefix[0] != 0x80 + packetIndex || !prefix[1..7].SequenceEqual("theora"u8) ||
                            (packetIndex == 1 && (packetStartPage != header.FollowingHeaderPage || packetLength < 15 ||
                                UInt32(prefix[7..]) > packetLength - 15)))
                            throw new InvalidDataException("Siglus OMV 的 Theora 头部包顺序无效。");
                    }
                    else
                    {
                        if ((prefixLength > 0 && (prefix[0] & 0x80) != 0) ||
                            (frameIndex == 0 && (prefixLength == 0 || (prefix[0] & 0x40) != 0)))
                            throw new InvalidDataException("Siglus OMV 的 Theora 帧包标记无效。");
                        frameIndex++;
                    }
                    packetIndex++;
                    prefixLength = 0;
                    packetLength = 0;
                }
                if ((firstPacket < 3 && (frameIndex != firstFrame || page.Granule > 0)) ||
                    (frameIndex != firstFrame && page.Granule < 0) || frameIndex > header.FrameCount)
                    throw new InvalidDataException("Siglus OMV 的 Theora 数据页与帧计数不符。");
                pages[pageIndex] = pages[pageIndex] with { Frames = frameIndex - firstFrame, FirstFrame = firstFrame };
                pageIndex++;
            }
            output?.Write(buffer, 0, page.Size);
        }
        if (pageIndex != pages.Length || frameIndex != header.FrameCount || streams.Values.Any(stream => !stream.Ended))
            throw new InvalidDataException("Siglus OMV 缺少完整的 Ogg 结束页、索引页或 Theora 视频帧。");
    }

    private static void VerifyFrameIndex(Stream source, Header header, PageRecord[] pages, CancellationToken token)
    {
        source.Position = HeaderSize + header.PageCount * (long)PageRecordSize;
        Span<byte> data = stackalloc byte[FrameRecordSize];
        uint lastEnd = 0;
        for (int i = 0; i < header.FrameCount; i++)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            Read(source, data, "Siglus OMV 帧索引不完整。");
            uint page = UInt32(data[4..]), ordinal = UInt32(data[8..]), start = UInt32(data[24..]), end = UInt32(data[28..]);
            if (UInt32(data) != i || page >= pages.Length || ordinal >= pages[page].Frames || i != pages[page].FirstFrame + ordinal ||
                UInt32(data[16..]) > i || UInt32(data[20..]) > page || start < lastEnd || end < start)
                throw new InvalidDataException("Siglus OMV 帧索引与页、帧或时间边界不符。");
            lastEnd = end;
        }
    }

    private static OggPage ReadPage(Stream source, byte[] buffer)
    {
        Span<byte> page = buffer;
        Read(source, page[..OggHeaderSize], "Siglus OMV Ogg 页头不完整。");
        long granule = BinaryPrimitives.ReadInt64LittleEndian(page[6..]);
        if (!page.StartsWith("OggS"u8) || page[4] != 0 || (page[5] & ~7) != 0 || granule < -1)
            throw new InvalidDataException("Siglus OMV Ogg 页签名、版本或标志无效。");
        int laces = page[26], bodyStart = OggHeaderSize + laces, size = bodyStart;
        Read(source, page[OggHeaderSize..bodyStart], "Siglus OMV Ogg 分段表不完整。");
        foreach (byte length in page[OggHeaderSize..bodyStart]) size += length;
        Read(source, page[bodyStart..size], "Siglus OMV Ogg 页载荷不完整。");

        uint expected = UInt32(page[22..]);
        page[22..26].Clear();
        uint crc = 0;
        foreach (byte value in page[..size]) crc = (crc << 8) ^ OggCrc[(crc >> 24) ^ value];
        if (crc != expected) throw new InvalidDataException("Siglus OMV Ogg 页 CRC 校验失败。");
        BinaryPrimitives.WriteUInt32LittleEndian(page[22..], expected);
        return new(size, laces, UInt32(page[14..]), UInt32(page[18..]), page[5], granule);
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint crc = i << 24;
            for (int bit = 0; bit < 8; bit++) crc = (crc << 1) ^ ((crc & 0x80000000) == 0 ? 0u : 0x04c11db7u);
            table[i] = crc;
        }
        return table;
    }

    private static bool SameFileContents(string first, string second, CancellationToken token)
    {
        using var a = File.OpenRead(first);
        using var b = File.OpenRead(second);
        if (a.Length != b.Length) return false;
        var left = new byte[64 * 1024];
        var right = new byte[left.Length];
        for (int size; (size = a.ReadAtLeast(left, left.Length, throwOnEndOfStream: false)) > 0;)
        {
            token.ThrowIfCancellationRequested();
            b.ReadExactly(right.AsSpan(0, size));
            if (!left.AsSpan(0, size).SequenceEqual(right.AsSpan(0, size))) return false;
        }
        return true;
    }

    private static bool ValidDimensions(uint width, uint height) => width is > 0 and <= 16_384 &&
        height is > 0 and <= 16_384 && (long)width * height <= 64 * 1024 * 1024;

    private static uint UInt32(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt32LittleEndian(data);
    private static int BigEndian24(ReadOnlySpan<byte> data) => (data[0] << 16) | (data[1] << 8) | data[2];

    private static void Read(Stream source, Span<byte> data, string error)
    {
        if (source.ReadAtLeast(data, data.Length, throwOnEndOfStream: false) != data.Length)
            throw new InvalidDataException(error);
    }
}

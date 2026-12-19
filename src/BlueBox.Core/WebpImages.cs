using System.Buffers.Binary;

namespace BlueBox.Core;

internal static class WebpImages
{
    internal const string Tag = "WEBP";
    internal const string Owner = "ArcExtra|GameRes.Formats.Google.WebPFormat";

    internal static bool IsCandidate(ReadOnlySpan<byte> header, string extension) =>
        extension == ".webp" || HasSignature(header);

    private static bool HasSignature(ReadOnlySpan<byte> header) =>
        header.Length >= 12 && header.StartsWith("RIFF"u8) && header[8..12].SequenceEqual("WEBP"u8);

    internal static void Validate(string path, CancellationToken token)
    {
        var info = ReadInfo(path, token);
        if (!info.Animated) DecodeStill(path, info.Width, info.Height, token);
    }

    internal static (int Width, int Height, bool Animated) ReadInfo(string path, CancellationToken token)
    {
        using var file = File.OpenRead(path);
        return ReadInfo(file, token);
    }

    internal static (int Width, int Height, bool Animated) ReadInfo(Stream file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Require(file.Length <= KirikiriMedia.MaxWebpBytes, "压缩长度超出预算。");
        Span<byte> header = stackalloc byte[12];
        Require(file.ReadAtLeast(header, header.Length, false) == header.Length && HasSignature(header),
            "RIFF/WEBP 文件头无效。");
        Require(BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) + 8L == file.Length, "RIFF 长度与文件不符。");

        int chunkBudget = 8192;
        Span<byte> tag = stackalloc byte[4];
        var chunk = ReadChunk(file, file.Length, tag, ref chunkBudget);
        bool extended = tag.SequenceEqual("VP8X"u8);
        if (!extended)
        {
            var (width, height) = ReadFrameSize(file, tag, chunk.Length);
            Require(chunk.Next == file.Length, "简单容器含额外分块。");
            return (width, height, false);
        }

        Require(chunk.Length == 10, "VP8X 画布头长度无效。");
        Span<byte> canvas = stackalloc byte[10];
        file.ReadExactly(canvas);
        int canvasWidth = UInt24(canvas[4..]) + 1;
        int canvasHeight = UInt24(canvas[7..]) + 1;
        KirikiriMedia.CheckWebpDimensions(canvasWidth, canvasHeight);
        bool animated = (canvas[0] & 2) != 0;
        bool hasImage = false, hasAlpha = false, hasAnimation = false;
        while (file.Position < file.Length)
        {
            token.ThrowIfCancellationRequested();
            chunk = ReadChunk(file, file.Length, tag, ref chunkBudget);
            if (tag.SequenceEqual("ANIM"u8))
            {
                Require(animated && !hasAnimation && chunk.Length == 6, "ANIM 动画头无效或重复。");
                hasAnimation = true;
            }
            else if (tag.SequenceEqual("ANMF"u8))
            {
                Require(hasAnimation, "ANMF 帧之前缺少 ANIM 动画头。");
                ReadAnimationFrame(file, file.Position + chunk.Length, canvasWidth, canvasHeight, ref chunkBudget, token);
                hasImage = true;
            }
            else if (tag.SequenceEqual("ALPH"u8))
            {
                Require(!animated && !hasImage && !hasAlpha, "ALPH 透明通道的位置无效。");
                CheckAlpha(file, chunk.Length, canvasWidth, canvasHeight);
                hasAlpha = true;
            }
            else if (IsFrameTag(tag))
            {
                Require(!animated && !hasImage && (!hasAlpha || tag.SequenceEqual("VP8 "u8)), "静态图像分块的位置无效。");
                Require(ReadFrameSize(file, tag, chunk.Length) == (canvasWidth, canvasHeight), "画布与静态帧尺寸不符。");
                hasImage = true;
            }
            else
            {
                Require(!tag.SequenceEqual("VP8X"u8), "VP8X 画布头重复。");
            }
            file.Position = chunk.Next;
        }
        Require(hasImage, animated ? "动画缺少有效帧。" : "容器缺少静态图像。");
        return (canvasWidth, canvasHeight, animated);
    }

    internal static byte[] PreviewEmbedded(byte[] bytes, CancellationToken token) => PreviewEmbedded(bytes, token, out _);

    internal static byte[] PreviewEmbedded(byte[] bytes, CancellationToken token, out bool animated)
    {
        using var source = new MemoryStream(bytes, writable: false);
        var info = ReadInfo(source, token);
        var (width, height) = (info.Width, info.Height);
        animated = info.Animated;
        if (!animated)
            return PgdPng.Encode(KirikiriMedia.DecodeStaticWebp(bytes, (width, height), token), token);
        // The complete animation stays in the exported WebP. The preview uses its first frame.
        ReadOnlySpan<byte> body = WebpChunks(bytes.AsSpan(12), "ANMF"u8);
        int x = UInt24(body) * 2, y = UInt24(body[3..]) * 2;
        int frameWidth = UInt24(body[6..]) + 1, frameHeight = UInt24(body[9..]) + 1;
        var frame = body[16..];
        using var still = new MemoryStream();
        using var writer = new BinaryWriter(still);
        writer.Write("RIFF"u8);
        writer.Write(0);
        writer.Write("WEBP"u8);
        var alpha = WebpChunks(frame, "ALPH"u8);
        if (!alpha.IsEmpty)
        {
            writer.Write("VP8X"u8);
            writer.Write(10);
            Span<byte> canvas = stackalloc byte[10];
            canvas.Clear();
            canvas[0] = 0x10;
            BinaryPrimitives.WriteInt32LittleEndian(canvas[4..], frameWidth - 1);
            canvas[7] = (byte)(frameHeight - 1);
            canvas[8] = (byte)((frameHeight - 1) >> 8);
            canvas[9] = (byte)((frameHeight - 1) >> 16);
            writer.Write(canvas);
            WriteWebpChunk(writer, "ALPH"u8, alpha);
        }
        var pixels = WebpChunks(frame, "VP8 "u8);
        if (pixels.IsEmpty) WriteWebpChunk(writer, "VP8L"u8, WebpChunks(frame, "VP8L"u8));
        else WriteWebpChunk(writer, "VP8 "u8, pixels);
        still.Position = 4;
        writer.Write(checked((int)still.Length - 8));
        var decoded = KirikiriMedia.DecodeStaticWebp(still.ToArray(), (frameWidth, frameHeight), token);
        var projected = new byte[checked(4 * width * height)];
        for (int row = 0; row < frameHeight; row++)
            decoded.Bgra.AsSpan(4 * row * frameWidth, 4 * frameWidth).CopyTo(projected.AsSpan(4 * ((row + y) * width + x)));
        return PgdPng.Encode(new PgdRaster { Width = width, Height = height, Bgra = projected }, token);
    }

    private static ReadOnlySpan<byte> WebpChunks(ReadOnlySpan<byte> chunks, ReadOnlySpan<byte> tag)
    {
        // Callers have already validated the bounded chunk hierarchy with ReadInfo.
        while (chunks.Length >= 8)
        {
            int size = BinaryPrimitives.ReadInt32LittleEndian(chunks[4..]);
            if (chunks[..4].SequenceEqual(tag)) return chunks.Slice(8, size);
            chunks = chunks[(8 + size + (size & 1))..];
        }
        return [];
    }

    private static void WriteWebpChunk(BinaryWriter writer, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> content)
    {
        writer.Write(tag);
        writer.Write(content.Length);
        writer.Write(content);
        if ((content.Length & 1) != 0) writer.Write((byte)0);
    }

    private static void ReadAnimationFrame(Stream file, long end, int canvasWidth, int canvasHeight,
        ref int chunkBudget, CancellationToken token)
    {
        Span<byte> geometry = stackalloc byte[16];
        Require(end - file.Position >= geometry.Length, "ANMF 帧头不完整。");
        file.ReadExactly(geometry);
        int x = UInt24(geometry) * 2, y = UInt24(geometry[3..]) * 2;
        int width = UInt24(geometry[6..]) + 1, height = UInt24(geometry[9..]) + 1;
        Require(x + width <= canvasWidth && y + height <= canvasHeight, "ANMF 帧超出画布。");

        Span<byte> tag = stackalloc byte[4];
        bool hasAlpha = false, hasImage = false;
        while (file.Position < end)
        {
            token.ThrowIfCancellationRequested();
            var chunk = ReadChunk(file, end, tag, ref chunkBudget);
            if (tag.SequenceEqual("ALPH"u8))
            {
                Require(!hasImage && !hasAlpha, "ANMF 帧透明通道的位置无效。");
                CheckAlpha(file, chunk.Length, width, height);
                hasAlpha = true;
            }
            else if (IsFrameTag(tag))
            {
                Require(!hasImage && (!hasAlpha || tag.SequenceEqual("VP8 "u8)), "ANMF 帧图像分块的位置无效。");
                Require(ReadFrameSize(file, tag, chunk.Length) == (width, height), "ANMF 帧尺寸与图像不符。");
                hasImage = true;
            }
            else
            {
                Require(!tag.SequenceEqual("ANIM"u8) && !tag.SequenceEqual("ANMF"u8) && !tag.SequenceEqual("VP8X"u8),
                    "ANMF 帧内出现容器控制分块。");
            }
            file.Position = chunk.Next;
        }
        Require(hasImage, "ANMF 帧缺少图像分块。");
    }

    private static (long Length, long Next) ReadChunk(Stream file, long end, Span<byte> tag, ref int budget)
    {
        Span<byte> header = stackalloc byte[8];
        Require(--budget >= 0 && end - file.Position >= header.Length, "分块表不完整或超出预算。");
        file.ReadExactly(header);
        header[..4].CopyTo(tag);
        long length = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        long next = file.Position + length + (length & 1);
        Require(next <= end, "分块越界。");
        return (length, next);
    }

    private static bool IsFrameTag(ReadOnlySpan<byte> tag) => tag.SequenceEqual("VP8 "u8) || tag.SequenceEqual("VP8L"u8);
    private static int UInt24(ReadOnlySpan<byte> bytes) => bytes[0] | (bytes[1] << 8) | (bytes[2] << 16);

    private static (int Width, int Height) ReadFrameSize(Stream file, ReadOnlySpan<byte> tag, long length)
    {
        Span<byte> header = stackalloc byte[10];
        var prefix = header[..(int)Math.Min(length, header.Length)];
        file.ReadExactly(prefix);
        Require(KirikiriMedia.TryWebpFrameSize(tag, prefix, out int width, out int height), "图像分块头无效。");
        if (tag.SequenceEqual("VP8 "u8))
        {
            int frameTag = UInt24(prefix);
            Require((frameTag & 1) == 0 && (frameTag >> 5) > 0 && (frameTag >> 5) <= length - 10,
                "VP8 首分区越界或无效。");
        }
        else
        {
            Require(length > 5 && (prefix[4] & 0xe0) == 0, "VP8L 位流头无效。");
        }
        KirikiriMedia.CheckWebpDimensions(width, height);
        return (width, height);
    }

    private static void CheckAlpha(Stream file, long length, int width, int height)
    {
        Require(length > 1, "ALPH 透明通道不完整。");
        int flags = file.ReadByte();
        int compression = flags & 3;
        Require(compression <= 1 && ((flags >> 4) & 3) <= 1 &&
            (compression == 1 || length - 1 == (long)width * height), "ALPH 透明通道长度或编码无效。");
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException("WebP " + message);
    }

    private static byte[] DecodeStill(string path, int width, int height, CancellationToken token)
    {
        try
        {
            return KirikiriMedia.ConvertWebpToPng(path, width, height, token);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            throw new InvalidDataException("WebP 静态图解码失败：" + ex.Message, ex);
        }
    }

    internal static void Publish(AssetRecord asset, string root, CancellationToken token)
    {
        var info = ReadInfo(asset.RawPath, token);
        if (info.Animated)
        {
            asset.PreviewPath = "";
            asset.PreviewByteLength = 0;
            asset.PreviewSha256 = "";
            asset.State = "动态 WebP，保留全部帧";
        }
        else
        {
            byte[] png = DecodeStill(asset.RawPath, info.Width, info.Height, token);
            string target = SafeFiles.Child(root, Path.Combine("PNG", "WebP", asset.Id,
                Path.ChangeExtension(Path.GetFileName(asset.Name), ".png")));
            ProjectOrganizer.CheckPath(root, target);
            asset.PreviewSha256 = SafeFiles.WriteNew(target, png);
            asset.PreviewPath = target;
            asset.PreviewByteLength = png.Length;
            asset.State = "WebP 已转 PNG";
        }
        if (asset.Kind != "image")
            asset.Category = AssetKinds.Classify(Path.ChangeExtension(asset.Name, ".webp"), asset.Package).Category;
        asset.Kind = "image";
        asset.PayloadReader = Owner;
        asset.Width = info.Width;
        asset.Height = info.Height;
        asset.ImageVariant = info.Animated ? "WebP 动画" : "WebP";
        asset.MediaExtension = ".webp";
        asset.MediaInspected = true;
    }
}

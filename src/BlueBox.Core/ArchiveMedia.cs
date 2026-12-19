using System.Buffers;
using System.Buffers.Binary;

namespace BlueBox.Core;

internal static class ArchiveMedia
{
    internal static ReadOnlySpan<byte> PngMagic => [137, 80, 78, 71, 13, 10, 26, 10];

    internal static void Read(Stream input, long offset, long limit, Span<byte> bytes, string context)
    {
        if (offset < 0 || limit > input.Length || offset > limit - bytes.Length)
            throw new InvalidDataException($"{context} 在 0x{offset:X} 处超出数据范围。");
        input.Position = offset;
        if (input.ReadAtLeast(bytes, bytes.Length, false) != bytes.Length)
            throw new InvalidDataException($"{context} 在 0x{offset:X} 处截断。");
    }

    internal static (int Width, int Height, long Length) Png(Stream input, long begin, long end,
        CancellationToken token, bool checkCrc)
    {
        Span<byte> header = stackalloc byte[29];
        Read(input, begin, end, header, "PNG 头");
        if (!header.StartsWith(PngMagic) || !header[8..16].SequenceEqual("\0\0\0\rIHDR"u8))
            throw new InvalidDataException("PNG 签名或 IHDR 无效。");
        uint width = BinaryPrimitives.ReadUInt32BigEndian(header[16..]);
        uint height = BinaryPrimitives.ReadUInt32BigEndian(header[20..]);
        CheckImageDimensions(width, height, "PNG");
        if (header[26] != 0 || header[27] != 0 || header[28] > 1)
            throw new InvalidDataException("PNG IHDR 压缩、滤波或交错标记无效。");

        long position = begin + 8;
        bool hasImage = false;
        byte[]? buffer = checkCrc ? ArrayPool<byte>.Shared.Rent(65536) : null;
        try
        {
            for (int count = 0; count < 262144; count++)
            {
                token.ThrowIfCancellationRequested();
                Read(input, position, end, header[..8], "PNG 分块头");
                ReadOnlySpan<byte> type = header[4..8];
                uint size = BinaryPrimitives.ReadUInt32BigEndian(header);
                if (size > end - position - 12)
                    throw new InvalidDataException($"PNG 分块长度在 0x{position:X} 处越界。");
                long next = position + 12 + size;
                if (buffer != null)
                {
                    uint crc = CatalogArchives.Crc32(type, 0);
                    long remaining = size;
                    while (remaining > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        int batch = (int)Math.Min(remaining, buffer.Length);
                        input.ReadExactly(buffer.AsSpan(0, batch));
                        crc = CatalogArchives.Crc32(buffer.AsSpan(0, batch), crc);
                        remaining -= batch;
                    }
                    input.ReadExactly(header[8..12]);
                    if (crc != BinaryPrimitives.ReadUInt32BigEndian(header[8..]))
                        throw new InvalidDataException($"PNG CRC 在 0x{position:X} 处分块校验失败。");
                }
                if (type.SequenceEqual("IDAT"u8) && size != 0) hasImage = true;
                if (type.SequenceEqual("IEND"u8))
                {
                    if (size != 0 || !hasImage) throw new InvalidDataException("PNG 缺少有效 IDAT 或 IEND。");
                    return ((int)width, (int)height, next - begin);
                }
                position = next;
            }
            throw new InvalidDataException("PNG 分块数量超出预算。");
        }
        finally
        {
            if (buffer != null) ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static void CheckImageDimensions(uint width, uint height, string context)
    {
        if (width is 0 or > 32768 || height is 0 or > 32768 || (ulong)width * height > PgdDecoder.MaxPixels)
            throw new InvalidDataException($"{context} 图像尺寸 {width}×{height} 超出预算。");
    }

    internal static void VerifyOgg(Stream input, long offset, long size, CancellationToken token)
    {
        using var window = new ArchiveWindow(input, offset, size);
        if (!AudioProof.HasSupportedHeader(window))
            throw new InvalidDataException("Ogg 缺少可验证的 Vorbis 或 Opus 标识包。");
        if (AudioProof.MediaDigest(window, token, out string? issue) == null)
            throw new InvalidDataException(issue ?? "Ogg 数据校验失败。");
    }
}

internal sealed class ArchiveWindow(Stream source, long begin, long length) : Stream
{
    private long _position;

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position
    {
        get => _position;
        set
        {
            if (value < 0 || value > length) throw new IOException("读取位置超出条目范围。");
            _position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int count = (int)Math.Min(buffer.Length, length - _position);
        if (count == 0) return 0;
        source.Position = begin + _position;
        int read = source.Read(buffer[..count]);
        _position += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = checked(offset + (origin switch
        {
            SeekOrigin.Begin => 0,
            SeekOrigin.Current => _position,
            SeekOrigin.End => length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        }));
        return Position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

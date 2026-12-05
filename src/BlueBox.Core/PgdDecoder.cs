using System.Buffers.Binary;

namespace BlueBox.Core;

public sealed class PgdRaster
{
    public int Width { get; init; }
    public int Height { get; init; }
    public int OffsetX { get; init; }
    public int OffsetY { get; init; }
    public string Variant { get; init; } = "";
    public string BaseName { get; init; } = "";
    public byte[] Bgra { get; init; } = [];
}

public static partial class PgdDecoder
{
    public const int MaxPixels = 32_000_000;
    private const int MaxBytes = MaxPixels * 4 + 65544;
    private static int U16(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(at, 2));
    private static int I32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadInt32LittleEndian(data.Slice(at, 4));

    public static PgdRaster Decode(byte[] file, Func<string, PgdRaster>? resolveBase = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (file.Length < 4) throw new InvalidDataException("PGD 文件头被截断。");
        if(ClassicTag(file) is {} tag)return DecodeClassic(file,tag,token);
        if (file.AsSpan(0, 4).SequenceEqual("GE \0"u8))
        {
            if (file.Length < 40) throw new InvalidDataException("GE 文件头被截断。");
            int width = I32(file, 12), height = I32(file, 16), mode = U16(file, 28);
            Dimensions(width, height);
            if (mode is not (1 or 2 or 3)) throw new NotSupportedException("GE 压缩后处理类型 " + mode + " 暂未支持。");
            var raw = ExpandBlock(file, 32, token);
            if(mode==1)
            {
                int count=width*height;
                ClassicCheck(raw.Length==4*count);
                return new(){Width=width,Height=height,OffsetX=I32(file,4),OffsetY=I32(file,8),
                    Variant="GE1",Bgra=Interleave(raw,count,[3,2,1,0],token)};
            }
            byte[] colors; int channels;
            if (mode == 3)
            {
                if (raw.Length < 8 || U16(raw, 4) != width || U16(raw, 6) != height)
                    throw new InvalidDataException("GE 内外尺寸不一致。");
                channels = Channels(U16(raw, 2));
                colors = RestoreRows(raw, 8, width, height, channels, token);
            }
            else { channels = 3; colors = RestoreChroma(raw, width, height, token); }
            return new() { Width = width, Height = height, OffsetX = I32(file, 4), OffsetY = I32(file, 8),
                Variant = "GE" + mode, Bgra = Bgra(colors, channels, token) };
        }
        if (!file.AsSpan(0, 4).SequenceEqual("PGD3"u8))
            throw new NotSupportedException("PGD 子格式暂未支持：" + Convert.ToHexString(file, 0, 4));
        if (file.Length < 56) throw new InvalidDataException("PGD3 文件头被截断。");
        int x = U16(file, 4), y = U16(file, 6), w = U16(file, 8), h = U16(file, 10);
        int channelsDiff = Channels(U16(file, 12)); Dimensions(w, h);
        var nameBytes = file.AsSpan(14, 34); var zero = nameBytes.IndexOf((byte)0);
        var baseName = DataJson.Japanese.GetString(zero < 0 ? nameBytes : nameBytes[..zero]);
        if (string.IsNullOrWhiteSpace(baseName) || baseName.IndexOfAny(['/', '\\', ':']) >= 0 || baseName is "." or "..")
            throw new InvalidDataException("PGD3 基底名称不安全。");
        if (resolveBase == null) throw new InvalidDataException("PGD3 缺少基底解析器：" + baseName);
        var basis = resolveBase(baseName); Dimensions(basis.Width, basis.Height);
        if (basis.OffsetX != 0 || basis.OffsetY != 0)
            throw new NotSupportedException("当前 PGD3 配置尚未验证带非零原点的基底。");
        if (basis.Bgra.Length != checked(basis.Width * basis.Height * 4) || x > basis.Width - w || y > basis.Height - h)
            throw new InvalidDataException("PGD3 区域超出基底画布。");
        var residual = RestoreRows(ExpandBlock(file, 48, token), 0, w, h, channelsDiff, token);
        var result = (byte[])basis.Bgra.Clone();
        for (var row = 0; row < h; row++)
        {
            token.ThrowIfCancellationRequested();
            var from = row * w * channelsDiff; var to = ((y + row) * basis.Width + x) * 4;
            for (var col = 0; col < w; col++, from += channelsDiff, to += 4)
                for (var c = 0; c < channelsDiff; c++) result[to + c] ^= residual[from + c];
        }
        return new() { Width = basis.Width, Height = basis.Height, OffsetX = basis.OffsetX, OffsetY = basis.OffsetY,
            Variant = "PGD3", BaseName = baseName, Bgra = result };
    }

    private static void Dimensions(int width, int height)
    {
        if (width < 1 || height < 1 || width > 32768 || height > 32768 || (long)width * height > MaxPixels)
            throw new InvalidDataException("PGD 画布尺寸超出支持范围。");
    }
    private static int Channels(int bpp) => bpp switch { 24 => 3, 32 => 4, _ => throw new NotSupportedException("PGD 位深暂未支持：" + bpp) };

    public static byte[] ExpandBlock(ReadOnlySpan<byte> file, int blockOffset, CancellationToken token = default)
    {
        if (blockOffset < 0 || blockOffset > file.Length - 8) throw new InvalidDataException("PGD 压缩段缺失。");
        int length = I32(file, blockOffset), packed = I32(file, blockOffset + 4), start = blockOffset + 8;
        if (length < 1 || length > MaxBytes || packed < 1 || packed != file.Length - start)
            throw new InvalidDataException("PGD 压缩段长度不符或超过限制。");
        var bytes = new byte[length]; int read = start, written = 0, groups = 0;
        while (written < length)
        {
            if ((groups++ & 1023) == 0) token.ThrowIfCancellationRequested();
            if (read >= file.Length) throw new InvalidDataException("PGD 控制字被截断。");
            var flags = file[read++];
            for (var bit = 0; bit < 8 && written < length; bit++)
            {
                if (((flags >> bit) & 1) == 0)
                {
                    if (read >= file.Length) throw new InvalidDataException("PGD 字面量长度缺失。");
                    int count = file[read++];
                    if (count == 0 || count > length - written || count > file.Length - read)
                        throw new InvalidDataException("PGD 字面量越界。");
                    file.Slice(read, count).CopyTo(bytes.AsSpan(written)); read += count; written += count;
                }
                else
                {
                    if (read > file.Length - 2) throw new InvalidDataException("PGD 回溯项被截断。");
                    int item = U16(file, read); read += 2;
                    int count = (item & 7) + 4, distance = item >> 4;
                    if ((item & 8) == 0)
                    {
                        if (read >= file.Length) throw new InvalidDataException("PGD 长回溯项被截断。");
                        count = ((item & 7) << 8) + file[read++] + 4;
                    }
                    if (distance < 1 || distance > written || count > length - written)
                        throw new InvalidDataException("PGD 回溯距离或长度越界。");
                    var end = written + count;
                    while (written < end) { bytes[written] = bytes[written - distance]; written++; }
                }
            }
        }
        if (read != file.Length) throw new InvalidDataException("PGD 压缩段有未消费的数据。");
        return bytes;
    }

    private static byte[] RestoreRows(byte[] encoded, int start, int width, int height, int channels, CancellationToken token)
    {
        int stride = checked(width * channels), size = checked(stride * height);
        if ((long)start + height + size != encoded.Length) throw new InvalidDataException("PGD 扫描行数据长度不符。");
        var pixels = encoded.AsSpan(start + height, size).ToArray();
        for (var y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            var mode = encoded[start + y];
            if (mode is not (1 or 2 or 4) || (y == 0 && mode != 1))
                throw new NotSupportedException("PGD 行预测类型或首行配置暂未支持：" + mode);
            var row = y * stride; var begin = mode == 2 ? 0 : channels;
            for (var at = begin; at < stride; at++)
            {
                int predictor = mode switch {
                    1 => pixels[row + at - channels],
                    2 => pixels[row + at - stride],
                    _ => (pixels[row + at - stride] + pixels[row + at - channels]) >> 1
                };
                pixels[row + at] = unchecked((byte)(predictor - pixels[row + at]));
            }
        }
        return pixels;
    }

    private static byte[] RestoreChroma(byte[] raw, int width, int height, CancellationToken token)
    {
        if ((width & 1) != 0 || (height & 1) != 0) throw new NotSupportedException("GE2 奇数尺寸尚未验证。");
        int count = checked(width * height), chromaSize = count / 4;
        if (raw.Length != count + 2 * chromaSize) throw new InvalidDataException("GE2 色彩平面长度不符。");
        var result = new byte[count * 3];
        for (var y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (var x = 0; x < width; x++)
            {
                var chromaAt = (y / 2) * (width / 2) + x / 2; var pos = y * width + x;
                int cb = unchecked((sbyte)raw[chromaAt]), cr = unchecked((sbyte)raw[chromaSize + chromaAt]);
                int luma = raw[chromaSize * 2 + pos] << 7;
                result[pos * 3] = (byte)Math.Clamp((luma + 226 * cb) >> 7, 0, 255);
                result[pos * 3 + 1] = (byte)Math.Clamp((luma - 43 * cb - 89 * cr) >> 7, 0, 255);
                result[pos * 3 + 2] = (byte)Math.Clamp((luma + 179 * cr) >> 7, 0, 255);
            }
        }
        return result;
    }
    private static byte[] Bgra(byte[] input, int channels, CancellationToken token)
    {
        if (channels == 4) return input;
        var result = new byte[input.Length / 3 * 4];
        for (int source = 0, target = 0; source < input.Length; source += 3, target += 4)
        {
            if ((source & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            result[target] = input[source]; result[target + 1] = input[source + 1];
            result[target + 2] = input[source + 2]; result[target + 3] = 255;
        }
        return result;
    }
}

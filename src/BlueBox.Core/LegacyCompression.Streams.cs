using System.IO.Compression;

namespace BlueBox.Core;

internal static partial class LegacyCompression
{
    internal static IReadOnlyList<string> StreamCodecs { get; } =
        Array.AsReadOnly(new[] { "zlib", "deflate", "zstd", "lz4", "lzss", "crilayla" });

    internal static byte[] DecodeStream(byte[] stored, string codec, int? expected, CancellationToken token)
    {
        if (stored.Length is 0 or > MaxOutput)
            throw new InvalidDataException("压缩输入为空或超过 128 MiB 上限。");
        if (expected is <= 0 or > MaxOutput)
            throw new InvalidDataException("预期解压长度超出允许范围。");
        token.ThrowIfCancellationRequested();

        switch (codec)
        {
            case "lz4":
                if (Lz4Frame.HasMarker(stored))
                {
                    byte[] data = Lz4Frame.Decode(stored, expected ?? MaxOutput, token);
                    if (expected.HasValue && data.Length != expected.Value)
                        throw new InvalidDataException("LZ4 展开长度与预期不符。");
                    return data;
                }
                return Lz4Frame.DecodeBlock(stored, expected ??
                    throw new ArgumentException("原始 LZ4 块需要提供 --expected-size。"), token);
            case "lzss":
                return Lzss(stored, token, expected, stopAtExpected: expected.HasValue, completeStream: true);
            case "crilayla":
                return LegacyArchives.RestoreCriLayla(stored, token, expected, standardPrefix: true);
            case "zstd":
                using (var input = new MemoryStream(stored, writable: false))
                using (var decompressor = new ZstdSharp.Decompressor())
                {
                    try
                    {
                        decompressor.SetParameter(ZstdSharp.Unsafe.ZSTD_dParameter.ZSTD_d_windowLogMax, 27);
                        using var stream = new ZstdSharp.DecompressionStream(input, decompressor, checkEndOfStream: true);
                        return ReadExpanded(stream, expected, token);
                    }
                    catch (ZstdSharp.ZstdException error)
                    {
                        throw new InvalidDataException("Zstandard 压缩数据无效。", error);
                    }
                }
            case "zlib":
            case "deflate":
                using (var input = new CompleteCompressionInput(stored))
                using (Stream stream = codec == "zlib" ? new ZLibStream(input, CompressionMode.Decompress) :
                           new DeflateStream(input, CompressionMode.Decompress))
                    return ReadExpanded(stream, expected, token);
            default:
                throw new ArgumentException("不支持的流解压格式：" + codec);
        }
    }

    private static byte[] ReadExpanded(Stream stream, int? expected, CancellationToken token)
    {
        const int chunkBytes = 64 * 1024;
        if (expected is int length)
        {
            byte[] data = new byte[length];
            for (int at = 0; at < length;)
            {
                token.ThrowIfCancellationRequested();
                int read = stream.Read(data.AsSpan(at, Math.Min(chunkBytes, length - at)));
                if (read == 0) throw new InvalidDataException("解压数据短于预期长度。");
                at += read;
            }
            token.ThrowIfCancellationRequested();
            if (stream.ReadByte() != -1) throw new InvalidDataException("解压数据超过预期长度。");
            return data;
        }

        using var output = new MemoryStream(chunkBytes);
        byte[] buffer = new byte[chunkBytes];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read = stream.Read(buffer);
            if (read == 0) return output.ToArray();
            if (read > MaxOutput - output.Length)
                throw new InvalidDataException("解压输出超过 128 MiB 上限。");
            output.Write(buffer, 0, read);
        }
    }

    // DeflateStream and ZLibStream may otherwise report a normal EOF for a truncated member.
    private sealed class CompleteCompressionInput(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count) => RequireData(base.Read(buffer, offset, count), count);
        public override int Read(Span<byte> buffer) => RequireData(base.Read(buffer), buffer.Length);
        private static int RequireData(int read, int count) => read == 0 && count != 0 ?
            throw new InvalidDataException("压缩流未结束，载荷已截断。") : read;
    }
}

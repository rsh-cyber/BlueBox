using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace BlueBox.Core;

internal static class AudioProof
{
    private const int PageHeaderBytes = 27;
    private const int MaxPageBytes = PageHeaderBytes + 255 + 255 * 255;

    internal static bool TryReadExactly(Stream stream, Span<byte> bytes) =>
        bytes.Length <= stream.Length - stream.Position && stream.ReadAtLeast(bytes, bytes.Length, false) == bytes.Length;

    internal static bool HasSupportedHeader(Stream stream) => HasSupportedHeader(stream, out _);

    internal static bool HasSupportedHeader(Stream stream, out string? failureReason)
    {
        failureReason = null;
        Span<byte> header = stackalloc byte[42];
        int count = stream.ReadAtLeast(header, header.Length, false);
        if (count < 12) return false;
        if (header.StartsWith("OggS"u8))
        {
            if (count < PageHeaderBytes || header[4] != 0 || (header[5] & 2) == 0 || header[26] == 0) return false;
            stream.Position = PageHeaderBytes;
            Span<byte> sizes = stackalloc byte[255];
            var table = sizes[..header[26]];
            if (!TryReadExactly(stream, table) || table[0] < 8 || table[0] > stream.Length - stream.Position ||
                !TryReadExactly(stream, header[..8])) return false;
            return header[..8].SequenceEqual("OpusHead"u8) || (header[0] == 1 && header.Slice(1, 6).SequenceEqual("vorbis"u8));
        }
        if (header.StartsWith("fLaC"u8))
            return count == 42 && (header[4] & 127) == 0 && header[5] == 0 && header[6] == 0 && header[7] == 34 && stream.Length > 42;
        if (!header.StartsWith("RIFF"u8) || !header.Slice(8, 4).SequenceEqual("WAVE"u8)) return false;
        failureReason = WaveHeaderFailure(stream, header);
        return failureReason == null;
    }

    // Route malformed identification packets to the Opus verifier when their codec is identifiable.
    internal static bool HasOpusIdentification(ReadOnlySpan<byte> header)
    {
        if (header.Length < PageHeaderBytes || !header.StartsWith("OggS"u8) || header[26] == 0) return false;
        int body = PageHeaderBytes + header[26];
        return body <= header.Length && header[body..].StartsWith("OpusHead"u8);
    }

    private static string? WaveHeaderFailure(Stream stream, Span<byte> header)
    {
        long length = 8L + BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        if (length > stream.Length) return "WAV 的 RIFF 声明长度超过实际文件长度。";
        bool format = false;
        stream.Position = 12;
        for (int chunk = 0; chunk < 128 && stream.Position + 8 <= length; chunk++)
        {
            if (!TryReadExactly(stream, header[..8])) return "WAV 区块头截断。";
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            long next = stream.Position + size;
            if (next > length) return $"WAV {WaveChunkName(header)}声明长度超出 RIFF 范围。";
            if (header.StartsWith("fmt "u8) && size >= 16)
            {
                if (!TryReadExactly(stream, header[..16])) return "WAV fmt 区块截断。";
                format = BinaryPrimitives.ReadUInt16LittleEndian(header) != 0 &&
                    BinaryPrimitives.ReadUInt16LittleEndian(header[2..]) > 0 &&
                    BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) > 0;
            }
            else if (header.StartsWith("data"u8) && size > 0 && format) return null;
            stream.Position = next + (size & 1);
        }
        return format ? "WAV 在头部检查范围内缺少有效的 data 区块。" : "WAV 在头部检查范围内缺少有效的 fmt 区块。";
    }

    internal static bool CompletePcm(Stream stream, CancellationToken token) => WaveFailure(stream, token, allowImaAdpcm: false) == null;

    private static string? WaveFailure(Stream stream, CancellationToken token, bool allowImaAdpcm)
    {
        Span<byte> info = stackalloc byte[16];
        stream.Position = 0;
        if (!TryReadExactly(stream, info[..12]) || !info.StartsWith("RIFF"u8) || !info.Slice(8, 4).SequenceEqual("WAVE"u8))
            return "WAV 的 RIFF/WAVE 文件头缺失或截断。";
        if (8L + BinaryPrimitives.ReadUInt32LittleEndian(info[4..]) != stream.Length)
            return "WAV 的 RIFF 声明长度与实际文件长度不符。";

        int align = 0;
        int channels = 0, imaSamplesPerBlock = 0;
        long imaCapacity = 0, imaLastBlockSamples = 0;
        uint? factSamples = null;
        bool factSeen = false, factInvalid = false;
        bool samples = false;
        while (stream.Position < stream.Length)
        {
            token.ThrowIfCancellationRequested();
            if (!TryReadExactly(stream, info[..8])) return "WAV 区块头截断。";
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(info[4..]);
            long padded = length + (long)(length & 1);
            if (padded > stream.Length - stream.Position) return $"WAV {WaveChunkName(info)}区块截断或缺少对齐填充。";
            long end = stream.Position + padded;
            if (info.StartsWith("fmt "u8))
            {
                if (align != 0) return "WAV 包含重复的 fmt 区块。";
                if (length < 16 || !TryReadExactly(stream, info)) return "WAV fmt 区块截断或短于 16 字节。";
                int type = BinaryPrimitives.ReadUInt16LittleEndian(info);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(info[2..]);
                int bits = BinaryPrimitives.ReadUInt16LittleEndian(info[14..]);
                uint rate = BinaryPrimitives.ReadUInt32LittleEndian(info[4..]);
                align = BinaryPrimitives.ReadUInt16LittleEndian(info[12..]);
                uint byteRate = BinaryPrimitives.ReadUInt32LittleEndian(info[8..]);
                if (type == 0x11 && allowImaAdpcm)
                {
                    if (channels is not (1 or 2) || rate == 0 || bits != 4 || align <= 4 * channels ||
                        (align - 4 * channels) % (4 * channels) != 0 || length < 20 ||
                        !TryReadExactly(stream, info[..4]))
                        return "WAV IMA ADPCM 的 fmt 区块或块布局无效。";
                    int extensionBytes = BinaryPrimitives.ReadUInt16LittleEndian(info);
                    imaSamplesPerBlock = BinaryPrimitives.ReadUInt16LittleEndian(info[2..]);
                    int expectedSamples = 1 + (align - 4 * channels) * 2 / channels;
                    long rateNumerator = (long)rate * align;
                    if (extensionBytes < 2 || length != 18 + extensionBytes ||
                        imaSamplesPerBlock != expectedSamples || byteRate == 0 ||
                        (byteRate != rateNumerator / imaSamplesPerBlock &&
                         byteRate != (rateNumerator + imaSamplesPerBlock - 1) / imaSamplesPerBlock))
                        return "WAV IMA ADPCM 的扩展格式、每块采样数或字节率无效。";
                }
                else
                {
                    if (type is not (1 or 3) || channels == 0 || rate == 0 || bits is not (8 or 16 or 24 or 32 or 64) ||
                        (type == 3 && bits is not (32 or 64)))
                        return "WAV fmt 区块的 PCM 编码、声道、采样率或位深无效。";
                    if (align != channels * (bits / 8) || (long)rate * align != byteRate)
                        return "WAV fmt 区块的采样对齐或字节率无效。";
                }
            }
            else if (info.StartsWith("fact"u8) && allowImaAdpcm)
            {
                if (factSeen) factInvalid = true;
                factSeen = true;
                if (length >= 4 && TryReadExactly(stream, info[..4]))
                    factSamples = BinaryPrimitives.ReadUInt32LittleEndian(info);
                else factInvalid = true;
            }
            else if (info.StartsWith("data"u8))
            {
                if (align == 0) return "WAV data 区块之前缺少有效的 fmt 区块。";
                if (length == 0) return "WAV data 区块为空。";
                if (imaSamplesPerBlock == 0)
                {
                    if (length % align != 0) return "WAV data 区块未按完整采样帧对齐。";
                }
                else
                {
                    if (samples || !ImaBlocks(stream, length, align, channels, token, out imaCapacity, out imaLastBlockSamples))
                        return "WAV IMA ADPCM 块头、数据对齐或编码索引无效。";
                }
                samples = true;
            }
            stream.Position = end;
        }
        if (align == 0) return "WAV 缺少 fmt 区块。";
        if (imaSamplesPerBlock != 0 && (factInvalid || factSamples == null ||
            factSamples <= imaCapacity - imaLastBlockSamples || factSamples > imaCapacity))
            return "WAV IMA ADPCM fact 采样数与数据块不一致。";
        return samples ? null : "WAV 缺少 data 区块。";
    }

    private static bool ImaBlocks(Stream stream, long length, int align, int channels,
        CancellationToken token, out long capacity, out long lastBlockSamples)
    {
        capacity = lastBlockSamples = 0;
        int headerBytes = 4 * channels;
        Span<byte> headers = stackalloc byte[8];
        for (long remaining = length; remaining > 0;)
        {
            token.ThrowIfCancellationRequested();
            int blockBytes = (int)Math.Min(align, remaining);
            int encoded = blockBytes - headerBytes;
            if (encoded < 0 || (channels == 2 && encoded % 8 != 0) ||
                !TryReadExactly(stream, headers[..headerBytes]))
                return false;
            for (int channel = 0; channel < channels; channel++)
                if (headers[channel * 4 + 2] > 88 || headers[channel * 4 + 3] != 0)
                    return false;
            // Every 4-bit nibble code is valid. Stereo stores 4-byte groups
            // alternating by channel. The final short block may have fewer frames.
            lastBlockSamples = 1L + 2L * encoded / channels;
            capacity += lastBlockSamples;
            stream.Position += encoded;
            remaining -= blockBytes;
        }
        return true;
    }

    private static string WaveChunkName(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith("fmt "u8)) return "fmt ";
        return header.StartsWith("data"u8) ? "data " : "";
    }

    internal static string? MediaDigest(Stream stream, CancellationToken token) => MediaDigest(stream, token, out _);

    internal static string? MediaDigest(Stream stream, CancellationToken token, out string? failureReason)
    {
        failureReason = null;
        stream.Position = 0;
        Span<byte> magic = stackalloc byte[4];
        if (!TryReadExactly(stream, magic))
        {
            failureReason = "音轨文件头截断。";
            return null;
        }
        stream.Position = 0;
        if (!magic.SequenceEqual("OggS"u8))
        {
            failureReason = WaveFailure(stream, token, allowImaAdpcm: true);
            if (failureReason != null) return null;
            stream.Position = 0;
            return SafeFiles.HashStream(stream, token);
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] page = ArrayPool<byte>.Shared.Rent(MaxPageBytes);
        try
        {
            bool ended = false;
            uint? serial = null;
            uint expectedPage = 0;
            while (stream.Position < stream.Length)
            {
                token.ThrowIfCancellationRequested();
                long offset = stream.Position;
                string? issue = ReadOggPage(stream, page, ref serial, expectedPage, ended, token, out int length);
                if (issue != null)
                {
                    failureReason = OggFailure(issue, expectedPage, offset);
                    return null;
                }
                ended = (page[5] & 4) != 0;
                expectedPage++;
                hash.AppendData(page, 0, length);
            }
            if (ended) return Convert.ToHexString(hash.GetHashAndReset());
            failureReason = OggFailure("缺少 EOS 结束页", expectedPage, stream.Position);
            return null;
        }
        finally { ArrayPool<byte>.Shared.Return(page); }
    }

    private static string? ReadOggPage(Stream stream, byte[] page, ref uint? serial, uint expectedPage, bool ended,
        CancellationToken token, out int length)
    {
        length = 0;
        if (ended) return "EOS 结束页之后仍有数据";
        if (!TryReadExactly(stream, page.AsSpan(0, PageHeaderBytes))) return "页头截断";
        if (!page.AsSpan(0, 5).SequenceEqual("OggS\0"u8) || page[5] > 7) return "页结构无效";
        uint streamId = BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(14));
        uint pageNumber = BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(18));
        if (serial != null && serial != streamId) return "流序列号不连续";
        if (pageNumber != expectedPage) return "页序号不连续";
        serial = streamId;
        var lacing = page.AsSpan(PageHeaderBytes, page[26]);
        if (!TryReadExactly(stream, lacing)) return "段表截断";

        int bodyLength = 0;
        foreach (byte segment in lacing) bodyLength += segment;
        int bodyStart = PageHeaderBytes + lacing.Length;
        length = bodyStart + bodyLength;
        if (!TryReadExactly(stream, page.AsSpan(bodyStart, bodyLength))) return "页载荷截断";
        return MappedOggRepair.Validate(page.AsSpan(0, length), token) ? null : "页 CRC 或结构不符";
    }

    private static string OggFailure(string issue, uint page, long offset) =>
        $"Ogg {issue}（页 #{page}，偏移 0x{offset:X} / {offset} 字节）。";
}

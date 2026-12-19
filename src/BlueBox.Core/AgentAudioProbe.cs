using System.Buffers.Binary;

namespace BlueBox.Core;

internal static class AgentAudioProbe
{
    private const int MaxBytes = 256 * 1024 * 1024;

    internal static AgentResult Verify(string path, long offset, bool embedded, string? expectedId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        path = AgentPaths.Input(path,directory:false);
        using var input = File.OpenRead(path);
        if (offset < 0 || offset > input.Length) throw new ArgumentException("offset 超出文件范围。");
        string sourceId = ProbeSource.Id(input);
        if (expectedId != null && !sourceId.Equals(expectedId, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("source-id 与当前文件不匹配，请重新定位候选。");
        input.Position = offset;
        Span<byte> prefix = stackalloc byte[12];
        var header = prefix[..input.ReadAtLeast(prefix,prefix.Length,false)];
        long? candidate = null;
        string basis = "no-supported-header";
        if (header.Length == 12 && header.StartsWith("RIFF"u8) && header[8..].SequenceEqual("WAVE"u8))
        {
            basis = "RIFF-size";
            candidate = 8L + BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        }
        else if (header.StartsWith("OggS"u8))
        {
            basis = "Ogg-page-sequence-EOS";
            candidate = FindOggLength(input,offset,token);
        }
        string? sha256 = null, extension = null;
        string? reason = "缺少支持的音轨头或有效的结束边界。";
        if (candidate is > 0 and <= MaxBytes && candidate <= input.Length-offset)
        {
            if (!embedded && candidate != input.Length) reason = "独立文件在音轨边界外仍有数据。";
            else
            {
                using var window = new ArchiveWindow(input,offset,candidate.Value);
                sha256 = ScriptAudioProof.VerifiedDigest(window,token,out extension,out reason);
            }
        }
        else if (candidate is > MaxBytes) reason = "单条音轨超过 256 MiB 核验上限。";
        token.ThrowIfCancellationRequested();
        if (ProbeSource.Id(input) != sourceId) throw new IOException("核验期间原文件发生变化。");
        bool verified = sha256 != null;
        return new(new
        {
            mode = "audio", path, sourceId, offset, embedded, basis,
            status = verified ? "verified" : "unverified", verified, boundaryConfirmed = verified,
            length = verified ? candidate : null, extension, sha256, reason,
            scope = "仅核验该区段的 WAV 或单逻辑流 Ogg 音频结构和指纹，不证明封包成员身份或台词关联。"
        });
    }

    // Never infer a stream length from the next candidate. Accept only one contiguous logical stream.
    // A boundary here is provisional. ScriptAudioProof must still check the bytes and codec.
    private static long? FindOggLength(Stream input, long offset, CancellationToken token)
    {
        input.Position = offset;
        Span<byte> header = stackalloc byte[27];
        Span<byte> laces = stackalloc byte[255];
        uint serial = 0;
        long limit = Math.Min(input.Length-offset,MaxBytes);
        for (uint page = 0; page < 65_536; page++)
        {
            token.ThrowIfCancellationRequested();
            if (input.Position-offset > limit-header.Length || !AudioProof.TryReadExactly(input,header) ||
                !header.StartsWith("OggS\0"u8) || header[5] > 7 || (header[5] & 2) != (page == 0 ? 2 : 0) ||
                BinaryPrimitives.ReadUInt32LittleEndian(header[18..]) != page) return null;
            uint pageSerial = BinaryPrimitives.ReadUInt32LittleEndian(header[14..]);
            if (page == 0) serial = pageSerial;
            if (pageSerial != serial) return null;
            var sizes = laces[..header[26]];
            if (input.Position-offset > limit-sizes.Length || !AudioProof.TryReadExactly(input,sizes)) return null;
            int dataLength = 0;
            foreach (byte size in sizes) dataLength += size;
            if (input.Position-offset > limit-dataLength) return null;
            input.Position += dataLength;
            if ((header[5] & 4) != 0) return input.Position-offset;
        }
        return null;
    }
}

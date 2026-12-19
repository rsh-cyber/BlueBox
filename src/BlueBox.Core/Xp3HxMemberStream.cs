using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;

namespace BlueBox.Core;

public static partial class Xp3Archive
{
    internal sealed record HxStreamResult(string Status, long Bytes, uint Adler32, string Sha256, byte[] Header);
    private const int HxBufferBytes = 64 * 1024;

    // Reuse the same bounded reader and verifier. An existing staged member is always plaintext.
    internal static HxStreamResult RehashHxMember(Stream input, long expectedLength, uint expectedAdler,
        CancellationToken token = default, Action<long>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        if (input.Length != expectedLength) return new("truncated", 0, 0, "", []);
        var plain = new Entry("", expectedAdler, expectedLength, expectedLength,
            [new(false, 0, expectedLength, expectedLength)]);
        return StreamHxMember(input, Stream.Null, plain, null, null, 0, token, progress);
    }

    // The caller owns the archive handle and the unpublished .part file. Only "verified" may be published.
    internal static HxStreamResult StreamHxMember(Stream input, Stream output, Entry member,
        Xp3Hxv4CompatProfile? profile, Xp3Hxv4Compat.Mapping? map, int flag,
        CancellationToken token = default, Action<long>? progress = null)
    {
        long total = 0;
        HxStreamResult Fail(string status) => new(status, total, 0, "", []);
        token.ThrowIfCancellationRequested();
        if (member.Protected && (map is null || profile is null)) return Fail("unresolved-mapping");
        try
        {
            // Subtract instead of summing untrusted lengths. No write before the aggregate bounds are known.
            long plain = member.Plain, stored = member.Stored, archiveLength = input.Length;
            if (plain < 0 || stored < 0) return Fail("truncated");
            foreach (var segment in member.Segments)
            {
                token.ThrowIfCancellationRequested();
                if (segment.Position < 0 || segment.Plain < 0 || segment.Stored < 0 ||
                    segment.Plain > plain || segment.Stored > stored ||
                    segment.Stored > archiveLength - segment.Position ||
                    (segment.Packed ? segment.Stored < 8 : segment.Plain != segment.Stored))
                    return Fail("truncated");
                plain -= segment.Plain;
                stored -= segment.Stored;
            }
            if (plain != 0 || stored != 0) return Fail("truncated");

            var drip = member.Protected ? profile!.Prepare(map!.Key, flag) : null;
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var adler = new Adler();
            byte[] header = new byte[(int)Math.Min(64, member.Plain)];
            byte[] buffer = ArrayPool<byte>.Shared.Rent(HxBufferBytes);
            try
            {
                foreach (var segment in member.Segments)
                {
                    token.ThrowIfCancellationRequested();
                    input.Position = segment.Position;
                    using var frame = segment.Packed ? new HxFrame(input, segment.Stored, token) : null;
                    using var zip = frame is null ? null : new ZLibStream(frame, CompressionMode.Decompress);
                    Stream source = zip ?? input;
                    for (long left = segment.Plain; left > 0;)
                    {
                        token.ThrowIfCancellationRequested();
                        int count = source.Read(buffer, 0, (int)Math.Min(left, HxBufferBytes));
                        if (count == 0) return Fail("truncated");
                        Span<byte> bytes = buffer.AsSpan(0, count);
                        drip?.ApplyChunk(bytes, total);
                        if (total < header.Length)
                            bytes[..Math.Min(count, header.Length - (int)total)].CopyTo(header.AsSpan((int)total));
                        adler.Add(bytes);
                        sha.AppendData(bytes);
                        token.ThrowIfCancellationRequested();
                        output.Write(bytes);
                        total += count;
                        left -= count;
                        progress?.Invoke(total);
                    }
                    token.ThrowIfCancellationRequested();
                    // Force zlib to consume & check its trailer, and reject expansion even one byte over budget.
                    if (zip is not null && (zip.ReadByte() != -1 || frame!.Remaining != 0))
                        return Fail("corrupt-segment");
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
            token.ThrowIfCancellationRequested();
            if (total != member.Plain) return Fail("truncated");
            bool matches = adler.Value == member.Hash;
            return new(matches ? "verified" : "adler-mismatch", total, adler.Value,
                Convert.ToHexString(sha.GetHashAndReset()), matches ? header : []);
        }
        catch (EndOfStreamException) { return Fail("truncated"); }
        catch (InvalidDataException) { return Fail("corrupt-segment"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Fail("io-error"); }
    }

    // ZLibStream can read ahead. Return the last byte in a separate read so an early end cannot
    // hide trailing input. A request beyond the boundary is a truncated frame, never a normal EOF.
    private sealed class HxFrame(Stream input, long size, CancellationToken token) : Stream
    {
        public long Remaining { get; private set; } = size;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(Span<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            if (buffer.IsEmpty) return 0;
            if (Remaining == 0) throw new EndOfStreamException();
            long limit = Remaining == 1 ? 1 : Remaining - 1;
            int count = input.Read(buffer[..(int)Math.Min(buffer.Length, limit)]);
            if (count == 0) throw new EndOfStreamException();
            Remaining -= count;
            return count;
        }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

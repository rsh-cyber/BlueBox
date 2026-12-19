using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using BlueBox.Core;
using static BlueBox.Core.Xp3Archive;
using static Task029CliTests;

internal static class TopicCExtractStreamTests
{
    private const int Block = 64 * 1024;
    private const ulong Key = 0x55FFC6D391FFFA88UL;

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-084 Drip both modes, header, split and arbitrary chunk boundaries equal the C-04 arithmetic oracle", Drip);
        test("TASK-084 sparse Drip bytes at 65535 and 65536, zero mask and 64-bit offsets", Sparse);
        test("TASK-084 mixed stored/zlib segments and rehash verify header, length, Adler and SHA", Segments);
        test("TASK-084 truncated, corrupt, padded, overexpanded and overflowing segments fail closed", Corrupt);
        test("TASK-084 mid-frame cancellation, no unauthorized transform, no temporary success", Cancel);
        test("TASK-084 40 MiB compressed member uses bounded managed memory", () => Large(root));
    }

    private static Xp3Hxv4CompatProfile Profile(uint split)
    {
        var json = JsonNode.Parse(TopicCDripTests.CreateJson())!;
        json["holder_words"]![4] = 0;
        json["holder_words"]![5] = split;
        return Xp3CoCompatProfile.Parse(JsonSerializer.SerializeToUtf8Bytes(json), new string('A', 32),
            new string('B', 64), Xp3CoCompatProfile.External);
    }

    // Independent of the production chunk implementation. The synthetic C-04 lanes reduce to seed XOR lane.
    private static void Reference(Span<byte> bytes, int mode, uint split)
    {
        static ulong Lane(uint word)
        {
            uint value = (word >> 7) ^ (word & 127);
            return ((ulong)~value << 32) | value;
        }
        ulong key = mode == 0 ? Key ^ 0x51938178A5C30670UL : Key;
        ulong prefix = ~Lane(~(uint)key);
        Span<byte> header = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(header, prefix);
        BinaryPrimitives.WriteUInt64BigEndian(header[8..], ~Lane((uint)prefix));
        ulong first = Lane((uint)key), second = Lane((uint)(key >> 32));
        for (int i = 0; i < bytes.Length; i++)
        {
            if (i < 16) bytes[i] ^= header[i];
            ulong lane = i < split ? first : second;
            bytes[i] ^= (byte)lane == 0 ? (byte)0xA5 : (byte)lane;
            int a = (ushort)(lane >> 48), b = (ushort)(lane >> 32);
            if (i == a) bytes[i] ^= (byte)(lane >> 8);
            if (i == (b == a ? b + 1 : b)) bytes[i] ^= (byte)(lane >> 16);
        }
    }

    private static void Drip()
    {
        var random = new Random(84);
        foreach (uint split in new uint[] { 0, 1, 8, 23, Block - 1, Block, Block + 1, uint.MaxValue })
        {
            var profile = Profile(split);
            foreach (int mode in new[] { 0, 1 })
            {
                var prepared = profile.Prepare(Key, mode);
                foreach (int size in new[] { 0, 1, 15, 16, 17, Block, 2 * Block + 37 })
                {
                    byte[] original = new byte[size];
                    random.NextBytes(original);
                    byte[] expected = original.ToArray(), actual = original.ToArray();
                    Reference(expected, mode, split);
                    profile.Transform(original, Key, mode);
                    int cursor = 0;
                    foreach (int boundary in new[] { 0, 3, 7, 15, 17, 32, 33, Block - 1, Block + 1, size })
                    {
                        int end = Math.Min(size, boundary);
                        prepared.ApplyChunk(actual.AsSpan(cursor, end - cursor), cursor);
                        cursor = end;
                    }
                    Require(expected.SequenceEqual(actual) && expected.SequenceEqual(original),
                        $"C-04 oracle mismatch at split={split} mode={mode} length={size}.");
                }
            }
        }
    }

    private static void Sparse()
    {
        // Absolute sparse positions coincide at 65535. Carry the second patch into the next chunk.
        foreach (uint split in new uint[] { 0, Block - 1, Block, Block + 1 })
        {
            var transform = new Xp3DripProgram.ChunkTransform(new byte[16], split,
                0xFFFFFFFF00112200UL, 0xFFFFFFFF00334401UL);
            var edge = new byte[4];
            transform.ApplyChunk(edge.AsSpan(0, 2), Block - 2);
            transform.ApplyChunk(edge.AsSpan(2), Block);
            Require(edge[0] == (split > Block - 2 ? 0xA5 : 1) &&
                edge[1] == (split > Block - 1 ? 0xA5 ^ 0x22 : 1 ^ 0x44) &&
                edge[2] == (split > Block ? 0xA5 ^ 0x11 : 1 ^ 0x33) && edge[3] == 1,
                $"Sparse collision near split={split} crossed a chunk incorrectly.");
            var far = new byte[4];
            transform.ApplyChunk(far, (1L << 32) + Block - 2);
            Require(far.All(b => b == 1), "Long member offset wrapped into the prefix.");
        }
    }

    private static void Segments()
    {
        uint adler = MappedPayload.Adler([]);
        using var empty = new MemoryStream();
        Require(StreamHxMember(empty, Stream.Null, new("empty", adler, 0, 0, []), null, null, 0).Status == "verified",
            "Empty member rejected.");
        var profile = Profile(Block + 1);
        var map = new Xp3Hxv4Compat.Mapping(0, 17, "", "", Key);
        byte[] plain = new byte[3 * Block + 9];
        new Random(5).NextBytes(plain);
        foreach (int mode in new[] { -1, 0, 1 })
        {
            byte[] bytes = plain.ToArray();
            if (mode >= 0) Reference(bytes, mode, Block + 1);
            using var archive = new MemoryStream();
            var pieces = new List<Segment>();
            int cursor = 0;
            foreach (int count in new[] { 3, Block - 8, 2 * Block + 9, 5 })
            {
                archive.WriteByte(0xFC);
                long start = archive.Position;
                bool packed = pieces.Count is 0 or 2;
                if (packed)
                {
                    using var zip = new ZLibStream(archive, CompressionLevel.Fastest, leaveOpen: true);
                    zip.Write(bytes, cursor, count);
                }
                else archive.Write(bytes, cursor, count);
                pieces.Add(new(packed, start, count, archive.Position - start));
                cursor += count;
            }
            var member = new Entry("member", MappedPayload.Adler(plain), plain.Length, pieces.Sum(p => p.Stored),
                pieces.ToArray(), Protected: mode >= 0);
            using var output = new MemoryStream();
            var result = StreamHxMember(archive, output, member, profile, map, mode);
            Require(result.Status == "verified" && result.Bytes == plain.Length && output.ToArray().SequenceEqual(plain) &&
                result.Sha256 == Convert.ToHexString(SHA256.HashData(plain)) && result.Adler32 == member.Hash &&
                result.Header.SequenceEqual(plain[..64]), $"Segment mismatch, mode={mode}, status={result.Status}.");
            var existing = RehashHxMember(output, member.Plain, member.Hash);
            Require(existing.Status == "verified" && existing.Sha256 == result.Sha256 &&
                existing.Header.SequenceEqual(result.Header), "Resume evidence differs from extraction.");
            output.WriteByte(0);
            Require(RehashHxMember(output, member.Plain, member.Hash).Status == "truncated", "Padded output reused.");
        }
    }

    private static void Corrupt()
    {
        byte[] plain = new byte[Block + 5];
        using var frame = new MemoryStream();
        using (var zip = new ZLibStream(frame, CompressionLevel.Fastest, leaveOpen: true)) zip.Write(plain);
        byte[] payload = frame.ToArray();
        var entry = new Entry("packed", MappedPayload.Adler(plain), plain.Length, payload.Length,
            [new(true, 0, plain.Length, payload.Length)]);
        void CheckFrame(string status, byte[] data, Entry target)
        {
            using var input = new MemoryStream(data);
            using var output = new MemoryStream();
            var result = StreamHxMember(input, output, target, null, null, 0);
            Require(result.Status == status && result.Header.Length == 0 && output.Length <= target.Plain,
                $"Expected {status}, got {result.Status} with {output.Length} output bytes.");
        }
        Entry Changed(long plainBytes, long storedBytes) => entry with { Plain = plainBytes, Stored = storedBytes,
            Segments = [new(true, 0, plainBytes, storedBytes)] };
        CheckFrame("truncated", payload[..^1], entry);
        CheckFrame("truncated", payload[..^1], Changed(plain.Length, payload.Length - 1));
        CheckFrame("truncated", payload, Changed(plain.Length + 1, payload.Length));
        CheckFrame("truncated", payload, entry with { Plain = long.MaxValue });
        CheckFrame("truncated", payload, entry with { Segments = [entry.Segments[0] with { Position = long.MaxValue }] });
        CheckFrame("corrupt-segment", payload, Changed(1, payload.Length));
        CheckFrame("corrupt-segment", [.. payload, 0], Changed(plain.Length, payload.Length + 1));
        CheckFrame("adler-mismatch", payload, entry with { Hash = entry.Hash ^ 1 });
        CheckFrame("unresolved-mapping", payload, entry with { Protected = true });
        payload[^1] ^= 1;
        CheckFrame("corrupt-segment", payload, entry);
    }

    private static void Cancel()
    {
        using var input = new MemoryStream(new byte[2 * Block]);
        using var output = new MemoryStream();
        using var stop = new CancellationTokenSource();
        var entry = new Entry("cancel", 1, input.Length, input.Length, [new(false, 0, input.Length, input.Length)]);
        try
        {
            StreamHxMember(input, output, entry, null, null, 0, stop.Token, _ => stop.Cancel());
            throw new InvalidDataException("Mid-member cancellation ignored.");
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == stop.Token)
        {
            Require(output.Length == Block && input.Position == Block, "Read or write continued after cancellation.");
        }
    }

    private static void Large(string root)
    {
        const int Size = 40 * 1024 * 1024;
        byte[] zeros = new byte[Block];
        using var source = new MemoryStream();
        using var expected = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var zip = new ZLibStream(source, CompressionLevel.Fastest, leaveOpen: true))
            for (int i = 0; i < Size; i += Block) { zip.Write(zeros); expected.AppendData(zeros); }
        var member = new Entry("large", ((uint)(Size % 65521) << 16) | 1, Size, source.Length,
            [new(true, 0, Size, source.Length)]);
        long start = GC.GetTotalMemory(false), peak = start, previous = 0, maxChunk = 0;
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        var result = StreamHxMember(source, Stream.Null, member, null, null, 0, progress: total =>
        {
            peak = Math.Max(peak, GC.GetTotalMemory(false));
            maxChunk = Math.Max(maxChunk, total - previous);
            previous = total;
        });
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        DataJson.Save(Path.Combine(root, "stream-memory.json"), new { plain = Size, stored = source.Length,
            result.Status, result.Bytes, result.Sha256, maxChunk, threadAllocated = allocated,
            initialManaged = start, peakManaged = peak, managedGrowth = peak - start });
        Require(result.Status == "verified" && result.Bytes == Size && previous == Size && maxChunk <= Block &&
            result.Sha256 == Convert.ToHexString(expected.GetHashAndReset()) && allocated < Size / 8 &&
            peak - start < Size / 4, $"Large stream failed: {result.Status}, allocated={allocated}, growth={peak - start}.");
    }
}

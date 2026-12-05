using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using BlueBox.Core;

internal static class Task049UnityLargeBlockTests
{
    private const int LargeLength = 128 * 1024 * 1024 + 64;
    private const int OversizeLength = 256 * 1024 * 1024 + 64;
    private sealed record Block(byte[] Bytes, int Expanded, int Codec);
    private sealed record Member(string Name, long Offset, long Length);

    // liblzma LZMA1 blocks (properties followed by the range stream), deflated for a compact fixture.
    // Their decoded bytes are "unity-head", enough 'Z' bytes to reach the specified size, and "early-tail-late-tail".
    private const string LargeBlock =
        "eNrtzVtLUwEAwPEjpjTKy3BCdlQUna4poz2Y5BWd2oOUtIV4mmIOHRTRBTXFu4iC7EFnBWJPCoIuF50HXzTDYKAgU0ZkJagP" +
        "KssX0cQ4onn6HMH/9wV+NYJwSRBy3g06SvOOmg1pISajftz8ZrpCkyc2Voq+cv3axK+g5olqKdH+bvRqbz/2xbekZsh/hyz+" +
        "UI+c/Weh1N71vUtMlwaux8p1n0bjjEXLgtlwsBzbJn3deDCVUCtmjroKY6wlWQZn86ocTEuZUsJdP0+61yPEws6W93265GeB" +
        "b23HBTqb49WMtLtnD7t8urThPT+zZjT5E+1JxaebtnzlRr0mt2fF+HR7NvfQt2Cq9UQVlDuLh2Mi1ejXystWSbniV98ayqKm" +
        "zzu2zsZumioXh/qP+3oXG3x6m3LivmUOm/x48PzLi7t3rgbcWo/3UcLcqpx+rVoa2Hdaqz7vU1NTU1NTU1NTU1NTU1NTU1NT" +
        "U1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NT/0/1xb2I0A/RI8p8pGPH0m69" +
        "794NOh+6slX1R4cg/AM/7pA9";

    private const string OversizeBlock =
        "eNrtzVtLUwEAwPFjajgy11BBPRqKbc4pwz3YTVPy+iAhbCEdllhiAy94wbwgORVRCB/MGwz1RUGYs0HnoRfRMhgkxBQVDSWr" +
        "h0R9ES8oR2acnvsO/98X+JULQoggPJx4W1mYfdJiNASZTfopy+hsqSZbbC4TfSX61emDfU2Nml+gO2326h5U++Lb7qTJfwfz" +
        "/cEe+d7FYqHd+d0ppkj9cdHyywVXrOnxsmAxHi1Hd0gbO0/dCRViumsgN9JakGl0tKzI+4Zkt3J9YPu8a+ummNvZNtcblVS/" +
        "ttlxlhNlq2x9L/3Zs4eGXX7d8V4FrGmv/bftiXmXu7ZHSmqVJqv7m6nu18esY9+iucKjzSlx5L2LjFBvjShN7ZJyw6+OGYu0" +
        "s1dvfgbGM8xlS4N9Z709S698eptyPnTXEjrz4ajhS+OT4vC1IZ3H+yJhfkVOiXku9R86rM8+HVJTU1NTU1NTU1NTU1NTU1NT" +
        "U1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NT" +
        "U1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NTU1NT/1e71w2dm8Pa1vSAq+d3" +
        "6Y/J+Wsbtd33g1X1s1MQ/gFxcvsY";

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-049 UnityFS reuses a large LZMA block and deletes its temporary file on cancellation", () =>
            WithScratch(root, "reuse", (path, temp) =>
            {
                var packed = UnpackFixture(LargeBlock);
                long packedStart = WriteBundle(path, LargeLength, packed);
                using var cancellation = new CancellationTokenSource();
                string rejected = "";
                using var entries = LegacyArchives.Read(path, UnityGame.Bundle, cancellation.Token,
                    (_, _, reason) => rejected = reason).GetEnumerator();
                AssertMember(entries, "start.bin", "unity-head"u8);

                // A separate Windows file handle blocks reads through the archive's original handle.
                using (var guard = File.OpenRead(path))
                {
                    guard.Lock(packedStart, packed.Length);
                    AssertMember(entries, "cross.bin", "late-tail-end"u8, () => rejected);
                }

                string spool = Directory.GetFiles(temp).Single();
                Check(new FileInfo(spool).Length == LargeLength, "Expected one bounded decoded block in temporary storage.");
                cancellation.Cancel();
                try
                {
                    entries.MoveNext();
                    throw new InvalidOperationException("Cancelled UnityFS enumeration continued.");
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                Check(!File.Exists(spool), "The temporary block survived cancelled enumeration.");
            }));

        test("TASK-049 UnityFS reads an oversized LZMA prefix without allocating a temporary block", () =>
            WithScratch(root, "oversize", (path, temp) =>
            {
                WriteBundle(path, OversizeLength, UnpackFixture(OversizeBlock));
                using var entries = LegacyArchives.Read(path, UnityGame.Bundle, CancellationToken.None, null).GetEnumerator();
                AssertMember(entries, "start.bin", "unity-head"u8);
                Check(!Directory.EnumerateFiles(temp).Any(), "An oversized block consumed temporary storage.");
            }));

        test("TASK-049 UnityFS preserves readable LZMA prefixes and rejects a truncated tail", () =>
            WithScratch(root, "truncated", (path, temp) =>
            {
                WriteBundle(path, LargeLength, UnpackFixture(LargeBlock)[..32]);
                var rejected = new List<string>();
                using var entries = LegacyArchives.Read(path, UnityGame.Bundle, CancellationToken.None,
                    (_, name, _) => rejected.Add(name)).GetEnumerator();
                AssertMember(entries, "start.bin", "unity-head"u8);
                Check(!entries.MoveNext() && rejected.SequenceEqual(["cross.bin", "tail.bin"]),
                    "Truncated UnityFS data was accepted as complete.");
                Check(!Directory.EnumerateFiles(temp).Any(), "A failed temporary block survived decoding.");
            }));

        test("TASK-049 UnityFS cancels streamed LZMA decoding between bounded writes", () =>
        {
            using var packed = new MemoryStream(UnpackFixture(LargeBlock));
            using var cancellation = new CancellationTokenSource();
            using var destination = new CancelAfterWrite(cancellation);
            try
            {
                UnityFsLzma.DecodeTo(packed, LargeLength, destination, cancellation.Token);
                throw new InvalidOperationException("Streamed LZMA decoding ignored cancellation during output.");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            Check(destination.Length is > 0 and <= 65536, "LZMA output exceeded one write chunk after cancellation.");
        });

        test("TASK-049 UnityFS script indexing releases its temporary block on normal return", () =>
            WithScratch(root, "script-index", (path, temp) =>
            {
                byte[] prefix = EmptySerializedPrefix(out int length);
                // The completed metadata read includes padding from the large LZMA block.
                WriteBundle(path, [new(prefix, prefix.Length, 0), new(UnpackFixture(LargeBlock), LargeLength, 1)],
                    [new("empty.assets", 0, length)]);
                Check(LegacyArchives.UnityAssetsHeader(prefix, length), "Fixture is missing a valid SerializedFile header.");
                using var source = File.OpenRead(path);
                var index = LegacyArchives.IndexUnityScriptObjects(source, Path.GetDirectoryName(path)!, CancellationToken.None);
                Check(index.Count == 0, "The empty SerializedFile yielded Unity script objects.");
                Check(!Directory.EnumerateFiles(temp).Any(), "UnityFS script indexing left a temporary block open.");
            }));

        test("TASK-049 UnityFS rejects a cold invalid SerializedFile header without warming a temporary block", () =>
            WithScratch(root, "cold-header", (path, temp) =>
            {
                WriteBundle(path, [new(UnpackFixture(LargeBlock), LargeLength, 1), new("-end"u8.ToArray(), 4, 0)],
                    [new("stored.bin", LargeLength, 4), new("unrecognized.bin", 0, 48)]);
                using var entries = LegacyArchives.Read(path, UnityGame.Bundle, CancellationToken.None, null).GetEnumerator();
                AssertMember(entries, "stored.bin", "-end"u8);
                Check(!Directory.EnumerateFiles(temp).Any(), "A header probe warmed a temporary block before any LZMA member was requested.");
            }));
    }

    private sealed class CancelAfterWrite(CancellationTokenSource cancellation) : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            base.Write(buffer);
            cancellation.Cancel();
        }
    }

    private static void WithScratch(string root, string name, Action<string, string> run)
    {
        string dir = Path.Combine(root, "task049-unityfs", name);
        string temp = Directory.CreateDirectory(Path.Combine(dir, "tmp")).FullName;
        string? oldTemp = Environment.GetEnvironmentVariable("TEMP");
        string? oldTmp = Environment.GetEnvironmentVariable("TMP");
        try
        {
            Environment.SetEnvironmentVariable("TEMP", temp);
            Environment.SetEnvironmentVariable("TMP", temp);
            run(Path.Combine(dir, "members.bundle"), temp);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TEMP", oldTemp);
            Environment.SetEnvironmentVariable("TMP", oldTmp);
        }
    }

    private static void AssertMember(IEnumerator<ResourceSlice> entries, string name, ReadOnlySpan<byte> bytes, Func<string>? rejected = null)
    {
        bool read = entries.MoveNext();
        Check(read && entries.Current.Name == name && entries.Current.Decoded is { } data && data.AsSpan().SequenceEqual(bytes),
            $"UnityFS did not provide the expected {name} bytes. {rejected?.Invoke()}");
    }

    private static byte[] UnpackFixture(string encoded)
    {
        using var input = new MemoryStream(Convert.FromBase64String(encoded));
        using var deflate = new ZLibStream(input, CompressionMode.Decompress);
        using var packed = new MemoryStream();
        deflate.CopyTo(packed);
        return packed.ToArray();
    }

    private static byte[] EmptySerializedPrefix(out int length)
    {
        using var file = new MemoryStream();
        const int headerSize = 20;
        file.Write(new byte[headerSize]);
        using var metadata = new BinaryWriter(file, Encoding.UTF8, leaveOpen: true);
        metadata.Write("2019.4.20f1\0"u8);
        metadata.Write(5); // platform
        metadata.Write(false); // no embedded type tree
        metadata.Write(0); // types
        metadata.Write(0); // objects
        metadata.Write(0); // script references
        metadata.Write(0); // externals
        metadata.Write((byte)0); // user information
        int metaSize = (int)file.Length - headerSize;
        length = (int)file.Length + 16;
        file.Position = 0;
        WriteBigEndian(file, metaSize, 4);
        WriteBigEndian(file, length, 4);
        WriteBigEndian(file, 17, 4);
        WriteBigEndian(file, length, 4);
        return file.ToArray();
    }

    private static long WriteBundle(string path, int expanded, byte[] packed) => WriteBundle(path,
        [new(packed, expanded, 1), new("-end"u8.ToArray(), 4, 0)],
        [new("start.bin", 0, 10), new("cross.bin", expanded - 9, 13), new("tail.bin", expanded - 20, 10)]);

    private static long WriteBundle(string path, Block[] blocks, Member[] members)
    {
        using var table = new MemoryStream();
        table.Write(new byte[16]);
        WriteBigEndian(table, blocks.Length, 4);
        foreach (var block in blocks)
        {
            WriteBigEndian(table, block.Expanded, 4);
            WriteBigEndian(table, block.Bytes.Length, 4);
            WriteBigEndian(table, block.Codec, 2);
        }
        WriteBigEndian(table, members.Length, 4);
        foreach (var member in members)
        {
            WriteBigEndian(table, member.Offset, 8);
            WriteBigEndian(table, member.Length, 8);
            WriteBigEndian(table, 0, 4);
            table.Write(Encoding.UTF8.GetBytes(member.Name));
            table.WriteByte(0);
        }

        using var file = File.Create(path);
        file.Write("UnityFS\0"u8);
        WriteBigEndian(file, 6, 4);
        file.Write("5.x.x\0"u8);
        file.Write("2019.4.20f1\0"u8);
        const int remainingHeader = 8 + 4 + 4 + 4;
        long packedStart = file.Position + remainingHeader + table.Length;
        WriteBigEndian(file, packedStart + blocks.Sum(block => (long)block.Bytes.Length), 8);
        WriteBigEndian(file, table.Length, 4);
        WriteBigEndian(file, table.Length, 4);
        WriteBigEndian(file, 0x40, 4);
        table.WriteTo(file);
        foreach (var block in blocks) file.Write(block.Bytes);
        return packedStart;
    }

    private static void WriteBigEndian(Stream stream, long value, int size)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        stream.Write(bytes[^size..]);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

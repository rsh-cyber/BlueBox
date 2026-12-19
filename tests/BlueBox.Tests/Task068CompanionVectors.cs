using System.Buffers.Binary;
using System.IO;
using System.Text;
using BlueBox.Core;
using static BlueBox.Core.Xp3ClassicKind;
using static BlueBox.Core.Xp3ClassicCompanions;

internal static class Task068CompanionVectors
{
    private const uint Hash = 0x12345678;
    private static readonly byte[] Table = "\"\r\n0x12345678,2\r\n0x00000001,3\r\n0x00000002,1\r\n0x00000003,0\r\n"u8.ToArray();

    internal static void Run(Action<string, Action> test)
    {
        test("TASK-068 companion keystreams, default and per-hash boundaries", () =>
        {
            Vector(ChainReactionCrypt, "785736117C533215", 512, 2);
            Vector(HachukanoCrypt, "785736117C533215", 512, 512);
            Vector(ChocolatCrypt, "785736117C533215", 256, 599);
            Vector(XanaduCrypt, "87A8C9EE83ACCDEA", 256, 599);
            Vector(SisMikoCrypt, "CBED87A9CBED87A9", 256, 599);
            Vector(RhapsodyCrypt, "78563412B2A91D6E00C8400078563412", 599, 599);
            Vector(PureMoreCrypt, "0000000000000000", 0, 0);
            var h = Bind(P(HachukanoCrypt), (_, _) => Table, Missing);
            Check(Limit(h, 1) == 599 && Limit(h, 2) == 256 && Limit(h, 3) == 0);
            Check(!Bind(h, Missing, Missing).HasCompanion);
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            try
            {
                Decrypt(h, 1, 0, new byte[131072], canceled.Token);
                throw new InvalidDataException("Companion payload ignored cancellation.");
            }
            catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }
        });

        test("TASK-068 DPDC/SZLC/ELRC list, precedence, truncation and expansion bounds", () =>
        {
            var literals = Table.Chunk(8).SelectMany(group => new byte[] { 255 }.Concat(group)).ToArray();
            byte[] szlc = Wrap("SZLC", literals, Table.Length);
            byte[] elrc = Wrap("ELRC", szlc, szlc.Length, minimum: 512);
            byte[] packed = Wrap("DPDC", Dpd(elrc), elrc.Length);
            var h = Bind(P(XanaduCrypt), (_, _) => throw new InvalidDataException(),
                (name, _) => name == "list2.txt" ? packed : null);
            Check(h.HasCompanion && h.Thresholds?.Count == 4 && Limit(h, Hash) == 599);
            byte[][] invalid = [packed[..^1], new byte[MaxBytes + 1], new byte[60],
                Wrap("ELRC", [1, 1, 255], 12, 2), Wrap("ELRC", [7, 7, 12], 1, 2),
                Wrap("SZLC", [0, 0], 12), Wrap("SZLC", [1, 2], MaxBytes + 1),
                [.. Table, .. "0x87654321,4294967296\r\n"u8], [.. Table, .. "0x12345678,3\r\n"u8]];
            Check(Bind(h, (_, _) => [.. Table, .. "0x12345678,2\r\n"u8], Missing).HasCompanion);
            foreach (byte[] bytes in invalid)
                Check(!Bind(h, (_, _) => bytes, Missing).HasCompanion);
            foreach (string name in new[] { "../list.bin", @"..\list.bin", @"C:\list.bin", "list.bin:stream", "list.bin." })
                Check(!Valid(P(ChainReactionCrypt) with { ListBin = name }));
        });

        test("TASK-068 PureMore SHA256 layer names and Rhapsody binary name records", () =>
        {
            var pure = Bind(P(PureMoreCrypt), (_, _) => "tree.tlg,\n"u8.ToArray(), Missing);
            byte[] expected = Convert.FromHexString("DAA97DFD4002084DC66C8B94F594B2520B0D0E28BF6D5DF29B99541974754AA2");
            string stored = new string(expected.Select(b => (char)(0x4E00 + b)).ToArray()) + ".tlg";
            Check(MapName(pure, stored) == "tree.tlg" && MapName(pure, "example.tlg") == "example.tlg");
            Check(!Valid(pure with { CharMap = new string('a', 256) }));
            var r = Bind(P(RhapsodyCrypt), (_, _) => "bg/test.png\n"u8.ToArray(), Missing);
            byte[] record = Convert.FromHexString("3412CDABC5654A9D415448AA");
            Check(RhapsodyName(record) == "368777F1.png" && RhapsodyName(record, r) == "bg/test.png");
            Check(RhapsodyName(record[..11], r) == null && RhapsodyName(new byte[12]) == null);
            foreach (var extension in new[] { ".png", ".map", ".asd", ".tjs", ".txt", ".ks", ".wav", ".jpg", ".ogg", ".tft", ".cur" })
            {
                var field = new byte[12];
                BinaryPrimitives.WriteUInt32LittleEndian(field.AsSpan(8), NameHash(extension));
                Check(RhapsodyName(field) == "00000000" + extension);
            }
            foreach (byte[] bad in new byte[][] { [0xff], "../test.png\n"u8.ToArray(), "d:/test.png"u8.ToArray(),
                         [.. "test.png\n"u8, .. new byte[2049]] })
                Check(!Bind(r, (_, _) => bad, Missing).HasCompanion);
        });
    }

    private static Xp3ClassicParameters P(Xp3ClassicKind kind) => new()
    {
        Kind = kind, Titles = ["fixture"], FileListName = kind is PureMoreCrypt or RhapsodyCrypt ? "names.lst" : null,
        CharMap = kind == PureMoreCrypt ? new string(Enumerable.Range(0x4e00, 256).Select(c => (char)c).ToArray()) : null,
        LayerNameSuffix = kind == PureMoreCrypt ? "#layer" : null
    };

    private static void Vector(Xp3ClassicKind kind, string prefix, int fallback, int limit)
    {
        var p = P(kind);
        var bytes = new byte[599];
        Decrypt(p, Hash, 0, bytes);
        Check(bytes.AsSpan().StartsWith(Convert.FromHexString(prefix)) && Limit(p, Hash) == fallback);
        if (kind is not (PureMoreCrypt or RhapsodyCrypt)) p = Bind(p, (_, _) => Table, Missing);
        Check(Limit(p, Hash) == limit);
        byte[] full = new byte[599], split = new byte[599];
        Decrypt(p, Hash, 0, full);
        Decrypt(p, Hash, 0, split.AsSpan(0, 253));
        Decrypt(p, Hash, 253, split.AsSpan(253));
        Check(full.AsSpan().SequenceEqual(split));
    }

    private static int Limit(Xp3ClassicParameters p, uint hash)
    {
        byte[] bytes = new byte[599];
        Decrypt(p, hash, 0, bytes);
        return Array.FindLastIndex(bytes, b => b != 0) + 1;
    }

    private static byte[]? Missing(string _, int __) => null;

    private static void Check(bool ok, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!ok) throw new InvalidDataException($"Companion vector failed at line {line}.");
    }

    private static byte[] Wrap(string tag, byte[] data, int size, int minimum = 0)
    {
        var header = new byte[48];
        Encoding.ASCII.GetBytes(tag, header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), size);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(28), minimum);
        return [.. Dpd(header), .. data];
    }

    private static byte[] Dpd(byte[] clear)
    {
        byte[] packed = clear.ToArray();
        int last = (clear.Length & ~3) - 4;
        for (int i = 0; i < 4; i++) packed[last + i] ^= clear[i];
        for (int i = last - 1; i >= 0; i--) packed[i] ^= packed[i + 4];
        return packed;
    }
}

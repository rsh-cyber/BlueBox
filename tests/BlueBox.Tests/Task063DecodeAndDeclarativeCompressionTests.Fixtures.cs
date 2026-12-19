using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static partial class Task063DecodeAndDeclarativeCompressionTests
{
    private static void RunDeclarative(string root, Action<string, Action> test)
    {
        foreach (string codec in new[] { "lzss", "crilayla" })
            test("TASK-063 declarative " + codec + " reproduces and extracts a sealed shareable recipe", () =>
            {
                string home = Path.Combine(root, "task063-recipe-" + codec);
                string game = Path.Combine(home, "game");
                string staging = Path.Combine(home, "staging");
                string portable = Path.Combine(home, "portable");
                string project = Path.Combine(home, "project");
                byte[] data = codec == "crilayla" ? Wave() : Png();
                string name = codec == "crilayla" ? "witness.wav" : "witness.png";
                byte[] packed = CompressFixture(codec, data);
                ApplyMask(packed);
                string source = WriteFixture(game, "source.bb63", Archive(name, packed, data.Length));
                _ = WriteFixture(staging, name, data);
                var proposal = new LocalEngineProposal
                {
                    Name = "Fixture " + codec, EngineId = "fixture-" + codec, ExecutionKind = "declarative-archive",
                    MagicHex = "54425833", Extensions = [".bb63"], Summary = "Fixed records with " + codec + " payloads.",
                    DeclarativeSpec = new()
                    {
                        Count = new() { Offset = 4, Width = 4 }, DirectoryOffset = 8, PayloadXorHex = "A72C51", Compression = codec,
                        Entries = new()
                        {
                            NameLength = 16, RecordSize = 28, Offset = new() { Offset = 16, Width = 4 },
                            StoredLength = new() { Offset = 20, Width = 4 }, ExpandedLength = new() { Offset = 24, Width = 4 }
                        }
                    }
                };
                RejectInvalid(() =>
                {
                    string invalid = WriteFixture(Path.Combine(home, "invalid"), "wrong.bb63", Archive(name, packed, data.Length - 1));
                    _ = LocalEngineArchiveReader.Read(invalid, Path.GetDirectoryName(invalid)!, proposal, default).Single();
                });
                var service = new AgentCommands(portable);
                Require(service.Ingest(staging, project, sourceRoot: game).ExitCode == 0, "Could not prepare immutable project evidence.");
                var store = new LocalEngineStore(portable);
                var draft = store.Propose(proposal, source, project);
                Require(draft.Verification.IndependentlyReproduced && draft.Verification.ValidAssets == 1,
                    "The archive payload was not independently replayed against the witness.");
                var record = store.ConfirmProposal(draft.Id);
                var envelope = TelemetrySanitizer.CreateLocalEngineRecipe(store, record.Id);
                byte[] serialized = TelemetrySanitizer.ValidateAndSerialize(envelope);
                var published = TelemetrySanitizer.ReadValidated(serialized);
                Require(published.Payload.GetProperty("declarativeSpec").GetProperty("compression").GetString() == codec &&
                    published.Payload.GetProperty("verification").GetProperty("independentlyReproduced").GetBoolean() &&
                    !Encoding.UTF8.GetString(serialized).Contains("sourcePackagePath", StringComparison.OrdinalIgnoreCase),
                    "The new codec failed sanitization or shared private source metadata.");

                var scan = JsonSerializer.SerializeToElement(service.Scan(game).Data, DataJson.LineOptions);
                Require(scan.GetProperty("resolutionTier").GetString() == "local-mechanical" &&
                    scan.GetProperty("localEngineMatches").GetArrayLength() == 1, "The confirmed reader did not route the scan.");
                string output = Path.Combine(home, "output");
                var result = service.ExtractAsync(game, output, compose: false, enableSemantic: false).GetAwaiter().GetResult();
                var asset = ProjectRepository.Open(output).Assets.Single(row => row.Name == name);
                Require(result.ExitCode == 0 && File.ReadAllBytes(asset.RawPath).SequenceEqual(data) &&
                    File.ReadAllBytes(source).SequenceEqual(Archive(name, packed, data.Length)),
                    "The extraction did not preserve the complete expanded bytes or changed the archive.");
            });
    }

    private static void RejectInvalid(Action read)
    {
        try { read(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("An inconsistent archive length was accepted.");
    }

    private static byte[] Archive(string name, byte[] packed, int expanded)
    {
        byte[] result = new byte[36 + packed.Length];
        "TBX3"u8.CopyTo(result);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), 1);
        Encoding.ASCII.GetBytes(name).CopyTo(result, 8);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(24), 36);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(28), packed.Length);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(32), expanded);
        packed.CopyTo(result, 36);
        return result;
    }

    private static (byte[] Data, int Width, int Height, byte[] Bgra) LegacyFixture(string tag)
    {
        if (tag == "GAL")
        {
            byte[] packed = LiveMakerImageTests.IndexedGal(0, 0, 0,
                CompressFixture("zlib", [1, 254, 255, 129, 254, 1, 255, 249]), []);
            return (packed, 3, 2, [17, 53, 91, 255, 247, 111, 31, 255, 9, 173, 235, 255,
                247, 111, 31, 255, 17, 53, 91, 255, 9, 173, 235, 255]);
        }
        if (tag == "GRD")
            return ([.. "CMP_"u8, 0, 0, 0, 0, 0, 0, 0, 0, .. CompressFixture("lzss", Bitmap())], 1, 1, [17, 55, 89, 255]);
        return ([1, 0, 1, 0, 24, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 19, 67, 123], 1, 1, [19, 67, 123, 255]);
    }

    private static byte[] Bitmap()
    {
        var bytes = new byte[58];
        "BM"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2), bytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(28), 24);
        bytes[54] = 17;
        bytes[55] = 55;
        bytes[56] = 89;
        return bytes;
    }

    private static byte[] Wave() => GameAudioPorts.MakeWave(new byte[264], 1, 8_000, 16);
    private static byte[] Png() => PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [23, 76, 111, 255] });

    private static byte[] Mgr(int frames)
    {
        byte[] bitmap = Bitmap();
        byte[] packed = [31, .. bitmap.AsSpan(0, 32), (byte)(bitmap.Length - 33), .. bitmap.AsSpan(32)];
        int start = frames == 1 ? 2 : 2 + frames * 4;
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write((ushort)frames);
        if (frames > 1)
            for (int frame = 0; frame < frames; frame++) writer.Write(start + frame * (8 + packed.Length));
        for (int frame = 0; frame < frames; frame++)
        {
            writer.Write(bitmap.Length);
            writer.Write(packed.Length);
            writer.Write(packed);
        }
        return output.ToArray();
    }

    private static byte[] Tiff(int pages)
    {
        const int rows = 10, ifd = 2 + rows * 12 + 4;
        int bits = 8 + pages * ifd, pixels = bits + 6;
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write("II*\0"u8);
        writer.Write(8);
        for (int page = 0; page < pages; page++)
        {
            writer.Write((ushort)rows);
            Field(256, 4, 1, 1);                     // ImageWidth
            Field(257, 4, 1, 1);                     // ImageLength
            Field(258, 3, 3, bits);                  // BitsPerSample
            Field(259, 3, 1, 1);                     // Compression: none
            Field(262, 3, 1, 2);                     // Photometric: RGB
            Field(273, 4, 1, pixels + 3 * page);     // StripOffsets
            Field(277, 3, 1, 3);                     // SamplesPerPixel
            Field(278, 4, 1, 1);                     // RowsPerStrip
            Field(279, 4, 1, 3);                     // StripByteCounts
            Field(284, 3, 1, 1);                     // PlanarConfiguration
            writer.Write(page + 1 < pages ? 8 + (page + 1) * ifd : 0);
        }
        for (int sample = 0; sample < 3; sample++) writer.Write((ushort)8);
        for (int page = 0; page < pages; page++) writer.Write(new byte[] { 89, 55, (byte)(17 + page) });
        return output.ToArray();

        void Field(ushort tag, ushort type, int count, int value)
        {
            writer.Write(tag);
            writer.Write(type);
            writer.Write(count);
            writer.Write(value);
        }
    }

    private static byte[] AnimatedYkg()
    {
        byte[] png = Png();
        int idatLength = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(33));
        using var animation = new MemoryStream();
        animation.Write(png, 0, 33);
        PgdPng.Chunk(animation, "acTL"u8, [0, 0, 0, 2, 0, 0, 0, 0]);
        byte[] frame = new byte[26];
        frame[7] = frame[11] = 1;
        frame[21] = 1;
        frame[23] = 10;
        PgdPng.Chunk(animation, "fcTL"u8, frame);
        animation.Write(png, 33, idatLength + 12);
        frame[3] = 1;
        PgdPng.Chunk(animation, "fcTL"u8, frame);
        PgdPng.Chunk(animation, "fdAT"u8, [0, 0, 0, 2, .. png.AsSpan(41, idatLength)]);
        PgdPng.Chunk(animation, "IEND"u8, []);
        byte[] ykg = new byte[64 + (int)animation.Length];
        "YKG000\0\0"u8.CopyTo(ykg);
        BinaryPrimitives.WriteInt32LittleEndian(ykg.AsSpan(40), 64);
        BinaryPrimitives.WriteInt32LittleEndian(ykg.AsSpan(44), (int)animation.Length);
        animation.GetBuffer().AsSpan(0, (int)animation.Length).CopyTo(ykg.AsSpan(64));
        return ykg;
    }

    internal static byte[] CompressFixture(string codec, byte[] data)
    {
        switch (codec)
        {
            case "zstd":
                using (var compressor = new ZstdSharp.Compressor()) return compressor.Wrap(data).ToArray();
            case "lz4":
                // Version 1, independent 64 KiB blocks, valid descriptor checksum and one uncompressed block.
                return [0x04, 0x22, 0x4d, 0x18, 0x60, 0x40, 0x82, (byte)data.Length, (byte)(data.Length >> 8), 0, 0x80,
                    .. data, 0, 0, 0, 0];
            case "lzss":
                using (var output = new MemoryStream())
                {
                    for (int at = 0; at < data.Length; at += 8)
                    {
                        int count = Math.Min(8, data.Length - at);
                        output.WriteByte((byte)((1 << count) - 1));
                        output.Write(data, at, count);
                    }
                    return output.ToArray();
                }
            case "crilayla":
                return CriFixture(data);
            default:
                using (var output = new MemoryStream())
                {
                    using (Stream zipper = codec == "zlib" ? new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true)
                        : new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true)) zipper.Write(data);
                    return output.ToArray();
                }
        }
    }

    private static byte[] CriFixture(byte[] data)
    {
        const int headerBytes = 256;
        int tail = data.Length - headerBytes;
        // A reverse bit stream of literals. Each starts with a zero flag followed by the original byte.
        byte[] bits = new byte[(tail * 9 + 7) / 8];
        int bit = 0;
        for (int at = data.Length - 1; at >= headerBytes; at--)
        {
            bit++;
            for (int k = 7; k >= 0; k--, bit++)
                bits[bit / 8] |= (byte)(((data[at] >> k) & 1) << (7 - bit % 8));
        }
        Array.Reverse(bits);
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write("CRILAYLA"u8);
        writer.Write(tail);
        writer.Write(bits.Length);
        writer.Write(bits);
        writer.Write(data.AsSpan(0, headerBytes));
        return output.ToArray();
    }

    private static void ApplyMask(Span<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i++) bytes[i] ^= Mask[i % Mask.Length];
    }

    private static string WriteFixture(string root, string name, byte[] bytes)
    {
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }
}

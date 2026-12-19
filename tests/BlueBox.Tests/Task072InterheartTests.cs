using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Tests;

internal static class Task072InterheartTests
{
    private const string Reader = "ArcFormats|GameRes.Formats.CandySoft.FpkOpener";
    private static readonly byte[] KgImage = Convert.FromHexString("4743474B0100010005000000000000009501015763");

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "task072-interheart")).FullName;
        test("TASK-072 GCGK is identified as Interheart KG and decoded to PNG", () =>
        {
            string path = Save(work, "kg", "portrait.kg", KgImage);
            Require(WrappedPictures.Candidate(KgImage, ".kg", KgImage.Length) == "KG", "GCGK did not select the Interheart decoder.");
            string output = Path.Combine(work, "portrait.png");
            AgentDecoder.Decode(path, output, "legacy:KG", default);
            CheckPng(output);

            var abogado = new byte[49];
            "KG\x01\x02"u8.CopyTo(abogado);
            abogado[4] = 2;
            abogado[6] = 1;
            Require(WrappedPictures.Candidate(abogado, ".kg", abogado.Length) == "KG/ABOGADO",
                "The distinct Abogado KG header no longer selects its decoder.");
        });

        foreach (int nameWidth in new[] { 16, 24 })
        {
            test($"TASK-072 plaintext FPK with {nameWidth}-byte names normalizes its paths", () =>
            {
                byte[] pathBytes = nameWidth == 16 ? "\\cg//one.kg. "u8.ToArray() : "/images//portrait.kg. "u8.ToArray();
                string expected = nameWidth == 16 ? "cg/one.kg" : "images/portrait.kg";
                string path = Save(work, $"plain-{nameWidth}", "image.fpk", Plain(nameWidth, pathBytes, KgImage));
                var candidate = ScanFpk(path);
                Require(candidate.PackageCoverage.Single(row => row.Source == "image.fpk").DirectoryEntries == 1,
                    "The plaintext FPK directory did not yield its member.");
                var member = CatalogArchives.Read(path, "FPK", default, null, candidate.Root).Single();
                Require(member.Name == expected && member.Length == KgImage.Length, "The plaintext FPK member name or size changed.");
            });
        }

        test("TASK-072 plaintext FPK with a padded wide index retains the complete KG name", () =>
        {
            const string name = "abcdefghijklmnop.kg";
            string path = Save(work, "plain-padded", "image.fpk", Plain(24, Encoding.ASCII.GetBytes(name), KgImage, padding: 4));
            var candidate = ScanFpk(path);
            var member = CatalogArchives.Read(path, "FPK", default, null, candidate.Root).Single();
            Require(member.Name == name, "The aligned FPK index truncated its 24-byte name.");

            const string shortName = "abcdefghijklmnop";
            var ambiguous = Plain(16, Encoding.ASCII.GetBytes(shortName), KgImage, padding: 12);
            "notes"u8.CopyTo(ambiguous.AsSpan(28));
            path = Save(work, "plain-ambiguous", "image.fpk", ambiguous);
            candidate = ScanFpk(path);
            member = CatalogArchives.Read(path, "FPK", default, null, candidate.Root).Single();
            Require(member.Name == shortName, "Ambiguous FPK index padding was included in the 16-byte name.");
        });

        test("TASK-072 encrypted FPK restores ZLC2 KG images and Ogg alongside empty slots", () =>
        {
            byte[] voice = Task034IntakeTests.Opus();
            string path = Save(work, "encrypted", "assets.fpk", Encrypted(
                new("\\cg\\\\face.kg. "u8.ToArray(), Zlc(KgImage)),
                new("/voice//take.ogg"u8.ToArray(), voice, AfterIndex: true),
                new([], []),
                new("empty.txt"u8.ToArray(), [], Position: 2)));
            var candidate = ScanFpk(path);
            Require(candidate.PackageCoverage.Single(row => row.Source == "assets.fpk").DirectoryEntries == 3,
                "The unused slot affected the count of FPK assets.");
            var project = new ExtractionService().Extract(candidate, Path.Combine(work, "encrypted-project"), enableSemantic: false);
            var image = project.Assets.Single(asset => asset.Name == "cg/face.kg");
            Require(File.ReadAllBytes(image.RawPath).AsSpan().SequenceEqual(KgImage),
                "ZLC2 did not restore the original KG bytes.");
            Require(image.Kind == "image" && Path.GetExtension(image.PreviewPath) == ".png",
                "The archive extraction did not publish the KG preview.");
            CheckPng(image.PreviewPath);
            Require(File.ReadAllBytes(project.Assets.Single(asset => asset.Name == "voice/take.ogg").RawPath).AsSpan().SequenceEqual(voice),
                "The archived Ogg voice bytes changed.");
        });

        test("TASK-072 FPK tolerates an incomplete CP932 lead byte and preserves valid CP932 names", () =>
        {
            string path = Save(work, "encoding", "names.fpk", Encrypted(
                new([.. "\\voice"u8, 0x82], "sample"u8.ToArray()),
                new(Encoding.GetEncoding(932).GetBytes("画像.kg"), KgImage)));
            var candidate = ScanFpk(path);
            string[] names = CatalogArchives.Read(path, "FPK", default, null, candidate.Root).Select(member => member.Name).ToArray();
            Require(names.SequenceEqual(new[] { "voice\uFFFD", "画像.kg" }), "FPK decoding lost a malformed or valid CP932 name.");
        });

        test("TASK-072 FPK rejects unsafe names and overlapping payload ranges", () =>
        {
            foreach (string name in new[] { "/folder//../bad.kg", "\\D:/bad.kg", "/cg/\tbad.kg", "/cg/NUL.kg. ", "/cg/COM1 .kg",
                "/cg/ConIn$", "/cg/CONOUT$ .kg", "/cg/clock$.kg" })
            {
                string path = Save(work, "unsafe", "invalid.fpk", Encrypted(new Member(Encoding.ASCII.GetBytes(name), KgImage)));
                Require(Reject(path).Length > 0, "A rejected FPK name had no diagnostic.");
            }
            foreach (int position in new[] { 0x15, 0xffff })
            {
                string path = Save(work, "unsafe", "invalid.fpk", Encrypted(new Member("face.kg"u8.ToArray(), KgImage, Position: position)));
                Require(Reject(path).Length > 0, "A rejected FPK payload range had no diagnostic.");
            }
            byte[] footer = Encrypted(new Member("face.kg"u8.ToArray(), KgImage));
            Put(footer, footer.Length - 4, (uint)(footer.Length - 4));
            Require(Reject(Save(work, "unsafe", "invalid.fpk", footer)).Length > 0, "A rejected FPK index had no diagnostic.");
        });

        test("TASK-072 malformed and unverified extended FPK are recorded in scan and coverage reports", () =>
        {
            string source = Path.Combine(work, "diagnostics");
            Save(work, "diagnostics", "valid.fpk", Plain(16, "face.kg"u8.ToArray(), KgImage));
            byte[] invalid = Encrypted(new Member("face.kg"u8.ToArray(), KgImage, Position: 0xffff));
            Save(work, "diagnostics", "invalid.fpk", invalid);
            byte[] extended = Encrypted(new Member("face.kg"u8.ToArray(), KgImage));
            Put(extended, 0, 0xa000014a);
            string path = Save(work, "diagnostics", "extended.fpk", extended);
            Require(Reject(path).Contains("0xA000014A", StringComparison.OrdinalIgnoreCase), "The FPK diagnostic did not include the full header.");

            var scan = new GameScanner().Scan(source);
            foreach (string name in new[] { "invalid.fpk", "extended.fpk" })
                Require(scan.ReaderTrials.Any(trial => trial.Source == name && trial.Reader == Reader &&
                    trial.Reason == "directory-invalid" && (name == "invalid.fpk" ? trial.Detail.Length > 0 :
                        trial.Detail.Contains("0xA000014A", StringComparison.OrdinalIgnoreCase))),
                    $"Scan did not record the rejected FPK reader trial for {name}.");
            var candidate = scan.Candidates.Single(game => game.EngineId == "catalog-archives");
            var project = new ExtractionService().Extract(candidate, Path.Combine(work, "diagnostic-project"), enableSemantic: false);
            using var report = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(project.Root, "诊断", "封包覆盖报告.json")));
            foreach (string name in new[] { "invalid.fpk", "extended.fpk" })
                Require(report.RootElement.GetProperty("packages").EnumerateArray().Any(row =>
                    row.GetProperty("source").GetString() == name &&
                    row.GetProperty("format").GetString() == "待识别封包" &&
                    row.GetProperty("directoryEntries").GetInt64() == 0), $"The FPK coverage report omitted {name}.");
        });

        string? realPath = Environment.GetEnvironmentVariable("BLUEBOX_TEST_TASK072_REAL");
        if (!string.IsNullOrWhiteSpace(realPath))
            test("TASK-072 checks the supplied FPK archive read-only", () => VerifyRealFpk(realPath));
    }

    private static void VerifyRealFpk(string path)
    {
        path = Path.GetFullPath(path);
        using var source = File.OpenRead(path);
        Span<byte> header = stackalloc byte[4];
        source.ReadExactly(header);
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if ((flags & 0xa0000000) == 0xa0000000)
        {
            Require(Reject(path).Contains($"0x{flags:X8}", StringComparison.OrdinalIgnoreCase),
                "The supplied extended FPK did not yield its header diagnostic.");
            return;
        }
        Require(LegacyArchives.Inspect(source, "FPK", default, Path.GetDirectoryName(path)!) > 0,
            "The supplied FPK did not contain any readable entries.");
    }

    private static GameCandidate ScanFpk(string path)
    {
        string directory = Path.GetDirectoryName(path)!;
        var scan = new GameScanner().Scan(directory);
        return scan.Candidates.SingleOrDefault(game => game.EngineId == "catalog-archives" &&
            game.PackageReaders.TryGetValue(path, out string? reader) && reader == "FPK")
            ?? throw new InvalidOperationException($"Scan did not select the FPK reader for {Path.GetFileName(path)}.");
    }

    private static void CheckPng(string path)
    {
        var raster = WrappedPictures.DecodePngPixels(File.ReadAllBytes(path), default);
        Require(raster.Width == 1 && raster.Height == 1 && raster.Bgra.AsSpan().SequenceEqual(new byte[] { 99, 87, 1, 149 }),
            "The decoded PNG differs from the reference KG pixel.");
    }

    private static string Reject(string path)
    {
        using var source = File.OpenRead(path);
        try { _ = LegacyArchives.Inspect(source, "FPK", default, Path.GetDirectoryName(path)!); }
        catch (InvalidDataException exception) { return exception.Message; }
        throw new InvalidOperationException($"Malformed FPK was accepted: {Path.GetFileName(path)}.");
    }

    private static string Save(string root, string folder, string fileName, byte[] data)
    {
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, folder)).FullName, fileName);
        File.WriteAllBytes(path, data);
        return path;
    }

    private static byte[] Plain(int nameWidth, byte[] name, byte[] payload, int padding = 0)
    {
        int offset = 12 + nameWidth + padding;
        byte[] bytes = new byte[offset + payload.Length];
        Put(bytes, 0, 1);
        Put(bytes, 4, (uint)offset);
        Put(bytes, 8, (uint)payload.Length);
        name.CopyTo(bytes, 12);
        payload.CopyTo(bytes, offset);
        return bytes;
    }

    private sealed record Member(byte[] Name, byte[] Body, int? Position = null, bool AfterIndex = false);

    private static byte[] Encrypted(params Member[] members)
    {
        int indexStart = 4 + members.Where(member => !member.AfterIndex).Sum(member => member.Body.Length);
        int indexSize = members.Length * 36;
        int indexEnd = indexStart + indexSize;
        byte[] bytes = new byte[indexEnd + members.Where(member => member.AfterIndex).Sum(member => member.Body.Length) + 8];
        Put(bytes, 0, 0x80000000u | (uint)members.Length);
        int beforeIndex = 4, afterIndex = indexEnd;
        for (int index = 0; index < members.Length; index++)
        {
            var member = members[index];
            ref int next = ref (member.AfterIndex ? ref afterIndex : ref beforeIndex);
            member.Body.CopyTo(bytes, next);
            int row = indexStart + index * 36;
            Put(bytes, row, (uint)(member.Position ?? (member.Body.Length == 0 ? 0 : next)));
            Put(bytes, row + 4, (uint)member.Body.Length);
            member.Name.CopyTo(bytes, row + 8);
            next += member.Body.Length;
        }
        ReadOnlySpan<byte> mask = [0x19, 0x90, 0x36, 0xfa];
        for (int index = 0; index < indexSize; index++)
            bytes[indexStart + index] ^= mask[index % mask.Length];
        mask.CopyTo(bytes.AsSpan(bytes.Length - 8));
        Put(bytes, bytes.Length - 4, (uint)indexStart);
        return bytes;
    }

    private static byte[] Zlc(byte[] source)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("ZLC2"u8);
        writer.Write(source.Length);
        for (int offset = 0; offset < source.Length; offset += 8)
        {
            writer.Write((byte)0);
            writer.Write(source.AsSpan(offset, Math.Min(8, source.Length - offset)));
        }
        return stream.ToArray();
    }

    private static void Put(byte[] data, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), value);

    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }
}

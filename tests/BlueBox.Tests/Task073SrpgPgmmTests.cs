using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Tests;

internal static class Task073SrpgPgmmTests
{
    private const string DtsTag = "DTS/SRPG";
    private const string ProjectTag = "PGMM/PROJECT";
    private static readonly byte[] Png = Convert.FromHexString(
        "89504E470D0A1A0A0000000D49484452000000010000000108060000001F15C48900000010494441547801010500FAFF00F74327FF05F70261CAE241DB0000000049454E44AE426082");
    private static readonly byte[] Wave = Convert.FromHexString(
        "524946462600000057415645666D74201000000001000100401F0000803E00000200100064617461020000003412");

    private static readonly byte[] Tga = Convert.FromHexString("0000020000000000000000000100010018202743F7");

    internal static void Run(string work, Action<string, Action> test)
    {
        test("TASK-073 SRPG DTS extracts indexed image, audio, script and material bytes", () =>
        {
            string package = Save(work, "dts", "data.dts", Dts(1140));
            var project = Extract(work, package, DtsTag, "dts-output");
            CheckAsset(project, "Graphics/face/顔.png", Png, "image");
            CheckAsset(project, "Audio/music/theme.wav", Wave, "audio");
            CheckAsset(project, "Script/Plugin/hello.js", Encoding.Unicode.GetBytes("var test = 1;"), "script");
            CheckAsset(project, "Materials/note.txt", "resource text"u8.ToArray(), "script");
            CheckAsset(project, "project.no-srpgs", [0xAB, 0xCD], "other");
        });

        test("TASK-073 SRPG DTS reads the older 35-section directory", () =>
        {
            string package = Save(work, "dts-old", "data.dts", Dts(1139));
            var project = Extract(work, package, DtsTag, "dts-old-output");
            CheckAsset(project, "Audio/music/theme.wav", Wave, "audio");
        });

        test("TASK-073 SRPG DTS isolates unsafe names and damaged PNG checksums", () =>
        {
            byte[] badImage = (byte[])Png.Clone();
            badImage[29] ^= 1;
            string checksum = Save(work, "dts-rejected", "checksum.dts", Dts(1140, picture: badImage));
            string unsafePath = Save(work, "dts-rejected", "unsafe.dts", Dts(1140, name: "../escaped"));
            foreach (string path in new[] { checksum, unsafePath })
            {
                var extracted = Extract(work, path, DtsTag, Path.GetFileNameWithoutExtension(path) + "-output");
                CheckAsset(extracted, "Audio/music/theme.wav", Wave, "audio", Path.GetFileName(path));
                Require(!extracted.Assets.Any(asset => asset.Package == Path.GetFileName(path) && asset.Name.EndsWith(".png", StringComparison.Ordinal)),
                    "Rejected DTS image was exported.");
                string report = File.ReadAllText(Path.Combine(extracted.Root, "诊断", "封包覆盖报告.json"));
                Require(report.Contains(path == checksum ? "CRC" : "路径", StringComparison.Ordinal), "DTS member rejection is missing from coverage.");
            }
        });

        test("TASK-073 SRPG DTS flags encrypted archives, truncated tables, and context-bound SRK", () =>
        {
            string game = Path.GetDirectoryName(Save(work, "dts-invalid", "data.dts", Dts(1140)))!;
            byte[] encrypted = Dts(1140);
            BinaryPrimitives.WriteUInt32LittleEndian(encrypted.AsSpan(4), 1);
            Save(work, "dts-invalid", "secret.dts", encrypted);
            Save(work, "dts-invalid", "short.dts", Dts(1140)[..80]);
            Save(work, "dts-invalid", "oversized.dts", Dts(1140, oversized: true));
            Save(work, "dts-invalid", "outside.dts", "not a dts"u8.ToArray());
            Save(work, "dts-invalid", "Graphics/a.srk", new byte[16]);
            var scan = new GameScanner().Scan(game);
            Trial(scan, "secret.dts", DtsTag, "加密");
            Trial(scan, "short.dts", DtsTag, "截断");
            Trial(scan, "oversized.dts", DtsTag, "上限");
            Trial(scan, "a.srk", "SRK/SRPG", "加密");
            Require(!scan.ReaderTrials.Any(trial => trial.Source.EndsWith("outside.dts", StringComparison.Ordinal) &&
                trial.Reader == "ArcExtra|GameRes.Formats.SRPGStudio.DtsOpener"), "An unrelated .dts file was attributed to SRPG.");
        });

        test("TASK-073 PGMM manifest extracts referenced images, audio, and script as original bytes", () =>
        {
            Save(work, "pgmm", "materials/face.png", Png);
            Save(work, "pgmm", "materials/tile.tga", Tga);
            Save(work, "pgmm", "audio/theme.wav", Wave);
            Save(work, "pgmm", "plugins/logic.js", "var answer = 42;"u8.ToArray());
            string manifest = Save(work, "pgmm", "data/project.json", Manifest("materials/face.png", "audio/theme.wav", "plugins/logic.js", "materials/tile.tga"));
            var project = Extract(work, manifest, ProjectTag, "pgmm-output", Path.Combine(work, "pgmm"));
            CheckAsset(project, "materials/face.png", Png, "image");
            CheckAsset(project, "materials/tile.tga", Tga, "image");
            CheckAsset(project, "audio/theme.wav", Wave, "audio");
            CheckAsset(project, "plugins/logic.js", "var answer = 42;"u8.ToArray(), "script");
        });

        test("TASK-073 PGMM wrappers distinguish resource types and reject encrypted or truncated content", () =>
        {
            string game = Path.GetDirectoryName(Save(work, "pgmm-enc", "game.pgmproject", [1]))!;
            foreach (string name in new[] { "a.png", "a.wav", "a.js", "a.dat", "a.truncated.png" })
                Save(work, "pgmm-enc", name, name == "a.truncated.png" ?
                    "enc\0\0"u8.ToArray() : [.. "enc\0"u8, .. new byte[16]]);
            Save(work, "pgmm-enc", "poem.txt", "encounter with ordinary text"u8.ToArray());
            Save(work, "pgmm-enc", "identifier.js", "enc"u8.ToArray());
            Save(work, "pgmm-enc", "unicode.txt", Encoding.UTF8.GetBytes("enc" + new string('x', 28) + "顔"));
            Save(work, "pgmm-enc", "ordinary.exe", [.. "MZ"u8, .. new byte[126]]);
            Save(work, "pgmm-enc", "wrapped.exe", [.. "enc\0"u8, .. new byte[64]]);
            var scan = new GameScanner().Scan(game);
            Trial(scan, "a.png", "PGMM/ENC/IMAGE", "加密");
            Trial(scan, "a.wav", "PGMM/ENC/AUDIO", "加密");
            Trial(scan, "a.js", "PGMM/ENC/TEXT", "加密");
            Trial(scan, "a.dat", "PGMM/ENC/BIN", "加密");
            Trial(scan, "wrapped.exe", "PGMM/ENC/BIN", "加密");
            Trial(scan, "a.truncated.png", "PGMM/ENC/IMAGE", "截断");
            Require(!scan.ReaderTrials.Any(trial => Path.GetFileName(trial.Source) is "poem.txt" or "identifier.js" or "unicode.txt" or "ordinary.exe" &&
                trial.Reader.StartsWith("ArcFormats|GameRes.Formats.PGMM.", StringComparison.Ordinal)), "An ordinary executable or plain text starting with enc was misidentified.");
        });

        test("TASK-073 PGMM skips paths outside the project and resource types that contradict the manifest", () =>
        {
            Save(work, "pgmm-rejected", "materials/wrong.png", Wave);
            Save(work, "pgmm-rejected", "audio/theme.wav", Wave);
            string game = Path.Combine(work, "pgmm-rejected");
            string manifest = Save(work, "pgmm-rejected", "data/project.json",
                Manifest("materials/wrong.png", "audio/theme.wav", "../outside.js"));
            var project = Extract(work, manifest, ProjectTag, "pgmm-rejected-output", game);
            CheckAsset(project, "audio/theme.wav", Wave, "audio");
            Require(!project.Assets.Any(asset => asset.Name is "materials/wrong.png" or "../outside.js"), "Invalid PGMM member was exported.");
            string report = File.ReadAllText(Path.Combine(project.Root, "诊断", "提取模块报告.json"));
            Require(report.Contains("路径", StringComparison.Ordinal) && report.Contains("类型", StringComparison.Ordinal),
                "PGMM member diagnostics are missing from the extraction report.");

            string ordinary = Path.GetDirectoryName(Save(work, "plain-json", "config.json", "{}"u8.ToArray()))!;
            Save(work, "plain-json", "data/project.json", "{\"name\":\"unrelated\"}"u8.ToArray());
            var scan = new GameScanner().Scan(ordinary);
            Require(!scan.Candidates.Any(candidate => candidate.PackageReaders.Values.Contains(ProjectTag)),
                "An unrelated project.json was attributed to PGMM.");
        });
    }

    private static ProjectSession Extract(string work, string package, string tag, string output, string? root = null)
    {
        package = Path.GetFullPath(package);
        var scan = new GameScanner().Scan(root ?? Path.GetDirectoryName(package)!);
        var game = scan.Candidates.SingleOrDefault(candidate => candidate.PackageReaders.GetValueOrDefault(package) == tag);
        if (game == null)
        {
            string evidence = string.Join(" | ", scan.ReaderTrials.Select(trial => $"{trial.Source} {trial.Reader} {trial.Detail}"));
            string readers = string.Join(" | ", scan.Candidates.SelectMany(candidate => candidate.PackageReaders)
                .Select(reader => $"{reader.Key}={reader.Value}"));
            throw new InvalidOperationException($"No {tag} candidate for {package}. Trials: {evidence}. Packages: {readers}.");
        }
        return new ExtractionService().Extract(game, Path.Combine(work, output), enableSemantic: false);
    }

    private static void CheckAsset(ProjectSession project, string name, byte[] expected, string kind, string? package = null)
    {
        var asset = project.Assets.Single(asset => asset.Name == name && (package == null || asset.Package == package));
        Require(asset.Kind == kind, $"Wrong kind for {name}: {asset.Kind}.");
        Require(File.ReadAllBytes(asset.RawPath).AsSpan().SequenceEqual(expected), $"Original bytes changed for {name}.");
    }

    private static void Trial(ScanResult scan, string name, string tag, string detail)
    {
        string reader = tag switch
        {
            DtsTag => "ArcExtra|GameRes.Formats.SRPGStudio.DtsOpener",
            "SRK/SRPG" => "ArcExtra|GameRes.Formats.SRPGStudio.SrkOpener",
            "PGMM/ENC/IMAGE" => "ArcFormats|GameRes.Formats.PGMM.PgmmImageFormat",
            "PGMM/ENC/AUDIO" => "ArcFormats|GameRes.Formats.PGMM.PgmmAudioFormat",
            "PGMM/ENC/TEXT" => "ArcFormats|GameRes.Formats.PGMM.PgmmScriptFormat",
            "PGMM/ENC/BIN" => "ArcFormats|GameRes.Formats.PGMM.PgmmBinaryFormat",
            _ => throw new ArgumentOutOfRangeException(nameof(tag))
        };
        string reason = detail == "加密" ? "unsupported" : "directory-invalid";
        Require(scan.ReaderTrials.Any(trial => Path.GetFileName(trial.Source) == name && trial.Reader == reader &&
            trial.Reason == reason && trial.Detail.Contains(detail, StringComparison.Ordinal)),
            $"Missing reader diagnostic for {name}: {reader} {detail}.");
    }

    private static byte[] Dts(int version, byte[]? picture = null, string name = "顔", bool oversized = false)
    {
        int sectionCount = version >= 1140 ? 36 : 35;
        var sections = new byte[sectionCount][];
        for (int i = 0; i < sectionCount; i++) sections[i] = [];
        sections[2] = oversized ? OversizedGroupTable() : Group(name, picture ?? Png);
        sections[31] = Group("theme", Wave);
        if (sectionCount == 36)
        {
            sections[35] = Bytes(writer =>
            {
                writer.Write(1u);
                Name(writer, "Plugin\\hello.js");
                Content(writer, Encoding.Unicode.GetBytes("var test = 1;"));
                writer.Write(1u);
                Name(writer, "note.txt");
                Content(writer, "resource text"u8.ToArray());
            });
        }
        return Bytes(writer =>
        {
            writer.Write("SDTS"u8);
            writer.Write(0u);
            writer.Write(version);
            writer.Write(0u);
            writer.Write(0u);
            writer.Write(sections.Sum(section => section.Length));
            int offset = 0;
            foreach (byte[] section in sections)
            {
                writer.Write(offset);
                offset += section.Length;
            }
            foreach (byte[] section in sections) writer.Write(section);
            writer.Write(new byte[] { 0xAB, 0xCD });
        });
    }

    private static byte[] Group(string name, byte[] data) => Bytes(writer =>
    {
        writer.Write(1u);
        writer.Write(8u);
        Name(writer, name);
        writer.Write(45ul);
        writer.Write(1u);
        Content(writer, data);
    });

    private static byte[] OversizedGroupTable()
    {
        const int groups = 201;
        const int slots = 1000;
        byte[] group = Bytes(writer =>
        {
            Name(writer, "unused");
            writer.Write(1ul);
            writer.Write(slots);
            writer.Write(new byte[slots * 4]);
        });
        return Bytes(writer =>
        {
            writer.Write(groups);
            for (int i = 0; i < groups; i++) writer.Write(4 + 4 * groups + i * group.Length);
            for (int i = 0; i < groups; i++) writer.Write(group);
        });
    }

    private static byte[] Manifest(string image, string audio, string plugin, string? secondImage = null)
    {
        var images = new List<string> { image };
        if (secondImage != null) images.Add(secondImage);
        var imageNode = new { folder = true, children = images.Select(name => new { folder = false, filename = name }).ToArray() };
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            gameInformation = new { },
            imageList = new[] { imageNode },
            bgmList = new[] { new { folder = false, filename = audio } },
            seList = Array.Empty<object>(),
            voiceList = Array.Empty<object>(),
            pluginList = new[] { new { folder = false, filename = plugin } },
            sceneList = Array.Empty<object>(),
            objectList = Array.Empty<object>(),
        });
    }

    private static void Name(BinaryWriter writer, string name) => Content(writer, Encoding.Unicode.GetBytes(name + "\0"));

    private static void Content(BinaryWriter writer, byte[] bytes)
    {
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static byte[] Bytes(Action<BinaryWriter> append)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        append(writer);
        return output.ToArray();
    }

    private static string Save(string work, string group, string name, byte[] bytes)
    {
        string path = Path.Combine(work, group, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void Require(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
    }
}

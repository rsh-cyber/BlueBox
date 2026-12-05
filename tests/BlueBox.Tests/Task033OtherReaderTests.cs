using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using BlueBox.Core;

internal static class Task033OtherReaderTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-033 Ren'Py 封包和散装 RPymc 保留已命名的编译台词", () =>
        {
            string work = Path.Combine(root, "task033-renpy-modules");
            string game = Path.Combine(work, "game");
            Directory.CreateDirectory(game);
            const string packed = "archived.rpymc", loose = "loose.RPYMC";
            const string packedText = "The beacon is lit.", looseText = "The mailboat has arrived.";
            WriteRpa(Path.Combine(game, "archive.rpa"), (packed, CompiledSay("Keeper", packedText)));
            File.WriteAllBytes(Path.Combine(game, loose), CompiledSay("Courier", looseText));

            var candidate = new GameScanner().Scan(game).Candidates.Single(item => item.EngineId == "renpy" && item.CanExtract);
            Require(candidate.LooseScenarios.Contains(Path.Combine(game, loose), StringComparer.OrdinalIgnoreCase),
                "散装 RPymc 未进入扫描的剧本列表。");
            var project = new ExtractionService().Extract(candidate, Path.Combine(work, "output"), enableSemantic: false);
            var report = ProjectTextService.Run(project, buildVoiceIndex: false, enableSemantic: false);
            Require(report.ParsedScripts == 2 && report.FailedScripts == 0,
                "RPymc 未按已有编译 AST 格式解析。");
            Require(project.Assets.Any(asset => asset.Name == packed && asset.Kind == "script") &&
                project.Assets.Any(asset => asset.Name == loose && asset.IsLooseScenario && asset.Kind == "script"),
                "已提取 RPymc 未作为剧本入库。");
            Require(project.Lines.SingleOrDefault(line => line.Original == packedText) is { Speaker: "Keeper" } &&
                project.Lines.SingleOrDefault(line => line.Original == looseText) is { Speaker: "Courier" },
                "RPymc 台词或 AST 中的说话人丢失。");
        });

        test("TASK-033 Ren'Py RPymc 的静态资源引用保留编译来源证据", () =>
        {
            string work = Path.Combine(root, "task033-renpy-module-drop");
            string game = Path.Combine(work, "game");
            Directory.CreateDirectory(game);
            const string member = "module.rpymc", note = "messages/note.txt";
            const string source = "except: open(config.basedir + '/arrival.txt', 'wb').write(renpy.file('messages/note.txt').read())";
            WriteRpa(Path.Combine(game, "archive.rpa"),
                (member, Task024RenpyCompiledTests.Rpc2(source, 128)),
                (note, "A short letter was left in the room beside the northern harbor."u8.ToArray()));

            var candidate = new GameScanner().Scan(game).Candidates.Single(item => item.EngineId == "renpy" && item.CanExtract);
            var project = new ExtractionService().Extract(candidate, Path.Combine(work, "output"), enableSemantic: false);
            var asset = project.Assets.Single(item => item.Name == note);
            var script = project.Assets.Single(item => item.Name == member);
            Require(asset.MetaScriptDrops?.Single() is { Target: "arrival.txt", Reference: note, Line: 128 } evidence &&
                evidence.Script == script.Id && evidence.ScriptSha256 == script.Sha256,
                "RPymc 的静态资源引用未关联到可核验的编译脚本。");
        });

        test("TASK-033 CatSystem2 仅含 MPEG-PS 的加密 KIF 可核验且拒绝无效头或扩展名冲突", () =>
        {
            string work = Path.Combine(root, "task033-catsystem-mpeg");
            const string name = "585666565A545A2E524E5855", otherName = "585666565A545A2E63554F";
            // Synthetic MPEG-2 PS header has seven stuffing bytes. Its next start code spans bytes 22–25.
            const string valid = "F616AC8565526390FA4D05BBAC5BAAE5E7561BB0A565D79559498AF732B85F18501382E00C37679AFF";
            const string bad = "20E2DA6613DBE08EFA4D05BBAC5BAAE5E7561BB0A565D79559498AF732B85F18501382E00C37679AFF";
            var candidate = ReadClip("valid", name, valid);
            Require(candidate.CanExtract && candidate.PackageCoverage.Single(row => row.Source == "movie.int") is { DirectoryReadable: true, DirectoryEntries: 1 },
                "只含一个 MPEG-PS 载荷的加密 KIF 未通过目录验证。");
            var project = new ExtractionService().Extract(candidate, Path.Combine(work, "output"), enableSemantic: false);
            var clip = project.Assets.Single(asset => asset.Name == "opening.mpeg");
            byte[] plain = Convert.FromHexString("000001BA440004000401000003FFFFFFFFFFFFFFFF000001BB00068000010021FF000001E00000FFFF");
            Require(clip.Kind == "video" && File.ReadAllBytes(clip.RawPath).AsSpan().SequenceEqual(plain),
                "目录验证后未按原样导出 MPEG-PS 载荷。");

            var wrongHeader = ReadClip("invalid-header", name, bad);
            Require(!wrongHeader.CanExtract && wrongHeader.Warnings.Any(warning => warning.Contains("载荷格式证据", StringComparison.Ordinal)),
                "损坏的 MPEG-PS 头被当成 KIF 文件名证据。");
            var wrongName = ReadClip("invalid-name", otherName, valid);
            Require(!wrongName.CanExtract && wrongName.Warnings.Any(warning => warning.Contains("扩展名", StringComparison.Ordinal)),
                "合法的 MPEG-PS 头绕过了 KIF 文件名扩展名校验。");

            GameCandidate ReadClip(string label, string wireName, string wirePayload)
            {
                string game = Directory.CreateDirectory(Path.Combine(work, label)).FullName;
                CatSystemArchiveTests.WritePe(game, "game.exe", "4FCB894AC3D0F2370B77B8AEB4C37B18");
                // Directory, filename, and payload ciphertext were generated using synthetic fields and OpenSSL Blowfish ECB.
                const int payloadStart = 152;
                byte[] payload = Convert.FromHexString(wirePayload);
                var bytes = new byte[payloadStart + payload.Length];
                "KIF\0"u8.CopyTo(bytes);
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 2);
                "__key__.dat\0"u8.CopyTo(bytes.AsSpan(8));
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(72), payloadStart);
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(76), 5489);
                Convert.FromHexString(wireName).CopyTo(bytes, 80);
                Convert.FromHexString("19A1CC4673A53420").CopyTo(bytes, 144);
                payload.CopyTo(bytes, payloadStart);
                File.WriteAllBytes(Path.Combine(game, "movie.int"), bytes);
                return new GameScanner().Scan(game).Candidates.Single(item => item.EngineId == "catsystem2");
            }
        });

        test("TASK-033 已命名 OVK 跳过空槽并导出后续通过 CRC 的 Vorbis", () =>
        {
            string work = Path.Combine(root, "task033-ovk-empty-slot");
            string game = Directory.CreateDirectory(Path.Combine(work, "named")).FullName;
            string unknown = Directory.CreateDirectory(Path.Combine(work, "unknown")).FullName;
            byte[] tone = ValkyriaEvidenceTests.CopyVorbisTone();
            const int payloadStart = 36;
            var bank = new byte[payloadStart + tone.Length];
            Write(0, 2);
            Write(8, payloadStart);
            Write(12, 1);
            Write(20, tone.Length);
            Write(24, payloadStart);
            Write(28, 2);
            Write(32, tone.Length);
            tone.CopyTo(bank, payloadStart);
            File.WriteAllBytes(Path.Combine(game, "voices.ovk"), bank);
            File.WriteAllBytes(Path.Combine(unknown, "voices.bin"), bank);

            var candidate = new GameScanner().Scan(game).Candidates.SingleOrDefault(item => item.EngineId == "reallive-voice" && item.CanExtract);
            Require(candidate != null, "首条目录记录为空时已命名 OVK 未获识别。");
            var project = new ExtractionService().Extract(candidate!,
                Path.Combine(work, "output"), enableSemantic: false);
            Require(project.Assets.SingleOrDefault(item => item.Name == "voices#00002.ogg") is { Kind: "audio" } row &&
                File.ReadAllBytes(row.RawPath).AsSpan().SequenceEqual(tone) && project.Assets.All(item => item.Name != "voices#00001.ogg"),
                "空槽应独立拒绝，后续音轨应按原始字节导出。");
            Require(!new GameScanner().Scan(unknown).Candidates.Any(item => item.EngineId == "reallive-voice" && item.CanExtract),
                "未知扩展名使用了已命名 OVK 的回退探针。");

            void Write(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(bank.AsSpan(offset), value);
        });
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidDataException(message);
    }

    // Legacy RPYC data is one zlib stream containing a metadata dictionary and an AST list.
    private static byte[] CompiledSay(string speaker, string line)
    {
        using var compressed = new MemoryStream();
        using (var zip = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        using (var pickle = new BinaryWriter(zip))
        {
            pickle.Write(new byte[] { 0x80, 2, (byte)'}' });
            WritePickleText(pickle, "version");
            pickle.Write((byte)'J');
            pickle.Write(5_003_000);
            pickle.Write("s]crenpy.ast\nSay\n)"u8);
            pickle.Write(new byte[] { 0x81, (byte)'N', (byte)'}' });
            WritePickleText(pickle, "who");
            WritePickleText(pickle, "'" + speaker + "'");
            pickle.Write((byte)'s');
            WritePickleText(pickle, "what");
            WritePickleText(pickle, line);
            pickle.Write(new byte[] { (byte)'s', 0x86, (byte)'b', (byte)'a', 0x86, (byte)'.' });
        }
        return compressed.ToArray();
    }

    private static void WriteRpa(string path, params (string Member, byte[] Data)[] entries)
    {
        const int headerLength = 25;
        using var archive = File.Create(path);
        using var index = new MemoryStream();
        using var pickle = new BinaryWriter(index);
        archive.Position = headerLength;
        pickle.Write(new byte[] { 0x80, 2, (byte)'}' });
        foreach (var (member, data) in entries)
        {
            WritePickleText(pickle, member);
            pickle.Write("]J"u8);
            pickle.Write(checked((int)archive.Position));
            pickle.Write((byte)'J');
            pickle.Write(data.Length);
            pickle.Write(new byte[] { 0x86, (byte)'a', (byte)'s' });
            archive.Write(data);
        }
        pickle.Write((byte)'.');
        long indexStart = archive.Position;
        archive.Position = 0;
        archive.Write(Encoding.ASCII.GetBytes($"RPA-2.0 {indexStart:x16}\n"));
        archive.Position = indexStart;
        index.Position = 0;
        using var zip = new ZLibStream(archive, CompressionLevel.Fastest);
        index.CopyTo(zip);
    }

    private static void WritePickleText(BinaryWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        writer.Write((byte)'X');
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }
}

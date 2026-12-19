using System.IO;
using System.IO.Compression;
using BlueBox.Core;

internal static partial class Task061CpkTelemetryCoverageAndFallbackTests
{
    private const string LocalRecoveryName = "recovered.png";
    private const int LocalNameBytes = 16;
    private const int LocalRecordBytes = LocalNameBytes + 2 * sizeof(int);
    private static readonly byte[] LocalRecoveryPicture = PgdPng.Encode(new()
        { Width = 1, Height = 1, Bgra = [21, 124, 239, 255] });
    private static readonly byte[] OfficialLocalFixturePicture = PgdPng.Encode(new()
        { Width = 1, Height = 1, Bgra = [201, 31, 78, 255] });

    private static void RunLocalFallback(string work, Action<string, Action> test)
    {
        test("TASK-061 本机规则在 300 个小文件之中优先命中大型封包", () =>
        {
            string folder = Path.Combine(work, "large-local-archive");
            string game = Directory.CreateDirectory(Path.Combine(folder, "game")).FullName;
            string archive = Path.Combine(game, "z-archive.dat");
            for (int i = 0; i < 300; i++) File.WriteAllBytes(Path.Combine(game, $"a-{i:D3}.dat"), [0]);
            using (var writer = new BinaryWriter(File.Create(archive)))
            {
                writer.Write("T61L"u8);
                WriteLocalTestPayload(writer);
                writer.BaseStream.SetLength(1024 * 1024);
            }

            string portable = ConfirmLocalFallbackRule(folder, game, archive, "5436314C", countOffset: 4);
            var scan = new ScanInventory(game, default);
            scan.Collect(progress: null);
            // Fix the input order independently of the filesystem's enumeration.
            scan.Files.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Path, right.Path));
            LocalEngineFallback.AddToScan(scan, portable, allowed: true);
            CheckLocalFallback(scan.Report.LocalEngineMatches.Any(match => match.Source == archive &&
                match.ResolutionTier == LocalEngineResolution.Mechanical) &&
                scan.Report.Candidates.Any(candidate => candidate.CanExtract && candidate.Packages.Contains(archive)),
                "大型封包被小文件占满的本机规则试读预算跳过。");
        });

        test("TASK-061 一条有效官方产出和十条失败触发已验真的本机回退", () =>
            VerifyOfficialLocalFallback(work, "low-official-valid-rate", valid: 1, failed: 10, recover: true));
        test("TASK-061 官方有效产出率恰为 10% 时保持官方结果", () =>
            VerifyOfficialLocalFallback(work, "official-valid-rate-boundary", valid: 1, failed: 9, recover: false));
        test("TASK-061 健康官方产出保持官方结果", () =>
            VerifyOfficialLocalFallback(work, "healthy-official-output", valid: 3, failed: 1, recover: false));
    }

    private static void VerifyOfficialLocalFallback(string work, string scenario, int valid, int failed, bool recover)
    {
        string folder = Path.Combine(work, scenario);
        string game = Directory.CreateDirectory(Path.Combine(folder, "game")).FullName;
        string archive = Path.Combine(game, "official.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            for (int i = 0; i < valid; i++)
            {
                using var member = zip.CreateEntry($"valid-{i}.png").Open();
                member.Write(OfficialLocalFixturePicture);
            }
            for (int i = 0; i < failed; i++)
            {
                using var member = zip.CreateEntry($"invalid-{i}.tga").Open();
                member.WriteByte(1);
            }
        }
        int countOffset;
        using (var file = File.Open(archive, FileMode.Open, FileAccess.Write))
        using (var writer = new BinaryWriter(file))
        {
            // A ZIP comment can carry bytes hidden from the official central directory.
            countOffset = checked((int)file.Length);
            file.Position = file.Length - sizeof(ushort);
            writer.Write(checked((ushort)(sizeof(int) + LocalRecordBytes + LocalRecoveryPicture.Length)));
            WriteLocalTestPayload(writer);
        }
        string portable = ConfirmLocalFallbackRule(folder, game, archive, "504B0304", countOffset);

        var scan = new GameScanner(null, null, portable).Scan(game);
        var candidate = GameScanner.SelectDefaultExtractionCandidate(scan.Candidates, scoped: false);
        CheckLocalFallback(candidate is { CanExtract: true } &&
            scan.ResolutionTier == LocalEngineResolution.Official && scan.LocalEngineMatches.Count == 0 &&
            candidate.PackageCoverage.Any(row => row.DirectoryReadable && row.DirectoryEntries == valid + failed),
            "测试 ZIP 未通过官方目录识别，无法验证提取阶段回退。");

        string output = Path.Combine(folder, "output");
        new ExtractionService().Extract(candidate!, output, enableSemantic: false);
        var reopened = ProjectRepository.Open(output);
        CheckLocalFallback(reopened.Assets.Count(asset => asset.Name.StartsWith("valid-", StringComparison.Ordinal) &&
            asset.Error.Length == 0 && File.ReadAllBytes(asset.RawPath).SequenceEqual(OfficialLocalFixturePicture)) == valid &&
            reopened.Assets.Count(asset => asset.Name.StartsWith("invalid-", StringComparison.Ordinal) && asset.Error.Length > 0) == failed,
            "官方有效条目或保留的失败条目数量与测试造包不符。");

        var recovered = reopened.Assets.SingleOrDefault(asset => asset.Name == LocalRecoveryName);
        if (recover)
        {
            CheckLocalFallback(recovered is { Kind: "image", Error.Length: 0 } &&
                File.ReadAllBytes(recovered.RawPath).SequenceEqual(LocalRecoveryPicture) &&
                reopened.Document.ResolutionTier == LocalEngineResolution.Mechanical &&
                reopened.Document.LocalEngineMatches?.Single() is { ResolutionTier: LocalEngineResolution.Mechanical } match &&
                match.Source == archive && reopened.Document.PackageCoverage.Any(row =>
                    row.Source == "official.zip" && row.Format == LocalEngineFallback.Format && row.ExportedContent == 1),
                "低于 10% 的官方产出未通过本机已验真规则回退并写入项目索引和封包覆盖。");
        }
        else
        {
            CheckLocalFallback(recovered == null && reopened.Document.ResolutionTier != LocalEngineResolution.Mechanical &&
                reopened.Document.LocalEngineMatches is not { Count: > 0 }, "官方产出未低于 10% 却重复触发了本机回退。");
        }
    }

    private static string ConfirmLocalFallbackRule(string folder, string game, string archive, string magic, int countOffset)
    {
        string portable = Directory.CreateDirectory(Path.Combine(folder, "portable")).FullName;
        string stage = Directory.CreateDirectory(Path.Combine(folder, "stage")).FullName;
        string evidence = Path.Combine(folder, "evidence");
        File.WriteAllBytes(Path.Combine(stage, LocalRecoveryName), LocalRecoveryPicture);
        new AgentCommands(portable).Ingest(stage, evidence, sourceRoot: game);
        var proposal = new LocalEngineProposal
        {
            Name = "Task 061 local witness", EngineId = "task061-local", ExecutionKind = "declarative-archive",
            Extensions = [Path.GetExtension(archive)], MagicHex = magic, Summary = "Synthetic PNG archive witness",
            DeclarativeSpec = new()
            {
                Count = new() { Offset = countOffset, Width = sizeof(int) },
                DirectoryOffset = countOffset + sizeof(int),
                Entries = new()
                {
                    NameLength = LocalNameBytes, RecordSize = LocalRecordBytes,
                    Offset = new() { Offset = LocalNameBytes, Width = sizeof(int) },
                    StoredLength = new() { Offset = LocalNameBytes + sizeof(int), Width = sizeof(int) }
                }
            }
        };
        var store = new LocalEngineStore(portable);
        store.ConfirmProposal(store.Propose(proposal, archive, evidence).Id);
        return portable;
    }

    private static void WriteLocalTestPayload(BinaryWriter writer)
    {
        writer.Write(1);
        long directory = writer.BaseStream.Position;
        writer.Write("recovered.png"u8);
        writer.BaseStream.Position = directory + LocalNameBytes;
        writer.Write(checked((int)(directory + LocalRecordBytes)));
        writer.Write(LocalRecoveryPicture.Length);
        writer.Write(LocalRecoveryPicture);
    }

    private static void CheckLocalFallback(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}

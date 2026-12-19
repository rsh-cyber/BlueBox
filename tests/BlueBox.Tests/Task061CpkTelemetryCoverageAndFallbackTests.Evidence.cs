using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;

internal static partial class Task061CpkTelemetryCoverageAndFallbackTests
{
    private static void RunArchiveEvidence(string work, Action<string, Action> test)
    {
        test("TASK-061 扫描超过 4096 个文件仍保留未读大封包样本", () =>
        {
            string game = Directory.CreateDirectory(Path.Combine(work, "telemetry-large-inventory")).FullName;
            for (int i = 0; i < 4096; i++)
                File.WriteAllBytes(Path.Combine(game, $"aux-{i:D4}.txt"), []);
            File.WriteAllBytes(Path.Combine(game, "launcher.exe"), CoverageLauncher());
            WriteTelemetryData(Path.Combine(game, "private-main.zz61"), 10 * TelemetryMiB);
            string excluded = Path.Combine(game, "private-excluded.arc");
            WriteTelemetryData(excluded, 11 * TelemetryMiB);

            var scan = new GameScanner(null, [excluded], Path.Combine(work, "telemetry-evidence-portable")).Scan(game);
            CheckCoverage(scan.FilesVisited == 4098 && scan.CanReportUnknownEngine && scan.HasUnexplainedLargeArchives,
                "测试目录未达到超限且发现未读大封包的条件。");
            var envelope = TelemetrySanitizer.CreateUnknownEngine(scan);
            CheckCoverage(HasCoverageMagic(envelope, ".zz61"), "扫描清单达到上限后丢失了触发上报的大封包魔数。");
            CheckCoverage(!HasCoverageMagic(envelope, ".arc"), "显式排除的来源进入了大封包样本。");
        });

        test("TASK-061 线索样本达到上限时保留触发上报的大封包", () =>
        {
            string game = Directory.CreateDirectory(Path.Combine(work, "telemetry-sample-priority")).FullName;
            File.WriteAllBytes(Path.Combine(game, "launcher.exe"), CoverageLauncher());
            WriteTelemetryData(Path.Combine(game, "main.zz61"), 10 * TelemetryMiB);
            for (int i = 1; i <= 9; i++)
            {
                using var sidecar = File.Create(Path.Combine(game, $"small-{i}.arc"));
                sidecar.Write(TelemetryArchiveMagic);
                sidecar.WriteByte((byte)i);
                sidecar.SetLength(128);
            }

            var scan = new GameScanner(null, null, Path.Combine(work, "telemetry-evidence-portable")).Scan(game);
            CheckCoverage(scan.CanReportUnknownEngine && scan.HasUnexplainedLargeArchives, "测试大封包未触发未知引擎上报。");
            var envelope = TelemetrySanitizer.CreateUnknownEngine(scan);
            CheckCoverage(envelope.Payload.GetProperty("magicSamples").GetArrayLength() == 8 && HasCoverageMagic(envelope, ".zz61"),
                "小文件的扩展名排序挤掉了触发上报的大封包样本。");
        });

        test("TASK-061 本机机械库验真的小型自定义封包可提供魔数", () =>
        {
            string scenario = Path.Combine(work, "telemetry-local-small");
            string game = Directory.CreateDirectory(Path.Combine(scenario, "game")).FullName;
            string archive = Path.Combine(game, "private-mechanical.zz61");
            const int countOffset = 124;
            using (var writer = new BinaryWriter(File.Create(archive)))
            {
                writer.Write(TelemetryArchiveMagic);
                writer.BaseStream.Position = countOffset;
                WriteLocalTestPayload(writer);
            }
            WriteTelemetryData(Path.Combine(game, "private-unverified.zz62"), 128);
            string portable = ConfirmLocalFallbackRule(scenario, game, archive, Convert.ToHexString(TelemetryArchiveMagic), countOffset);
            var scan = new GameScanner(null, null, portable).Scan(game);
            CheckCoverage(scan.CanReportUnknownEngine && scan.LocalEngineMatches.Any(match =>
                match.Source == archive && match.ResolutionTier == LocalEngineResolution.Mechanical), "小型封包未命中验真的本机规则。");
            var envelope = TelemetrySanitizer.CreateUnknownEngine(scan);
            CheckCoverage(HasCoverageMagic(envelope, ".zz61") && !HasCoverageMagic(envelope, ".zz62"),
                "已验真的小封包未提供魔数，或未经验证的小文件被纳入样本。");
        });

        test("TASK-061 Enigma 外置 XP3 目录失败可生成已知格式上报", () =>
        {
            const string wrappedName = "private-layer.xp3";
            string game = Directory.CreateDirectory(Path.Combine(work, "telemetry-enigma-external")).FullName;
            byte[] xp3 = Xp3Tests.MakeOrdinary(("gfx/picture.png", CoveragePng(), false));
            File.WriteAllBytes(Path.Combine(game, "main.xp3"), xp3);
            byte[] wrapped = Xp3VirtualBoxTests.Wrap(out var origins, ("patch.xp3", xp3));
            BinaryPrimitives.WriteInt64LittleEndian(wrapped.AsSpan((int)origins[0] + 11), long.MaxValue);
            File.WriteAllBytes(Path.Combine(game, wrappedName), wrapped);

            var scan = new GameScanner(null, null, Path.Combine(work, "telemetry-evidence-portable")).Scan(game);
            var candidate = scan.Candidates.Single(entry => entry.EngineId == "kirikiri" && entry.CanExtract);
            var project = new ExtractionService().Extract(candidate, Path.Combine(work, "telemetry-enigma-output"), enableSemantic: false);
            var row = project.Document.PackageCoverage.Single(row => row.Source == wrappedName);
            CheckCoverage(row is { Format: "XP3 (Enigma Virtual Box 外置)", DirectoryReadable: false, Attempted: false },
                "外置 XP3 样本未得到预期的独立目录失败记录。");
            CheckCoverage(DesktopTelemetry.IsIncompleteArchive(row), "已知外置 XP3 变体的目录失败未进入上报。");
            var envelope = TelemetrySanitizer.CreateExtractFailure(DesktopTelemetry.ArchiveFailure(candidate, row));
            using var serialized = JsonDocument.Parse(TelemetrySanitizer.ValidateAndSerialize(envelope));
            var payload = serialized.RootElement.GetProperty("payload");
            CheckCoverage(payload.GetProperty("format").GetString() == "XP3 (Enigma Virtual Box external)" &&
                payload.GetProperty("errorStage").GetString() == "directory" &&
                !serialized.RootElement.GetRawText().Contains(wrappedName, StringComparison.Ordinal),
                "脱敏报文未保留外置 XP3 格式，或暴露了文件名。");
        });
    }
}

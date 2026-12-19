using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class Task072CoverageTests
{
    internal static void Run(string work, Action<string, Action> test)
    {
        test("TASK-072 EVB 损坏成员的覆盖率、名称样本和扩展名统计随续提稳定", () =>
        {
            string input = Directory.CreateDirectory(Path.Combine(work, "evb")).FullName;
            string output = Path.Combine(work, "evb-output");
            WriteEvb(Path.Combine(input, "pack.exe"));
            var game = new GameScanner().Scan(input).Candidates.Single(game => game.EngineId == "catalog-archives");
            Require(game.PackageCoverage.Single().DirectoryEntries == 25, "EVB 目录应可读，且包括损坏载荷。");

            var extractor = new ExtractionService();
            for (int run = 0; run < 2; run++)
            {
                var project = extractor.Extract(game, output, enableSemantic: false);
                var report = Report(project);
                var row = Package(report, "pack.exe");
                Require(project.Assets.Single().Name == "good.txt" && row.GetProperty("exported").GetInt64() == 1 &&
                    row.GetProperty("unexported").GetInt64() == 24, "EVB 好条目未导出或未导出计数错误。");
                Require(row.GetProperty("rejectedEntries").GetInt32() == 24 && report.GetProperty("rejected").GetInt32() == 24,
                    "实际拒绝的 EVB 坏条目未计入包和报告，或续提重复累计。");
                Require(row.GetProperty("warning").GetString()!.Contains("24", StringComparison.Ordinal),
                    "EVB 拒绝摘要缺少条目数。");
                foreach (string field in new[] { "unexportedSample", "rejectedSample" })
                {
                    var sample = row.GetProperty(field);
                    string?[] names = sample.GetProperty("names").EnumerateArray().Select(name => name.GetString()).ToArray();
                    Require(names.Length == 20 && names.Distinct().Count() == 20 && names[0] == "bad-00.png" &&
                        names[^1] == "bad-19.ogg" && !names.Contains("good.txt"), "EVB 名称样本错误或未限制为 20 项。");
                    var types = sample.GetProperty("byExtension");
                    Require(types.GetProperty(".png").GetInt32() == 12 && types.GetProperty(".ogg").GetInt32() == 12,
                        "EVB 扩展名统计应包含样本之外的拒绝条目。");
                }
            }
        });

        test("TASK-072 XP3 受保护载荷保留未验真扩展名统计和原始条目名", () =>
        {
            string input = Directory.CreateDirectory(Path.Combine(work, "xp3")).FullName;
            const string protectedName = "scenario/scene.psb";
            File.WriteAllBytes(Path.Combine(input, "protected.xp3"),
                Xp3Tests.Make(protectedName, Enumerable.Repeat((byte)17, 8192).ToArray(), transform: true, badHash: true));
            File.WriteAllBytes(Path.Combine(input, "readable.xp3"), Xp3Tests.Make("story.txt", "clear content"u8.ToArray()));
            var game = new GameScanner().Scan(input).Candidates.Single(game => game.EngineId == "kirikiri");
            var project = new ExtractionService().Extract(game, Path.Combine(work, "xp3-output"), enableSemantic: false);
            var report = Report(project);
            var protection = Package(report, "protected.xp3").GetProperty("xp3Protection");
            Require(protection.GetProperty("unverifiedByExtension").GetProperty(".psb").GetInt32() == 1 &&
                protection.GetProperty("unverifiedSample").EnumerateArray().Single().GetString() == protectedName,
                "XP3 保护报告缺少未验真成员或覆盖了原有扩展名计数。");
            var plain = Package(report, "readable.xp3");
            Require(!plain.TryGetProperty("xp3Protection", out _) && !plain.TryGetProperty("unexportedSample", out _) &&
                !plain.TryGetProperty("rejectedSample", out _) && !plain.TryGetProperty("fileSize", out _) &&
                !plain.TryGetProperty("headerHex", out _) && !plain.TryGetProperty("isPe", out _),
                "正常封包应省略无诊断数据的新字段。");
        });

        test("TASK-072 EVB 同名好、坏成员分别计数并保留未导出名称", () =>
        {
            string input = Directory.CreateDirectory(Path.Combine(work, "evb-duplicates")).FullName;
            WriteEvb(Path.Combine(input, "pack.exe"), ["same.ogg", "same.ogg"], good: "same.ogg");
            var game = new GameScanner().Scan(input).Candidates.Single(game => game.EngineId == "catalog-archives");
            var project = new ExtractionService().Extract(game, Path.Combine(work, "evb-duplicates-output"), enableSemantic: false);
            var row = Package(Report(project), "pack.exe");
            Require(row.GetProperty("directoryEntries").GetInt64() == 3 && row.GetProperty("exported").GetInt64() == 1 &&
                row.GetProperty("rejectedEntries").GetInt32() == 2 && row.GetProperty("unexported").GetInt64() == 2,
                "同名损坏成员被去重，或已导出的同名原件覆盖了坏条目。");
            foreach (string field in new[] { "unexportedSample", "rejectedSample" })
            {
                var sample = row.GetProperty(field);
                Require(sample.GetProperty("names").EnumerateArray().Select(name => name.GetString()).SequenceEqual(["same.ogg", "same.ogg"]) &&
                    sample.GetProperty("byExtension").GetProperty(".ogg").GetInt32() == 2, "同名成员的样本或扩展名计数错误。");
            }
        });

        test("TASK-072 拒绝扩展名统计合并超限键并保留条目总数", () =>
        {
            string input = Directory.CreateDirectory(Path.Combine(work, "evb-extension-limit")).FullName;
            string[] names = ["one.ogg", "two.ogg", "sigma.σ", "final-sigma.ς", "long." + new string('x', 210),
                .. Enumerable.Range(0, 70).Select(i => $"file.e{i:D2}")];
            WriteEvb(Path.Combine(input, "pack.exe"), names);
            var game = new GameScanner().Scan(input).Candidates.Single(game => game.EngineId == "catalog-archives");
            var project = new ExtractionService().Extract(game, Path.Combine(work, "evb-extension-limit-output"), enableSemantic: false);
            var row = Package(Report(project), "pack.exe");
            foreach (string field in new[] { "unexportedSample", "rejectedSample" })
            {
                var types = row.GetProperty(field).GetProperty("byExtension").EnumerateObject().ToArray();
                Require(types.Length <= 65 && types.All(pair => pair.Name.Length <= 32) &&
                    types.Sum(pair => pair.Value.GetInt32()) == 75 &&
                    types.Single(pair => pair.Name == ".ogg").Value.GetInt32() == 2 &&
                    types.Single(pair => pair.Name == ".σ").Value.GetInt32() == 2 &&
                    types.Single(pair => pair.Name == "（其他扩展名）").Value.GetInt32() == 9,
                    "扩展名统计超限或合并后的计数不完整。");
            }
        });

        test("TASK-072 封包整体读取失败保留原因且不把包名报成损坏的成员", () =>
        {
            string input = Directory.CreateDirectory(Path.Combine(work, "evb-invalidated")).FullName;
            string path = Path.Combine(input, "pack.exe");
            WriteEvb(path);
            var game = new GameScanner().Scan(input).Candidates.Single(game => game.EngineId == "catalog-archives");
            File.WriteAllBytes(path, "EVB\0"u8.ToArray());
            var project = new ExtractionService().Extract(game, Path.Combine(work, "evb-invalidated-output"), enableSemantic: false);
            var row = Package(Report(project), "pack.exe");
            var module = DataJson.Load<JsonElement>(Path.Combine(project.Root, "诊断", "提取模块报告.json"));
            Require(row.GetProperty("rejectedEntries").GetInt32() == 0 &&
                !row.TryGetProperty("rejectedSample", out _) && !row.TryGetProperty("unexportedSample", out _) &&
                row.GetProperty("directoryIsPartial").GetBoolean() && !string.IsNullOrWhiteSpace(row.GetProperty("warning").GetString()) &&
                module.GetProperty("rejectedEntries").EnumerateArray().Single().GetProperty("name").GetString() == "pack.exe",
                "封包读取失败原因丢失，或将包名当成目录成员计数。");
        });

        test("TASK-072 未认领的 DAT 和 FPK 输出只读文件指纹并区分伪 MZ", () =>
        {
            string input = Directory.CreateDirectory(Path.Combine(work, "unclaimed")).FullName;
            byte[] data = "some,text,that,is,not,an,archive"u8.ToArray();
            File.WriteAllBytes(Path.Combine(input, "scene.dat"), data);
            byte[] fakePe = new byte[96];
            "MZ"u8.CopyTo(fakePe);
            fakePe[60] = 64;
            "PE\0\0"u8.CopyTo(fakePe.AsSpan(64));
            File.WriteAllBytes(Path.Combine(input, "unknown.fpk"), fakePe);
            string pe = CatSystemArchiveTests.WritePe(input, "program.dat", null, includeKey: false);
            File.WriteAllBytes(Path.Combine(input, "data.xp3"), Xp3Tests.Make("data.txt", "readable member"u8.ToArray()));
            var game = new GameScanner().Scan(input).Candidates.Single(game => game.EngineId == "kirikiri");
            var project = new ExtractionService().Extract(game, Path.Combine(work, "unclaimed-output"), enableSemantic: false);
            var report = Report(project);
            CheckFingerprint(report, "scene.dat", data.Length, "736F6D652C746578742C746861742C69", isPe: false);
            CheckFingerprint(report, "unknown.fpk", 96, "4D5A0000000000000000000000000000", isPe: false);
            CheckFingerprint(report, "program.dat", new FileInfo(pe).Length, "4D5A0000000000000000000000000000", isPe: true);
            Require(File.ReadAllBytes(Path.Combine(input, "scene.dat")).SequenceEqual(data) &&
                File.ReadAllBytes(Path.Combine(input, "unknown.fpk")).SequenceEqual(fakePe), "来源指纹检查修改了输入。");
        });

        test("TASK-072 原有覆盖率 JSON 可继续读取和写入", () =>
        {
            const string legacy = """{"source":"data.arc","format":"ARC","directoryEntries":1,"exported":1}""";
            var row = JsonSerializer.Deserialize<PackageCoverage>(legacy, DataJson.Options)!;
            using var restored = JsonDocument.Parse(JsonSerializer.Serialize(row, DataJson.Options));
            Require(row.Source == "data.arc" && row.DirectoryEntries == 1 && row.Unexported == 0 &&
                !restored.RootElement.TryGetProperty("unexportedSample", out _) &&
                !restored.RootElement.TryGetProperty("rejectedSample", out _), "旧报告重开后目录数据或可选字段不兼容。");
        });

        test("TASK-072 仅有未识别 FPK 的目录在试提入口保留覆盖记录和读取器拒绝原因", () =>
        {
            string input = Directory.CreateDirectory(Path.Combine(work, "only-fpk")).FullName;
            byte[] fpk = Convert.FromHexString("4A0100A0000000000000000000000000");
            File.WriteAllBytes(Path.Combine(input, "data.fpk"), fpk);
            var scan = new GameScanner().Scan(input);
            var trial = scan.TrialFolder ?? throw new InvalidDataException("未识别 FPK 未进入试提入口。");
            Require(trial.PackageCoverage.Single().Source == "data.fpk" &&
                trial.ReaderTrials.Any(entry => entry.Source == "data.fpk" && entry.Detail.Contains("0xA000014A", StringComparison.Ordinal)),
                "试提入口缺少 FPK 待识别封包或试读拒绝原因。");
            var project = new ExtractionService().Extract(trial, Path.Combine(work, "only-fpk-output"), enableSemantic: false);
            CheckFingerprint(Report(project), "data.fpk", 16, "4A0100A0000000000000000000000000", isPe: false);
        });
    }

    private static void WriteEvb(string archive, string[]? broken = null, string good = "good.txt")
    {
        using var table = new MemoryStream();
        using var index = new BinaryWriter(table);
        broken ??= Enumerable.Range(0, 24).Select(entry => $"bad-{entry:D2}" + (entry % 2 == 0 ? ".png" : ".ogg")).ToArray();
        foreach(string name in broken)WriteMember(name, expanded: 8, stored: 1);
        WriteMember(good, expanded: 13, stored: 13);

        using var output = new BinaryWriter(File.Create(archive));
        output.Write("EVB\0"u8);
        output.Write(new byte[60]);
        output.Write((int)table.Length + 11);
        output.Write(new byte[8]);
        // EVB's 24-bit root count shares its fourth byte with the first node's zero prefix.
        output.Write(new byte[] { checked((byte)(broken.Length+1)), 0, 0 });
        table.WriteTo(output.BaseStream);
        output.Write(new byte[broken.Length]);
        output.Write("valid content"u8);

        void WriteMember(string name, int expanded, int stored)
        {
            index.Write(new byte[16]);
            index.Write(Encoding.Unicode.GetBytes(name));
            index.Write((ushort)0);
            index.Write((byte)2);
            index.Write((ushort)0);
            index.Write(expanded);
            index.Write(new byte[43]);
            index.Write(stored);
        }
    }

    private static JsonElement Report(ProjectSession project) =>
        DataJson.Load<JsonElement>(Path.Combine(project.Root, "诊断", "封包覆盖报告.json"));

    private static JsonElement Package(JsonElement report, string source) =>
        report.GetProperty("packages").EnumerateArray().Single(package => package.GetProperty("source").GetString() == source);

    private static void CheckFingerprint(JsonElement report, string source, long length, string header, bool isPe)
    {
        var row = Package(report, source);
        Require(row.GetProperty("format").GetString() == "待识别封包" && row.GetProperty("directoryEntries").GetInt64() == 0 &&
            row.GetProperty("fileSize").GetInt64() == length && row.GetProperty("headerHex").GetString() == header &&
            row.GetProperty("isPe").GetBoolean() == isPe, source + " 的待识别封包指纹错误。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}

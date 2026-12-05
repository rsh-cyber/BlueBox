using System.IO;
using System.IO.Compression;
using System.Text;
using BlueBox.Core;

internal static class CatalogScenarioTests
{
    private const string Catalog = "独立格式读取器";

    internal static void Run(string root, Action<string, Action> test)
    {
        test("Catalog 静态画像需要同一族的已读主体封包，保留既有画像", () =>
        {
            string? Profile(params PackageCoverage[] packages) =>
                StaticScenarioFiles.Profile(new GameCandidate { Engine = Catalog, PackageCoverage = [.. packages] });
            Require(Profile(Read("NPA"), Read("NPA-SG"), Read("NPK"), Read("PAK/NITRO+"), Read("ZIP")) == "Nitroplus",
                "未将已读 Nitroplus 封包变体归到同一静态画像。");
            Require(Profile(Read("PACK/QLIE")) == "QLIE" && Profile(Read("NOA"), Read("ERI/MULTI"), Read("MIO")) == "Entis / GLS",
                "未以 PACK/QLIE 或 NOA 主体确认静态画像。");
            Require(Profile(Read("ZIP"), Read("MIO"), Read("ERI/MULTI")) == null &&
                Profile(new PackageCoverage { Format = "NPA", DirectoryReadable = false }) == null &&
                Profile(new PackageCoverage { Format = "NOA", DirectoryReadable = true, Temporary = true }) == null &&
                Profile(Read("NPA"), Read("NOA")) == null, "通用包、辅助媒体、未读包或混合引擎触发了画像。");
            Require(Profile(Read("PFS"), Read("NPA")) == StaticScenarioFiles.Artemis, "PFS 的既有解析优先级发生变化。");

            var project = new ProjectSession
            {
                Document = new() { Engine = Catalog, PackageCoverage = [Read("DAT/vf", "story.dat"), Read("NPA")] },
                Assets = [new() { Package = "story.dat", Name = "001.lsb" }],
            };
            Require(StaticScenarioFiles.Profile(project) == null, "新 Catalog 画像抢占了已有 LiveMaker LSB。");
        });

        test("Nitroplus 扫描归属本游戏散装 NSS 与嵌套媒体，ZIP 同名候选不提供脚本证据", () =>
        {
            string game = Path.Combine(root, "Nitroplus 封包归属", "输入");
            OrganizerCatalogFixtures.Write(game, "NPA");
            string scene = Path.Combine(game, "scenes");
            Directory.CreateDirectory(scene);
            string script = Path.Combine(scene, "intro.nss");
            File.WriteAllText(script, "// synthetic loose NSS source");
            File.WriteAllText(Path.Combine(scene, "foreign.s"), "他形式。");
            string media = Path.Combine(game, "stills", "overlay.png");
            Directory.CreateDirectory(Path.GetDirectoryName(media)!);
            File.WriteAllBytes(media, PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [32, 64, 96, 255] }));
            using (var zip = ZipFile.Open(Path.Combine(game, "unrelated.zip"), ZipArchiveMode.Create))
            using (var output = new StreamWriter(zip.CreateEntry("scenes/intro.nss").Open()))
                output.WriteLine("// unrelated ZIP script");

            var candidate = new GameScanner().Scan(game).Candidates.Single(row => row.CanExtract && ScanInventory.Same(row.Root, game));
            Require(candidate.EngineId == "catalog-archives" && candidate.LooseScenarios.SequenceEqual([script]) &&
                (candidate.Packages.Contains(media) || candidate.IndependentSources.ContainsKey(media)),
                "散装来源未归入已核验的游戏入口，或读取了其他引擎的脚本。");
            var project = new ExtractionService().Extract(candidate, Path.Combine(root, "Nitroplus 封包归属", "输出"));
            var inventory = new StaticScenarioInventory(project, StaticScenarioFiles.Profile(project)!);
            var scriptSources = inventory.Assets["scenes/intro.nss"].Where(asset => inventory.IsScriptAsset(asset, "scenes/intro.nss")).ToArray();
            Require(scriptSources is [{ IsLooseScenario: true }] &&
                project.Assets.Any(asset => asset.Package == "unrelated.zip" && asset.ArchiveIndex.HasValue),
                "散装脚本来源丢失，或无关 ZIP 同路径被当作引擎脚本。");
        });

        test("静态剧本严格解码并按原字节定位多字节字符和 BOM", () =>
        {
            CheckBytes(new UTF8Encoding(true, true), "^load,港🌊");
            CheckBytes(new UnicodeEncoding(false, true, true), "^load,港🌊");
            CheckBytes(DataJson.Japanese, "^load,港");
            CheckBytes(new UnicodeEncoding(false, false, true), "^load,港");

            static void CheckBytes(Encoding encoding, string value)
            {
                byte[] raw = [.. encoding.GetPreamble(), .. encoding.GetBytes(value)];
                var decoded = StaticScenarioText.Decode(raw, default);
                int key = value.IndexOf('港');
                Require(decoded.Text == value && decoded.ByteOffset(key) ==
                    encoding.GetPreamble().Length + encoding.GetByteCount(value.AsSpan(0, key)) &&
                    decoded.ByteOffset(value.Length) == raw.Length, "原始字节偏移或读出的台词有误。");
            }
        });

        test("静态剧本拒绝声明编码截断、非法 CP932 字节和二进制控制符", () =>
        {
            foreach (byte[] raw in new byte[][] { [0xef, 0xbb, 0xbf, 0xe3, 0x80], [0xff, 0xfe, 0, 0xd8], [0x81], [0x1b, 0x7f] })
            {
                bool rejected = false;
                try { StaticScenarioText.Decode(raw, default); }
                catch (InvalidDataException) { rejected = true; }
                Require(rejected, "无效编码或二进制控制符进入静态读取。");
            }
        });

        test("归属封包存在未导出条目时撤回唯一引用并保留旧文案", () =>
        {
            string home = Path.Combine(root, "Nitroplus 封包未完整导出");
            string game = Path.Combine(home, "输入");
            NitroplusScenarioTests.CreateGame(game);
            var candidate = new GameScanner().Scan(game).Candidates.First(row => row.CanExtract);
            var project = new ExtractionService().Extract(candidate, Path.Combine(home, "原提取结果"));
            var report = ProjectTextService.Run(project);
            Require(report.Errors.Count == 0 && report.VoiceBindings == 2, "基线未生成可核验的逐句音轨。");

            string dialogue = Path.Combine(project.Root, "文本", "台词与原语音.jsonl");
            string original = SafeFiles.HashFile(dialogue);
            var archive = project.Document.PackageCoverage.Single(row => row.Format == "NPA");
            archive.Exported--;
            archive.RejectedEntries++;
            DataJson.Save(project.ProjectFile, project.Document);
            var reopened = ProjectRepository.Open(project.Root);
            var retry = ProjectTextService.Run(reopened);
            ResourceGroups.Apply(reopened);
            Require(retry.VoiceBindings == 0 && retry.ParsedScripts == 0 &&
                retry.Pending.Any(note => note.Contains("唯一性待核", StringComparison.Ordinal)) &&
                reopened.Assets.All(asset => asset.CategoryEvidence.Length == 0) &&
                SafeFiles.HashFile(dialogue) == original,
                "路径候选可能缺失时，重开仍沿用了媒体证据或覆盖了以前的台词。");
        });
    }

    internal static int CreateFixtures(string root)
    {
        NitroplusScenarioTests.CreateGame(Path.Combine(root, "nitroplus"));
        QlieScenarioTests.CreateGame(Path.Combine(root, "qlie"));
        string entis = Path.Combine(root, "entis");
        EntisScenarioTests.CreateEvidenceGame(entis);
        string loose = Path.Combine(entis, "story", "extra.srcxml");
        Directory.CreateDirectory(Path.GetDirectoryName(loose)!);
        File.WriteAllText(loose, """
            <?xml version="1.0" encoding="UTF-8"?>
            <xscript><code><msg name="駅員" text="次の列車が来ます。"/></code></xscript>
            """, new UTF8Encoding(false, true));
        return 0;
    }

    private static PackageCoverage Read(string format, string path = "") =>
        new() { Source = path, Format = format, DirectoryReadable = true };

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidDataException(reason);
    }
}

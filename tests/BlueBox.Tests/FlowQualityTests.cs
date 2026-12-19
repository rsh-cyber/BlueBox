using System.IO;
using BlueBox.Core;
using static Task029CliTests;

internal static class FlowQualityTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("零产物尝试可作为同源基线，未记录的覆盖不能当作读取成功", () =>
        {
            string home = Directory.CreateDirectory(Path.Combine(root,"diagnostic-only")).FullName;
            string game = Directory.CreateDirectory(Path.Combine(home,"game")).FullName;
            string baseline = Path.Combine(home,"baseline");
            byte[] pe = Task062InspectAndProbeTests.MakeInspectPeImage();
            Array.Resize(ref pe,0xA00 + 262144);
            File.WriteAllBytes(Path.Combine(game,"game.exe"),pe);
            var agent = new AgentCommands(home);
            var result = Task.Run(()=>agent.ExtractAsync(game,baseline,enableSemantic:false)).GetAwaiter().GetResult();
            Require(result.ExitCode==1,"Expected no native output");
            string stage = Directory.CreateDirectory(Path.Combine(home,"stage")).FullName;
            File.WriteAllText(Path.Combine(stage,"proof.txt"),"fixture text");
            DataJson.Save(Path.Combine(stage,"ingest-manifest.json"),new {schemaVersion=1, nativeBaselineProject=baseline,
                provenance=new{tool="fixture"},assetHints=new Dictionary<string,object>{
                    ["proof.txt"]=new{sourceKind="derived",sourcePackage="game.exe"} }});
            string output = Path.Combine(home,"external");
            agent.Ingest(stage,output,sourceRoot:game);
            var ledger = ProjectSourceCoverage.From(ProjectRepository.Open(output));
            Require(ledger.Native is { Reader.Operation:"diagnostic-attempt", ProjectAssets:0, CoveredExports:0 } &&
                ledger.Description.Contains("覆盖未知") && ledger.ProjectAssets==1,"Incorrect or missing baseline");
            string other = Directory.CreateDirectory(Path.Combine(home,"other")).FullName;
            try { ProjectSourceCoverage.ReadBaseline(baseline,other,output,stage,default); throw new Exception("unrelated source accepted"); }
            catch (InvalidDataException) { }
            var doc = DataJson.Load<ProjectDocument>(Path.Combine(baseline,"bluebox.project.json"));
            doc.ExtractionSource = ExtractionSource.Native(null,false);
            doc.PackageCoverage.Clear();
            DataJson.Save(Path.Combine(baseline,"bluebox.project.json"),doc);
            try { ProjectSourceCoverage.ReadBaseline(baseline,game,output,stage,default); throw new Exception("empty normal baseline accepted"); }
            catch (InvalidDataException) { }
        });
        test("共解清单隔离保留游戏 JSON 与原报告", () =>
        {
            string home = Directory.CreateDirectory(Path.Combine(root, "report")).FullName;
            string staged = Directory.CreateDirectory(Path.Combine(home, "stage")).FullName;
            string sample = Path.Combine(staged, "story.txt");
            File.WriteAllText(sample, "The quick brown fox.");
            string report = Path.Combine(staged, "extract-manifest.json");
            DataJson.Save(report, new {source = "game.exe", sourceBytes = 999, sourceSha256 = new string('a', 64),
                summary = new {files = 1}, images = new[] {new { file = "story.txt", offset = "0x00", fileSha256 = SafeFiles.HashFile(sample) }}});
            string gameFile = Path.Combine(Directory.CreateDirectory(Path.Combine(staged, "script")).FullName, "extract-manifest.json");
            File.WriteAllText(gameFile, """{"images":[],"summary":"scene"}""");
            string output = Path.Combine(home, "result");
            var preflight = IngestPreflight.Inspect(staged);
            Require(preflight is { StagedFiles: 3, CandidateAssets: 2, UnmappedBeforeExclusion: 3, UnmappedCandidates: 2 } &&
                preflight.ExcludedReports.SequenceEqual(["extract-manifest.json"]) && preflight.Warnings.Any(w => w.Contains("sourcePackage")),
                "预检未明确报告误入库前后的来源缺口。");
            _ = new AgentCommands(home).Ingest(staged, output);
            var project = ProjectRepository.Open(output);
            Require(project.Assets.Count == 2 && project.Assets.Any(a => a.Sha256 == SafeFiles.HashFile(gameFile)) && File.Exists(report),
                "报告误计素材，或同名游戏 JSON、暂存原件丢失。");
            DataJson.Save(Path.Combine(staged, "ingest-manifest.json"), new { schemaVersion = 1,
                sourceRoot = "nonexistent", nativeBaselineProject = "nonexistent", provenance = new {tool = "fixture"},
                assetHints = new Dictionary<string, object> { ["extract-manifest.json"] = new { category = "script" } } });
            Require(IngestPreflight.Inspect(staged) is { CandidateAssets: 3, HasNativeBaseline: true, HasTool: true, HasSourceRoot: true },
                "显式资产提示未受尊重，或预检访问了游戏目录。");
        });

        test("来源质量按媒体与文本分母统计，逐项核对原样字节、独立图像和候选布局，保留冲突草稿", () =>
        {
            string home = Directory.CreateDirectory(Path.Combine(root, "quality-v2")).FullName;
            string game = Directory.CreateDirectory(Path.Combine(home, "game")).FullName;
            string stage = Directory.CreateDirectory(Path.Combine(home, "stage")).FullName;
            string target = Path.Combine(home, "project");
            string source = Path.Combine(game, "pack.dat");
            byte[] wave = GameAudioPorts.MakeWave(new byte[264], 1, 8000, 16);
            File.WriteAllBytes(source, [7, .. wave]);
            File.WriteAllBytes(Path.Combine(stage, "ok.wav"), wave);
            File.WriteAllBytes(Path.Combine(stage, "wrong.wav"), wave);
            File.WriteAllText(Path.Combine(stage, "index.txt"), "bg.png\nscene.png\n");
            File.WriteAllText(Path.Combine(stage, "frame.txt"), "<Frames Width=\"32\" Height=\"24\"></Frames>");
            static byte[] Picture(byte alpha) => PgdPng.Encode(new() { Width=1,Height=1,Bgra=[16,32,64,alpha] });
            File.WriteAllBytes(Path.Combine(game, "trusted.png"), Picture(33));
            File.WriteAllBytes(Path.Combine(stage, "unknown.png"), Picture(255));
            File.WriteAllBytes(Path.Combine(stage, "failed.png"), Picture(255));
            File.WriteAllBytes(Path.Combine(stage, "ok.png"), Picture(33));
            object Photo(string? reference) => new { sourcePackage = "pack.dat", sourceKind = "derived",
                imageEvidence = new { dimensionsSource = "inferred", stride = 4, channels = "BGR",
                    planeRole = "color", referencePath = reference, referenceSource = reference == null ? null : "independent capture" }};
            object Sound(int offset) => new { sourcePackage = "pack.dat", sourceKind = "derived",
                sourceOffset = offset, sourceLength = wave.Length, byteExact = true };
            object text = new { sourcePackage = "pack.dat", sourceKind = "derived" };
            var hints = new Dictionary<string, object>
            {
                ["ok.wav"] = Sound(1), ["wrong.wav"] = Sound(0), ["index.txt"] = text, ["frame.txt"] = text,
                ["unknown.png"] = Photo(null), ["failed.png"] = Photo("trusted.png"), ["ok.png"] = Photo("trusted.png")
            };
            string manifest = Path.Combine(stage, "ingest-manifest.json");
            void Save() => DataJson.Save(manifest, new { schemaVersion = 1, sourceRoot = game, assetHints = hints });
            var commands = new AgentCommands(home);
            Save();
            _ = commands.Ingest(stage, target);
            var restored = ProjectRepository.Open(target);
            var coverage = ProjectSourceCoverage.From(restored);
            var diagnosis = AgentProjectDiagnostics.Analyze(restored, null, 3, default);
            Require(diagnosis.Dialogue is { ScriptFiles: 0, StoryLines: 0, VoiceLinks: 0 },
                "引用清单和帧描述被当作剧情脚本。");
            Require(coverage.ExternalPackages.Single() is { MediaVerified: 5, TextFiles: 2, RangeVerified: 1, RangeConflicted: 1 } &&
                coverage.Quality is { SchemaVersion: 2, MediaFiles: 5, TextFiles: 2, Images: 3, Audio: 2,
                    RangeVerified: 1, RangeConflicted: 1, PixelsMatched: 1, PixelsConflicted: 1, ImageCandidates: 1,
                    ReferenceLists: 1, FrameDescriptions: 1, DialogueLines: 0, DistinctMediaHashes: 3 },
                "媒体口径、图像冲突、文本角色或源区段核验结果不实。");
            var store = new LocalEngineStore(home);
            var rule = new LocalEngineProposal { Name = "quality", EngineId = "quality", Extensions = [".dat"],
                ExecutionKind = "ai-recipe", AlgorithmNotes = "Check exact ranges and image planes against an independent reference." };
            var draft = store.Propose(rule, source, target);
            Require(draft.Verification.Quality is { PixelsConflicted: 1, RangeConflicted: 1 } &&
                draft.VerificationSummary().Contains("冲突"), "审核界面未收到证据冲突。");
            try { _ = store.ConfirmProposal(draft); throw new Exception("错误的证据仍可启用。"); }
            catch (InvalidDataException error) when (error.Message.Contains("冲突")) { }
            var selected = store.Propose(rule with { EvidenceAssetIds = ["ok.wav", "ok.png"] }, source, target);
            Require(selected.Verification.Quality is { MediaFiles: 2, RangeVerified: 1, PixelsMatched: 1, Conflicts: 0 },
                "缩小提案范围后仍然统计无关资产。");
            File.WriteAllBytes(Path.Combine(game, "trusted.png"), Picture(99));
            try { _ = store.ConfirmProposal(selected); throw new Exception("独立参照变化仍可确认。"); }
            catch (InvalidDataException) { }
            hints["failed.png"] = Photo("../stage/failed.png");
            Save();
            try { _ = IngestPreflight.Inspect(stage); throw new Exception("允许越界自证。"); }
            catch (Exception error) when (error is InvalidDataException or ArgumentException) { }
        });

        test("暂存清单预检与入库共用来源声明，拒绝区段越界并保留派生标记", () =>
        {
            string home = Directory.CreateDirectory(Path.Combine(root, "ranges")).FullName;
            string game = Directory.CreateDirectory(Path.Combine(home, "game")).FullName;
            string source = Path.Combine(game, "sample.dat");
            File.WriteAllText(source, "BLUEBOX DATA BLOCK");
            string staged = Directory.CreateDirectory(Path.Combine(home, "stage")).FullName;
            File.WriteAllText(Path.Combine(staged, "story.txt"), "A valid witness line for the game.");
            string manifest = Path.Combine(staged, "ingest-manifest.json");
            void Save(long offset, long length) => DataJson.Save(manifest, new {schemaVersion = 1, sourceRoot = game,
                provenance = new {tool = "fixture"}, assetHints = new Dictionary<string, object> {
                    ["story.txt"] = new {sourcePackage = "sample.dat", sourceKind = "derived", sourceOffset = offset, sourceLength = length}
                }});
            var commands = new AgentCommands(home);
            string output = Path.Combine(home, "result");
            Save(long.MaxValue, 2);
            try { _ = IngestPreflight.Inspect(staged); throw new Exception("区段溢出未阻止。"); }
            catch (InvalidDataException) { }
            Save(1, 100);
            try { _ = commands.Ingest(staged, output); }
            catch (InvalidDataException) { }
            Require(!Directory.Exists(output), "区段越界仍然发布了项目。");
            Save(1, 12);
            _ = commands.Ingest(staged, output);
            var project = ProjectRepository.Open(output);
            Require(project.Assets.Single().SourceBinding is { Kind: "derived", SourceOffset: 1, SourceLength: 12 } &&
                ProjectSourceCoverage.From(project).Quality is { SourceRanges: 1, DerivedAssets: 1, MediaFiles: 0, TextFiles: 1 } &&
                ProjectSourceCoverage.From(project).ExternalPackages.Single().MediaVerified == 0,
                "来源区段或派生状态重开后丢失。");
            var store = new LocalEngineStore(home);
            var record = store.Propose(new LocalEngineProposal { Name = "test", EngineId = "test", Extensions = [".dat"],
                ExecutionKind = "ai-recipe", AlgorithmNotes = "Read the declared source range for the original bytes." }, source, output);
            Require(record.Verification is { SourceMappedAssets: 1, ValidAssets: 1, IndependentlyReproduced: false } &&
                record.VerificationSummary().Contains("本批产物基础检查通过率 1/1") && record.VerificationSummary().Contains("覆盖未知"),
                "整批映射未核实，或将本批通过率误报为完整率。");
            var asset = project.Assets.Single();
            string oldEvidence = System.Text.Json.JsonSerializer.Serialize(new { asset.Id, asset.Name, asset.OriginalName,
                asset.ArchiveMember, asset.RawPath, asset.PreviewPath, RawDigest = asset.Sha256, PreviewDigest = (string?)null,
                Valid = true }, DataJson.LineOptions) + "\n";
            var legacy = record with
            {
                Verification = record.Verification with { SourceMappedAssets = null, Quality = null },
                EvidenceSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(oldEvidence)))
            };
            LocalEngineVerifier.ValidateStoredProposal(legacy);
            using (var stream = File.OpenRead(source))
                _ = LocalEngineVerifier.Verify(legacy, source, stream, output, default, legacy);
            Require(legacy.VerificationSummary().Contains("旧记录未统计") &&
                !System.Text.Json.JsonSerializer.Serialize(legacy.Verification, DataJson.LineOptions).Contains("sourceMappedAssets"),
                "旧收据序列化或显示时伪造映射计数。");
            asset.SourceBinding = asset.SourceBinding! with { SourceOffset = 2 };
            ProjectRepository.WriteAssetIndex(project);
            using var changed = File.OpenRead(source);
            try
            {
                _ = LocalEngineVerifier.Verify(record, source, changed, output, default, record);
                throw new Exception("来源区段修改后仍然通过原回执核验。");
            }
            catch (InvalidDataException) { }
        });

        test("缺 EOS 音轨留档不计媒体，补入修正音轨后重开、回滚并保留分次证据", () =>
        {
            string home = Directory.CreateDirectory(Path.Combine(root, "opus-rollback")).FullName;
            string staged = Directory.CreateDirectory(Path.Combine(home, "stage")).FullName;
            string patch = Directory.CreateDirectory(Path.Combine(home, "patch")).FullName;
            string output = Path.Combine(home, "project");
            var commands = new AgentCommands(home);
            var evidence = new Dictionary<string, string>();
            void Record(string step, AgentResult result)
            {
                string path = Path.Combine(home, "evidence", $"{evidence.Count + 1:D2}-{step}.json");
                evidence.Add(path, SafeFiles.WriteNew(path,
                    System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(result, DataJson.LineOptions)));
            }

            const string line = "一段用于验证的台词。";
            File.WriteAllText(Path.Combine(staged, "start.ks"), line + "\n");
            string original = Path.Combine(staged, "voice.opus");
            string damagedHash = SafeFiles.WriteNew(original, Task034IntakeTests.Opus(audioFlags: 0));
            var ingest = commands.Ingest(staged, output);
            Record("ingest", ingest);
            var initial = ProjectRepository.OpenForOutput(output);
            var damaged = initial.Assets.Single(a => a.Id == "voice.opus");
            string projectId = initial.Document.ProjectId;
            string diagnostic = Path.Combine(output, "诊断", "外部共解入库.json");
            string firstReport = SafeFiles.HashFile(diagnostic);
            Require(damaged is { Kind: "other", Error.Length: > 0, PreviewPath: "" } && damaged.Sha256 == damagedHash &&
                ingest.Warnings?.Any(w => w.Contains("voice.opus")) == true &&
                initial.Assets.Single(a => a.Id == "start.ks").Kind == "script" &&
                ProjectSourceCoverage.From(initial).Quality is { Audio: 0 }, "缺 EOS 的音轨被误计为有效媒体，或首批脚本丢失。");

            string fixedHash = SafeFiles.WriteNew(Path.Combine(patch, "fixed.opus"), Task034IntakeTests.Opus());
            DataJson.Save(Path.Combine(patch, "patch-manifest.json"), new
            {
                schemaVersion = 1, addAssets = new[] { new { path = "fixed.opus" } },
                addDialogue = new[] { new { sourceScript = "start.ks", sourceLine = 1, original = line, voiceRelativePath = "fixed.opus" } }
            });
            Record("patch", commands.Patch(output, patch));
            var reopened = ProjectRepository.OpenForOutput(output);
            var valid = reopened.Assets.Single(a => a.Kind == "audio");
            string snapshot = reopened.Document.CoExtraction!.Patches.Single().SnapshotId;
            Require(reopened.Document.ProjectId == projectId && reopened.Assets.Count == 3 &&
                ProjectSourceCoverage.From(reopened).Quality is { Audio: 1 } && valid.ExternalMediaFormat == "opus" &&
                SafeFiles.HashFile(valid.RawPath) == fixedHash && reopened.Lines.Single().ExternalVoiceAssetId == valid.Id &&
                SafeFiles.HashFile(damaged.RawPath) == damagedHash, "更正补丁未独立补入有效音轨、关联台词或保存原始证据。");

            Record("rollback", commands.Rollback(output, snapshot));
            var restored = ProjectRepository.OpenForOutput(output);
            Require(restored.Document.ProjectId == projectId && restored.Document.CoExtraction!.Patches.Count == 0 &&
                restored.Lines.Count == 0 && restored.Assets.Count == 2 && restored.Assets.All(a => a.Kind != "audio") &&
                restored.Assets.Single(a => a.Id == "start.ks").Sha256 == initial.Assets.Single(a => a.Id == "start.ks").Sha256 &&
                SafeFiles.HashFile(original) == damagedHash && SafeFiles.HashFile(damaged.RawPath) == damagedHash &&
                SafeFiles.HashFile(diagnostic) == firstReport && evidence.Count == 3 &&
                evidence.All(item => SafeFiles.HashFile(item.Key) == item.Value),
                "回滚未恢复原项目，或原始入库诊断和各次调用证据被覆盖。");
        });

        test("入库质量摘要按媒体指纹去重，保留未验证项", () =>
        {
            var project = new ProjectSession { Root = root, Document = new() { CoExtraction = new() { Origin = "ingest" } } };
            foreach (var kind in new[] {"image", "image", "audio"})
                project.Assets.Add(new() {Kind = kind, ExternalMediaFormat = kind == "image" ? "png" : "wav",
                    Sha256 = new string(kind == "image" ? 'A' : 'B', 64)});
            var quality = ProjectSourceCoverage.From(project).Quality;
            Require(quality is {MediaFiles: 3, DistinctMediaHashes: 2, Images: 2, Audio: 1} &&
                quality.Warnings.Any(w => w.Contains("透明度")) && quality.Warnings.Any(w => w.Contains("台词")),
                "媒体去重或未验提示丢失。");
        });
    }
}

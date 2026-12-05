using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class Task029ModelRemovalTests
{
    private const string OriginalScript = "[花 vo=a01]「ここから始めましょう。」\n窓の外では一晩中雨が降っていた。\n駅の時計は正午に止まった。\n[花 vo=a02]「それでは、また明日。」\n[花 vo=a03]「それで終わりました。」";
    private const string PatchScript = "[花 vo=a01]「我们从这里开始。」\n窗外的雨下了一整晚。\n车站的时钟在中午停了下来。\n[花 vo=a02]「我们明天再说。」\n[花 vo=a03]「现在已经结束了。」";

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-029 移除 Qwen 策略运行时并完整分发 E5 文件", () =>
        {
            var assembly = typeof(ProjectDocument).Assembly;
            bool removed = assembly.GetType("BlueBox.Core.StudentActions") == null &&
                assembly.GetType("BlueBox.Core.VoiceProbePolicy") == null &&
                assembly.GetManifestResourceInfo("BlueBox.StudentActions") == null &&
                typeof(StudentProjectReview).GetMethods(System.Reflection.BindingFlags.Static |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.DeclaredOnly).Length == 0 &&
                !Directory.Exists(Path.Combine(AppContext.BaseDirectory, "tools", "student"));
            Check(removed, "核心仍包含旧策略推理组件，或输出目录仍分发学生工具。");

            string model = Path.Combine(AppContext.BaseDirectory, "models", "e5");
            string[] names = ["E5-LICENSE.txt", "microsoft.ml.onnxruntime-LICENSE.txt",
                "microsoft.ml.onnxruntime-ThirdPartyNotices.txt", "model_int8.onnx", "protobuf-LICENSE.txt",
                "source.json", "tokenizer.json", "tokenizers-LICENSE.txt"];
            Check(names.All(name => File.Exists(Path.Combine(model, name))), "E5 分发文件不完整。");
        });

        test("TASK-029 旧项目学生复核字段可读且不参与重新整理", () =>
        {
            string folder = Path.Combine(root, "task029-legacy-student-review");
            string path = Path.Combine(folder, "bluebox.project.json");
            const string historical = """
                {
                  "schemaVersion": 1,
                  "projectId": "legacy-review-project",
                  "title": "旧版项目",
                  "studentReview": {
                    "status": "本地 CPU 实时复核",
                    "evidenceKey": "legacy-evidence",
                    "weights": "legacy-fingerprint",
                    "reviews": {"order": ["剧情导航", "逐句对应"], "outside": ["忽略"]},
                    "catalog": [{"engine": "Kirikiri / XP3"}]
                  }
                }
                """;
            SafeFiles.WriteNew(path, Encoding.UTF8.GetBytes(historical));
            var project = ProjectRepository.Open(folder);
            var legacy = project.Document.StudentReview;
            Check(legacy is { Status: "本地 CPU 实时复核", EvidenceKey: "legacy-evidence", Weights: "legacy-fingerprint" } &&
                legacy.Reviews["order"][0] == "剧情导航" && legacy.Catalog[0].GetProperty("engine").GetString() == "Kirikiri / XP3" &&
                File.ReadAllText(path) == historical, "打开历史文件时丢失了复核数据或改写了项目。");

            var report = ProjectOrganizer.Run(project);
            Check(report.EvidenceReview?.Mode == "仅规则对照", "整理使用了旧版学生复核状态。");
            var saved = DataJson.Load<JsonElement>(path);
            Check(!saved.TryGetProperty("studentReview", out _) && saved.GetProperty("title").GetString() == "旧版项目",
                "重新整理仍写入旧版学生复核字段，或丢失项目名称。");
        });

        test("TASK-029 历史文案报告可读语义检索记录", () =>
        {
            const string historical = """
                {"state":"partial","semantic":{"model":"legacy-e5","state":"本机 CPU 已检索","windows":2,"evaluatedPatchLines":5,"suggestions":3}}
                """;
            var report = JsonSerializer.Deserialize<TextParsingReport>(historical, DataJson.Options);
            Check(report?.Semantic is { Model: "legacy-e5", State: "本机 CPU 已检索", Windows: 2, EvaluatedPatchLines: 5, Suggestions: 3 },
                "历史文案报告中的语义检索记录无法读取。");
        });

        test("TASK-029 单次文案解析关闭 E5 并保留规则对照", () =>
        {
            var project = CreatePatchProject(Path.Combine(root, "task029-rules-only-patch"));
            CheckRulesOnly(project, ProjectTextService.Run(project, enableSemantic: false));
        });

        test("TASK-029 默认文案解析使用 E5 检索待核候选", () =>
        {
            var project = CreatePatchProject(Path.Combine(root, "task029-semantic-patch"));
            var report = ProjectTextService.Run(project);
            CheckRulePairs(project, report);
            var hints = project.Lines.Where(line => line.PatchSuggestion != null).ToArray();
            Check(report.Semantic is { State: "本机 CPU 已检索", Windows: 1, EvaluatedPatchLines: 2 } &&
                report.Semantic.Suggestions == hints.Length &&
                hints.Any(line => line.PatchOnly && line.PatchSuggestion!.Text == "窓の外では一晩中雨が降っていた。"),
                "默认解析未能使用 E5 为待核译文检索原句。" + report.Semantic.State);
        });

        test("TASK-029 附加入口继承提取选项并跳过 E5", () =>
        {
            string source = Path.Combine(root, "task029-additional-patch-source");
            Directory.CreateDirectory(source);
            void Package(string archive, string script) => File.WriteAllBytes(Path.Combine(source, archive),
                Xp3Tests.Make("scene.ks", [..Encoding.UTF8.GetPreamble(), ..Encoding.UTF8.GetBytes(script)]));
            Package("data.xp3", OriginalScript);
            Package("patch.xp3", PatchScript);
            var entrance = new GameScanner().Scan(source).Candidates.Single(candidate => candidate.EngineId == "kirikiri" && candidate.CanExtract);
            var main = new GameCandidate { Root = entrance.Root, EngineId = "unknown", AdditionalEntrances = [entrance] };
            var parent = new ExtractionService().Extract(main, Path.Combine(root, "task029-additional-patch-project"), enableSemantic: false);
            var child = ProjectRepository.Open(GameEntrances.ChildFolder(parent.Root, entrance.EngineId));
            CheckRulesOnly(child, DataJson.Load<TextParsingReport>(Path.Combine(child.Root, "诊断", "文案解析报告.json")));
        });

        test("TASK-029 整理仍按显式复核字典选择并验证图像依赖", () =>
        {
            var project = new ProjectSession { Root = Path.Combine(root, "task029-explicit-review"), Document = new() };
            var basis = Add(project, "data", "base.bin", "image", "base");
            var chosen = Add(project, "data", "first.bin", "image", "first");
            var excluded = Add(project, "data", "second.bin", "image", "second");
            var missing = Add(project, "data", "third.bin", "image", "third");
            chosen.DependencyAssetId = basis.Id;
            excluded.DependencyAssetId = basis.Id;
            missing.DependencyAssetId = "absent";

            var checks = new Dictionary<string, string> { [chosen.Id] = "base-image", [missing.Id] = "base-image" };
            var report = ProjectOrganizer.Run(project, reviewChecks: checks);
            const string evidence = "已解析的差分记录指向本项目中的基底";
            Check(report.Issues.Count == 0 && chosen.CategoryEvidence == evidence &&
                excluded.CategoryEvidence != evidence && missing.CategoryEvidence != evidence, "显式方案未按资源 ID 验证基底。");
        });
    }

    private static ProjectSession CreatePatchProject(string folder)
    {
        var project = new ProjectSession { Root = folder, Document = new() { Engine = "Kirikiri / XP3" } };
        Add(project, "data.xp3", "scene.ks", "script", OriginalScript);
        Add(project, "patch.xp3", "scene.ks", "script", PatchScript);
        return project;
    }

    private static void CheckRulePairs(ProjectSession project, TextParsingReport report)
    {
        Check(report.Errors.Count == 0, string.Join("\n", report.Errors));
        Check(project.Lines.Count(line => !line.PatchOnly && line.PatchReadings is { Count: > 0 }) == 3 &&
            project.Lines.Count(line => line.PatchOnly) == 2, "规则未保留三条已确认对照和两条待核译文。");
    }

    private static void CheckRulesOnly(ProjectSession project, TextParsingReport report)
    {
        CheckRulePairs(project, report);
        Check(report.Semantic is { State: "仅规则对照", Windows: 0, EvaluatedPatchLines: 0, Suggestions: 0 } &&
            project.Lines.All(line => line.PatchSuggestion == null), "纯规则运行仍生成了语义候选。");
    }

    private static AssetRecord Add(ProjectSession project, string package, string name, string kind, string contents)
    {
        string id = package + "/" + name;
        string path = SafeFiles.Child(project.Root, id);
        var asset = new AssetRecord
        {
            Id = id, Name = name, Package = package, RawPath = path, Kind = kind,
            Category = kind == "script" ? "剧情脚本" : "其他图像",
            Sha256 = SafeFiles.WriteNew(path, Encoding.UTF8.GetBytes(contents))
        };
        project.Assets.Add(asset);
        return asset;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}

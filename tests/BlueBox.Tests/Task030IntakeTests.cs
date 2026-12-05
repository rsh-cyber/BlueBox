using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static class Task030IntakeTests
{
    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        string work = Path.Combine(root, "task030-intake");
        string PathFor(string path) => Path.Combine(work, path.Replace('/', Path.DirectorySeparatorChar));

        test("TASK-030 CLI announces co-extraction and the layered rules contract", () =>
        {
            var result = Invoke("capabilities", "--quiet");
            Expect(result, 0, "capabilities");
            var operations = result.Data.GetProperty("operations").EnumerateArray().Select(item => item.GetString()).ToArray();
            Require(new[] { "ingest", "patch", "rollback", "rules export" }.All(operations.Contains),
                "The CLI capability list does not cover Phase 2.");
            var rules = result.Data.GetProperty("organizeRules");
            Require(rules.GetProperty("schemaVersion").GetInt32() == 1 &&
                rules.GetProperty("defaultPath").GetString() == "Data/organize-rules.json" &&
                rules.GetProperty("precedence")[0].GetString() == "--rules", "Rule precedence was not exported.");
        });

        test("TASK-030 ingest verifies magic, manifest originals, dialogue and temporary registration", () =>
        {
            string staged = PathFor("mixed");
            string target = PathFor("mixed-result");
            string settings = PathFor("registration/settings.json");
            Directory.CreateDirectory(staged);
            Write(staged, "images/poster.data", Png());
            Write(staged, "voice/track.data", Wave());
            WriteText(staged, "script/scene.ks", "第一句来自原始脚本。\n第二句来自原始脚本。\n");
            Write(staged, "profiles/fake.png", "MZ-不可信二进制"u8.ToArray());
            Write(staged, "voice/broken.ogg", "OggS截断"u8.ToArray());
            WriteText(staged, "logs/ignore.txt", "ignored");
            WriteText(staged, "remote.jsonl", string.Join("\n", new[]
            {
                Dialogue("script/scene.ks", 1, "讲者", "第一句来自原始脚本。", "First line.", "voice/track.data"),
                Dialogue("script/scene.ks", 2, "", "第二句来自原始脚本。", null, "../invalid.wav"),
                Dialogue("script/scene.ks", 1, "伪造者", "脚本不存在的句子", null, null)
            }));
            DataJson.Save(Path.Combine(staged, ExternalIngest.ManifestName), new
            {
                schemaVersion = 1, title = "合成供测试", engine = "外部测试引擎", ignore = new[] { "logs" },
                provenance = new { agent = "fixture", tool = "unit-test", note = "source witness" }, dialogue = "remote.jsonl",
                assetHints = new Dictionary<string, object>
                {
                    ["images/poster.data"] = new { category = "界面", group = "封面/首页", evidence = "清单校验" },
                    ["voice/broken.ogg"] = new { category = "语音", package = "scene" }
                }
            });
            var sources = Directory.EnumerateFiles(staged, "*", SearchOption.AllDirectories).ToDictionary(path => path, SafeFiles.HashFile);
            var result = Invoke("ingest", staged, "--output", target, "--register", "--settings-path", settings, "--quiet");
            Expect(result, 2, "ingest");
            var project = ProjectRepository.Open(target);
            var browse = ProjectRepository.OpenForBrowse(target);
            var output = ProjectRepository.OpenForOutput(target);
            ResourceGroups.Apply(project);
            var poster = project.Assets.Single(asset => asset.Id == "images/poster.data");
            var broken = project.Assets.Single(asset => asset.Id == "voice/broken.ogg");
            Require(!project.Document.Imported && project.Document.CoExtraction?.Provenance?.Agent == "fixture" &&
                project.Document.AssetCount == 4 && browse.Assets.Count == 4 && output.Assets.Count == 4 &&
                project.Assets.All(asset => !asset.Name.Contains("fake", StringComparison.Ordinal) &&
                    !asset.Name.Contains("ignore", StringComparison.Ordinal)) &&
                sources.All(pair => SafeFiles.HashFile(pair.Key) == pair.Value), "Native ingest or read-only input proof failed.");
            Require(poster.Kind == "image" && poster.Width == 2 && poster.Height == 1 && poster.BrowseCategory == "界面" &&
                poster.CategoryEvidence.Contains("清单校验", StringComparison.Ordinal) &&
                poster.Sha256 == sources[Path.Combine(staged, "images", "poster.data")], "Magic, hints or original bytes were lost.");
            Require(broken.Kind == "other" && broken.Error.Length > 0 && broken.ExternalClassification == null && broken.Package == "外部共解",
                "An invalid audio file was promoted based on its extension or hint.");
            Require(project.Lines.Count == 2 && project.Lines[0].Speaker == "讲者" && project.Lines[0].VoicePaths.Count == 1 &&
                project.Lines[0].HasPatchText && project.Lines[1].SpeakerBindingStatus == "narrator" &&
                project.Lines[1].VoicePaths.Count == 0 && project.Lines[1].VoiceStatus == "missing-reference" &&
                project.Document.DialogueHash == SafeFiles.HashFile(SafeFiles.Child(target, CoExtractionProject.DialogueRelative)),
                "Dialogue identity, translation or exact voice proof was not retained.");
            var organized = DataJson.ReadLines<JsonElement>(Path.Combine(target, "整理结果", "文案", "文案与配音.jsonl")).First();
            var voicePath = organized.GetProperty("voice").EnumerateArray().Single().GetString()!;
            Require(SafeFiles.HashFile(SafeFiles.Child(Path.Combine(target, "整理结果"), voicePath)) ==
                SafeFiles.HashFile(project.Lines[0].VoicePaths.Single()), "Converted voice was dropped from the organized dialogue index.");
            using (var track = ProjectRepository.OpenAudioForPreview(browse, browse.Lines[0], browse.Lines[0].VoicePaths.Single()))
                Require(track.Length == Wave().Length, "Validated voice is unreadable.");
            Require(DataJson.Load<UserSettings>(settings).Recent.Single().Root == project.Root &&
                result.Data.GetProperty("registration").GetProperty("registered").GetBoolean(), "Isolated registration was missing.");
        });

        test("TASK-030 ingest stages and reopens E-mote L2 models plus PGD and rejects Meta hints", () =>
        {
            string staged = PathFor("model");
            string target = PathFor("model-result");
            Write(staged, "actors/pose.data", Task027PipelineTests.AffineFixture());
            Write(staged, "still.pgd", PgdTests.Ge32(1, 1, [47, 27, 5, 255]));
            DataJson.Save(Path.Combine(staged, ExternalIngest.ManifestName), new
            {
                schemaVersion = 1, assetHints = new Dictionary<string, object>
                {
                    ["still.pgd"] = new { category = "META图像" }
                }
            });
            var result = Invoke("ingest", staged, "--output", target, "--quiet");
            Expect(result, 2, "ingest");
            var project = ProjectRepository.OpenForBrowse(target);
            var model = project.Assets.Single(asset => asset.Id == "actors/pose.data");
            var membership = model.DynamicPortraits?.Single() ?? throw new IOException("Model membership missing.");
            var preview = project.Assets.Single(asset => DynamicPortraitModels.IsGeneratedPreview(asset));
            var png = project.Assets.Single(asset => asset.Id == "still.pgd");
            Require(membership.Summary?.PreviewAssetId == preview.Id && preview.CanPreview &&
                preview.Width == 2 && preview.Height == 1 && preview.Sha256 == SafeFiles.HashFile(preview.RawPath) &&
                File.Exists(Path.Combine(target, ProjectOrganizer.Folder, DynamicPortraitModels.Category,
                    membership.Group, membership.Summary!.PreviewFile!)),
                "L2 preview or intact model membership was not published.");
            Require(png.CanPreview && png.MediaExtension == ".png" && png.ExternalClassification == null &&
                png.Meta == null && SafeFiles.HashFile(png.RawPath) == SafeFiles.HashFile(Path.Combine(staged, "still.pgd")),
                "PGD conversion, preservation or Meta claim rejection failed.");
        });

        test("TASK-030 ingest saves an explicit rules layer and never decodes on opt-out", () =>
        {
            string staged = PathFor("save-rules");
            string target = PathFor("saved-result");
            string rules = PathFor("rules/apply.json");
            Write(staged, "posters/panel.png", Png());
            Write(staged, "hold.pgd", PgdTests.Ge32(1, 1, [0, 15, 30, 255]));
            WriteText(Path.GetDirectoryName(rules)!, Path.GetFileName(rules),
                """{"schemaVersion":1,"classificationRules":[{"id":"poster","pathPrefixes":["posters/"],"targetCategory":"展示","targetGroup":"首页"}],"categoryFolders":{"展示":"精选/图集"}}""");
            var result = Invoke("ingest", staged, "--output", target, "--rules", rules, "--save-rules", "--no-decode", "--quiet");
            Expect(result, 2, "ingest");
            var project = ProjectRepository.OpenForOutput(target);
            ResourceGroups.Apply(project);
            Require(project.Assets.Single(asset => asset.Name == "hold.pgd").PreviewPath.Length == 0 &&
                project.Assets.Single(asset => asset.Name.EndsWith("panel.png", StringComparison.Ordinal)).BrowseCategory == "展示" &&
                File.Exists(Path.Combine(target, "整理结果", "精选", "图集", "首页", "panel.png")) &&
                SafeFiles.HashFile(Path.Combine(target, OrganizeRules.FileName)) == SafeFiles.HashFile(rules),
                "Rules were not persisted or applied, or opt-out converted the PGD.");
        });

        test("TASK-030 a patch can add a second proven model with the same source filename", () =>
        {
            string stage = PathFor("model-collision-input");
            string patch = PathFor("model-collision-patch");
            string target = PathFor("model-collision-project");
            Write(stage, "models/pose.psb", Task027PipelineTests.AffineFixture());
            Write(patch, "models/pose.psb", Task027PipelineTests.AffineFixture());
            DataJson.Save(Path.Combine(patch, "patch-manifest.json"), new { schemaVersion = 1, addAssets = new[] { new { path = "models/pose.psb" } } });
            Expect(Invoke("ingest", stage, "--output", target, "--quiet"), 0, "ingest");
            Expect(Invoke("patch", target, "--patch", patch, "--quiet"), 0, "patch");
            var session = ProjectRepository.Open(target);
            var models = session.Assets.Where(asset => asset.DynamicPortraits?.Any(member => member.Summary?.PreviewAssetId != null) == true).ToArray();
            Require(models.Length == 2 && models.SelectMany(asset => asset.DynamicPortraits!)
                .Select(member => member.Group).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 2 &&
                models.All(model => DynamicPortraitModels.IsPreviewFor(model, model.DynamicPortraits!.Single(),
                    session.Assets.Single(preview => preview.Id == model.DynamicPortraits!.Single().Summary!.PreviewAssetId))),
                "The two PSB owners were collapsed by filename.");
        });

        test("TASK-030 reserves the full story filename from a routed source asset", () =>
        {
            string stage = PathFor("reserved-leaf-input");
            string target = PathFor("reserved-leaf-project");
            string rules = PathFor("reserved-leaf/rules.json");
            WriteText(stage, "全文.txt", "资料原件");
            WriteText(stage, "scene.ks", "应当写入自动全文的台词");
            using var row = JsonDocument.Parse(Dialogue("scene.ks", 1, "甲", "应当写入自动全文的台词", null, null));
            DataJson.Save(Path.Combine(stage, ExternalIngest.ManifestName), new { schemaVersion = 1, dialogue = new[] { row.RootElement } });
            WriteText(Path.GetDirectoryName(rules)!, Path.GetFileName(rules),
                """{"schemaVersion":1,"classificationRules":[{"id":"route","fileNameGlobs":["全文.txt"],"targetCategory":"资料副本","overrideBuiltin":true}],"categoryFolders":{"资料副本":"文案/按脚本顺序"}}""");
            Expect(Invoke("ingest", stage, "--output", target, "--rules", rules, "--quiet"), 0, "ingest");
            string story = Path.Combine(target, "整理结果", "文案", "按脚本顺序");
            Require(File.ReadAllText(Path.Combine(story, "全文.txt")).Contains("应当写入自动全文的台词", StringComparison.Ordinal) &&
                Directory.GetFiles(story, "全文_*.txt").Any(path => File.ReadAllText(path) == "资料原件"),
                "An asset occupied the generated story filename.");
        });

        test("TASK-030 header-only ISO media provides no playable track or external voice", () =>
        {
            string stage = PathFor("limited-media-input");
            string target = PathFor("limited-media-project");
            WriteText(stage, "story.ks", "台词");
            foreach (string kind in new[] { "vide", "soun" })
            {
                string path = kind == "vide" ? "bogus.mp4" : "bogus.m4a";
                byte[] ftyp = Box("ftyp", "isom\0\0\0\0"u8.ToArray());
                byte[] mdat = Box("mdat", [1, 2, 3, 4]);
                byte[] hdlr = Box("hdlr", [.. new byte[8], .. Encoding.ASCII.GetBytes(kind)]);
                Write(stage, path, [.. ftyp, .. mdat, .. Box("moov", Box("trak", Box("mdia", hdlr)))]);
            }
            using var proof = JsonDocument.Parse(Dialogue("story.ks", 1, "甲", "台词", null, "bogus.m4a"));
            DataJson.Save(Path.Combine(stage, ExternalIngest.ManifestName), new { schemaVersion = 1, dialogue = new[] { proof.RootElement } });
            Expect(Invoke("ingest", stage, "--output", target, "--quiet"), 2, "ingest");
            var project = ProjectRepository.Open(target);
            Require(project.Assets.Where(asset => asset.Name.StartsWith("bogus", StringComparison.Ordinal))
                    .All(asset => !asset.CanPreview && asset.Error.Length > 0) &&
                project.Lines.Single().VoiceStatus == "missing-reference" && project.Lines.Single().VoicePaths.Count == 0,
                "An ISO handler and data box were elevated to verified media.");
        });

        test("TASK-030 ingest rejects overlapping paths and protectively refuses an inferred source root", () =>
        {
            string staged = PathFor("overlap");
            string game = PathFor("original-game");
            string target = PathFor("overlap-result");
            Write(staged, "panel.png", Png());
            Directory.CreateDirectory(game);
            DataJson.Save(Path.Combine(staged, ExternalIngest.ManifestName), new { schemaVersion = 1, sourceRoot = game });
            Expect(Invoke("ingest", staged, "--output", Path.Combine(staged, "export"), "--quiet"), 1);
            string settings = Path.Combine(game, "settings.json");
            Expect(Invoke("ingest", staged, "--output", target, "--register", "--settings-path", settings, "--quiet"), 1);
            string report = Path.Combine(game, "report.json");
            Expect(Invoke("ingest", staged, "--output", target, "--output-json", report, "--quiet"), 1);
            Expect(Invoke("ingest", staged, "--output", target, "--settings-path", PathFor("settings.json"), "--quiet"), 1);
            Require(!Directory.Exists(target) && !File.Exists(settings) && !File.Exists(report),
                "Preflight created a project, report or settings under a protected input.");
        });

        test("TASK-030 ingest rejects unsafe manifest members and leaves nonempty project folders alone", () =>
        {
            string staged = PathFor("manifest-guards");
            string target = PathFor("guard-result");
            Write(staged, "panel.png", Png());
            DataJson.Save(Path.Combine(staged, ExternalIngest.ManifestName), new
            {
                schemaVersion = 1, assetHints = new Dictionary<string, object> { ["../outside.png"] = new { category = "展示" } }
            });
            Expect(Invoke("ingest", staged, "--output", target, "--quiet"), 1);
            Require(!Directory.Exists(target), "Unsafe manifest made a project directory.");
            var unrelated = WriteText(target, "keep.txt", "用户文件");
            Expect(Invoke("ingest", staged, "--output", target, "--quiet"), 1);
            Require(File.ReadAllText(unrelated) == "用户文件", "An existing project target was modified.");
        });

        test("TASK-030 ingest accepts a trailing separator on a new or empty output", () =>
        {
            string staged = PathFor("trailing-input");
            Write(staged, "panel.png", Png());
            string empty = PathFor("trailing-empty");
            Directory.CreateDirectory(empty);
            foreach (string target in new[] { PathFor("trailing-new"), empty })
            {
                Expect(Invoke("ingest", staged, "--output", target + "/", "--quiet"), 0, "ingest");
                Require(ProjectRepository.Open(target).Assets.Count == 1, "The requested native project was not published.");
            }
        });

        test("TASK-030 ingest rejects a nested staged reparse point before publication", () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            string staged = PathFor("junction-staged");
            string outside = PathFor("junction-other");
            string target = PathFor("junction-result");
            Write(staged, "native.png", Png());
            string witness = Write(outside, "not-in-stage.png", Png());
            string junction = Path.Combine(staged, "outside");
            StartJunction(junction, outside);
            try
            {
                var result = Invoke("ingest", staged, "--output", target, "--quiet");
                Expect(result, 1, "ingest");
                Require(File.Exists(witness) && !Directory.Exists(target), "Staged reparse point reached another directory.");
            }
            finally { Directory.Delete(junction, recursive: false); }
        });

        test("TASK-030 WPF opens external text, shows translation and refuses an edited declared voice", () =>
        {
            string staged = PathFor("wpf-fixture");
            string target = PathFor("wpf-result");
            WriteText(staged, "story.ks", "人物的原文。");
            Write(staged, "line.wav", Wave());
            using var record = JsonDocument.Parse(Dialogue("story.ks", 1, "人物", "人物的原文。", "人物译文。", "line.wav"));
            DataJson.Save(Path.Combine(staged, ExternalIngest.ManifestName), new { schemaVersion = 1, dialogue = new[] { record.RootElement } });
            Expect(Invoke("ingest", staged, "--output", target, "--quiet"), 0, "ingest");
            var window = new MainWindow(true, PathFor("wpf-settings.json"));
            try
            {
                window.Show();
                pump(window.OpenProjectAsync(target));
                var project = window.CurrentSession ?? throw new IOException("WPF could not open the ingest project.");
                var line = project.Lines.Single();
                Require(window.CurrentPage == WorkspacePage.Results && line.Speaker == "人物" &&
                    line.PatchReadings?.Single().Text == "人物译文。" &&
                    ((ComboBox)window.FindName("SpeakerPicker")).Items.Contains("人物"),
                    "WPF text, speaker or translation is incomplete.");
                string selected = line.VoicePaths.Single();
                using (var verified = ProjectRepository.OpenAudioForPreview(project, line, selected))
                    Require(verified.Length == Wave().Length, "Voice could not be opened for playback.");
                File.WriteAllBytes(selected, Wave(salt: 11));
                bool refused = false;
                try { ProjectRepository.OpenAudioForPreview(project, line, selected).Dispose(); }
                catch (InvalidDataException) { refused = true; }
                var reopened = ProjectRepository.OpenForOutput(target);
                Require(refused && reopened.Lines.Single().VoicePaths.Count == 0 &&
                    reopened.Lines.Single().VoiceStatus == "missing-reference", "Edited asset passed WPF voice fingerprint validation.");
            }
            finally { window.Close(); }
        });
    }

    private static string Dialogue(string sourceScript, int sourceLine, string speaker, string original, string? translation, string? voiceRelativePath) =>
        JsonSerializer.Serialize(new { sourceScript, sourceLine, speaker, original, translation, voiceRelativePath, evidence = "fixture proof" });

    private static byte[] Png() => PgdPng.Encode(new PgdRaster { Width = 2, Height = 1, Bgra = [11, 22, 33, 255, 44, 55, 66, 255] });

    private static byte[] Wave(short salt = 0)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8); writer.Write(36 + 800);
        writer.Write("WAVEfmt "u8); writer.Write(16); writer.Write((short)1); writer.Write((short)1);
        writer.Write(8000); writer.Write(16000); writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(800);
        for (int i = 0; i < 400; i++) writer.Write((short)(i * 3 + salt));
        return stream.ToArray();
    }

    private static string Write(string folder, string name, byte[] bytes)
    {
        string path = SafeFiles.Child(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string WriteText(string folder, string name, string text) => Write(folder, name, Encoding.UTF8.GetBytes(text));

    private static byte[] Box(string tag, byte[] body)
    {
        byte[] bytes = new byte[body.Length + 8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes, bytes.Length);
        Encoding.ASCII.GetBytes(tag).CopyTo(bytes, 4);
        body.CopyTo(bytes, 8);
        return bytes;
    }

    private static void StartJunction(string path, string target)
    {
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (string arg in new[] { "-NoProfile", "-Command",
            "$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path $env:BLUEBOX_TEST_LINK -Target $env:BLUEBOX_TEST_LINK_TARGET | Out-Null" })
            start.ArgumentList.Add(arg);
        start.Environment["BLUEBOX_TEST_LINK"] = path;
        start.Environment["BLUEBOX_TEST_LINK_TARGET"] = target;
        using var process = Process.Start(start) ?? throw new IOException("Failed to run the junction fixture.");
        if (!process.WaitForExit(10_000) || process.ExitCode != 0) throw new IOException("Failed to make the controlled junction.");
    }
}

using System.Diagnostics;
using System.IO;
using System.Text.Json;
using BlueBox.Core;

internal static class Task048ExtractionTests
{
    private sealed class ImmediateProgress(Action<WorkProgress> report) : IProgress<WorkProgress>
    {
        public void Report(WorkProgress value) => report(value);
    }

    internal static void Run(string root, Action<string, Action> test)
    {
        string area = Path.Combine(root, "task048-extraction");
        test("TASK-048 Native extraction resumes ordinary XP3 outputs without rewriting existing assets", () =>
        {
            var (game, project, _) = Fixture(area, "plain");
            var extraction = new ExtractionService();
            var first = extraction.Extract(game, project);
            string original = first.Assets.Single().RawPath;
            var secondArchive = Path.Combine(game.Root, "second.xp3");
            File.WriteAllBytes(secondArchive, Xp3Tests.MakeOrdinary(("nested/new.bin", "new"u8.ToArray(), false)));
            game.Packages.Add(secondArchive);

            var resumed = extraction.Extract(game, project);
            Require(resumed.Assets.Count == 2 && File.ReadAllText(original) == "first",
                "The existing asset was lost or modified on resume.");
            Require(resumed.Assets.Any(a => a.Package == "second.xp3" && File.ReadAllText(a.RawPath) == "new"),
                "The ordinary supplement did not publish its asset.");
        });

        foreach (string directory in new[] { "资源/first.xp3/nested", "文本", "诊断" })
            test("TASK-048 Native extraction rejects a junction in " + directory, () =>
            {
                var (game, project, outside) = Fixture(area, "junction-" + directory.Replace('/', '-'));
                string link = Path.Combine(project, directory);
                Directory.CreateDirectory(Path.GetDirectoryName(link)!);
                DataJson.Save(Path.Combine(project, "bluebox.project.json"),
                    new ProjectDocument { Title = game.Title, SourceRoot = game.Root, Engine = game.Engine });
                File.WriteAllText(Path.Combine(outside, "keep.txt"), "outside");
                CreateDirectoryLink(link, outside);
                try
                {
                    ExpectReparseRejection(() => new ExtractionService().Extract(game, project));
                    Require(Directory.EnumerateFileSystemEntries(outside).Select(Path.GetFileName).SequenceEqual(["keep.txt"]),
                        "Extraction published output in the junction target.");
                }
                finally { Directory.Delete(link); }
            });

        test("TASK-048 A preview converter preserves raw data when its output directory is redirected", () =>
        {
            var (game, project, outside) = Fixture(area, "preview");
            byte[] pixels = new byte[21];
            pixels[2] = 2;
            pixels[12] = pixels[14] = 1;
            pixels[16] = 24;
            pixels[20] = 255;
            File.WriteAllBytes(game.Packages.Single(), Xp3Tests.MakeOrdinary(("picture.tga", pixels, false)));
            var extraction = new ExtractionService();
            var normal = extraction.Extract(game, Path.Combine(Path.GetDirectoryName(project)!, "normal")).Assets.Single();
            Require(File.Exists(normal.PreviewPath) && Path.GetExtension(normal.PreviewPath) == ".png",
                "The same ordinary conversion did not produce a PNG in a normal project.");

            Directory.CreateDirectory(project);
            DataJson.Save(Path.Combine(project, "bluebox.project.json"),
                new ProjectDocument { Title = game.Title, SourceRoot = game.Root, Engine = game.Engine });
            string link = Path.Combine(project, "PNG");
            CreateDirectoryLink(link, outside);
            try
            {
                var result = extraction.Extract(game, project).Assets.Single();
                Require(File.ReadAllBytes(result.RawPath).SequenceEqual(pixels) &&
                    result.Error.Contains("重解析点", StringComparison.Ordinal) &&
                    !Directory.EnumerateFileSystemEntries(outside).Any(),
                    "The converter did not reject its redirected PNG target and preserve the raw file.");
            }
            finally { Directory.Delete(link); }
        });

        test("TASK-048 A blocked voice evidence path preserves the previously published dialogue", () =>
        {
            var p = VoiceFixture(Path.Combine(area, "voice-blocked"), 0);
            string dialogue = DialoguePath(p);
            string original = SafeFiles.HashFile(dialogue);
            string outside = Path.Combine(area, "outside-voice");
            string link = VoiceIndexDirectory(p);
            Directory.CreateDirectory(outside);
            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            CreateDirectoryLink(link, outside);
            try
            {
                ExpectReparseRejection(() => ProjectTextService.Run(p));
                Require(SafeFiles.HashFile(dialogue) == original &&
                    DataJson.Load<ProjectDocument>(p.ProjectFile).DialogueHash == original &&
                    p.Lines[0].VoicePaths.Count == 0,
                    "A failed evidence build changed previously published dialogue.");
            }
            finally { Directory.Delete(link); }

            ProjectTextService.Run(p);
            CheckPublishedVoice(p);
        });

        test("TASK-048 Cancelling voice evidence generation preserves dialogue and permits retry", () =>
        {
            var p = VoiceFixture(Path.Combine(area, "voice-cancelled"), 24_000);
            string original = SafeFiles.HashFile(DialoguePath(p));
            string evidence = VoiceIndexDirectory(p);
            Directory.CreateDirectory(evidence);
            using var cancel = new CancellationTokenSource();
            using var watcher = new FileSystemWatcher(evidence, "*.tmp")
            {
                NotifyFilter = NotifyFilters.FileName,
            };
            watcher.Created += (_, _) => cancel.Cancel();
            watcher.EnableRaisingEvents = true;
            try
            {
                ProjectTextService.Run(p, token: cancel.Token);
                throw new InvalidDataException("Voice evidence generation completed without observing cancellation.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            finally { watcher.EnableRaisingEvents = false; }

            Require(SafeFiles.HashFile(DialoguePath(p)) == original &&
                DataJson.Load<ProjectDocument>(p.ProjectFile).DialogueHash == original &&
                p.Lines[0].VoicePaths.Count == 0,
                "Cancellation left a changed dialogue file or in-memory voice row.");
            ProjectTextService.Run(p);
            CheckPublishedVoice(p);
        });

        test("TASK-048 Manifest replacement failure rolls dialogue back to its recorded hash", () =>
        {
            var p = VoiceFixture(Path.Combine(area, "voice-manifest-locked"), 0);
            string original = SafeFiles.HashFile(DialoguePath(p));
            bool rejected = false;
            using (var manifest = new FileStream(p.ProjectFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { ProjectTextService.Run(p); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { rejected = true; }
                Require(rejected && SafeFiles.HashFile(DialoguePath(p)) == original &&
                    DataJson.Load<ProjectDocument>(p.ProjectFile).DialogueHash == original && p.Lines[0].VoicePaths.Count == 0,
                    "A manifest write failure left an unrecorded dialogue revision.");
            }
            ProjectTextService.Run(p);
            CheckPublishedVoice(p);
        });

        test("TASK-048 The persisted XP3 fingerprint covers the first reusable asset record", () =>
        {
            var (game, project, _) = Fixture(area, "fingerprint");
            string archive = game.Packages.Single();
            string hash = SafeFiles.HashFile(archive);
            bool observed = false;
            var progress = new ImmediateProgress(value =>
            {
                if (value.Stage != "提取与整理") return;
                using var stream = new FileStream(Path.Combine(project, "assets.jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                var asset = JsonSerializer.Deserialize<AssetRecord>(reader.ReadLine() ?? "null", DataJson.Options);
                Require(reader.ReadLine() == null, "The first checkpoint contained an unexpected second asset.");
                Require(asset is { Package: "first.xp3" } && asset.Sha256 == SafeFiles.HashFile(asset.RawPath),
                    "The checkpoint did not include the extracted asset.");
                var checkpoint = DataJson.Load<ProjectDocument>(Path.Combine(project, "bluebox.project.json"));
                Require(checkpoint.SourceFingerprints.GetValueOrDefault(archive) == hash,
                    "An XP3 asset reached the saved index before its verified source fingerprint.");
                observed = true;
            });
            new ExtractionService().Extract(game, project, progress);
            Require(observed, "The extraction did not report its first index checkpoint.");

            File.WriteAllBytes(archive, Xp3Tests.MakeOrdinary(("nested/first.bin", "other"u8.ToArray(), false)));
            var identities = OperatingSystem.IsWindows() ? new[] { archive, Path.Combine(game.Root, "FIRST.XP3") } : [archive];
            foreach (string identity in identities)
            {
                game.Packages[0] = identity;
                try { new ExtractionService().Extract(game, project); }
                catch (IOException ex) when (ex.Message.Contains("输入文件已变化", StringComparison.Ordinal))
                {
                    var asset = DataJson.ReadLines<AssetRecord>(Path.Combine(project, "assets.jsonl")).Single();
                    Require(File.ReadAllText(asset.RawPath) == "first", "A replacement source overwrote prior data.");
                    continue;
                }
                throw new InvalidDataException("A replacement XP3 archive was accepted on resume.");
            }
        });
    }

    private static (GameCandidate Game, string Project, string Outside) Fixture(string area, string name)
    {
        string folder = Path.Combine(area, name);
        string source = Path.Combine(folder, "source");
        string outside = Path.Combine(folder, "outside");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(outside);
        string archive = Path.Combine(source, "first.xp3");
        File.WriteAllBytes(archive, Xp3Tests.MakeOrdinary(("nested/first.bin", "first"u8.ToArray(), false)));
        var game = new GameCandidate
        {
            Root = source, Title = "fixture", Engine = "Kirikiri / XP3", EngineId = "kirikiri",
            Packages = [archive], CanExtract = true, EstimatedEntries = 1
        };
        return (game, Path.Combine(folder, "project"), outside);
    }

    private static ProjectSession VoiceFixture(string root, int extraRows)
    {
        var p = new ProjectSession { Root = root, Document = new() { Title = "fixture", Engine = "合成素材" } };
        const string script = "story.ks";
        const string voice = "voice/a.wav";
        AddAsset("story.xp3", script, "script", "[playse storage=voice/a.wav]"u8.ToArray());
        AddAsset("voice.xp3", voice, "audio", MakeWave());
        p.Lines.Add(new()
        {
            Id = "cue", Original = "第一句。", Speaker = "人物", SourceScript = "story.xp3/" + script,
            VoiceCall = new("story.xp3/" + script, "KAG call/playse", voice, Line: 1), VoiceName = voice, VoiceStatus = "missing-reference"
        });
        for (int i = 0; i < extraRows; i++)
            p.Lines.Add(new() { Id = "other-" + i, SourceScript = "story.xp3/" + script, Original = "普通台词。", Speaker = "人物" });
        ScenarioText.Save(p, p.Lines);
        DataJson.Save(p.ProjectFile, p.Document);
        return p;

        void AddAsset(string package, string name, string kind, byte[] bytes)
        {
            string id = package + "/" + name;
            string raw = SafeFiles.Child(p.Root, Path.Combine("资源", id));
            p.Assets.Add(new()
            {
                Id = id, Package = package, Name = name, Kind = kind, DecodedSize = bytes.Length,
                RawPath = raw, Sha256 = SafeFiles.WriteNew(raw, bytes)
            });
        }
    }

    private static byte[] MakeWave()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(40);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(8_000);
        writer.Write(16_000);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(4);
        writer.Write(0);
        return stream.ToArray();
    }

    private static void CheckPublishedVoice(ProjectSession p)
    {
        var saved = DataJson.Load<ProjectDocument>(p.ProjectFile);
        string hash = SafeFiles.HashFile(DialoguePath(p));
        Require(saved.DialogueHash == hash, "The manifest does not match the committed dialogue.");
        Require(p.Lines[0].VoicePaths.Count == 1, "The verified voice link was not committed.");
        string index = Path.Combine(VoiceIndexDirectory(p), saved.VoiceTraceIndexHash + ".jsonl");
        Require(File.Exists(index) && SafeFiles.HashFile(index) == saved.VoiceTraceIndexHash,
            "The manifest does not identify the committed voice evidence.");
        using var header = JsonDocument.Parse(File.ReadLines(index).First());
        Require(header.RootElement.GetProperty("dialogue").GetString() == hash,
            "The voice evidence references an earlier dialogue revision.");
    }

    private static string DialoguePath(ProjectSession p) => Path.Combine(p.Root, "文本", "台词与原语音.jsonl");
    private static string VoiceIndexDirectory(ProjectSession p) => Path.Combine(p.Root, "诊断", "逐句语音索引");

    private static void ExpectReparseRejection(Action action)
    {
        try { action(); }
        catch (InvalidDataException ex) when (ex.Message.Contains("重解析点", StringComparison.Ordinal)) { return; }
        throw new InvalidDataException("The output junction was not rejected.");
    }

    private static void CreateDirectoryLink(string path, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(path, target);
            return;
        }
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
            "$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path $env:BLUEBOX_048_LINK -Target $env:BLUEBOX_048_TARGET | Out-Null" })
            start.ArgumentList.Add(arg);
        start.Environment["BLUEBOX_048_LINK"] = path;
        start.Environment["BLUEBOX_048_TARGET"] = target;
        using var process = Process.Start(start) ?? throw new IOException("Could not start the directory link fixture.");
        Require(process.WaitForExit(10_000) && process.ExitCode == 0, "Could not create the fixture junction.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}

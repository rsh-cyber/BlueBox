using System.Collections.Concurrent;
using System.IO;
using System.Text;
using BlueBox.Core;
using BlueBox.Core.Workflows;
using DemoData = BlueBox.Desktop.DemoData;
using static BlueBox.Tests.Task070DiscFixtures;

namespace BlueBox.Tests;

internal static class Task070DiscTests
{
    private const string StagePrefix = ".bluebox-disc-staging-";
    private const string Stage = "暂存盘内资源";
    private const string KagPackage = "GAME/DATA.XP3";
    private const string KagLine = "ディスクの中で春を見つけた。";
    private const string InstallerText = "安装盘";
    private static readonly byte[] Picture = Task024ProjectTests.Picture(41);
    private static readonly byte[] Track02 = Pcm(2, 0x11, 0x73);
    private static readonly byte[] Track03 = Pcm(1, 0x76, 0x2b);
    private static readonly byte[] Notice = "Disc resources\n"u8.ToArray();

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "task070-disc")).FullName;
        test("TASK-070 BIN/CUE extracts named KAG dialogue, voice, image and distinct CD-DA tracks in one project", () =>
        {
            var (source, output) = Paths(work, "cue");
            byte[] inner = InnerIso();
            byte[] invalidIndex = Convert.FromHexString("5850330D0A200A1A8B67010000100000000000");
            string image = MixedCue(source, "mixed", Iso((KagPackage, KagArchive()),
                ("GAME/FAKE.XP3", invalidIndex), ("INNER.ISO", inner), ("NOTICE.TXT", Notice)),
                Track02, Track03);
            var candidate = ScanImage(image, "BIN/CUE", 2, "kirikiri", KagPackage);
            var project = Extract(candidate, output);
            VerifyKag(project);
            VerifyDirectFile(project, "INNER.ISO", inner);
            VerifyDirectFile(project, "NOTICE.TXT", Notice);
            Require(project.Assets.All(asset => !asset.Name.EndsWith("inner-only.png", StringComparison.OrdinalIgnoreCase)),
                "An inner ISO was processed as a child image of a penetrated CUE.");
            VerifyTracks(project, 2, Track02, Track03);
            VerifyCoverage(project, image, KagPackage, 4);

            var reopened = ProjectRepository.Open(output);
            VerifyKag(reopened);
            VerifyTracks(reopened, 2, Track02, Track03);
            VerifyCoverage(reopened, image, KagPackage, 4);
        });

        test("TASK-070 ISO extracts NSA imagery and reads the companion script with a numbered NScripter voice", () =>
        {
            const string narration = "港に明かりが見える。";
            const string voicedLine = "「そろそろ帰るよ。」";
            var (source, output) = Paths(work, "iso");
            string fixture = Path.Combine(source, "fixture.nsa");
            byte[] voice = DemoData.Tone();
            NscripterTests.Build(fixture, new NscripterTests.Item("plate.png", 0, Picture, Picture.Length),
                new NscripterTests.Item("voice/0001.wav", 0, voice, voice.Length));
            byte[] archive = File.ReadAllBytes(fixture);
            File.Delete(fixture);
            byte[] script = Text($"*define\nnsa\ngame\n*start\nbg \"plate.png\",1\n{narration}@\ndv0001:{voicedLine}@\nend");
            string image = WriteImage(source, "nscripter.iso", Iso(("ARC.NSA", archive), ("0.TXT", script)));

            var project = Extract(ScanImage(image, "ISO9660", 0, "nscripter", "ARC.NSA"), output);
            VerifyImage(project, "plate.png");
            VerifyCoverage(project, image, "ARC.NSA", 2);
            var reopened = ProjectRepository.Open(output);
            Require(reopened.Lines.Select(line => line.Original).SequenceEqual([narration, voicedLine]) &&
                reopened.Lines.All(line => string.IsNullOrEmpty(line.Speaker)) && reopened.Lines[0].VoicePaths.Count == 0,
                "The reopened project lost or misattributed text from the NScripter script, which declares no speakers.");
            var voiceAsset = reopened.Assets.Single(asset => asset.Name == "voice/0001.wav");
            Require(reopened.Lines[1].VoicePaths.Single() == voiceAsset.RawPath &&
                File.ReadAllBytes(voiceAsset.RawPath).AsSpan().SequenceEqual(voice),
                "The reopened project lost its original numbered NSA voice binding.");
        });

        test("TASK-070 Siglus ISO stages the G00 companion required to open Scene.pck", () =>
        {
            const string speaker = "岬";
            const string spoken = "窓を開けてください。";
            const string narration = "遠くに波の音がする。";
            var (source, output) = Paths(work, "siglus-iso");
            byte[] scene = SiglusGameTests.DisplayScene(speaker, spoken, narration);
            byte[] archive = SiglusArchiveTests.MakePack([("intro", scene)]);
            byte[] g00 = SiglusGameTests.TrueColor();
            string image = WriteImage(source, "siglus.iso", Iso(("Scene.pck", archive), ("g00/bg01.g00", g00)));

            var project = Extract(ScanImage(image, "ISO9660", 0, "siglus", "Scene.pck"), output);
            Require(project.Lines.Any(line => line.Speaker == speaker && line.Original == spoken) &&
                project.Lines.Any(line => line.Kind == "narration" && line.Original == narration),
                "Disc extraction did not read the named dialogue and narration from the Siglus scene.");
            var script = project.Assets.Single(asset => asset.Name == "intro.ss");
            Require(File.ReadAllBytes(script.RawPath).AsSpan().SequenceEqual(scene), "The extracted Siglus scene bytes changed.");
            var graphic = project.Assets.Single(asset => asset.EntranceEngine == SiglusGame.Engine && asset.Kind == "image");
            Require(graphic.Name == "bg01.g00" && File.ReadAllBytes(graphic.RawPath).AsSpan().SequenceEqual(g00) &&
                graphic.CanPreview && File.ReadAllBytes(graphic.PreviewPath).AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
                "The Siglus companion did not produce a PNG preview and preserve the G00 original.");
            VerifyCoverage(project, image, "Scene.pck", 1);
        });

        test("TASK-070 MDF/MDS preserves companion deduplication and merges extracted KAG assets with a CD-DA track", () =>
        {
            var (source, output) = Paths(work, "mds");
            string image = Task069TocFixtures.Mds(source, Iso(("DATA.XP3", KagArchive())), Track02, 2352);
            var project = Extract(ScanImage(image, "MDF/MDS", 1, "kirikiri", "DATA.XP3"), output);
            VerifyKag(project);
            VerifyTracks(project, 2, Track02);
            VerifyCoverage(project, image, "DATA.XP3", 4);
        });

        test("TASK-070 re-extracting and reopening the same CUE keeps stable asset paths and one copy of each track", () =>
        {
            var (source, output) = Paths(work, "repeat");
            string image = MixedCue(source, "repeat", Iso((KagPackage, KagArchive())), Track02, Track03);
            var first = Extract(ScanImage(image, "BIN/CUE", 2, "kirikiri", KagPackage), output);
            var originalAssets = AssetPaths(first);
            var originalLineIds = first.Lines.Select(line => line.Id).ToArray();
            var second = Extract(ScanImage(image, "BIN/CUE", 2, "kirikiri", KagPackage), output);
            Require(AssetPaths(second).SequenceEqual(originalAssets), "Retry replaced the published asset identities or paths.");
            var reopened = ProjectRepository.Open(output);
            Require(AssetPaths(reopened).SequenceEqual(originalAssets) && reopened.Lines.Select(line => line.Id).SequenceEqual(originalLineIds),
                "The project retained duplicate or unstable asset or dialogue identities after reopening.");
            VerifyKag(reopened);
            VerifyTracks(reopened, 2, Track02, Track03);
            VerifyCoverage(reopened, image, KagPackage, 4);
        });

        test("TASK-070 InstallShield mixed disc reports an installer and streams visible files and CD-DA", () =>
        {
            var (source, output) = Paths(work, "installer");
            byte[] exe = "MZ installer fixture"u8.ToArray();
            byte[] firstCab = "ISc( first cabinet fixture"u8.ToArray();
            byte[] secondCab = "ISc( second cabinet fixture"u8.ToArray();
            string image = MixedCue(source, "setup", Iso(("SETUP.EXE", exe), ("DATA1.CAB", firstCab),
                ("DATA2.CAB", secondCab)), Track02);
            var candidate = ScanImage(image, "BIN/CUE", 1, null);
            var disc = candidate.OpticalDiscs.Single();
            Require(disc.Installer == "InstallShield" && disc.Description.Contains(InstallerText, StringComparison.Ordinal) &&
                candidate.Detail.Contains(InstallerText, StringComparison.Ordinal), "The installation disc hint is missing.");
            var project = ExtractDirect(candidate, output);
            VerifyDirectFile(project, "SETUP.EXE", exe);
            VerifyDirectFile(project, "DATA1.CAB", firstCab);
            VerifyDirectFile(project, "DATA2.CAB", secondCab);
            VerifyTracks(project, 2, Track02);
        });

        test("TASK-070 traditional installer data is preserved with no game package count", () =>
        {
            var (source, output) = Paths(work, "traditional-installer");
            byte[] exe = "MZ install fixture"u8.ToArray();
            byte[] pack = "installer distribution payload"u8.ToArray();
            string image = WriteImage(source, "install.iso", Iso(("INSTALL.EXE", exe), ("PACK.DAT", pack)));
            var candidate = ScanImage(image, "ISO9660", 0, null);
            var disc = candidate.OpticalDiscs.Single();
            Require(disc.Installer == "传统安装程序" && disc.Description.Contains(InstallerText, StringComparison.Ordinal),
                "Traditional installer payload was counted as a game package or did not receive an installer hint.");
            var project = ExtractDirect(candidate, output);
            VerifyDirectFile(project, "INSTALL.EXE", exe);
            VerifyDirectFile(project, "PACK.DAT", pack);
        });

        test("TASK-070 outer ISO retains an inner ISO byte-for-byte without following its archives", () =>
        {
            var (source, output) = Paths(work, "nested");
            byte[] inner = InnerIso();
            string image = WriteImage(source, "outer.iso", Iso(("INNER.ISO", inner)));
            var project = ExtractDirect(ScanImage(image, "ISO9660", 0, null), output);
            VerifyDirectFile(project, "INNER.ISO", inner);
            Require(project.Assets.Count == 1 && project.Lines.Count == 0 && project.Document.PackageCoverage.Count == 1,
                "Outer ISO analysis descended into the inner ISO instead of preserving the file.");
        });

        test("TASK-070 cancellation removes staging after a disc file has been copied", () => VerifyAbort(work, cancel: true));
        test("TASK-070 an IO failure removes staging after a disc file has been copied", () => VerifyAbort(work, cancel: false));

        test("TASK-070 pure audio CUE and loose-data ISO keep the direct extraction path", () =>
        {
            var (audioSource, audioOutput) = Paths(work, "audio-only");
            string cue = Task069IsoCueFixtures.CreateAudioCue(audioSource, out byte[] pcm);
            var audio = ExtractDirect(ScanImage(cue, "CueAudio", 2, null), audioOutput);
            VerifyTracks(audio, 1, pcm, pcm);
            Require(audio.Assets.Count == 2, "Audio companion files became duplicate assets.");

            var (fileSource, fileOutput) = Paths(work, "loose-only");
            string image = WriteImage(fileSource, "files.iso", Iso(("NOTICE.TXT", Notice), ("PLATE.PNG", Picture)));
            var files = ExtractDirect(ScanImage(image, "ISO9660", 0, null), fileOutput);
            VerifyDirectFile(files, "NOTICE.TXT", Notice);
            VerifyImage(files, "PLATE.PNG");
            Require(files.Assets.Count == 2, "Loose optical assets were lost or exported twice.");
        });

        test("TASK-070 real CLI scan and extract accept one image path with an unrelated sibling image", () =>
        {
            var (source, output) = Paths(work, "cli");
            string image = MixedCue(source, "cli mixed", Iso((KagPackage, KagArchive())), Track02, Track03);
            WriteImage(source, "sibling.iso", InnerIso());

            var scan = ReadOnlyScan(Path.GetDirectoryName(source)!, () => Task029CliTests.Invoke("scan", image, "--quiet"));
            Task029CliTests.Expect(scan, 0, "scan");
            var candidate = scan.Data.GetProperty("candidates").EnumerateArray().Single();
            var disc = candidate.GetProperty("opticalDiscs").EnumerateArray().Single();
            var archive = disc.GetProperty("archives").EnumerateArray().Single();
            Require(scan.Data.GetProperty("selectedFolder").GetString() == source &&
                scan.Data.GetProperty("selectedDiscImage").GetString() == image &&
                disc.GetProperty("source").GetString() == image && disc.GetProperty("packageCount").GetInt32() == 1 &&
                disc.GetProperty("audioTracks").GetInt32() == 2 && archive.GetProperty("engineId").GetString() == "kirikiri",
                "CLI scan omitted optical hints or selected the unrelated sibling image.");

            var extraction = Task029CliTests.Invoke("extract", image, "--output", output, "--no-compose", "--quiet");
            Task029CliTests.Expect(extraction, 0, "extract");
            var project = ProjectRepository.Open(output);
            VerifyKag(project);
            VerifyTracks(project, 2, Track02, Track03);
            VerifyCoverage(project, image, KagPackage, 4);
            Require(project.Assets.All(asset => !asset.Name.EndsWith("inner-only.png", StringComparison.OrdinalIgnoreCase)),
                "CLI extraction expanded the sibling ISO.");
        });
    }

    private static (string Source, string Output) Paths(string work, string name)
    {
        string home = Path.Combine(work, name);
        return (Directory.CreateDirectory(Path.Combine(home, "source")).FullName, Path.Combine(home, "export"));
    }

    private static string WriteImage(string directory, string name, byte[] bytes)
    {
        string image = Path.Combine(directory, name);
        File.WriteAllBytes(image, bytes);
        return image;
    }

    private static byte[] Text(string text) => [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text)];

    private static byte[] KagArchive() => Xp3Tests.MakeOrdinary(
        ("story.ks", Text($"*opening\n[speaker name=春][voice file=0101]\n{KagLine}[pl]\n"), true),
        ("macro.ks", Text("[macro name=voice][playse storage=%file][endmacro]"), true),
        ("frame.png", Picture, false), ("voice/0101.ogg", Task023Fsb5Tests.VorbisTone(), false));

    private static byte[] InnerIso() => Iso(("INNER.XP3", Xp3Tests.MakeOrdinary(
        ("inner-only.png", Picture, false), ("story.ks", Text("*start\n[speaker name=夏]\n内側だけの台詞。[pl]\n"), true))));

    private static GameCandidate ScanImage(string image, string format, int audioTracks, string? engine, string? package = null)
    {
        string source = Path.GetDirectoryName(image)!;
        var scan = ReadOnlyScan(Path.GetDirectoryName(source)!, () => new GameScanner().Scan(source));
        var candidate = GameScanner.SelectDefaultExtractionCandidate(scan.Candidates, scoped: false)
            ?? throw new InvalidOperationException("Default scan did not select an optical candidate. " + string.Join("; ", scan.Notes));
        Require(candidate.CanExtract && candidate.Packages.SequenceEqual([image], StringComparer.OrdinalIgnoreCase),
            "Default scan did not select one image or claimed a companion twice. " + string.Join("; ", scan.Notes));
        var disc = candidate.OpticalDiscs.Single();
        Require(disc.Source == image && disc.Format == format && disc.AudioTracks == audioTracks &&
            disc.Description.Contains("CD-DA", StringComparison.Ordinal), $"Incorrect optical hint for {image}. {disc.Description}");
        if (engine == null)
            Require(disc.PackageCount == 0 && disc.Archives.Count == 0, "A package-free disc gained an archive hint.");
        else
        {
            var archive = disc.Archives.Single();
            Require(disc.PackageCount == 1 && archive.Session == 1 && archive.Track == 1 && archive.EngineId == engine &&
                string.Equals(archive.Path, package, StringComparison.OrdinalIgnoreCase),
                $"Expected {engine} at {package}, observed {archive.EngineId} at {archive.Path}.");
        }
        return candidate;
    }

    private static T ReadOnlyScan<T>(string directory, Func<T> scan)
    {
        // A marker created after the call drains the watcher notifications, including transient disk writes during scanning.
        string marker = Guid.NewGuid().ToString("N") + ".scan-marker";
        string markerPath = Path.Combine(directory, marker);
        var unexpected = new ConcurrentQueue<string>();
        using var markerSeen = new ManualResetEventSlim();
        using var watcher = new FileSystemWatcher(directory) { IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName };
        watcher.Created += (_, change) =>
        {
            if (string.Equals(change.Name, marker, StringComparison.Ordinal)) markerSeen.Set();
            else unexpected.Enqueue(change.FullPath);
        };
        watcher.EnableRaisingEvents = true;
        try
        {
            T result = scan();
            File.WriteAllBytes(markerPath, []);
            Require(markerSeen.Wait(TimeSpan.FromSeconds(10)), "File watcher did not receive the post-scan marker.");
            Require(unexpected.IsEmpty, "Scanning wrote files or directories: " + string.Join(", ", unexpected));
            return result;
        }
        finally
        {
            watcher.EnableRaisingEvents = false;
            File.Delete(markerPath);
        }
    }

    private static ProjectSession Extract(GameCandidate candidate, string output, IProgress<WorkProgress>? progress = null,
        CancellationToken token = default) => Task.Run(() => ProjectWorkflow.ExtractAsync(candidate, output, autoCompose: false,
            progress: progress, token: token)).GetAwaiter().GetResult().Project;

    private static ProjectSession ExtractDirect(GameCandidate candidate, string output)
    {
        bool startedStaging = false;
        var project = Extract(candidate, output, new InlineProgress(value =>
            startedStaging |= value.Stage == Stage || StagingDirectories(output).Any()));
        Require(!startedStaging, "A package-free disc switched from direct extraction to staging.");
        RequireNoStaging(output);
        return project;
    }

    private static void VerifyAbort(string work, bool cancel)
    {
        var (source, output) = Paths(work, cancel ? "cancel" : "io-failure");
        string image = MixedCue(source, "interrupt", Iso((KagPackage, KagArchive()), ("GAME/NOTICE.TXT", Notice)), Track02);
        var candidate = ScanImage(image, "BIN/CUE", 1, "kirikiri", KagPackage);
        using var token = new CancellationTokenSource();
        var failure = new IOException("Controlled failure during optical staging");
        bool written = false;
        var progress = new InlineProgress(value =>
        {
            if (value.Stage != Stage || value.Current == 0 || written) return;
            written = StagingDirectories(output).Any(staging => Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories).Any());
            if (cancel) token.Cancel();
            else throw failure;
        });
        Exception? observed = null;
        try { Extract(candidate, output, progress, token.Token); }
        catch (OperationCanceledException error) when (cancel) { observed = error; }
        catch (IOException error) when (!cancel && ReferenceEquals(error, failure)) { observed = error; }
        Require(written && observed != null, "Extraction did not abort after observing a copied staging payload.");
        RequireNoStaging(output);
    }

    private static void VerifyImage(ProjectSession project, string name)
    {
        var asset = project.Assets.Single(asset => asset.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        Require(asset.Kind == "image" && File.ReadAllBytes(asset.RawPath).AsSpan().SequenceEqual(Picture),
            $"Image {name} was omitted or its PNG bytes changed.");
    }

    private static void VerifyKag(ProjectSession project)
    {
        VerifyImage(project, "frame.png");
        var line = project.Lines.Single();
        Require(line.Original == KagLine && line.Speaker == "春" && line.VoicePaths.Count == 1 &&
            File.Exists(line.VoicePaths[0]) && Path.GetFileName(line.VoicePaths[0]) == "0101.ogg",
            "Named KAG dialogue or its actual voice binding was lost or duplicated.");
    }

    private static void VerifyDirectFile(ProjectSession project, string name, byte[] bytes)
    {
        var asset = project.Assets.Single(asset => string.Equals(asset.OriginalName, name, StringComparison.OrdinalIgnoreCase));
        Require(File.ReadAllBytes(asset.RawPath).AsSpan().SequenceEqual(bytes), $"Visible disc file {name} changed.");
    }

    private static (string Id, string RawPath, string PreviewPath)[] AssetPaths(ProjectSession project) => project.Assets
        .OrderBy(asset => asset.Id, StringComparer.Ordinal).Select(asset => (asset.Id, asset.RawPath, asset.PreviewPath)).ToArray();

    private static void VerifyTracks(ProjectSession project, int firstTrack, params byte[][] pcm)
    {
        var tracks = project.Assets.Where(asset => asset.ArchiveLayout == "CD-DA").ToArray();
        string music = Path.Combine(project.Root, ProjectOrganizer.Folder, "音乐");
        string[] organized = Directory.Exists(music) ? Directory.GetFiles(music, "Track*.wav", SearchOption.AllDirectories) : [];
        Require(tracks.Length == pcm.Length && organized.Length == pcm.Length, "CD-DA tracks were duplicated, omitted or not grouped under 音乐.");
        for (int index = 0; index < pcm.Length; index++)
        {
            string name = $"Track{firstTrack + index:D2}.wav";
            var track = tracks.Single(asset => Path.GetFileName(asset.Name) == name);
            Require(track.Kind == "audio", $"{name} lost its audio type.");
            VerifyWave(track.RawPath, pcm[index]);
            VerifyWave(organized.Single(file => Path.GetFileName(file) == name), pcm[index]);
        }
    }

    private static void VerifyWave(string file, byte[] expectedPcm)
    {
        using var wave = File.OpenRead(file);
        Require(wave.Length == 44 + expectedPcm.Length && AudioProof.CompletePcm(wave, default), $"{file} is not a valid CD-DA PCM WAV.");
        wave.Position = 44;
        byte[] actual = new byte[expectedPcm.Length];
        wave.ReadExactly(actual);
        Require(actual.AsSpan().SequenceEqual(expectedPcm), $"{file} contains the wrong PCM samples.");
    }

    private static void VerifyCoverage(ProjectSession project, string image, string package, int expectedMembers)
    {
        string source = Path.GetFileName(image) + "!/" + package;
        var coverage = project.Document.PackageCoverage.Single(row => row.Source.Equals(source, StringComparison.OrdinalIgnoreCase));
        Require(coverage is { DirectoryReadable: true, Incomplete: false } && coverage.Exported == expectedMembers &&
            project.Document.PackageCoverage.Any(row => row.Source.Equals(Path.GetFileName(image), StringComparison.OrdinalIgnoreCase)) &&
            project.Document.SourceRoot == Path.GetDirectoryName(image), "Project lost clean image or inner archive provenance.");
        foreach (string report in new[] { project.ProjectFile, Path.Combine(project.Root, "诊断", "封包覆盖报告.json") })
        {
            string json = File.ReadAllText(report);
            Require(json.Contains(source, StringComparison.OrdinalIgnoreCase), $"{report} is missing persisted virtual source provenance.");
        }
        foreach (string name in new[] { "bluebox.project.json", "封包覆盖报告.json" })
            foreach (string report in Directory.EnumerateFiles(project.Root, name, SearchOption.AllDirectories))
                Require(!File.ReadAllText(report).Contains(StagePrefix, StringComparison.OrdinalIgnoreCase),
                    $"{report} contains an expired staging path.");
        RequireNoStaging(project.Root);
    }

    private static IEnumerable<string> StagingDirectories(string output) => Directory.Exists(output)
        ? Directory.EnumerateDirectories(output, StagePrefix + "*", SearchOption.AllDirectories) : [];

    private static void RequireNoStaging(string output) => Require(!StagingDirectories(output).Any(), "Optical staging survived extraction.");

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }

    private sealed class InlineProgress(Action<WorkProgress> report) : IProgress<WorkProgress>
    {
        public void Report(WorkProgress value) => report(value);
    }
}

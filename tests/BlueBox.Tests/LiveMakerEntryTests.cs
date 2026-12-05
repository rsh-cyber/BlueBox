using System.IO;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class LiveMakerEntryTests
{
    private const string Owner = "ArcFormats|GameRes.Formats.LiveMaker.VffOpener";

    internal static void Run(string root, Action<string, Action> test)
    {
        test("LiveMaker PE 从父目录提取、转换和整理，项目重开保持一致", () =>
        {
            string parent = Path.Combine(root, "LiveMaker 入口");
            string game = Directory.CreateDirectory(Path.Combine(parent, "另一个游戏目录")).FullName;
            string executable = Path.Combine(game, "renamed.exe");
            byte[] image = LiveMakerImageTests.IndexedGal(1, 0, 0, [1, 254, 255, 0, 254, 1, 255, 0], []);
            byte[] wav = DemoData.Tone();
            byte[] png = WrappedPictures.Restore(image, "GAL", ".gal", CancellationToken.None).Body;
            (string Name, byte[] Payload)[] members =
            [
                ("グラフィック/キャラ立ち絵/pose.gal", image),
                ("グラフィック/メッセージボックス/frame.gal", image),
                ("グラフィック/CGモード/tile.gal", image),
                ("bg/ui/ambiguous.gal", image),
                ("image/bg/room.png", png),
                ("サウンド/SE/clip.wav", wav),
                ("scenario/keep.lsb", [0x74, 0, 0, 0, 1]),
            ];
            File.WriteAllBytes(executable, LiveMakerVffTests.PeArchive(members));

            var scan = new GameScanner().Scan(parent);
            var candidate = scan.Candidates.Single(c => c.EngineId == "livemaker" && c.Root == game && c.CanExtract);
            Require(candidate.Packages.SequenceEqual([executable]) && candidate.PackageReaders[executable] == "DAT/vf" &&
                candidate.PackageOrigins[executable] > 0 && candidate.PackageCoverage.Single().DirectoryEntries == members.Length &&
                scan.ReaderTrials.Any(r => r.Reader == Owner && r.Reason == "accepted"), "VFF 未由预期的读取器接入");
            string output = Path.Combine(root, "LiveMaker 整理结果");
            var project = Task.Run(() => ProjectWorkflow.ExtractAsync(candidate, output, autoCompose: false)).GetAwaiter().GetResult();
            Require(project.Assets.Count == members.Length && project.Document.PackageCoverage.Single().Exported == members.Length,
                "封包条目漏读");
            foreach (var (name, payload) in members)
            {
                var asset = project.Assets.Single(a => a.Name == name);
                Require(File.ReadAllBytes(asset.RawPath).SequenceEqual(payload), "原件变化 " + name);
            }

            var portrait = project.Assets.Single(a => a.Name.EndsWith("pose.gal", StringComparison.Ordinal));
            Require(portrait.CanPreview && portrait.Width == 3 && portrait.Height == 2 && portrait.BrowseCategory == "立绘" &&
                portrait.CategoryEvidence.Contains("キャラ立ち絵", StringComparison.Ordinal), "GAL 转换或立绘目录证据缺失");
            var frame = project.Assets.Single(a => a.Name.EndsWith("frame.gal", StringComparison.Ordinal));
            Require(frame.BrowseCategory == "界面" && frame.CategoryEvidence.Contains("メッセージボックス", StringComparison.Ordinal), "界面目录证据缺失");
            foreach (string name in new[] { "tile.gal", "ambiguous.gal" })
            {
                var ambiguous = project.Assets.Single(a => a.Name.EndsWith(name, StringComparison.Ordinal));
                Require(ambiguous.BrowseCategory == "其他图像" && ambiguous.CategoryEvidence.Length == 0, "目录语义不明确却细分 " + name);
            }
            var clip = project.Assets.Single(a => a.Kind == "audio");
            Require(clip.BrowseCategory == "音效" && clip.CategoryEvidence.Contains("SE", StringComparison.Ordinal), "音效目录证据缺失");
            var room = project.Assets.Single(a => a.Name.EndsWith("room.png", StringComparison.Ordinal));
            Require(room.BrowseCategory == "背景" && room.PreviewPath == room.RawPath, "普通档内 PNG 未按目录整理");
            Require(project.Lines.Count == 0, "损坏的 LSB 产生了文案");

            string manifest = Path.Combine(output, ProjectOrganizer.Folder, "资源清单.jsonl");
            string before = SafeFiles.HashFile(manifest);
            var reopened = ProjectRepository.Open(output);
            ProjectOrganizer.Run(reopened);
            Require(SafeFiles.HashFile(manifest) == before, "重开后整理清单变化");
        });

        test("LiveMaker 无效目录和节内标识不抢占普通 PE 入口", () =>
        {
            string game = Directory.CreateDirectory(Path.Combine(root, "LiveMaker 假签名")).FullName;
            byte[] fake = LiveMakerVffTests.WrapPe([.."vff\0\0\0\x01\0\0\0"u8, 0, 0, 0, 0], out _);
            "vff\0"u8.CopyTo(fake.AsSpan(0x380));
            File.WriteAllBytes(Path.Combine(game, "regular.exe"), fake);
            var scan = new GameScanner().Scan(game);
            Require(!scan.Candidates.Any(c => c.EngineId == "livemaker") &&
                !scan.ReaderTrials.Any(t => t.Reader == Owner && t.Reason == "accepted"), "无效目录被确认为 LiveMaker");
        });

        test("LiveMaker 同包 CG 鉴赏索引仅标记闭合的精确路径", () =>
        {
            const string listPath = "graphics/CGモード/CGモード.TXT";
            const string name = "graphics/scenes/frame.gal";
            byte[] image = LiveMakerImageTests.IndexedGal(1, 0, 0, [1, 254, 255, 0, 254, 1, 255, 0], []);
            string[] catalogs = [name.Replace('/', '\\') + "\r\n", name + "\nmissing/frame.gal\n", name + "\n" + name];
            for (int i = 0; i < catalogs.Length; i++)
            {
                string game = Directory.CreateDirectory(Path.Combine(root, "LiveMaker 鉴赏 " + i)).FullName;
                byte[] catalog = DataJson.Japanese.GetBytes(catalogs[i]);
                File.WriteAllBytes(Path.Combine(game, "main.exe"), LiveMakerVffTests.PeArchive((listPath, catalog),
                    (name, image), ("graphics/CGモード/frame.gal", image)));
                var candidate = new GameScanner().Scan(game).Candidates.Single(c => c.CanExtract);
                var project = new ExtractionService().Extract(candidate, Path.Combine(root, "LiveMaker 鉴赏结果 " + i));
                ResourceGroups.Apply(project);
                var artwork = project.Assets.Single(a => a.Name == name);
                Require(i == 0 ? artwork.BrowseCategory == "CG" && artwork.CategoryEvidence.Contains(listPath, StringComparison.Ordinal)
                    : artwork.BrowseCategory == "其他图像" && artwork.CategoryEvidence.Length == 0, "鉴赏索引没有按完整闭合路径验证");
                var thumbnail = project.Assets.Single(a => a.Name == "graphics/CGモード/frame.gal");
                Require(thumbnail.BrowseCategory == "其他图像", "同名缩略图被当成鉴赏原图");
                if (i != 0) continue;
                var list = project.Assets.Single(a => a.Name == listPath);
                File.AppendAllText(list.RawPath, "\r\n");
                ResourceGroups.Apply(project);
                Require(artwork.BrowseCategory == "其他图像" && artwork.CategoryEvidence.Length == 0, "重排时已修改的清单仍作证");
            }
        });

        if (VideoTests.Tool("ffmpeg") is { } ff && VideoTests.Tool("ffprobe") is { } probe)
        test("LiveMaker 档内实际 MPEG 生成 MP4，伪装载荷保留原件", () =>
        {
            string game = Directory.CreateDirectory(Path.Combine(root, "LiveMaker 动画")).FullName;
            string sample = Path.Combine(root, "LiveMaker 构造 MPEG.mpg");
            VideoTests.ProcessOutput(ff, "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i",
                "testsrc2=size=96x64:rate=25", "-t", "0.5", "-an", "-c:v", "mpeg1video", sample);
            byte[] bytes = File.ReadAllBytes(sample);
            File.WriteAllBytes(Path.Combine(game, "movie test.exe"), LiveMakerVffTests.PeArchive(("movie/intro.mpg", bytes),
                ("movie/invalid.mpg", "fixture without a video track"u8.ToArray())));
            var candidate = new GameScanner().Scan(game).Candidates.Single(c => c.CanExtract);
            var project = Task.Run(() => ProjectWorkflow.ExtractAsync(candidate, Path.Combine(root, "LiveMaker 动画结果"),
                autoCompose: false)).GetAwaiter().GetResult();
            var video = project.Assets.Single(a => a.Name == "movie/intro.mpg");
            string mp4 = SafeFiles.Child(project.Root, video.VideoMp4);
            Require(video.BrowseCategory == "视频" && video.VideoSha256 == SafeFiles.HashFile(mp4) &&
                File.ReadAllBytes(video.RawPath).SequenceEqual(bytes), "档内视频转换或原件核验失败");
            string codec = VideoTests.ProcessOutput(probe, "-v", "error", "-select_streams", "v:0", "-show_entries",
                "stream=codec_name", "-of", "default=nw=1:nk=1", mp4).Trim();
            Require(codec == "h264", "档内视频未转换为 H.264");
            var rejected = project.Assets.Single(a => a.Name == "movie/invalid.mpg");
            Require(rejected.VideoMp4.Length == 0 && rejected.VideoIssue.Length > 0 && File.Exists(rejected.RawPath), "损坏视频误报为成品");
        });
    }

    private static void Require(bool satisfied, string message)
    {
        if (!satisfied) throw new InvalidDataException(message);
    }
}

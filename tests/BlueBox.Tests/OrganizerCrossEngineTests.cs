using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;
using BlueBox.Core;

internal static class OrganizerCrossEngineTests
{
    internal sealed record Expected(string Name, string Category, bool PathEvidence = true, string? OutputExtension = null)
    {
        public byte[]? SourceBytes { get; init; }
        public byte[]? OutputBytes { get; init; }
        public (int Width, int Height)? PreviewSize { get; init; }
    }

    private sealed record CategoryRow(string Name, string Package, string RawPath, string PreviewPath, string CategoryEvidence);
    private sealed record ManifestRow(string Id, string Package, int? ArchiveIndex, string? OriginalName, long Offset,
        string Category, string CategoryEvidence, string Source, string? Output);
    private sealed record PublishedAsset(string Id, string Path, string Sha256, DateTime LastWriteTime);
    private sealed record Snapshot(PublishedAsset[] Assets, string IndexSha256, string ManifestSha256, string[] DirectoryFiles);

    private static readonly byte[] PixelPng = Convert.FromHexString(
        "89504E470D0A1A0A0000000D49484452000000010000000108060000001F15C48900000010494441547801010500FAFF00102040FF02240170BFDDC4D80000000049454E44AE426082");
    private const string ZipOwner = "ArcFormats|GameRes.Formats.PkWare.ZipOpener";

    internal static void Run(string root, Action<string, Action> test)
    {
        test("跨引擎整理 RPA 根据完整归档目录分类并保留根脚本", () =>
        {
            string game = CreateGame(root, "RPA");
            Expected[] entries =
            [
                Image("images/bg/plate.png", "背景"),
                Image("images/cg/plate.png", "CG"),
                Image("images/chr/figure.png", "立绘"),
                Audio("AuDiO/BgM/theme.wav", "音乐", 121),
                Audio("audio/se/impact.wav", "音效", 122),
                Audio("audio/voice/line.wav", "语音", 123),
                Image("images/background_cache/BG_banner.png", "其他图像", false),
                Image("images/bg/cg/mixed.png", "其他图像", false),
                Image("misc/bg.png", "其他图像", false),
                Audio("images/ui/clip.wav", "其他音频", 124, false),
                Script("script.rpy", "脚本与配置", "define narrator = Character(None)\n", false),
                Script("scenario/intro.rpy", "剧情脚本", "label start:\n    \"Hello.\"\n    return\n"),
                Script("scenario/settings.ini", "脚本与配置", "[display]\nwidth=800\n", false)
            ];
            const string archive = "assets.rpa";
            WriteRpa(Path.Combine(game, archive), entries);
            RoundTrip(game, "renpy", "RPA", archive, entries);
        });
        test("跨引擎整理 RGSSAD 区分 RPG Maker 的图片和音频目录", () =>
        {
            string game = CreateGame(root, "RGSSAD");
            Expected[] entries =
            [
                Image("Graphics/Pictures/panel.png", "其他图像"),
                Image("Graphics/Battlebacks1/canvas.png", "背景"),
                Image("Graphics/Titles1/canvas.png", "界面"),
                Image("Graphics/Titles10/canvas.png", "其他图像", false),
                Audio("Audio/BGM/theme.wav", "音乐", 125),
                Audio("Audio/SE/impact.wav", "音效", 126)
            ];
            const string archive = "Game.rgssad";
            WriteRgssad(Path.Combine(game, archive), entries);
            RoundTrip(game, "rgss", "RGSSAD", archive, entries);
        });
        test("跨引擎整理 NSA 保留封包的图像和音频用途", () =>
        {
            string game = CreateGame(root, "NSA");
            Expected[] entries =
            [
                Image("bg/plate.png", "背景"),
                Image("ev/plate.png", "CG"),
                Image("fg/figure.png", "立绘"),
                Audio("bgm/theme.wav", "音乐", 127),
                Audio("se/impact.wav", "音效", 128),
                Audio("voice/line.wav", "语音", 129)
            ];
            const string archive = "arc.nsa";
            NscripterTests.Build(Path.Combine(game, archive), entries.Select(item =>
                new NscripterTests.Item(item.Name.Replace('/', '\\'), 0, Payload(item), Payload(item).Length)).ToArray());
            RoundTrip(game, "nscripter", "NSA", archive, entries);
        });
        test("跨引擎整理 YPF 保持背景、配音和 YBN 的既有规则", () =>
        {
            string game = CreateGame(root, "YPF");
            Expected[] entries =
            [
                Image("bg/frame.png", "背景", false),
                Audio("voice/a.wav", "语音", 126, false),
                Script("stage/start.ybn", "剧情脚本", "A small script fixture.", false)
            ];
            string archive = YpfTests.WriteArchive(game, 0x1ea,
                new(@"bg\frame.png", 0xf3, 0x1fe63722, Payload(entries[0]).Length, false, Convert.ToBase64String(Payload(entries[0])), 0xa062560f),
                new(@"voice\a.wav", 0xf4, 0x0e8b2113, Payload(entries[1]).Length, false, Convert.ToBase64String(Payload(entries[1])), 0xba3c71ac),
                YpfTests.Script);
            RoundTrip(game, "yuris", "YPF", Path.GetFileName(archive), entries);
        });

        foreach (var (format, archive, owner) in new[]
        {
            ("PFS", "assets.pfs", "ArcFormats|GameRes.Formats.Artemis.PfsOpener"),
            ("NPA", "assets.npa", "ArcFormats|GameRes.Formats.NitroPlus.NpaOpener"),
            ("ZIP", "voice.zip", ZipOwner),
            ("PACK/QLIE", "assets.pack", "ArcFormats|GameRes.Formats.Qlie.PackOpener")
        })
        {
            test($"跨引擎整理 {format} 核验封包来源及分类落盘", () =>
            {
                string game = CreateGame(root, format.Replace('/', '-'));
                var entries = OrganizerCatalogFixtures.Write(game, format);
                RoundTrip(game, "catalog-archives", format, archive, entries, owner);
            });
        }
        test("跨引擎整理 附加入口的分类和目录证据在重开后可复算", () =>
        {
            string game = CreateGame(root, "MixedEntrances");
            var scene = Image("images/chr/ST01_hero.png", "立绘");
            var picture = Image("images/chr/ST02_hero.png", "立绘");
            WriteRpa(Path.Combine(game, "st.rpa"), [scene]);
            WriteRgssad(Path.Combine(game, "st.rgssad"), [picture]);

            var candidate = new GameScanner().Scan(game).Candidates.Single(c => c.CanExtract && c.Root == game);
            Require(candidate.AdditionalEntrances.Count == 1, "同目录的两套封包读取器没有合并");
            string output = Path.Combine(Path.GetDirectoryName(game)!, "project");
            var project = new ExtractionService().Extract(candidate, output);
            var added = project.Assets.Single(a => a.EntranceEngine != null);
            var entry = new[] { scene, picture }.Single(e => e.Name == Slash(added.Name));

            var first = ProjectOrganizer.Run(project);
            string evidence = added.CategoryEvidence;
            string group = Path.GetFileNameWithoutExtension(added.Name)[..4];
            Require(first.Assets == 2 && first.Issues.Count == 0 && added.BrowseCategory == entry.Category && added.BrowseGroup == group &&
                evidence.Contains("封包内目录", StringComparison.Ordinal),
                "附加入口缺少有效分类或目录证据");
            string manifest = Path.Combine(output, ProjectOrganizer.Folder, "资源清单.jsonl");
            string before = SafeFiles.HashFile(manifest);

            var reopened = ProjectRepository.Open(output);
            var second = ProjectOrganizer.Run(reopened);
            var reopenedAsset = reopened.Assets.Single(a => a.Id == added.Id);
            Require(second.Assets == 2 && second.Issues.Count == 0 && reopenedAsset.CategoryEvidence == evidence &&
                reopenedAsset.BrowseCategory == entry.Category && reopenedAsset.BrowseGroup == group && SafeFiles.HashFile(manifest) == before,
                "重开后附加入口的目录证据或清单发生变化");
        });
        test("跨引擎整理 档内目录让位于已核验的 KAG 图像引用", () =>
        {
            string folder = Path.Combine(root, "KagDirectoryPriority");
            Directory.CreateDirectory(folder);
            const string name = "images/chr/portrait.png";
            var image = new AssetRecord { Id="scene-image", Name=name, OriginalName=name, Package="data.xp3",
                ArchiveIndex=0, Kind="image", Category="其他图像" };
            var layout = new KagLayout();
            layout.Images[image.Id] = new KagImageUsage { Background = "场景脚本背景引用" };
            var project = new ProjectSession { Root=folder, Assets=[image],
                Document=new ProjectDocument { Engine="Kirikiri / XP3", KagLayout=layout } };
            ResourceGroups.Apply(project);
            Require(image.BrowseCategory == "背景层候选" && image.CategoryEvidence == "场景脚本背景引用",
                "通用立绘目录改变了已有的 KAG 引用结论");
        });
        test("无法按 CP932 解码的散装文本不打断同目录 ZIP 的识别和整理", () =>
        {
            string game = CreateGame(root, "UnreadableText");
            File.WriteAllBytes(Path.Combine(game, "a-unrelated.txt"),
                [.."ordinary file tail: "u8, 0x81, 0x0a, .."second line"u8]);
            const string archive = "z-good.zip";
            var entry = Image("misc/tile.png", "其他图像", false);
            using (var zip = ZipFile.Open(Path.Combine(game, archive), ZipArchiveMode.Create))
            using (var body = zip.CreateEntry(entry.Name).Open())
                body.Write(Payload(entry));
            RoundTrip(game, "catalog-archives", "ZIP", archive, [entry], ZipOwner);
        });
    }

    private static void RoundTrip(string game, string engine, string format, string archive, Expected[] expected, string? owner = null)
    {
        string archivePath = Path.Combine(game, archive);
        var scan = new GameScanner().Scan(game);
        var candidate = scan.Candidates.Single(c => c.EngineId == engine && c.Root == game);
        Require(candidate.CanExtract && candidate.Packages.SequenceEqual([archivePath]) &&
            candidate.Formats.Any(f => f.Name == format && f.Entries == expected.Length),
            $"{archive} 没有通过目录验证或条目数不符");
        if (owner != null)
            Require(candidate.PackageReaders.GetValueOrDefault(archivePath) == format &&
                scan.ReaderTrials.Any(t => t.Source == archive && t.Reader == owner && t.Reason == "accepted"),
                $"{archive} 没有通过预期读取器 {owner}");

        string output = Path.Combine(Path.GetDirectoryName(game)!, "project");
        var project = new ExtractionService().Extract(candidate, output);
        Require(project.Document.Engine == candidate.Engine && project.Document.SourceRoot == game &&
            project.Document.SourceFingerprints.GetValueOrDefault(archivePath) == SafeFiles.HashFile(archivePath),
            $"{archive} 的提取项目没有记录已验证的封包来源");
        var first = OrganizeAndCheck(project, archive, expected, owner != null);
        var reopened = ProjectRepository.Open(output);
        Require(!reopened.Document.Imported && reopened.Document.ProjectId == project.Document.ProjectId,
            $"{archive} 没有重开为原生项目");
        var second = OrganizeAndCheck(reopened, archive, expected, owner != null);
        Require(first.Assets.SequenceEqual(second.Assets) && first.DirectoryFiles.SequenceEqual(second.DirectoryFiles) &&
            first.IndexSha256 == second.IndexSha256 && first.ManifestSha256 == second.ManifestSha256,
            $"{archive} 重开再整理后，文件、目录或索引发生变化");
    }

    private static Snapshot OrganizeAndCheck(ProjectSession project, string archive, Expected[] expected, bool indexed)
    {
        var report = ProjectOrganizer.Run(project);
        Require(report.Assets == expected.Length && report.Issues.Count == 0,
            $"{archive} 整理的条目数或状态不符。{string.Join("，", report.Issues)}");
        string organized = Path.Combine(project.Root, ProjectOrganizer.Folder);
        string indexPath = Path.Combine(project.Root, "分类索引.json");
        string manifestPath = Path.Combine(organized, "资源清单.jsonl");
        var index = DataJson.Load<Dictionary<string, CategoryRow[]>>(indexPath)
            .SelectMany(group => group.Value.Select(row => (Category: group.Key, Row: row)))
            .ToDictionary(x => Slash(x.Row.Name), StringComparer.Ordinal);
        var manifest = DataJson.ReadLines<ManifestRow>(manifestPath).ToDictionary(row => row.Id, StringComparer.Ordinal);
        Require(index.Count == expected.Length && manifest.Count == expected.Length && project.Assets.Count == expected.Length,
            $"{archive} 的项目、分类索引或资源清单条目数不符");

        var assets = project.Assets.ToDictionary(a => Slash(a.Name), StringComparer.Ordinal);
        var published = new List<PublishedAsset>();
        var outputPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var archiveEntries = new HashSet<int>();
        foreach (var item in expected)
        {
            Require(assets.TryGetValue(item.Name, out var asset), $"{archive} 缺少封包内条目 {item.Name}");
            var a = asset!;
            string display = $"{archive} / {item.Name}";
            Require(a.Package == archive && a.Id == archive + "/" + (a.ArchiveIndex is int n ? $"{n:D6}-" : "") + item.Name,
                $"{display} 的封包或条目标识不符");
            if (indexed)
                Require(a.ArchiveIndex is int slot && archiveEntries.Add(slot) && Slash(a.OriginalName ?? "") == item.Name,
                    $"{display} 的封包内原名或条目序号不符");

            byte[] inputBytes = Payload(item);
            Require(File.ReadAllBytes(a.RawPath).SequenceEqual(inputBytes) && a.Sha256 == Hash(inputBytes),
                $"{display} 的提取字节或 SHA-256 不符");
            Require(a.BrowseCategory == item.Category, $"{display} 应归入 {item.Category}，实际为 {a.BrowseCategory}");
            const string marker = "封包内目录";
            string evidence = a.CategoryEvidence;
            if (item.PathEvidence)
            {
                string directory = item.Name[..item.Name.LastIndexOf('/')];
                Require(evidence.Contains(marker, StringComparison.Ordinal) &&
                    Slash(evidence).Contains(directory, StringComparison.OrdinalIgnoreCase),
                    $"{display} 缺少目录证据 {directory}，实际为 {evidence}");
            }
            else
                Require(!evidence.Contains(marker, StringComparison.Ordinal), $"{display} 出现了无依据的目录分类证据");

            var (category, categoryRow) = index[item.Name];
            Require(category == item.Category && categoryRow.Package == archive &&
                categoryRow.RawPath == a.RawPath && categoryRow.PreviewPath == a.PreviewPath && categoryRow.CategoryEvidence == evidence,
                $"{display} 的分类索引内容不符");
            var row = manifest[a.Id];
            Require(row.Category == item.Category && row.Package == archive && row.ArchiveIndex == a.ArchiveIndex &&
                row.OriginalName == a.OriginalName && row.Offset == a.Offset && row.CategoryEvidence == evidence,
                $"{display} 的资源清单内容不符");
            Require(!string.IsNullOrEmpty(row.Output), $"{display} 的整理路径缺失");
            string relative = Slash(row.Output!);
            Require(relative.StartsWith(item.Category + "/", StringComparison.Ordinal) && outputPaths.Add(relative),
                $"{display} 的整理目录不符或与同名资源冲突");
            string output = SafeFiles.Child(organized, relative);
            string extension = item.OutputExtension ?? Path.GetExtension(item.Name);
            Require(File.Exists(output) && Path.GetExtension(output) == extension, $"{display} 的整理副本缺失或扩展名不符");

            string source = a.RawPath;
            byte[] outputBytes = item.OutputBytes ?? inputBytes;
            if (item.PreviewSize is { } size)
            {
                Require(a.CanPreview && a.PreviewPath != a.RawPath && a.Error.Length == 0, $"{display} 没有生成独立预览");
                source = a.PreviewPath;
                byte[] png = File.ReadAllBytes(source);
                Require(png.AsSpan().StartsWith(PixelPng.AsSpan(0, 8)) && a.PreviewSha256 == Hash(png) && a.PreviewByteLength == png.LongLength,
                    $"{display} 的 PNG 预览或 SHA-256 不符");
                using var stream = new MemoryStream(png);
                var decoded = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                Require((decoded.PixelWidth, decoded.PixelHeight) == size && (a.Width, a.Height) == size,
                    $"{display} 的 PNG 像素尺寸不符");
                outputBytes = item.OutputBytes ?? png;
            }
            if (item.Category == "待解码资源")
                Require(a.Error.Length > 0 && !a.CanPreview, $"{display} 的损坏载荷缺少诊断或产生了预览");
            Require(Slash(row.Source) == Slash(Path.GetRelativePath(project.Root, source)) &&
                File.ReadAllBytes(output).SequenceEqual(outputBytes),
                $"{display} 的整理清单来源或落盘字节不符");
            published.Add(new(a.Id, relative, SafeFiles.HashFile(output), File.GetLastWriteTimeUtc(output)));
        }

        var categories = expected.GroupBy(e => e.Category).ToDictionary(g => g.Key, g => g.Count());
        Require(report.Categories.Count == categories.Count && categories.All(c => report.Categories.GetValueOrDefault(c.Key) == c.Value),
            $"{archive} 的分类统计不符");
        var directoryFiles = Directory.EnumerateFiles(organized, "*", SearchOption.AllDirectories)
            .Select(path => Slash(Path.GetRelativePath(organized, path))).Order(StringComparer.Ordinal).ToArray();
        Require(outputPaths.SetEquals(directoryFiles.Where(path => path.Contains('/'))), $"{archive} 的分类目录存在额外副本");
        return new(published.ToArray(), SafeFiles.HashFile(indexPath), SafeFiles.HashFile(manifestPath), directoryFiles);
    }

    private static string CreateGame(string root, string format)
    {
        string input = Path.Combine(root, "OrganizerCrossEngine", format, "game");
        Directory.CreateDirectory(input);
        return input;
    }

    private static Expected Image(string name, string category, bool pathEvidence = true) =>
        new(name, category, pathEvidence) { SourceBytes = PixelPng };

    private static Expected Audio(string name, string category, byte sample, bool pathEvidence = true)
    {
        byte[] wav = Convert.FromHexString("524946462800000057415645666D74201000000001000100401F0000401F000001000800646174610400000080808080");
        wav[^3] = sample;
        return new(name, category, pathEvidence) { SourceBytes = wav };
    }

    private static Expected Script(string name, string category, string text, bool pathEvidence = true) =>
        new(name, category, pathEvidence) { SourceBytes = Encoding.UTF8.GetBytes(text) };

    private static byte[] Payload(Expected item) =>
        item.SourceBytes ?? throw new InvalidDataException("测试条目缺少原始字节 " + item.Name);

    private static void WriteRpa(string path, Expected[] entries)
    {
        const int headerSize = 25;
        using var archive = File.Create(path);
        archive.Position = headerSize;
        using var table = new MemoryStream();
        using var pickle = new BinaryWriter(table);
        pickle.Write(new byte[] { 0x80, 2, (byte)'}' });
        foreach (var item in entries)
        {
            byte[] payload = Payload(item);
            byte[] name = Encoding.UTF8.GetBytes(item.Name);
            // BINUNICODE, EMPTY_LIST, two BININTs, TUPLE2, APPEND, SETITEM.
            pickle.Write((byte)'X');
            pickle.Write(name.Length);
            pickle.Write(name);
            pickle.Write((byte)']');
            pickle.Write((byte)'J');
            pickle.Write((int)archive.Position);
            pickle.Write((byte)'J');
            pickle.Write(payload.Length);
            pickle.Write(new byte[] { 0x86, (byte)'a', (byte)'s' });
            archive.Write(payload);
        }
        pickle.Write((byte)'.');
        long indexOffset = archive.Position;
        archive.Position = 0;
        archive.Write(Encoding.ASCII.GetBytes($"RPA-2.0 {indexOffset:x16}\n"));
        archive.Position = indexOffset;
        table.Position = 0;
        using var compressed = new ZLibStream(archive, CompressionLevel.Fastest);
        table.CopyTo(compressed);
    }

    private static void WriteRgssad(string path, Expected[] entries)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RGSSAD\0\x01"u8);
        uint key = 0xdead_cafe;
        foreach (var item in entries)
        {
            byte[] name = Encoding.UTF8.GetBytes(item.Name.Replace('/', '\\'));
            byte[] payload = Payload(item);
            writer.Write((uint)name.Length ^ key);
            key = unchecked(key * 7 + 3);
            foreach (byte b in name)
            {
                writer.Write((byte)(b ^ key));
                key = unchecked(key * 7 + 3);
            }
            writer.Write((uint)payload.Length ^ key);
            key = unchecked(key * 7 + 3);
            uint payloadKey = key;
            for (int i = 0; i < payload.Length; i++)
            {
                writer.Write((byte)(payload[i] ^ (payloadKey >> (8 * (i % 4)))));
                if (i % 4 == 3)
                    payloadKey = unchecked(payloadKey * 7 + 3);
            }
        }
    }

    private static string Slash(string path) => path.Replace('\\', '/');
    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    private static void Require(bool ok, string message)
    {
        if (!ok)
            throw new InvalidDataException(message);
    }
}

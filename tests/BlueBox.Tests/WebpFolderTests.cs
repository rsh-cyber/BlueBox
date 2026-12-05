using System.IO;
using System.IO.Compression;
using BlueBox.Core;

internal static class WebpFolderTests
{
    private const string Owner = "ArcExtra|GameRes.Formats.Google.WebPFormat";
    private const string ZipOwner = "ArcFormats|GameRes.Formats.PkWare.ZipOpener";
    private static readonly byte[] StaticWebp = Convert.FromBase64String(
        "UklGRjwAAABXRUJQVlA4IDAAAADQAQCdASoEAAQAAQAcJaACdLoB+AADsAD+7ylH/nYNiXa8c//voB70A96Af4IAAAA=");
    private static readonly byte[] LosslessAlpha = Convert.FromBase64String(
        "UklGRm4AAABXRUJQVlA4TGEAAAAvA4AAEFegpI0kaOHAlXPwpJ+QV5aaSFIYpLwohCIHCZQ5lGoCAE2wkxBE4CSATPtn4TQQwcxHI5mTzJotREDB/t8bLJf2R4etI2SDa4yhPw2yAJNrEiPoDC6W2CP6H8F3AA==");
    private static readonly byte[] ExtendedAlpha = Convert.FromBase64String(
        "UklGRpIAAABXRUJQVlA4WAoAAAAQAAAAAwAAAgAAQUxQSA0AAAAA/4FAAED/gf8AQP+BAFZQOCBeAAAAsAIAnQEqBAADAAEAHCWwAnRMgF8AfqBvQANgAWbYAP7tJHg3f+/ge68SQvRoCTCV/7BOMAfHVYTcE+jUyqT/wa+byO+9sIubMx6/9HnX8nJlm/8C/8et/IpJ+8wAAA==");
    private static readonly byte[] Animation = Convert.FromBase64String(
        "UklGRvYAAABXRUJQVlA4WAoAAAASAAAAAwAAAwAAQU5JTQYAAAAAAAAAAABBTk1GSAAAAAAAAAAAAAMAAAMAAEsAAAJWUDggMAAAANABAJ0BKgQABAABABwloAJ0ugH4AAOwAP7vKUf+dg2Jdrxz/++gHvQD3oB/ggAAAEFOTUZ6AAAAAAAAAAAAAwAAAgAAfQAAA1ZQOExhAAAALwOAABBXoKSNJGjhwJVz8KSfkFeWmkhSGKS8KIQiBwmUOZRqAgBNsJMQROAkgEz7Z+E0EMHMRyOZk8yaLURAwf7fGyyX9keHrSNkg2uMoT8NsgCTaxIj6Awultgj+h/BdwA=");
    private static readonly byte[] AnimationWithoutHeader = Convert.FromBase64String(
        "UklGRugAAABXRUJQVlA4WAoAAAASAAAAAwAAAwAAQU5NRkgAAAAAAAAAAAADAAADAABLAAACVlA4IDAAAADQAQCdASoEAAQAAQAcJaACdLoB+AADsAD+7ylH/nYNiXa8c//voB70A96Af4IAAABBTk1GegAAAAAAAAAAAAMAAAIAAH0AAANWUDhMYQAAAC8DgAAQV6CkjSRo4cCVc/Ckn5BXlppIUhikvCiEIgcJlDmUagIATbCTEETgJIBM+2fhNBDBzEcjmZPMmi1EQMH+3xssl/ZHh60jZINrjKE/DbIAk2sSI+gMLpbYI/ofwXcA");

    internal static void MetaAnimation()
    {
        using var good = new MemoryStream(Animation, writable: false);
        using var broken = new MemoryStream(AnimationWithoutHeader, writable: false);
        var result = MetaAssets.ReadCarrier(good, "frame.dat", default).Single();
        Require(result.Extension == ".webp" && result.Bytes.SequenceEqual(Animation) &&
            result.Preview is { } preview && MappedPngRepair.Validate(preview, default),
            "隐藏动态 WebP 应保留全帧并生成首帧预览。");
        Require(MetaAssets.ReadCarrier(broken, "frame.dat", default).Count == 0,
            "缺 ANIM 的载荷不能归入 Meta。");
    }

    internal static void Loose(string root)
    {
        var source = CreateLoose(root, "WEBP散装", "tile.bin");
        var scan = new GameScanner().Scan(source);
        Require(scan.ReaderTrials.Any(t => t.Reader == Owner && t.Source == "tile.bin" && t.Reason == "accepted"),
            "有效的散装 WebP 未命中通用读取器");
        var project = Extract(scan, Path.Combine(root, "WEBP散装结果"));
        CheckStill(project.Assets.Single());
        CheckOrganized(project, "其他图像");
    }

    internal static void Archive(string root)
    {
        var source = Path.Combine(root, "WEBP封包");
        Directory.CreateDirectory(source);
        using (var zip = ZipFile.Open(Path.Combine(source, "ev.zip"), ZipArchiveMode.Create))
        {
            AddFile(zip, "nested/tile.webp", StaticWebp);
            AddFile(zip, "nested/broken.webp", StaticWebp.AsSpan(0, 28));
        }
        var scan = new GameScanner().Scan(source);
        Require(scan.ReaderTrials.Any(t => t.Reader == ZipOwner && t.Reason == "accepted"), "未选中 ZIP 封包");
        var project = Extract(scan, Path.Combine(root, "WEBP封包结果"));
        var still = project.Assets.Single(a => a.OriginalName == "nested/tile.webp");
        CheckStill(still);
        Require(still.Category == "CG", "应按封包用途将图像归入 CG");
        var broken = project.Assets.Single(a => a.OriginalName == "nested/broken.webp");
        Require(broken.PayloadReader != Owner && broken.PreviewPath.Length == 0 && broken.Error.Contains("WebP"),
            "无效 ZIP 成员应有 WebP 诊断并保留原件");
        Require(File.ReadAllBytes(broken.RawPath).AsSpan().SequenceEqual(StaticWebp.AsSpan(0, 28)), "无效成员的原始字节未保留");
        CheckOrganized(project, "CG");
    }

    internal static void ImageVariants(string root)
    {
        var source = Path.Combine(root, "WEBP变体");
        Directory.CreateDirectory(source);
        File.WriteAllBytes(Path.Combine(source, "alpha-lossless.webp"), LosslessAlpha);
        File.WriteAllBytes(Path.Combine(source, "alpha-extended.webp"), ExtendedAlpha);
        File.WriteAllBytes(Path.Combine(source, "movie.webp"), Animation);
        File.WriteAllBytes(Path.Combine(source, "bad-animation.webp"), AnimationWithoutHeader);
        var scan = new GameScanner().Scan(source);
        Require(scan.ReaderTrials.Count(t => t.Reader == Owner && t.Reason == "accepted") == 3,
            "两种透明静图和动画应被独立识别");
        Require(scan.ReaderTrials.Any(t => t.Reader == Owner && t.Source == "bad-animation.webp" && t.Reason == "directory-invalid"),
            "缺 ANIM 的动画缺少结构诊断");
        var project = Extract(scan, Path.Combine(root, "WEBP变体结果"));
        foreach (var item in new[] { ("alpha-lossless.webp", LosslessAlpha), ("alpha-extended.webp", ExtendedAlpha) })
        {
            var image = project.Assets.Single(a => a.OriginalName == item.Item1);
            Require(image.PayloadReader == Owner && image.Error.Length == 0 && image.Width == 4 && image.Height == 3,
                "透明 WebP 读取失败");
            Require(File.ReadAllBytes(image.RawPath).SequenceEqual(item.Item2), "透明 WebP 原件改变");
            var pixels = WrappedPictures.DecodePngPixels(File.ReadAllBytes(image.PreviewPath), default);
            Require(Enumerable.Range(0, 12).Any(i => pixels.Bgra[i * 4 + 3] is > 0 and < 255), "半透明像素丢失");
        }
        var animated = project.Assets.Single(a => a.OriginalName == "movie.webp");
        Require(animated.PayloadReader == Owner && animated.Error.Length == 0 && animated.Width == 4 && animated.Height == 4,
            "动画 WebP 的画布或状态不正确");
        Require(File.ReadAllBytes(animated.RawPath).SequenceEqual(Animation) && animated.PreviewPath.Length == 0,
            "动画应保留全帧原件");
        ProjectOrganizer.Run(project);
        string organized = Directory.GetFiles(Path.Combine(project.Root, "整理结果", "其他图像"), "*.webp", SearchOption.AllDirectories).Single();
        Require(File.ReadAllBytes(organized).SequenceEqual(Animation), "整理过程改变了动画帧");
    }

    internal static void RejectedFiles(string root)
    {
        var source = CreateLoose(root, "WEBP损坏");
        File.WriteAllBytes(Path.Combine(source, "truncated.webp"), StaticWebp[..28]);
        var wrongSize = StaticWebp.ToArray();
        wrongSize[4] -= 2;
        File.WriteAllBytes(Path.Combine(source, "bad-size.webp"), wrongSize);
        var wrongChunk = StaticWebp.ToArray();
        wrongChunk[16] = 250;
        File.WriteAllBytes(Path.Combine(source, "bad-chunk.webp"), wrongChunk);
        File.WriteAllBytes(Path.Combine(source, "fake.webp"), "not a WebP bitmap"u8.ToArray());
        File.WriteAllBytes(Path.Combine(source, "empty.webp"), []);
        var scan = new GameScanner().Scan(source);
        foreach (string name in new[] { "truncated.webp", "bad-size.webp", "bad-chunk.webp", "fake.webp", "empty.webp" })
        {
            Require(scan.ReaderTrials.Any(t => t.Reader == Owner && t.Source == name && t.Reason == "directory-invalid"),
                $"无效 WebP 缺少诊断 {name}");
            Require(!scan.ReaderTrials.Any(t => t.Reader == Owner && t.Source == name && t.Reason == "accepted"),
                $"无效 WebP 被错误接收 {name}");
        }
        var project = Extract(scan, Path.Combine(root, "WEBP损坏结果"));
        CheckStill(project.Assets.Single());
    }

    internal static void Resume(string root)
    {
        var source = CreateLoose(root, "WEBP重开");
        var output = Path.Combine(root, "WEBP重开结果");
        var scan = new GameScanner().Scan(source);
        var original = Extract(scan, output);
        CheckStill(original.Assets.Single());
        var path = CheckOrganized(original, "其他图像");
        byte[] contents = File.ReadAllBytes(path);
        var reopened = ProjectRepository.Open(output);
        CheckStill(reopened.Assets.Single());
        Require(File.ReadAllBytes(CheckOrganized(reopened, "其他图像")).SequenceEqual(contents), "重开项目后的整理内容改变");
        var repeated = Extract(new GameScanner().Scan(source), output);
        Require(repeated.Assets.Single().Id == original.Assets.Single().Id, "重复提取改变了资源身份");
        Require(File.ReadAllBytes(CheckOrganized(repeated, "其他图像")).SequenceEqual(contents), "重复提取后的整理内容改变");
    }

    private static string CreateLoose(string root, string name, string fileName = "tile.webp")
    {
        var source = Path.Combine(root, name);
        Directory.CreateDirectory(source);
        File.WriteAllBytes(Path.Combine(source, fileName), StaticWebp);
        return source;
    }

    private static void AddFile(ZipArchive zip, string name, ReadOnlySpan<byte> contents)
    {
        using var stream = zip.CreateEntry(name).Open();
        stream.Write(contents);
    }

    private static ProjectSession Extract(ScanResult scan, string output) =>
        new ExtractionService().Extract(scan.Candidates.Single(c => c.CanExtract), output);

    private static void CheckStill(AssetRecord record)
    {
        Require(record.PayloadReader == Owner && record.Kind == "image" && record.Error.Length == 0,
            "图片未通过 WebP 载荷验证");
        Require(File.ReadAllBytes(record.RawPath).SequenceEqual(StaticWebp), "WebP 原件字节改变");
        Require(record.Width == 4 && record.Height == 4 && Path.GetExtension(record.PreviewPath) == ".png" &&
                File.Exists(record.PreviewPath), "静态 WebP 预览缺失或尺寸错误");
    }

    private static string CheckOrganized(ProjectSession project, string category)
    {
        ProjectOrganizer.Run(project);
        var folder = Path.Combine(project.Root, "整理结果", category);
        Require(Directory.Exists(folder), $"缺少整理分类 {category}");
        return Directory.GetFiles(folder, "*.png", SearchOption.AllDirectories).Single();
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }
}

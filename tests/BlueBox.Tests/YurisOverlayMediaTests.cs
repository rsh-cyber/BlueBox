using System.IO;
using System.Text;
using BlueBox.Core;

internal static class YurisOverlayMediaTests
{
    private static readonly byte[] OriginalPixel = Convert.FromHexString(
        "89504E470D0A1A0A0000000D49484452000000010000000108060000001F15C48900000010494441547801010500FAFF00102040FF02240170BFDDC4D80000000049454E44AE426082");
    private static readonly byte[] OverlayPixel = Convert.FromHexString(
        "89504E470D0A1A0A0000000D49484452000000010000000108060000001F15C48900000010494441547801010500FAFF00209040FF03B401F0B27284B00000000049454E44AE426082");

    internal static void Run(string root, Action<string, Action> test)
    {
        test("YU-RIS 散装图像仅沿完整 YPF 成员路径继承已核实用途", () =>
        {
            string source = Path.Combine(root, "yuris-image-overlay-source");
            const string member = "art/eventcg/room.png";
            const string relative = "Art/EventCG/Room.PNG";
            const string unrelated = "art/extra/Room.PNG";
            WriteLoose(source, relative);
            WriteLoose(source, unrelated);
            var moreMembers = Enumerable.Range(1, 4).Select(index => $"art/eventcg/scenario-{index}.png").ToArray();
            foreach (string additional in moreMembers) WriteLoose(source, additional);
            WriteArchive(source, "images.ypf", [(member, OriginalPixel), .. moreMembers.Select(path => (path, OriginalPixel))]);

            var project = Extract(source, Path.Combine(root, "yuris-image-overlay-output"));
            var original = project.Assets.Single(asset => asset.Package == "images.ypf" && asset.Name == member);
            var overlay = FromPackage(project, relative);
            Require(overlay.BrowseCategory == "CG" && overlay.CategoryEvidence.Contains(member, StringComparison.OrdinalIgnoreCase) &&
                overlay.CategoryEvidence.Contains("images.ypf", StringComparison.Ordinal), "完整逻辑路径相同的散装图像没有继承 CG 用途和来源证据。");
            Require(FromPackage(project, unrelated).BrowseCategory == "其他图像", "仅同名、目录不同的图像被归入 CG。");
            var loose = new[] { relative }.Concat(moreMembers).Select(path => FromPackage(project, path)).ToArray();
            Require(loose.Any(asset => asset.ArchiveIndex == 0) && loose.Any(asset => asset.ArchiveIndex is null) &&
                loose.All(asset => asset.BrowseCategory == "CG"), "单条目读取器和原生散装媒体没有得到一致的路径证明。");
            Require(original.CategoryEvidence.StartsWith("封包内目录 ", StringComparison.Ordinal) &&
                original.Sha256 != overlay.Sha256 && original.RawPath != overlay.RawPath &&
                File.ReadAllBytes(original.RawPath).SequenceEqual(OriginalPixel) &&
                File.ReadAllBytes(overlay.RawPath).SequenceEqual(OverlayPixel), "分类改变了成员证据、文件身份或载荷。");

            var reopened = ProjectRepository.Open(project.Root);
            ResourceGroups.Apply(reopened);
            Require(FromPackage(reopened, relative).CategoryEvidence == overlay.CategoryEvidence, "项目重开后丢失散装覆盖证据。");
            reopened.Document.SourceFingerprints.Clear();
            ResourceGroups.Apply(reopened);
            Require(FromPackage(reopened, relative).BrowseCategory == "其他图像", "失去散装原文件指纹后仍继承封包用途。");
        });

        test("YU-RIS 相同路径的多封包只继承一致且均已核实的图像用途", () =>
        {
            string source = Path.Combine(root, "yuris-image-consensus-source");
            const string agreement = "visual/cg/scene.png";
            const string damaged = "visual/cg/damaged.png";
            const string conflict = "visual/bg/cg/conflict.png";
            WriteArchive(source, "part-a.ypf", (agreement, OriginalPixel), (damaged, OriginalPixel), (conflict, OriginalPixel));
            WriteArchive(source, "part-b.ypf", (agreement, OverlayPixel), (damaged, [1, 2, 3, 4]));
            WriteLoose(source, agreement);
            WriteLoose(source, damaged);
            WriteLoose(source, conflict);

            var project = Extract(source, Path.Combine(root, "yuris-image-consensus-output"));
            var overlay = FromPackage(project, agreement);
            Require(overlay.BrowseCategory == "CG" && overlay.CategoryEvidence.Contains("part-a.ypf", StringComparison.Ordinal) &&
                overlay.CategoryEvidence.Contains("part-b.ypf", StringComparison.Ordinal), "两个同路径封包成员的一致用途未保留完整证据。");
            Require(FromPackage(project, damaged).BrowseCategory == "其他图像", "存在无法核实的同路径成员时仍继承了用途。");
            Require(FromPackage(project, conflict).BrowseCategory == "其他图像", "封包成员目录的多个用途冲突时仍继承了用途。");

            project.Document.PackageCoverage.Single(row => row.Source == "part-b.ypf").DirectoryIsPartial = true;
            ResourceGroups.Apply(project);
            Require(overlay.BrowseCategory == "其他图像", "在 YPF 目录可能缺项时仍使用不完整的成员集合。");
        });
    }

    private static void WriteArchive(string source, string package, params (string Member, byte[] Data)[] members)
    {
        string archive = YpfTests.WriteArchive(source, 0x1e1, members.Select(row =>
        {
            string name = row.Member.Replace('/', '\\');
            return new YpfTests.Row(name, (byte)(name.Length ^ 0xff), YpfArchive.Hash(Encoding.ASCII.GetBytes(name)),
                row.Data.Length, false, Convert.ToBase64String(row.Data), YpfArchive.Hash(row.Data));
        }).ToArray());
        File.Move(archive, Path.Combine(source, package));
    }

    private static void WriteLoose(string source, string relative)
    {
        string path = Path.Combine(source, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, OverlayPixel);
    }

    private static ProjectSession Extract(string source, string output)
    {
        File.WriteAllBytes(Path.Combine(source, "game.exe"), "MZ"u8.ToArray());
        var game = new GameScanner().Scan(source).Candidates.Single(candidate => candidate.EngineId == "yuris");
        return new ExtractionService().Extract(game, output);
    }

    private static AssetRecord FromPackage(ProjectSession project, string package) => project.Assets.Single(asset =>
        asset.Package.Replace('\\', '/').Equals(package, StringComparison.OrdinalIgnoreCase));

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}

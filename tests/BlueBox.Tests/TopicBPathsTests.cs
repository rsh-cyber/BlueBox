using System.IO;
using System.Text;
using BlueBox.Core;

internal static class TopicBPathsTests
{
    internal static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }

    // A v1 BSA directory uses 40-byte entries, >group to open and < to close.
    internal static void WriteBsa(string path, params string[] names)
    {
        using var stream = new BinaryWriter(File.Create(path));
        stream.Write("BSArc\0\0\0"u8);
        stream.Write((short)1);
        stream.Write((short)names.Length);
        stream.Write(16 + Image.Length * names.Length);
        for (int i = 0; i < names.Length; i++) stream.Write(Image);
        for (int i = 0; i < names.Length; i++)
        {
            var bytes = new byte[32];
            Encoding.ASCII.GetBytes(names[i]).CopyTo(bytes, 0);
            stream.Write(bytes);
            stream.Write(16 + Image.Length * i);
            stream.Write(Image.Length);
        }
    }

    internal static readonly byte[] Image = Convert.FromBase64String(
        "UklGRjwAAABXRUJQVlA4IDAAAADQAQCdASoEAAQAAQAcJaACdLoB+AADsAD+7ylH/nYNiXa8c//voB70A96Af4IAAAA=");

    internal static GameCandidate Scan(string path) => new GameScanner().Scan(path).Candidates.Single(x => x.CanExtract);

    public static void Run(string root, Action<string, Action> test)
    {
        test("议题B 手改拍平仅预览，唯一匹配显式复制复原，多解和已修改文件不覆盖", () =>
        {
            string source = Directory.CreateDirectory(Path.Combine(root, "B-moved")).FullName;
            WriteBsa(Path.Combine(source, "Voice01.bsa"), ">00002", "a.webp", "<");
            string output = Path.Combine(root, "B-moved-project");
            var project = new ExtractionService().Extract(Scan(source), output);
            var asset = project.Assets.Single();
            string changed = Path.Combine(output, "资源", "moved.webp");
            string duplicate = Path.Combine(output, "资源", "duplicate.webp");
            File.Move(asset.RawPath, changed);
            string originalIndex = SafeFiles.HashFile(Path.Combine(output, "assets.jsonl"));
            var unique = ProjectRepository.PreviewResourceRepairs(output).Single();
            Require(unique.Status == "moved" && unique.AssetId == asset.Id && unique.Candidates.Length == 1 &&
                !File.Exists(asset.RawPath), "唯一候选不应自动重绑。");
            File.Copy(changed, duplicate);
            Require(ProjectRepository.PreviewResourceRepairs(output).Single().Status == "ambiguous",
                "同一哈希多份文件不能自动确定。");
            try { ProjectRepository.RestoreResourceCopy(output, asset.Id, asset.Sha256); }
            catch (InvalidDataException) { }
            Require(!File.Exists(asset.RawPath), "候选变为多解后仍覆盖了目标。");
            File.Delete(duplicate);
            ProjectRepository.RestoreResourceCopy(output, asset.Id, asset.Sha256);
            Require(SafeFiles.HashFile(asset.RawPath) == asset.Sha256 && SafeFiles.HashFile(changed) == asset.Sha256 &&
                SafeFiles.HashFile(Path.Combine(output, "assets.jsonl")) == originalIndex, "复制修复修改了原始索引或移动了用户文件。");
            File.AppendAllText(asset.RawPath, "user-edit");
            Require(ProjectRepository.PreviewResourceRepairs(output).Single().Status == "modified",
                "用户改动被误判为可直接恢复。");
        });

        test("议题B BSA 稳定 ID 分离落盘路径，同层共享目录且同名不覆盖", () =>
        {
            string source = Directory.CreateDirectory(Path.Combine(root, "B-bsa")).FullName;
            WriteBsa(Path.Combine(source, "Voice01.bsa"), ">00002", "a.webp", "b.webp", "<", "root.webp", "ROOT.webp");
            string output = Path.Combine(root, "B-bsa-project");
            var project = new ExtractionService().Extract(Scan(source), output);
            string package = Path.Combine(output, "资源", "Voice01.bsa");
            var paths = project.Assets.Select(a => a.RawPath).ToArray();
            Require(paths.Length == 4 && paths.All(File.Exists), "BSA 连续成员数量不符。");
            Require(paths.Contains(Path.Combine(package, "00002", "a.webp")) &&
                paths.Contains(Path.Combine(package, "00002", "b.webp")) &&
                paths.Contains(Path.Combine(package, "root.webp")), "成员序号不应拆散目录或污染根成员名。");
            Require(paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 4 &&
                Directory.GetDirectories(package).Length == 1, "同名成员覆盖或创建了多余目录。");
            var before = project.Assets.Select(a => (a.Id, a.RawPath, a.OriginalName, a.Sha256)).ToArray();
            Require(before[0].Id == "Voice01.bsa/000000-00002/a.webp" && before[0].OriginalName == "00002/a.webp",
                "成员 ID 或原始成员名改变。");
            var replay = new ExtractionService().Extract(Scan(source), output);
            Require(before.SequenceEqual(replay.Assets.Select(a => (a.Id, a.RawPath, a.OriginalName, a.Sha256))),
                "重开或重提导致同名文件映射漂移。");
        });
    }
}

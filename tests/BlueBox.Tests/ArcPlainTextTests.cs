using System.IO;
using System.Text;
using BlueBox.Core;

internal static class ArcPlainTextTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("BGI 邻接的 .arc 明文章回按内容诊断，ARC20 仍由原读取器处理", () =>
        {
            string folder = Path.Combine(root, "ARC 散装正文和封包");
            Directory.CreateDirectory(folder);
            byte[] body = ChapterText("\r\n");
            File.WriteAllBytes(Path.Combine(folder, "extra-19.arc"), body);
            File.WriteAllBytes(Path.Combine(folder, "other-volume.arc"), [1, 2, 3, 4]);
            BurikoTests.Pack(folder, "storage.arc", ("body", body));

            var game = new GameScanner().Scan(folder).Candidates.Single(c => c.EngineId == "bgi");
            if (!game.Evidence.Any(e => e.Path == "extra-19.arc" && e.Description.Contains("散装 GBK 章回文本")))
                throw new Exception("GBK 章回文本缺少内容诊断。");
            if (!game.Packages.SequenceEqual([Path.Combine(folder, "storage.arc")]) ||
                game.IndependentSources.Count != 0 ||
                !game.PackageCoverage.Any(row => row.Source == "storage.arc" && row.DirectoryReadable) ||
                !game.PackageCoverage.Any(row => row.Source == "other-volume.arc" && !row.DirectoryReadable) ||
                game.PackageCoverage.Any(row => row.Source == "extra-19.arc"))
                throw new Exception("文本来源影响了 ARC20 读取或被计入封包覆盖。");
        });

        test("带二进制尾部、无效 GBK 或无章节结构的 .arc 保留待识别", () =>
        {
            string folder = Path.Combine(root, "ARC 二进制和缺少结构反例");
            Directory.CreateDirectory(folder);
            byte[] body = ChapterText("\r\n");
            const string wholeText = "note-index.arc";
            File.WriteAllBytes(Path.Combine(folder, wholeText), body);
            string[] unverified = ["control-tail.arc", "truncated-text.arc", "unstructured-body.arc"];
            File.WriteAllBytes(Path.Combine(folder, unverified[0]), [.. body, 0x00, 0x01]);
            File.WriteAllBytes(Path.Combine(folder, unverified[1]), [.. body, 0x81]);
            File.WriteAllBytes(Path.Combine(folder, unverified[2]), ChapterText("\r\n", includeHeadings: false));

            var game = new GameScanner().Scan(folder).Candidates.Single(c => c.EngineId == "unknown");
            if (!game.Evidence.Any(e => e.Path == wholeText && e.Description.Contains("散装 GBK 章回文本")) ||
                game.Evidence.Any(e => unverified.Contains(e.Path) && e.Description.Contains("散装 GBK 章回文本")) ||
                game.PackageCoverage.Any(row => row.Source == wholeText) ||
                !unverified.All(name => game.PackageCoverage.Any(row => row.Source == name && row.Format == "待识别封包")))
                throw new Exception("全文证据或反例未能正确划定封包覆盖。");
        });

        test("单独的 .arc 章回文本在识别报告展示明文证据", () =>
        {
            string folder = Path.Combine(root, "ARC 仅有散装正文");
            Directory.CreateDirectory(folder);
            const string name = "chapter-copy.ARC";
            File.WriteAllBytes(Path.Combine(folder, name), ChapterText("\n"));

            var result = new GameScanner().Scan(folder);
            if (result.Candidates.Count != 0 || result.TrialFolder != null ||
                !result.Notes.Any(note => note.Contains(name) && note.Contains("散装 GBK 章回文本")))
                throw new Exception("散装正文触发了游戏或封包试提取候选，或缺少识别报告证据。");
        });
    }

    private static byte[] ChapterText(string newline, bool includeHeadings = true)
    {
        var text = new StringBuilder();
        for (int chapter = 1; chapter <= 3; chapter++)
        {
            if (includeHeadings) text.Append($"第{chapter}章 院落").Append(newline);
            for (int paragraph = 0; paragraph < 320; paragraph++)
                text.Append("晨光照在院墙上，孩子们从远处结伴而来。那天的雨早已停了，田野上还有浅浅的雾。").Append(newline);
        }
        return CodePagesEncodingProvider.Instance.GetEncoding(936)!.GetBytes(text.ToString());
    }
}

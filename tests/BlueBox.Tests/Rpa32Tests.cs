using System.IO;
using System.Text;
using BlueBox.Core;

internal static class Rpa32Tests
{
    // Independent CPython protocol 4 and zlib fixtures. The script has two extents and a prefix.
    private const string Compact = "UlBBLTMuMiAwMDAwMDAwMDAwMDAwMDZlIGExYjJjM2Q0CmNsZXJrID0gQ2hhcmFjdGVyKCJNaXJhIikKCmxhYmVsIHN0YXJ0OgpzcGxpdCAgICBjbGVyayAiQSBjb25maXJtZWQgcmVwbHkuIgp4nGtgmerIAAG1U3o4i0vyiyr1igoqp8RO0ehi/XZ400KGLtbfIMqZPSU1LTMvVWFK+5Qu1tkQmdNgGQagUGqxHgAapR3f";
    private const string Extended = "UlBBLTMuMiAwMDAwMDAwMDAwMDAwMDgwIDAwMDAwMDgxIGExYjJjM2Q0IDEwMjAzMDQwCmNsZXJrID0gQ2hhcmFjdGVyKCJNaXJhIikKCmxhYmVsIHN0YXJ0OgpzcGxpdCAgICBjbGVyayAiQSBjb25maXJtZWQgcmVwbHkuIgp4nGtgmerIAAG1U3o4i0vyiyr1igoqp8RO0ehiXfB50kaGLtbdIMqZPSU1LTMvVWFK+5Qu1q8QmW6wDANQKLVYDwATeR3j";
    private const string OutOfBounds = "UlBBLTMuMiAwMDAwMDAwMDAwMDAwMDgwIDAwMDAwMDgxIGExYjJjM2Q0IDEwMjAzMDQwCmNsZXJrID0gQ2hhcmFjdGVyKCJNaXJhIikKCmxhYmVsIHN0YXJ0OgpzcGxpdCAgICBjbGVyayAiQSBjb25maXJtZWQgcmVwbHkuIgp4nGtgmerIAAG1U3o4i0vyiyr1igoqp8RO0ehiXfB50kaGLtbdIMqZPSU1LTMvVWFK+5Qu1q8QmS1gGQagUGqxHgAVjh4M";
    private const string HeaderExtent = "UlBBLTMuMiAwMDAwMDAwMDAwMDAwMDZlIGExYjJjM2Q0CmNsZXJrID0gQ2hhcmFjdGVyKCJNaXJhIikKCmxhYmVsIHN0YXJ0OgpzcGxpdCAgICBjbGVyayAiQSBjb25maXJtZWQgcmVwbHkuIgp4nGtgmerIAAG1U3o4i0vyiyr1igoqp8RO0ehi/XZ400KGLtbfIMqZPSU1LTMvVWFK+5Qu1q8QmdNgGQagUGqxHgAhrR45";
    private const string TooLongPrefix = "UlBBLTMuMiAwMDAwMDAwMDAwMDAwMDZlIGExYjJjM2Q0CmNsZXJrID0gQ2hhcmFjdGVyKCJNaXJhIikKCmxhYmVsIHN0YXJ0OgpzcGxpdCAgICBjbGVyayAiQSBjb25maXJtZWQgcmVwbHkuIgp4nGtgmerIAAG1U3o4i0vyiyr1igoqp8RO0ehi/XZ400KGLtZLIMqZPSU1LTMvVWFK+5Qu1tkQmdNgGQagUGqxHgAUZh22";
    private const string ObjectIndex = "UlBBLTMuMiAwMDAwMDAwMDAwMDAwMDZlIGExYjJjM2Q0CmNsZXJrID0gQ2hhcmFjdGVyKCJNaXJhIikKCmxhYmVsIHN0YXJ0OgpzcGxpdCAgICBjbGVyayAiQSBjb25maXJtZWQgcmVwbHkuIgp4nGtgSs7LL4lPjM/NTynNSeWCcNJK85JLMvPzuPQAyMIL9A==";
    private const string Script = "define clerk = Character(\"Mira\")\n\nlabel start:\n    clerk \"A confirmed reply.\"\n";

    internal static void Run(string root, Action<string, Action> test)
    {
        test("RPA-3.2 单密钥表头可提取分段脚本并重开整理", () => Extract(root, "compact", Compact));
        test("RPA-3.2 附加字段及分片密钥异或可走相同提取入口", () => Extract(root, "extended", Extended));
        test("RPA-3.2 拒绝畸形 ASCII 字段、分隔符和过长表头", () =>
        {
            int i = 0;
            foreach (string fields in new[]
            {
                "000000000000008g 00000081 a1b2c3d4 10203040\n",
                "0000000000000080 0000008g a1b2c3d4 10203040\n",
                "0000000000000080 100000081 a1b2c3d4 10203040\n",
                "0000000000000080 00000081 a1b2c3d4 1020304g\n",
                "0000000000000080 00000081 a1b2c3d4 1020304\n",
                "0000000000000080  00000081 a1b2c3d4 10203040\n",
                "0000000000000080 00000081  a1b2c3d4\n",
                "0000000000000080 00000081 a1b2c3d4 \n",
                "0000000000000080 a1b2c3d4\r\n",
                new string('0', 300) + "\n",
                "0000000000000080 a1b2c3d4",
            })
            {
                Reject(root, $"header-{++i}", Encoding.ASCII.GetBytes("RPA-3.2 " + fields), "表头");
            }
        });
        test("RPA-3.2 独立核验压缩目录位置与各分段范围", () =>
        {
            byte[] indexInFlags = Convert.FromBase64String(Extended);
            "0000000000000019"u8.CopyTo(indexInFlags.AsSpan(8));
            Reject(root, "index-into-header", indexInFlags, "压缩目录边界");
            byte[] signedIndex = Convert.FromBase64String(Compact);
            "8000000000000000"u8.CopyTo(signedIndex.AsSpan(8));
            Reject(root, "signed-index", signedIndex, "数值越界");
            Reject(root, "part-into-header", Convert.FromBase64String(HeaderExtent), "分段范围");
            Reject(root, "part-into-index", Convert.FromBase64String(OutOfBounds), "分段范围");
            Reject(root, "prefix-too-long", Convert.FromBase64String(TooLongPrefix), "分段范围");
        });
        test("RPA-3.2 坏 zlib 校验或可调用对象的 pickle 目录均不得提取", () =>
        {
            byte[] corrupt = Convert.FromBase64String(Extended);
            corrupt[^1] ^= 0x40;
            Reject(root, "bad-adler", corrupt);
            Reject(root, "callable", Convert.FromBase64String(ObjectIndex), "数据索引");
        });
    }

    private static void Extract(string root, string variant, string base64)
    {
        string folder = Write(root, variant, Convert.FromBase64String(base64));
        var game = new GameScanner().Scan(folder).Candidates.SingleOrDefault(candidate => candidate.EngineId == "renpy");
        Require(game is { CanExtract: true }, "未通过 RPA-3.2 常规扫描入口。");
        var project = new ExtractionService().Extract(game!, Path.Combine(root, "rpa32-export-" + variant));
        var asset = project.Assets.Single(item => item.Name == "story.rpy");
        Require(File.ReadAllBytes(asset.RawPath).SequenceEqual(Encoding.UTF8.GetBytes(Script)) &&
            asset.StoredSize == asset.DecodedSize - "define "u8.Length,
            "分段前缀未计入 RPA-3.2 声明长度，或物理范围包含相邻数据。");
        Require(ProjectTextService.Run(project).Errors.Count == 0 && ProjectOrganizer.Run(project).Issues.Count == 0,
            "RPA-3.2 内静态剧本解析或整理失败。");
        var line = project.Lines.Single(item => item.Original == "A confirmed reply.");
        Require(line.Speaker == "Mira" && line.NativeSection == "start", "丢失 Character 或 label 的可证来源。");
        var reopened = ProjectRepository.Open(project.Root);
        Require(reopened.Document.DialogueHash == project.Document.DialogueHash &&
            reopened.Lines.Single().Speaker == "Mira", "重开时未保留台词与说话人。");
    }

    private static void Reject(string root, string variant, byte[] bytes, string? diagnostic = null)
    {
        var game = new GameScanner().Scan(Write(root, variant, bytes)).Candidates
            .SingleOrDefault(candidate => candidate.EngineId == "renpy");
        Require(game is { CanExtract: false } && game.Warnings.Count > 0 &&
            (diagnostic == null || game.Warnings.Any(warning => warning.Contains(diagnostic, StringComparison.Ordinal))),
            $"RPA-3.2 异常 {variant} 被允许提取或缺少原因：{string.Join(" / ", game?.Warnings ?? [])}");
    }

    private static string Write(string root, string variant, byte[] bytes)
    {
        string folder = Path.Combine(root, "rpa32-" + variant);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "archive.rpa"), bytes);
        return folder;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

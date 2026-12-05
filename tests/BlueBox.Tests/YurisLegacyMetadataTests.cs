using System.IO;
using System.Text;
using BlueBox.Core;

internal static partial class YurisScenarioTests
{
    private const int LegacyMetadataVersion = 500;
    private const string ScriptListMember = "ysbin/yst_list.ybn";
    private const string LabelListMember = "ysbin/ysl.ybn";

    internal static void RunLegacyMetadata(string root, Action<string, Action> test)
    {
        test("YU-RIS v500 按完整记录核验 YSTL 的 16 和 20 字节尾部", () =>
        {
            foreach (bool withTextCount in new[] { false, true })
            {
                var project = LegacyMetadataProject(root, "ystl-layout-" + withTextCount, LegacyMetadataList(withTextCount, 0));
                var report = ProjectTextService.Run(project);
                Require(report.FailedScripts == 0 &&
                    project.Lines.Select(line => line.NativeSection).SequenceEqual(["script/first.yst", "script/next.yst"]),
                    "YSTL 完整记录未匹配同编号源脚本。");
            }
        });

        test("YU-RIS v500 截断的 YSTL 保留已核验正文的脚本成员路径", () =>
        {
            var project = LegacyMetadataProject(root, "ystl-truncated", LegacyMetadataList(false, 0)[..^1]);
            var report = ProjectTextService.Run(project);
            Require(report.FailedScripts == 1 &&
                project.Lines.Select(line => line.NativeSection).SequenceEqual([MainMember, XorMember]),
                "截断的路径表影响了已核验正文，或提供了未经核验的路径。");
        });

        test("YU-RIS v500 用 CRC32 和索引核验 YSLB 的场景标号", () =>
        {
            var project = LegacyMetadataProject(root, "yslb-crc32", LegacyMetadataList(true, 2),
                LegacyMetadataLabels(0xfeae1a87));
            var report = ProjectTextService.Run(project);
            Require(report.FailedScripts == 0 && project.Lines[0].NativeSection == "script/first.yst · CHAPTER.START" &&
                project.Lines[0].NativeSectionEvidence?.Contains("YSLB", StringComparison.Ordinal) == true,
                "YSLB 的 CRC32 标号未参与场景定位。");
        });

        test("YU-RIS v500 拒绝在同一 YSLB 中混用 CRC32 和 Murmur2", () =>
        {
            var project = LegacyMetadataProject(root, "yslb-mixed-hash", LegacyMetadataList(true, 2),
                LegacyMetadataLabels(0xd4f0f234));
            var report = ProjectTextService.Run(project);
            Require(report.FailedScripts == 1 && project.Lines[0].NativeSection == "script/first.yst" &&
                project.Lines[0].NativeSectionEvidence?.Contains("YSLB", StringComparison.Ordinal) == false,
                "使用不同哈希算法的标号未按同一张表拒绝。");
        });
    }

    private static ProjectSession LegacyMetadataProject(string root, string name, byte[] list, byte[]? labels = null) =>
        Extract(root, name, folder =>
        {
            byte[] schema = Schema();
            Put(schema, 4, LegacyMetadataVersion);
            var entries = new List<(string Name, byte[] Data)>
            {
                (SchemaMember, schema),
                (ScriptListMember, list),
                (MainMember, Script(LegacyMetadataVersion, 0, new(NativeString, 2, Word("導入。")), new(End, 3))),
                (XorMember, Script(LegacyMetadataVersion, 0, new(NativeString, 5, Word("続き。")), new(End, 6)))
            };
            if (labels != null) entries.Add((LabelListMember, labels));
            WriteArchive(folder, entries.ToArray());
        });

    private static byte[] LegacyMetadataList(bool withTextCount, int labels)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("YSTL"u8);
        writer.Write(LegacyMetadataVersion);
        writer.Write(2);
        WriteRow(0, @"script\first.yst", labels);
        WriteRow(1, @"script\next.yst", 0);
        return stream.ToArray();

        void WriteRow(int id, string path, int labelCount)
        {
            byte[] name = Encoding.ASCII.GetBytes(path);
            writer.Write(id);
            writer.Write(name.Length);
            writer.Write(name);
            writer.Write(0L);
            writer.Write(0);
            writer.Write(labelCount);
            if (withTextCount) writer.Write(1);
        }
    }

    private static byte[] LegacyMetadataLabels(uint startHash)
    {
        const uint nextCrc32 = 0xb89fcbc2;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("YSLB"u8);
        writer.Write(LegacyMetadataVersion);
        writer.Write(2);
        for (int bucket = 0; bucket < 256; bucket++)
            writer.Write((bucket > nextCrc32 >> 24 ? 1 : 0) + (bucket > startHash >> 24 ? 1 : 0));
        WriteRow("CHAPTER.NEXT"u8, nextCrc32, 1);
        WriteRow("CHAPTER.START"u8, startHash, 0);
        return stream.ToArray();

        void WriteRow(ReadOnlySpan<byte> name, uint hash, int instruction)
        {
            writer.Write((byte)name.Length);
            writer.Write(name);
            writer.Write(hash);
            writer.Write(instruction);
            writer.Write(0u);
        }
    }
}

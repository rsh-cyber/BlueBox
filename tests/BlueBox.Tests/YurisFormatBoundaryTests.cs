using System.Buffers.Binary;
using System.IO;
using System.Text;
using BlueBox.Core;

internal static class YurisFormatBoundaryTests
{
    private const int Version = 481;
    private const uint Key = 0x263b0376;
    private const byte End = 0, Word = 1, Display = 2, Let = 3, Return = 4;
    private const string Main = "ysbin/yst00000.ybn";
    private const string Second = "ysbin/yst00001.ybn";
    private const string Third = "ysbin/yst00002.ybn";
    private const string List = "ysbin/yst_list.ybn";
    private const string Labels = "ysbin/ysl.ybn";

    internal static void Run(string root, Action<string, Action> test)
    {
        test("YU-RIS v481 的 TXT 源脚本按其 YSTL 编号连接到经核验的 YSLB 标号", () =>
        {
            var (project, report) = Extract(root, "yst-format-txt", (List, ScriptList((0, @"data\scene.txt", 1))),
                (Labels, LabelList()), (Main, Script(0, new(Word, 7, Message("導入。")), new(End, 8))));
            Require(report.FailedScripts == 0 && project.Lines is [var line] &&
                line.NativeSection == "data/scene.txt · CHAPTER.START" && line.NativeSectionEvidence?.Contains("YSLB", StringComparison.Ordinal) == true,
                "v481 的合法 TXT 源路径或同编号标号未生成章节名。");
        });

        test("YU-RIS v481 YSTL 拒绝重复路径、编号错位和路径穿出", () =>
        {
            var cases = new[]
            {
                ScriptList((0, @"data\scene.txt", 0), (1, @"DATA\SCENE.TXT", 0)),
                ScriptList((1, @"data\scene.txt", 0)),
                ScriptList((0, @"data\..\scene.txt", 0)),
            };
            for (int index = 0; index < cases.Length; index++)
            {
                var (project, report) = Extract(root, "yst-format-invalid-list-" + index, (List, cases[index]),
                    (Main, Script(0, new(Word, 7, Message("本文。")), new(End, 8))));
                Require(report.FailedScripts == 1 && project.Lines is [var line] && line.NativeSection == Main,
                    "无效的 YSTL 源路径污染了已经核验的正文。");
            }
        });

        test("YU-RIS 严格 CP936 回退重新解码同一 YSTB 的前序 WORD 与字符串表达式", () =>
        {
            var (project, report) = Extract(root, "yst-format-whole-gbk", (Main, Script(Key,
                new(Word, 11, new Value(0, 0, [0xd6, 0xd0, 0xef, 0xf0, 0xce, 0xc4])),
                new(Display, 12, new Value(0, 3, [0x4d, 4, 0, 0x22, 0xc4, 0xe3, 0x22])), new(End, 13))));
            Require(report.FailedScripts == 0 && project.Lines.Select(line => line.Original).SequenceEqual(["中镳文", "你"]),
                "CP936 回退应重读之前可用 CP932 解码的 WORD，并保留 CP936 对应的汉字。");
        });

        test("YU-RIS 在整份 YSTB 能严格按 CP932 解码时优先保留 CP932", () =>
        {
            var (project, report) = Extract(root, "yst-format-cp932-first", (Main, Script(0,
                new(Word, 11, new Value(0, 0, [0xd6, 0xd0, 0xef, 0xf0, 0xd6, 0xd0])), new(End, 12))));
            Require(report.FailedScripts == 0 && project.Lines is [var line] && line.Original == "ﾖﾐ\nﾖﾐ",
                "可按两种编码解码的字节改变了 CP932 正文。");
        });

        test("YU-RIS 拒绝必须在同一 YSTB 内混用两种编码的文本", () =>
        {
            var (project, report) = Extract(root, "yst-format-mixed-encoding", (Main, Script(0,
                new(Word, 1, new Value(0, 0, [0xa6])), new(Word, 2, new Value(0, 0, [0xc4, 0xe3])), new(End, 3))),
                (Second, Script(0, new(Word, 5, Message("別の本文。")), new(End, 6))));
            Require(report.FailedScripts == 1 && project.Lines.Select(line => line.Original).SequenceEqual(["別の本文。"]),
                "回退泄露了包含互不兼容字节的脚本文本。");
        });

        test("YU-RIS 仅接受 YSCM 声明的 END RESTART 单个数字型参数", () =>
        {
            Value restart = new(0, 1, [0x56, 3, 0, 0x40, 0x35, 0, 0x42, 1, 0, 1, 0x29, 1, 0, 0]);
            var (project, report) = Extract(root, "yst-format-end-restart",
                (Main, Script(Key, new(Word, 1, Message("正しい本文。")), new(End, 2, restart), new(End, 3))),
                (Second, Script(Key, new(Word, 4, Message("誤った型。")), new(End, 5, restart with { Type = 3 }), new(End, 6))),
                (Third, Script(Key, new(Word, 7, Message("誤った項目。")), new(End, 8, restart with { Id = 1 }), new(End, 9))));
            Require(report.FailedScripts == 2 && project.Lines.Select(line => line.Original).SequenceEqual(["正しい本文。"]),
                "未按 END RESTART 的字段和参数类型区分合法脚本与损坏脚本。");
        });

        test("YU-RIS 纯数字 XOR 脚本须由表达式起点和标准 END 独立复核", () =>
        {
            var target = new Value(0, 1, [0x48, 3, 0, 0x40, 0, 0]);
            var number = new Value(0, 1, [0x42, 1, 0, 1]);
            var (_, report) = Extract(root, "yst-format-two-anchors",
                (Main, Script(Key, new(Let, 1, target, number), new(Return, 2), new(End, 3))),
                (Second, Script(Key, new(Let, 1, target, number), new(Return, 2))));
            Require(report.ParsedScripts == 2 && report.FailedScripts == 1,
                "纯数字脚本必须由两个独立的锚点共同确认 XOR 键。");
        });

        test("YU-RIS 空子程序严格核对 RETURN、END 与单调源码行号", () =>
        {
            var (_, report) = Extract(root, "yst-format-empty-return",
                (Main, Script(Key, new(Return, 6), new(End, 10))),
                (Second, Script(Key, new(Return, 10), new(End, 6))),
                (Third, Script(Key, new Command(End, 10))));
            Require(report.ParsedScripts == 2 && report.FailedScripts == 2,
                "空子程序必须同时验证 RETURN、END 和行号区段。");
        });

        YurisScenarioTests.RunRelocatedFormatBoundaries(root, test);
    }

    internal static void RunEmptyScriptProof(string root, Action<string, Action> test)
    {
        const string fourth = "ysbin/yst00003.ybn";
        const string fifth = "ysbin/yst00004.ybn";
        byte[] source = Script(Key, new(Word, 1, Message("本文。")), new(End, 2));

        test("YU-RIS v500 继承同包同 YSTL 的唯一 XOR 键核验单条 END 及 RETURN", () =>
        {
            var (_, report) = Legacy(root, "yst-empty-confirmed", 3, (Main, source),
                (Second, Script(Key, new Command(End, 3))),
                (Third, Script(Key, new Command(Return, 4))));
            Require(report.ParsedScripts == 5 && report.FailedScripts == 0 && report.DisplayFragments == 1,
                "独立成立的同组 XOR 键应只增加已核验的空脚本数。");
        });

        test("YU-RIS v500 多个同组密钥或缺 YSTL 编号不得解认单条终结指令", () =>
        {
            var (_, conflict) = Legacy(root, "yst-empty-conflict", 3, (Main, source),
                (Second, Script(Key, new Command(End, 3))),
                (Third, Script(Key ^ 0x1020304, new(Word, 4, Message("別の本文。")), new(End, 5))));
            Require(conflict.FailedScripts == 1 && conflict.DisplayFragments == 2, "同组两种已验证密钥不得任选其一。");

            var (_, unlisted) = Legacy(root, "yst-empty-unlisted", 1,
                (Main, Script(Key, new Command(End, 3))), (Second, source));
            Require(unlisted.FailedScripts == 1 && unlisted.DisplayFragments == 1, "未在同表登记的脚本不得提供密钥。");
        });

        test("YU-RIS v500 单指令加密垃圾、越界行号及非终结命令保持待核", () =>
        {
            byte[] reserved = Script(Key, new Command(End, 3));
            reserved[34] ^= 1;
            var (_, report) = Legacy(root, "yst-empty-invalid", 5, (Main, source),
                (Second, Script(Key, new Command(Let, 2))),
                (Third, Script(Key, new Command(End, 0))),
                (fourth, reserved), (fifth, [.. Script(Key, new Command(End, 3)), 0]));
            Require(report.FailedScripts == 4 && report.DisplayFragments == 1,
                "必须核对完整指令字、源码行号与无附加区。");
        });

        test("YU-RIS rev-3 项目重开重整写入 rev-4 并保留原资产与显示位置", () =>
        {
            var (project, _) = Legacy(root, "yst-rev4-reopen", 2, (Main, source),
                (Second, Script(Key, new Command(End, 3))));
            var line = project.Lines.Single();
            project.Document.NativeScenarioRevision = 3;
            DataJson.Save(project.ProjectFile, project.Document);
            var reopened = ProjectRepository.Open(project.Root);
            Require(ProjectTextService.NeedsVoiceUpgrade(reopened), "旧 rev-3 项目必须有按新版规则重整入口。");
            var report = ProjectTextService.Run(reopened);
            Require(report.Errors.Count == 0 && reopened.Document.NativeScenarioRevision == 4 &&
                !ProjectTextService.NeedsVoiceUpgrade(reopened) &&
                reopened.Assets.Select(asset => (asset.Id, asset.Sha256)).SequenceEqual(project.Assets.Select(asset => (asset.Id, asset.Sha256))) &&
                reopened.Lines.Single().Id == line.Id && reopened.Lines.Single().Original == line.Original,
                "升级丢失来源或显示位置，或未完整提交新版修订。");
        });

        static (ProjectSession Project, TextParsingReport Report) Legacy(string root, string name, int count,
            params (string Name, byte[] Data)[] entries)
        {
            var list = ScriptList(Enumerable.Range(0, count).Select(id => (id, $"scene/section{id}.yst", 0)).ToArray());
            return Extract(root, name, 500, [.. entries, (List, list)]);
        }
    }

    private sealed record Value(ushort Id, byte Type, byte[] Bytes);
    private sealed record Command(byte Opcode, int Line, params Value[] Values);

    private static (ProjectSession Project, TextParsingReport Report) Extract(string root, string name,
        params (string Name, byte[] Data)[] entries) => Extract(root, name, Version, entries);

    private static (ProjectSession Project, TextParsingReport Report) Extract(string root, string name, int version,
        params (string Name, byte[] Data)[] entries)
    {
        string folder = Path.Combine(root, name, "game");
        YpfTests.WriteArchive(folder, 0x1ea, entries.Prepend((Name: "ysbin/ysc.ybn", Data: Schema())).Select(entry =>
        {
            string member = entry.Name.Replace('/', '\\');
            if (version != Version) BinaryPrimitives.WriteInt32LittleEndian(entry.Data.AsSpan(4), version);
            return new YpfTests.Row(member, (byte)(member.Length ^ 255), YpfArchive.Hash(Encoding.ASCII.GetBytes(member)),
                entry.Data.Length, false, Convert.ToBase64String(entry.Data), YpfArchive.Hash(entry.Data));
        }).ToArray());
        GameCandidate candidate = new GameScanner().Scan(folder).Candidates.Single(found => found.EngineId == "yuris" && found.CanExtract);
        ProjectSession project = new ExtractionService().Extract(candidate, Path.Combine(root, name, "project"));
        return (project, ProjectTextService.Run(project));
    }

    private static Value Message(string value) => new(0, 0, DataJson.Japanese.GetBytes(value));

    private static byte[] Schema() => Build(writer =>
    {
        writer.Write("YSCM"u8);
        writer.Write(Version);
        writer.Write(5);
        writer.Write(0);
        writer.Write("END\0\x01RESTART\0\0\x03WORD\0\0_\0\0LET\0\0RETURN\0\0"u8);
        writer.Write(new byte[37 + 256]);
    });

    private static byte[] ScriptList(params (int Id, string Path, int Labels)[] entries) => Build(writer =>
    {
        writer.Write("YSTL"u8);
        writer.Write(Version);
        writer.Write(entries.Length);
        foreach (var entry in entries)
        {
            byte[] path = Encoding.ASCII.GetBytes(entry.Path);
            writer.Write(entry.Id);
            writer.Write(path.Length);
            writer.Write(path);
            writer.Write(0L);
            writer.Write(0);
            writer.Write(entry.Labels);
            writer.Write(0);
        }
    });

    private static byte[] LabelList() => Build(writer =>
    {
        writer.Write("YSLB"u8);
        writer.Write(Version);
        writer.Write(1);
        for (int bucket = 0; bucket < 256; bucket++) writer.Write(bucket > 0xd4 ? 1 : 0);
        writer.Write((byte)13);
        writer.Write("CHAPTER.START"u8);
        writer.Write(0xd4f0f234u);
        writer.Write(0L);
    });

    private static byte[] Script(uint key, params Command[] commands)
    {
        byte[] code = Build(writer =>
        {
            foreach (var command in commands)
            {
                writer.Write(command.Opcode);
                writer.Write((byte)command.Values.Length);
                writer.Write((ushort)0);
            }
        });
        int at = 0;
        var values = commands.SelectMany(command => command.Values).ToArray();
        byte[] operands = Build(writer =>
        {
            foreach (var value in values)
            {
                writer.Write(value.Id);
                writer.Write(value.Type);
                writer.Write((byte)0);
                writer.Write(value.Bytes.Length);
                writer.Write(at);
                at += value.Bytes.Length;
            }
        });
        byte[] literals = values.SelectMany(value => value.Bytes).ToArray();
        byte[] lines = Build(writer =>
        {
            foreach (var command in commands) writer.Write(command.Line);
        });
        return Build(writer =>
        {
            byte[][] sections = [code, operands, literals, lines];
            writer.Write("YSTB"u8);
            writer.Write(Version);
            writer.Write(commands.Length);
            foreach (byte[] section in sections) writer.Write(section.Length);
            writer.Write(0);
            foreach (byte[] section in sections)
                for (int index = 0; index < section.Length; index++)
                    writer.Write((byte)(section[index] ^ (byte)(key >> (index % 4 * 8))));
        });
    }

    private static byte[] Build(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        write(writer);
        return stream.ToArray();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}

internal static partial class YurisScenarioTests
{
    internal static void RunRelocatedFormatBoundaries(string root, Action<string, Action> test)
    {
        byte[] original = Script(Version, Key, new(RenderExpression, 1, PushString(0, "続く。")), new(End, 2));
        byte[] expression = [0x4d, 4, 0, 0x22, 0xc4, 0xe3, 0x22];
        byte[] relocated = AppendRelocatedLiteral(original, expression, 0);

        test("YU-RIS EVB 覆盖脚本核验源码行区段外完整引用的明文字面量", () =>
        {
            var project = Extract(root, "yst-relocated-literal", folder => WriteEditions(folder,
                original: _ => original, overlay: _ => relocated));
            var report = ProjectTextService.Run(project);
            Require(report.FailedScripts == 0 && project.Lines is [var line] && line.Original == "続く。" &&
                line.PatchReadings is [var reading] && reading.Text == "你" && line.SourceLine == 1,
                "通过 EVB 核验的重定位字面量未保持行号或正确输出 CP936 文本。");
        });

        test("YU-RIS 拒绝未完整引用、引用重叠或未挂载的 YSTB 尾段", () =>
        {
            var unmounted = Extract(root, "yst-relocation-unmounted",
                folder => WriteArchive(folder, (SchemaMember, Schema()), (MainMember, relocated)));
            var unmountedReport = ProjectTextService.Run(unmounted);
            Require(unmountedReport.FailedScripts == 1 && unmounted.Lines.Count == 0,
                "普通 YPF 脚本使用了仅由 EVB 挂载授权的尾段。");

            var extra = Extract(root, "yst-relocation-unreferenced", folder => WriteEditions(folder,
                original: _ => original, overlay: _ => [.. relocated, 0]));
            var extraReport = ProjectTextService.Run(extra);
            Require(extraReport.FailedScripts == 1 && extra.Lines is [var extraLine] && extraLine.PatchReadings?.Count is null or 0,
                "尾段未被完整引用时仍使用了覆盖层文字。");

            byte[] twoDisplays = Script(Version, Key, new(RenderExpression, 1, PushString(0, "続く。")),
                new(RenderExpression, 2, PushString(0, "終わり。")), new(End, 3));
            var overlap = Extract(root, "yst-relocation-overlap", folder => WriteEditions(folder,
                original: _ => twoDisplays, overlay: _ => AppendRelocatedLiteral(twoDisplays, expression, 0, 1)));
            var overlapReport = ProjectTextService.Run(overlap);
            Require(overlapReport.FailedScripts == 1 && overlap.Lines.Count == 2 &&
                overlap.Lines.All(line => line.PatchReadings?.Count is null or 0), "两个参数复用了同一尾段范围。");
        });
    }

    private static byte[] AppendRelocatedLiteral(byte[] script, byte[] expression, params int[] argumentIndices)
    {
        int codeSize = BinaryPrimitives.ReadInt32LittleEndian(script.AsSpan(12));
        int valueSize = BinaryPrimitives.ReadInt32LittleEndian(script.AsSpan(20));
        int lineSize = BinaryPrimitives.ReadInt32LittleEndian(script.AsSpan(24));
        byte[] result = [.. script, .. expression];
        foreach (int index in argumentIndices)
        {
            int argument = 32 + codeSize + index * 12;
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(argument + 4), (uint)expression.Length ^ Key);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(argument + 8), (uint)(valueSize + lineSize) ^ Key);
        }
        return result;
    }
}

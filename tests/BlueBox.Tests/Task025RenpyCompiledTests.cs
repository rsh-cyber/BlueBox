using System.IO;
using System.IO.Compression;
using System.Text;
using BlueBox.Core;

internal static class Task025RenpyCompiledTests
{
    private sealed record Ast(string Type, int Line, (string Field, object? Value)[] Fields);
    private sealed record Expression(string Source, int Line, string Mode = "eval");
    private const string Filename = "game/fixture.rpy";

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-025 Ren'Py RPC2 文案读取静态转换槽及原始 AST 行号", () =>
        {
            var story = Block(Node("Define", 2, ("varname", "guide"), ("store", "store"), ("code", new Expression("""Character("Guide")""", 2))),
                Label("landing", 9, Say(11, "guide", "At the northern quay."), Say(12, null, "Fog.")));
            var project = RunFixture(root, "rpc2", ("game/scripts.rpa", "scene.rpyc", Rpc2(
                Block(Label("wrong_slot", 1, Say(2, null, "Pre-transform decoy."))), story)));
            Check(project.Lines.Count == 2 && Find(project, "At the northern quay.") is { SourceLine: 11, Speaker: "Guide", NativeSection: "landing" } guide &&
                  guide.SourceScript.EndsWith("scene.rpyc", StringComparison.Ordinal) && guide.NativeSectionEvidence?.Contains("2", StringComparison.Ordinal) == true &&
                  Find(project, "Fog.") is { Kind: "narration", Speaker: "", SourceLine: 12 },
                "未采用 RPC2 静态转换槽或丢失了角色、旁白、标签和源码行证据。");
        });

        test("TASK-025 Ren'Py 传统 zlib 编译 AST 解析角色和动态变量间接定义", () =>
        {
            var project = RunFixture(root, "legacy", ("game/scripts.rpa", "scene.rpyc", Zlib(
                Node("Init", 1, ("block", Block(
                    Node("Define", 1, ("varname", "guide"), ("store", "store"), ("code", new Expression("""DynamicCharacter('guide_name')""", 1))),
                    Node("Default", 2, ("varname", "guide_name"), ("store", "store"), ("code", new Expression("initial_name", 2))),
                    Node("Default", 3, ("varname", "initial_name"), ("store", "store"), ("code", new Expression("""'Harbor Keeper'""", 3))),
                    Node("Python", 4, ("store", "store"), ("code", new Expression("""host = Character("Host")""", 4, "exec"))),
                    Node("Define", 5, ("varname", "guest"), ("store", "store"), ("code", new Expression("""DynamicCharacter('guest_name')""", 5))),
                    Node("Default", 6, ("varname", "guest_name"), ("store", "store"), ("code", new Expression("""'Initial guest'""", 6)))))),
                Label("house", 10, Say(11, "guide", "Please wait."), Say(12, "host", "Come inside."),
                    Node("Python", 13, ("store", "store"), ("code", new Expression("guest_name = get_name()", 13, "exec"))),
                    Say(14, "guest", "Variable name."), Say(15, "'Passerby'", "Literal name.")))));
            Check(Find(project, "Please wait.").Speaker == "Harbor Keeper" && Find(project, "Come inside.").Speaker == "Host" &&
                  Find(project, "Literal name.").Speaker == "Passerby" &&
                  Find(project, "Variable name.") is { Speaker: "", Kind: "script-text", DeclaredSpeaker: "Initial guest" },
                "角色变量链、显式初始化或运行时改名的边界发生错误。");
        });

        test("TASK-025 Ren'Py Python 局部变量与同一控制块的字面角色赋值", () =>
        {
            var project = RunFixture(root, "name-scope", ("game/scripts.rpa", "scene.rpyc", Zlib(
                Node("Define", 1, ("varname", "guide"), ("code", new Expression("""Character("Guide")""", 1))),
                Node("Define", 2, ("varname", "other"), ("code", new Expression("""DynamicCharacter("current")""", 2))),
                Node("Default", 3, ("varname", "current"), ("code", new Expression("""'Initial'""", 3))),
                Node("Init", 5, ("block", Block(Node("Python", 5, ("code", new Expression("""
                    def helper():
                        guide = 'Only a local variable'
                    """, 5, "exec")))))),
                Label("first", 10, Say(11, "guide", "Role is known."), Say(12, "other", "No fixed entry name."),
                    Node("Python", 13, ("code", new Expression("""current = "Renamed" """, 13, "exec"))),
                    Say(14, "other", "After the write."),
                    Node("Call", 15),
                    Say(16, "other", "After a control transfer.")))));
            Check(Find(project, "Role is known.").Speaker == "Guide" &&
                  Find(project, "No fixed entry name.").Speaker.Length == 0 &&
                  Find(project, "After the write.") is { Speaker: "Renamed", SpeakerBindingStatus: "named" } renamed &&
                  renamed.SpeakerEvidence?.Contains("13", StringComparison.Ordinal) == true &&
                  Find(project, "After a control transfer.").Speaker.Length == 0,
                "Python 局部变量污染了 store，或未按控制边界隔离字面赋值。");
        });

        test("TASK-025 Ren'Py Python 解构赋值使角色当前名称待核", () =>
        {
            var project = RunFixture(root, "name-destructure", ("game/scripts.rpa", "scene.rpyc", Zlib(
                Node("Define", 1, ("varname", "guide"), ("code", new Expression("""DynamicCharacter("current")""", 1))),
                Node("Default", 2, ("varname", "current"), ("code", new Expression("'Initial'", 2))),
                Label("first", 3, Node("Python", 4, ("code", new Expression("""
                    [other, (store.current, remaining)] = supplied_names()
                    """, 4, "exec"))), Say(5, "guide", "After a destructuring write.")))));
            Check(Find(project, "After a destructuring write.") is
                { Speaker: "", DeclaredSpeaker: "Initial", SpeakerBindingStatus: "unresolved" },
                "被解构写入的 store 名称被当成稳定显示值。");
        });

        test("TASK-025 Ren'Py Translate、TranslateSay 以唯一正式 ID 对齐多语与来源", () =>
        {
            var project = RunFixture(root, "translations",
                ("game/scripts.rpa", "scene.rpyc", Zlib(Label("pier", 1,
                    Translate(2, "pier_line", null, Say(3, null, "A signal in the fog.")),
                    TranslatedSay(4, "pier_next", null, null, "The boat returns.")))),
                ("game/scripts.rpa", "tl/chinese/scene.rpyc", Zlib(
                    TranslatedSay(11, "pier_line", "chinese", null, "雾里有信号。"),
                    Translate(12, "pier_next", "chinese", Say(13, null, "船回来了。")))),
                ("game/scripts.rpa", "tl/french/scene.rpyc", Zlib(
                    TranslatedSay(21, "pier_line", "french", null, "Un signal dans la brume."))));
            var first = Find(project, "A signal in the fog.");
            var second = Find(project, "The boat returns.");
            Check(project.Lines.Count == 2 && first.Translation == "雾里有信号。" &&
                  first.PatchReadings?.Single(reading => reading.Language == "chinese") is { Line: 11, Text: "雾里有信号。" } reading &&
                  reading.Script.Contains("tl/chinese/", StringComparison.Ordinal) && reading.Evidence.Contains("pier_line", StringComparison.Ordinal) &&
                  first.PatchReadings?.Single(item => item.Language == "french").Text == "Un signal dans la brume." &&
                  second.PatchReadings?.Single().Line == 13 && second.Translation == "船回来了。",
                "同一 ID 的两个 AST 翻译节点类型或多语来源未按证据对齐。");
        });

        test("TASK-025 Ren'Py 传统 5003000 哈希 ID 只对齐无碰撞单句", () =>
        {
            var project = RunFixture(root, "legacy-id",
                ("game/scripts.rpa", "scene.rpyc", Zlib(Label("pier", 1, Say(2, null, "An old line.")))),
                ("game/scripts.rpa", "tl/chinese/scene.rpyc", Zlib(TranslatedSay(10, "pier_1ef15c09", "chinese", null, "符合旧版 ID"))));
            Check(Find(project, "An old line.").PatchReadings?.Single() is { Text: "符合旧版 ID" } exact &&
                  exact.Evidence.Contains("5003000", StringComparison.Ordinal), "缺少旧版确定性单句 ID 证据。");
            var ambiguous = RunFixture(root, "legacy-id-collision",
                ("game/scripts.rpa", "scene.rpyc", Zlib(Label("pier", 1, Say(2, null, "An old line."), Say(3, null, "An old line.")))),
                ("game/scripts.rpa", "tl/chinese/scene.rpyc", Zlib(TranslatedSay(10, "pier_1ef15c09", "chinese", null, "无法分配重复序号"))));
            Check(ambiguous.Lines.Count == 3 && ambiguous.Lines.Where(line => !line.PatchOnly).All(line => !line.HasPatchText) &&
                  Find(ambiguous, "无法分配重复序号").PatchOnly, "哈希候选冲突仍被当成唯一译文。");
        });

        test("TASK-025 Ren'Py 重名、语言目录冲突和多句译块只保留独立译文", () =>
        {
            var project = RunFixture(root, "unpaired",
                ("game/scripts.rpa", "scene.rpyc", Zlib(Label("pier", 1,
                    TranslatedSay(2, "duplicate", null, null, "One original."),
                    TranslatedSay(3, "duplicate", null, null, "Other original."),
                    TranslatedSay(4, "split", null, null, "One original but two translations."),
                    TranslatedSay(5, "wrong_folder", null, null, "Folder must agree.")))),
                ("game/scripts.rpa", "tl/chinese/scene.rpyc", Zlib(
                    TranslatedSay(11, "duplicate", "chinese", null, "重名译文"),
                    Translate(12, "split", "chinese", Say(13, null, "译句一"), Say(14, null, "译句二")),
                    TranslatedSay(15, "wrong_folder", "french", null, "目录不符"),
                    TranslatedSay(16, "orphan", "chinese", null, "只有译文"))));
            Check(project.Lines.Count == 9 && project.Lines.Where(line => !line.PatchOnly).All(line => !line.HasPatchText) &&
                  project.Lines.Count(line => line.PatchOnly && line.PatchReadings?.Count == 1) == 5,
                "歧义或孤立的译句被错误配对或丢失。");
        });

        test("TASK-025 Ren'Py Menu、If、While 与 TranslateString 保留选项和译名", () =>
        {
            var whenOpen = new object?[] { "open", Block(Say(5, "guide", "Through the gate.")) };
            var conditional = Node("If", 4, ("entries", Block((object)whenOpen)));
            var loop = Node("While", 6, ("block", Block(Say(7, null, "Time passes."))));
            var options = Block(new object?[] { "Look outside", "True", Block(conditional) }, new object?[] { "Wait", "True", Block(loop) });
            var project = RunFixture(root, "branches",
                ("game/scripts.rpa", "scene.rpyc", Zlib(
                    Node("Define", 1, ("varname", "guide"), ("store", "store"), ("code", new Expression("""Character("Keeper")""", 1))),
                    Label("fork", 2, Node("Menu", 3, ("items", options))))),
                ("game/scripts.rpa", "tl/chinese/scene.rpyc", Zlib(
                    TranslatedString(10, "chinese", "Look outside", "到外面看看"),
                    TranslatedString(12, "chinese", "Keeper", "守门人"))));
            Check(Find(project, "Look outside") is { Kind: "choice", NativeSection: "fork", Translation: "到外面看看" } &&
                  Find(project, "Wait").Kind == "choice" && Find(project, "Time passes.").NativeSection == "fork" &&
                  Find(project, "Through the gate.").Speaker == "Keeper" &&
                  Find(project, "Keeper") is { Kind: "system-text", Translation: "守门人" },
                "菜单选项、分支或界面/角色译名缺失，或译名覆盖了原语言角色。");
        });

        test("TASK-025 Ren'Py 同路径优先 RPY，活动 RPA 抑制备份但原件仍在资产表", () =>
        {
            var project = RunFixture(root, "priority",
                ("game/scripts.rpa", "scene.rpy", "label active:\n    \"From source.\"\n"u8.ToArray()),
                ("game/scripts.rpa", "scene.rpyc", Zlib(Label("stale", 1, Say(2, null, "Stale bytecode.")))),
                ("game/scripts.rpa", "active.rpyc", Zlib(Label("active", 3, Say(4, null, "Active bytecode.")))),
                ("Backup/game/scripts.rpa", "backup_only.rpyc", Zlib(Label("backup", 1, Say(2, null, "Backup only.")))),
                ("Backup/game/scripts.rpa", "scene.rpy", "label backup:\n    \"Backup duplicate.\"\n"u8.ToArray()),
                ("scripts.rpa", "active.rpyc", Zlib(Label("legacy", 1, Say(2, null, "Legacy shadow.")))));
            Check(project.Lines.Select(line => line.Original).ToHashSet(StringComparer.Ordinal).SetEquals(["From source.", "Active bytecode."]) &&
                  project.Assets.Count == 6, "备份或同路径的低优先级来源被误用，或原始资产被移除。");
            var backup = RunFixture(root, "backup-alone",
                ("Backup/game/scripts.rpa", "fallback.rpyc", Zlib(Label("fallback", 1, Say(2, null, "Only available backup.")))));
            Check(Find(backup, "Only available backup.").NativeSection == "fallback", "没有活动剧本包时也抑制了唯一来源。");
        });

        test("TASK-025 Ren'Py UserStatement 语音仅绑定同块相邻台词", () =>
        {
            // Four mono PCM frames at 8 kHz.
            byte[] wave = Convert.FromHexString("524946462C00000057415645666D74201000000001000100401F0000803E00000200100064617461080000000100000002000000");
            var project = RunFixture(root, "voice",
                ("game/scripts.rpa", "scene.rpyc", Zlib(Label("landing", 1,
                    Node("UserStatement", 2, ("line", "voice \"dialogue.wav\"")),
                    Say(3, null, "Verified voice."),
                    Node("UserStatement", 4, ("line", "voice \"dialogue.wav\"")),
                    Node("While", 5, ("block", Block(Say(6, null, "A different block.")))),
                    Node("UserStatement", 7, ("line", "play sound \"effect.wav\""))))),
                ("game/scripts.rpa", "dialogue.wav", wave),
                ("game/scripts.rpa", "effect.wav", wave));
            Check(Find(project, "Verified voice.") is { VoiceStatus: "script-path", VoiceCall.Line: 2 } bound &&
                  bound.VoicePaths.Count == 1 && Find(project, "A different block.").VoicePaths.Count == 0 &&
                  project.Document.ScriptResourceUses?.Any(use => use.Category == "音效" && use.Reference == "effect.wav") == true,
                "编译脚本的相邻语音或字面音效证据丢失，或语音越过分支边界。");
        });

        test("TASK-025 Ren'Py 损坏、畸形、递归超限与读取拒绝均保留其他脚本", () =>
        {
            Ast nested = Say(300, null, "Beyond AST limit.");
            for (int n = 0; n < 260; n++) nested = Node("While", 100, ("block", Block(nested)));
            var project = Fixture(root, "bad",
                ("game/scripts.rpa", "good.rpyc", Zlib(Label("good", 1, Say(2, null, "Good source.")))),
                ("game/scripts.rpa", "broken.rpyc", "RENPY RPC2"u8.ToArray()),
                ("game/scripts.rpa", "unsafe.rpyc", Compress([0x80, 2, .."cos\nsystem\n)"u8, 0x81, (byte)'.'])),
                ("game/scripts.rpa", "deep.rpyc", Zlib(nested)),
                ("game/scripts.rpa", "locked.rpyc", Zlib(Label("locked", 1, Say(2, null, "Locked source.")))));
            using var locked = File.Open(project.Assets.Single(asset => asset.Name == "locked.rpyc").RawPath, FileMode.Open, FileAccess.Read, FileShare.None);
            var report = ProjectTextService.Run(project, buildVoiceIndex: false);
            Check(report.FailedScripts == 4 && report.ParsedScripts == 1 && project.Lines.Count == 1 &&
                  Find(project, "Good source.").Kind == "narration" && report.Errors.Any(error => error.Contains("locked.rpyc", StringComparison.Ordinal)),
                "无效脚本、过深 AST 或读取拒绝未按单文件隔离。");
        });
    }

    private static ProjectSession RunFixture(string root, string name, params (string Package, string Member, byte[] Value)[] assets)
    {
        var project = Fixture(root, name, assets);
        var report = ProjectTextService.Run(project, buildVoiceIndex: false);
        Check(report.Errors.Count == 0, "解析遇到意外错误。");
        return project;
    }

    private static ProjectSession Fixture(string root, string name, params (string Package, string Member, byte[] Value)[] assets)
    {
        string target = Path.Combine(root, "task025-renpy", name);
        var project = new ProjectSession
        {
            Root = target,
            Document = new()
            {
                Engine = StaticScenarioFiles.Renpy,
                SourceRoot = Path.Combine(target, "source"),
                StaticScenarioLooseCollected = true,
                PackageCoverage = assets.GroupBy(item => item.Package, StringComparer.OrdinalIgnoreCase)
                    .Select(group => new PackageCoverage { Source = group.Key, Format = "RPA", DirectoryReadable = true,
                        DirectoryEntries = group.Count(), Exported = group.Count() }).ToList()
            }
        };
        foreach (var (package, member, bytes) in assets)
        {
            string id = package + "/" + member;
            string path = Path.Combine(target, "raw", id);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            project.Assets.Add(new AssetRecord
            {
                Id = id, Name = member, Package = package, RawPath = path, Kind = AssetKinds.Classify(member).Kind,
                StoredSize = bytes.Length, DecodedSize = bytes.Length, Sha256 = SafeFiles.HashFile(path)
            });
        }
        return project;
    }

    private static DialogueLine Find(ProjectSession project, string text) =>
        project.Lines.SingleOrDefault(line => line.Original == text) ?? throw new InvalidDataException("未读出预期台词：" + text);

    private static Ast Node(string type, int line, params (string Field, object? Value)[] fields) => new(type, line, fields);
    private static List<object?> Block(params object?[] values) => [..values];
    private static Ast Label(string name, int line, params Ast[] children) => Node("Label", line, ("name", name), ("hide", false), ("block", Block(children)));
    private static Ast Say(int line, string? who, string what) => Node("Say", line, ("who", who), ("what", what),
        ("attributes", null), ("with_", null), ("interact", true));
    private static Ast Translate(int line, string id, string? language, params Ast[] children) =>
        Node("Translate", line, ("identifier", id), ("language", language), ("block", Block(children)));
    private static Ast TranslatedSay(int line, string id, string? language, string? who, string what) =>
        Node("TranslateSay", line, ("identifier", id), ("language", language), ("who", who), ("what", what));
    private static Ast TranslatedString(int line, string language, string old, string updated) =>
        Node("TranslateString", line, ("language", language), ("old", old), ("new", updated), ("newloc", new object?[] { Filename, line + 1 }));

    private static byte[] Zlib(params Ast[] nodes) => Compress(Pickle(Block(nodes)));

    private static byte[] Rpc2(List<object?> preTransform, List<object?> postTransform)
    {
        byte[] first = Compress(Pickle(preTransform)), second = Compress(Pickle(postTransform));
        using var memory = new MemoryStream();
        using var writer = new BinaryWriter(memory);
        writer.Write("RENPY RPC2"u8);
        writer.Write(1);
        writer.Write(46);
        writer.Write(first.Length);
        writer.Write(2);
        writer.Write(46 + first.Length);
        writer.Write(second.Length);
        writer.Write(new byte[12]);
        writer.Write(first);
        writer.Write(second);
        writer.Write(new byte[16]);
        return memory.ToArray();
    }

    private static byte[] Pickle(List<object?> nodes)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(new byte[] { 0x80, 2 });
        Op('}');
        Value("version");
        Value(5_003_000);
        Op('s');
        Value(nodes);
        writer.Write((byte)0x86);
        Op('.');
        return stream.ToArray();

        void Op(char opcode) => writer.Write((byte)opcode);
        void New(string type)
        {
            Op('c');
            writer.Write(Encoding.ASCII.GetBytes($"renpy.ast\n{type}\n"));
            Op(')');
            writer.Write((byte)0x81);
        }

        void Value(object? value)
        {
            switch (value)
            {
                case null: Op('N'); break;
                case bool flag: writer.Write((byte)(flag ? 0x88 : 0x89)); break;
                case int number: Op('J'); writer.Write(number); break;
                case string text:
                    byte[] data = Encoding.UTF8.GetBytes(text);
                    Op('X');
                    writer.Write(data.Length);
                    writer.Write(data);
                    break;
                case List<object?> list:
                    Op(']');
                    foreach (var item in list) { Value(item); Op('a'); }
                    break;
                case object?[] tuple:
                    Op('(');
                    foreach (var item in tuple) Value(item);
                    Op('t');
                    break;
                case Ast node:
                    New(node.Type);
                    Op('N');
                    Op('}');
                    Set("filename", Filename);
                    Set("linenumber", node.Line);
                    foreach (var (field, fieldValue) in node.Fields) Set(field, fieldValue);
                    writer.Write((byte)0x86);
                    Op('b');
                    break;
                case Expression expr:
                    New("PyCode");
                    Value(new object?[] { 1, expr.Source, new object?[] { Filename, expr.Line, 1_700_000_000 }, expr.Mode });
                    Op('b');
                    break;
                default: throw new InvalidDataException();
            }
        }

        void Set(string field, object? value) { Value(field); Value(value); Op('s'); }
    }

    private static byte[] Compress(byte[] bytes)
    {
        using var stream = new MemoryStream();
        using (var zlib = new ZLibStream(stream, CompressionLevel.Fastest, leaveOpen: true)) zlib.Write(bytes);
        return stream.ToArray();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}

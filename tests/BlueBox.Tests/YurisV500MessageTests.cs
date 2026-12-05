using System.IO;
using System.Text;
using BlueBox.Core;

internal static class YurisV500MessageTests
{
    internal static void Run(string root, Action<string, Action> test) => YurisScenarioTests.RunLegacyMessageTests(root, test);
}

internal static partial class YurisScenarioTests
{
    private const int LegacyNameVersion = 500;
    private const int NamePhase = 801, NameGate = 802, NameText = 803, NameGraphic = 804, WordBuffer = 805;
    private const int Names = 810, Displays = 811, Graphics = 812, Globals = 813, Locals = 814, NameCount = 815,
        MarkCount = 816, Marks = 817, NameLimit = 818, ScratchSize = 819;
    private const int IntParameters = 821, StrParameters = 822, IntResults = 823, StrResults = 824,
        DynamicGlobals = 825, DynamicLocals = 826, LoopCounter = 827;

    internal static void RunLegacyMessageTests(string root, Action<string, Action> test)
    {
        test("YU-RIS v500 姓名窗通过旧版 NameSet 链路识别登记别名与旁白", () =>
        {
            var project = ReadNames("registered", b =>
            {
                b.Word("旧役「合図です」");
                b.Word("戸が開いた。");
            });
            NameLine(project, 0, "dialogue", "案内役", "「合図です」");
            NameLine(project, 1, "narration", "", "戸が開いた。");
        });

        test("YU-RIS v500 姓名窗只用校验过的绘制参数证明说话人", () =>
        {
            var project = ReadNames("broken-render", b => b.Word("旧役「合図です」"), wrongRenderInput: true);
            NameLine(project, 0, "script-text", "", "旧役「合図です」");
        });

        test("YU-RIS v500 姓名窗拒绝在查表与绘制之间改写姓名槽的例程", () =>
        {
            var project = ReadNames("overwrite-render", b => b.Word("旧役「合図です」"), overwrittenRenderInput: true);
            NameLine(project, 0, "script-text", "", "旧役「合図です」");
        });

        test("YU-RIS v500 姓名窗重开时复核辅助脚本指纹", () =>
        {
            var project = ReadNames("reopen", b => b.Word("旧役「合図です」"));
            NameLine(ProjectRepository.Open(project.Root), 0, "dialogue", "案内役", "「合図です」");
            string render = Member(project, "ysbin/yst00006.ybn").RawPath;
            byte[] changed = File.ReadAllBytes(render);
            changed[^1] ^= 1;
            File.WriteAllBytes(render, changed);
            NameLine(ProjectRepository.Open(project.Root), 0, "script-text", "", "旧役「合図です」");
        });

        test("YU-RIS v500 姓名窗证明直线字面覆盖并保留完整消息正文", () =>
        {
            var project = ReadNames("literal", b =>
            {
                b.Call("es.TX.ACL.SET", b.Field("GOSUB", "PINT", 1, Number(0)));
                b.Let(StrVar(NameGraphic), Quoted(""));
                b.Let(StrVar(NameText), Quoted("門番"));
                b.Word("旧役「合図です」");
                b.Word("続いた。");
                b.Call("es.TX.ACL.SET", b.Field("GOSUB", "PINT", 1, Number(1)));
                b.Word("旧役「道はこちら」");
            });
            NameLine(project, 0, "dialogue", "門番", "旧役「合図です」");
            NameLine(project, 1, "script-text", "", "続いた。");
            NameLine(project, 2, "dialogue", "案内役", "「道はこちら」");
        });

        test("YU-RIS v500 姓名窗遇到动态变量或分支覆盖保留原文待解析", () =>
        {
            var project = ReadNames("dynamic", b =>
            {
                b.If(IntVar(901), "afterOverride");
                b.Call("es.TX.ACL.SET", b.Field("GOSUB", "PINT", 1, Number(0)));
                b.Let(StrVar(NameGraphic), Quoted(""));
                b.Let(StrVar(NameText), StrVar(903));
                b.Word("旧役「合図です」");
                b.Mark("afterOverride");
                b.Instruction("IFEND");
                b.Word("戸が開いた。");
                b.Call("es.NameSet", b.Field("GOSUB", "PSTR", 3, Quoted("未証明")));
                b.Word("旧役「道はこちら」");
            });
            NameLine(project, 0, "script-text", "", "旧役「合図です」");
            NameLine(project, 1, "script-text", "", "戸が開いた。");
            NameLine(project, 2, "script-text", "", "旧役「道はこちら」");
        });

        test("YU-RIS v500 姓名登记经运行期替换的条目继续待解析", () =>
        {
            var project = ReadNames("runtime-registry", b =>
            {
                b.Word("旧役「合図です」");
                b.Word("戸が開いた。");
            }, runtimeAlias: true);
            NameLine(project, 0, "script-text", "", "旧役「合図です」");
            NameLine(project, 1, "narration", "", "戸が開いた。");
        });

        test("YU-RIS v500 姓名窗不会忽略循环回边上的名字覆盖", () =>
        {
            var project = ReadNames("loop", b =>
            {
                b.Loop(Number(2), "secondPass");
                b.Word("旧役「道はこちら」");
                b.Call("es.TX.ACL.SET", b.Field("GOSUB", "PINT", 1, Number(0)));
                b.Let(StrVar(NameGraphic), Quoted(""));
                b.Let(StrVar(NameText), Quoted("門番"));
                b.Word("戸が開いた。");
                b.Mark("secondPass"); b.Instruction("LOOPEND");
            });
            NameLine(project, 0, "script-text", "", "旧役「道はこちら」");
            NameLine(project, 1, "dialogue", "門番", "戸が開いた。");
        });

        test("YU-RIS v500 姓名窗会传播同脚本子程序中的名字覆盖", () =>
        {
            var project = ReadNames("subroutine", b =>
            {
                b.Call("fixture.gate");
                b.Word("旧役「道はこちら」");
                b.Return();
                b.Routine("fixture.gate");
                b.Call("fixture.dynamic");
                b.Return();
                b.Routine("fixture.dynamic");
                b.Call("es.TX.ACL.SET", b.Field("GOSUB", "PINT", 1, IntVar(901)));
                b.Return();
            });
            NameLine(project, 0, "script-text", "", "旧役「道はこちら」");
        });

        test("YU-RIS v500 姓名窗会传播跨脚本子程序中的动态覆盖", () =>
        {
            var project = ReadNames("cross-script-write", b =>
            {
                b.Call("fixture.remote");
                b.Word("旧役「道はこちら」");
            }, helper: b =>
            {
                b.Call("es.TX.ACL.SET", b.Field("GOSUB", "PINT", 1, IntVar(901)));
            });
            NameLine(project, 0, "script-text", "", "旧役「道はこちら」");
        });

        test("YU-RIS v500 姓名窗保留发生在覆盖与出站跳转前的已证对白", () =>
        {
            var project = ReadNames("before-outgoing", b =>
            {
                b.Word("旧役「道はこちら」");
                b.Call("fixture.remote");
                b.Instruction("GO", b.Field("GO", "#", 3, Quoted("fixture.remote")));
            }, helper: b => b.Call("es.TX.ACL.SET", b.Field("GOSUB", "PINT", 1, IntVar(901))));
            NameLine(project, 0, "dialogue", "案内役", "「道はこちら」");
        });

        test("YU-RIS v500 姓名窗重开时复核跨脚本调用的辅助指纹", () =>
        {
            var project = ReadNames("cross-script-proof", b =>
            {
                b.Call("fixture.remote");
                b.Word("旧役「道はこちら」");
            }, helper: b => b.Let(StrVar(950), Quoted("別枠")));
            NameLine(ProjectRepository.Open(project.Root), 0, "dialogue", "案内役", "「道はこちら」");
            string helper = Member(project, "ysbin/yst00007.ybn").RawPath;
            byte[] changed = File.ReadAllBytes(helper);
            changed[^1] ^= 1;
            File.WriteAllBytes(helper, changed);
            NameLine(ProjectRepository.Open(project.Root), 0, "script-text", "", "旧役「道はこちら」");
        });

        test("YU-RIS v500 姓名窗会识别 VARACT 的独立写入槽", () =>
        {
            var project = ReadNames("copy-output", b =>
            {
                b.Call("es.TX.ACL.SET", b.Field("GOSUB", "PINT", 1, Number(0)));
                b.Let(StrVar(NameGraphic), Quoted(""));
                b.Let(StrVar(NameText), Quoted("門番"));
                b.Instruction("VARACT", b.Field("VARACT", "COPY", 1, Number(1)), b.Field("VARACT", "SET", 3, StrVar(NameGraphic)),
                    b.Field("VARACT", "LET", 3, StrVar(NameText)));
                b.Let(StrVar(NameGraphic), Quoted(""));
                b.Word("戸が開いた。");
            });
            NameLine(project, 0, "script-text", "", "戸が開いた。");
        });

        test("YU-RIS v500 姓名窗会识别隐式变量写入指令", () =>
        {
            var project = ReadNames("implicit-write", b =>
            {
                b.Call("es.TX.ACL.SET", b.Field("GOSUB", "PINT", 1, Number(0)));
                b.Let(StrVar(NameGraphic), Quoted(""));
                b.Let(StrVar(NameText), Quoted("門番"));
                b.Declare("G_STR2", StrVar(NameText), StrVar(950));
                b.Word("戸が開いた。");
            });
            NameLine(project, 0, "script-text", "", "戸が開いた。");
        });

        ProjectSession ReadNames(string suffix, Action<NameFixture> story, bool wrongRenderInput = false, bool runtimeAlias = false,
            Action<NameFixture>? helper = null, bool overwrittenRenderInput = false)
        {
            var project = Extract(root, "ystb-v500-name-" + suffix, folder =>
                WriteLegacyNames(folder, story, wrongRenderInput, runtimeAlias, helper, overwrittenRenderInput));
            ProjectTextService.Run(project);
            return project;
        }
    }

    private static void NameLine(ProjectSession project, int position, string kind, string speaker, string body)
    {
        var line = project.Lines.Where(line => line.SourceScript == Member(project, MainMember).Id)
            .OrderBy(line => line.ScriptOffset).ElementAt(position);
        Require(line.Kind == kind && line.Speaker == speaker && line.Original == body,
            $"旧版姓名窗结果不符（指令 0x{line.ScriptOffset:X}），预期 {kind}/{speaker}/{body}，得到 {line.Kind}/{line.Speaker}/{line.Original}。");
    }

    private static void WriteLegacyNames(string folder, Action<NameFixture> story, bool wrongRenderInput, bool runtimeAlias,
        Action<NameFixture>? helper, bool overwrittenRenderInput)
    {
        NameFixture caller = new();
        caller.Routine("STORY.START"); story(caller); caller.Instruction("END");

        NameFixture startup = new();
        startup.Routine("ES.FIRST.LOOP"); startup.Call("ES.CHARNAME.DEFINE"); startup.Return();

        NameFixture definitions = new();
        definitions.Routine("ES.CHARNAME.DEFINE");
        definitions.Call("es.CHAR.NAME.MARK.SET", definitions.Field("GOSUB", "PSTR", 3, Quoted("「")));
        definitions.Call("es.CHAR.NAME", definitions.Field("GOSUB", "PSTR", 3, Quoted("旧役")),
            definitions.Field("GOSUB", "PSTR2", 3, Quoted("案内役")),
            definitions.Field("GOSUB", "PSTR3", 3, Quoted("")),
            definitions.Field("GOSUB", "PINT4", 1, runtimeAlias ? Number(5) : NegativeOneValue),
            definitions.Field("GOSUB", "PINT5", 1, NegativeOneValue));
        definitions.Return(); definitions.Instruction("END");

        NameFixture names = new();
        names.Declare("S_INT", IntVar(NameCount), LongZeroValue);
        names.Declare("S_INT", IntVar(MarkCount), LongZeroValue);
        names.Declare("S_INT", IntVar(NameLimit), Number(100));
        names.Routine("es.CHAR.NAME");
        names.If([.. IntArg(4), .. IntVar(NameLimit), 0x5a, 0, 0], "register");
        names.Call("es._mes"); names.Instruction("END"); names.Mark("register"); names.Instruction("IFEND");
        names.Increment(NameCount);
        names.Append(Names, StrArg(1), 3); names.Append(Displays, StrArg(2), 3); names.Append(Graphics, StrArg(3), 3);
        names.Append(Globals, IntArg(4), 1); names.Append(Locals, IntArg(5), 1);
        names.Return();
        names.Routine("es.CHAR.NAME.MARK.SET");
        names.Increment(MarkCount); names.Append(Marks, StrArg(1), 3); names.Return();

        const int prefix = 830, candidateLength = 831, textLength = 832, copied = 833, selected = 834, candidate = 835, shown = 836;
        NameFixture finder = new();
        finder.Routine("es.CHAR.NAME.SEARCH");
        finder.Declare("STR", StrVar(prefix), Quoted("")); finder.Declare("INT", IntVar(candidateLength), LongZeroValue);
        finder.Declare("INT", IntVar(textLength), LongZeroValue); finder.Declare("STR", StrVar(copied), Quoted(""));
        finder.Declare("INT", IntVar(selected), LongZeroValue); finder.Declare("INT", IntVar(candidate), LongZeroValue);
        finder.Loop(IntVar(NameCount), "outerEnd");
        byte[] lookupKey = NameIndex(Names, IntVar(LoopCounter), stringArray: true);
        finder.Call("es._strlen", finder.Field("GOSUB", "PSTR", 3, lookupKey));
        finder.Let(IntVar(candidateLength), IntResult(1), 1);
        finder.Call("es._strlen", finder.Field("GOSUB", "PSTR", 3, StrArg(1)));
        finder.Let(IntVar(textLength), IntResult(1), 1);
        finder.If([.. IntVar(textLength), .. IntVar(candidateLength), .. Number(1), (byte)'+', 0, 0, 0x5a, 0, 0], "sizeEnd");
        finder.Call("es._strmid", finder.Field("GOSUB", "PSTR", 3, StrArg(1)), finder.Field("GOSUB", "PINT2", 1, Number(1)),
            finder.Field("GOSUB", "PINT3", 1, [.. IntVar(candidateLength), .. Number(1), (byte)'+', 0, 0]));
        finder.Let(StrVar(copied), StrResult(1)); finder.Let(IntVar(candidate), IntVar(LoopCounter), 1);
        finder.Loop(IntVar(MarkCount), "innerEnd");
        finder.If([.. StrVar(copied), .. NameIndex(Names, IntVar(candidate), stringArray: true),
            .. NameIndex(Marks, IntVar(LoopCounter), stringArray: true), (byte)'+', 0, 0, (byte)'=', 0, 0], "matchEnd");
        finder.Let(IntVar(selected), IntVar(candidate), 1);
        finder.Instruction("LOOPBREAK", finder.Field("LOOPBREAK", "LV", 1, Number(2)));
        finder.Mark("matchEnd"); finder.Instruction("IFEND");
        finder.Mark("innerEnd"); finder.Instruction("LOOPEND");
        finder.Mark("sizeEnd"); finder.Instruction("IFEND");
        finder.Mark("outerEnd"); finder.Instruction("LOOPEND");
        finder.Declare("STR", StrVar(shown), NameIndex(Displays, IntVar(selected), stringArray: true));
        AddAlias(Globals, DynamicGlobals, "globalEnd"); AddAlias(Locals, DynamicLocals, "localEnd");
        finder.Return(finder.Field("RETURN", "RINT", 1, IntVar(selected)), finder.Field("RETURN", "RINT2", 1, IntVar(candidateLength)),
            finder.Field("RETURN", "RSTR3", 3, StrVar(shown)),
            finder.Field("RETURN", "RSTR4", 3, NameIndex(Graphics, IntVar(selected), stringArray: true)),
            finder.Field("RETURN", "RINT5", 1, IntVar(textLength)));

        void AddAlias(int mapping, int values, string end)
        {
            byte[] selector = NameIndex(mapping, IntVar(selected));
            finder.If([.. selector, .. Number(0), 0x5a, 0, 0], end);
            finder.Let(StrVar(shown), NameIndex(values, selector, stringArray: true));
            finder.Mark(end); finder.Instruction("IFEND");
        }

        NameFixture strings = new();
        strings.Routine("es._strlen");
        strings.Declare("INT", IntVar(850), LongZeroValue);
        strings.Instruction("VARINFO", strings.Field("VARINFO", "LENGTH", 1, Number(1)),
            strings.Field("VARINFO", "SET", 3, StrArg(1)), strings.Field("VARINFO", "LET", 1, IntVar(850)));
        strings.Return(strings.Field("RETURN", "RINT", 1, IntVar(850)));
        strings.Routine("es._strmid");
        byte[] from = IntVar(851), requested = IntVar(852), available = IntVar(853);
        strings.Declare("STR", StrVar(854), Quoted("")); strings.Declare("INT", from, IntArg(2)); strings.Declare("INT", requested, IntArg(3));
        strings.Declare("INT", available, LongZeroValue);
        strings.Instruction("VARINFO", strings.Field("VARINFO", "LENGTH", 1, Number(1)),
            strings.Field("VARINFO", "SET", 3, StrArg(1)), strings.Field("VARINFO", "LET", 1, available));
        strings.If([.. available, .. Number(0), (byte)'>', 0, 0], "copyEnd");
        strings.If([.. from, .. Number(0), (byte)'>', 0, 0, .. from, .. available, 0x53, 0, 0, (byte)'&', 0, 0,
            .. requested, .. Number(0), (byte)'>', 0, 0, (byte)'&', 0, 0], "validEnd");
        byte[] remaining = [.. available, .. from, (byte)'-', 0, 0, .. Number(1), (byte)'+', 0, 0];
        strings.If([.. requested, .. remaining, (byte)'>', 0, 0], "clampEnd");
        strings.Let(requested, remaining, 1); strings.Mark("clampEnd"); strings.Instruction("IFEND");
        strings.Instruction("VARACT", strings.Field("VARACT", "COPY", 1, Number(1)), strings.Field("VARACT", "SET", 3, StrArg(1)),
            strings.Field("VARACT", "LET", 3, StrVar(854)), strings.Field("VARACT", "POS", 1, from), strings.Field("VARACT", "LENGTH", 1, requested));
        strings.Mark("validEnd"); strings.Instruction("IFEND"); strings.Mark("copyEnd"); strings.Instruction("IFEND");
        strings.Return(strings.Field("RETURN", "RSTR", 3, StrVar(854)));

        NameFixture window = new();
        window.Routine("es.TEXTTASK.LOOP");
        window.Loop(Number(0xff), "dispatchEnd");
        Dispatch(0, "es.TX.100"); Dispatch(9, "es.TX.100.2"); Dispatch(1, "es.TX.101"); Dispatch(2, "es.TX.Ready");
        Dispatch(3, "es.TX.Main.103"); window.Mark("dispatchEnd"); window.Instruction("LOOPEND"); window.Return();
        window.Routine("es.TX.100");
        window.If(IntVar(806), "clearEnd"); window.Let(IntVar(806), Number(0), 1); window.Call("es.NAMEW.CLEAR");
        window.Mark("clearEnd"); window.Instruction("IFEND"); window.Let(IntVar(NamePhase), Number(9), 1); window.Return();
        window.Routine("es.TX.100.2");
        window.Let(StrVar(WordBuffer), StrVar(0x46)); window.Let(StrVar(807), StrVar(0x47));
        window.Call("es._strlen", window.Field("GOSUB", "PSTR", 3, StrVar(807)));
        window.Let(IntVar(808), IntResult(1), 1); window.If([.. IntVar(809), .. IntVar(808), 0x53, 0, 0], "readEnd");
        window.Let(IntVar(NamePhase), Number(1), 1); window.Mark("readEnd"); window.Instruction("IFEND"); window.Return();
        window.Routine("es.TX.101"); window.Let(IntVar(NamePhase), Number(2), 1); window.Return();
        window.Routine("es.TX.Ready"); window.Let(IntVar(NamePhase), Number(3), 1); window.Return();
        window.Routine("es.TX.Main.103");
        window.If(IntVar(NameGate), "checkEnd"); window.Call("es.TX.CHARNAME.CHK"); window.Mark("checkEnd"); window.Instruction("IFEND");
        if (overwrittenRenderInput) window.Let(StrVar(NameText), StrVar(951));
        window.Call("es.NameSet"); window.Let(IntVar(NamePhase), Number(4), 1); window.Return();
        window.Routine("es.TX.CHARNAME.CHK");
        window.Call("es.CHAR.NAME.SEARCH", window.Field("GOSUB", "PSTR", 3, StrVar(WordBuffer)));
        window.Let(IntVar(860), IntResult(1), 1); window.Let(IntVar(861), IntResult(2), 1);
        window.Let(StrVar(NameText), StrResult(3)); window.Let(StrVar(NameGraphic), StrResult(4)); window.Let(IntVar(862), IntResult(5), 1);
        window.If([.. IntVar(860), .. Number(0), (byte)'>', 0, 0], "cutEnd");
        window.Instruction("VARACT", window.Field("VARACT", "CUT", 1, Number(1)),
            window.Field("VARACT", "SET", 3, StrVar(WordBuffer)), window.Field("VARACT", "POS", 1, Number(1)),
            window.Field("VARACT", "LENGTH", 1, IntVar(861)));
        window.Mark("cutEnd"); window.Instruction("IFEND"); window.Return();
        window.Routine("es.NameSet");
        window.If([.. StrVar(NameGraphic), .. Quoted(""), (byte)'!', 0, 0], "imageElse", "renderEnd");
        window.Let(IntVar(806), Number(1), 1);
        window.Instruction("CG", window.Field("CG", "FILE", 3, StrVar(NameGraphic)));
        window.Instruction("IFBLEND"); window.Mark("imageElse");
        window.Else([.. StrVar(NameText), .. Quoted(""), (byte)'!', 0, 0], "renderEnd");
        window.Let(IntVar(806), Number(1), 1);
        window.Call("es.BT.FONT.DRAW.SET", window.Field("GOSUB", "PSTR", 3, Quoted("fixture.window")),
            window.Field("GOSUB", "PINT2", 1, Number(0)), window.Field("GOSUB", "PSTR3", 3, StrVar(wrongRenderInput ? WordBuffer : NameText)));
        window.Mark("renderEnd"); window.Instruction("IFEND"); window.Return();
        window.Routine("es.TX.ACL.SET"); window.Let(IntVar(NameGate), IntArg(1), 1); window.Return();
        window.Routine("es.TextTask.Init");
        window.Let(IntVar(NameGate), Number(1), 1);
        window.Let(StrVar(NameText), Quoted("")); window.Let(StrVar(NameGraphic), Quoted("")); window.Return();
        window.Routine("es.NAMEW.CLEAR"); window.Return();
        window.Routine("es.BT.FONT.DRAW.SET");
        window.Declare("STR", StrVar(863), StrArg(3));
        window.Call("es.FONT.DRAW.SET", window.Field("GOSUB", "PSTR2", 3, StrVar(863))); window.Return();

        void Dispatch(byte phase, string routine)
        {
            window.If([.. IntVar(NamePhase), .. Number(phase), (byte)'=', 0, 0], routine + ".end");
            window.Call(routine); window.Mark(routine + ".end"); window.Instruction("IFEND");
        }

        NameFixture[] scripts = [caller, startup, definitions, names, finder, strings, window];
        if (helper != null)
        {
            NameFixture remote = new();
            remote.Routine("fixture.remote");
            helper(remote);
            remote.Return();
            scripts = [.. scripts, remote];
        }
        var paths = scripts.Select((fixture, index) => ($"fixture/{index}.yst", fixture.Labels.Count)).ToArray();
        byte[] indexBytes = ScriptList(paths);
        Put(indexBytes, 4, LegacyNameVersion);
        WriteArchive(folder, [(SchemaMember, NameFixture.Schema()), ("ysbin/yst_list.ybn", indexBytes), ("ysbin/ysl.ybn", NameLabels(scripts)),
            .. scripts.Select((script, index) => ($"ysbin/yst{index:D5}.ybn", script.Encode()))]);
    }

    private static byte[] NameLabels(NameFixture[] scripts)
    {
        var rows = scripts.SelectMany((fixture, script) => fixture.Labels.Select(label =>
            (script, label.Value, Name: Encoding.ASCII.GetBytes(label.Key))))
            .Select(row => (row.script, row.Value, row.Name, Hash: Murmur2(row.Name))).OrderBy(row => row.Hash).ToArray();
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("YSLB"u8); writer.Write(LegacyNameVersion); writer.Write(rows.Length);
        for (int i = 0; i < 256; i++) writer.Write(rows.Count(row => row.Hash >> 24 < i));
        foreach (var row in rows)
        {
            writer.Write((byte)row.Name.Length); writer.Write(row.Name); writer.Write(row.Hash);
            writer.Write(row.Value); writer.Write((ushort)row.script); writer.Write((ushort)0);
        }
        return stream.ToArray();
    }

    private static byte[] IntVar(int index) => [0x48, 3, 0, 0x40, (byte)index, (byte)(index >> 8)];
    private static byte[] StrVar(int index) => [0x48, 3, 0, 0x24, (byte)index, (byte)(index >> 8)];
    private static byte[] NameIndex(int index, byte[] cell, bool stringArray = false) =>
        [0x56, 3, 0, stringArray ? (byte)0x24 : (byte)0x40, (byte)index, (byte)(index >> 8), .. cell, 0x29, 1, 0, 0];
    private static byte[] IntArg(byte field) => NameIndex(IntParameters, Number(field));
    private static byte[] StrArg(byte field) => NameIndex(StrParameters, Number(field), stringArray: true);
    private static byte[] IntResult(byte field) => NameIndex(IntResults, Number(field));
    private static byte[] StrResult(byte field) => NameIndex(StrResults, Number(field), stringArray: true);
    private static byte[] Number(byte value) => [0x42, 1, 0, value];
    private static byte[] Quoted(string text) => PushString(0, text).Value;
    private static byte[] LongZeroValue => [0x4c, 8, 0, 0, 0, 0, 0, 0, 0, 0, 0];
    private static byte[] NegativeOneValue => [.. Number(1), 0x52, 0, 0];

    private sealed class NameFixture
    {
        private static readonly (string Name, (string Name, byte Type)[] Fields)[] Commands =
        [
            ("END", []), ("WORD", []), ("GOSUB", [("#", 1), ("PSTR", 1), ("PSTR2", 1), ("PSTR3", 1),
                ("PINT", 0), ("PINT2", 0), ("PINT3", 0), ("PINT4", 0), ("PINT5", 0)]),
            ("RETURN", [("RINT", 0), ("RINT2", 0), ("RINT5", 0), ("RSTR", 1), ("RSTR3", 1), ("RSTR4", 1)]),
            ("LET", []), ("INT", []), ("STR", []), ("S_INT", []), ("IF", []), ("IFEND", []), ("IFBLEND", []), ("ELSE", []),
            ("LOOP", []), ("LOOPEND", []), ("LOOPBREAK", [("LV", 0)]), ("VARACT", [("SET", 0), ("LET", 0), ("CUT", 0),
                ("COPY", 0), ("POS", 0), ("LENGTH", 0), ("DIMSIZE", 0)]),
            ("VARINFO", [("SET", 0), ("LET", 0), ("LENGTH", 0), ("DIMSIZE", 0)]), ("CG", [("FILE", 1)]), ("G_STR2", []), ("GO", [("#", 2)])
        ];

        private readonly List<Instruction> code = [];
        private readonly Dictionary<string, int> markers = new(StringComparer.Ordinal);
        private readonly List<(int Row, int Slot, string Destination)> jumps = [];
        private readonly List<(int Row, int Slot)> increments = [];
        internal Dictionary<string, int> Labels { get; } = new(StringComparer.Ordinal);
        internal void Routine(string name) => Labels.Add(name, code.Count);
        internal void Mark(string name) => markers.Add(name, code.Count);

        internal void Instruction(string command, params Operand[] operands) =>
            code.Add(new((byte)Array.FindIndex(Commands, entry => entry.Name == command), code.Count + 1, operands));

        internal Operand Field(string command, string name, byte type, byte[] value)
        {
            int index = Array.FindIndex(Commands.Single(entry => entry.Name == command).Fields, entry => entry.Name == name);
            Require(index >= 0, $"测试参数未注册 {command}.{name}");
            return new((ushort)index, type, value);
        }

        internal void Call(string label, params Operand[] arguments) => Instruction("GOSUB", [PushString(0, label), .. arguments]);
        internal void Return(params Operand[] arguments) => Instruction("RETURN", arguments);
        internal void Word(string value) => Instruction("WORD", YurisScenarioTests.Word(value));
        internal void Let(byte[] destination, byte[] value, byte type = 3) => Instruction("LET", new Operand(0, type, destination), new Operand(0, type, value));
        internal void Declare(string command, byte[] destination, byte[] value) => Instruction(command,
            new Operand(0, 1, destination), new Operand(0, command.Contains("STR", StringComparison.Ordinal) ? (byte)3 : (byte)1, value));

        internal void Increment(int variable)
        {
            increments.Add((code.Count, 0));
            Let(IntVar(variable), Number(1), 1);
        }

        internal void Append(int id, byte[] argument, byte type)
        {
            byte[] array = [0x76, 3, 0, type == 3 ? (byte)0x24 : (byte)0x40, (byte)id, (byte)(id >> 8)];
            byte[] size = NameIndex(ScratchSize, Number(0));
            increments.Add((code.Count, 1));
            Instruction("VARACT", Field("VARACT", "SET", type, array), Field("VARACT", "DIMSIZE", 1, Number(1)));
            Instruction("VARINFO", Field("VARINFO", "SET", type, array), Field("VARINFO", "DIMSIZE", 1, Number(1)),
                Field("VARINFO", "LET", 1, size));
            Let(NameIndex(id, [.. size, .. Number(1), (byte)'-', 0, 0], type == 3), argument, type);
        }

        internal void Loop(byte[] count, string end)
        {
            jumps.Add((code.Count, 1, end));
            Instruction("LOOP", new Operand(0, 1, count), new Operand(0, 0, []));
        }

        internal void If(byte[] condition, string target, string? end = null)
        {
            if (end != null) jumps.Add((code.Count, 1, target));
            jumps.Add((code.Count, 2, end ?? target));
            Instruction("IF", new Operand(0, 1, condition), new Operand(0, 0, []), new Operand(0, 0, []));
        }

        internal void Else(byte[] condition, string end)
        {
            jumps.Add((code.Count, 2, end));
            Instruction("ELSE", new Operand(0, 1, condition), new Operand(0, 0, []), new Operand(0, 0, []));
        }

        internal byte[] Encode()
        {
            byte[] data = Script(LegacyNameVersion, 0, code.ToArray());
            int[] arguments = new int[code.Count];
            for (int i = 0, at = 32 + code.Count * 4; i < code.Count; i++)
            {
                arguments[i] = at;
                at += code[i].Operands.Length * 12;
            }
            foreach (var jump in jumps) Put(data, arguments[jump.Row] + jump.Slot * 12 + 4, markers[jump.Destination]);
            foreach (var increment in increments) data[arguments[increment.Row] + increment.Slot * 12 + 3] = 1;
            return data;
        }

        internal static byte[] Schema()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write("YSCM"u8); writer.Write(LegacyNameVersion); writer.Write(Commands.Length); writer.Write(0);
            foreach (var command in Commands)
            {
                writer.Write(Encoding.ASCII.GetBytes(command.Name)); writer.Write((byte)0); writer.Write((byte)command.Fields.Length);
                foreach (var field in command.Fields)
                {
                    writer.Write(Encoding.ASCII.GetBytes(field.Name)); writer.Write((byte)0); writer.Write(field.Type); writer.Write((byte)0);
                }
            }
            writer.Write(new byte[37 + 256]);
            return stream.ToArray();
        }
    }
}

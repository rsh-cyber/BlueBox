using System.IO;
using System.Text;
using BlueBox.Core;

internal static partial class YurisScenarioTests
{
    private const int LegacySoundVersion = 500;
    private const byte LegacySoundLoop = 15, LegacySoundLoopEnd = 16, LegacySoundLoopBreak = 17,
        LegacySoundStaticInt = 18, LegacySoundStaticString = 19, LegacySoundVarAct = 20, LegacySoundVarInfo = 21;

    internal static void RunV500Sound(string root, Action<string, Action> test)
    {
        test("YU-RIS v500 按通道、语音前缀及未匹配回退核验音频", () =>
        {
            var project = Extract(root, "ystb-v500-audio", folder => WriteV500SoundFixture(folder,
            [
                LegacySoundCall(101, 21, "ALPHA_sentence"),
                new(NativeString, 102, Word("一番目の台詞。")),
                LegacySoundCall(103, 30, "other.wav"),
                new(NativeString, 104, Word("二番目の台詞。")),
                LegacySoundCall(105, 1, "opening"),
                LegacySoundCall(106, 20, "ring"),
                LegacySoundCall(107, 21, "ALPHA_missing"),
                new(NativeString, 108, Word("三番目の台詞。")),
                new(End, 109),
            ]));
            Require(ProjectTextService.Run(project).Errors.Count == 0, "旧版合成工程的整理应成功。");
            var lines = project.Lines;
            Require(lines.Count == 3 && lines[0].VoiceCall is { ByteOffset: 32, Line: 101, Channel: 21, RawId: "ALPHA_sentence",
                    Reference: "spoken/speaker/ALPHA_sentence.ogg" } && lines[0].VoicePaths.Count == 1 &&
                lines[1].VoiceCall is { ByteOffset: 40, Line: 103, Channel: 30, RawId: "other.wav", Reference: "spoken/default/other.wav" } &&
                lines[1].VoicePaths.Count == 1,
                "语音按匹配目录和默认目录选取，显式后缀保留，省略后缀时优先 OGG。");
            Require(lines[2].VoiceCall?.Reference == "spoken/speaker/ALPHA_missing" && lines[2].VoicePaths.Count == 0 &&
                lines[2].VoiceStatus == "missing-reference", "前缀匹配的文件缺失时应保留待核。");
            var uses = project.Document.ScriptResourceUses ?? [];
            Require(uses.Any(use => use is { Reference: "tracks/theme.wav", Category: "音乐" }) &&
                uses.Any(use => use is { Reference: "effects/bell.wav", Category: "音效" }), "登记别名应提供按通道分类的音频证据。");
            var opened = ProjectRepository.Open(project.Root);
            var source = Member(opened, "spoken/speaker/ALPHA_sentence.ogg");
            Require(new StaticScenarioEvidence(opened, default).VerifyVoice(opened.Lines[0], source), "重开后仍能校验语音及登记脚本指纹。");
        });

        test("YU-RIS v500 截断动态、重复或无法确认流程的语音调用", () =>
        {
            var project = Extract(root, "ystb-v500-audio-barriers", folder => WriteV500SoundFixture(folder,
            [
                LegacySoundCall(1, 0, "ALPHA_sentence"), new(NativeString, 2, Word("無効な通路。")),
                LegacySoundCall(3, 22, "../escape"), new(NativeString, 4, Word("無効な名前。")),
                LegacySoundCall(5, 22, "ALPHA_sentence", new Operand(9, 1, SoundNumber(1))), new(NativeString, 6, Word("不明な引数。")),
                new(SoundGoSub, 7, PushString(0, "es.SND"), new Operand(1, 1, SoundNumber(22)), new Operand(34, 3, SoundScalar(1999, '$'))),
                new(NativeString, 8, Word("動的な名前。")),
                LegacySoundCall(9, 22, "ALPHA_sentence"), LegacySoundCall(10, 22, "ALPHA_sentence"), new(NativeString, 11, Word("繰り返し。")),
                LegacySoundCall(12, 22, "ALPHA_sentence"), new(SoundGoSub, 13, PushString(0, "es.Unknown")), new(NativeString, 14, Word("不明な呼出。")),
                LegacySoundCall(15, 31, "ALPHA_sentence"), new(NativeString, 16, Word("範囲外。")),
                new(End, 17),
            ]));
            ProjectTextService.Run(project);
            Require(project.Lines.Count == 7 && project.Lines.All(line => line.VoiceCall is null && line.VoicePaths.Count == 0),
                "动态、不合法或有控制流歧义的调用不得成为逐句证据。");
        });

        test("YU-RIS v500 拒绝目录重写、别名冲突和不再回退的语音辅助程序", () =>
        {
            var overwritten = Extract(root, "ystb-v500-audio-overwrite", folder => WriteV500SoundFixture(folder,
            [
                SoundAssign(SoundLet, 1, SoundFolder(1810, 13), PushString(0, "substitute/").Value),
                LegacySoundCall(2, 22, "ALPHA_sentence"), new(NativeString, 3, Word("変更後。")), new(End, 4),
            ]));
            ProjectTextService.Run(overwritten);
            Require(overwritten.Lines.Single().VoiceCall is null, "调用脚本改写已证目录表时应拒绝绑定。");

            var resetFolder = Extract(root, "ystb-v500-audio-reregister", folder => WriteV500SoundFixture(folder,
            [
                new(SoundGoSub, 1, PushString(0, "ES.VO.OTHER.PATH.FOLDER.SET"), PushString(33, "substitute/")),
                LegacySoundCall(2, 22, "other.wav"), new(NativeString, 3, Word("別のフォルダ。")), new(End, 4),
            ]));
            ProjectTextService.Run(resetFolder);
            Require(resetFolder.Lines.Single().VoiceCall is null, "大小写不同的注册调用同样可以改写回退目录。");

            var conflicted = Extract(root, "ystb-v500-audio-conflict", folder => WriteV500SoundFixture(folder,
            [
                LegacySoundCall(1, 1, "opening"), LegacySoundCall(2, 11, "ring"), new(End, 3),
            ], conflictingMusic: true));
            ProjectTextService.Run(conflicted);
            Require((conflicted.Document.ScriptResourceUses ?? []).Any(use => use.Category == "音效") &&
                (conflicted.Document.ScriptResourceUses ?? []).All(use => use.Category != "音乐"), "冲突的音乐登记不能产生音乐证据。");

            var changedHelper = Extract(root, "ystb-v500-audio-fallback", folder => WriteV500SoundFixture(folder,
            [LegacySoundCall(1, 22, "other.wav"), new(NativeString, 2, Word("別の処理。")), new(End, 3)], brokenFallback: true));
            ProjectTextService.Run(changedHelper);
            Require(changedHelper.Lines.Single().VoiceCall is null, "辅助程序没有已证回退条件时应拒绝绑定。");
        });

        test("YU-RIS v500 跟踪经核验的跨脚本声音目录重写", () =>
        {
            var project = Extract(root, "ystb-v500-audio-indirect-directory", folder => WriteV500SoundFixture(folder,
            [
                new(SoundGoSub, 1, PushString(0, "fixture.Route")),
                LegacySoundCall(2, 22, "other.wav"), new(NativeString, 3, Word("更新された音声。")), new(End, 4),
            ], indirectOverride: true));
            ProjectTextService.Run(project);
            Require(project.Lines.Single().VoiceCall is null, "间接调用已核验的目录改写程序时应拒绝旧目录证据。");
        });

        test("YU-RIS v500 启动登记后的目录改写使原路由待核", () =>
        {
            var project = Extract(root, "ystb-v500-audio-startup-overwrite", folder => WriteV500SoundFixture(folder,
            [LegacySoundCall(1, 22, "other.wav"), new(NativeString, 2, Word("起動後の音声。")), new(End, 3)], startupOverride: true));
            ProjectTextService.Run(project);
            Require(project.Lines.Single().VoiceCall is null, "启动登记后的显式改写应阻止旧目录的绑定。");
        });

        test("YU-RIS v500 拒绝在播放前经变量操作改写 FILE", () =>
        {
            var project = Extract(root, "ystb-v500-audio-file-cut", folder => WriteV500SoundFixture(folder,
            [LegacySoundCall(1, 22, "other.wav"), new(NativeString, 2, Word("変更されたファイル。")), new(End, 3)], cutFile: true));
            ProjectTextService.Run(project);
            Require(project.Lines.Single().VoiceCall is null, "VARACT 对已证明 FILE 变量的改写应使路由待核。");
        });
    }

    private static Instruction LegacySoundCall(int line, byte channel, string id, params Operand[] extra) => new(SoundGoSub, line,
        [PushString(0, "es.SND"), new Operand(1, 1, SoundNumber(channel)), PushString(34, id), .. extra]);

    private static void WriteV500SoundFixture(string folder, Instruction[] calls, bool conflictingMusic = false, bool brokenFallback = false,
        bool indirectOverride = false, bool startupOverride = false, bool cutFile = false)
    {
        const ushort input = 1800, working = 1801, raw = 1802, group = 1803, channelName = 1804, channelNames = 1805,
            file = 1806, voice = 1807, folders = 1810, musicCount = 1811, musicKey = 1812, musicPath = 1813,
            effectCount = 1814, effectKey = 1815, effectPath = 1816, voiceCount = 1817, characters = 1818, prefixes = 1819,
            lengths = 1820, voiceDirs = 1821, currentDir = 1822, prefixArgs = 1823, fallbackDir = 1824, fallbackId = 1825,
            musicFlag = 1830, effectFlag = 1831, character = 1832, match = 1833, prefix = 1834, middle = 1835,
            candidate = 1836, count = 1837, size = 1838, copy = 1839, dimensions = 1840;
        var code = new List<Instruction>();
        var labels = new List<(string Name, int Script, int Index)>();
        var controls = new List<(int Index, int End)>();
        var assignmentFlags = new List<(int Index, int Slot)>();

        void Add(byte op, params Operand[] operands) => code.Add(new(op, code.Count + 1, operands));
        byte[] N(byte value) => SoundNumber(value);
        byte[] H(ushort value, char type = '@') => SoundScalar(value, type);
        byte[] V(ushort value, byte[] index, char type = '@') => SoundIndex(value, index, type);
        byte[] P(byte number, char type = '@') => V(type == '$' ? (ushort)36 : (ushort)34, N(number), type);
        byte[] L(string value) => PushString(0, value).Value;
        byte[] Op(char value) => [(byte)value, 0, 0];
        Operand O(byte[] value, byte type = 1, ushort id = 0) => new(id, type, value);
        void Set(byte instruction, byte[] left, byte[] right, byte type = 1) => Add(instruction, O(left, type), O(right, type));
        void Label(string name, int script = 1) => labels.Add((name, script, code.Count));
        void Call(string name, params Operand[] args) => Add(SoundGoSub, [PushString(0, name), .. args]);
        int Begin(byte op, byte[] condition)
        {
            int index = code.Count;
            if (op == SoundIf) Add(op, O(condition), O([], 0), O([], 0));
            else Add(op, O(condition), O([], 0));
            return index;
        }
        void Close(int start)
        {
            controls.Add((start, code.Count));
            Add(code[start].Opcode == SoundIf ? SoundIfEnd : LegacySoundLoopEnd);
        }
        byte[] Range(byte lower, byte upper) => [.. H(input), .. N(lower), .. Op('>'), .. H(input), .. N(upper), .. Op('S'), .. Op('&')];
        byte[] At(ushort table, char type = '$') => V(table, H(32), type);
        byte[] Dimension(ushort table, char type) => [(byte)'v', 3, 0, (byte)type, (byte)table, (byte)(table >> 8)];
        void Append(ushort table, char type, byte[] value)
        {
            byte operandType = type == '$' ? (byte)3 : (byte)1;
            assignmentFlags.Add((code.Count, 1));
            Add(LegacySoundVarAct, O(Dimension(table, type), operandType), O(N(1), id: 1));
            Add(LegacySoundVarInfo, O(Dimension(table, type), operandType), O(N(1), id: 1), O(V(dimensions, N(0)), id: 2));
            Set(SoundLet, V(table, [.. V(dimensions, N(0)), .. N(1), .. Op('-')], type), value, operandType);
        }
        void AliasLookup(ushort flag, ushort countId, ushort keys, ushort paths)
        {
            int branch = Begin(SoundIf, H(flag));
            int loop = Begin(LegacySoundLoop, H(countId));
            int found = Begin(SoundIf, [.. H(working, '$'), .. At(keys), .. Op('=')]);
            Set(SoundLet, H(raw, '$'), At(paths), 3);
            Add(LegacySoundLoopBreak);
            Close(found);
            Close(loop);
            Close(branch);
        }
        void Increment(ushort value)
        {
            assignmentFlags.Add((code.Count, 0));
            Set(SoundLet, H(value), N(1));
        }
        byte[] Finish()
        {
            byte[] result = Script(LegacySoundVersion, 0, code.ToArray());
            int previous = 32 + code.Count * 4;
            var starts = new List<int>();
            foreach (var row in code)
            {
                starts.Add(previous);
                previous += row.Operands.Length * 12;
            }
            foreach (var (index, finish) in controls)
                Put(result, starts[index] + (code[index].Operands.Length - 1) * 12 + 4, finish);
            foreach (var (index, slot) in assignmentFlags)
                result[starts[index] + slot * 12 + 3] = 1;
            code.Clear();
            controls.Clear();
            assignmentFlags.Clear();
            return result;
        }

        foreach (var value in new[] { musicCount, effectCount, voiceCount, fallbackId }) Set(LegacySoundStaticInt, H(value), N(0));
        foreach (var value in new[] { musicKey, musicPath, effectKey, effectPath, prefixes, voiceDirs })
            Set(LegacySoundStaticString, V(value, N(1), '$'), L(""), 3);
        foreach (var value in new[] { characters, lengths }) Set(LegacySoundStaticInt, V(value, N(1)), N(0));
        Set(LegacySoundStaticString, V(prefixArgs, N(4), '$'), L(""), 3);
        foreach (var value in new[] { currentDir, fallbackDir }) Set(LegacySoundStaticString, H(value, '$'), L(""), 3);

        Label("es.SND");
        Set(SoundInt, H(input), P(1));
        Set(SoundStr, H(working, '$'), P(2, '$'), 3);
        Set(SoundStr, H(raw, '$'), H(working, '$'), 3);
        Set(SoundInt, H(musicFlag), Range(0, 10));
        Set(SoundInt, H(effectFlag), Range(10, 20));
        Set(SoundInt, H(group), [.. H(input), .. N(1), .. Op('-'), .. N(10), .. Op('/')]);
        Set(SoundStr, H(channelName, '$'), V(channelNames, H(group), '$'), 3);
        Set(SoundStr, H(voice, '$'), SoundFolder(folders, 13), 3);
        Call("es.VoiceFileCheck", O(H(working, '$'), 3, 34));
        Set(SoundLet, H(voice, '$'), [.. H(voice, '$'), .. V(40, N(1), '$'), .. Op('+'), .. H(working, '$'), .. Op('+')], 3);
        AliasLookup(musicFlag, musicCount, musicKey, musicPath);
        AliasLookup(effectFlag, effectCount, effectKey, effectPath);
        Set(SoundStr, H(file, '$'), L(""), 3);
        int music = Begin(SoundIf, Range(0, 10));
        Set(SoundLet, H(file, '$'), [.. SoundFolder(folders, 11), .. H(raw, '$'), .. Op('+')], 3);
        Close(music);
        int effect = Begin(SoundIf, Range(10, 20));
        Set(SoundLet, H(file, '$'), [.. SoundFolder(folders, 12), .. H(raw, '$'), .. Op('+')], 3);
        Close(effect);
        int voiceBand = Begin(SoundIf, Range(20, 30));
        Set(SoundLet, H(file, '$'), H(voice, '$'), 3);
        Close(voiceBand);
        if (cutFile) Add(LegacySoundVarAct, O(H(file, '$'), 3), O(N(1), id: 6));
        Add(LoadSound, O(H(file, '$'), 3), O(H(channelName, '$'), 3, 1));
        Add(LoadSound, O(H(channelName, '$'), 3, 1), O(N(1), 1, 2));
        Add(SoundReturn);

        Label("es.VoiceFileCheck");
        Set(SoundInt, H(character), [.. N(1), .. Op('R')]);
        Set(SoundInt, H(match), N(0));
        Set(SoundStr, H(prefix, '$'), L(""), 3);
        Set(SoundStr, H(middle, '$'), L(""), 3);
        Set(SoundInt, H(candidate), N(0));
        int voiceLoop = Begin(LegacySoundLoop, H(voiceCount));
        Set(SoundLet, H(candidate), At(characters, '@'));
        Call("es._strleft", O(P(2, '$'), 3, 33), O(At(lengths, '@'), 1, 2));
        Set(SoundLet, H(prefix, '$'), V(40, N(1), '$'), 3);
        int prefixMatch = Begin(SoundIf, [.. H(prefix, '$'), .. At(prefixes), .. Op('=')]);
        Set(SoundLet, H(match), H(candidate));
        Close(prefixMatch);
        int resolved = Begin(SoundIf, H(match));
        Set(SoundLet, H(character), H(match));
        Set(SoundLet, H(middle, '$'), At(voiceDirs), 3);
        Add(LegacySoundLoopBreak);
        Close(resolved);
        Close(voiceLoop);
        int fallback = Begin(SoundIf, [.. H(character), .. N(1), .. Op('R'), .. Op(brokenFallback ? '!' : '=')]);
        Set(SoundLet, H(character), H(fallbackId));
        Set(SoundLet, H(middle, '$'), H(fallbackDir, '$'), 3);
        Close(fallback);
        Add(SoundReturn, O(H(middle, '$'), 3), O(H(character), id: 2));

        Label("es.SOUND.INIT");
        Set(SoundLet, V(channelNames, N(0), '$'), L("BGM/"), 3);
        Set(SoundLet, V(channelNames, N(1), '$'), L("SE/"), 3);
        Set(SoundLet, V(channelNames, N(2), '$'), L("VO/"), 3);
        Add(SoundReturn);
        foreach (var (label, counter, keyTable, pathTable) in new[]
        {
            ("es.BGMDEF", musicCount, musicKey, musicPath), ("es.SEDEF", effectCount, effectKey, effectPath),
        })
        {
            Label(label);
            Increment(counter);
            Append(keyTable, '$', P(1, '$'));
            Append(pathTable, '$', P(2, '$'));
            Add(SoundReturn, O(H(counter), id: 1));
        }

        Label("es.VO.PATHDEF");
        int registrations = Begin(LegacySoundLoop, N(4));
        byte[] currentPrefix = V(prefixArgs, [.. H(32), .. N(1), .. Op('-')], '$');
        int hasPrefix = Begin(SoundIf, [.. currentPrefix, .. L(""), .. Op('!')]);
        Increment(voiceCount);
        Append(characters, '@', P(1));
        Append(voiceDirs, '$', H(currentDir, '$'));
        Append(prefixes, '$', currentPrefix);
        Call("es._strlen", O(currentPrefix, 3, 33));
        Append(lengths, '@', V(38, N(1)));
        Close(hasPrefix);
        Close(registrations);
        Set(SoundLet, H(currentDir, '$'), L(""), 3);
        for (byte index = 0; index < 4; index++) Set(SoundLet, V(prefixArgs, N(index), '$'), L(""), 3);
        Add(SoundReturn);
        Label("es.VO.PATH.STR.SET");
        for (byte index = 0; index < 4; index++) Set(SoundLet, V(prefixArgs, N(index), '$'), P((byte)(index + 1), '$'), 3);
        Add(SoundReturn);
        foreach (var (label, target, type) in new[]
        {
            ("es.VO.PATH.FOLDER.SET", currentDir, '$'), ("es.VO.OTHER.PATH.FOLDER.SET", fallbackDir, '$'), ("es.VO.OTHER.PATHDEF.SET", fallbackId, '@'),
        })
        {
            Label(label);
            Set(SoundLet, H(target, type), P(1, type), type == '$' ? (byte)3 : (byte)1);
            Add(SoundReturn);
        }

        Label("es._strleft");
        Set(SoundStr, H(copy, '$'), L(""), 3);
        Set(SoundInt, H(count), P(2));
        int positiveCount = Begin(SoundIf, [.. H(count), .. N(0), .. Op('>')]);
        Set(SoundInt, H(size), N(0));
        Add(LegacySoundVarInfo, O(N(1), id: 3), O(P(1, '$'), 3), O(H(size), id: 2));
        int positiveSize = Begin(SoundIf, [.. H(size), .. N(0), .. Op('>')]);
        int clamp = Begin(SoundIf, [.. H(count), .. H(size), .. Op('>')]);
        Set(SoundLet, H(count), H(size));
        Close(clamp);
        Add(LegacySoundVarAct, O(N(1), id: 2), O(P(1, '$'), 3), O(H(copy, '$'), 3, 3), O(N(1), id: 4), O(H(count), id: 5));
        Close(positiveSize);
        Close(positiveCount);
        Add(SoundReturn, O(H(copy, '$'), 3));

        Label("es._strlen");
        Set(SoundInt, H(size), N(0));
        Add(LegacySoundVarInfo, O(N(1), id: 3), O(P(1, '$'), 3), O(H(size), id: 2));
        Add(SoundReturn, O(H(size), id: 1));
        Add(End);
        byte[] wrapper = Finish();

        Label("ES.FIRST.LOOP", 2);
        foreach (string routine in new[] { "ES.FOLDER.DEFINE", "ES.BGM.DEFINE", "ES.SE.DEFINE", "ES.VOICE.DEFINE", "es.SOUND.INIT" }) Call(routine);
        Call("fixture.GraphicsFolder");
        if (startupOverride) Call("es.VO.OTHER.PATH.FOLDER.SET", PushString(33, "substitute/"));
        Add(SoundReturn);
        Add(End);
        byte[] startup = Finish();

        Label("ES.FOLDER.DEFINE", 3);
        Set(SoundLet, SoundFolder(folders, 11), L("tracks/"), 3);
        Set(SoundLet, SoundFolder(folders, 12), L("effects/"), 3);
        Set(SoundLet, SoundFolder(folders, 13), L("spoken/"), 3);
        Add(SoundReturn);
        Label("ES.BGM.DEFINE", 3);
        Call("es.BGMDEF", PushString(33, "opening"), PushString(34, "theme"));
        if (conflictingMusic) Call("es.BGMDEF", PushString(33, "opening"), PushString(34, "second"));
        Add(SoundReturn);
        Label("ES.SE.DEFINE", 3);
        Call("es.SEDEF", PushString(33, "ring"), PushString(34, "bell.wav"));
        Add(SoundReturn);
        Label("ES.VOICE.DEFINE", 3);
        Call("es.VO.PATH.STR.SET", PushString(33, "ALPHA"), PushString(34, ""), PushString(35, ""), PushString(36, ""));
        Call("es.VO.PATH.FOLDER.SET", PushString(33, "speaker/"));
        Call("es.VO.PATHDEF", O(N(1), id: 1));
        Call("es.VO.PATH.STR.SET", PushString(33, "ALPHA_"), PushString(34, ""), PushString(35, ""), PushString(36, ""));
        Call("es.VO.PATH.FOLDER.SET", PushString(33, "shadowed/"));
        Call("es.VO.PATHDEF", O(N(2), id: 1));
        Call("es.VO.OTHER.PATH.FOLDER.SET", PushString(33, "default/"));
        Call("es.VO.OTHER.PATHDEF.SET", O(N(1), id: 1));
        Add(SoundReturn);
        Label("fixture.GraphicsFolder", 3);
        Set(SoundLet, V(folders, [.. N(82), .. Op(','), .. H(candidate)], '$'), L("images/"), 3);
        Add(SoundReturn);
        Add(End);
        byte[] definitions = Finish();

        var scripts = new List<(string Path, int Labels)>
        {
            ("scene.yst", 0), ("sound.yst", labels.Count(row => row.Script == 1)), ("start.yst", 1), ("definitions.yst", 5),
        };
        var entries = new List<(string Name, byte[] Data)>
        {
            (SchemaMember, LegacySoundSchema()), (MainMember, Script(LegacySoundVersion, Key, calls)),
            (SoundSupportMember, wrapper), ("ysbin/yst00002.ybn", startup), ("ysbin/yst00003.ybn", definitions),
        };
        if (indirectOverride)
        {
            Label("fixture.Route", 4);
            Call("fixture.SetFolder");
            Add(SoundReturn);
            Label("fixture.SetFolder", 4);
            Call("es.VO.OTHER.PATH.FOLDER.SET", PushString(33, "substitute/"));
            Add(SoundReturn);
            Add(End);
            entries.Add(("ysbin/yst00004.ybn", Finish()));
            scripts.Add(("route.yst", 2));
        }
        byte[] list = ScriptList(scripts.ToArray());
        Put(list, 4, LegacySoundVersion);
        WriteArchive(folder, [.. entries,
            ("ysbin/yst_list.ybn", list), ("ysbin/ysl.ybn", LegacySoundLabels(labels)), ("tracks/theme.wav", Wave),
            ("effects/bell.wav", Wave), ("spoken/speaker/ALPHA_sentence.wav", Wave),
            ("spoken/speaker/ALPHA_sentence.ogg", ValkyriaEvidenceTests.CopyVorbisTone()), ("spoken/default/other.wav", Wave),
            ("spoken/default/ALPHA_missing.ogg", ValkyriaEvidenceTests.CopyVorbisTone()),
            ("spoken/shadowed/ALPHA_sentence.ogg", ValkyriaEvidenceTests.CopyVorbisTone())]);
    }

    private static byte[] LegacySoundSchema()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("YSCM"u8);
        writer.Write(LegacySoundVersion);
        writer.Write(22);
        writer.Write(0);
        Add("END"); Add("WORD"); Add("CG", ("FILE", 3), ("ID", 3)); Add("SOUND", ("FILE", 1), ("ID", 1), ("PLAY", 0)); Add("_"); Add("DUMMY");
        var fields = new List<(string, byte)> { ("#", 1) };
        fields.AddRange(Enumerable.Range(1, 16).Select(index => (index == 1 ? "PINT" : $"PINT{index}", (byte)0)));
        fields.AddRange(Enumerable.Range(1, 16).Select(index => (index == 1 ? "PFLT" : $"PFLT{index}", (byte)2)));
        fields.AddRange(Enumerable.Range(1, 16).Select(index => (index == 1 ? "PSTR" : $"PSTR{index}", (byte)1)));
        Add("GOSUB", fields.ToArray()); Add("INT"); Add("STR"); Add("LET"); Add("IF"); Add("IFEND");
        Add("RETURN", ("RSTR", 1), ("RINT", 0), ("RINT2", 0)); Add("WAIT", ("FRAME", 0)); Add("RETURNCODE");
        Add("LOOP"); Add("LOOPEND"); Add("LOOPBREAK"); Add("S_INT"); Add("S_STR");
        Add("VARACT", ("SET", 0), ("DIMSIZE", 0), ("COPY", 0), ("LET", 0), ("POS", 0), ("LENGTH", 0), ("CUT", 0));
        Add("VARINFO", ("SET", 0), ("DIMSIZE", 0), ("LET", 0), ("LENGTH", 0));
        writer.Write(new byte[0x90 + 256]);
        return stream.ToArray();

        void Add(string name, params (string Name, byte Type)[] parameters)
        {
            writer.Write(Encoding.ASCII.GetBytes(name)); writer.Write((byte)0); writer.Write((byte)parameters.Length);
            foreach (var (parameter, type) in parameters)
            {
                writer.Write(Encoding.ASCII.GetBytes(parameter)); writer.Write((byte)0); writer.Write(type); writer.Write((byte)0);
            }
        }
    }

    private static byte[] LegacySoundLabels(List<(string Name, int Script, int Index)> labels)
    {
        var rows = labels.Select(row => (row.Script, row.Index, Name: Encoding.ASCII.GetBytes(row.Name), Hash: Murmur2(Encoding.ASCII.GetBytes(row.Name))))
            .OrderBy(row => row.Hash).ToArray();
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("YSLB"u8); writer.Write(LegacySoundVersion); writer.Write(rows.Length);
        for (int index = 0; index < 256; index++) writer.Write(rows.Count(row => row.Hash >> 24 < index));
        foreach (var row in rows)
        {
            writer.Write((byte)row.Name.Length); writer.Write(row.Name); writer.Write(row.Hash); writer.Write(row.Index);
            writer.Write((ushort)row.Script); writer.Write((ushort)0);
        }
        return stream.ToArray();
    }
}

using System.IO;
using System.Text;
using BlueBox.Core;

internal static partial class YurisScenarioTests
{
    private const byte SoundGoSub = 6, SoundInt = 7, SoundStr = 8, SoundLet = 9,
        SoundIf = 10, SoundIfEnd = 11, SoundReturn = 12, SoundWait = 13, SoundReturnCode = 14;
    private const string SoundSupportMember = "ysbin/yst00001.ybn";

    internal static void RunSoundContracts(string root, Action<string, Action> test)
    {
        test("YU-RIS es.SND 核验本项目标号、通道与目录表并保存辅助脚本证据", () =>
        {
            var project = Extract(root, "ystb-sound-contract", folder => WriteSoundFixture(folder));
            ProjectTextService.Run(project);
            var line = project.Lines.Single();
            var voice = Member(project, "spoken/alpha.wav");
            var uses = project.Document.ScriptResourceUses ?? [];
            Require(line.VoiceCall is { ByteOffset: 32, Reference: "spoken/alpha.wav" } &&
                uses.Any(use => use.Reference == "music/intro.wav" && use.Category == "音乐") &&
                uses.Any(use => use.Reference == "effects/bell.wav" && use.Category == "音效") &&
                uses.All(use => use.Reference != "accelerated/alpha.wav"), "音频路径必须由当前字节码证明。");

            var reopened = ProjectRepository.Open(project.Root);
            var evidence = new StaticScenarioEvidence(reopened, default);
            var reopenedLine = reopened.Lines.Single();
            var reopenedVoice = Member(reopened, "spoken/alpha.wav");
            Require(evidence.VerifyVoice(reopenedLine, reopenedVoice) && voice.Id == reopenedVoice.Id,
                "重开后应能重新验证同一条正常语音。");
            string supportPath = Member(reopened, SoundSupportMember).RawPath;
            byte[] bytes = File.ReadAllBytes(supportPath);
            bytes[^1] ^= 1;
            File.WriteAllBytes(supportPath, bytes);
            Require(!new StaticScenarioEvidence(reopened, default).VerifyVoice(reopenedLine, reopenedVoice),
                "修改 es.SND 支持脚本必须使原证据失效。");
        });

        test("YU-RIS es.SND 拒绝可跳过或覆写路径的路由", () =>
        {
            var project = Extract(root, "ystb-sound-bad-jump", folder => WriteSoundFixture(folder, badBranch: true));
            ProjectTextService.Run(project);
            Require(project.Lines.Single().VoiceCall is null &&
                (project.Document.ScriptResourceUses ?? []).All(use => use.Reference != "spoken/alpha.wav"),
                "路由分支未保持直线控制流，在缺少证据时必须停在待核状态。");
        });
    }

    private static void WriteSoundFixture(string folder, bool badBranch = false, Instruction[]? calls = null)
    {
        const ushort channel = 1500, voiceId = 1501, raw = 1502, file = 1503, voicePath = 1504, group = 1505,
            channelName = 1506, names = 1507, folders = 1508;
        Instruction[] wrapper =
        [
            SoundAssign(SoundInt, 1, SoundScalar(channel), SoundIndex(53, SoundNumber(1)), type: 1),
            SoundAssign(SoundStr, 2, SoundScalar(voiceId, '$'), SoundIndex(55, SoundNumber(2), '$')),
            SoundAssign(SoundStr, 3, SoundScalar(raw, '$'), SoundScalar(voiceId, '$')),
            SoundAssign(SoundInt, 4, SoundScalar(group), [.. SoundScalar(channel), .. SoundNumber(1), (byte)'-', 0, 0, .. SoundNumber(10), (byte)'/', 0, 0], type: 1),
            SoundAssign(SoundStr, 5, SoundScalar(channelName, '$'), SoundIndex(names, SoundScalar(group), '$')),
            SoundAssign(SoundStr, 6, SoundScalar(voicePath, '$'), SoundFolder(folders, 13)),
            new(SoundGoSub, 7, PushString(0, "es.VoiceFileCheck"), new Operand(34, 3, SoundScalar(voiceId, '$'))),
            SoundAssign(SoundLet, 8, SoundScalar(voicePath, '$'),
                [.. SoundScalar(voicePath, '$'), .. SoundIndex(62, SoundNumber(1), '$'), (byte)'+', 0, 0, .. SoundScalar(voiceId, '$'), (byte)'+', 0, 0]),
            SoundAssign(SoundStr, 9, SoundScalar(file, '$'), PushString(0, "").Value),
            SoundRange(10, channel, 0, 10, badBranch ? (byte)14 : (byte)11),
            SoundAssign(SoundLet, 11, SoundScalar(file, '$'), [.. SoundFolder(folders, 11), .. SoundScalar(raw, '$'), (byte)'+', 0, 0]),
            new(SoundIfEnd, 12),
            SoundRange(13, channel, 10, 20, 14),
            SoundAssign(SoundLet, 14, SoundScalar(file, '$'), [.. SoundFolder(folders, 12), .. SoundScalar(raw, '$'), (byte)'+', 0, 0]),
            new(SoundIfEnd, 15),
            SoundRange(16, channel, 20, 30, 17),
            SoundAssign(SoundLet, 17, SoundScalar(file, '$'), SoundScalar(voicePath, '$')),
            new(SoundIfEnd, 18),
            new(LoadSound, 19, new Operand(0, 3, SoundScalar(file, '$')), new Operand(1, 3, SoundScalar(channelName, '$')), new Operand(2, 1, SoundNumber(1))),
            new(SoundReturn, 20),
            new(SoundReturn, 21, PushString(0, "")),
            SoundAssign(SoundLet, 22, SoundIndex(names, SoundNumber(0), '$'), PushString(0, "BGM/").Value),
            SoundAssign(SoundLet, 23, SoundIndex(names, SoundNumber(1), '$'), PushString(0, "SE/").Value),
            SoundAssign(SoundLet, 24, SoundIndex(names, SoundNumber(2), '$'), PushString(0, "VO/").Value),
            new(SoundReturn, 25),
            new(End, 26),
        ];
        byte[] body = Script(Version, 0, wrapper);
        int arguments = 32 + 4 * wrapper.Length;
        int preceding = 0;
        // Branch destinations occupy the descriptor size word, independently of the value table.
        foreach (var instruction in wrapper)
        {
            if (instruction.Opcode == SoundIf)
            {
                Put(body, arguments + (preceding + 1) * 12 + 4, 0);
                Put(body, arguments + (preceding + 2) * 12 + 4, instruction.Operands[2].Value[0]);
            }
            preceding += instruction.Operands.Length;
        }
        calls ??= [SoundCallFixture(1, 22, "alpha"), new(NativeString, 2, Word("声の台詞。")),
            SoundCallFixture(3, 1, "intro"), SoundCallFixture(4, 11, "bell"), new(End, 5)];
        WriteArchive(folder,
            (SchemaMember, SoundSchema()), (MainMember, Script(Version, Key, calls)), (SoundSupportMember, body),
            ("ysbin/yst00002.ybn", Script(Version, 0,
                SoundAssign(SoundLet, 1, SoundFolder(folders, 11), PushString(0, "music/").Value),
                SoundAssign(SoundLet, 2, SoundFolder(folders, 12), PushString(0, "effects/").Value),
                SoundAssign(SoundLet, 3, SoundFolder(folders, 13), PushString(0, "spoken/").Value),
                new(SoundReturn, 4), new(End, 5))),
            ("ysbin/yst00003.ybn", Script(Version, 0,
                new(SoundGoSub, 1, PushString(0, "ES.FOLDER.DEFINE")), new(SoundGoSub, 2, PushString(0, "es.SOUND.INIT")),
                new(SoundReturn, 3), new(End, 4))),
            ("ysbin/yst00004.ybn", Script(Version, 0,
                SoundAssign(SoundLet, 1, SoundIndex(2200, SoundNumber(1)), SoundNumber(42), type: 1), new(SoundReturn, 2),
                new(SoundGoSub, 3, PushString(0, "es._mes")), new(SoundReturn, 4), new(End, 5))),
            ("ysbin/ysl.ybn", SoundLabelList()), ("ysbin/yst_list.ybn", ScriptList(("caller.yst", 0), ("wrapper.yst", 3),
                ("folders.yst", 1), ("startup.yst", 1), ("sprite.yst", 2))),
            ("spoken/alpha.wav", Wave), ("accelerated/alpha.wav", Wave), ("music/intro.wav", Wave), ("effects/bell.wav", Wave));
    }

    private static Instruction SoundCallFixture(int line, byte channel, string id) => new(SoundGoSub, line,
        PushString(0, "es.SND"), new Operand(1, 1, SoundNumber(channel)), PushString(34, id));

    private static Instruction SoundAssign(byte opcode, int line, byte[] left, byte[] right, byte type = 3) =>
        new(opcode, line, new Operand(0, type, left), new Operand(0, type, right));

    private static Instruction SoundRange(int line, ushort channel, byte lower, byte upper, byte jump) => new(SoundIf, line,
        new Operand(0, 1, [.. SoundScalar(channel), .. SoundNumber(lower), (byte)'>', 0, 0,
            .. SoundScalar(channel), .. SoundNumber(upper), (byte)'S', 0, 0, (byte)'&', 0, 0]),
        new Operand(0, 0, []), new Operand(0, 0, [jump]));

    private static byte[] SoundScalar(ushort id, char type = '@') => [(byte)'H', 3, 0, (byte)type, (byte)id, (byte)(id >> 8)];
    private static byte[] SoundNumber(byte value) => [(byte)'B', 1, 0, value];
    private static byte[] SoundIndex(ushort id, byte[] indexes, char type) => [(byte)'V', 3, 0, (byte)type, (byte)id, (byte)(id >> 8), .. indexes, (byte)')', 1, 0, 0];
    private static byte[] SoundIndex(ushort id, byte[] indexes) => SoundIndex(id, indexes, '@');
    private static byte[] SoundFolder(ushort id, byte column) => SoundIndex(id, [.. SoundNumber(38), (byte)',', 0, 0, .. SoundNumber(column)], '$');

    private static byte[] SoundSchema()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("YSCM"u8);
        writer.Write(Version);
        writer.Write(15);
        writer.Write(0);
        Add("END"); Add("WORD"); Add("CG", ("FILE", 3), ("ID", 3)); Add("SOUND", ("FILE", 1), ("ID", 1), ("PLAY", 0)); Add("_"); Add("DUMMY");
        var fields = new List<(string, byte)> { ("#", 1) };
        fields.AddRange(Enumerable.Range(1, 16).Select(index => (index == 1 ? "PINT" : $"PINT{index}", (byte)0)));
        fields.AddRange(Enumerable.Range(1, 16).Select(index => (index == 1 ? "PFLT" : $"PFLT{index}", (byte)2)));
        fields.AddRange(Enumerable.Range(1, 16).Select(index => (index == 1 ? "PSTR" : $"PSTR{index}", (byte)1)));
        Add("GOSUB", fields.ToArray()); Add("INT"); Add("STR"); Add("LET"); Add("IF"); Add("IFEND"); Add("RETURN", ("RSTR", 1));
        Add("WAIT", ("FRAME", 0)); Add("RETURNCODE");
        writer.Write(new byte[37 + 256]);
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

    private static byte[] SoundLabelList()
    {
        (string Name, int Script, int Instruction)[] labels =
        [
            ("es.SND", 1, 0), ("es.VoiceFileCheck", 1, 20), ("es.SOUND.INIT", 1, 21),
            ("ES.FOLDER.DEFINE", 2, 0), ("ES.FIRST.LOOP", 3, 0),
            ("es.SP.X.SET", 4, 0), ("es.SP.Y.SET", 4, 2),
        ];
        var rows = labels.Select(row => (row.Script, row.Instruction, Name: Encoding.ASCII.GetBytes(row.Name), Hash: Murmur2(Encoding.ASCII.GetBytes(row.Name))))
            .OrderBy(row => row.Hash).ToArray();
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("YSLB"u8); writer.Write(Version); writer.Write(rows.Length);
        for (int index = 0; index < 256; index++) writer.Write(rows.Count(row => row.Hash >> 24 < index));
        foreach (var row in rows)
        {
            writer.Write((byte)row.Name.Length); writer.Write(row.Name); writer.Write(row.Hash); writer.Write(row.Instruction);
            writer.Write((ushort)row.Script); writer.Write((ushort)0);
        }
        return stream.ToArray();
    }
}

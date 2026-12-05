using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;
using BlueBox.Core;

internal static class SiglusScenarioTests
{
    internal static void Run(Action<string, Action> test)
    {
        test("Siglus 编译场景验证字符串范围、跳转边界与流末尾", () =>
        {
            byte[] valid = Scene(["scene", "日本語"], w =>
            {
                Op(w, 1, 17);
                Op(w, 2, 20, 1);
                Op(w, 49, 0);
                Op(w, 16, 0);
            }, labels: [24], flags: [17]);
            RequireScene(valid, true);

            byte[] badSlot = (byte[])valid.Clone();
            Set(badSlot, 132 + 8 + 4, int.MaxValue);
            RequireScene(badSlot, false);

            byte[] badJump = (byte[])valid.Clone();
            Set(badJump, Get(badJump, 28), 23);
            RequireScene(badJump, false);

            byte[] noEnd = (byte[])valid.Clone();
            noEnd[Get(noEnd, 4) + Get(noEnd, 8) - 1] = 0;
            RequireScene(noEnd, false);
        });

        test("Siglus 字符串表拒绝两个掩码下均不合法的 UTF-16LE", () =>
        {
            byte[] bytes = Scene(["x"], _ => { });
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(Get(bytes, 20)), 0xD800);
            RequireScene(bytes, false);
        });

        test("Siglus 同源行的 KOE、姓名、文案保留指令和槽位证据", () =>
        {
            byte[] bytes = Scene(["名前", "「日本語です」", "続きの地の文"], w =>
            {
                Op(w, 1, 7);
                Voice(w, 1200043, 22, 0);
                Op(w, 1, 7);
                Command(w, 84);
                Op(w, 2, 20, 0);
                Op(w, 50);
                Op(w, 1, 7);
                Command(w, 84);
                Dialogue(w, 1, 1);
                Op(w, 1, 8);
                Dialogue(w, 2, 2);
            }, nameSlots: [0], flags: [7, 7, 8]);

            var result = Read(bytes, SiglusStringEncoding.IndexedXor);
            int codeOffset = Get(bytes, 4);
            if (result.Lines.Count != 2) throw new InvalidOperationException("静态显示指令数量错误。");
            var dialogue = result.Lines[0];
            var narrator = result.Lines[1];
            if (dialogue.Text != "「日本語です」" || dialogue.Speaker != "名前" ||
                dialogue.Kind != "dialogue" || dialogue.StringSlot != 1 || dialogue.NameSlot != 0 ||
                dialogue.Offset != codeOffset + 150 || dialogue.SourceLine != 7 ||
                dialogue.Voice?.Number != 1200043 || dialogue.Voice?.CharacterNumber != 22 ||
                dialogue.Voice?.Offset != codeOffset + 33 || dialogue.Voice?.Operation != "koe")
                throw new InvalidOperationException("KOE、台词、姓名或字节位置证据丢失。");
            if (narrator.Text != "続きの地の文" || narrator.Kind != "narration" || narrator.Speaker != "" || narrator.Voice != null)
                throw new InvalidOperationException("同场景旁白继承了上句姓名或语音。");
        });

        test("Siglus 跳转目标与未证实命令会截断同源行的姓名和语音", () =>
        {
            foreach (bool jump in new[] { true, false })
            {
                byte[] bytes = Scene(["人物", "短い文"], w =>
                {
                    Op(w, 1, 17);
                    Op(w, 2, 20, 0);
                    Op(w, 50);
                    Voice(w, 100007, 1, 0);
                    if (jump) Op(w, 16, 0);
                    else Command(w, 200);
                    Dialogue(w, 1, 1);
                }, labels: jump ? [82] : [], nameSlots: [0], flags: [17, 17]);
                var result = Read(bytes, SiglusStringEncoding.IndexedXor);
                if (result.Lines.Count != 1 || result.Lines[0].Speaker != "" || result.Lines[0].Voice != null ||
                    result.Pending.Count == 0)
                    throw new InvalidOperationException("语音或姓名越过不可证明的执行路径。");
            }
        });

        test("Siglus 一句前有多个静态 KOE 时保留待核", () =>
        {
            byte[] bytes = Scene(["短い文"], w =>
            {
                Op(w, 1, 17);
                Voice(w, 100007, 1, 0);
                Voice(w, 100008, 1, 1);
                Dialogue(w, 0, 2);
            }, flags: [17, 17, 17]);
            var result = Read(bytes);
            if (result.Lines.Count != 1 || result.Lines[0].Voice != null || result.Pending.Count == 0)
                throw new InvalidOperationException("多个配音候选被误认成唯一语音。");
        });

        test("Siglus 独立消息窗的 KOE 不关联另一个窗口的显示", () =>
        {
            var scene = Parse(Scene(["表示"], writer =>
            {
                Op(writer, 1, 7);
                Receiver(37, 0, 9);
                Op(writer, 2, 10, 100003);
                Op(writer, 48, 0, 1, 10, 0, 0, 0);
                Op(writer, 3, 0);
                Receiver(38, 1, 4);
                Op(writer, 2, 20, 0);
                Op(writer, 48, 0, 1, 20, 0, 0, 1);
                Op(writer, 3, 0);

                void Receiver(int screen, int index, int method)
                {
                    Op(writer, 8);
                    foreach (int value in new[] { screen, 3, -1, index, method }) Op(writer, 2, 10, value);
                }
            }, flags: [7, 7]));
            var result = SiglusScenario.Read(scene, CancellationToken.None);
            if (result.Lines is not [{ Text: "表示", Voice: null, Kind: "script-text" }] || result.Pending.Count == 0)
                throw new InvalidOperationException("两个显式消息窗不能共享逐句 KOE 或姓名证据。");
        });

        test("Siglus 掩码证据冲突的槽位在取得包级证据前保留待核", () =>
        {
            byte[] bytes = Scene(["常量", "a"], w => { Op(w, 1, 1); Dialogue(w, 1, 0); }, flags: [1]);
            var unresolved = Read(bytes);
            var resolved = Read(bytes, SiglusStringEncoding.IndexedXor);
            if (unresolved.Lines.Count != 0 || unresolved.Pending.Count == 0 ||
                resolved.Lines.Count != 1 || resolved.Lines[0].Text != "a")
                throw new InvalidOperationException("字符串掩码待核状态与已验证的掩码没有区分。");
        });

        test("Siglus 明文字符串布局支持无读档后缀的 global.koe", () =>
        {
            byte[] bytes = Scene(["原文", "\ua881"], w =>
            {
                Op(w, 1, 3);
                Voice(w, 100005, 1, -1);
                Dialogue(w, 0, 0);
            }, flags: [3], multiplier: 0);
            var scene = Parse(bytes);
            var result = SiglusScenario.Read(scene, CancellationToken.None);
            if (scene.StringEncodings != SiglusStringEncoding.Plain || result.Lines.Count != 1 ||
                result.Lines[0].Text != "原文" || result.Lines[0].Voice?.Number != 100005)
                throw new InvalidOperationException("明文布局或无读档后缀 KOE 的证据丢失。");
        });

        test("Siglus 对齐验证忽略字符串长度变化并拒绝重排后的槽位", () =>
        {
            var original = Parse(Scene(["元の台詞", "別の台詞"], w =>
                { Op(w, 1, 1); Dialogue(w, 0, 0); }, flags: [1]));
            var translation = Parse(Scene(["第一条更长的翻译", "第二条"], w =>
                { Op(w, 1, 1); Dialogue(w, 0, 0); }, flags: [1]));
            var reordered = Parse(Scene(["第一条更长的翻译", "第二条"], w =>
                { Op(w, 1, 1); Dialogue(w, 1, 0); }, flags: [1]));
            if (original.CodeOffset == translation.CodeOffset || !original.MatchesStructure(translation) ||
                original.MatchesStructure(reordered))
                throw new InvalidOperationException("结构验证允许了槽位错配，或将物理区段位移误作逻辑改动。");
        });
    }

    private static void RequireScene(byte[] bytes, bool expected)
    {
        if (SiglusCompiledScene.IsValid(bytes) != expected)
            throw new InvalidOperationException($"编译场景验证应返回 {expected}。");
    }

    private static SiglusCompiledScene Parse(byte[] bytes) => SiglusCompiledScene.TryParse(bytes, out var scene, out string reason)
        ? scene! : throw new InvalidOperationException(reason);

    private static SiglusScenarioResult Read(byte[] bytes, SiglusStringEncoding encoding = SiglusStringEncoding.Either) =>
        SiglusScenario.Read(Parse(bytes), CancellationToken.None, encoding);

    private static void Voice(BinaryWriter writer, int number, int chara, int readFlag)
    {
        Op(writer, 8);
        Op(writer, 2, 10, 18);
        Op(writer, 2, 10, number);
        Op(writer, 2, 10, chara);
        Op(writer, 48, 1, 2, 10, 10, 0, 0);
        if (readFlag >= 0) writer.Write(readFlag);
        Op(writer, 3, 0);
    }

    private static void Command(BinaryWriter writer, int element)
    {
        Op(writer, 8);
        Op(writer, 2, 10, element);
        Op(writer, 48, 0, 0, 0, 0);
    }

    private static void Dialogue(BinaryWriter writer, int slot, int readFlag)
    {
        Op(writer, 2, 20, slot);
        Op(writer, 49, readFlag);
    }

    internal static byte[] Scene(string[] strings, Action<BinaryWriter> writeCode,
        int[]? labels = null, int[]? nameSlots = null, int[]? flags = null, int multiplier = 28807)
    {
        const int headerSize = 132;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.Unicode, true);
        var header = new int[headerSize / 4];
        header[0] = headerSize;
        header[3] = headerSize;
        header[4] = header[6] = strings.Length;
        header[5] = header[3] + strings.Length * 8;
        stream.Position = headerSize;
        int codeUnits = 0;
        foreach (string value in strings)
        {
            writer.Write(codeUnits);
            writer.Write(value.Length);
            codeUnits += value.Length;
        }
        for (int i = 0; i < strings.Length; i++)
            foreach (char c in strings[i]) writer.Write((ushort)(c ^ (ushort)(multiplier * i)));
        header[1] = (int)stream.Position;
        writeCode(writer);
        Op(writer, 22);
        header[2] = (int)stream.Position - header[1];

        void Table(int headerIndex, int[]? values)
        {
            header[headerIndex] = (int)stream.Position;
            header[headerIndex + 1] = values?.Length ?? 0;
            foreach (int value in values ?? []) writer.Write(value);
        }

        Table(7, labels);
        Table(29, nameSlots);
        Table(31, flags);
        stream.Position = 0;
        foreach (int value in header) writer.Write(value);
        return stream.ToArray();
    }

    internal static void Op(BinaryWriter writer, byte opcode, params int[] operands)
    {
        writer.Write(opcode);
        foreach (int operand in operands) writer.Write(operand);
    }

    private static int Get(byte[] bytes, int offset) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset));

    private static void Set(byte[] bytes, int offset, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), value);
}

using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using BlueBox.Core;

internal static class Task024RenpyCompiledTests
{
    private const string Source = "\ntry:\n    pass\nexcept: open(config.basedir + '/note.txt', 'wb').write('后来收到这封信。')\n";

    internal static void Run(string work, Action<string, Action> test)
    {
        test("TASK-024 Ren'Py RPC2 slot 1 源码、行号与 pickle 偏移", () =>
        {
            byte[] pickle = Pickle(Source, 40, out int offset);
            byte[] other = Pickle("alternate_slot()", 3, out _);
            var code = RenpyCompiledScripts.Read(Container(Compress(pickle), Compress(other)), default).Single();
            Check(code.Source == Source && code.Line == 40 && code.Offset == offset, "代码块或其源码位置不一致。");
        });
        test("TASK-024 Ren'Py 传统 zlib、Python 2 字节字符串和 PyExpr", () =>
        {
            const string line = "open('留下的信.txt', 'w').write('留给下一位读者。')";
            byte[] pickle = Pickle(line, 71, out int offset, pyExpr: true, legacyString: true);
            var code = RenpyCompiledScripts.Read(Compress(pickle), default).Single();
            Check(code.Source == line && code.Line == 71 && code.Offset == offset, "传统 RPYC 的 PyExpr 源码或行号不一致。");
        });
        test("TASK-024 Ren'Py 协议 5 FRAME、STACK_GLOBAL、MEMOIZE 与源码状态", () =>
        {
            byte[] pickle = Pickle(Source, 90, out int offset, protocol: 5, pyExpr: true);
            var code = RenpyCompiledScripts.Read(Compress(pickle), default).Single();
            Check(code.Source == Source && code.Line == 90 && code.Offset == offset, "协议 5 的 Python 源码状态未读出。");
            BinaryPrimitives.WriteUInt64LittleEndian(pickle.AsSpan(3), 4);
            Check(Rejected(Compress(pickle)), "接受了跨 FRAME 边界的指令。");
        });
        test("TASK-024 Ren'Py 源码只来自正确的 Python AST 状态", () =>
        {
            var nested = RenpyCompiledScripts.Read(Compress(Pickle(Source, 80, out _, wrappers: 1)), default).Single();
            Check(nested.Source == Source && nested.Line == 80, "未读取 Label 剧本块中的有效 Python 语句。");
            Check(Rejected(Compress(Pickle(Source, 40, out _, owner: "Say"))), "台词节点中的假源码通过验证。");
            Check(Rejected(Compress(Pickle(Source, 40, out _, wrappers: 1, wrapper: "Say", wrapperField: "what"))),
                "台词字段中的伪造 Python 节点通过验证。");
            Check(Rejected(Compress(Pickle(Source, 40, out _, codeModule: "renpy", codeClass: "ast.PyCode"))),
                "拼接后的同名类冒充了 PyCode。");
            Check(Rejected(Compress(Pickle(Source, 40, out _, mode: "eval"))), "未接受的运行模式通过验证。");
            Check(Rejected(Compress(Pickle(Source, 40, out _, codeInMetadata: true))), "将元数据中的伪造节点误视为剧本语句。");
            Check(Rejected(Compress(Pickle(Source, 40, out _, duplicateCode: true))), "重复的代码字段通过验证。");
        });
        test("TASK-024 Ren'Py RPC2 容器拒绝截断、重叠与重复槽位", () =>
        {
            byte[] rpc2 = Rpc2(Source);
            Check(Rejected(rpc2[..23]), "接受了截断的槽位表。");
            Check(Rejected(rpc2[..^20]), "接受了越界的槽位。");
            byte[] duplicate = (byte[])rpc2.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(duplicate.AsSpan(22), 1);
            Check(Rejected(duplicate), "接受了重复的槽位编号。");
            byte[] overlap = (byte[])rpc2.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(overlap.AsSpan(14), 46);
            Check(Rejected(overlap), "接受了相互重叠的槽位。");
            BinaryPrimitives.WriteUInt32LittleEndian(rpc2.AsSpan(14), 22);
            Check(Rejected(rpc2), "接受了覆盖槽位表的数据。");
        });
        test("TASK-024 Ren'Py pickle/zlib 指令损坏和不受支持的执行指令", () =>
        {
            byte[] pickle = Pickle(Source, 40, out _);
            byte[] packed = Compress(pickle);
            Check(Rejected(packed[..^1]), "未验证 zlib 终止校验。");
            Check(Rejected([..packed, ..packed[^4..]]), "接受了 zlib 流后的重复校验数据。");
            Check(Rejected(Compress([..pickle, (byte)'N'])), "允许 STOP 后继续附带 pickle 数据。");
            Check(Rejected(Compress([..pickle[..^1], 0x82, 1, (byte)'.'])), "接受了扩展注册表 opcode。");
            Check(Rejected(Compress(Pickle(Source, 40, out _, reduceCode: true))), "接受了可调用对象的任意 REDUCE。");
            Check(Rejected(Compress([0x80, 2, (byte)'h', 11, (byte)'.'])), "接受了未定义的 memo 引用。");
            byte[] invalidText = Pickle(Source, 40, out int sourceOffset);
            invalidText[sourceOffset + 5] = 0xff;
            Check(Rejected(Compress(invalidText)), "接受了格式错误的 UTF-8 源码。");
        });
        test("TASK-024 Ren'Py pickle 展开限制、字符串长度、嵌套深度与取消", () =>
        {
            byte[] pickle = Pickle(Source, 40, out int sourceOffset);
            BinaryPrimitives.WriteInt32LittleEndian(pickle.AsSpan(sourceOffset + 1), int.MaxValue);
            Check(Rejected(Compress(pickle)), "接受了不受限的字符串长度。");
            byte[] markBomb = [0x80, 2, ..Enumerable.Repeat((byte)'(', 5_000), (byte)'.'];
            Check(Rejected(Compress(markBomb)), "接受了不受限的 MARK 深度。");
            byte[] deepGraph = Pickle(Source, 40, out _, wrappers: 1_000);
            Check(Rejected(Compress(deepGraph)), "接受了绕过 MARK 的深层 AST。");
            using var packed = new MemoryStream();
            using (var zlib = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
            {
                byte[] zeros = new byte[1024 * 1024];
                for (int i = 0; i < 33; i++) zlib.Write(zeros);
            }
            Check(Rejected(packed.ToArray()), "接受了超过解压上限的数据。");
            try
            {
                _ = RenpyCompiledScripts.Read(Rpc2(Source), new CancellationToken(true));
                throw new InvalidDataException("忽略了调用方的取消请求。");
            }
            catch (OperationCanceledException) { }
        });
    }

    internal static byte[] Rpc2(string source, int line = 40) =>
        Container(Compress(Pickle(source, line, out _)), Compress(Pickle("other_slot()", 1, out _)));

    private static bool Rejected(byte[] bytes) => RenpyCompiledScripts.Read(bytes, default).Count == 0;

    private static byte[] Pickle(string source, int line, out int sourceOffset, int protocol = 2,
        string owner = "Python", string codeModule = "renpy.ast", string codeClass = "PyCode", string mode = "exec",
        bool pyExpr = false, bool legacyString = false, bool codeInMetadata = false, bool duplicateCode = false,
        bool reduceCode = false, int wrappers = 0, string wrapper = "Label", string wrapperField = "block")
    {
        using var memory = new MemoryStream();
        using var writer = new BinaryWriter(memory);
        int offset = -1;
        writer.Write((byte)0x80);
        writer.Write((byte)protocol);
        if (protocol >= 4)
        {
            writer.Write((byte)0x95);
            writer.Write(0UL);
        }
        Op('}');
        Text("version");
        Integer(5_000_000);
        Op('s');
        Text("key");
        Text("unlocked");
        Op('s');
        if (codeInMetadata)
        {
            Text("expressions");
            Node();
            Op('s');
        }
        Op(']');
        if (!codeInMetadata)
        {
            for (int i = 0; i < wrappers; i++)
            {
                NewObject("renpy.ast", wrapper);
                Op('N');
                Op('}');
                Text(wrapperField);
                Op(']');
            }
            Node();
            for (int i = 0; i < wrappers; i++)
            {
                Op('a');
                Op('s');
                writer.Write((byte)0x86);
                Op('b');
            }
            Op('a');
        }
        writer.Write((byte)0x86);
        Op('.');
        if (protocol >= 4)
        {
            long len = memory.Length - 11;
            memory.Position = 3;
            writer.Write((ulong)len);
        }
        sourceOffset = offset;
        return memory.ToArray();

        void Op(char instruction) => writer.Write((byte)instruction);
        void Text(string value, bool legacy = false)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            Op(legacy ? 'T' : 'X');
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }
        void Integer(int value)
        {
            Op('J');
            writer.Write(value);
        }
        void Global(string module, string name)
        {
            if (protocol >= 4)
            {
                Text(module);
                Text(name);
                writer.Write((byte)0x93);
                writer.Write((byte)0x94);
            }
            else
            {
                Op('c');
                writer.Write(Encoding.ASCII.GetBytes(module + "\n" + name + "\n"));
            }
        }
        void NewObject(string module, string name, bool useReduce = false)
        {
            Global(module, name);
            Op(')');
            writer.Write((byte)(useReduce ? 'R' : 0x81));
        }
        void Node()
        {
            NewObject("renpy.ast", owner);
            if (protocol < 4) Op('N');
            Op('}');
            Op('(');
            Text("filename");
            Text("game/scenes.rpy");
            Text("linenumber");
            Integer(line);
            Text("code");
            NewObject(codeModule, codeClass, reduceCode);
            Op('(');
            Integer(1);
            if (pyExpr) Global(protocol >= 4 ? "renpy.astsupport" : "renpy.ast", "PyExpr");
            offset = checked((int)memory.Position);
            Text(source, legacyString);
            if (pyExpr)
            {
                Text("game/scenes.rpy");
                Integer(line);
                writer.Write((byte)0x87);
                writer.Write((byte)(protocol >= 4 ? 'R' : 0x81));
            }
            Op('(');
            Text("game/scenes.rpy");
            Integer(line);
            if (protocol < 4) Integer(1_700_000_000);
            Op('t');
            Text(mode);
            if (protocol >= 4)
            {
                Integer(3);
                Integer(3_087_901);
                Integer(0);
            }
            Op('t');
            Op('b');
            if (duplicateCode)
            {
                Text("code");
                Op('N');
            }
            Op('u');
            if (protocol < 4) writer.Write((byte)0x86);
            Op('b');
        }
    }

    private static byte[] Container(byte[] payload, byte[] other)
    {
        const int start = 46;
        using var memory = new MemoryStream();
        using var writer = new BinaryWriter(memory);
        writer.Write("RENPY RPC2"u8);
        writer.Write(1);
        writer.Write(start + other.Length);
        writer.Write(payload.Length);
        writer.Write(2);
        writer.Write(start);
        writer.Write(other.Length);
        writer.Write(new byte[12]);
        writer.Write(other);
        writer.Write(payload);
        writer.Write(new byte[16]);
        return memory.ToArray();
    }

    private static byte[] Compress(byte[] bytes)
    {
        using var memory = new MemoryStream();
        using (var zlib = new ZLibStream(memory, CompressionLevel.Fastest, leaveOpen: true)) zlib.Write(bytes);
        return memory.ToArray();
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }
}

using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static partial class YurisScenario
{
    private const int HeaderSize = 32;
    private const int InstructionSize = 4;
    private const int OperandSize = 12;
    private static readonly Encoding Gbk = CodePagesEncodingProvider.Instance
        .GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;
    private readonly record struct Parameter(string Name, byte Type);
    private sealed record CommandList(uint Version, string[] Commands, Parameter[][] Operands, int EndOpcode);

    private sealed record ScriptLayout(uint Version, int Count, int ArgumentSize, int ValueSize, int RelocatedSize)
    {
        public int CodeSize => Count * InstructionSize;
        public int LineSize => Count * sizeof(uint);
        public int Arguments => HeaderSize + CodeSize;
        public int Values => Arguments + ArgumentSize;
        public int Lines => Values + ValueSize;
    }

    private readonly record struct Operand(int Id, int Type, int Assignment, uint Size, uint Offset);

    private sealed record VerifiedScript(byte[] Bytes, ScriptLayout Layout, uint Key, Encoding TextEncoding)
    {
        public int Line(int index) => (int)U32(Bytes, Layout.Lines + index * sizeof(uint));
        public ReadOnlySpan<byte> Value(Operand operand) => Bytes.AsSpan(Layout.Values + (int)operand.Offset, (int)operand.Size);
    }

    // https://github.com/shimamura-sakura/yuri/blob/main/yuri.md#yscm-yscybn-command-definitions
    // https://github.com/arcusmaximus/VNTranslationTools/blob/main/VNTextPatch.Shared/Scripts/Yuris/Notes.txt
    private static CommandList ReadCommandList(byte[] data)
    {
        if (data.Length < 16 || !HasMagic(data, "YSCM"u8) || U32(data, 12) != 0)
            throw new InvalidDataException("YSCM 文件头无效");
        uint version = U32(data, 4);
        int count = ReadBounded(data, 8, 256);
        if (count == 0) throw new InvalidDataException("YSCM 指令表为空");
        var commands = new string[count];
        var parameters = new Parameter[count][];
        var names = new HashSet<string>(StringComparer.Ordinal);
        int position = 16;
        for (int index = 0; index < count; index++)
        {
            var name = ReadSymbol(data, ref position);
            if (name.Length == 0 || !names.Add(name) || position >= data.Length)
                throw new InvalidDataException("YSCM 指令名缺失、重复或越界");
            commands[index] = name;
            var operands = new Parameter[data[position++]];
            for (int parameter = 0; parameter < operands.Length; parameter++)
            {
                string field = ReadSymbol(data, ref position);
                if (position > data.Length - 2) throw new InvalidDataException("YSCM 参数表截断");
                byte type = data[position];
                if (type > 3) throw new InvalidDataException("YSCM 参数表含未知类型");
                operands[parameter] = new(field, type);
                position += 2;
            }
            parameters[index] = operands;
        }
        const int lookupSize = 256;
        if (position > data.Length - lookupSize)
            throw new InvalidDataException("YSCM 尾表越界");
        var messages = data.AsSpan(position, data.Length - position - lookupSize);
        int messageCount = 0;
        foreach (byte value in messages) if (value == 0) messageCount++;
        if (messageCount is not (37 or 0x90) || messages[^1] != 0)
            throw new InvalidDataException("YSCM 错误消息表边界不支持");
        return new(version, commands, parameters, Array.IndexOf(commands, "END"));
    }

    private static string ReadSymbol(byte[] data, ref int position)
    {
        var symbol = data.AsSpan(position, Math.Min(129, data.Length - position));
        int length = symbol.IndexOf((byte)0);
        if (length < 0) throw new InvalidDataException("YSCM 指令或参数名未闭合");
        foreach (byte value in symbol[..length])
            if (value is < 0x21 or > 0x7e) throw new InvalidDataException("YSCM 指令或参数名含未支持字符");
        position += length + 1;
        return Encoding.ASCII.GetString(symbol[..length]).ToUpperInvariant();
    }

    // Modern YSTB groups the instruction, operand, value and source-line arrays separately.
    // https://github.com/shimamura-sakura/yuri/blob/main/yuri.md#new-format
    private static ScriptLayout ReadLayout(byte[] data, bool allowRelocatedValues = false)
    {
        if (data.Length < HeaderSize || !HasMagic(data, "YSTB"u8))
            throw new InvalidDataException("YSTB 文件头缺失、文件加密或格式未知");
        uint version = U32(data, 4);
        if (version is < 300 or >= 600) throw new InvalidDataException($"YSTB 版本 {version} 未支持");
        int count = ReadBounded(data, 8, (data.Length - HeaderSize) / (InstructionSize + sizeof(uint)));
        uint codeSize = U32(data, 12);
        int argumentSize = ReadBounded(data, 16, data.Length);
        int valueSize = ReadBounded(data, 20, data.Length);
        uint lineSize = U32(data, 24);
        long declaredLength = HeaderSize + (long)codeSize + argumentSize + valueSize + lineSize;
        if (U32(data, 28) != 0 || codeSize != count * InstructionSize || lineSize != count * sizeof(uint) ||
            count == 0 && valueSize != 0 ||
            argumentSize % OperandSize != 0 || declaredLength > data.Length || !allowRelocatedValues && declaredLength != data.Length)
            throw new InvalidDataException("YSTB 指令、参数、表达式或行号区段边界无效");
        return new(version, count, argumentSize, valueSize, data.Length - (int)declaredLength);
    }

    private static VerifiedScript ReadScript(byte[] raw, ScriptLayout layout, CommandList schema, CancellationToken token)
    {
        // Both public key recovery anchors are candidates. A key must satisfy the complete script.
        // https://github.com/ZQF-ReVN/RxYuris/blob/main/lib/YurisStaticLibrary/YSTB.cpp#L81-L125
        // https://github.com/CodeSpoof/extYuRis/blob/master/extYuRis.go#L76-L94
        var keys = new HashSet<uint> { 0, 0x96ac6fd3, 0x6cfddadb, 0x30731b78 };
        if (layout.ArgumentSize >= OperandSize) keys.Add(U32(raw, layout.Arguments + 8));
        if (layout.Count > 0 && schema.EndOpcode >= 0) keys.Add(U32(raw, layout.Arguments - InstructionSize) ^ (uint)schema.EndOpcode);

        VerifiedScript? result = null;
        string failure = "指令结构无法核验";
        foreach (uint key in keys)
        {
            token.ThrowIfCancellationRequested();
            VerifiedScript candidate;
            bool instructionsValid = false;
            try
            {
                CheckInstructions(raw, layout, schema, key, token);
                instructionsValid = true;
                candidate = ReadEncodedOperands(Decrypt(raw, layout, key), layout, key, schema, token, out bool literal);
                if (key != 0 && !literal && !HasStructuralKeyProof(candidate, schema))
                    throw new InvalidDataException("XOR 结果缺少可独立核验的锚点或字面量");
            }
            catch (InvalidDataException exception)
            {
                if (key == 0 || instructionsValid) failure = exception.Message;
                continue;
            }
            if (result is not null) throw new InvalidDataException("YSTB 有多个自洽的加密解释");
            result = candidate;
        }
        return result ?? throw new InvalidDataException($"YSTB 结构损坏或加密方式未知（{failure}）");
    }

    private static bool IsSingleInstructionLayout(ScriptLayout layout) =>
        layout is { Count: 1, ArgumentSize: 0, ValueSize: 0, RelocatedSize: 0 };

    private static VerifiedScript? ReadSingleTerminator(byte[] raw, ScriptLayout layout, CommandList schema, uint key)
    {
        uint instruction = U32(raw, HeaderSize) ^ key;
        uint line = U32(raw, layout.Lines) ^ key;
        if (instruction >= schema.Commands.Length || line is 0 or > int.MaxValue ||
            schema.Commands[instruction] is not ("END" or "RETURN")) return null;
        return new(Decrypt(raw, layout, key), layout, key, DataJson.Japanese);
    }

    private static VerifiedScript ReadEncodedOperands(byte[] bytes, ScriptLayout layout, uint key, CommandList schema,
        CancellationToken token, out bool literal)
    {
        var script = new VerifiedScript(bytes, layout, key, DataJson.Japanese);
        try { literal = ValidateOperands(script, schema, token); }
        catch (DecoderFallbackException)
        {
            // Choose one code page for every text operand in the script.
            script = script with { TextEncoding = Gbk };
            try { literal = ValidateOperands(script, schema, token); }
            catch (DecoderFallbackException error)
            {
                throw new InvalidDataException("YSTB 字符串无法统一通过严格 CP932 或 GBK 编码核验", error);
            }
        }
        return script;
    }

    private static bool HasStructuralKeyProof(VerifiedScript script, CommandList schema)
    {
        var layout = script.Layout;
        if (layout.Count < 2 || schema.EndOpcode < 0 ||
            U32(script.Bytes, layout.Arguments - InstructionSize) != (uint)schema.EndOpcode)
            return false;
        // An operand at the value-table start and the terminal END independently recover the same key.
        if (layout.ArgumentSize >= OperandSize && layout.ValueSize > 0)
            return U32(script.Bytes, layout.Arguments + 8) == 0;
        // Operand-free stubs have a second canonical instruction in place of the operand anchor.
        int returnOpcode = Array.IndexOf(schema.Commands, "RETURN");
        return layout.Count == 2 && layout.ArgumentSize == 0 && layout.ValueSize == 0 && returnOpcode >= 0 &&
            U32(script.Bytes, HeaderSize) == (uint)returnOpcode;
    }

    private static void CheckInstructions(byte[] data, ScriptLayout layout, CommandList schema, uint key, CancellationToken token)
    {
        if (key != 0)
        {
            bool startsAtValueTable = layout.ArgumentSize >= OperandSize && U32(data, layout.Arguments + 8) == key;
            bool endsWithStandardTerminator = layout.Count > 0 && schema.EndOpcode >= 0 &&
                (U32(data, layout.Arguments - InstructionSize) ^ key) == (uint)schema.EndOpcode;
            if (!startsAtValueTable && !endsWithStandardTerminator)
                throw new InvalidDataException("四字节 XOR 未恢复表达式表起点或标准 END 终止指令");
        }
        int consumed = 0;
        uint previous = 0;
        for (int index = 0; index < layout.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            uint instruction = U32(data, HeaderSize + index * InstructionSize) ^ key;
            int opcode = (byte)instruction;
            if (opcode >= schema.Commands.Length)
                throw new InvalidDataException("指令编号超出同版 YSCM 表");
            int count = (byte)(instruction >> 8);
            if (schema.EndOpcode == opcode && (count > 1 || count == 1 && schema.Operands[opcode] is not [{ Name: "RESTART", Type: 0 }]))
                throw new InvalidDataException("END 的参数边界异常");
            consumed += count * OperandSize;
            if (consumed > layout.ArgumentSize)
                throw new InvalidDataException("指令参数计数超出参数表");
            uint line = U32(data, layout.Lines + index * sizeof(uint)) ^ key;
            if (line == 0 || line > int.MaxValue || line < previous)
                throw new InvalidDataException("YSTB 源行号超界或倒序");
            previous = line;
        }
        if (consumed != layout.ArgumentSize) throw new InvalidDataException("剩余参数无人引用");
    }

    private static byte[] Decrypt(byte[] raw, ScriptLayout layout, uint key)
    {
        if (key == 0) return raw;
        byte[] result = (byte[])raw.Clone();
        XorSection(result.AsSpan(HeaderSize, layout.CodeSize), key);
        XorSection(result.AsSpan(layout.Arguments, layout.ArgumentSize), key);
        XorSection(result.AsSpan(layout.Values, layout.ValueSize), key);
        XorSection(result.AsSpan(layout.Lines, layout.LineSize), key);
        return result;
    }

    private static void XorSection(Span<byte> data, uint key)
    {
        for (int position = 0; position < data.Length; position++) data[position] ^= (byte)(key >> ((position & 3) * 8));
    }

    private static bool ValidateOperands(VerifiedScript script, CommandList schema, CancellationToken token)
    {
        int position = script.Layout.Arguments;
        bool literal = false;
        List<Operand>? relocated = script.Layout.RelocatedSize == 0 ? null : [];
        for (int index = 0; index < script.Layout.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            int command = HeaderSize + index * InstructionSize;
            byte opcode = script.Bytes[command];
            int count = script.Bytes[command + 1];
            string name = schema.Commands[opcode];
            if (name is "WORD" or "_" or "RETURNCODE" && count != 1)
                throw new InvalidDataException($"{name} 参数计数异常");

            for (int slot = 0; slot < count; slot++, position += OperandSize)
            {
                Operand operand = ReadOperand(script.Bytes, position);
                if (operand.Assignment > 8)
                    throw new InvalidDataException("YSTB 操作数赋值类型未知");
                if (name == "END" && (operand.Id != 0 || operand.Type != 1 || operand.Assignment != 0 || operand.Size == 0))
                    throw new InvalidDataException("END RESTART 操作数描述无效");
                if (name == "RETURNCODE")
                {
                    if (operand.Type != 0 || operand.Assignment != 0 || operand.Size > 1 || operand.Offset > script.Layout.ValueSize)
                        throw new InvalidDataException("RETURNCODE 元数据边界无效");
                    continue;
                }
                if (IsControlTransferOperand(name, count, slot))
                {
                    if (operand.Size > script.Layout.Count || operand.Offset > script.Layout.ValueSize)
                        throw new InvalidDataException("YSTB 控制转移目标越界");
                    continue;
                }
                if (operand.Offset > script.Layout.ValueSize || operand.Size > script.Layout.ValueSize - operand.Offset)
                {
                    if (relocated is null || !IsRelocatedLiteral(script, operand))
                        throw new InvalidDataException("YSTB 操作数越出表达式表或 EVB 字面量尾段");
                    relocated.Add(operand);
                }

                var value = script.Value(operand);
                if (name == "WORD")
                {
                    if (operand.Id != 0 || operand.Assignment != 0 || operand.Type is not (0 or 3))
                        throw new InvalidDataException("WORD 操作数描述未知");
                    if (operand.Type == 0)
                    {
                        literal |= DecodeWord(value, script.TextEncoding).Length != 0;
                        continue;
                    }
                }
                else if (name == "_" && (operand.Id != 0 || operand.Assignment != 0))
                    throw new InvalidDataException("_ 显示操作数编号或赋值方式异常");
                else if (!HasImplicitOperands(name) && operand.Id >= schema.Operands[opcode].Length)
                    throw new InvalidDataException($"{name} 操作数编号超出 YSCM 字段表");

                literal |= ValidateExpression(value, script.TextEncoding, token);
            }
        }
        if (relocated is not null) CheckRelocatedValues(script.Layout, relocated, token);
        return literal;
    }

    private static bool IsRelocatedLiteral(VerifiedScript script, Operand operand)
    {
        // An authenticated EVB script can reference a plaintext string expression after the intact line table.
        int start = script.Layout.ValueSize + script.Layout.LineSize;
        int end = start + script.Layout.RelocatedSize;
        return operand.Type == 3 && operand.Assignment == 0 && operand.Offset >= start && operand.Offset <= end &&
            operand.Size <= end - operand.Offset && IsSingleStringExpression(script.Value(operand));
    }

    private static void CheckRelocatedValues(ScriptLayout layout, List<Operand> relocated, CancellationToken token)
    {
        uint start = (uint)(layout.ValueSize + layout.LineSize);
        uint expected = start;
        relocated.Sort((left, right) => left.Offset.CompareTo(right.Offset));
        foreach (var operand in relocated)
        {
            token.ThrowIfCancellationRequested();
            if (operand.Offset != expected) throw new InvalidDataException("YSTB EVB 字面量尾段引用重叠或存在间隔");
            expected += operand.Size;
        }
        if (expected != start + layout.RelocatedSize) throw new InvalidDataException("YSTB EVB 字面量尾段存在未引用字节");
    }

    private static bool IsControlTransferOperand(string name, int count, int slot) =>
        ((name is "IF" or "ELSE") && count == 3 || name == "LOOP" && count == 2) && slot > 0;

    private static bool HasImplicitOperands(string command) => command is "_" or "IF" or "ELSE" or "LOOP" or "LET" or
        "INT" or "FLT" or "STR" or "S_INT" or "S_FLT" or "S_STR" or "F_INT" or "F_FLT" or "F_STR" or
        "G_INT" or "G_FLT" or "G_STR" or "G_INT2" or "G_FLT2" or "G_STR2" or "G_INT3" or "G_FLT3" or "G_STR3";

    private static Operand ReadOperand(byte[] bytes, int position) => new(U16(bytes, position), bytes[position + 2], bytes[position + 3],
        U32(bytes, position + 4), U32(bytes, position + 8));

    private static bool ValidateExpression(ReadOnlySpan<byte> expression, Encoding encoding, CancellationToken token)
    {
        bool literal = false;
        while (!expression.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            if (expression.Length < 3) throw new InvalidDataException("YSTB 表达式指令头截断");
            int size = BinaryPrimitives.ReadUInt16LittleEndian(expression[1..]);
            if (size > expression.Length - 3) throw new InvalidDataException("YSTB 表达式实参越界");
            int expected = expression[0] switch
            {
                0x21 or 0x25 or 0x26 or 0x2a or 0x2b or 0x2c or 0x2d or 0x2f or 0x3c or 0x3d or 0x3e or
                    0x41 or 0x4f or 0x52 or 0x53 or 0x5a or 0x5e or 0x69 or 0x73 or 0x7c => 0,
                0x29 or 0x42 => 1,
                0x57 => 2,
                0x48 or 0x56 or 0x76 => 3,
                0x49 => 4,
                0x46 or 0x4c => 8,
                0x4d => size,
                _ => -1,
            };
            if (expected != size) throw new InvalidDataException("YSTB 表达式指令或实参长度未知");
            if (expression[0] == 0x29 && expression[3] != 0 ||
                expression[0] is 0x48 or 0x56 or 0x76 && expression[3] is not (0x23 or 0x24 or 0x40 or 0x60))
                throw new InvalidDataException("YSTB 表达式变量或索引标记未知");
            if (expression[0] == 0x4d) literal |= ReadQuoted(expression.Slice(3, size), encoding).Length != 0;
            expression = expression[(3 + size)..];
        }
        return literal;
    }

    private static string? Literal(VerifiedScript script, Operand operand)
    {
        if (operand.Type != 3 || operand.Assignment != 0) return null;
        var value = script.Value(operand);
        if (!IsSingleStringExpression(value)) return null;
        string text = ReadQuoted(value[3..], script.TextEncoding);
        return text.Contains('\\') ? Unescape(text) : text;
    }

    private static bool IsSingleStringExpression(ReadOnlySpan<byte> value) =>
        value.Length >= 5 && value[0] == 0x4d && BinaryPrimitives.ReadUInt16LittleEndian(value[1..]) == value.Length - 3;

    private static string DecodeWord(ReadOnlySpan<byte> value, Encoding encoding)
    {
        int start = 0;
        StringBuilder? text = null;
        for (int position = FindWordControl(value, start, encoding); position >= 0; position = FindWordControl(value, start, encoding))
        {
            text ??= new StringBuilder();
            text.Append(Decode(value[start..position], encoding));
            if (value[position + 1] == 0xf0) text.Append('\n');
            start = position + 2;
        }
        string last = Decode(value[start..], encoding);
        return text is null ? last : text.Append(last).ToString();
    }

    private static int FindWordControl(ReadOnlySpan<byte> value, int start, Encoding encoding)
    {
        // WORD embeds CP932 controls. The same bytes encode ordinary characters in GBK, such as EF F0 (镳).
        // https://github.com/arcusmaximus/VNTranslationTools/blob/main/VNTextPatch.Shared/Scripts/Yuris/YurisScenarioScript.cs#L396-L430
        if (encoding.CodePage != 932) return -1;
        for (int position = start; position + 1 < value.Length; position++)
        {
            if (value[position] == 0xef && value[position + 1] is 0xf0 or 0xf2 or 0xf3) return position;
            if (value[position] is >= 0x81 and <= 0x9f or >= 0xe0 and <= 0xfc) position++;
        }
        return -1;
    }

    private static bool SameWordControls(ReadOnlySpan<byte> left, Encoding leftEncoding, ReadOnlySpan<byte> right, Encoding rightEncoding)
    {
        int leftPosition = FindWordControl(left, 0, leftEncoding);
        int rightPosition = FindWordControl(right, 0, rightEncoding);
        while (leftPosition >= 0 && rightPosition >= 0)
        {
            if (left[leftPosition + 1] != right[rightPosition + 1]) return false;
            leftPosition = FindWordControl(left, leftPosition + 2, leftEncoding);
            rightPosition = FindWordControl(right, rightPosition + 2, rightEncoding);
        }
        return leftPosition == rightPosition;
    }

    private static string ReadQuoted(ReadOnlySpan<byte> value, Encoding encoding)
    {
        string quoted = Decode(value, encoding);
        if (quoted.Length < 2 || quoted[0] is not ('"' or '\'' or '`') || quoted[0] != quoted[^1])
            throw new InvalidDataException("YSTB 字符串操作数引号未闭合");
        string inner = quoted[1..^1];
        if (inner.Contains(quoted[0])) throw new InvalidDataException("YSTB 字符串操作数含未支持的引号");
        return inner;
    }

    private static string? Unescape(string value)
    {
        var result = new StringBuilder(value.Length);
        for (int position = 0; position < value.Length; position++)
        {
            char current = value[position];
            if (current == '\\' && position + 1 < value.Length)
            {
                char escaped = value[++position];
                if (escaped is not ('\\' or 'n' or 't')) return null;
                current = escaped switch { 'n' => '\n', 't' => '\t', _ => '\\' };
            }
            result.Append(current);
        }
        return result.ToString();
    }

    private static string Decode(ReadOnlySpan<byte> bytes, Encoding encoding)
    {
        string value = encoding.GetString(bytes);
        foreach (char character in value)
            if (char.IsControl(character) && character is not ('\t' or '\r' or '\n'))
                throw new InvalidDataException($"YSTB 字符串内含未知控制字符 U+{(int)character:X4}");
        return value;
    }

    private static bool HasMagic(byte[] bytes, ReadOnlySpan<byte> magic) => bytes.AsSpan().StartsWith(magic);
    private static ushort U16(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset));
    private static uint U32(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));

    private static int ReadBounded(byte[] bytes, int offset, int maximum)
    {
        uint value = U32(bytes, offset);
        if (maximum < 0 || value > maximum) throw new InvalidDataException("YU-RIS 表内计数或大小越界");
        return (int)value;
    }
}

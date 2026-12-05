using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal sealed record LiveMakerScript(AssetRecord Asset, IReadOnlyList<LiveMakerCommand> Commands,
    List<DialogueLine> Lines, int TextBlocks);

internal sealed record LiveMakerCommand(byte Opcode, int Offset, int Line, int Indent, bool Muted, bool NotUpdate,
    string? Name, int? DestinationLine, IReadOnlyDictionary<int, LiveMakerExpression> Properties,
    IReadOnlyList<LiveMakerExpression> Arguments, IReadOnlyList<LiveMakerGlyph> Glyphs, IReadOnlyList<DialogueLine> Fragments,
    byte? VariableType = null, byte? VariableScope = null, string? ResultVariable = null);

internal sealed record LiveMakerOperand(byte Kind, string? Text, int? Number, int Offset);
internal sealed record LiveMakerOperation(byte Opcode, string Result, byte? Function, int Offset, IReadOnlyList<LiveMakerOperand> Operands);
internal sealed record LiveMakerGlyph(byte Kind, int Offset, string? Value, byte? Mode);

internal sealed record LiveMakerExpression(int Offset, IReadOnlyList<LiveMakerOperation> Operations)
{
    internal LiveMakerOperand? Value => Operations switch
    {
        [{ Opcode: 1, Result: "____arg", Operands: [var value] }] => value,
        [{ Opcode: 1, Result: "____0", Operands: [{ Kind: 1 or 3 or 4 } value] },
            { Opcode: 1, Result: "____arg", Operands: [{ Kind: 0, Text: "____0" }] }] => value,
        _ => null
    };

    internal LiveMakerOperand? Literal => Value is { Kind: 1 or 3 or 4 } value ? value : null;
}

internal sealed record LiveMakerReference(string Path, string Category, string Operation, int Offset,
    string? SupportingScriptId = null, IReadOnlyList<string>? AdditionalSupportingScriptIds = null, bool IsPageAudio = false);

internal sealed record LiveMakerEvent(string Name, IReadOnlyList<string> Arguments)
{
    internal static LiveMakerEvent? Parse(string? payload)
    {
        if (payload is not { Length: > 1 and <= 32768 } || payload[0] != '\x01') return null;
        string[] fields = payload[1..].Split("\r\n", StringSplitOptions.None);
        string name = fields[0];
        if (name.Length is < 1 or > 64 || !char.IsAsciiLetterUpper(name[0]) ||
            name.Any(c => !char.IsAsciiLetterUpper(c) && !char.IsAsciiDigit(c) && c != '_') ||
            fields.Length > 65 || fields.Skip(1).Any(field => field.Any(char.IsControl))) return null;
        return new(name, fields[1..]);
    }
}

internal static class LiveMakerCommands
{
    private const uint ScriptVersion = 116;
    private const byte TextIns = 0x14;
    private const int CommandHeaderWidth = 11;
    private static readonly IReadOnlyDictionary<int, LiveMakerExpression> NoProperties = new Dictionary<int, LiveMakerExpression>();

    internal static LiveMakerScript Parse(ReadOnlySpan<byte> data, AssetRecord asset, CancellationToken token)
    {
        var reader = new Cursor(data);
        uint version = reader.UInt32();
        if (version != ScriptVersion)
            throw new InvalidDataException($"LSB 版本 {version} 尚未核验。");
        reader.Take(1); // Script flags
        uint kinds = reader.UInt32();
        uint maskWidth = reader.UInt32();
        if (kinds is 0 or > 256 || maskWidth == 0 || (long)kinds * maskWidth > reader.Remaining)
            throw new InvalidDataException("LSB 命令属性表边界无效。");

        var fields = new int[(int)kinds][];
        for (int opcode = 0; opcode < fields.Length; opcode++)
        {
            var mask = reader.Take((int)maskWidth);
            var properties = new List<int>();
            for (int i = 0; i < mask.Length; i++)
                for (int bit = 0; bit < 8; bit++)
                    if ((mask[i] & (1 << bit)) != 0)
                        properties.Add(i * 8 + bit + 1);
            fields[opcode] = properties.ToArray();
        }

        int count = reader.Count(CommandHeaderWidth);
        var commands = new List<LiveMakerCommand>(count);
        var lines = new List<DialogueLine>();
        int blocks = 0;
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var command = ReadCommand(ref reader, fields, asset.Id, lines, token);
            commands.Add(command);
            if (command.Opcode == TextIns) blocks++;
        }
        reader.RequireEnd();
        return new(asset, commands, lines, blocks);
    }

    private static LiveMakerCommand ReadCommand(ref Cursor reader, int[][] fields, string scriptId,
        List<DialogueLine> lines, CancellationToken token)
    {
        int offset = reader.Position;
        byte opcode = reader.Byte();
        if (opcode >= fields.Length)
            throw new InvalidDataException($"LSB 命令 0x{opcode:X2} 在属性表之外（0x{offset:X}）。");
        int indent = unchecked((int)reader.UInt32());
        byte mute = reader.Byte();
        byte notUpdate = reader.Byte();
        uint line = reader.UInt32();
        if (indent < 0 || mute > 1 || notUpdate > 1 || line > int.MaxValue)
            throw new InvalidDataException($"LSB 命令头无效（0x{offset:X}）。");

        IReadOnlyDictionary<int, LiveMakerExpression> properties = NoProperties;
        IReadOnlyList<LiveMakerExpression> arguments = [];
        IReadOnlyList<LiveMakerGlyph> glyphs = [];
        IReadOnlyList<DialogueLine> fragments = [];
        string? name = null;
        int? destination = null;
        byte? variableType = null, variableScope = null;
        string? resultVariable = null;
        switch (opcode)
        {
            case 0x02 or 0x16 or 0x2D or 0x2E or 0x2F or 0x3D or 0x3E or 0x3F:
                break; // Else, ClrHist, Terminate, DoEvent, ClrRead, IFDEF, IFNDEF, ENDIF
            case 0x00 or 0x01 or 0x06 or 0x0E or 0x13 or 0x1A or 0x1C or 0x20 or 0x27 or 0x37:
                arguments = ReadExpressions(ref reader, 1);
                break;
            case 0x03 or 0x10: // Label, VarDel
                name = reader.Text();
                break;
            case 0x1B: // Comment
                reader.Sized();
                break;
            case 0x04: // Jump
            case 0x05: // Call
                name = reader.Text();
                uint target = reader.UInt32();
                destination = target <= int.MaxValue ? (int)target : null;
                if (opcode == 0x05) resultVariable = reader.Text();
                arguments = ReadExpressions(ref reader, 1); // Condition
                if (opcode == 0x05) ReadExpressionArray(ref reader);
                break;
            case >= 0x08 and <= 0x0C:
            case 0x17 or 0x18 or 0x19 or 0x1E or 0x24 or 0x25 or 0x2A or 0x2B or 0x2C or 0x38:
            case >= 0x30 and <= 0x36:
                var byId = new Dictionary<int, LiveMakerExpression>();
                foreach (int field in fields[opcode])
                    byId.Add(field, ReadExpression(ref reader));
                properties = byId;
                break;
            case 0x0D: // Flip
                ReadExpressions(ref reader, 4);
                ReadExpressionArray(ref reader);
                ReadExpressions(ref reader, 5);
                break;
            case 0x0F: // VarNew
                name = reader.Text();
                variableType = reader.Byte();
                arguments = ReadExpressions(ref reader, 1);
                variableScope = reader.Byte();
                break;
            case 0x11: // GetProp
                arguments = ReadExpressions(ref reader, 2);
                name = reader.Text();
                break;
            case 0x07 or 0x12: // Wait, SetProp
                arguments = ReadExpressions(ref reader, 3);
                break;
            case TextIns:
                int bodyOffset = reader.Position + sizeof(uint);
                int firstFragment = lines.Count;
                glyphs = ReadText(reader.Sized(), bodyOffset, scriptId, (int)line, mute != 0, lines, token);
                fragments = lines.GetRange(firstFragment, lines.Count - firstFragment);
                arguments = ReadExpressions(ref reader, 4); // Target, Hist, Wait, StopEvent
                break;
            case 0x15: // MovieStop
                arguments = ReadExpressions(ref reader, 4);
                break;
            case 0x1D: // CallHist
                arguments = ReadExpressions(ref reader, 5);
                break;
            case 0x1F or 0x21 or 0x22 or 0x23: // While, WhileLoop, Break, Continue
                arguments = ReadExpressions(ref reader, 1);
                reader.Take(4);
                break;
            case 0x26: // GameSave
                ReadExpressions(ref reader, 1);
                reader.Sized();
                reader.Take(4);
                ReadExpressions(ref reader, 1);
                break;
            case 0x28 or 0x29: // PCReset, Reset
                reader.Sized();
                reader.Take(5);
                break;
            case 0x39: // PropMotion
                arguments = ReadExpressions(ref reader, 7);
                break;
            case 0x3A: // FormatHist
                arguments = ReadExpressions(ref reader, 2);
                break;
            case 0x3B or 0x3C: // SaveCabinet, LoadCabinet
                ReadExpressions(ref reader, fields[opcode].Length + 1);
                ReadExpressionArray(ref reader);
                break;
            default:
                throw new InvalidDataException($"尚未核验 LSB 命令 0x{opcode:X2}。");
        }
        return new(opcode, offset, (int)line, indent, mute != 0, notUpdate != 0, name, destination,
            properties, arguments, glyphs, fragments, variableType, variableScope, resultVariable);
    }

    private static void ReadExpressionArray(ref Cursor reader)
    {
        int count = reader.Count(sizeof(uint));
        for (int i = 0; i < count; i++) ReadExpression(ref reader);
    }

    private static LiveMakerExpression[] ReadExpressions(ref Cursor reader, int count)
    {
        var expressions = new LiveMakerExpression[count];
        for (int i = 0; i < count; i++)
            expressions[i] = ReadExpression(ref reader);
        return expressions;
    }

    private static LiveMakerExpression ReadExpression(ref Cursor reader)
    {
        int offset = reader.Position;
        var operations = new LiveMakerOperation[reader.Count(9)];
        for (int i = 0; i < operations.Length; i++)
        {
            int opOffset = reader.Position;
            byte opcode = reader.Byte();
            if (opcode > 0x14)
                throw new InvalidDataException($"尚未核验 LSB 表达式操作 0x{opcode:X2}。");
            string result = reader.Text();
            var operands = new LiveMakerOperand[reader.Count(2)];
            byte? function = opcode == 0x0B ? reader.Byte() : null;
            for (int j = 0; j < operands.Length; j++)
            {
                int at = reader.Position;
                byte kind = reader.Byte();
                operands[j] = kind switch
                {
                    0 or 4 => new(kind, reader.Text(), null, at),
                    1 => new(kind, null, unchecked((int)reader.UInt32()), at),
                    2 => FloatOperand(ref reader, at),
                    3 => new(kind, null, reader.Byte(), at),
                    _ => throw new InvalidDataException($"尚未核验 LSB 操作数类型 0x{kind:X2}。"),
                };
            }
            operations[i] = new(opcode, result, function, opOffset, operands);
        }
        return new(offset, operations);
    }

    private static LiveMakerOperand FloatOperand(ref Cursor reader, int offset)
    {
        reader.Take(10);
        return new(2, null, null, offset);
    }

    private static List<LiveMakerGlyph> ReadText(ReadOnlySpan<byte> payload, int payloadOffset, string scriptId, int sourceLine,
        bool muted, List<DialogueLine> lines, CancellationToken token)
    {
        var reader = new Cursor(payload);
        if (!reader.Take(9).SequenceEqual("TpWord102"u8))
            throw new InvalidDataException($"尚未核验此 TpWord 版本（0x{payloadOffset:X}）。");

        int styles = reader.Count(38);
        for (int i = 0; i < styles; i++)
        {
            reader.Take(22);
            reader.Sized();
            reader.Sized(); // Ruby
            reader.Take(8);
        }
        var controls = new List<LiveMakerGlyph>();
        var text = new StringBuilder();
        int fragmentOffset = 0;
        Span<byte> cp932 = stackalloc byte[2];
        int glyphs = reader.Count(1);
        for (int i = 0; i < glyphs; i++)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            int offset = payloadOffset + reader.Position;
            byte glyph = reader.Byte();
            string? value = null;
            byte? mode = null;
            switch (glyph)
            {
                case 0x01:
                    if (text.Length == 0) fragmentOffset = offset;
                    reader.Sized(); // Link name
                    reader.Take(4); // Text speed
                    BinaryPrimitives.WriteUInt16BigEndian(cp932, reader.UInt16());
                    string character = DataJson.Japanese.GetString(cp932[(cp932[0] == 0 ? 1 : 0)..]);
                    if (character.Length != 1)
                        throw new InvalidDataException($"TpWord 字符无效（0x{offset:X}）。");
                    text.Append(character);
                    reader.Take(4); // Style index
                    continue;
                case 0x02:
                    mode = reader.Byte();
                    break;
                case 0x03:
                    mode = reader.Byte();
                    if (mode == 0)
                    {
                        if (text.Length > 0) text.Append('\n');
                        continue;
                    }
                    if (mode > 3) throw new InvalidDataException($"TpWord 换行类型无效（0x{offset:X}）。");
                    break;
                case 0x04 or 0x05:
                    break;
                case 0x06:
                    value = reader.Text();
                    break;
                case 0x07 or 0x0A:
                    reader.Take(8);
                    reader.Sized(); // Link name
                    value = reader.Text();
                    break;
                case 0x09:
                    reader.Sized(); // Link name
                    reader.Take(4); // Text speed
                    value = reader.Text();
                    mode = reader.Byte();
                    break;
                default:
                    throw new InvalidDataException($"尚未核验 TpWord 字形 0x{glyph:X2}（0x{offset:X}）。");
            }
            controls.Add(new(glyph, offset, value, mode));
            Flush();
        }
        reader.RequireEnd();
        Flush();
        return controls;

        void Flush()
        {
            if (text.Length == 0) return;
            if (!muted)
            {
                string fragment = text.ToString().TrimEnd('\n');
                if (!string.IsNullOrWhiteSpace(fragment))
                    lines.Add(new DialogueLine
                    {
                        Id = $"{scriptId}#{fragmentOffset:X8}", SourceScript = scriptId, SourceLine = sourceLine,
                        ScriptOffset = fragmentOffset, TextId = lines.Count + 1, Original = fragment,
                        SourceScope = "LiveMaker LSB / TextIns", Kind = "script-text", VoiceStatus = "no-direct-reference"
                    });
            }
            text.Clear();
        }
    }

    private ref struct Cursor
    {
        private readonly ReadOnlySpan<byte> bytes;
        internal Cursor(ReadOnlySpan<byte> bytes) => this.bytes = bytes;

        internal int Position { get; private set; }
        internal int Remaining => bytes.Length - Position;

        internal ReadOnlySpan<byte> Take(int size)
        {
            if (size < 0 || size > Remaining)
                throw new InvalidDataException($"LSB 记录越出所在区段（相对偏移 0x{Position:X}）。");
            ReadOnlySpan<byte> selected = bytes.Slice(Position, size);
            Position += size;
            return selected;
        }

        internal byte Byte() => Take(1)[0];
        internal ushort UInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        internal uint UInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        internal ReadOnlySpan<byte> Sized() => Take(Count(1));
        internal string Text() => DataJson.Japanese.GetString(Sized());

        internal int Count(int minimumBytes)
        {
            uint value = UInt32();
            if (value > Remaining / minimumBytes)
                throw new InvalidDataException($"LSB 计数越出所在区段（相对偏移 0x{Position - sizeof(uint):X}）。");
            return (int)value;
        }

        internal void RequireEnd()
        {
            if (Remaining != 0)
                throw new InvalidDataException($"LSB 声明记录结束后有 {Remaining} 个未识别字节。");
        }
    }
}

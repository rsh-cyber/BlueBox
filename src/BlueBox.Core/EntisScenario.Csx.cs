using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static partial class EntisScenario
{
    private const byte Load = 0x02, Enter = 0x04, Leave = 0x05, Call = 0x08, Return = 0x09, Free = 0x01;
    private const byte Immediate = 0, Auto = 5, StringValue = 6, IntegerValue = 4;

    private readonly record struct CsxCall(string? Name, int Offset, string? FirstPushed, string? SecondPushed);
    private sealed record CsxDialogue(string Section, string Text, string Speaker, string? Voice, int Talk, int Mess);

    // CSXTool documents v1 record framing and operand encodings. The documented CUFF/CUBE/SPHERE dialect
    // pushes the speaker before the voice for Talk(voice, name), then displays adjacent Mess literals.
    private static void ReadCsx(StaticScenarioContext context, StaticScenarioSource source)
    {
        var (image, table) = CsxSections(source.Data);
        var functions = CsxFunctions(source.Data.AsSpan(table), image.Length, context.Token);
        var scopes = functions.Keys.Order().ToArray();
        var records = new List<CsxDialogue>();
        bool unresolved = false;
        int imageStart = image.Offset;
        for (int i = 0; i < scopes.Length; i++)
        {
            context.Token.ThrowIfCancellationRequested();
            int start = scopes[i], finish = i + 1 < scopes.Length ? scopes[i + 1] : image.Length;
            try
            {
                var confirmed = CsxFunction(source.Data.AsSpan(imageStart + start, finish - start), imageStart + start,
                    functions[start], context.Token);
                if (confirmed.Count > 100_000 - records.Count)
                    throw new InvalidDataException("CSX 对话记录超过静态读取范围。");
                records.AddRange(confirmed);
            }
            catch (Exception error) when (error is InvalidDataException or DecoderFallbackException)
            {
                unresolved = true;
            }
        }
        if (records.Count == 0) throw new InvalidDataException("CSX 未找到可验证的直线 Talk/Mess 场景记录。");
        if (unresolved) context.Pending(source.Member + " · CSX 部分函数含复杂或未知指令，待核。");

        foreach (var record in records)
        {
            context.Token.ThrowIfCancellationRequested();
            var line = context.AddLine(source, record.Text, record.Speaker, record.Mess, 0, record.Section,
                "Cotopha CSX Talk/Mess");
            if (record.Voice == "") continue;
            if (record.Voice is { } voice && StaticScenarioFiles.Member(voice) != null &&
                voice.AsSpan().IndexOfAny("$%{}[]") < 0 &&
                Path.GetExtension(voice).ToLowerInvariant() is ".mio" or ".wav" or ".ogg")
            {
                context.Use(source, voice, "语音", "Cotopha Talk", record.Talk, line);
            }
            else
            {
                line.VoiceStatus = record.Voice == null ? "dynamic-reference" : "missing-reference";
                context.Pending(source.Member + $" · Cotopha Talk @0x{record.Talk:X} 的语音参数没有可核验的字面路径。");
            }
        }
    }

    private static ((int Offset, int Length) Image, Range Functions) CsxSections(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 64 || !bytes.StartsWith("Entis\x1a\0\0"u8) ||
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..16]) != uint.MaxValue ||
            !bytes[16..56].StartsWith("Cotopha Image file"u8) || bytes[34..56].ContainsAnyExcept((byte)0) ||
            BinaryPrimitives.ReadInt64LittleEndian(bytes[56..64]) != bytes.Length - 64)
            throw new InvalidDataException("CSX 文件头或声明的长度不符。");

        (int Offset, int Length) image = default;
        Range? functions = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int at = 64; at < bytes.Length;)
        {
            if (at > bytes.Length - 16) throw new InvalidDataException("CSX 区段头不完整。");
            string name = Encoding.ASCII.GetString(bytes.Slice(at, 8));
            long size = BinaryPrimitives.ReadInt64LittleEndian(bytes[(at + 8)..]);
            int start = at + 16;
            if (size < 0 || size > bytes.Length - start || !seen.Add(name))
                throw new InvalidDataException("CSX 区段重复或超出声明范围。");
            int end = start + (int)size;
            switch (name)
            {
                case "image   ": image = (start, (int)size); break;
                case "function": functions = start..end; break;
                case "header  ": case "global  ": case "data    ": case "linkinf ": break;
                default: throw new InvalidDataException("CSX 区段或常量池版本待核。");
            }
            at = end;
        }
        if (image.Length == 0 || functions is not { } table)
            throw new InvalidDataException("CSX 缺少非空的图像区段或函数目录。");
        return (image, table);
    }

    private static Dictionary<int, string?> CsxFunctions(ReadOnlySpan<byte> bytes, int imageLength, CancellationToken token)
    {
        var reader = new CsxCursor(bytes);
        var functions = new Dictionary<int, string?>();
        for (int table = 0; table < 2; table++)
        {
            int count = reader.Count(100_000);
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                functions.TryAdd(reader.Address(imageLength), null);
            }
        }
        int names = reader.Count(100_000);
        for (int i = 0; i < names; i++)
        {
            token.ThrowIfCancellationRequested();
            int address = reader.Address(imageLength);
            string name = reader.Text(256);
            if (name.Length == 0 || name.Any(char.IsControl) || functions.GetValueOrDefault(address) != null)
                throw new InvalidDataException("CSX 函数名称无效或地址存在歧义。");
            functions[address] = name;
        }
        if (!reader.End || !functions.ContainsKey(0)) throw new InvalidDataException("CSX 函数目录边界不符。");
        return functions;
    }

    private static List<CsxDialogue> CsxFunction(ReadOnlySpan<byte> bytes, int start, string? named, CancellationToken token)
    {
        var reader = new CsxCursor(bytes);
        if (!reader.Take(Enter)) throw new InvalidDataException("CSX 函数入口指令不符。");
        string section = reader.Text(256);
        if (section.Length == 0 || section.Any(char.IsControl) || named != null && section != named)
            throw new InvalidDataException("CSX 函数名称与目录不符。");
        int count = reader.Count(64);
        for (int i = 0; i < count; i++)
        {
            byte type = reader.Byte();
            if (type > 7) throw new InvalidDataException("CSX 函数参数类型待核。");
            if (type == 0) reader.Text(256);
            reader.Text(256);
        }

        var calls = new List<CsxCall>();
        var args = new List<string?>(8);
        while (!reader.End)
        {
            token.ThrowIfCancellationRequested();
            bool leaving = reader.Take(Leave);
            if (reader.Take(Return))
            {
                reader.Byte();
                if (!reader.End) throw new InvalidDataException("CSX 函数在返回后仍有未核验的指令。");
                return CsxMessages(calls, section, token);
            }
            if (leaving || calls.Count >= 100_000) break;

            args.Clear();
            while (reader.Take(Load))
            {
                if (args.Count == 32) throw new InvalidDataException("CSX 调用的操作数超出范围。");
                byte scope = reader.Byte(), type = reader.Byte();
                if (scope > Auto || type is not (StringValue or IntegerValue))
                    throw new InvalidDataException("CSX 操作数类型待核。");
                if (type == StringValue)
                {
                    string text = reader.Text(MaxTextLength);
                    args.Add(scope == Immediate ? text : null);
                }
                else
                {
                    reader.Int32();
                    args.Add(null);
                }
            }
            int offset = start + reader.Position;
            if (!reader.Take(Call)) break;
            byte target = reader.Byte();
            if (target is not (2 or 3 or Auto) || reader.Int32() != args.Count) break;
            string name = reader.Text(256);
            if (!reader.Take(Free)) break;
            calls.Add((target, name, args.Count) switch
            {
                (Auto, "Talk", 2) => new("Talk", offset, args[0], args[1]),
                (Auto, "Mess", 1) => new("Mess", offset, args[0], null),
                _ => default,
            });
        }
        throw new InvalidDataException("CSX 函数包含复杂流程或未支持的指令。");
    }

    private static List<CsxDialogue> CsxMessages(List<CsxCall> calls, string section, CancellationToken token)
    {
        var records = new List<CsxDialogue>();
        for (int i = 0; i + 1 < calls.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var talk = calls[i];
            var mess = calls[i + 1];
            if (talk.Name != "Talk" || talk.FirstPushed is not { } speaker || speaker.Any(char.IsControl) || !IsMessage(mess)) continue;
            int firstMess = mess.Offset;
            var text = new StringBuilder();
            do
            {
                if (mess.FirstPushed!.Length > MaxTextLength - text.Length)
                    throw new InvalidDataException("CSX 对话文本超过静态读取范围。");
                text.Append(mess.FirstPushed);
                i++;
            } while (i + 1 < calls.Count && IsMessage(mess = calls[i + 1]));
            records.Add(new(section, text.ToString().Replace('／', '\n'), speaker, talk.SecondPushed, talk.Offset, firstMess));
        }
        return records;
    }

    private static bool IsMessage(CsxCall call) => call.Name == "Mess" && call.FirstPushed is { Length: > 0 } text &&
        !text.StartsWith('@') && !text.Contains('\0') && !string.IsNullOrWhiteSpace(text);

    private ref struct CsxCursor
    {
        private readonly ReadOnlySpan<byte> bytes;

        internal CsxCursor(ReadOnlySpan<byte> bytes) => this.bytes = bytes;

        internal int Position { get; private set; }
        internal readonly bool End => Position == bytes.Length;
        internal byte Byte() => Read(1)[0];
        internal int Int32() => BinaryPrimitives.ReadInt32LittleEndian(Read(4));

        internal bool Take(byte opcode)
        {
            if (End || bytes[Position] != opcode) return false;
            Position++;
            return true;
        }

        internal int Count(int limit)
        {
            int count = Int32();
            if (count < 0 || count > limit) throw new InvalidDataException("CSX 记录数量超出范围。");
            return count;
        }

        internal int Address(int size)
        {
            int address = Int32();
            if (address < 0 || address >= size) throw new InvalidDataException("CSX 函数地址超出图像区段。");
            return address;
        }

        internal string Text(int max) => Utf16Le.GetString(Read(2 * Count(max)));

        private ReadOnlySpan<byte> Read(int count)
        {
            if (count > bytes.Length - Position) throw new InvalidDataException("CSX 记录长度超出区段。");
            var result = bytes.Slice(Position, count);
            Position += count;
            return result;
        }
    }
}

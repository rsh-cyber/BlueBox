using System.Buffers.Binary;

namespace BlueBox.Core;

internal enum SiglusEventKind { Boundary, SourceLine, Name, Text, Voice, DynamicVoice, MessageBlock, WindowVoice, WindowText }

internal readonly record struct SiglusSceneEvent(SiglusEventKind Kind, int Offset, int Value = -1, int Character = -1,
    int Command = -1, int ReadFlag = -1);

internal static class SiglusBytecode
{
    // Binary layouts and the read-flag suffix of print, KOE and selection commands.
    // https://github.com/Jirehlov/SiglusSceneScriptUtility/blob/main/src/siglus_ssu/disam.py
    private enum Op : byte
    {
        None = 0, Line = 1, Push = 2, Pop = 3, Copy = 4, Property = 5, CopyElement = 6,
        DeclareProperty = 7, ElementPoint = 8, Arguments = 9, Goto = 16, GotoTrue = 17,
        GotoFalse = 18, Gosub = 19, GosubString = 20, Return = 21, End = 22, Assign = 32,
        Unary = 33, Binary = 34, Command = 48, Text = 49, Name = 50, SelectStart = 51, SelectEnd = 52,
    }

    private const int Integer = 10, String = 20, Void = 0, ListForm = -1, MaxDepth = 128, MaxStack = 8192;
    private const int MaxEvents = 1_000_000;
    private readonly record struct Operand(int Form, int Value, int Offset, bool Literal);
    private readonly record struct Element(int Position, int Offset);
    private readonly record struct ArgumentLayout(int Count, int Leaves, bool AllIntegers, bool SingleString);

    internal static bool TryRead(ReadOnlySpan<byte> code, int[] labels, int[] zLabels, int[] commandLabels,
        int[] readFlags, int slots, bool flaglessGlobalKoe, out List<SiglusSceneEvent> events, out string diagnostic)
    {
        var reader = new Reader(code, labels, readFlags, slots, flaglessGlobalKoe);
        events = [];
        diagnostic = "编译场景控制流目标不在字节码范围内。";
        foreach (int target in labels.Concat(zLabels).Concat(commandLabels))
        {
            if ((uint)target >= (uint)code.Length) return false;
            reader.Boundaries[target] = 1;
        }

        try
        {
            reader.Read(events);
            diagnostic = "";
            return true;
        }
        catch (InvalidDataException error)
        {
            events.Clear();
            diagnostic = error.Message;
            return false;
        }
    }

    private ref struct Reader
    {
        internal readonly byte[] Boundaries;
        private readonly ReadOnlySpan<byte> code;
        private readonly int[] labels;
        private readonly int[] readFlags;
        private readonly int slots;
        private readonly bool flaglessGlobalKoe;
        private readonly List<Operand> stack = [];
        private readonly List<Element> elements = [];
        private int at, nextRead, line = -1, previous = -1, blockStart;

        internal Reader(ReadOnlySpan<byte> code, int[] labels, int[] readFlags, int slots, bool flaglessGlobalKoe)
        {
            this.code = code;
            this.labels = labels;
            this.readFlags = readFlags;
            this.slots = slots;
            this.flaglessGlobalKoe = flaglessGlobalKoe;
            Boundaries = new byte[code.Length];
        }

        internal void Read(List<SiglusSceneEvent> events)
        {
            while (at < code.Length)
            {
                int offset = at;
                if (Boundaries[offset] == 1)
                {
                    Boundaries[offset] = 2;
                    events.Add(new(SiglusEventKind.Boundary, offset));
                    blockStart = offset;
                }
                switch ((Op)code[at++])
                {
                    case Op.None: break;
                    case Op.Line:
                        int source = ReadInt();
                        if (source < 0) throw Invalid("源行号无效", offset);
                        if (source != line) events.Add(new(SiglusEventKind.SourceLine, offset, source));
                        line = source;
                        break;
                    case Op.Push:
                        int form = ReadInt(), value = ReadInt();
                        if (form == String && (uint)value >= (uint)slots) throw Invalid("字符串槽位越界", offset);
                        stack.Add(new(form, value, offset, true));
                        break;
                    case Op.Pop:
                        if (ReadInt() != Void) Pop(1);
                        break;
                    case Op.Copy:
                        int copiedForm = ReadInt();
                        if (stack.Count > 0 && stack[^1].Form == copiedForm)
                            stack.Add(stack[^1] with { Offset = offset, Literal = false });
                        break;
                    case Op.Property:
                        Collapse(-1);
                        break;
                    case Op.CopyElement:
                        if (elements.Count > 0)
                        {
                            int previousStart = elements[^1].Position;
                            var values = stack.GetRange(previousStart, stack.Count - previousStart);
                            elements.Add(new(stack.Count, offset));
                            stack.AddRange(values);
                        }
                        break;
                    case Op.DeclareProperty:
                        int declaration = ReadInt();
                        _ = ReadInt();
                        if (declaration is 11 or 21) Pop(1);
                        break;
                    case Op.ElementPoint:
                        elements.Add(new(stack.Count, offset));
                        break;
                    case Op.Arguments:
                        stack.Clear();
                        elements.Clear();
                        Close(offset, events);
                        break;
                    case Op.Goto:
                    case Op.GotoTrue:
                    case Op.GotoFalse:
                        if ((Op)code[offset] != Op.Goto) Pop(1);
                        ReadLabel(offset);
                        Close(offset, events);
                        break;
                    case Op.Gosub:
                    case Op.GosubString:
                        ReadLabel(offset);
                        Pop(ReadLayout().Leaves);
                        stack.Add(new((Op)code[offset] == Op.Gosub ? Integer : String, -1, offset, false));
                        Close(offset, events);
                        break;
                    case Op.Return:
                        _ = ReadLayout();
                        stack.Clear();
                        elements.Clear();
                        Close(offset, events);
                        break;
                    case Op.End:
                        if (at != code.Length || nextRead != readFlags.Length || Array.IndexOf(Boundaries, (byte)1) >= 0)
                            throw Invalid("字节码、读档标记或控制流表未完整消费", offset);
                        return;
                    case Op.Assign:
                        Skip(12);
                        Collapse(Void);
                        Close(offset, events);
                        break;
                    case Op.Unary:
                        int unary = ReadInt();
                        Skip(1);
                        Pop(1);
                        stack.Add(new(unary, -1, offset, false));
                        break;
                    case Op.Binary:
                        int left = ReadInt();
                        _ = ReadInt();
                        Skip(1);
                        Pop(2);
                        stack.Add(new(left, -1, offset, false));
                        break;
                    case Op.Command:
                        ReadCommand(offset, events);
                        break;
                    case Op.Text:
                        int flag = ReadFlag(offset);
                        events.Add(new(SiglusEventKind.Text, offset, LiteralString(offset), ReadFlag: flag));
                        Pop(1);
                        break;
                    case Op.Name:
                        events.Add(new(SiglusEventKind.Name, offset, LiteralString(offset)));
                        Pop(1);
                        break;
                    case Op.SelectStart:
                    case Op.SelectEnd:
                        Close(offset, events);
                        break;
                    default: throw Invalid("未知字节码 0x" + code[offset].ToString("X2"), offset);
                }
                if (events.Count > MaxEvents || stack.Count > MaxStack || elements.Count > MaxStack)
                    throw Invalid("字节码静态分析超出范围", offset);
                previous = offset;
            }
            throw Invalid("字节码缺少结束指令", at);
        }

        private void ReadCommand(int offset, List<SiglusSceneEvent> events)
        {
            int overload = ReadInt();
            var layout = ReadLayout();
            int named = ReadInt();
            if (named < 0 || named > layout.Count || named > (code.Length - at) / 4)
                throw Invalid("命名参数表越界", offset);
            int firstName = named == 1 ? ReadInt() : -1;
            if (named != 1) Skip(4 * named);
            int result = ReadInt();
            int argumentStart = stack.Count - layout.Leaves;
            int point = elements.Count - 1;
            while (point >= 0 && elements[point].Position >= argumentStart) point--;
            int start = point < 0 ? -1 : elements[point].Position;
            int command = start < 0 ? -1 : Receiver(start, argumentStart);
            bool global = argumentStart - start == 1 && command >= 0;
            bool window = !global && command >= 0;
            bool voice = global && command is 18 or 90 or 91 || window && command is 9 or 26 or 27;
            bool voiceSignature = voice && layout.AllIntegers && overload is 0 or 1 &&
                layout.Count == overload + 1 + named && (named == 0 || global && command == 18 && firstName == 0) &&
                result == ((global && command == 91 || window && command == 27) ? Integer : Void);
            bool flagCommand = voiceSignature && !(flaglessGlobalKoe && global && command == 18) ||
                global && (command is 19 or 76 or 77 or 100 or 101 or 102 or 127 or 157 && result == Integer ||
                    command == 12 && result == Void && layout.Count == 1) ||
                window && (command is 5 or 50 or 51 or 52 && result == Integer ||
                    command == 4 && result == Void && layout.Count == 1);
            int flag = flagCommand ? ReadFlag(offset) : -1;
            bool display = layout.SingleString && (global && command == 12 || window && command == 4) && flag >= 0 &&
                IsLiteralCall(point, offset) && stack[argumentStart].Form == String;

            if (window)
            {
                // Receiver-specific windows possess independent message/sound state.
                // Keep their text, but require a proven receiver history before attaching a voice or name.
                Close(offset, events);
                if (voiceSignature) events.Add(new(SiglusEventKind.WindowVoice, offset));
                if (display) events.Add(new(SiglusEventKind.WindowText, offset, stack[argumentStart].Value, ReadFlag: flag));
            }
            else if (voiceSignature)
            {
                int id = stack[argumentStart].Value;
                int chara = overload == 1 ? stack[argumentStart + 1].Value : -1;
                bool exact = id >= 0 && IsLiteralCall(point, offset) &&
                    stack[argumentStart].Form == Integer && (overload == 0 || stack[argumentStart + 1].Form == Integer);
                events.Add(new(exact ? SiglusEventKind.Voice : SiglusEventKind.DynamicVoice, offset, exact ? id : -1,
                    exact ? chara : -1, command, flag));
            }
            else if (global && command == 84 && layout.Count == 0 && result == Void &&
                IsLiteralCall(point, offset))
                events.Add(new(SiglusEventKind.MessageBlock, offset));
            else if (display)
                events.Add(new(SiglusEventKind.Text, offset, stack[argumentStart].Value, ReadFlag: flag));
            else Close(offset, events);

            if (point >= 0) Collapse(result, point);
            else
            {
                Pop(Math.Max(0, layout.Leaves));
                if (result != Void) stack.Add(new(result, -1, offset, false));
            }
        }

        private int Receiver(int start, int end)
        {
            if (end <= start) return -1;
            if (end == start + 1) return ConstantInt(start) ?? -1;

            // stage/front/back.mwnd[index] and stage[index].mwnd[index].
            int? first = ConstantInt(start);
            int property = first is 37 or 38 && end - start == 5 ? start + 1 :
                first == 49 && end - start == 7 && ConstantInt(start + 1) == -1 ? start + 3 : -1;
            return property >= 0 && ConstantInt(property) == 3 && ConstantInt(property + 1) == -1
                ? ConstantInt(end - 1) ?? -1 : -1;
        }

        private int? ConstantInt(int index) => stack[index] is { Literal: true, Form: Integer } atom ? atom.Value : null;

        private bool IsLiteralCall(int point, int offset)
        {
            Element element = elements[point];
            if (element.Offset < blockStart || offset != element.Offset + 1 + 9 * (stack.Count - element.Position)) return false;
            for (int i = element.Position; i < stack.Count; i++)
                if (!stack[i].Literal || stack[i].Offset != element.Offset + 1 + 9 * (i - element.Position)) return false;
            return true;
        }

        private int LiteralString(int offset) => stack.Count > 0 && stack[^1] is { Form: String, Literal: true } literal &&
            literal.Offset == previous && literal.Offset >= blockStart && literal.Offset + 9 == offset ? literal.Value : -1;

        private void Close(int offset, List<SiglusSceneEvent> events)
        {
            events.Add(new(SiglusEventKind.Boundary, offset));
            blockStart = at;
        }

        private void Pop(int count)
        {
            int target = Math.Max(0, stack.Count - count);
            if (target < stack.Count) stack.RemoveRange(target, stack.Count - target);
            while (elements.Count > 0 && elements[^1].Position > target) elements.RemoveAt(elements.Count - 1);
        }

        private void Collapse(int result, int point = -1)
        {
            if (point < 0) point = elements.Count - 1;
            if (point >= 0)
            {
                int start = elements[point].Position;
                elements.RemoveRange(point, elements.Count - point);
                stack.RemoveRange(start, stack.Count - start);
            }
            else Pop(1);
            if (result != Void) stack.Add(new(result, -1, at, false));
        }

        private ArgumentLayout ReadLayout(int depth = 0)
        {
            int count = ReadInt(), leaves = 0;
            if (count < 0 || count > (code.Length - at) / 4 || depth > MaxDepth)
                throw Invalid("参数布局越界", at);
            bool integers = true, singleString = false;
            for (int i = 0; i < count; i++)
            {
                int form = ReadInt();
                integers &= form == Integer;
                singleString = count == 1 && form == String;
                leaves += form == ListForm ? ReadLayout(depth + 1).Leaves : 1;
            }
            return new(count, leaves, integers, singleString);
        }

        private int ReadFlag(int offset)
        {
            int flag = ReadInt();
            if (flag != nextRead || (uint)flag >= (uint)readFlags.Length || readFlags[flag] != line)
                throw Invalid("读档标记与源行表不一致", offset);
            nextRead++;
            return flag;
        }

        private void ReadLabel(int offset)
        {
            int label = ReadInt();
            if ((uint)label >= (uint)labels.Length) throw Invalid("跳转标签越界", offset);
        }

        private int ReadInt()
        {
            int start = at;
            Skip(4);
            return BinaryPrimitives.ReadInt32LittleEndian(code[start..]);
        }

        private void Skip(int count)
        {
            if ((uint)count > (uint)(code.Length - at)) throw Invalid("截断的字节码操作数", at);
            at += count;
        }

        private static InvalidDataException Invalid(string reason, int offset) => new(reason + $"（代码 0x{offset:X}）。");
    }
}

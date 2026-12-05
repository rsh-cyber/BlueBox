using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace BlueBox.Core;

internal sealed record RenpyScriptBlock(string Source, int Offset, int? Line);

internal static partial class RenpyCompiledScripts
{
    internal const int MaxContainerBytes = 32 * 1024 * 1024;
    private const int MaxCompressedBytes = 16 * 1024 * 1024;
    private const int MaxPickleBytes = 32 * 1024 * 1024;
    private const int MaxTextBytes = 2 * 1024 * 1024;
    private const int MaxOperations = 1_500_000;
    private const int MaxMemoEntries = 500_000;
    private const int MaxItems = 750_000;
    private const int MaxStack = 32_768;
    private const int MaxDepth = 128;
    private const int MaxBlocks = 16_384;
    private const int MaxSourceCharacters = 8 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static IReadOnlyList<RenpyScriptBlock> Read(byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Length > MaxContainerBytes) return [];
        try
        {
            return CollectSources(ReadPickle(bytes, Slots(bytes).First, token), token);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or DecoderFallbackException)
        {
            return [];
        }
    }

    private readonly record struct PackedSlot(int Number, int Start, int Length);

    private static object? ReadPickle(byte[] bytes, PackedSlot slot, CancellationToken token, bool scenario = false)
    {
        if (slot.Length is < 8 or > MaxCompressedBytes) throw Invalid();
        using var packed = new ExactZlibInput(bytes, slot.Start, slot.Length);
        using var zlib = new ZLibStream(packed, CompressionMode.Decompress);
        using var pickle = new MemoryStream();
        byte[] buffer = new byte[64 * 1024];
        int copied;
        while ((copied = zlib.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            if (copied > MaxPickleBytes - pickle.Length) throw Invalid();
            pickle.Write(buffer, 0, copied);
        }
        if (packed.Position != slot.Length) throw Invalid();
        return new PickleReader(pickle.GetBuffer(), (int)pickle.Length, token, scenario).Read();
    }

    private static (PackedSlot First, PackedSlot? Second) Slots(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> signature = "RENPY RPC2"u8;
        if (!bytes.StartsWith(signature)) return (new(1, 0, bytes.Length), null);

        int position = signature.Length;
        var slots = new Dictionary<uint, (int Start, int Length)>();
        while (bytes.Length - position >= 12 && slots.Count <= 32)
        {
            uint slot = BinaryPrimitives.ReadUInt32LittleEndian(bytes[position..]);
            uint start = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(position + 4)..]);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(position + 8)..]);
            position += 12;
            if (slot == 0)
            {
                if (start != 0 || length != 0 || !slots.TryGetValue(1, out var result)) throw Invalid();
                int end = position;
                foreach (var part in slots.Values.OrderBy(part => part.Start))
                {
                    if (part.Start < end) throw Invalid();
                    end = part.Start + part.Length;
                }
                PackedSlot? transformed = slots.TryGetValue(2, out var second) ? new(2, second.Start, second.Length) : null;
                return (new(1, result.Start, result.Length), transformed);
            }
            if (start > bytes.Length || length == 0 || length > bytes.Length - start || slots.Count == 32 ||
                !slots.TryAdd(slot, ((int)start, (int)length))) throw Invalid();
        }
        throw Invalid();
    }

    // Feed the last four bytes individually to detect unused input in a buffered zlib read.
    private sealed class ExactZlibInput(byte[] bytes, int start, int length) : MemoryStream(bytes, start, length, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, ReadSize(count));
        public override int Read(Span<byte> buffer) => base.Read(buffer[..ReadSize(buffer.Length)]);

        private int ReadSize(int requested)
        {
            if (requested == 0) return 0;
            int remaining = (int)(Length - Position);
            if (remaining == 0) throw Invalid();
            return remaining <= 4 ? 1 : Math.Min(requested, remaining - 4);
        }
    }

    private static IReadOnlyList<RenpyScriptBlock> CollectSources(object? root, CancellationToken token)
    {
        if (root is not object?[] { Length: 2 } envelope || envelope[0] is not PickleMap metadata ||
            Field(metadata, "version") is not long version || version <= 0 || envelope[1] is not List<object?> statements)
            return [];

        var seen = new HashSet<(object Value, int BranchLength)>();
        var pending = new Queue<(object Value, int Depth, int BranchLength)>();
        var emitted = new HashSet<(int Offset, int? Line)>();
        var blocks = new List<RenpyScriptBlock>();
        int sourceCharacters = 0, visited = 0;
        Visit(statements, 0);
        while (pending.TryDequeue(out var entry))
        {
            if ((++visited & 1023) == 0) token.ThrowIfCancellationRequested();
            int depth = entry.Depth + 1;
            switch (entry.Value)
            {
                case Instance node:
                    if (IsPythonBlock(node.Identity) && node.Arguments.Length == 0 &&
                        Field(node.State, "code") is Instance code && ReadSource(code) is { } block &&
                        emitted.Add((block.Offset, block.Line)))
                    {
                        if (blocks.Count >= MaxBlocks || block.Source.Length > MaxSourceCharacters - sourceCharacters)
                            throw Invalid();
                        sourceCharacters += block.Source.Length;
                        blocks.Add(block);
                    }
                    var (field, branchLength) = ChildField(node.Identity);
                    if (field != null) Visit(Field(node.State, field), depth, branchLength);
                    if (node.Identity is { Module: "renpy.ast", Name: "UserStatement" })
                    {
                        Visit(Field(node.State, "code_block"), depth);
                        Visit(Field(node.State, "subparses"), depth);
                    }
                    break;
                case List<object?> items:
                    foreach (object? item in items)
                    {
                        if (entry.BranchLength == 0 && item is Instance) Visit(item, depth);
                        else if (entry.BranchLength != 0 && item is object?[] branch && branch.Length == entry.BranchLength)
                            Visit(branch[^1], depth);
                    }
                    break;
            }
        }
        token.ThrowIfCancellationRequested();
        return blocks.OrderBy(block => block.Offset).ThenBy(block => block.Line).ToArray();

        void Visit(object? value, int depth, int branchLength = 0)
        {
            if (value is not (Instance or List<object?>) || (branchLength != 0 && value is not List<object?>) ||
                !seen.Add((value, branchLength))) return;
            if (depth > MaxDepth) throw Invalid();
            pending.Enqueue((value, depth, branchLength));
        }
    }

    private static (string? Field, int BranchLength) ChildField(Global identity) => identity switch
    {
        { Module: "renpy.ast", Name: "Label" or "Init" or "While" or "Translate" or "TranslateBlock" or
            "TranslateEarlyBlock" or "UserStatement" } => ("block", 0),
        { Module: "renpy.ast", Name: "If" } => ("entries", 2),
        { Module: "renpy.ast", Name: "Menu" } => ("items", 3),
        { Module: "renpy.ast", Name: "Screen" } => ("screen", 0),
        { Module: "renpy.sl2.slast", Name: "SLIf" or "SLShowIf" } => ("entries", 2),
        { Module: "renpy.sl2.slast", Name: "SLBlock" or "SLDisplayable" or "SLFor" or "SLScreen" } => ("children", 0),
        { Module: "renpy.sl2.slast", Name: "SLUse" } or { Module: "renpy.lexer", Name: "SubParse" } => ("block", 0),
        _ => (null, 0)
    };

    private static bool IsPythonBlock(Global identity) => identity is
        { Module: "renpy.ast", Name: "Python" or "EarlyPython" or "TranslatePython" } or
        { Module: "renpy.sl2.slast", Name: "SLPython" };

    private static RenpyScriptBlock? ReadSource(Instance code, bool expressionMode = false)
    {
        if (code.Identity is not { Module: "renpy.ast", Name: "PyCode" } || code.Arguments.Length != 0 ||
            code.State is not object?[] { Length: >= 4 and <= 7 } state || state[0] is not 1L ||
            state[2] is not object?[] { Length: >= 2 and <= 4 } location ||
            state[3] is not Text mode || (expressionMode ? mode.Value != "eval" : mode.Value is not ("exec" or "hide")) ||
            (state.Length >= 5 && state[4] is not (2L or 3L)) ||
            (state.Length >= 6 && state[5] is not (long or null)) ||
            (state.Length == 7 && state[6] is not (long and >= 0))) return null;

        var source = state[1] as Text;
        int? line = SourceLine(location);
        if (state[1] is Instance expression && IsPyExpr(expression.Identity) && IsExpressionArguments(expression.Arguments) &&
            expression.Arguments is [Text expressionText, Text filename, long expressionLine, ..])
        {
            source = expressionText;
            if (line != expressionLine || location[0] is not Text file || file.Value != filename.Value) line = null;
        }
        if (source is not { HasSourceText: true }) return null;
        if (line > int.MaxValue - source.Value.Length) line = null;
        return new RenpyScriptBlock(source.Value, source.Offset, line);
    }

    private static int? SourceLine(object?[] location) =>
        location[0] is Text { Value.Length: > 0 and <= 4096 } file && file.Value[0] != '<' &&
        location[1] is long line and > 0 and <= int.MaxValue ? (int)line : null;

    private static bool IsPyExpr(Global identity) => identity is
        { Module: "renpy.ast" or "renpy.astsupport", Name: "PyExpr" };

    private static bool IsExpressionArguments(object?[] args) =>
        args is [Text, Text, long, ..] && args.Length <= 6 &&
        (args.Length < 4 || (args[3] is long version && (version & ~0x80L) is 2L or 3L)) &&
        (args.Length < 5 || args[4] is long or null) &&
        (args.Length < 6 || args[5] is long and >= 0);

    private static object? Field(object? state, string name)
    {
        var field = FieldEntry(state, name);
        return field.Count == 1 ? field.Value : null;
    }

    private static (int Count, object? Value) FieldEntry(object? state, string name)
    {
        if (state is PickleMap fields) return fields.Field(name);
        if (state is not object?[] maps || maps is not [PickleMap or null, PickleMap or null]) return default;
        var left = ((PickleMap?)maps[0])?.Field(name) ?? default;
        var right = ((PickleMap?)maps[1])?.Field(name) ?? default;
        return right.Count == 0 ? left : left.Count == 0 ? right : (2, null);
    }

    private static InvalidDataException Invalid() => new("Ren'Py compiled script data is malformed or exceeds the supported limits.");

    private sealed record Text(string Value, int Offset)
    {
        private bool? hasSourceText, isLatin1;
        internal bool HasSourceText => hasSourceText ??= !string.IsNullOrWhiteSpace(Value) && !Value.Contains('\0');
        internal bool IsLatin1 => isLatin1 ??= !Value.Any(c => c > byte.MaxValue);
    }
    private sealed record Global(string Module, string Name)
    {
        internal bool Engine => Module == "renpy" || Module.StartsWith("renpy.", StringComparison.Ordinal);
    }

    private sealed class Instance(Global identity, object?[] arguments, int offset)
    {
        internal Global Identity { get; } = identity;
        internal object?[] Arguments { get; } = arguments;
        internal int Offset { get; } = offset;
        internal bool Built { get; set; }
        internal object? State { get; set; }
    }

    private sealed class PickleMap(bool scenario)
    {
        private Dictionary<string, (int Count, object? Value)>? fields;
        internal int Count { get; private set; }

        internal (int Count, object? Value) Field(string name) =>
            fields != null && fields.TryGetValue(name, out var result) ? result : default;

        internal void Add(object? key, object? value)
        {
            Count++;
            string? name = key switch
            {
                Text text => text.Value,
                Instance expression when IsPyExpr(expression.Identity) && expression.Arguments is [Text text, ..] => text.Value,
                _ => null
            };
            if (name is not ("version" or "code" or "block" or "entries" or "items" or "screen" or "children" or
                    "code_block" or "subparses") && (!scenario || name is not ("filename" or "linenumber" or "name" or "hide" or
                    "language" or "identifier" or "alternate" or "who" or "what" or "with_" or "attributes" or "temporary_attributes" or
                    "interact" or "arguments" or "old" or "new" or "newloc" or "store" or "varname" or "line" or "translatable" or
                    "operator" or "index"))) return;
            fields ??= new(StringComparer.Ordinal);
            if (key is not Text || !fields.TryAdd(name, (1, value))) fields[name] = (2, null);
        }
    }

    private sealed record PickleSet(bool Mutable);

    // Pickle class references and object instructions are represented by inert records.
    private sealed class PickleReader(byte[] data, int end, CancellationToken token, bool scenario)
    {
        private static readonly object Opaque = new();
        private static readonly object Mark = new();
        private readonly List<object?> stack = [];
        private readonly Stack<int> markers = new();
        private readonly Dictionary<int, object?> memo = [];
        private int position, protocol, operations, itemCount, frameEnd = -1;

        internal object? Read()
        {
            if (Byte() != 0x80 || (protocol = Byte()) is < 2 or > 5) throw Invalid();
            while (position < end)
            {
                if ((++operations & 1023) == 0) token.ThrowIfCancellationRequested();
                if (operations > MaxOperations || stack.Count > MaxStack) throw Invalid();
                if (position == frameEnd) frameEnd = -1;
                int offset = position, opcode = Byte();
                switch (opcode)
                {
                    case 0x95: Frame(); break;
                    case '(':
                        if (markers.Count >= MaxDepth) throw Invalid();
                        markers.Push(stack.Count);
                        stack.Add(Mark);
                        break;
                    case 'N': stack.Add(null); break;
                    case 0x88: stack.Add(true); break;
                    case 0x89: stack.Add(false); break;
                    case 'J': stack.Add((long)Int32()); break;
                    case 'K': stack.Add((long)Byte()); break;
                    case 'M': stack.Add((long)BinaryPrimitives.ReadUInt16LittleEndian(Take(2))); break;
                    case 0x8a: PushLong(Byte()); break;
                    case 0x8b: PushLong(Int32()); break;
                    case 'G': Take(8); stack.Add(Opaque); break;
                    case 'X': PushText(Int32(), offset, unicode: true); break;
                    case 'T': PushText(Int32(), offset, unicode: false); break;
                    case 'U': PushText(Byte(), offset, unicode: false); break;
                    case 0x8c: RequireProtocol(4); PushText(Byte(), offset, unicode: true); break;
                    case 0x8d: RequireProtocol(4); PushText(WideLength(), offset, unicode: true); break;
                    case 'B': RequireProtocol(3); SkipBytes(Int32()); break;
                    case 'C': RequireProtocol(3); SkipBytes(Byte()); break;
                    case 0x8e: RequireProtocol(4); SkipBytes(WideLength()); break;
                    case 0x96: RequireProtocol(5); SkipBytes(WideLength()); break;
                    case 'c': PushGlobal(IdentifierLine(), IdentifierLine()); break;
                    case 0x93:
                        RequireProtocol(4);
                        string name = As<Text>(Pop()).Value, module = As<Text>(Pop()).Value;
                        PushGlobal(module, name);
                        break;
                    case ')': stack.Add(Array.Empty<object?>()); break;
                    case 't': PushTuple(RemoveMark()); break;
                    case 0x85: case 0x86: case 0x87:
                        int basis = stack.Count - (opcode - 0x84);
                        if (basis < 0 || (markers.TryPeek(out int currentMarker) && basis <= currentMarker)) throw Invalid();
                        PushTuple(basis, hasMark: false);
                        break;
                    case ']': stack.Add(new List<object?>()); break;
                    case 'l': PushList(); break;
                    case 'a':
                        object? item = Pop();
                        Charge(1);
                        As<List<object?>>(Peek()).Add(item);
                        break;
                    case 'e': ExtendList(); break;
                    case '}': stack.Add(new PickleMap(scenario)); break;
                    case 'd': FillMap(create: true); break;
                    case 'u': FillMap(create: false); break;
                    case 's':
                        object? value = Pop(), key = Pop();
                        AddPair(As<PickleMap>(Peek()), key, value);
                        break;
                    case 0x8f: RequireProtocol(4); stack.Add(new PickleSet(true)); break;
                    case 0x90: FillSet(false); break;
                    case 0x91: FillSet(true); break;
                    case 0x81: NewObject(offset, withKeywords: false); break;
                    case 0x92: RequireProtocol(4); NewObject(offset, withKeywords: true); break;
                    case 'R': PushReduction(offset); break;
                    case 'b': SetState(); break;
                    case 'q': Memoize(Byte()); break;
                    case 'r': Memoize(Int32()); break;
                    case 0x94: RequireProtocol(4); Memoize(memo.Count); break;
                    case 'h': Recall(Byte()); break;
                    case 'j': Recall(Int32()); break;
                    case '0':
                        if (markers.TryPeek(out int lastMark) && lastMark == stack.Count - 1) markers.Pop();
                        Remove(1);
                        break;
                    case '1': int mark = RemoveMark(); Remove(stack.Count - mark); break;
                    case '2': stack.Add(Peek()); break;
                    case '.':
                        if (position != end || markers.Count != 0 || stack.Count != 1) throw Invalid();
                        return Peek();
                    default: throw Invalid();
                }
            }
            throw Invalid();
        }

        private ReadOnlySpan<byte> Take(int count)
        {
            int limit = frameEnd >= 0 ? frameEnd : end;
            if (count < 0 || count > limit - position) throw Invalid();
            var result = data.AsSpan(position, count);
            position += count;
            return result;
        }

        private int Byte() => Take(1)[0];
        private int Int32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        private void RequireProtocol(int minimum) { if (protocol < minimum) throw Invalid(); }

        private void Frame()
        {
            RequireProtocol(4);
            if (frameEnd >= 0) throw Invalid();
            ulong size = BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
            if (size == 0 || size > (ulong)(end - position)) throw Invalid();
            frameEnd = position + (int)size;
        }

        private int WideLength()
        {
            ulong size = BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
            return size <= MaxTextBytes ? (int)size : throw Invalid();
        }

        private void PushLong(int count)
        {
            if (count > 128) throw Invalid();
            var digits = Take(count);
            if (count > sizeof(long))
            {
                stack.Add(Opaque);
                return;
            }
            long value = count > 0 && (digits[^1] & 128) != 0 ? -1 : 0;
            for (int i = count - 1; i >= 0; i--) value = (value << 8) | digits[i];
            stack.Add(value);
        }

        private void PushText(int length, int offset, bool unicode)
        {
            if (length > MaxTextBytes) throw Invalid();
            ReadOnlySpan<byte> bytes = Take(length);
            try { stack.Add(new Text(Utf8.GetString(bytes), offset)); }
            catch (DecoderFallbackException) when (!unicode) { stack.Add(Opaque); }
        }

        private void SkipBytes(int length)
        {
            if (length > MaxTextBytes) throw Invalid();
            Take(length);
            stack.Add(Opaque);
        }

        private string IdentifierLine()
        {
            int limit = frameEnd >= 0 ? frameEnd : end;
            int newline = data.AsSpan(position, Math.Min(limit - position, 257)).IndexOf((byte)'\n');
            if (newline < 1) throw Invalid();
            return Utf8.GetString(Take(newline + 1)[..^1]);
        }

        private void PushGlobal(string module, string name)
        {
            if (!IsIdentifier(module) || !IsIdentifier(name)) throw Invalid();
            var identity = new Global(module, name);
            if (!identity.Engine && identity is not
                ({ Module: "collections", Name: "defaultdict" } or { Module: "_codecs", Name: "encode" } or
                 { Module: "builtins" or "__builtin__", Name: "list" or "set" or "frozenset" })) throw Invalid();
            stack.Add(identity);
        }

        private static bool IsIdentifier(string value)
        {
            if (value.Length is < 1 or > 256) return false;
            bool first = true;
            foreach (char c in value)
            {
                if (first && c != '_' && !char.IsAsciiLetter(c)) return false;
                if (c != '.' && c != '_' && !char.IsAsciiLetterOrDigit(c)) return false;
                first = c == '.';
            }
            return !first;
        }

        private void NewObject(int offset, bool withKeywords)
        {
            PickleMap? keywords = withKeywords ? As<PickleMap>(Pop()) : null;
            var arguments = As<object?[]>(Pop());
            Global identity = As<Global>(Pop());
            if (!identity.Engine || (keywords is { Count: > 0 } &&
                (IsPythonBlock(identity) || IsPyExpr(identity) || identity is { Module: "renpy.ast" } && (scenario || identity.Name == "PyCode"))))
                throw Invalid();
            stack.Add(new Instance(identity, arguments, offset));
        }

        private void PushReduction(int offset)
        {
            var arguments = As<object?[]>(Pop());
            Global identity = As<Global>(Pop());
            if (IsPyExpr(identity) && IsExpressionArguments(arguments))
                stack.Add(new Instance(identity, arguments, offset));
            else if (identity is { Module: "collections", Name: "defaultdict" } && arguments is
                [null or Global { Module: "builtins" or "__builtin__", Name: "list" or "set" }])
                stack.Add(new PickleMap(scenario));
            else if (identity is { Module: "builtins" or "__builtin__", Name: "set" or "frozenset" } && arguments is [List<object?>])
                stack.Add(new PickleSet(identity.Name == "set"));
            else if (identity is { Module: "_codecs", Name: "encode" } &&
                arguments is [Text { IsLatin1: true }, Text { Value: "latin1" or "latin-1" }])
                stack.Add(Opaque);
            else if (identity is { Module: "renpy.object", Name: "Sentinel" } && arguments is [Text])
                stack.Add(Opaque);
            else throw Invalid();
        }

        private void SetState()
        {
            object? state = Pop();
            var target = As<Instance>(Peek());
            if (target.Built || state is not (null or PickleMap or object?[])) throw Invalid();
            target.Built = true;
            target.State = state;
        }

        private object? Peek()
        {
            if (stack.Count == 0 || ReferenceEquals(stack[^1], Mark)) throw Invalid();
            return stack[^1];
        }

        private object? Pop()
        {
            object? item = Peek();
            Remove(1);
            return item;
        }

        private void Remove(int count)
        {
            if (count > stack.Count) throw Invalid();
            stack.RemoveRange(stack.Count - count, count);
        }

        private int RemoveMark() => markers.TryPop(out int index) ? index : throw Invalid();
        private static T As<T>(object? value) where T : class => value as T ?? throw Invalid();

        private void Memoize(int key)
        {
            if (key < 0 || key >= MaxMemoEntries || !memo.TryAdd(key, Peek())) throw Invalid();
        }

        private void Recall(int key)
        {
            if (!memo.TryGetValue(key, out object? item)) throw Invalid();
            stack.Add(item);
        }

        private void Charge(int count)
        {
            if (count > MaxItems - itemCount) throw Invalid();
            itemCount += count;
        }

        private void PushTuple(int start, bool hasMark = true)
        {
            int first = start + (hasMark ? 1 : 0);
            int count = stack.Count - first;
            Charge(count);
            object?[] result = count == 0 ? [] : new object?[count];
            stack.CopyTo(first, result, 0, count);
            Remove(stack.Count - start);
            stack.Add(result);
        }

        private void PushList()
        {
            int start = RemoveMark();
            int count = stack.Count - start - 1;
            Charge(count);
            List<object?> list = stack.GetRange(start + 1, count);
            Remove(count + 1);
            stack.Add(list);
        }

        private void ExtendList()
        {
            int start = RemoveMark();
            if (start == 0) throw Invalid();
            var list = As<List<object?>>(stack[start - 1]);
            Charge(stack.Count - start - 1);
            for (int i = start + 1; i < stack.Count; i++) list.Add(stack[i]);
            Remove(stack.Count - start);
        }

        private void FillMap(bool create)
        {
            int start = RemoveMark();
            if ((stack.Count - start - 1) % 2 != 0 || (!create && start == 0)) throw Invalid();
            PickleMap map = create ? new PickleMap(scenario) : As<PickleMap>(stack[start - 1]);
            for (int i = start + 1; i < stack.Count; i += 2) AddPair(map, stack[i], stack[i + 1]);
            Remove(stack.Count - start);
            if (create) stack.Add(map);
        }

        private void AddPair(PickleMap map, object? key, object? value)
        {
            if (key is List<object?> or PickleMap or PickleSet { Mutable: true }) throw Invalid();
            Charge(1);
            map.Add(key, value);
        }

        private void FillSet(bool frozen)
        {
            RequireProtocol(4);
            int start = RemoveMark();
            if (!frozen && (start == 0 || stack[start - 1] is not PickleSet { Mutable: true })) throw Invalid();
            Charge(stack.Count - start - 1);
            Remove(stack.Count - start);
            if (frozen) stack.Add(new PickleSet(false));
        }
    }
}

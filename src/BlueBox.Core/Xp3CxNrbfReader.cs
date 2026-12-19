using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static partial class Xp3CxGarbroProfiles
{
    private abstract record Node;
    private sealed record StringNode(string Text) : Node;
    private sealed record ClassNode(ClassLayout Layout, Value[] Fields) : Node
    {
        internal bool TryGet(string name, out Value value)
        {
            int index = Array.IndexOf(Layout.Names, name);
            value = index >= 0 ? Fields[index] : default;
            return index >= 0;
        }
    }

    private sealed record ArrayNode(MemberType Element, bool IsVector,
        Value[]? Items, ReadOnlyMemory<byte> Data) : Node;
    private sealed record ClassLayout(string Name, int Library, string[] Names, MemberType[] Types);
    private readonly record struct MemberType(byte Kind, byte Primitive = 0, string? Name = null);
    private readonly record struct Value(byte Primitive, ulong Data)
    {
        internal int Reference => Primitive == 0 ? unchecked((int)Data) : 0;
        internal bool IsNull => Primitive == 0 && Data == 0;
        internal static Value Link(int id) => new(0, unchecked((uint)id));
    }

    // Only data records used by GARbro catalogs are retained. Names and library IDs are
    // strings and numbers throughout, including metadata for unrelated formats.
    private sealed class NrbfReader(ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        private const int MaxDepth = 48;
        private const int MaxRecords = 150_000;
        private const int MaxObjects = 65_536;
        private const int MaxObjectId = 1_000_000;
        private const int MaxLayouts = 4_096;
        private const int MaxFields = 96;
        private const int MaxLibraries = 256;
        private const int MaxArrayCount = 256 * 1024;
        private const int MaxSlots = 1_000_000;
        private const int MaxTextBytes = 4_096;
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private readonly Dictionary<int, Node?> nodes = [];
        private readonly Dictionary<int, ClassLayout> layouts = [];
        private readonly Dictionary<int, string> libraries = [];
        private readonly HashSet<int> references = [];
        private readonly HashSet<int> libraryReferences = [];
        private int cursor;
        private int recordCount;
        private int slots;

        internal Node Read()
        {
            Require(Byte() == 0, "NRBF 缺少流头。");
            int root = Id();
            Require(root > 0 && Int32() == -1 && Int32() == 1 && Int32() == 0, "NRBF 流头不受支持。");
            for (byte tag = ReadTag(); tag != 11; tag = ReadTag())
            {
                Require(tag is 1 or 4 or 5 or 6 or 7 or 15 or 16 or 17, "NRBF 顶层记录不受支持。");
                ReadValue(tag, 0);
            }

            Require(cursor == payload.Length, "NRBF 结束记录之后仍有数据。");
            Require(references.All(nodes.ContainsKey) && libraryReferences.All(libraries.ContainsKey),
                "NRBF 记录包含未定义的引用。");
            return nodes.TryGetValue(root, out Node? entry) && entry != null
                ? entry : throw new InvalidDataException("NRBF 根记录不存在。");
        }

        internal Node? Resolve(Value value) =>
            value.Reference != 0 && nodes.TryGetValue(value.Reference, out var node) ? node : null;

        internal bool HasLibrary(ClassNode node, string simpleName)
        {
            if (!libraries.TryGetValue(node.Layout.Library, out string? name)) return false;
            int separator = name.IndexOf(',');
            return separator < 0 ? name == simpleName : name.AsSpan(0, separator).SequenceEqual(simpleName);
        }

        private Value ReadValue(byte tag, int depth)
        {
            Require(depth <= MaxDepth, "NRBF 记录嵌套过深。");
            switch (tag)
            {
                case 1:
                case 4:
                case 5:
                    return ReadClass(tag, depth);
                case 6:
                {
                    int id = RegisterNode();
                    nodes[id] = new StringNode(Text());
                    return Value.Link(id);
                }
                case 7:
                case 15:
                case 16:
                case 17:
                    return ReadArray(tag, depth);
                case 8:
                    return ReadPrimitive(Byte());
                case 9:
                {
                    int id = Id();
                    references.Add(id);
                    return Value.Link(id);
                }
                case 10:
                    return default;
                default:
                    throw new InvalidDataException("NRBF 记录类型不受支持。");
            }
        }

        private Value ReadClass(byte tag, int depth)
        {
            int id = RegisterNode();
            ClassLayout layout;
            if (tag == 1)
            {
                if (!layouts.TryGetValue(Id(), out layout!))
                    throw new InvalidDataException("NRBF 类布局引用无效。");
            }
            else
            {
                Require(layouts.Count < MaxLayouts, "NRBF 类布局数超出范围。");
                string name = Text();
                int count = Int32();
                Require(name.Length != 0 && count is >= 0 and <= MaxFields, "NRBF 类字段数或类型名称无效。");
                var names = new string[count];
                var unique = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < names.Length; i++)
                {
                    names[i] = Text();
                    Require(names[i].Length != 0 && unique.Add(names[i]), "NRBF 类字段名无效。");
                }
                var kinds = Take(count).Span;
                var types = new MemberType[count];
                for (int i = 0; i < types.Length; i++) types[i] = ReadMemberType(kinds[i]);
                layout = new(name, tag == 5 ? LibraryReference() : 0, names, types);
                layouts.Add(id, layout);
            }

            ReserveSlots(layout.Types.Length);
            var fields = new Value[layout.Types.Length];
            for (int i = 0; i < fields.Length; i++)
            {
                var type = layout.Types[i];
                fields[i] = type.Kind == 0 ? ReadPrimitive(type.Primitive) : ReadValue(ReadTag(), depth + 1);
            }
            nodes[id] = new ClassNode(layout, fields);
            return Value.Link(id);
        }

        private Value ReadArray(byte tag, int depth)
        {
            int id = RegisterNode();
            int shape = tag == 7 ? Byte() : 0;
            int rank = tag == 7 ? Int32() : 1;
            Require(shape <= 5 && rank is >= 1 and <= 8 && (rank == 1 || shape is 2 or 5),
                "NRBF 数组形状无效。");
            long size = 1;
            for (int i = 0; i < rank; i++)
            {
                int dimension = Int32();
                Require(dimension is >= 0 and <= MaxArrayCount && size * dimension <= MaxArrayCount,
                    "NRBF 数组长度超出范围。");
                size *= dimension;
            }
            if (shape >= 3) Take(rank * 4);
            int count = (int)size;
            MemberType type = ReadMemberType(tag switch
            {
                7 => Byte(), 15 => 0, 16 => 2, _ => 1
            });

            Value[]? items = null;
            ReadOnlyMemory<byte> data = default;
            if (type.Kind == 0)
            {
                int width = PrimitiveWidth(type.Primitive);
                if (width != 0) data = Take(count * width);
                else
                {
                    for (int i = 0; i < count; i++)
                    {
                        if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                        ReadPrimitive(type.Primitive);
                    }
                }
            }
            else
            {
                ReserveSlots(count);
                items = new Value[count];
                for (int i = 0; i < count;)
                {
                    byte item = ReadTag();
                    if (item is 13 or 14)
                    {
                        int run = item == 13 ? Byte() : Int32();
                        Require(run > 0 && run <= count - i, "NRBF 数组空记录越界。");
                        i += run;
                    }
                    else items[i++] = ReadValue(item, depth + 1);
                }
            }
            nodes[id] = new ArrayNode(type, shape == 0 && rank == 1, items, data);
            return Value.Link(id);
        }

        private MemberType ReadMemberType(byte type) => type switch
        {
            0 or 7 => new(type, ReadPrimitiveType()),
            1 or 2 or 5 or 6 => new(type),
            3 => new(type, Name: Text()),
            4 => ReadClassMemberType(),
            _ => throw new InvalidDataException("NRBF 字段类型不受支持。")
        };

        private MemberType ReadClassMemberType()
        {
            string name = Text();
            LibraryReference();
            return new(4, Name: name);
        }

        private byte ReadPrimitiveType()
        {
            byte primitive = Byte();
            Require(PrimitiveWidth(primitive) != 0 || primitive is 3 or 5 or 18,
                "NRBF 基元类型不受支持。");
            return primitive;
        }

        private Value ReadPrimitive(byte type)
        {
            switch (type)
            {
                case 1:
                {
                    byte value = Byte();
                    Require(value <= 1, "NRBF 布尔值无效。");
                    return new(type, value);
                }
                case 2:
                    return new(type, Byte());
                case 8:
                case 15:
                    return new(type, unchecked((uint)Int32()));
                case 9:
                case 16:
                    return new(type, BinaryPrimitives.ReadUInt64LittleEndian(Take(8).Span));
                case 3:
                {
                    OperationStatus status = Rune.DecodeFromUtf8(payload.Span[cursor..], out Rune rune, out int consumed);
                    Require(status == OperationStatus.Done && rune.IsBmp, "NRBF 字符无效。");
                    Take(consumed);
                    break;
                }
                case 5:
                case 18:
                    Text();
                    break;
                default:
                    int width = PrimitiveWidth(type);
                    Require(width != 0, "NRBF 基元类型不受支持。");
                    Take(width);
                    break;
            }
            return new(type, 0);
        }

        private static int PrimitiveWidth(byte type) => type switch
        {
            1 or 2 or 10 => 1,
            7 or 14 => 2,
            8 or 11 or 15 => 4,
            6 or 9 or 12 or 13 or 16 => 8,
            _ => 0
        };

        private byte ReadTag()
        {
            while (true)
            {
                if ((++recordCount & 255) == 0) token.ThrowIfCancellationRequested();
                Require(recordCount <= MaxRecords, "NRBF 记录数超出范围。");
                byte tag = Byte();
                if (tag != 12) return tag;
                int id = Id();
                string name = Text();
                Require(id > 0 && name.Length > 0 && libraries.Count < MaxLibraries && libraries.TryAdd(id, name),
                    "NRBF 程序集标识无效。");
            }
        }

        private int RegisterNode()
        {
            int id = Id();
            Require(nodes.Count < MaxObjects && nodes.TryAdd(id, null), "NRBF 对象数或标识无效。");
            return id;
        }

        private int LibraryReference()
        {
            int id = Id();
            Require(id > 0, "NRBF 程序集标识无效。");
            libraryReferences.Add(id);
            Require(libraryReferences.Count <= MaxLibraries, "NRBF 程序集标识超出范围。");
            return id;
        }

        private int Id()
        {
            int id = Int32();
            Require(id is >= -MaxObjectId and <= MaxObjectId && id != 0, "NRBF 记录标识超出范围。");
            return id;
        }

        private void ReserveSlots(int count)
        {
            Require(count <= MaxSlots - slots, "NRBF 容器项目总数超出范围。");
            slots += count;
        }

        private byte Byte() => Take(1).Span[0];
        private int Int32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4).Span);

        private string Text()
        {
            int length = 0;
            for (int shift = 0; shift < 21; shift += 7)
            {
                int value = Byte();
                length |= (value & 127) << shift;
                if ((value & 128) != 0) continue;
                Require(length <= MaxTextBytes, "NRBF 文本长度超出范围。");
                try { return Utf8.GetString(Take(length).Span); }
                catch (DecoderFallbackException ex) { throw new InvalidDataException("NRBF 文本不是有效 UTF-8。", ex); }
            }
            throw new InvalidDataException("NRBF 文本长度编码无效。");
        }

        private ReadOnlyMemory<byte> Take(int count)
        {
            Require(count >= 0 && count <= payload.Length - cursor, "NRBF 字段截断。");
            var result = payload.Slice(cursor, count);
            cursor += count;
            return result;
        }
    }
}

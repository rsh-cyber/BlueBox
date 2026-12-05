using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private const int UnityAlign = 0x4000;
    private static readonly UTF8Encoding UnityUtf8 = new(false, true);

    private sealed record UnityTypeNode(int Level, string Type, string Name, int Size, int Flags)
    {
        internal int End { get; set; }
    }

    private static (int Id, UnityTypeNode[]? Tree, string? ScriptHash) ReadUnityType(UnityFields fields, bool hasTree, bool reference, CancellationToken token)
    {
        int format = fields.Version;
        int id = fields.Int();
        if (format >= 16) fields.Flag();
        int script = format >= 17 ? fields.Short() : -1;
        string? scriptHash = null;
        bool scriptObject = id is 114 or 115 || format < 16 && id < 0;
        if (format >= 13)
        {
            bool scriptId = reference && script >= 0 || (format < 16 ? id < 0 : id == 114);
            if (scriptId)
            {
                var hash = fields.Bytes(16);
                if (!reference && scriptObject && hash.IndexOfAnyExcept((byte)0) >= 0)
                    scriptHash = Convert.ToHexString(hash);
            }
            fields.Skip(16);
        }
        if (!hasTree) return (id, null, scriptHash);

        bool retain = !reference && (id is 28 or 49 || scriptObject);
        UnityTypeNode[]? nodes = null;
        if (format >= 12 || format == 10)
        {
            int rows = UnityCount(fields.Int()), text = fields.Int();
            int rowLength = format >= 19 ? 32 : 24;
            var definitions = fields.Bytes(rows * rowLength);
            var names = fields.Bytes(text);
            if (retain && rows > 0 && (!scriptObject || rows <= UnityTextTreeLimit))
            {
                try { nodes = ReadUnityBlobTree(fields.BigEndian, definitions, names, rowLength, rows); }
                catch (Exception error) when (scriptObject && IsInvalidUnityObject(error)) { }
            }
        }
        else
        {
            List<UnityTypeNode>? decoded = retain ? [] : null;
            int remaining = 200000;
            ReadUnityRecursiveTree(fields, 0, decoded, ref remaining, token);
            if (decoded != null && (!scriptObject || decoded.Count <= UnityTextTreeLimit)) nodes = decoded.ToArray();
        }
        if (nodes != null)
        {
            try { LinkUnityTree(nodes); }
            catch (InvalidDataException) when (scriptObject) { nodes = null; }
        }
        if (format >= 21)
        {
            if (reference)
            {
                fields.CString(1024);
                fields.CString(1024);
                fields.CString(1024);
            }
            else fields.Skip(UnityCount(fields.Int(), 65535) * 4);
        }
        return (id, nodes, scriptHash);
    }

    private static UnityTypeNode[] ReadUnityBlobTree(bool big, ReadOnlySpan<byte> definitions,
        ReadOnlySpan<byte> names, int rowLength, int rows)
    {
        var nodes = new UnityTypeNode[rows];
        for (int i = 0; i < rows; i++)
        {
            var row = definitions[(i * rowLength)..];
            int type = ReadUnityInt(row[4..], big), name = ReadUnityInt(row[8..], big);
            nodes[i] = new(row[2], UnityTreeString(type, names), UnityTreeString(name, names),
                ReadUnityInt(row[12..], big), ReadUnityInt(row[20..], big));
        }
        return nodes;
    }

    private static void ReadUnityRecursiveTree(UnityFields fields, int level, List<UnityTypeNode>? nodes,
        ref int remaining, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Check(level <= 48 && remaining-- > 0);
        string type = fields.CString(1024), name = fields.CString(1024);
        int bytes = fields.Int();
        fields.Skip(12);
        int flags = fields.Int(), children = UnityCount(fields.Int());
        nodes?.Add(new(level, type, name, bytes, flags));
        for (int i = 0; i < children; i++) ReadUnityRecursiveTree(fields, level + 1, nodes, ref remaining, token);
    }

    private static void LinkUnityTree(UnityTypeNode[] nodes)
    {
        Check(nodes.Length > 0 && nodes[0].Level == 0);
        Span<int> parents = stackalloc int[49];
        int depth = 0;
        for (int i = 0; i < nodes.Length; i++)
        {
            int level = nodes[i].Level;
            Check(level <= depth && level < parents.Length && (i == 0 || level > 0));
            while (depth > level) nodes[parents[--depth]].End = i;
            parents[depth++] = i;
        }
        while (depth > 0) nodes[parents[--depth]].End = nodes.Length;
    }

    private static int ReadUnityInt(ReadOnlySpan<byte> data, bool big) =>
        big ? BinaryPrimitives.ReadInt32BigEndian(data) : BinaryPrimitives.ReadInt32LittleEndian(data);

    private static string UnityTreeString(int offset, ReadOnlySpan<byte> names)
    {
        if (offset < 0)
        {
            // Standard common strings referenced by the supported Unity object readers.
            return (offset & int.MaxValue) switch
            {
                49 => "Array", 55 => "Base", 76 => "bool", 81 => "char", 106 => "data", 222 => "int",
                263 => "MonoBehaviour", 277 => "MonoScript", 349 => "m_Enabled", 374 => "m_GameObject",
                427 => "m_Name", 490 => "m_Script", 564 => "PPtr<GameObject>", 616 => "PPtr<MonoScript>",
                795 => "size", 800 => "SInt16", 807 => "SInt32", 814 => "SInt64", 821 => "SInt8",
                840 => "string", 894 => "TypelessData", 907 => "UInt16", 914 => "UInt32", 921 => "UInt64",
                928 => "UInt8", 981 => "vector", 1152 => "FileSize", _ => ""
            };
        }
        Check(offset < names.Length);
        int terminator = names[offset..].IndexOf((byte)0);
        Check(terminator is >= 0 and <= 1024);
        return UnityUtf8.GetString(names.Slice(offset, terminator));
    }

    private static IEnumerable<int> UnityDirectFields(UnityTypeNode[] tree, int parent)
    {
        for (int index = parent + 1; index < tree[parent].End; index = tree[index].End)
            yield return index;
    }

    private static int UnityArrayNode(UnityTypeNode[] tree, int index)
    {
        var field = tree[index];
        int array = field.Type == "Array" ? index : index + 1;
        if (array + 2 >= field.End || tree[array].Type != "Array" || tree[array].End != field.End) return -1;
        var size = tree[array + 1];
        var data = tree[array + 2];
        return size.Name == "size" && size.Size == 4 && size.End == array + 2 &&
            data.Name == "data" && data.End == field.End &&
            size.Level == tree[array].Level + 1 && data.Level == size.Level ? array : -1;
    }

    private static void SkipUnityTreeNode(UnityFields fields, UnityTypeNode[] nodes, int i, CancellationToken token)
    {
        var node = nodes[i];
        if (node.Type == "string")
        {
            fields.Skip(fields.Int());
            fields.Align();
        }
        else if (node.Type == "TypelessData") SkipUnityByteArray(fields, nodes, i);
        else if (node.Type == "Array")
        {
            int count = fields.Int();
            Check(count >= 0 && i + 2 < node.End && nodes[i + 1].Size == 4 && nodes[i + 1].Name == "size" &&
                nodes[i + 2].Name == "data" && nodes[i + 2].End == node.End);
            var element = nodes[i + 2];
            if (element.End == i + 3 && element.Size >= 0 && (element.Flags & UnityAlign) == 0)
                fields.Skip(checked(count * element.Size));
            else
            {
                UnityCount(count);
                for (int item = 0; item < count; item++)
                {
                    token.ThrowIfCancellationRequested();
                    SkipUnityTreeNode(fields, nodes, i + 2, token);
                }
            }
        }
        else if (node.End == i + 1) fields.Skip(node.Size);
        else
        {
            for (int j = i + 1; j < node.End; j = nodes[j].End) SkipUnityTreeNode(fields, nodes, j, token);
        }
        if ((node.Flags & UnityAlign) != 0) fields.Align();
    }

    private static (int Offset, int Size) SkipUnityByteArray(UnityFields fields, UnityTypeNode[] tree, int index)
    {
        var node = tree[index];
        int arrayIndex = node.Type == "Array" ? index : index + 1;
        if (arrayIndex < node.End && tree[arrayIndex].Type == "Array")
        {
            Check(arrayIndex + 2 < node.End && tree[arrayIndex + 1].Name == "size" &&
                tree[arrayIndex + 1].Size == 4 && tree[arrayIndex + 2].Name == "data" && tree[arrayIndex + 2].Size == 1);
        }
        else Check(node.Type == "TypelessData");
        int size = fields.Int(), offset = fields.Position;
        fields.Skip(size);
        if ((node.Flags & UnityAlign) != 0 || arrayIndex < node.End && (tree[arrayIndex].Flags & UnityAlign) != 0)
            fields.Align();
        return (offset, size);
    }
}

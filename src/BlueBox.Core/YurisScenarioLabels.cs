using System.Text;

namespace BlueBox.Core;

internal static partial class YurisScenario
{
    private sealed record ScriptListRow(string Path, uint LabelCount);
    private sealed record ScriptList(StaticScenarioSource Source, uint Version, IReadOnlyDictionary<int, ScriptListRow> Paths);
    private sealed record ScriptLabel(int Instruction, string? Name);
    private sealed record LabelList(StaticScenarioSource Source, uint Version, ILookup<int, ScriptLabel> Scripts);

    // https://github.com/shimamura-sakura/yuri/blob/main/yuri/fileformat/ystl.py
    private static ScriptList ReadScriptList(StaticScenarioSource source, CancellationToken token)
    {
        var data = source.Data;
        if (data.Length < 12 || !HasMagic(data, "YSTL"u8)) throw new InvalidDataException("YSTL 文件头无效");
        uint version = U32(data, 4);
        if (version is < 300 or >= 600) throw new InvalidDataException($"YSTL 版本 {version} 未支持");
        const int oldFields = 16, newFields = 20;
        int count = ReadBounded(data, 8, Math.Min(65536, (data.Length - 12) / (8 + oldFields)));
        // Some compilers write a newer version number while retaining the short record.
        int[] widths = count == 0 ? [oldFields] : version >= 477 ? [newFields, oldFields] : [oldFields, newFields];
        Dictionary<int, ScriptListRow>? verified = null;
        InvalidDataException? failure = null;
        foreach (int fields in widths)
        {
            Dictionary<int, ScriptListRow> paths;
            try { paths = ReadScriptListPaths(data, count, fields, token); }
            catch (InvalidDataException error) { failure ??= error; continue; }
            if (verified != null) throw new InvalidDataException("YSTL 的记录布局不唯一");
            verified = paths;
        }
        return new(source, version, verified ?? throw failure!);
    }

    private static Dictionary<int, ScriptListRow> ReadScriptListPaths(byte[] data, int count, int fields, CancellationToken token)
    {
        int position = 12;
        var paths = new Dictionary<int, ScriptListRow>();
        var names = new HashSet<string>(StaticScenarioFiles.Names);
        for (int index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            if (position > data.Length - 8 - fields) throw new InvalidDataException("YSTL 记录被截断");
            int length = ReadBounded(data, position + 4, Math.Min(1024, data.Length - position - 8 - fields));
            string? path = StaticScenarioFiles.Member(DecodeMetadata(data.AsSpan(position + 8, length), "YSTL"));
            if (U32(data, position) != index || path is null || !IsSourceScriptPath(path) || !names.Add(path))
                throw new InvalidDataException("YSTL 源脚本路径或编号无效、重复");
            position += 8 + length;
            if (unchecked((int)U32(data, position + 8)) >= 0) paths.Add(index, new(path, U32(data, position + 12)));
            position += fields;
        }
        if (position != data.Length) throw new InvalidDataException("YSTL 结束边界无效");
        return paths;
    }

    private static bool IsSourceScriptPath(string path) =>
        path.EndsWith(".yst", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase);

    private static string DecodeMetadata(ReadOnlySpan<byte> bytes, string format)
    {
        try { return DataJson.Japanese.GetString(bytes); }
        catch (DecoderFallbackException error) { throw new InvalidDataException($"{format} 字符串不符合 CP932 编码", error); }
    }

    // https://github.com/shimamura-sakura/yuri/blob/main/yuri.md#yslb-yslybn-label-list
    // https://github.com/shimamura-sakura/yuri/blob/main/yuri/fileformat/yslb.py
    private static LabelList ReadLabelList(StaticScenarioSource source, CancellationToken token)
    {
        const int indexOffset = 12;
        const int lookupSize = 256;
        const int bodyOffset = indexOffset + lookupSize * sizeof(uint);
        var data = source.Data;
        if (data.Length < bodyOffset || !HasMagic(data, "YSLB"u8)) throw new InvalidDataException("YSLB 文件头或索引区段无效");
        uint version = U32(data, 4);
        if (version is < 300 or >= 600) throw new InvalidDataException($"YSLB 版本 {version} 未支持");
        int count = ReadBounded(data, 8, Math.Min(200000, (data.Length - bodyOffset) / 14));
        var labels = new List<(int Script, ScriptLabel Label)>(count);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var buckets = new int[lookupSize];
        int position = bodyOffset;
        uint previous = 0;
        // Prove one hash scheme for the entire table. The header version alone is insufficient.
        bool crc32 = true, murmur2 = true;
        for (int item = 0; item < count; item++)
        {
            token.ThrowIfCancellationRequested();
            if (position >= data.Length) throw new InvalidDataException("YSLB 场景记录截断");
            int length = data[position++];
            if (length == 0 || length > data.Length - position - 12)
                throw new InvalidDataException("YSLB 标号字符串边界无效");
            var bytes = data.AsSpan(position, length);
            string name = DecodeMetadata(bytes, "YSLB");
            position += length;
            uint hash = U32(data, position);
            crc32 = crc32 && hash == CatalogArchives.Crc32(bytes, 0);
            murmur2 = murmur2 && hash == YpfArchive.Hash(bytes);
            if (!(crc32 || murmur2) || hash < previous || !names.Add(name) || name.Any(char.IsControl))
                throw new InvalidDataException("YSLB 标号、名称哈希或排序无效");
            previous = hash;
            buckets[hash >> 24]++;
            int instruction = ReadBounded(data, position + 4, int.MaxValue);
            int script = U16(data, position + 8);
            if (data[position + 10] > 64 || data[position + 11] > 64)
                throw new InvalidDataException("YSLB 标号嵌套层数超界");
            labels.Add((script, new(instruction, name)));
            position += 12;
        }
        if (position != data.Length) throw new InvalidDataException("YSLB 结束边界无效");
        int priorEntries = 0;
        for (int item = 0; item < lookupSize; item++)
        {
            if (U32(data, indexOffset + item * sizeof(uint)) != priorEntries)
                throw new InvalidDataException("YSLB 标号索引与名称哈希不符");
            priorEntries += buckets[item];
        }
        return new(source, version, labels.ToLookup(row => row.Script, row => row.Label));
    }

    private static ScriptLabel[] SceneLabels(StaticScenarioContext context, StaticScenarioSource source,
        ScriptLayout layout, LabelList? list, int scriptIndex, uint expectedCount, out bool valid)
    {
        valid = false;
        if (list is null) return [];
        var labels = list.Scripts[scriptIndex].OrderBy(label => label.Instruction).ToArray();
        if (list.Version != layout.Version || labels.Length != expectedCount || labels.Any(label => label.Instruction >= layout.Count))
        {
            context.Pending($"{source.Member} · YSLB 版本、YSTL 标号数或指令边界不符。");
            return [];
        }
        valid = true;
        var scenes = new List<ScriptLabel>();
        foreach (var group in labels.GroupBy(label => label.Instruction))
        {
            var first = group.First();
            if (group.Count() == 1) scenes.Add(first);
            else
            {
                scenes.Add(first with { Name = null });
                context.Pending($"{source.Member} · YSLB 存在共用指令位置的标号，场景名待核。");
            }
        }
        return scenes.ToArray();
    }
}

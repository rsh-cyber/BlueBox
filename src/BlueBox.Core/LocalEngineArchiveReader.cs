using System.Buffers.Binary;
using System.IO.Compression;

namespace BlueBox.Core;

internal static class LocalEngineArchiveReader
{
    private const int MaxKeyBytes = 64;

    internal static void Validate(LocalEngineProposal proposal, Action<string>? invalidField = null)
    {
        LocalEngineMagic.Validate(proposal, invalidField);

        switch (proposal.ExecutionKind)
        {
            case "declarative-archive" when proposal.DeclarativeSpec is { } spec && proposal.ReaderRoute == null:
                DeclarativeArchiveReader.Validate(spec, invalidField);
                break;
            case "reader-route" when proposal.ReaderRoute is { } route && proposal.DeclarativeSpec == null:
                ValidateRoute(route, invalidField);
                break;
            case "ai-recipe" when proposal.ReaderRoute == null && proposal.DeclarativeSpec == null:
                break;
            default:
                invalidField?.Invoke(proposal.ExecutionKind switch
                {
                    "declarative-archive" => "declarativeSpec",
                    "reader-route" => "readerRoute",
                    _ => "executionKind"
                });
                throw new InvalidDataException("本机引擎执行类型与声明的读取器配置不一致。");
        }
    }

    internal static IEnumerable<ResourceSlice> Read(string path, string root, LocalEngineProposal recipe, CancellationToken token) =>
        Read(path, root, recipe, sample: false, token);

    internal static IEnumerable<ResourceSlice> ReadSample(string path, string root, LocalEngineProposal recipe, CancellationToken token) =>
        Read(path, root, recipe, sample: true, token);

    private static IEnumerable<ResourceSlice> Read(string path, string root, LocalEngineProposal recipe, bool sample, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Validate(recipe);
        string source = SafeFiles.CheckProjectPath(root, path);
        if (recipe.Extensions is { Length: > 0 } && !recipe.Extensions.Contains(Path.GetExtension(source), StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("封包扩展名与本机引擎规则不符。");
        using var file = File.OpenRead(source);
        PeImageLayout? layout = null;
        if (LocalEngineMagic.Check(file, recipe, ref layout) is { } issue)
            throw new InvalidDataException(issue);
        var budget = sample ? new LocalArchiveSampleBudget() : null;
        foreach (var entry in ReadMembers(file, root, recipe, token))
        {
            if (budget?.Complete == true) yield break;
            if (budget != null && !budget.Take(entry.StoredSize, entry.ExpandedSize)) continue;
            yield return entry.Decode();
        }
    }

    internal static IEnumerable<LocalArchiveMember> ReadMembers(FileStream file, string root, LocalEngineProposal recipe,
        CancellationToken token, int? sampleLimit = null) =>
        recipe.ExecutionKind switch
        {
            "declarative-archive" => DeclarativeArchiveReader.ReadMembers(file, root, recipe.DeclarativeSpec!, token),
            "reader-route" => ReadRoute(file, root, recipe.ReaderRoute!, token, sampleLimit),
            _ => throw new InvalidDataException("AI 解码方案不能作为机械读取器执行。")
        };

    private static void ValidateRoute(LocalEngineReaderRoute route, Action<string>? invalidField)
    {
        // The native directory tables can initialize before any JSON call has registered CP932.
        _ = DataJson.Japanese;
        bool valid = route.Family switch
        {
            "legacy-archives" => route.Tag is "DAT/yanepack" or "PKG/ARCHIVE" or "XARC/XUSE",
            "catalog-archives" => route.Tag is "AFS" or "ZIP" or "AIR" || route.Tag != null && FixedDirectoryFormats.Find(route.Tag) != null,
            "reader-plan" => route.Tag == "advdx",
            _ => false
        };
        if (!valid)
        {
            invalidField?.Invoke("readerRoute");
            throw new InvalidDataException("本机引擎路由未登记为可用的单封包读取器。");
        }
        invalidField?.Invoke("readerRoute.payloadXorHex");
        byte[] key = ParseHex(route.PayloadXorHex, "payloadXorHex");
        if (route.Tag is "ZIP" or "AIR" && key.Length > 0)
            throw new InvalidDataException("本机 ZIP/AIR 路由使用封包自身压缩规则，不接受载荷 XOR 参数。");
    }

    private static IEnumerable<LocalArchiveMember> ReadRoute(FileStream file, string root, LocalEngineReaderRoute route,
        CancellationToken token, int? sampleLimit)
    {
        if (route.Family == "catalog-archives" && route.Tag is "ZIP" or "AIR")
            return CatalogArchives.ReadLocalClassicZip(file, root, route.Tag, token, validateAllZipHeaders: sampleLimit == null);
        return ReadRawRoute(file, root, route, token, sampleLimit);
    }

    private static IEnumerable<LocalArchiveMember> ReadRawRoute(FileStream file, string root, LocalEngineReaderRoute route,
        CancellationToken token, int? sampleLimit)
    {
        string path = file.Name;
        void Reject(string source, string name, string message) => throw new InvalidDataException(name + "：" + message);
        var native = route.Family switch
        {
            "legacy-archives" => LegacyArchives.Read(path, route.Tag, token, Reject, root, previewSampleLimit: sampleLimit),
            "catalog-archives" => CatalogArchives.Read(path, route.Tag, token, Reject, root),
            _ => IndexedAudioAndPack.Read(path, false, token, Reject)
        };

        var rows = new List<ResourceSlice>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var budget = new LocalArchiveReadBudget();
        // This allowlist uses the native directories that yield only single-source raw ranges.
        foreach (var slice in native)
        {
            token.ThrowIfCancellationRequested();
            if (rows.Count == LocalArchiveReadBudget.MaxEntries || !string.Equals(slice.Source, path, StringComparison.OrdinalIgnoreCase) ||
                slice.Regions != null || slice.RequiredSourcePaths != null || slice.Decoded != null || slice.Issue.Length > 0 ||
                slice.Offset < 0 || slice.Offset > file.Length || slice.Length < 0 || slice.Length > file.Length - slice.Offset)
                throw new InvalidDataException("本机读取器返回了无法验证的来源或载荷范围。");
            budget.Add(slice.Length, slice.Length);
            string name = CheckName(root, slice.Name, names);
            rows.Add(slice with { Source = path, Name = name });
        }
        if (rows.Count == 0) throw new InvalidDataException("本机读取器没有返回有效目录。");

        byte[] key = ParseHex(route.PayloadXorHex, "payloadXorHex");
        for (int i = 0; i < rows.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var slice = rows[i];
            yield return new(slice.ArchiveIndex ?? i, slice.Name, slice.Offset, slice.Length, slice.Length, () => Decode(slice));
        }

        ResourceSlice Decode(ResourceSlice slice)
        {
            if (key.Length == 0) return slice;
            if (key.Length == 1) return slice with { XorKey = (byte)(slice.XorKey ^ key[0]) };
            byte[] bytes = ReadRange(file, slice.Offset, (int)slice.Length, token);
            ApplyXor(bytes, key, token, fixedMask: slice.XorKey);
            return slice with { Decoded = bytes, XorKey = 0 };
        }
    }

    internal static string CheckName(string root, string name, HashSet<string> names)
    {
        name = name.Replace('\\', '/');
        if (name.Length > 1024 || name.Any(char.IsControl) || name.Split('/').Any(part => part.Length > 240))
            throw new InvalidDataException("本机封包条目名称过长或包含控制字符。");
        SafeFiles.Child(root, name);
        if (!names.Add(name)) throw new InvalidDataException("本机封包条目名称重复：" + name);
        return name;
    }

    internal static byte[] ParseHex(string? value, string field)
    {
        if (string.IsNullOrEmpty(value)) return [];
        if (value.Length <= MaxKeyBytes * 2 && value.Length % 2 == 0)
        {
            var bytes = new byte[value.Length / 2];
            if (Convert.FromHexString(value, bytes, out _, out _) == System.Buffers.OperationStatus.Done) return bytes;
        }
        throw new InvalidDataException("本机封包字段须为不超过 64 字节的十六进制：" + field);
    }

    internal static byte[] ReadRange(FileStream file, long offset, int length, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        file.Position = offset;
        var bytes = new byte[length];
        for (int at = 0; at < bytes.Length;)
        {
            token.ThrowIfCancellationRequested();
            int chunk = Math.Min(64 * 1024, bytes.Length - at);
            file.ReadExactly(bytes.AsSpan(at, chunk));
            at += chunk;
        }
        return bytes;
    }

    internal static void ApplyXor(Span<byte> bytes, ReadOnlySpan<byte> key, CancellationToken token, int phase = 0, byte fixedMask = 0)
    {
        if (key.IsEmpty) return;
        for (int i = 0; i < bytes.Length; i++)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            bytes[i] ^= (byte)(key[phase] ^ fixedMask);
            if (++phase == key.Length) phase = 0;
        }
    }
}

internal readonly record struct LocalArchiveMember(int Index, string Name, long? Offset, long StoredSize, long ExpandedSize,
    Func<ResourceSlice> Decode);

internal sealed class LocalArchiveReadBudget
{
    internal const int MaxEntries = 200_000;
    internal const int MaxDirectoryBytes = 32 * 1024 * 1024;
    internal const int MaxEntryBytes = LegacyCompression.MaxOutput;
    private const long MaxTotalBytes = 8L * 1024 * 1024 * 1024;
    private long storedTotal;
    private long expandedTotal;

    internal void Add(long stored, long expanded)
    {
        if (stored is < 0 or > MaxEntryBytes || expanded is < 0 or > MaxEntryBytes ||
            expanded > Math.Max(1024L * 1024, 1024 * stored) ||
            stored > MaxTotalBytes - storedTotal || expanded > MaxTotalBytes - expandedTotal)
            throw new InvalidDataException("本机封包超过单项大小、展开比例或累计读取上限。");
        storedTotal += stored;
        expandedTotal += expanded;
    }
}

internal sealed class LocalArchiveSampleBudget(int maxCount = 16)
{
    private const int MaxBytes = 16 * 1024 * 1024;
    private int count;
    private long storedBytes;
    private long expandedBytes;
    internal bool Complete => count == maxCount || storedBytes == MaxBytes || expandedBytes == MaxBytes;

    internal bool Take(long stored, long expanded)
    {
        if (expanded == 0 || Complete || stored > MaxBytes - storedBytes || expanded > MaxBytes - expandedBytes) return false;
        count++;
        storedBytes += stored;
        expandedBytes += expanded;
        return true;
    }
}

internal static partial class CatalogArchives
{
    internal static IEnumerable<LocalArchiveMember> ReadLocalClassicZip(FileStream file, string root, string tag,
        CancellationToken token, bool validateAllZipHeaders)
    {
        int expectedEntries = InspectLocalZipEnd(file, token);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true, ZipText(tag));
        if (zip.Entries.Count != expectedEntries) throw new InvalidDataException("本机 ZIP/AIR 中央目录数量不符。");
        var rows = new List<(ZipArchiveEntry Entry, string Name)>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var budget = new LocalArchiveReadBudget();
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
            if (entry.IsEncrypted || entry.CompressedLength > file.Length)
                throw new InvalidDataException("本机 ZIP/AIR 存在加密或范围无效的条目。");
            budget.Add(entry.CompressedLength, entry.Length);
            string name = LocalEngineArchiveReader.CheckName(root, entry.FullName, names);
            // Formal replay checks every local header. Dry-run checks them when it opens sampled entries.
            if (validateAllZipHeaders)
                using (entry.Open()) { }
            rows.Add((entry, name));
        }
        if (rows.Count == 0) throw new InvalidDataException("本机 ZIP/AIR 没有文件条目。");
        for (int i = 0; i < rows.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            int index = i;
            var (entry, name) = rows[i];
            // ZipArchive exposes verified member sizes, but not an absolute data offset.
            yield return new(index, name, null, entry.CompressedLength, entry.Length, () => new ResourceSlice(
                file.Name, name, 0, entry.CompressedLength, ReadZipEntry(entry, LocalArchiveReadBudget.MaxEntryBytes, token), tag)
            { OriginalName = entry.FullName, ArchiveIndex = index });
        }
    }

    private static int InspectLocalZipEnd(FileStream file, CancellationToken token)
    {
        // Check both the size and physical end of a single-disk central directory before ZipArchive allocates its entries.
        const int endRecordBytes = 22;
        int size = (int)Math.Min(file.Length, endRecordBytes + ushort.MaxValue);
        byte[] tail = LocalEngineArchiveReader.ReadRange(file, file.Length - size, size, token);
        for (int i = tail.Length - endRecordBytes; i >= 0; i--)
        {
            var record = tail.AsSpan(i, endRecordBytes);
            if (!record.StartsWith("PK\x05\x06"u8)) continue;
            int count = BinaryPrimitives.ReadUInt16LittleEndian(record[10..]);
            uint directorySize = BinaryPrimitives.ReadUInt32LittleEndian(record[12..]);
            uint directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(record[16..]);
            if (BinaryPrimitives.ReadUInt16LittleEndian(record[20..]) != tail.Length - i - endRecordBytes ||
                count is 0 or ushort.MaxValue || directoryOffset == uint.MaxValue || BinaryPrimitives.ReadUInt32LittleEndian(record[4..]) != 0 ||
                count != BinaryPrimitives.ReadUInt16LittleEndian(record[8..]) || directorySize < count * 46 ||
                directorySize > LocalArchiveReadBudget.MaxDirectoryBytes || (long)directoryOffset + directorySize != file.Length - size + i)
                throw new InvalidDataException("本机 ZIP/AIR 中央目录越界或采用未支持的分卷格式。");
            return count;
        }
        throw new InvalidDataException("本机 ZIP/AIR 未找到完整的中央目录尾记录。");
    }
}

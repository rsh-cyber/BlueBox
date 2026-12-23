using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static class DeclarativeArchiveReader
{
    internal const int MaxHeaderBytes = 64 * 1024;
    private const int MaxRecordBytes = 4096;
    private const int MaxNameBytes = 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private sealed record Entry(string Name, long Offset, int StoredLength, int ExpandedLength);

    internal static void Validate(DeclarativeArchiveSpec spec, Action<string>? invalidField = null)
    {
        if (spec.ByteOrder is not ("little" or "big"))
            throw Invalid("byteOrder", "声明式封包字节序须为 little 或 big。");
        if (!DeclarativeArchiveSpec.CompressionModes.Contains(spec.Compression, StringComparer.Ordinal))
            throw Invalid("compression", "未登记的声明式压缩方式。");
        ValidateField(spec.Count, MaxHeaderBytes, allow64: false, "count");
        const string badDirectory = "声明式封包目录起点或载荷基准无效。";
        if (spec.DirectoryOffset is < 0) throw Invalid("directoryOffset", badDirectory);
        if (spec.DirectoryOffsetFromEnd is <= 0) throw Invalid("directoryOffsetFromEnd", badDirectory);
        if (spec.PayloadOffsetBase < 0) throw Invalid("payloadOffsetBase", badDirectory);
        if ((spec.DirectoryOffset.HasValue ? 1 : 0) + (spec.DirectoryOffsetField != null ? 1 : 0) +
            (spec.DirectoryOffsetFromEnd.HasValue ? 1 : 0) > 1)
            throw Invalid("directoryOffset", badDirectory);
        if (spec.DirectoryOffsetField is { } tablePointer)
            ValidateField(tablePointer, MaxHeaderBytes, allow64: true, "directoryOffsetField");

        var entries = spec.Entries ?? throw Invalid("entries", "声明式封包缺少条目布局。");
        if (entries.NameEncoding is not ("utf-8" or "shift-jis"))
            throw Invalid("entries.nameEncoding", "声明式封包名称编码须为 utf-8 或 shift-jis。");
        if (entries.NameKind == "fixed")
        {
            if (entries.RecordSize is not (>= 1 and <= MaxRecordBytes) || entries.NameLength is not (>= 1 and <= MaxNameBytes) ||
                entries.NameOffset < 0 || entries.NameOffset > entries.RecordSize.Value - entries.NameLength.Value || entries.NameLengthWidth != null)
                throw Invalid("entries", "声明式封包定长名称或记录长度无效。");
        }
        else if (entries.NameKind is "length-prefixed" or "null-terminated")
        {
            if (entries.RecordSize != null || entries.NameLength != null || entries.NameOffset != 0 ||
                (entries.NameKind == "length-prefixed" ? entries.NameLengthWidth is not (null or 1 or 2 or 4) : entries.NameLengthWidth != null))
                throw Invalid("entries", "声明式封包变长名称字段无效。");
        }
        else throw Invalid("entries.nameKind", "未登记的声明式封包名称布局。");

        int limit = entries.RecordSize ?? MaxRecordBytes;
        ValidateField(entries.Offset, limit, allow64: true, "entries.offset");
        ValidateField(entries.StoredLength, limit, allow64: true, "entries.storedLength");
        var ranges = new List<(int Start, int End)> { (entries.Offset.Offset, FieldEnd(entries.Offset)),
            (entries.StoredLength.Offset, FieldEnd(entries.StoredLength)) };
        if (entries.ExpandedLength is { } expanded)
        {
            ValidateField(expanded, limit, allow64: true, "entries.expandedLength");
            ranges.Add((expanded.Offset, FieldEnd(expanded)));
        }
        else if (spec.Compression != "none") throw Invalid("entries.expandedLength", "压缩条目须声明展开长度字段。");
        if (entries.NameLength is int nameLength)
            ranges.Add((entries.NameOffset, entries.NameOffset + nameLength));
        ranges.Sort();
        for (int i = 1; i < ranges.Count; i++)
            if (ranges[i - 1].End > ranges[i].Start) throw Invalid("entries", "声明式封包条目字段相互重叠。");

        if (spec.SpecVersion is not (1 or 2))
            throw Invalid("specVersion", "声明式封包 specVersion 须为 1 或 2。");

        if (spec.SpecVersion == 1)
        {
            if (spec.DirectoryTransforms != null)
                throw Invalid("directoryTransforms", "specVersion=1 不支持 directoryTransforms，请改用 specVersion=2。");
            if (spec.DirectoryResetPerEntry != null)
                throw Invalid("directoryResetPerEntry", "specVersion=1 不支持 directoryResetPerEntry，请改用 specVersion=2。");
            if (spec.PayloadTransforms != null)
                throw Invalid("payloadTransforms", "specVersion=1 不支持 payloadTransforms，请改用 specVersion=2。");
            if (spec.CompressionParameters != null)
                throw Invalid("compressionParameters", "specVersion=1 不支持 compressionParameters，请改用 specVersion=2。");

            invalidField?.Invoke("declarativeSpec.directoryXorHex");
            LocalEngineArchiveReader.ParseHex(spec.DirectoryXorHex, "directoryXorHex");
            invalidField?.Invoke("declarativeSpec.payloadXorHex");
            LocalEngineArchiveReader.ParseHex(spec.PayloadXorHex, "payloadXorHex");
            return;
        }

        // specVersion == 2: strictly forbid legacy XOR fields to prevent double-XOR mistakes.
        if (spec.DirectoryXorHex != null)
            throw Invalid("directoryXorHex", "specVersion=2 禁止同时使用 directoryXorHex，请改用 directoryTransforms。");
        if (spec.PayloadXorHex != null)
            throw Invalid("payloadXorHex", "specVersion=2 禁止同时使用 payloadXorHex，请改用 payloadTransforms。");
        DeclarativeTransformPipeline.ValidateTransforms(spec.DirectoryTransforms, "directoryTransforms", invalidField);
        DeclarativeTransformPipeline.ValidateTransforms(spec.PayloadTransforms, "payloadTransforms", invalidField);
        if (spec.CompressionParameters is { } lzssParams)
        {
            if (spec.Compression != "lzss")
                throw Invalid("compressionParameters", "compressionParameters 仅在 compression=lzss 时可用。");
            DeclarativeTransformPipeline.ValidateCompressionParameters(lzssParams, invalidField);
        }

        InvalidDataException Invalid(string field, string message)
        {
            invalidField?.Invoke("declarativeSpec." + field);
            return new(message);
        }

        void ValidateField(DeclarativeArchiveField? field, int limit, bool allow64, string label)
        {
            if (field == null || (field.Width is not (2 or 4) && (!allow64 || field.Width != 8)) ||
                field.Offset < 0 || field.Offset > limit - field.Width)
                throw Invalid(label, "声明式封包整数字段超出范围或位宽无效：" + label);
        }
    }

    internal static long ResolveDirectoryStart(FileStream file, DeclarativeArchiveSpec spec, out int headerEnd)
    {
        bool big = spec.ByteOrder == "big";
        headerEnd = FieldEnd(spec.Count);
        long start = spec.DirectoryOffset ?? headerEnd;
        if (spec.DirectoryOffsetField is { } pointer)
        {
            headerEnd = Math.Max(headerEnd, FieldEnd(pointer));
            ulong target = HeaderField(file, pointer, big);
            if (target > (ulong)file.Length) throw new InvalidDataException("声明式封包目录指针越界。");
            start = (long)target;
        }
        else if (spec.DirectoryOffsetFromEnd is long distance) start = file.Length - distance;
        if (start < headerEnd || start >= file.Length) throw new InvalidDataException("声明式封包目录起点越界。");
        return start;
    }

    internal static IEnumerable<LocalArchiveMember> ReadMembers(FileStream file, string root, DeclarativeArchiveSpec spec,
        CancellationToken token)
    {
        var rows = ReadDirectory(file, root, spec, token);
        byte[] v1PayloadKey = spec.SpecVersion == 1 ? LocalEngineArchiveReader.ParseHex(spec.PayloadXorHex, "payloadXorHex") : [];
        for (int i = 0; i < rows.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            int index = i;
            var row = rows[i];
            yield return new(index, row.Name, row.Offset, row.StoredLength, row.ExpandedLength, () => Decode(row, index));
        }

        ResourceSlice Decode(Entry row, int index)
        {
            byte[]? decoded = null;
            byte xor = 0;
            bool useV1SingleByteShortcut = spec.SpecVersion == 1 && spec.Compression == "none" && v1PayloadKey.Length == 1;
            bool usePipeline = spec.SpecVersion == 2
                ? spec.Compression != "none" || spec.PayloadTransforms is { Length: > 0 }
                : spec.Compression != "none" || v1PayloadKey.Length > 1;

            if (usePipeline)
            {
                byte[] stored = LocalEngineArchiveReader.ReadRange(file, row.Offset, row.StoredLength, token);
                decoded = DeclarativeTransformPipeline.DecodePayloadSlice(stored, row.ExpandedLength, spec, token);
            }
            else if (useV1SingleByteShortcut)
            {
                xor = v1PayloadKey[0];
            }

            return new ResourceSlice(file.Name, row.Name, row.Offset, row.StoredLength, decoded, "local-declarative")
            {
                XorKey = xor, ArchiveIndex = index, OriginalName = row.Name
            };
        }
    }

    private static List<Entry> ReadDirectory(FileStream file, string root, DeclarativeArchiveSpec spec,
        CancellationToken token)
    {
        bool big = spec.ByteOrder == "big";
        ulong count = HeaderField(file, spec.Count, big);
        if (count is 0 or > LocalArchiveReadBudget.MaxEntries)
            throw new InvalidDataException("声明式封包条目数超出范围。");

        // Match evidence can include bytes in the directory, especially when inferred from a source prefix.
        long start = ResolveDirectoryStart(file, spec, out int headerEnd);

        var layout = spec.Entries;
        int metadataSize = Math.Max(FieldEnd(layout.Offset), FieldEnd(layout.StoredLength));
        if (layout.ExpandedLength is { } expanded) metadataSize = Math.Max(metadataSize, FieldEnd(expanded));
        int recordMinimum = layout.RecordSize ?? (metadataSize + (layout.NameLengthWidth ?? 1) + 1);
        long available = Math.Min(file.Length - start, LocalArchiveReadBudget.MaxDirectoryBytes);
        if (recordMinimum * (long)count > available) throw new InvalidDataException("声明式封包目录超出范围或读取预算。");

        var budget = new LocalArchiveReadBudget();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<Entry>((int)count);
        var encoding = layout.NameEncoding == "shift-jis" ? DataJson.Japanese : Utf8;
        byte[] record = new byte[layout.RecordSize ?? metadataSize];
        Span<byte> nameBuffer = stackalloc byte[MaxNameBytes];
        Span<byte> prefix = stackalloc byte[4];
        bool resetPerEntry = spec.SpecVersion == 2 && spec.DirectoryResetPerEntry == true;
        var dirTransform = DeclarativeTransformPipeline.CreateDirectorySession(spec);
        file.Position = start;
        for (int i = 0; i < (int)count; i++)
        {
            token.ThrowIfCancellationRequested();
            long entryStart = file.Position;
            scoped ReadOnlySpan<byte> nameBytes;
            if (layout.RecordSize != null)
            {
                ReadDirectoryBytes(record, entryStart);
                var nameField = record.AsSpan(layout.NameOffset, layout.NameLength!.Value);
                int terminator = nameField.IndexOf((byte)0);
                nameBytes = terminator >= 0 ? nameField[..terminator] : nameField;
            }
            else
            {
                int nameLength;
                if (layout.NameKind == "length-prefixed")
                {
                    var lengthBytes = prefix[..(layout.NameLengthWidth ?? 1)];
                    ReadDirectoryBytes(lengthBytes, entryStart);
                    ulong length = Number(lengthBytes, big);
                    if (length is 0 or > MaxNameBytes) throw new InvalidDataException("声明式封包名称长度超出范围。");
                    nameLength = (int)length;
                    ReadDirectoryBytes(nameBuffer[..nameLength], entryStart);
                }
                else
                {
                    nameLength = 0;
                    while (true)
                    {
                        ReadDirectoryBytes(prefix[..1], entryStart);
                        if (prefix[0] == 0) break;
                        if (nameLength == MaxNameBytes) throw new InvalidDataException("声明式封包名称未在上限内终止。");
                        nameBuffer[nameLength++] = prefix[0];
                    }
                }
                nameBytes = nameBuffer[..nameLength];
                ReadDirectoryBytes(record, entryStart);
            }

            string name;
            try { name = LocalEngineArchiveReader.CheckName(root, encoding.GetString(nameBytes), names); }
            catch (DecoderFallbackException error)
            {
                throw new InvalidDataException($"声明式封包条目 {i + 1} 不符合名称编码。", error);
            }
            ulong relative = EntryNumber(record, layout.Offset, big);
            ulong stored = EntryNumber(record, layout.StoredLength, big);
            ulong expandedLength = layout.ExpandedLength is { } field ? EntryNumber(record, field, big) : stored;
            if (spec.PayloadOffsetBase > file.Length || relative > (ulong)(file.Length - spec.PayloadOffsetBase) ||
                stored > LocalArchiveReadBudget.MaxEntryBytes || expandedLength > LocalArchiveReadBudget.MaxEntryBytes)
                throw new InvalidDataException($"声明式封包条目 {i + 1} 的载荷偏移或长度越界。");
            long offset = spec.PayloadOffsetBase + (long)relative;
            if (offset < headerEnd || stored > (ulong)(file.Length - offset) ||
                (spec.Compression == "none" ? expandedLength != stored : stored == 0 || expandedLength == 0))
                throw new InvalidDataException($"声明式封包条目 {i + 1} 的载荷范围或展开长度无效。");
            budget.Add((long)stored, (long)expandedLength);
            rows.Add(new(name, offset, (int)stored, (int)expandedLength));
        }
        long end = file.Position;
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (row.Offset < end && row.Offset + row.StoredLength > start)
                throw new InvalidDataException("声明式封包目录与载荷范围重叠。");
        }
        return rows;

        void ReadDirectoryBytes(Span<byte> bytes, long entryStart)
        {
            long fileRelative = file.Position - start;
            if (bytes.Length > available - fileRelative) throw new InvalidDataException("声明式封包目录超出范围或读取预算。");
            long transformPosition = resetPerEntry ? file.Position - entryStart : fileRelative;
            file.ReadExactly(bytes);
            dirTransform.Transform(bytes, transformPosition, token);
        }
    }

    private static int FieldEnd(DeclarativeArchiveField field) => field.Offset + field.Width;

    private static ulong HeaderField(FileStream file, DeclarativeArchiveField field, bool big)
    {
        if (FieldEnd(field) > file.Length) throw new InvalidDataException("声明式封包头部字段被截断。");
        file.Position = field.Offset;
        Span<byte> scratch = stackalloc byte[8];
        var bytes = scratch[..field.Width];
        file.ReadExactly(bytes);
        return Number(bytes, big);
    }

    private static ulong EntryNumber(ReadOnlySpan<byte> record, DeclarativeArchiveField field, bool big) =>
        Number(record.Slice(field.Offset, field.Width), big);

    private static ulong Number(ReadOnlySpan<byte> bytes, bool big) => bytes.Length switch
    {
        1 => bytes[0],
        2 => big ? BinaryPrimitives.ReadUInt16BigEndian(bytes) : BinaryPrimitives.ReadUInt16LittleEndian(bytes),
        4 => big ? BinaryPrimitives.ReadUInt32BigEndian(bytes) : BinaryPrimitives.ReadUInt32LittleEndian(bytes),
        8 => big ? BinaryPrimitives.ReadUInt64BigEndian(bytes) : BinaryPrimitives.ReadUInt64LittleEndian(bytes),
        _ => throw new InvalidDataException("声明式封包整数字段位宽无效。")
    };
}

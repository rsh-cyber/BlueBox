using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal sealed record SiglusSceneEntry(int Index, string Name, long Offset, int StoredSize);
internal sealed record SiglusSceneFile(SiglusSceneEntry Entry, byte[] Data);
internal sealed record SiglusGameexe(string Text, string Title, IReadOnlyDictionary<string, string> Settings,
    IReadOnlyDictionary<int, string> Characters, bool UsesExtraKey);

internal static class SiglusArchive
{
    internal const int SceneHeaderSize = 92;
    private const int RecordSize = 8;
    private const int LzssHeaderSize = 8;
    private const int MinimumLzssSize = LzssHeaderSize + 2;
    private const int GameexeHeaderSize = 8;
    private const int MaximumEntries = 100_000;
    private const int MaximumSceneNameLength = 252;
    private const int MaximumSceneBytes = 64 * 1024 * 1024;
    private const int MaximumSceneStoredBytes = MaximumSceneBytes + MaximumSceneBytes / 8 + LzssHeaderSize + 1;
    private const int MaximumPackDecodedBytes = 512 * 1024 * 1024;
    internal const int MaximumGameexeBytes = 16 * 1024 * 1024;
    private static readonly UnicodeEncoding StrictUtf16 = new(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);

    private readonly record struct Table(int Offset, int Count);
    private readonly record struct SceneHeader(Table PropertyNameIndex, Table PropertyNames, int PropertyNamesEnd,
        Table CommandNameIndex, Table CommandNames, Table SceneNameIndex, Table SceneNames, Table SceneIndex,
        Table SceneData, bool UsesExtraKey);

    internal static bool TrySceneHeader(ReadOnlySpan<byte> header, long fileLength)
        => TrySceneHeader(header, fileLength, out _);

    private static bool TrySceneHeader(ReadOnlySpan<byte> header, long fileLength, out SceneHeader layout)
    {
        layout = default;
        if (fileLength < SceneHeaderSize || header.Length < SceneHeaderSize || ReadInt(header, 0) != SceneHeaderSize)
            return false;

        // The first ten pairs are the include, scene-name and scene-data tables in file order.
        // https://github.com/Jirehlov/SiglusSceneScriptUtility/blob/main/src/siglus_ssu/pck.py
        int mode = ReadInt(header, 84);
        int sourceHeaderSize = ReadInt(header, 88);
        if (mode is not (0 or 1) || sourceHeaderSize < 0 || sourceHeaderSize > fileLength)
            return false;

        Span<Table> tables = stackalloc Table[10];
        tables.Clear();
        ReadOnlySpan<int> minimumRecordSizes = [8, 8, 0, 8, 8, 0, 8, 2, 8, MinimumLzssSize];
        long previousEnd = SceneHeaderSize;
        for (int i = 0; i < tables.Length; ++i)
        {
            int field = 4 + i * RecordSize;
            int offset = ReadInt(header, field);
            int count = ReadInt(header, field + 4);
            if (count == 0 && offset == 0)
                continue;
            if (count is < 0 or > MaximumEntries || offset < previousEnd)
                return false;

            previousEnd = offset + (long)count * minimumRecordSizes[i];
            if (previousEnd > fileLength)
                return false;
            tables[i] = new(offset, count);
        }

        int sceneCount = tables[9].Count;
        if (sceneCount == 0 || tables[6].Count != sceneCount || tables[7].Count != sceneCount || tables[8].Count != sceneCount
            || tables[0].Count != tables[1].Count || tables[1].Count != tables[2].Count
            || tables[3].Count != tables[4].Count || tables[4].Count != tables[5].Count)
            return false;

        int propertyNamesEnd = tables[3].Offset == 0 ? tables[6].Offset : tables[3].Offset;
        layout = new(tables[1], tables[2], propertyNamesEnd, tables[4], tables[5], tables[6], tables[7], tables[8],
            tables[9], mode == 1);
        return true;
    }

    internal static bool TryGameexeHeader(ReadOnlySpan<byte> header, long fileLength)
    {
        if (header.Length < GameexeHeaderSize || fileLength is < GameexeHeaderSize or > MaximumGameexeBytes ||
            ReadInt(header, 0) != 0 || ReadInt(header, 4) is not (0 or 1))
            return false;

        bool usesExtraKey = ReadInt(header, 4) == 1;
        if (fileLength == GameexeHeaderSize)
            return !usesExtraKey;
        if (fileLength < GameexeHeaderSize + MinimumLzssSize)
            return false;
        if (usesExtraKey || header.Length < GameexeHeaderSize + LzssHeaderSize)
            return true;

        Span<byte> sizes = stackalloc byte[LzssHeaderSize];
        header.Slice(GameexeHeaderSize, LzssHeaderSize).CopyTo(sizes);
        Xor(sizes, SiglusKeyCatalog.GameexeMask, []);
        return ReadInt(sizes, 0) == fileLength - GameexeHeaderSize
            && ReadInt(sizes, 4) is > 0 and <= MaximumGameexeBytes && (ReadInt(sizes, 4) & 1) == 0;
    }

    internal static bool TryReadSceneDirectory(Stream source, out IReadOnlyList<SiglusSceneEntry> entries,
        out bool requiresExtraKey, out string diagnostic, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        entries = [];
        requiresExtraKey = false;
        if (!source.CanRead || !source.CanSeek)
            return Fail("Siglus 场景包需要可定位的只读来源。", out diagnostic);

        try
        {
            long sourceLength = source.Length;
            if (sourceLength < SceneHeaderSize)
                return Fail("Siglus 场景包头不完整。", out diagnostic);

            Span<byte> header = stackalloc byte[SceneHeaderSize];
            ReadAt(source, 0, header);
            if (!TrySceneHeader(header, sourceLength, out var layout))
                return Fail("Siglus 场景包头的长度、计数、表范围或附加密钥标记无效。", out diagnostic);
            if (!IncludeNamesWithinSection(source, layout.PropertyNameIndex, layout.PropertyNames, layout.PropertyNamesEnd, token)
                || !IncludeNamesWithinSection(source, layout.CommandNameIndex, layout.CommandNames, layout.SceneNameIndex.Offset, token))
                return Fail("Siglus 场景包的公共属性或命令名称表越界。", out diagnostic);

            byte[] nameRecords = ReadTable(source, layout.SceneNameIndex);
            byte[] dataRecords = ReadTable(source, layout.SceneIndex);
            Span<byte> nameBytes = stackalloc byte[MaximumSceneNameLength * 2];
            var indexedEntries = new SiglusSceneEntry[layout.SceneData.Count];
            var nameRanges = new (long Offset, long Length)[indexedEntries.Length];
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int index = 0; index < indexedEntries.Length; ++index)
            {
                token.ThrowIfCancellationRequested();
                int row = index * RecordSize;
                int nameRelative = ReadInt(nameRecords, row);
                int charCount = ReadInt(nameRecords, row + 4);
                long nameOffset = layout.SceneNames.Offset + 2L * nameRelative;
                int relative = ReadInt(dataRecords, row);
                int size = ReadInt(dataRecords, row + 4);
                long offset = layout.SceneData.Offset + (long)relative;
                if (nameRelative < 0 || charCount is <= 0 or > MaximumSceneNameLength
                    || nameOffset + 2L * charCount > layout.SceneIndex.Offset
                    || relative < 0 || size < MinimumLzssSize || offset > sourceLength - size)
                    return Fail($"Siglus 场景索引 {index} 的名称或数据越界。", out diagnostic);

                Span<byte> name = nameBytes[..(charCount * 2)];
                ReadAt(source, nameOffset, name);
                string text = StrictUtf16.GetString(name);
                if (!IsSceneName(text) || !names.Add(text))
                    return Fail($"Siglus 场景索引 {index} 的名称不安全或重复。", out diagnostic);

                nameRanges[index] = (nameOffset, name.Length);
                indexedEntries[index] = new(index, text, offset, size);
            }

            if (HasOverlaps(nameRanges) || HasOverlaps(indexedEntries.Select(entry => (entry.Offset, (long)entry.StoredSize))))
                return Fail("Siglus 场景名称或数据范围重叠。", out diagnostic);

            // The optional original-source tail is outside runtime scene data. Some localized
            // archives preserve its header size but omit the tail itself.
            entries = indexedEntries;
            requiresExtraKey = layout.UsesExtraKey;
            diagnostic = "";
            return true;
        }
        catch (DecoderFallbackException)
        {
            return Fail("Siglus 场景名称含有无效的 UTF-16LE。", out diagnostic);
        }
        catch (IOException exception)
        {
            return Fail($"读取 Siglus 场景目录失败：{exception.Message}", out diagnostic);
        }
    }

    internal static bool TryReadScenes(Stream source, ReadOnlySpan<byte> companionConfig, out IReadOnlyList<SiglusSceneFile> scenes,
        out string diagnostic, IReadOnlyList<byte[]>? keyCandidates = null, CancellationToken cancellationToken = default)
        => TryReadScenes(source, companionConfig, out scenes, out _, out diagnostic, keyCandidates, cancellationToken);

    internal static bool TryReadScenes(Stream source, ReadOnlySpan<byte> companionConfig, out IReadOnlyList<SiglusSceneFile> scenes,
        out SiglusGameexe? config, out string diagnostic, IReadOnlyList<byte[]>? keyCandidates = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        scenes = [];
        config = null;
        if (!TryReadSceneDirectory(source, out var entries, out bool requiresExtraKey, out diagnostic, cancellationToken))
            return false;

        if (requiresExtraKey)
            return TryReadKeyedPair(source, entries, companionConfig, keyCandidates, true, out scenes, out config, out diagnostic, cancellationToken);

        if (!TryReadScenePayloads(source, entries, [], true, out scenes, out diagnostic, cancellationToken))
            return false;
        if (TryGameexeHeader(companionConfig, companionConfig.Length) && ReadInt(companionConfig, 4) == 0)
            _ = TryDecodeGameexe(companionConfig, [], out config, cancellationToken);
        return true;
    }

    internal static bool TryReadGameexe(ReadOnlySpan<byte> bytes, [NotNullWhen(true)] out SiglusGameexe? config, out string diagnostic,
        IReadOnlyList<byte[]>? keyCandidates = null, Stream? companionScenes = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        config = null;
        diagnostic = "";
        if (!TryGameexeHeader(bytes, bytes.Length))
            return Fail("Gameexe 配置头或压缩长度无效。", out diagnostic);
        if (ReadInt(bytes, 4) == 0)
        {
            if (TryDecodeGameexe(bytes, [], out config, cancellationToken))
                return true;
            return Fail("Gameexe 的 LZSS 或 UTF-16LE 配置无效。", out diagnostic);
        }
        if (companionScenes is null || !TryReadSceneDirectory(companionScenes, out var entries, out bool keyed, out _, cancellationToken) || !keyed)
            return Fail("Gameexe 附加密钥待核，缺少可用于交叉校验的加密场景包。", out diagnostic);

        return TryReadKeyedPair(companionScenes, entries, bytes, keyCandidates, false, out _, out config, out diagnostic, cancellationToken);
    }

    private static bool TryReadKeyedPair(Stream source, IReadOnlyList<SiglusSceneEntry> entries, ReadOnlySpan<byte> companionConfig,
        IReadOnlyList<byte[]>? keyCandidates, bool keepScenes, out IReadOnlyList<SiglusSceneFile> scenes,
        [NotNullWhen(true)] out SiglusGameexe? config, out string diagnostic, CancellationToken token)
    {
        scenes = [];
        config = null;
        if (!TryGameexeHeader(companionConfig, companionConfig.Length) || ReadInt(companionConfig, 4) != 1)
            return Fail("Siglus 配置或剧本的附加密钥待核，缺少可交叉校验的加密 Gameexe 配置。", out diagnostic);

        IReadOnlyList<SiglusSceneFile> verifiedScenes = [];
        SiglusGameexe? verifiedConfig = null;
        string reason = "";
        foreach (byte[] key in SiglusKeyCatalog.DistinctCandidates(keyCandidates))
        {
            token.ThrowIfCancellationRequested();
            if (!TryDecodeGameexe(companionConfig, key, out var candidateConfig, token) || candidateConfig.Settings.Count == 0)
                continue;
            if (!TryReadScenePayloads(source, entries, key, keepScenes, out var candidateScenes, out reason, token))
                continue;
            if (verifiedConfig is not null)
                return Fail("Siglus 附加密钥待核，多个不同候选通过了配置与场景验证。", out diagnostic);
            verifiedConfig = candidateConfig;
            verifiedScenes = candidateScenes;
        }

        if (verifiedConfig is null)
        {
            const string unverified = "Siglus 附加密钥待核，暂无候选同时通过 Gameexe 配置及全部场景校验。";
            return Fail(reason.Length == 0 ? unverified : $"{unverified} {reason}", out diagnostic);
        }

        scenes = verifiedScenes;
        config = verifiedConfig;
        diagnostic = "";
        return true;
    }

    private static bool TryReadScenePayloads(Stream source, IReadOnlyList<SiglusSceneEntry> entries, ReadOnlySpan<byte> key,
        bool keepScenes, out IReadOnlyList<SiglusSceneFile> scenes, out string diagnostic, CancellationToken token)
    {
        scenes = [];
        var decoded = new List<SiglusSceneFile>(keepScenes ? entries.Count : 0);
        long decodedLength = 0;
        try
        {
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                if (entry.StoredSize > MaximumSceneStoredBytes)
                    return Fail($"Siglus 场景 {entry.Name} 超出解码大小上限。", out diagnostic);

                byte[] stored = new byte[entry.StoredSize];
                ReadAt(source, entry.Offset, stored);
                if (!TryDecodeScene(stored, key, out byte[]? scene, token))
                    return Fail($"Siglus 场景 {entry.Name} 的 LZSS 数据或编译场景结构无效。", out diagnostic);

                decodedLength += scene.Length;
                if (decodedLength > MaximumPackDecodedBytes)
                    return Fail("Siglus 场景包超出本次解码数据量上限。", out diagnostic);
                if (keepScenes)
                    decoded.Add(new(entry, scene));
            }
        }
        catch (IOException exception)
        {
            return Fail($"读取 Siglus 场景数据失败：{exception.Message}", out diagnostic);
        }

        scenes = decoded;
        diagnostic = "";
        return true;
    }

    private static bool TryDecodeScene(byte[] stored, ReadOnlySpan<byte> key, [NotNullWhen(true)] out byte[]? scene,
        CancellationToken token)
    {
        if (key.IsEmpty && stored.Length <= MaximumSceneBytes && SiglusCompiledScene.IsValid(stored))
        {
            scene = stored;
            return true;
        }
        if (key.IsEmpty && TryLzss(stored, MaximumSceneBytes, out scene, token) && SiglusCompiledScene.IsValid(scene))
            return true;

        Xor(stored, SiglusKeyCatalog.SceneMask, key);
        return TryLzss(stored, MaximumSceneBytes, out scene, token) && SiglusCompiledScene.IsValid(scene);
    }

    private static bool TryDecodeGameexe(ReadOnlySpan<byte> source, ReadOnlySpan<byte> key,
        [NotNullWhen(true)] out SiglusGameexe? config, CancellationToken token)
    {
        config = null;
        if (source.Length == GameexeHeaderSize)
        {
            config = new("", "", ReadOnlyDictionary<string, string>.Empty, ReadOnlyDictionary<int, string>.Empty, false);
            return true;
        }

        ReadOnlySpan<byte> encrypted = source[GameexeHeaderSize..];
        Span<byte> sizeHeader = stackalloc byte[LzssHeaderSize];
        encrypted[..LzssHeaderSize].CopyTo(sizeHeader);
        Xor(sizeHeader, SiglusKeyCatalog.GameexeMask, key);
        int originalSize = ReadInt(sizeHeader, 4);
        if (ReadInt(sizeHeader, 0) != encrypted.Length || originalSize is <= 0 or > MaximumGameexeBytes || (originalSize & 1) != 0)
            return false;

        byte[] packed = encrypted.ToArray();
        Xor(packed, SiglusKeyCatalog.GameexeMask, key);
        if (!TryLzss(packed, MaximumGameexeBytes, out byte[]? raw, token))
            return false;
        try
        {
            return TryParseConfiguration(StrictUtf16.GetString(raw), !key.IsEmpty, out config);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static bool TryParseConfiguration(string text, bool usesExtraKey, [NotNullWhen(true)] out SiglusGameexe? config)
    {
        config = null;
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var conflicting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            if (line.Any(character => char.IsControl(character) && character != '\t'))
                return false;
            ReadOnlySpan<char> trimmed = line.AsSpan().Trim();
            if (trimmed.StartsWith("\uFEFF", StringComparison.Ordinal))
                trimmed = trimmed[1..].TrimStart();
            if (trimmed.IsEmpty)
                continue;
            if (trimmed[0] == '#')
                trimmed = trimmed[1..].TrimStart();
            int equals = trimmed.IndexOf('=');
            if (equals <= 0)
                return false;
            ReadOnlySpan<char> key = trimmed[..equals].TrimEnd();
            ReadOnlySpan<char> value = trimmed[(equals + 1)..].Trim();
            if (!IsConfigurationKey(key) || !HasBalancedQuotes(value))
                return false;
            string name = key.ToString();
            string setting = value.ToString();
            if (settings.TryGetValue(name, out string? prior) && !string.Equals(prior, setting, StringComparison.Ordinal))
                conflicting.Add(name);
            settings[name] = setting;
        }

        if (settings.Count == 0)
            return false;
        string title = "";
        if (!conflicting.Contains("GAMENAME") && settings.TryGetValue("GAMENAME", out string? titleSetting))
        {
            if (TryQuotedField(titleSetting, out string quoted, out var remainder) && remainder.IsEmpty)
                title = quoted;
            else if (!titleSetting.Contains('"'))
                title = titleSetting;
        }

        var characters = new Dictionary<int, string>();
        if (!conflicting.Contains("CHRKOE.CNT") && settings.TryGetValue("CHRKOE.CNT", out string? countSetting)
            && int.TryParse(countSetting, NumberStyles.None, CultureInfo.InvariantCulture, out int count))
        {
            // CHRKOE slots report the display names configured for the engine's voice controls.
            const string prefix = "CHRKOE.";
            var unresolved = new HashSet<int>();
            foreach (var (setting, value) in settings)
            {
                if (!setting.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    || !int.TryParse(setting.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int index)
                    || index >= count)
                    continue;
                if (conflicting.Contains(setting) || !TryQuotedField(value, out var name, out var remainder)
                    || string.IsNullOrWhiteSpace(name) || !remainder.StartsWith(",", StringComparison.Ordinal)
                    || (characters.TryGetValue(index, out var prior) && !string.Equals(prior, name, StringComparison.Ordinal)))
                    unresolved.Add(index);
                else
                    characters[index] = name;
            }
            foreach (int index in unresolved)
                characters.Remove(index);
        }

        config = new(text, title, new ReadOnlyDictionary<string, string>(settings), new ReadOnlyDictionary<int, string>(characters),
            usesExtraKey);
        return true;
    }

    private static bool IsConfigurationKey(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty || !(char.IsAsciiLetterOrDigit(name[0]) || name[0] == '_'))
            return false;
        foreach (char character in name)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('_' or '.' or '[' or ']' or ' ' or '\t' or '-'))
                return false;
        }
        return true;
    }

    private static bool HasBalancedQuotes(ReadOnlySpan<char> value)
    {
        bool quoted = false;
        for (int index = 0; index < value.Length; index++)
        {
            if (quoted && value[index] == '\\' && index + 1 < value.Length && value[index + 1] is '\\' or '"')
                index++;
            else if (value[index] == '"')
                quoted = !quoted;
        }
        return !quoted;
    }

    private static bool TryQuotedField(ReadOnlySpan<char> value, out string text, out ReadOnlySpan<char> remainder)
    {
        text = "";
        remainder = default;
        if (value.IsEmpty || value[0] != '"')
            return false;
        var field = new StringBuilder();
        for (int index = 1; index < value.Length; index++)
        {
            if (value[index] == '"')
            {
                text = field.ToString();
                remainder = value[(index + 1)..].TrimStart();
                return true;
            }
            if (value[index] == '\\' && index + 1 < value.Length && value[index + 1] is '\\' or '"')
                index++;
            field.Append(value[index]);
        }
        return false;
    }

    private static bool TryLzss(ReadOnlySpan<byte> packed, int outputLimit, [NotNullWhen(true)] out byte[]? result,
        CancellationToken token)
    {
        result = null;
        if (packed.Length < MinimumLzssSize || ReadInt(packed, 0) != packed.Length)
            return false;
        int outputLength = ReadInt(packed, 4);
        if (outputLength <= 0 || outputLength > outputLimit || outputLength > (packed.Length - LzssHeaderSize) * 8L)
            return false;

        // Each flag byte covers eight tokens, low bit first. History words encode
        // a 12-bit backward distance and a 4-bit length minus two.
        byte[] output = new byte[outputLength];
        int input = LzssHeaderSize;
        int written = 0;
        int nextCancellation = 0;
        int bitsUsed = 0;
        while (written < output.Length)
        {
            if (written >= nextCancellation)
            {
                token.ThrowIfCancellationRequested();
                nextCancellation = written + 64 * 1024;
            }
            if (input >= packed.Length)
                return false;
            int flags = packed[input++];
            for (bitsUsed = 0; bitsUsed < 8 && written < output.Length; bitsUsed++, flags >>= 1)
            {
                if ((flags & 1) != 0)
                {
                    if (input >= packed.Length)
                        return false;
                    output[written++] = packed[input++];
                }
                else
                {
                    if (input > packed.Length - 2)
                        return false;
                    int history = BinaryPrimitives.ReadUInt16LittleEndian(packed[input..]);
                    input += 2;
                    int distance = history >> 4;
                    int count = (history & 15) + 2;
                    if (distance == 0 || distance > written || count > output.Length - written)
                        return false;
                    int end = written + count;
                    for (; written < end; written++)
                        output[written] = output[written - distance];
                }
            }
            if (flags != 0)
                return false;
        }

        // The standard writer may emit one empty flag group after a full group.
        if (input != packed.Length && (bitsUsed != 8 || input != packed.Length - 1 || packed[input] != 0))
            return false;
        result = output;
        return true;
    }

    private static bool IncludeNamesWithinSection(Stream source, Table index, Table names, int nextSection, CancellationToken token)
    {
        if (index.Count == 0)
            return true;
        byte[] table = ReadTable(source, index);
        for (int row = 0; row < table.Length; row += RecordSize)
        {
            token.ThrowIfCancellationRequested();
            int offset = ReadInt(table, row);
            int length = ReadInt(table, row + 4);
            if (offset < 0 || length < 0 || names.Offset + 2L * (offset + (long)length) > nextSection)
                return false;
        }
        return true;
    }

    private static byte[] ReadTable(Stream source, Table table)
    {
        byte[] records = new byte[table.Count * RecordSize];
        ReadAt(source, table.Offset, records);
        return records;
    }

    private static void ReadAt(Stream source, long offset, Span<byte> bytes)
    {
        source.Position = offset;
        source.ReadExactly(bytes);
    }

    private static bool IsSceneName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.EndsWith(' ') || name.EndsWith('.')
            || name.Any(character => char.IsControl(character) || "<>:\"/\\|?*".Contains(character)))
            return false;
        try
        {
            _ = SafeFiles.Child(Path.GetTempPath(), name + ".ss");
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static bool HasOverlaps(IEnumerable<(long Offset, long Length)> ranges)
    {
        long previousEnd = 0;
        foreach (var (offset, length) in ranges.OrderBy(range => range.Offset))
        {
            if (offset < previousEnd)
                return true;
            previousEnd = offset + length;
        }
        return false;
    }

    private static void Xor(Span<byte> bytes, ReadOnlySpan<byte> mask, ReadOnlySpan<byte> key)
    {
        for (int index = 0; index < bytes.Length; index++)
            bytes[index] ^= mask[index & 0xff];
        if (!key.IsEmpty)
        {
            for (int index = 0; index < bytes.Length; index++)
                bytes[index] ^= key[index & 0x0f];
        }
    }

    private static bool Fail(string message, out string diagnostic)
    {
        diagnostic = message;
        return false;
    }

    private static int ReadInt(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data[offset..]);
}

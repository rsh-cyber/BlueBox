using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static class CatSystemArchive
{
    private const int NameSize = 64;
    private const int RecordSize = NameSize + 8;
    private const int MaxEntries = 200_000;
    private const int MaxExecutables = 128;
    private const int MaxCandidates = 32;
    private sealed record Location(uint Offset, uint Length, string? PayloadExtension);
    private sealed record DirectoryKey(uint Seed, HashSet<string> Sources);
    private sealed record EncryptedIndex(ArchiveBlowfish Cipher, Location[] Locations, string[] Names, string[] KeySources);

    internal static bool IsEncrypted(ReadOnlySpan<byte> firstRecord) => firstRecord.StartsWith("__key__.dat\0"u8);

    internal static (int Entries, string Warning) InspectEncrypted(string path, string gameRoot, CancellationToken token = default)
    {
        try
        {
            var index = OpenEncrypted(path, gameRoot, token);
            int corroborated = index.Locations.Count(location => location.PayloadExtension != null);
            int remaining = index.Names.Length - corroborated;
            string warning = remaining == 0 ? "" :
                $"KIF 独立载荷类型对照 {corroborated} 条，其余 {remaining} 条文件名按同一 V_CODE2 解码。";
            return (index.Names.Length, warning);
        }
        catch (InvalidDataException error) { return (0, error.Message); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (0, "无法读取 KIF 加密目录或密钥来源。"+error.Message);
        }
    }

    internal static IEnumerable<ResourceSlice> ReadEncrypted(string path, string gameRoot, CancellationToken token)
    {
        var index = OpenEncrypted(path, gameRoot, token);
        for (int i = 0; i < index.Names.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            string name = index.Names[i];
            var location = index.Locations[i];
            yield return new(path, name, location.Offset, location.Length, Decoder: "KIF")
            {
                ArchiveIndex = i + 1,
                ArchiveLayout = "KIF/Blowfish",
                OriginalName = name,
                RequiredSourcePaths = index.KeySources,
                Regions = [new SourceRegion(path, location.Offset, location.Length)
                {
                    BlockDecoder = (bytes, cancellation) => index.Cipher.DecodeLittleEndianWords(bytes[..(bytes.Length & ~7)], cancellation)
                }]
            };
        }
    }

    private static EncryptedIndex OpenEncrypted(string path, string gameRoot, CancellationToken token)
    {
        ProjectOrganizer.CheckPath(gameRoot, path);
        using var input = File.OpenRead(path);
        Span<byte> header = stackalloc byte[8];
        input.ReadExactly(header);
        uint count = U32(header[4..]);
        if (!header.StartsWith("KIF\0"u8) || count == 0 || count > MaxEntries)
            throw new InvalidDataException("KIF 加密目录表头或条目数无效。");
        if (count == 1)
            throw new InvalidDataException("KIF 密钥目录仅有 __key__.dat，没有可核验的资源条目。");
        int tableBytes = (int)count * RecordSize;
        long dataStart = header.Length + tableBytes;
        if (dataStart > input.Length) throw new InvalidDataException("KIF 加密目录越界。");

        byte[] table = new byte[tableBytes];
        input.ReadExactly(table);
        if (!IsEncrypted(table)) throw new InvalidDataException("KIF 首条目录记录缺少 __key__.dat 密钥种子。");

        // ArcINT uses the marker's length field as an MT seed. The marker has no file payload.
        Span<byte> cipherKey = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(cipherKey, FirstMt19937(U32(table.AsSpan(NameSize + 4))));
        var cipher = new ArchiveBlowfish(cipherKey);
        var locations = ReadLocations(input, table, dataStart, cipher, token);
        var keys = FindKeys(Path.GetDirectoryName(Path.GetFullPath(path))!, gameRoot, token);
        if (!locations.Any(location => location.PayloadExtension != null))
            throw new InvalidDataException("KIF 缺少可用于校验 V_CODE2 文件名的载荷格式证据。");

        EncryptedIndex? verified = null;
        var failures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            string[] names;
            try { names = ReadNames(table, locations, gameRoot, key.Seed, token); }
            catch (InvalidDataException error) { failures.Add(error.Message); continue; }
            if (verified != null) throw new InvalidDataException("KIF 的多个不同 V_CODE2 均通过校验，密钥来源冲突。");
            verified = new(cipher, locations, names, key.Sources.Order(StringComparer.OrdinalIgnoreCase).ToArray());
        }
        if (verified != null) return verified;
        throw new InvalidDataException("KIF V_CODE2 文件名校验失败。"+string.Join(" ", failures));
    }

    private static Location[] ReadLocations(Stream input, byte[] table, long dataStart, ArchiveBlowfish cipher, CancellationToken token)
    {
        var locations = new Location[table.Length / RecordSize - 1];
        Span<byte> block = stackalloc byte[8];
        Span<byte> head = stackalloc byte[YpfArchive.MpegPackProbeSize];
        for (int i = 0; i < locations.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            int ordinal = i + 1;
            var row = table.AsSpan(ordinal * RecordSize, RecordSize);
            if (IsEncrypted(row)) throw new InvalidDataException("KIF 加密目录出现多个 __key__.dat 密钥条目。");
            row[NameSize..].CopyTo(block);
            BinaryPrimitives.WriteUInt32LittleEndian(block, unchecked(U32(block) + (uint)ordinal));
            cipher.DecodeLittleEndianWords(block, token);
            uint start = U32(block), length = U32(block[4..]);
            if (start < dataStart || start > input.Length || length > input.Length - start)
                throw new InvalidDataException($"KIF 加密目录第 {ordinal} 条载荷越界。");

            // ECB can verify the leading bytes without unpacking the whole asset.
            var sample = head[..(int)Math.Min(length, (uint)head.Length)];
            input.Position = start;
            input.ReadExactly(sample);
            cipher.DecodeLittleEndianWords(sample[..(sample.Length & ~7)], token);
            locations[i] = new(start, length, PayloadExtension(sample, length));
        }
        return locations;
    }

    private static string[] ReadNames(byte[] table, Location[] locations, string gameRoot, uint seed, CancellationToken token)
    {
        var names = new string[locations.Length];
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Span<byte> plain = stackalloc byte[NameSize];
        for (int i = 0; i < names.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            int ordinal = i + 1;
            var raw = table.AsSpan(ordinal * RecordSize, NameSize);
            int end = raw.IndexOf((byte)0);
            if (end != -1) raw = raw[..end];
            raw.CopyTo(plain);
            DecodeName(plain[..raw.Length], FirstMt19937(unchecked(seed + (uint)ordinal)));
            string name;
            try
            {
                name = DataJson.Japanese.GetString(plain[..raw.Length]).Replace('\\', '/');
                _ = SafeFiles.Child(gameRoot, name);
            }
            catch (Exception error) when (error is InvalidDataException or ArgumentException or PathTooLongException)
            {
                throw new InvalidDataException($"KIF 加密目录第 {ordinal} 条路径无效。", error);
            }
            if (!files.Add(name)) throw new InvalidDataException($"KIF 加密目录第 {ordinal} 条文件重名。");
            if (folders.Contains(name)) throw new InvalidDataException($"KIF 加密目录第 {ordinal} 条文件与目录冲突。");
            for (int slash = name.IndexOf('/'); slash >= 0; slash = name.IndexOf('/', slash + 1))
            {
                string parent = name[..slash];
                if (files.Contains(parent)) throw new InvalidDataException($"KIF 加密目录第 {ordinal} 条文件与目录冲突。");
                folders.Add(parent);
            }
            if (locations[i].PayloadExtension is { } expected && !MatchesExtension(Path.GetExtension(name), expected))
                throw new InvalidDataException($"KIF 第 {ordinal} 条文件名扩展名与解密后的 {expected} 载荷不符。");
            names[i] = name;
        }
        return names;
    }

    private static string? PayloadExtension(ReadOnlySpan<byte> head, uint length)
    {
        if (head.Length >= 16 && head.StartsWith("CatScene"u8) && U32(head[8..]) == length - 16 && U32(head[12..]) >= 16)
            return ".cst";
        if (head.Length >= 16 && head.StartsWith("FES\0"u8) && U32(head[4..]) == length - 16 && U32(head[8..]) > 0)
            return ".fes";
        if (head.Length >= 12 && head.StartsWith("KCS\0"u8)) return ".kcs";
        if (head.Length >= 12 && head.StartsWith("KX2\0"u8)) return ".kx2";
        if (head.Length >= 12 && head.StartsWith("HG-3"u8) && U32(head[4..]) == 12) return ".hg3";
        if (head.Length >= 12 && head.StartsWith("HG-2"u8)) return ".hg2";
        if (length >= 27 && head.StartsWith("OggS\0"u8)) return ".ogg";
        if (head.Length >= 12 && head.StartsWith("RIFF"u8))
        {
            if (head[8..].StartsWith("WAVE"u8)) return ".wav";
            if (head[8..].StartsWith("AVI "u8)) return ".avi";
            if (head[8..].StartsWith("WEBP"u8)) return ".webp";
        }
        if (head.Length >= 8 && head[0] == 0x89 && head[1..].StartsWith("PNG\r\n\u001a\n"u8)) return ".png";
        if (head.Length >= 3 && head[0] == 0xff && head[1] == 0xd8 && head[2] == 0xff) return ".jpg";
        if (head.Length >= 8 && head.StartsWith("DDS "u8) && U32(head[4..]) == 124) return ".dds";
        if (head.StartsWith("<?xml "u8) || head.StartsWith("\uFEFF<?xml "u8)) return ".xml";
        if (YpfArchive.IsMpegPack(head)) return ".mpg";
        return null;
    }

    private static bool MatchesExtension(string extension, string expected) => extension.ToLowerInvariant() switch
    {
        ".oga" or ".ogv" or ".opus" => expected == ".ogg",
        ".wave" => expected == ".wav",
        ".jpeg" => expected == ".jpg",
        ".mot" or ".ptcl" => expected == ".kcs",
        ".mpeg" or ".mpe" => expected == ".mpg",
        _ => extension.Equals(expected, StringComparison.OrdinalIgnoreCase)
    };

    private static IEnumerable<DirectoryKey> FindKeys(string archiveFolder, string gameRoot, CancellationToken token)
    {
        gameRoot = Path.GetFullPath(gameRoot);
        string[] folders = [archiveFolder, gameRoot];
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, MatchCasing = MatchCasing.CaseInsensitive };
        var executables = folders.Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*.exe", options))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxExecutables + 1).ToArray();
        if (executables.Length > MaxExecutables) throw new InvalidDataException("同目录 PE 候选过多，无法核验 KIF V_CODE2。");

        var keys = new Dictionary<string, DirectoryKey>(StringComparer.Ordinal);
        string? invalid = null;
        foreach (string exe in executables)
        {
            token.ThrowIfCancellationRequested();
            List<byte[]> codes;
            try
            {
                ProjectOrganizer.CheckPath(gameRoot, exe);
                codes = ReadCodes(exe, token);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or BadImageFormatException or OverflowException)
            {
                invalid ??= Path.GetFileName(exe);
                continue;
            }
            foreach (byte[] code in codes)
            {
                string identity = Convert.ToHexString(code);
                if (!keys.TryGetValue(identity, out var key))
                {
                    if (keys.Count == MaxCandidates) throw new InvalidDataException("同目录 V_CODE2 候选过多，无法唯一校验 KIF 密钥。");
                    keys.Add(identity, key = new(GenerateTocSeed(code), new(StringComparer.OrdinalIgnoreCase)));
                }
                key.Sources.Add(exe);
            }
        }
        if (keys.Count > 0) return keys.Values;
        if (invalid != null) throw new InvalidDataException("KIF 无法取得 V_CODE2，PE 资源读取或解码失败："+invalid);
        throw new InvalidDataException("KIF 加密目录缺少密钥，封包同目录和游戏根目录的 PE 无 DATA/V_CODE2 资源。");
    }

    private static List<byte[]> ReadCodes(string exe, CancellationToken token)
    {
        var resources = LegacyArchives.ReadCatSystemPeResources(exe, token);
        if (resources.Codes.Count == 0) return [];
        var codes = new List<byte[]>();
        foreach (var code in resources.Codes)
        {
            token.ThrowIfCancellationRequested();
            byte[] key;
            if (resources.Keys.Count == 0)
                key = "windmill"u8.ToArray();
            else
            {
                var choice = resources.Keys.Find(key => key.Language == code.Language);
                choice ??= resources.Keys.Find(key => key.Language == 0);
                if (choice == null && resources.Keys.Count == 1) choice = resources.Keys[0];
                if (choice == null) continue;
                key = choice.Data.Select(value => (byte)(value ^ 0xcd)).ToArray();
            }
            byte[] plain = code.Data;
            if (plain.Length < 8) continue;
            new ArchiveBlowfish(key).DecodeLittleEndianWords(plain.AsSpan(0, plain.Length & ~7), token);
            int end = Array.IndexOf(plain, (byte)0);
            if (end != -1) plain = plain[..end];
            try
            {
                string display = DataJson.Japanese.GetString(plain);
                if (!string.IsNullOrWhiteSpace(display) && !display.Any(char.IsControl)) codes.Add(plain);
            }
            catch (DecoderFallbackException) { /* Other resource languages may have valid data. */ }
        }
        if (codes.Count == 0) throw new InvalidDataException("DATA/V_CODE2 无法使用所属 PE 的 KEY/KEY_CODE 解码。");
        return codes;
    }

    // ArcINT's CRC variant inverts the accumulator after each input byte, including the last.
    private static uint GenerateTocSeed(ReadOnlySpan<byte> code)
    {
        uint seed = uint.MaxValue;
        foreach (byte value in code)
        {
            seed ^= (uint)value << 24;
            for (int i = 0; i < 8; i++)
                seed = (seed << 1) ^ ((seed & 0x80000000) != 0 ? 0x04c11db7U : 0);
            seed = ~seed;
        }
        return seed;
    }

    private static uint FirstMt19937(uint seed)
    {
        // The first output only needs initialized words 0, 1 and 397.
        uint second = unchecked(1812433253U * (seed ^ (seed >> 30)) + 1);
        uint last = second;
        for (uint i = 2; i <= 397; i++)
            last = unchecked(1812433253U * (last ^ (last >> 30)) + i);
        uint y = (seed & 0x80000000) | (second & 0x7fffffff);
        uint value = last ^ (y >> 1) ^ ((y & 1) == 0 ? 0 : 0x9908b0dfU);
        value ^= value >> 11;
        value ^= (value << 7) & 0x9d2c5680;
        value ^= (value << 15) & 0xefc60000;
        return value ^ (value >> 18);
    }

    private static void DecodeName(Span<byte> name, uint key)
    {
        var alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"u8;
        int shift = unchecked((byte)(key + (key >> 8) + (key >> 16) + (key >> 24)));
        for (int i = 0; i < name.Length; i++)
        {
            int letter = alphabet.IndexOf(name[i]);
            if (letter >= 0) name[i] = alphabet[(alphabet.Length - 1 - letter - (shift + i) % alphabet.Length + alphabet.Length) % alphabet.Length];
        }
    }

    private static uint U32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);
}

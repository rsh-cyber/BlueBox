using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record NpaProfile(string Title, bool Lamento, byte NameKey, byte[] Table, string[] Names);
    private sealed record NpkKey(string Title, byte[] Value);
    private sealed record NitroProfiles(NpaProfile[] Npa, NpkKey[] Npk, string[] ImageExtensions);
    private sealed record NpaRow(string Name, long Offset, uint Size, uint Expanded, bool Packed, byte[] RawName);
    private sealed record NpkRow(string Name, long Offset, long Size, int Expanded, byte[] Segments);

    private const int NitroIndexLimit = 32 * 1024 * 1024;
    private const int NpkSegmentSize = 20;
    private static readonly byte[] SteinsGateMask = "BUCKTICK"u8.ToArray().Select(value => (byte)~value).ToArray();
    private static readonly Lazy<NitroProfiles> NitroProfileDatabase = new(ReadNitroProfiles);
    private static readonly Lazy<HashSet<string>> NpaImageExtensions = new(() =>
        new(NitroProfileDatabase.Value.ImageExtensions, StringComparer.OrdinalIgnoreCase));

    private static NitroProfiles ReadNitroProfiles()
    {
        using var input = typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.NitroProfiles")!;
        return JsonSerializer.Deserialize<NitroProfiles>(input)!;
    }

    private static void CheckNitroPath(string name, HashSet<string> paths)
    {
        Check(!string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl) &&
              name.IndexOfAny(['<', '>', ':', '"', '|', '?', '*']) < 0);
        string path = name.Replace('\\', '/');
        Check(!path.Split('/').Any(part => part is "" or "." or ".." || part.EndsWith('.') || part.EndsWith(' ')) &&
              paths.Add(path));
    }

    private static void ReadNpaSteinsGate(DirectoryReader reader)
    {
        int size = checked((int)reader.Dword(0));
        Check(size is >= 0x14 and <= 0xffffff && 4L + size <= reader.Length);
        var directory = MaskArchiveBytes(reader.Read(4, size), SteinsGateMask, 0, reader.Cancellation);
        int total = Count(U32(directory));
        Check(total <= (size - 4) / 17);
        int cursor = 4;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int n = 0; n < total; n++)
        {
            Check(cursor <= size - 17);
            int nameSize = checked((int)U32(directory.AsSpan(cursor)));
            Check(nameSize > 0 && nameSize <= size - cursor - 16);
            var raw = directory.AsSpan(cursor + 4, nameSize);
            var encoding = raw.Contains((byte)0) ? Unicode : Japanese;
            var name = encoding.GetString(raw);
            CheckNitroPath(name, names);
            var information = directory.AsSpan(cursor + 4 + nameSize, 12);
            long offset = BinaryPrimitives.ReadInt64LittleEndian(information[4..]);
            var stored = U32(information);
            Check(offset >= size + 4L);
            reader.Add(name, offset, stored, Storage.RepeatingMask, mask: SteinsGateMask);
            cursor += 16 + nameSize;
        }
        Check(cursor == size);
    }

    private static void ReadNitroNpa(DirectoryReader reader)
    {
        var header = reader.Read(0, 41);
        int total = Count(U32(header.AsSpan(17)));
        int folders = checked((int)U32(header.AsSpan(21)));
        int files = Count(U32(header.AsSpan(25)));
        Check(total == (long)folders + files);
        int size = checked((int)U32(header.AsSpan(37)));
        Check(size >= total * 22L && size <= NitroIndexLimit && 41L + size <= reader.Length);
        var directory = reader.Read(41, size, NitroIndexLimit);
        int key1 = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(7));
        int key2 = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(11));
        bool packed = header[15] != 0;
        if (header[16] == 0)
        {
            int key = unchecked(key1 * key2);
            AddNitroNpaRows(reader, ReadNitroNpaDirectory(reader, directory, total, files, key, packed), key, null);
            return;
        }

        var associated = FindNitroNpaTitle(reader.PathName).Profile;
        if (associated != null)
        {
            int key = NitroNpaKey(key1, key2, associated);
            AddNitroNpaRows(reader, ReadNitroNpaDirectory(reader, directory, total, files, key, packed), key, associated);
            return;
        }

        var parsed = new Dictionary<int, List<NpaRow>?>();
        var matches = new List<(NpaProfile Profile, int Key, List<NpaRow> Rows)>();
        foreach (var profile in NitroProfileDatabase.Value.Npa.DistinctBy(profile =>
                     (profile.Lamento, profile.NameKey, Convert.ToBase64String(profile.Table))))
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            int key = NitroNpaKey(key1, key2, profile);
            if (!parsed.TryGetValue(key, out var rows))
            {
                try { rows = ReadNitroNpaDirectory(reader, directory, total, files, key, packed); }
                catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException or OverflowException)
                { rows = null; }
                parsed.Add(key, rows);
            }
            if (rows != null && VerifyNitroNpaProfile(reader, rows, key, profile))
                matches.Add((profile, key, rows));
        }
        if (matches.Count != 1)
            throw new InvalidDataException("NPA 缺少可唯一验证的加密方案。");
        var match = matches[0];
        AddNitroNpaRows(reader, match.Rows, match.Key, match.Profile);
    }

    private static int NitroNpaKey(int key1, int key2, NpaProfile profile) =>
        unchecked(profile.Lamento ? key1 + key2 : key1 * key2);

    private static (NpaProfile? Profile, string? Marker) FindNitroNpaTitle(string path)
    {
        var profiles = NitroProfileDatabase.Value.Npa;
        var byName = profiles.FirstOrDefault(p => p.Names.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase));
        if (byName != null) return (byName, null);
        var matches = Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.exe")
            .Select(marker => (Profile: profiles.FirstOrDefault(p =>
                p.Names.Contains(Path.GetFileName(marker), StringComparer.OrdinalIgnoreCase)), Marker: marker))
            .Where(match => match.Profile != null).DistinctBy(match => match.Profile).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : default;
    }

    private static IEnumerable<string> NitroNpaCompanions(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length < 41) return [];
        input.Position = 16;
        return input.ReadByte() != 0 && FindNitroNpaTitle(path).Marker is { } marker ? [marker] : [];
    }

    private static List<NpaRow> ReadNitroNpaDirectory(DirectoryReader reader, byte[] directory, int total, int files, int key, bool packed)
    {
        var entries = new List<NpaRow>(files);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int cursor = 0;
        int keySum = (key >> 24) + (key >> 16) + (key >> 8) + (key & 0xff);
        long dataStart = 41L + directory.Length;
        for (int item = 0; item < total; item++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(cursor <= directory.Length - 22);
            int nameSize = checked((int)U32(directory.AsSpan(cursor)));
            Check(nameSize > 0 && nameSize <= directory.Length - cursor - 21);
            var row = directory.AsSpan(cursor + 4, nameSize + 17);
            if (row[nameSize] != 1)
            {
                var rawName = row[..nameSize].ToArray();
                int nameDelta = keySum + (item >> 24) + (item >> 16) + (item >> 8) + item;
                for (int p = 0; p < nameSize; p++)
                    rawName[p] = unchecked((byte)(rawName[p] + 252 * p - nameDelta));
                string name = Japanese.GetString(rawName);
                CheckNitroPath(name, names);
                long offset = dataStart + U32(row[(nameSize + 5)..]);
                uint stored = U32(row[(nameSize + 9)..]);
                uint expanded = U32(row[(nameSize + 13)..]);
                Check(offset <= reader.Length && stored <= reader.Length - offset);
                entries.Add(new(name, offset, stored, expanded, packed && !NpaImageExtensions.Value.Contains(Path.GetExtension(name)), rawName));
            }
            cursor += 21 + nameSize;
        }
        Check(cursor == directory.Length && entries.Count == files);
        return entries;
    }

    private static bool VerifyNitroNpaProfile(DirectoryReader reader, List<NpaRow> rows, int key, NpaProfile profile)
    {
        foreach (var entry in rows)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            if (!entry.Packed)
            {
                string extension = Path.GetExtension(entry.Name).ToLowerInvariant();
                if (entry.Size < 12 || extension is not (".png" or ".ogg" or ".wav" or ".jpg" or ".jfif")) continue;
                var prefix = reader.Read(entry.Offset, 12);
                UnmaskNitroNpa(prefix, profile.Table, NitroNpaSeed(entry, key, profile), profile.Lamento, prefix.Length);
                bool matches = extension switch
                {
                    ".png" => At(prefix, [0x89, 0x50, 0x4e, 0x47, 0xd, 0xa, 0x1a, 0xa, 0, 0, 0, 13]),
                    ".ogg" => At(prefix, "OggS"u8) && prefix[4] == 0 && prefix[5] <= 7,
                    ".wav" => At(prefix, "RIFF"u8) && At(prefix.AsSpan(8), "WAVE"u8),
                    _ => At(prefix, [0xff, 0xd8, 0xff, 0xe0]) && At(prefix.AsSpan(6), "JFIF\0"u8) ||
                         At(prefix, [0xff, 0xd8, 0xff, 0xe1]) && At(prefix.AsSpan(6), "Exif\0\0"u8)
                };
                if (matches) return true;
                continue;
            }
            if (entry.Size is < 8 or > 8 * 1024 * 1024 || entry.Expanded is 0 or > 32 * 1024 * 1024) continue;
            var seed = NitroNpaSeed(entry, key, profile);
            var header = reader.Read(entry.Offset, 2);
            UnmaskNitroNpa(header, profile.Table, seed, profile.Lamento, header.Length);
            if ((header[0] & 15) != 8 || (header[0] >> 4) > 7 || (header[1] & 32) != 0 ||
                ((header[0] << 8) + header[1]) % 31 != 0) continue;
            try
            {
                var payload = reader.Read(entry.Offset, (int)entry.Size);
                UnmaskNitroNpa(payload, profile.Table, seed, profile.Lamento, NitroNpaPrefix(entry, profile));
                var restored = LegacyCompression.Inflate(payload, reader.Cancellation, (int)entry.Expanded);
                if (restored.Length == entry.Expanded) return true;
            }
            catch (InvalidDataException) { }
        }
        return false;
    }

    private static byte NitroNpaSeed(NpaRow entry, int key, NpaProfile profile)
    {
        long sum = 0;
        foreach (byte value in entry.RawName) sum += value;
        long seed = (profile.NameKey - sum) * entry.RawName.Length;
        if (!profile.Lamento) seed = unchecked((seed + key) * entry.Expanded);
        return unchecked((byte)seed);
    }

    private static int NitroNpaPrefix(NpaRow entry, NpaProfile profile) =>
        (int)Math.Min(entry.Size, 0x1000L + (profile.Lamento ? 0 : entry.RawName.Length));

    private static void AddNitroNpaRows(DirectoryReader reader, List<NpaRow> rows, int key, NpaProfile? profile)
    {
        foreach (var entry in rows)
        {
            int expanded = entry.Packed ? checked((int)entry.Expanded) : 0;
            if (profile == null && !entry.Packed)
                reader.Add(entry.Name, entry.Offset, entry.Size);
            else
                reader.Add(entry.Name, entry.Offset, entry.Size, Storage.NitroNpaEntry, expanded,
                    key: profile == null ? (byte)0 : NitroNpaSeed(entry, key, profile),
                    channels: profile == null ? 0 : NitroNpaPrefix(entry, profile),
                    bits: (entry.Packed ? 1 : 0) | (profile?.Lamento == true ? 2 : 0), mask: profile?.Table);
        }
    }

    private static void UnmaskNitroNpa(byte[] payload, byte[] table, byte seed, bool lamento, int count)
    {
        for (int i = 0; i < count; i++)
            payload[i] = unchecked((byte)(table[payload[i]] - seed - (lamento ? 0 : i)));
    }

    private static byte[] RestoreNitroNpa(DirectoryReader reader, Entry entry, CancellationToken token)
    {
        var payload = reader.Read(entry.Offset, checked((int)entry.Length), LegacyCompression.MaxOutput);
        if (entry.Buffer != null) UnmaskNitroNpa(payload, entry.Buffer, entry.Key, (entry.Bits & 2) != 0, entry.Channels);
        if ((entry.Bits & 1) == 0) return payload;
        var unpacked = LegacyCompression.Inflate(payload, token, entry.Expanded == 0 ? null : entry.Expanded);
        Check(unpacked.Length == entry.Expanded);
        return unpacked;
    }

    private static void ReadNitroNpk(DirectoryReader reader)
    {
        var header = reader.Read(0, 32);
        Check(header[3] is (byte)'2' or (byte)'3');
        int version = header[3] - '0';
        int count = Count(U32(header.AsSpan(24)));
        int size = checked((int)U32(header.AsSpan(28)));
        Check(size is > 0 and <= NitroIndexLimit && (size & 15) == 0 && size > count * 44L && 32L + size <= reader.Length);
        var encrypted = reader.Read(32, size, NitroIndexLimit);
        var iv = header.AsSpan(8, 16);
        foreach (var key in NitroProfileDatabase.Value.Npk.DistinctBy(key => Convert.ToBase64String(key.Value)))
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            List<NpkRow> rows;
            try
            {
                using var aes = Aes.Create();
                aes.Key = key.Value;
                var directory = aes.DecryptCbc(encrypted, iv);
                rows = ReadNitroNpkDirectory(reader, directory, count, 32L + size);
            }
            catch (Exception ex) when (ex is CryptographicException or InvalidDataException or DecoderFallbackException or OverflowException)
            { continue; }

            foreach (var entry in rows)
            {
                if (entry.Segments.Length == 0)
                {
                    reader.Add(entry.Name, 32L + size, 0);
                    continue;
                }
                var metadata = new byte[key.Value.Length + iv.Length + entry.Segments.Length];
                key.Value.CopyTo(metadata, 0);
                iv.CopyTo(metadata.AsSpan(key.Value.Length));
                entry.Segments.CopyTo(metadata, key.Value.Length + iv.Length);
                reader.Add(entry.Name, entry.Offset, entry.Size, Storage.NitroNpkEntry, entry.Expanded,
                    key: (byte)key.Value.Length, bits: version, mask: metadata);
            }
            return;
        }
        throw new InvalidDataException("NPK 的已知方案无法验证加密目录。");
    }

    private static List<NpkRow> ReadNitroNpkDirectory(DirectoryReader reader, byte[] directory, int count, long dataStart)
    {
        var entries = new List<NpkRow>(count);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int cursor = 0;
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(cursor <= directory.Length - 44);
            int nameSize = U16(directory.AsSpan(cursor + 1));
            Check(nameSize is > 0 and <= 0x104 && nameSize <= directory.Length - cursor - 43);
            string name = Utf8.GetString(directory, cursor + 3, nameSize);
            CheckNitroPath(name, names);
            cursor += 3 + nameSize;
            int expanded = checked((int)U32(directory.AsSpan(cursor)));
            int segments = checked((int)U32(directory.AsSpan(cursor + 36)));
            cursor += 40;
            Check(segments <= (directory.Length - cursor) / NpkSegmentSize);
            var blocks = directory.AsSpan(cursor, segments * NpkSegmentSize);
            long first = dataStart;
            long size = 0, output = 0;
            for (int n = 0; n < segments; n++)
            {
                var block = blocks[(n * NpkSegmentSize)..];
                long position = BinaryPrimitives.ReadInt64LittleEndian(block);
                uint aligned = U32(block[8..]), stored = U32(block[12..]), unpacked = U32(block[16..]);
                Check(position >= dataStart && position <= reader.Length && aligned <= reader.Length - position && stored <= unpacked &&
                      aligned == ((long)stored / 16 + 1) * 16);
                if (n == 0) first = position;
                size += aligned;
                output += unpacked;
            }
            Check(output == expanded && size <= reader.Length - first);
            entries.Add(new(name, first, size, expanded, blocks.ToArray()));
            cursor += blocks.Length;
        }
        Check(cursor == directory.Length);
        return entries;
    }

    private static byte[] RestoreNitroNpk(DirectoryReader reader, Entry entry, CancellationToken token)
    {
        Check(entry.Expanded <= LegacyCompression.MaxOutput);
        var metadata = entry.Buffer!.AsSpan();
        using var aes = Aes.Create();
        aes.Key = metadata[..entry.Key].ToArray();
        var iv = metadata.Slice(entry.Key, 16);
        var segments = metadata[(entry.Key + 16)..];
        var result = new byte[entry.Expanded];
        int destination = 0;
        for (int i = 0; i < segments.Length; i += NpkSegmentSize)
        {
            token.ThrowIfCancellationRequested();
            var block = segments[i..];
            long offset = BinaryPrimitives.ReadInt64LittleEndian(block);
            int aligned = checked((int)U32(block[8..]));
            int stored = checked((int)U32(block[12..]));
            int expanded = checked((int)U32(block[16..]));
            var source = reader.Read(offset, aligned, LegacyCompression.MaxOutput + 16);
            byte[] plain;
            try { plain = aes.DecryptCbc(source, iv); }
            catch (CryptographicException error)
            { throw new InvalidDataException("NPK 加密段无法验证。", error); }
            Check(plain.Length == stored);
            if (entry.Bits == 3 && stored < expanded)
            {
                LegacyCompression.Zstandard(plain, result.AsSpan(destination, expanded), token);
            }
            else
            {
                if (stored < expanded) plain = SmallDeflate(plain, expanded, token);
                Check(plain.Length == expanded);
                plain.CopyTo(result, destination);
            }
            destination += expanded;
        }
        return result;
    }
}

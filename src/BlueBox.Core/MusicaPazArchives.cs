using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record MusicaPazKey(byte[]? Index, byte[]? Data);
    private sealed record MusicaPazProfile(uint Signature, string Title, string[] Names, int Version,
        Dictionary<string, MusicaPazKey> Keys, Dictionary<string, string>? Passwords, bool TwoDimensional);
    private sealed record MusicaPazMember(string Name, long Offset, int Stored, int Aligned, int Expanded, bool Packed);
    private sealed record MusicaPazIndex(MusicaPazProfile Profile, MusicaPazKey Key, byte Xor, byte[]? VideoTable,
        List<MusicaPazMember> Members);
    private sealed record MusicaPazPart(string Path, long Start, long Length);

    private static readonly Lazy<MusicaPazProfile[]> MusicaPazProfiles = new(() =>
    {
        using var input = typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.MusicaPazProfiles")!;
        return JsonSerializer.Deserialize<MusicaPazProfile[]>(input)!;
    });

    private static int PazIndexLength(uint marker, out byte xor)
    {
        xor = (byte)(marker >> 24);
        return (int)(marker ^ ((uint)xor * 0x01010101u));
    }

    private static bool HasPazIndex(ReadOnlySpan<byte> header, long length, int start)
    {
        if (header.Length < start + 4) return false;
        int bytes = PazIndexLength(U32(header[start..]), out _);
        return bytes >= 8 && (bytes & 7) == 0 && start + 4L + bytes < length;
    }

    private static bool LooksLikeMusicaPaz(ScanFile file, ReadOnlySpan<byte> header)
    {
        if (header.Length < 4) return false;
        string stem = Path.GetFileNameWithoutExtension(file.Name).ToLowerInvariant();
        var profiles = MusicaPazProfiles.Value;
        uint signature = U32(header);
        var exact = profiles.FirstOrDefault(p => p.Signature != 0 && p.Signature == signature);
        if (exact != null) return exact.Keys.ContainsKey(stem) && HasPazIndex(header, file.Length, exact.Version > 0 ? 32 : 0);
        return profiles.Any(p => p.Signature == 0 && p.Keys.ContainsKey(stem)) &&
               (HasPazIndex(header, file.Length, 0) || HasPazIndex(header, file.Length, 32));
    }

    private static IEnumerable<string> PazVolumePaths(string path)
    {
        for (char suffix = 'A'; suffix <= 'Z'; suffix++)
        {
            string part = path + suffix;
            if (!File.Exists(part)) yield break;
            yield return part;
        }
    }

    private static List<MusicaPazPart> ReadPazVolumes(DirectoryReader reader)
    {
        var parts = new List<MusicaPazPart> { new(reader.PathName, 0, reader.Length) };
        long offset = reader.Length;
        foreach (string path in PazVolumePaths(reader.PathName))
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            ProjectOrganizer.CheckPath(reader.Root, path);
            long length = new FileInfo(path).Length;
            parts.Add(new(path, offset, length));
            offset = checked(offset + length);
        }
        return parts;
    }

    private static void ReadMusicaPaz(DirectoryReader reader)
    {
        var parts = ReadPazVolumes(reader);
        long total = parts[^1].Start + parts[^1].Length;
        string stem = reader.Stem.ToLowerInvariant();
        bool movie = stem == "mov";
        bool audio = stem is "bgm" or "se" or "voice" or "pmbgm" or "pmse" or "pmvoice";
        var profiles = MusicaPazProfiles.Value;
        uint signature = reader.Dword(0);
        var exact = profiles.FirstOrDefault(p => p.Signature != 0 && p.Signature == signature);
        var matching = profiles.Where(p => p.Signature == 0 && p.Keys.ContainsKey(stem)).ToArray();
        IEnumerable<MusicaPazProfile> choices = exact == null ? matching : [exact];
        if (exact == null)
        {
            var names = Directory.EnumerateFiles(Path.GetDirectoryName(reader.PathName)!, "*.exe")
                .Select(path => Path.GetFileName(path)).Append(reader.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var linked = matching.Where(p => p.Names.Any(names.Contains)).ToArray();
            if (linked.Length == 1) choices = linked;
        }
        var accepted = new List<MusicaPazIndex>();
        foreach (var profile in choices.DistinctBy(p => PazProfileKey(p, stem)))
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            if (!profile.Keys.TryGetValue(stem, out var key) || key.Index == null || !movie && key.Data == null) continue;
            try { accepted.Add(ParsePazIndex(reader, profile, key, total, movie)); }
            catch (Exception error) when (error is InvalidDataException or DecoderFallbackException or OverflowException)
            { }
        }
        if (accepted.Count != 1)
            throw new InvalidDataException("PAZ 缺少能够唯一校验目录和载荷密钥的方案。");
        var index = accepted[0];
        byte[]? lookup = index.VideoTable;
        int mode = 0;
        if (movie)
        {
            mode = index.Profile.TwoDimensional ? 3 : index.Profile.Version > 0 ? 2 : 1;
            if (mode != 2) lookup = InvertPazMovie(lookup!);
        }

        foreach (var member in index.Members)
        {
            var regions = PazMemberRegions(parts, member.Offset, member.Aligned);
            var password = PazMemberPhrase(index.Profile, member, audio, movie);
            byte[] metadata;
            if (!movie)
            {
                var key = index.Key.Data!;
                metadata = new byte[1 + key.Length + password.Length];
                metadata[0] = (byte)key.Length;
                key.CopyTo(metadata, 1);
                password.CopyTo(metadata, 1 + key.Length);
            }
            else if (mode == 2)
                metadata = lookup!.Select((value, i) => (byte)(value ^ password[i % password.Length])).ToArray();
            else
                metadata = lookup!;
            int flags = mode | (member.Packed ? 4 : 0) | (index.Profile.Version >= 2 ? 8 : 0);
            reader.Add(member.Name, member.Offset, member.Aligned, Storage.MusicaPazPayload,
                expanded: member.Expanded, key: index.Xor, channels: member.Stored, bits: flags, mask: metadata, regions: regions);
        }
    }

    private static string PazProfileKey(MusicaPazProfile profile, string stem)
    {
        if (!profile.Keys.TryGetValue(stem, out var key)) return profile.Title;
        string index = key.Index == null ? "" : Convert.ToBase64String(key.Index);
        string data = key.Data == null ? "" : Convert.ToBase64String(key.Data);
        var passwords = profile.Passwords == null ? "" :
            string.Join('\0', profile.Passwords.OrderBy(pair => pair.Key).Select(pair => pair.Key + "=" + pair.Value));
        return $"{profile.Version}/{profile.TwoDimensional}/{index}/{data}/{passwords}";
    }

    private static MusicaPazIndex ParsePazIndex(DirectoryReader reader, MusicaPazProfile profile, MusicaPazKey key, long total, bool movie)
    {
        int start = profile.Version > 0 ? 32 : 0;
        if (start + 4 > reader.Length) throw new InvalidDataException("PAZ 目录标记被截断。");
        int length = PazIndexLength(reader.Dword(start), out byte xor);
        start += 4;
        Check(length >= 8 && (length & 7) == 0 && start + (long)length < reader.Length);
        var data = reader.Read(start, length);
        ApplyPazMask(data, xor, reader.Cancellation);
        new ArchiveBlowfish(key.Index!).DecodeLittleEndianWords(data, reader.Cancellation);
        int count = Count(U32(data));
        int cursor = 4;
        byte[]? table = null;
        if (movie)
        {
            int tableSize = profile.TwoDimensional ? 65536 : 256;
            Check(tableSize <= data.Length - cursor);
            table = data.AsSpan(cursor, tableSize).ToArray();
            cursor += tableSize;
        }
        Check(count <= (data.Length - cursor) / 26);
        var members = new List<MusicaPazMember>(count);
        long firstPayload = start + (long)length;
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = data.AsSpan(cursor);
            int nameSize = row.IndexOf((byte)0);
            Check(nameSize is > 0 and <= 1024 && nameSize <= row.Length - 25);
            string name = Japanese.GetString(row[..nameSize]);
            CatalogArchives.SafeName(name);
            var fields = row[(nameSize + 1)..];
            long offset = BinaryPrimitives.ReadInt64LittleEndian(fields);
            int expanded = checked((int)U32(fields[8..]));
            int stored = checked((int)U32(fields[12..]));
            int aligned = checked((int)U32(fields[16..]));
            bool packed = U32(fields[20..]) != 0;
            Check(offset >= firstPayload && offset <= total && stored <= aligned && aligned <= total - offset &&
                  (movie || (aligned & 7) == 0));
            members.Add(new(name, offset, stored, aligned, expanded, packed));
            cursor += nameSize + 25;
        }
        return new(profile, key, xor, table, members);
    }

    private static SourceRegion[] PazMemberRegions(List<MusicaPazPart> parts, long offset, int size)
    {
        var result = new List<SourceRegion>();
        int remaining = size;
        foreach (var part in parts)
        {
            if (remaining == 0) break;
            long at = offset - part.Start;
            if (at >= part.Length) continue;
            int length = (int)Math.Min(remaining, part.Length - at);
            Check(at >= 0 && length > 0);
            result.Add(new(part.Path, at, length));
            offset += length;
            remaining -= length;
        }
        Check(remaining == 0);
        return result.ToArray();
    }

    private static byte[] PazMemberPhrase(MusicaPazProfile profile, MusicaPazMember member, bool audio, bool movie)
    {
        if (profile.Version == 0) return [];
        string password = "";
        if (!member.Packed && profile.Passwords != null)
        {
            string type = Path.GetExtension(member.Name) switch
            {
                ".png" => "png",
                ".ogg" => "ogg",
                _ when audio => "ogg",
                ".sc" => "sc",
                ".avi" or ".mpg" or ".mpeg" => "avi",
                _ => ""
            };
            password = profile.Passwords.GetValueOrDefault(type) ?? "";
        }
        return password.Length != 0 || movie ?
            Japanese.GetBytes($"{member.Name.ToLowerInvariant()} {member.Expanded:X8} {password}") :
            [];
    }

    private static byte[] InvertPazMovie(byte[] table)
    {
        var output = new byte[table.Length];
        Span<bool> seen = stackalloc bool[256];
        for (int i = 0; i < table.Length; i += 256)
        {
            seen.Clear();
            for (int n = 0; n < 256; n++)
            {
                byte value = table[i + n];
                Check(!seen[value]);
                seen[value] = true;
                output[i + value] = (byte)n;
            }
        }
        return output;
    }

    private static void ApplyPazMask(Span<byte> bytes, byte mask, CancellationToken token)
    {
        if (mask == 0) return;
        for (int i = 0; i < bytes.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            bytes[i] ^= mask;
        }
    }

    private static byte[] RestoreMusicaPaz(Entry entry, CancellationToken token)
    {
        Check(entry.Length <= LegacyCompression.MaxOutput + 7);
        var bytes = new byte[(int)entry.Length];
        int at = 0;
        foreach (var part in entry.Regions!)
        {
            token.ThrowIfCancellationRequested();
            using var input = File.OpenRead(part.Path);
            input.Position = part.Offset;
            input.ReadExactly(bytes.AsSpan(at, (int)part.Length));
            at += (int)part.Length;
        }
        ApplyPazMask(bytes, entry.Key, token);
        var metadata = entry.Buffer!;
        int mode = entry.Bits & 3;
        if (mode == 0)
        {
            int keyLength = metadata[0];
            new ArchiveBlowfish(metadata.AsSpan(1, keyLength)).DecodeLittleEndianWords(bytes, token);
            var phrase = metadata.AsSpan(1 + keyLength);
            if (!phrase.IsEmpty)
            {
                int skip = (entry.Bits & 8) != 0 ? (int)((CatalogArchives.Crc32(phrase.ToArray()) >> 12) & 255) : 0;
                ApplyPazRc4(bytes, phrase, skip, token);
            }
        }
        else if (mode == 2 && bytes.Length != 0)
        {
            byte[] mask = new byte[Math.Min(bytes.Length, 65536)];
            ApplyPazRc4(mask, metadata, 0, token);
            for (int i = 0; i < bytes.Length; i++)
            {
                if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
                bytes[i] ^= mask[i % mask.Length];
            }
        }
        else if (mode is 1 or 3)
        {
            for (int i = 0; i < bytes.Length; i++)
            {
                if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
                int table = mode == 1 ? 0 : (i & 0xff0000) >> 8;
                bytes[i] = metadata[table + bytes[i]];
            }
        }
        if ((entry.Bits & 4) != 0)
        {
            var unpacked = LegacyCompression.Inflate(bytes.AsSpan(0, entry.Channels), token, entry.Expanded == 0 ? null : entry.Expanded);
            Check(unpacked.Length == entry.Expanded);
            return unpacked;
        }
        Array.Resize(ref bytes, entry.Channels);
        return bytes;
    }

    private static void ApplyPazRc4(Span<byte> data, ReadOnlySpan<byte> key, int skip, CancellationToken token)
    {
        Span<byte> state = stackalloc byte[256];
        for (int n = 0; n < state.Length; n++) state[n] = (byte)n;
        int j = 0;
        for (int n = 0; n < state.Length; n++)
        {
            j = (j + state[n] + key[n % key.Length]) & 255;
            (state[n], state[j]) = (state[j], state[n]);
        }
        int i = 0;
        j = 0;
        for (int n = -skip; n < data.Length; n++)
        {
            if ((n & 0xffff) == 0) token.ThrowIfCancellationRequested();
            i = (i + 1) & 255;
            j = (j + state[i]) & 255;
            (state[i], state[j]) = (state[j], state[i]);
            if (n >= 0) data[n] ^= state[(state[i] + state[j]) & 255];
        }
    }
}

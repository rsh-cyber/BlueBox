using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record LucifenProfile(uint Key1, uint Key2, uint Pattern, byte ContentXor,
        Dictionary<string, uint[]> Files);

    private sealed record LucifenPayload(uint Key, uint Pattern, byte ContentXor, byte Flags, byte[] Prefix);

    private static readonly Lazy<LucifenProfile[]> LucifenProfiles = new(() =>
    {
        using var source = typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.LucifenLpkProfiles")!;
        return JsonSerializer.Deserialize<LucifenProfile[]>(source, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        })!;
    });

    private static void ReadLucifenLpk(DirectoryReader archive)
    {
        string filename = archive.FileName.ToUpperInvariant();
        var attempted = new HashSet<(uint Key1, uint Key2, uint Pattern, byte ContentXor)>();
        foreach (var profile in LucifenProfiles.Value)
        {
            archive.Cancellation.ThrowIfCancellationRequested();
            uint[]? extra = filename == "SCRIPT.LPK" ? null : profile.Files.GetValueOrDefault(filename);
            var keys = LucifenKeys(archive, profile, extra);
            if (attempted.Add((keys.Entry, keys.Index, profile.Pattern, profile.ContentXor)) &&
                TryReadLucifenLpk(archive, profile, keys))
                return;
        }

        var standard = LucifenProfiles.Value[0];
        if (filename != "SCRIPT.LPK" && FindLucifenScriptKey(archive, standard, filename) is { } key &&
            TryReadLucifenLpk(archive, standard, LucifenKeys(archive, standard, key)))
            return;
        Check(false);
    }

    private static (uint Entry, uint Index) LucifenKeys(DirectoryReader archive, LucifenProfile profile, uint[]? extra)
    {
        var basename = Japanese.GetBytes(archive.Stem.ToUpperInvariant());
        uint entry = profile.Key1, index = profile.Key2;
        for (int i = 0; i < basename.Length; i++)
        {
            entry = BitOperations.RotateRight(entry ^ basename[basename.Length - i - 1], 7);
            index = BitOperations.RotateLeft(index ^ basename[i], 7);
        }
        return extra == null ? (entry, index) : (entry ^ extra[0], index ^ extra[1]);
    }

    private static bool TryReadLucifenLpk(DirectoryReader archive, LucifenProfile profile, (uint Entry, uint Index) keys)
    {
        if (archive.Length < 18 || !At(archive.Read(0, 4), "LPK1"u8))
            return false;
        uint code = archive.Dword(4) ^ keys.Index;
        byte flags = (byte)(code >> 24);
        bool aligned = (flags & 1) != 0;
        long size = code & 0x00ffffff;
        if (aligned)
            size = (size << 11) - 8;
        if ((flags & 2) == 0 || size < 10 || size > 32 * 1024 * 1024 || size > archive.Length - 8)
            return false;

        try
        {
            int count = Count(archive.Dword(8) ^ keys.Index);
            byte[] index = archive.Read(8, (int)size);
            LucifenWords(index, keys.Index, profile.Pattern, true, archive.Cancellation);
            int prefixSize = index[4], header = 5 + prefixSize;
            Check(header <= index.Length - 5);
            int width = index[header] == 0 ? 2 : 4;
            int alphabet = header + 5;
            uint alphabetSize = U32(index.AsSpan(header + 1));
            Check(alphabetSize > 0 && alphabetSize < index.Length - alphabet);
            int records = alphabet + (int)alphabetSize;
            bool packed = (flags & 8) != 0;
            int recordWidth = Math.Min(packed ? 13 : 9, (index.Length - records) / count);
            Check(recordWidth >= (packed ? 12 : 8));

            var payload = new LucifenPayload(keys.Entry, profile.Pattern, profile.ContentXor, flags,
                index.AsSpan(5, prefixSize).ToArray());
            var name = new byte[260];
            var activeNodes = new HashSet<int>();
            int visits = 0;
            Traverse(alphabet, 0);
            Check(archive.Rows.Count == count);
            archive.LucifenCrypto = payload;
            return true;

            void Traverse(int node, int depth)
            {
                Check(node >= alphabet && node < records && depth < name.Length && activeNodes.Add(node) && ++visits <= alphabetSize);
                int p = node + 1;
                int children = index[node];
                Check(children <= (records - p) / (width + 1));
                for (int i = 0; i < children; i++)
                {
                    byte letter = index[p++];
                    int relative = width == 2 ? U16(index.AsSpan(p)) : BinaryPrimitives.ReadInt32LittleEndian(index.AsSpan(p));
                    p += width;
                    if (letter != 0)
                    {
                        name[depth] = letter;
                        long child = (long)p + relative;
                        Check(child >= alphabet && child < records);
                        Traverse((int)child, depth + 1);
                        continue;
                    }

                    Check(depth > 0 && relative >= 0 && relative < (index.Length - records) / recordWidth && archive.Rows.Count < count);
                    int record = records + recordWidth * relative + (recordWidth & 1);
                    string path = Japanese.GetString(name.AsSpan(0, depth));
                    Check(!string.IsNullOrWhiteSpace(path));
                    long offset = U32(index.AsSpan(record));
                    if (aligned)
                        offset <<= 11;
                    uint stored = U32(index.AsSpan(record + 4));
                    int expanded = packed ? checked((int)U32(index.AsSpan(record + 8))) : 0;
                    Check(stored == 0 || offset >= 8 + size);
                    bool transform = stored != 0 && (expanded != 0 || prefixSize != 0 || (flags & 0x14) != 0);
                    archive.Add(path, offset, stored, transform ? Storage.LucifenLpk : Storage.Plain, expanded);
                }
                activeNodes.Remove(node);
            }
        }
        catch (Exception e) when (e is InvalidDataException or OverflowException or System.Text.DecoderFallbackException)
        {
            archive.Rows.Clear();
            return false;
        }
    }

    private static void LucifenWords(Span<byte> data, uint key, uint pattern, bool index, CancellationToken token)
    {
        for (int offset = 0; offset <= data.Length - 4; offset += 4)
        {
            if ((offset & 0x3ffff) == 0)
                token.ThrowIfCancellationRequested();
            var word = data.Slice(offset, 4);
            BinaryPrimitives.WriteUInt32LittleEndian(word, U32(word) ^ key);
            pattern = index ? BitOperations.RotateLeft(pattern, 4) : BitOperations.RotateRight(pattern, 4);
            key = index ? BitOperations.RotateRight(key, (int)pattern) : BitOperations.RotateLeft(key, (int)pattern);
        }
    }

    private static byte[] RestoreLucifenMember(DirectoryReader archive, Entry entry, CancellationToken token)
    {
        var payload = archive.LucifenCrypto!;
        var data = archive.Read(entry.Offset, checked((int)entry.Length), LegacyCompression.MaxOutput);
        if (entry.Expanded != 0)
            data = LegacyCompression.Lzss(data, token, entry.Expanded);
        bool patchPicture = (payload.Flags & 0x20) != 0 && entry.Name.EndsWith(".elg", StringComparison.OrdinalIgnoreCase);
        if ((payload.Flags & 0x10) != 0 && !patchPicture)
        {
            for (int p = 0; p < data.Length; p++)
            {
                if ((p & 0x3ffff) == 0)
                    token.ThrowIfCancellationRequested();
                int value = data[p] ^ payload.ContentXor;
                data[p] = (byte)(value >> 4 | value << 4);
            }
        }
        if ((payload.Flags & 4) != 0)
            LucifenWords(data.AsSpan(0, Math.Min(256, data.Length)), payload.Key, payload.Pattern, false, token);
        if (payload.Prefix.Length == 0)
            return data;
        Check(data.Length <= LegacyCompression.MaxOutput - payload.Prefix.Length);
        var result = new byte[payload.Prefix.Length + data.Length];
        payload.Prefix.CopyTo(result, 0);
        data.CopyTo(result, payload.Prefix.Length);
        return result;
    }

    private static uint[]? FindLucifenScriptKey(DirectoryReader archive, LucifenProfile profile, string filename)
    {
        var sidecar = Path.Combine(Path.GetDirectoryName(archive.PathName)!, "SCRIPT.LPK");
        if (!File.Exists(sidecar))
            return null;
        try
        {
            using var source = File.OpenRead(sidecar);
            var script = new DirectoryReader(source, archive.Cancellation, archive.Root);
            if (!TryReadLucifenLpk(script, profile, LucifenKeys(script, profile, null)))
                return null;
            var member = script.Rows.FirstOrDefault(row => row.Name.Equals("gameinit.sob", StringComparison.OrdinalIgnoreCase));
            if (member == null || member.Length is < 8 or > 16 * 1024 * 1024 || member.Expanded > 16 * 1024 * 1024)
                return null;
            byte[] data = member.Method == Storage.Plain ? script.Read(member.Offset, (int)member.Length) :
                RestoreLucifenMember(script, member, archive.Cancellation);
            return ReadLucifenScriptKey(data, filename, archive.Cancellation);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
        {
            return null;
        }
    }

    private static uint[]? ReadLucifenScriptKey(ReadOnlySpan<byte> script, string filename, CancellationToken token)
    {
        if (script.Length < 16 || !At(script, "SOB0"u8))
            return null;
        long header = 8L + U32(script[4..]);
        if (header > script.Length - 8)
            return null;
        int begin = (int)header + 8;
        uint length = U32(script[(int)header..]);
        if (length > script.Length - begin)
            return null;

        // Match the engine's two records for assigning filename-specific archive keys.
        const uint Any = 0xfffffffe, Nonzero = 0xfffffffd;
        ReadOnlySpan<uint> pattern = [0x28, 0, Nonzero, 8, 1, 8, 1, 8, Nonzero, 8, Nonzero, 5,
            Any, Any, Any, Any, Any, 0x28, 0, Nonzero, 8, Nonzero, 8, uint.MaxValue, 8, 1, 8, 1, 5];
        int end = begin + (int)length - pattern.Length * 4;
        uint[]? key = null;
        for (int offset = begin; offset <= end; offset += 4)
        {
            if (((offset - begin) & 0x3ffff) == 0)
                token.ThrowIfCancellationRequested();
            var record = script[offset..];
            bool match = true;
            for (int i = 0; i < pattern.Length; i++)
            {
                uint expected = pattern[i], value = U32(record[(4 * i)..]);
                if (expected != Any && (expected == Nonzero ? value == 0 : value != expected))
                {
                    match = false;
                    break;
                }
            }
            if (!match)
                continue;
            long nameAt = offset + 0x34L + U32(record[84..]) - U32(record[8..]);
            if (nameAt < 0 || nameAt >= script.Length)
                continue;
            var name = script.Slice((int)nameAt, Math.Min(script.Length - (int)nameAt, 260));
            int terminator = name.IndexOf((byte)0);
            if (terminator > 0 && Japanese.GetString(name[..terminator]).Equals(filename, StringComparison.OrdinalIgnoreCase))
                key = [U32(record[32..]), U32(record[40..])];
            offset += 0x21 * 4;
        }
        return key;
    }
}

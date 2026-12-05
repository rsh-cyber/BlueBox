using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record PurpleCpzProfile(uint[] Secret, uint DecoderFactor, uint EntryInitKey, uint EntrySubKey,
        byte EntryTailKey, byte EntryKeyPos, uint IndexSeed, uint IndexAddend, uint IndexSubtrahend, uint[] DirKeyAddend);
    private sealed record PurpleCpzHeader(int Version, int Offset, int Directories, int DirBytes, int FileBytes, int KeyBytes,
        uint MasterKey, uint EntryKey, bool Encrypted, uint[] Hash, byte[] IndexHash);
    private sealed record PurpleCpzState(uint[] Hash, byte[] Table, uint[] Secret);
    private readonly record struct PurpleCpzExternal(uint Directory, uint Listing, uint EntryKey1, uint EntryKey2);

    private static readonly Lazy<PurpleCpzProfile> PurpleCpzStock = new(() =>
    {
        using var stream = typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.PurpleCpzStockProfile")!;
        return JsonSerializer.Deserialize<PurpleCpzProfile>(stream)!;
    });

    private static PurpleCpzHeader ReadCpzHeader(DirectoryReader reader)
    {
        int version = reader.Byte(3) - '0';
        Check(version is 5 or 6 or 7);
        int offset = version == 7 ? 72 : 64;
        var header = reader.Read(0, offset).AsSpan();
        uint variant = version == 5 ? 0u : 1u;
        uint mixer = U32(header[4..]) ^ unchecked((uint)(-0x01c5ac27 + (int)variant));
        int directories = Count(mixer);
        int dirBytes = checked((int)(U32(header[8..]) ^ (0x37f298e7 + variant)));
        int fileBytes = checked((int)(U32(header[12..]) ^ (0x7a6f3a2c + variant)));
        int keyBytes = version == 7 ? checked((int)(U32(header[64..]) ^ 0x65ef99f3u)) : 0;
        Check(dirBytes >= (long)directories * 17 && fileBytes >= directories &&
              (long)dirBytes + fileBytes + keyBytes <= reader.Length - offset &&
              (long)dirBytes + fileBytes + keyBytes <= 32 * 1024 * 1024);
        uint verify = version == 7 ? unchecked(U32(header[64..]) - 0x6dc5a9b4u) : 0x923a564cu;
        for (int i = 0; i < (version == 7 ? 64 : 60); i += 4)
            verify = unchecked(verify + U32(header[i..]));
        Check(verify == U32(header[(offset - 4)..]));
        uint[] hash =
        [
            U32(header[32..]) ^ (0x43de7c19 + variant),
            U32(header[36..]) ^ (0xcc65f415 + variant),
            U32(header[40..]) ^ (0xd016a93c + variant),
            U32(header[44..]) ^ (0x97a3ba9a + variant)
        ];
        uint master = U32(header[48..]) ^ (version == 5 ? 0xae7d39bfu : 0xae7d39b7u);
        uint entryKey = version == 5 ? 0 :
            unchecked(0x7da8f173u * BitOperations.RotateRight(U32(header[56..]) ^ 0x37acf832u, 5) + 0x13712765u);
        return new(version, offset, directories, dirBytes, fileBytes, keyBytes, master, entryKey,
            (U32(header[52..]) ^ (0xfb73a955 + variant)) != 0, hash, header.Slice(16, 16).ToArray());
    }

    private static void ReadPurpleCpz(DirectoryReader reader)
    {
        var header = ReadCpzHeader(reader);
        var profile = PurpleCpzStock.Value;
        int directorySize = header.DirBytes + header.FileBytes;
        var index = reader.Read(header.Offset, directorySize + header.KeyBytes);
        Span<byte> digest = stackalloc byte[16];
        MD5.HashData(index, digest);
        Check(digest.SequenceEqual(header.IndexHash));
        if (header.KeyBytes > 16)
        {
            var trailer = index.AsSpan(directorySize, header.KeyBytes);
            MD5.HashData(trailer[16..], digest);
            Check(digest.SequenceEqual(trailer[..16]));
            if (header.KeyBytes > 24)
            {
                var key = DecodeCpzIndexKey(trailer, reader.Cancellation);
                for (int i = 0; i < directorySize; i++)
                {
                    if ((i & 0xffff) == 0) reader.Cancellation.ThrowIfCancellationRequested();
                    index[i] ^= key[(i + 3) % 1023];
                }
            }
        }

        var extra = header.Version == 7 ? ReadCpzExternal(reader) : default;
        var hash = CpzMiraiHash(header.Hash);
        CpzStageOne(index, header.MasterKey ^ 0x3795b39au, profile, reader.Cancellation);
        var names = index.AsSpan(0, header.DirBytes);
        var files = index.AsSpan(header.DirBytes, header.FileBytes);
        var dirMap = MakeCpzTable(header.MasterKey, hash[1], profile.DecoderFactor);
        ApplyCpzTable(names, dirMap, 0x3a, reader.Cancellation);
        uint[] dirKey =
        [
            hash[0] ^ unchecked(header.MasterKey + 0x76a3bf29u),
            hash[1] ^ header.MasterKey,
            hash[2] ^ unchecked(header.MasterKey + 0x10000000u),
            hash[3] ^ header.MasterKey
        ];
        CpzDirectories(names, dirKey, extra.Directory, reader.Cancellation);
        var fileMap = MakeCpzTable(header.MasterKey, hash[2], profile.DecoderFactor);
        if (header.Encrypted)
            reader.PurpleCpzPayload = MakeCpzPayloadState(profile, hash, header.MasterKey);

        Span<uint> partKey = stackalloc uint[4];
        int dirAt = 0;
        long dataStart = header.Offset + index.Length;
        int memberHeader = header.Version == 7 ? 28 : 24;
        for (int folder = 0; folder < header.Directories; folder++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(dirAt <= names.Length - 17);
            var dir = names[dirAt..];
            int dirLength = checked((int)U32(dir));
            Check(dirLength > 16 && dirLength <= dir.Length);
            int count = checked((int)U32(dir[4..]));
            Check(count < 0x10000);
            int start = checked((int)U32(dir[8..]));
            uint folderKey = U32(dir[12..]);
            string directory = CString(dir.Slice(16, dirLength - 16));
            dirAt += dirLength;
            if (folder + 1 < header.Directories) Check(dirAt <= names.Length - 12);
            int end = folder + 1 == header.Directories ? files.Length : checked((int)U32(names[(dirAt + 8)..]));
            Check(start < end && end <= files.Length && count <= (end - start) / (memberHeader + 1));
            var listing = files.Slice(start, end - start);
            ApplyCpzTable(listing, fileMap, 0x7e, reader.Cancellation);
            for (int j = 0; j < partKey.Length; j++)
                partKey[j] = hash[j] ^ unchecked(folderKey + profile.DirKeyAddend[j]);
            CpzEntries(listing, partKey, profile.IndexSeed, extra.Listing, reader.Cancellation);

            int at = 0;
            for (int item = 0; item < count; item++)
            {
                Check(at <= listing.Length - memberHeader - 1);
                var record = listing[at..];
                int length = checked((int)U32(record));
                Check(length > memberHeader && length <= record.Length);
                var leaf = CString(record.Slice(memberHeader, length - memberHeader));
                string name = directory == "root" ? leaf : directory + "/" + leaf;
                long position = checked(dataStart + BinaryPrimitives.ReadInt64LittleEndian(record[4..]));
                uint size = U32(record[12..]);
                Check(position >= dataStart && position <= reader.Length && size <= reader.Length - position);
                uint key = unchecked(folderKey + U32(record[(memberHeader - 4)..]));
                uint seed = unchecked(((((header.MasterKey ^ key) + (uint)header.Directories) ^ extra.EntryKey2) -
                                         profile.EntrySubKey) ^ (header.EntryKey + extra.EntryKey1));
                bool restore = header.Encrypted;
                if (!restore && size > 48)
                {
                    var stamp = reader.Read(position, 4);
                    restore = At(stamp, "PS2A"u8) || size > 64 && At(stamp, "PB3B"u8);
                }
                reader.Add(name, position, size, restore ? Storage.PurpleCpzPayload : Storage.Plain,
                    key: header.Encrypted ? (byte)1 : (byte)0, channels: unchecked((int)seed));
                at += length;
            }
        }
    }

    private static uint[] CpzMiraiHash(uint[] values)
    {
        Span<byte> input = stackalloc byte[16];
        for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(input[(i * 4)..], values[i]);
        Span<byte> digest = stackalloc byte[16];
        MD5.HashData(input, digest);
        return [U32(digest), U32(digest[4..]), U32(digest[8..]), U32(digest[12..])];
    }

    private static byte[] DecodeCpzIndexKey(ReadOnlySpan<byte> data, CancellationToken token)
    {
        int size = checked((int)U32(data[16..]));
        Check(size is >= 1023 and <= 65536);
        var buffer = data[24..].ToArray();
        for (int i = 0; i < buffer.Length; i++)
        {
            byte value = (byte)(buffer[i] ^ data[20 + (i & 3)]);
            int reversed = (value & 0x55) << 1 | (value >> 1) & 0x55;
            reversed = (reversed & 0x33) << 2 | (reversed >> 2) & 0x33;
            buffer[i] = (byte)((reversed << 4) | (reversed >> 4));
        }
        return LegacyCompression.Huffman(buffer, size, token);
    }

    private static byte[] MakeCpzTable(uint a, uint b, uint factor)
    {
        var table = new byte[256];
        for (int i = 0; i < table.Length; i++) table[i] = (byte)i;
        for (int i = 0; i < table.Length; i++)
        {
            int x = (int)(a >> 16) & 255, y = (int)a & 255;
            (table[x], table[y]) = (table[y], table[x]);
            x = (int)(a >> 8) & 255;
            y = (int)(a >> 24);
            (table[x], table[y]) = (table[y], table[x]);
            a = unchecked(b + factor * BitOperations.RotateRight(a, 2));
        }
        return table;
    }

    private static void ApplyCpzTable(Span<byte> data, byte[] table, int key, CancellationToken token)
    {
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            data[i] = table[data[i] ^ key];
        }
    }

    private static void CpzStageOne(Span<byte> data, uint seed, PurpleCpzProfile profile, CancellationToken token)
    {
        Span<uint> key = stackalloc uint[24];
        key.Clear();
        for (int i = 0; i < Math.Min(key.Length, profile.Secret.Length); i++)
            key[i] = unchecked(profile.Secret[i] - seed);
        int shift = (int)((seed >> 24 ^ seed >> 16 ^ seed >> 8 ^ seed ^ 11u) & 15) + 7;
        int group = 5, iByte = 0;
        for (; iByte <= data.Length - 4; iByte += 4)
        {
            if ((iByte & 0xffff) == 0) token.ThrowIfCancellationRequested();
            uint coded = unchecked((U32(data[iByte..]) ^ key[group]) + profile.IndexAddend);
            uint clear = unchecked(BitOperations.RotateRight(coded, shift) + 0x01010101u);
            BinaryPrimitives.WriteUInt32LittleEndian(data[iByte..], clear);
            group = (group + 1) % key.Length;
        }
        for (; iByte < data.Length; iByte++)
        {
            data[iByte] = unchecked((byte)((data[iByte] ^ (key[group] >> ((data.Length - iByte) * 4))) - profile.IndexSubtrahend));
            group = (group + 1) % key.Length;
        }
    }

    private static void CpzDirectories(Span<byte> data, ReadOnlySpan<uint> key, uint extra, CancellationToken token)
    {
        uint seed = 0x76548aef;
        uint step = 0x10fb562au ^ extra;
        int at = 0, word = 0;
        for (; at <= data.Length - 4; at += 4, word++)
        {
            if ((at & 0xffff) == 0) token.ThrowIfCancellationRequested();
            uint coded = unchecked((U32(data[at..]) ^ key[word & 3]) - 0x4a91c262u);
            uint clear = unchecked(BitOperations.RotateLeft(coded, 3) - seed);
            BinaryPrimitives.WriteUInt32LittleEndian(data[at..], clear);
            seed = unchecked(seed + step);
        }
        for (; at < data.Length; at++, word++)
            data[at] = unchecked((byte)((data[at] ^ (key[word & 3] >> 6)) + 0x37));
    }

    private static void CpzEntries(Span<byte> data, ReadOnlySpan<uint> key, uint seed, uint extra, CancellationToken token)
    {
        uint step = 0x0139fa9bu ^ extra;
        int at = 0, word = 0;
        for (; at <= data.Length - 4; at += 4, word++)
        {
            if ((at & 0xffff) == 0) token.ThrowIfCancellationRequested();
            uint coded = unchecked((U32(data[at..]) ^ key[word & 3]) - seed);
            uint clear = unchecked(BitOperations.RotateLeft(coded, 2) + 0x37a19e8bu);
            BinaryPrimitives.WriteUInt32LittleEndian(data[at..], clear);
            seed = unchecked(seed - step);
        }
        for (; at < data.Length; at++, word++)
            data[at] = unchecked((byte)((data[at] ^ (key[word & 3] >> 4)) + 5));
    }

    private static PurpleCpzState MakeCpzPayloadState(PurpleCpzProfile profile, uint[] hash, uint master)
    {
        var table = MakeCpzTable(hash[3], master, profile.DecoderFactor);
        Span<byte> baseKey = stackalloc byte[64];
        for (int i = 0; i < 16; i++) BinaryPrimitives.WriteUInt32LittleEndian(baseKey[(i * 4)..], profile.Secret[i]);
        for (int i = 0; i < baseKey.Length; i++) baseKey[i] = (byte)((hash[1] >> 2) ^ table[baseKey[i]]);
        var words = new uint[16];
        for (int i = 0; i < words.Length; i++) words[i] = U32(baseKey[(i * 4)..]);
        return new(hash, table, words);
    }

    private static byte[] RestorePurpleCpz(DirectoryReader reader, Entry entry, CancellationToken token)
    {
        var data = reader.Read(entry.Offset, checked((int)entry.Length), LegacyCompression.MaxOutput);
        if (entry.Key != 0)
        {
            var state = reader.PurpleCpzPayload!;
            var profile = PurpleCpzStock.Value;
            uint seed = unchecked((uint)entry.Channels);
            uint key = profile.EntryInitKey;
            int s = profile.EntryKeyPos, at = 0;
            for (; at <= data.Length - 4; at += 4)
            {
                if ((at & 0xffff) == 0) token.ThrowIfCancellationRequested();
                uint left = state.Secret[(key >> 6) & 15] ^ seed;
                uint right = (state.Secret[s] ^ seed) >> 1;
                uint plain = state.Hash[key & 3] ^ unchecked((U32(data.AsSpan(at)) ^ left ^ right) - seed);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at), plain);
                key = unchecked(key + seed + plain);
                s = (s + 1) & 15;
            }
            for (; at < data.Length; at++) data[at] = state.Table[data[at] ^ profile.EntryTailKey];
        }
        if (data.Length > 48 && At(data, "PS2A"u8)) return ExpandCpzPs2(data, token);
        if (data.Length > 64 && At(data, "PB3B"u8))
        {
            byte even = data[^3], odd = data[^2];
            int source = data.Length - 47;
            for (int i = 8; i < 0x34; i += 2)
            {
                data[i] = unchecked((byte)((data[i] ^ even) - data[source++]));
                data[i + 1] = unchecked((byte)((data[i + 1] ^ odd) - data[source++]));
            }
        }
        return data;
    }

    private static IEnumerable<string> CpzCompanions(string path)
    {
        string companion = Path.Combine(Path.GetDirectoryName(path)!, "start.ps3");
        if (!File.Exists(companion)) return [];
        using var stream = File.OpenRead(path);
        Span<byte> marker = stackalloc byte[4];
        return stream.ReadAtLeast(marker, marker.Length, false) == marker.Length && At(marker, "CPZ7"u8) ?
            [companion] : [];
    }

    private static PurpleCpzExternal ReadCpzExternal(DirectoryReader reader)
    {
        string path = Path.Combine(Path.GetDirectoryName(reader.PathName)!, "start.ps3");
        if (!File.Exists(path)) return default;
        ProjectOrganizer.CheckPath(reader.Root, path);
        using var input = File.OpenRead(path);
        Check(input.Length <= 32 * 1024 * 1024);
        var wire = new byte[(int)input.Length];
        input.ReadExactly(wire);
        if (wire.Length < 48 || !At(wire, "PS2A"u8)) return default;
        var data = ExpandCpzPs2(wire, reader.Cancellation);
        long codeStart = 48 + 4L * U32(data.AsSpan(16));
        long strings = codeStart + U32(data.AsSpan(20));
        long stringsEnd = strings + U32(data.AsSpan(28));
        if (stringsEnd > data.Length) return default;
        int id = -1;
        for (int p = (int)strings; p < stringsEnd;)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            int end = Array.IndexOf(data, (byte)0, p, (int)stringsEnd - p);
            if (end < 0) end = (int)stringsEnd;
            if (end > p && Path.GetFileName(Japanese.GetString(data, p, end - p)).Equals(reader.FileName, StringComparison.OrdinalIgnoreCase))
            {
                id = p - (int)strings;
                break;
            }
            p = end + 1;
        }
        if (id < 0) return default;
        for (int p = (int)Math.Max(51, codeStart); p <= strings - 4; p++)
        {
            if ((p & 0xffff) == 0) reader.Cancellation.ThrowIfCancellationRequested();
            if (U32(data.AsSpan(p)) == (uint)id && At(data.AsSpan(p - 51), [2, 0, 1]))
                return new(U32(data.AsSpan(p - 12)), U32(data.AsSpan(p - 24)),
                    U32(data.AsSpan(p - 36)), U32(data.AsSpan(p - 48)));
        }
        return default;
    }

    private static byte[] ExpandCpzPs2(byte[] data, CancellationToken token)
    {
        int expected = checked((int)U32(data.AsSpan(40)));
        Check(expected <= LegacyCompression.MaxOutput - 48);
        uint seed = U32(data.AsSpan(12));
        int shift = (int)(seed >> 20) % 5 + 1;
        byte key = (byte)((seed >> 24) + (seed >> 3));
        for (int i = 48; i < data.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            byte value = unchecked((byte)((data[i] - 0x7c) ^ key));
            data[i] = (byte)((value >> shift) | (value << (8 - shift)));
        }
        byte[] output = new byte[48 + expected];
        data.AsSpan(0, 48).CopyTo(output);
        byte[] window = new byte[2048];
        int read = 48, write = 48, position = 0x7df;
        while (write < output.Length)
        {
            token.ThrowIfCancellationRequested();
            Check(read < data.Length);
            int flags = data[read++];
            for (int bit = 0; bit < 8 && write < output.Length; bit++)
            {
                if ((flags & (1 << bit)) != 0)
                {
                    Check(read < data.Length);
                    Append(data[read++]);
                }
                else
                {
                    Check(read <= data.Length - 2);
                    int low = data[read++], high = data[read++];
                    int offset = low | ((high & 0xe0) << 3), count = (high & 31) + 2;
                    Check(count <= output.Length - write);
                    for (int i = 0; i < count; i++) Append(window[(offset + i) & 2047]);
                }
            }
        }
        return output;

        void Append(byte value)
        {
            output[write++] = value;
            window[position++ & 2047] = value;
        }
    }
}

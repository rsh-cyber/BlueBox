using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record NekoHashMember(uint Folder, uint Hash, long Offset, uint Stored);
    private sealed record NekoKnownName(string Name, byte[] Encoded);

    private static readonly Encoding NekoCp932 = Encoding.GetEncoding(932);
    private static readonly Lazy<byte[]> NekoNameMaps = new(() => NekoResource("BlueBox.NekoArchiveNameMaps", 512));
    private static readonly Lazy<NekoKnownName[]> NekoKnownFiles = new(ReadNekoKnownFiles);
    private static readonly string[] NekoFolderNames =
    [
        "image/actor", "image/back", "image/mask", "image/visual", "image/actor/big",
        "image/face", "image/actor/b", "image/actor/bb", "image/actor/s", "image/actor/ss",
        "sound/bgm", "sound/env", "sound/se", "sound/bgv", "voice", "script", "system", "count"
    ];

    private static byte[] NekoResource(string name, int size)
    {
        using var input = typeof(LegacyArchives).Assembly.GetManifestResourceStream(name)!;
        var result = new byte[size];
        input.ReadExactly(result);
        return result;
    }

    private static NekoKnownName[] ReadNekoKnownFiles()
    {
        using var source = typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.NekoArchiveNames")!;
        using var compressed = new GZipStream(source, CompressionMode.Decompress);
        using var list = new StreamReader(compressed, Encoding.UTF8);
        var result = new List<NekoKnownName>();
        while (list.ReadLine() is { } line)
        {
            if (line.Length != 0) result.Add(new(line, NekoCp932.GetBytes(line)));
        }
        return result.ToArray();
    }

    private static void ReadNekoNamedDat(DirectoryReader reader)
    {
        int count = Count(reader.Dword(16));
        var rows = new List<(string Name, uint Offset, uint Length, byte Key)>(count);
        long position = 20;
        uint nameKey = 0x9999;
        for (int item = 0; item < count; item++)
        {
            var head = reader.Read(position, 2);
            int nameLength = head[1];
            Check(nameLength > 0);
            var name = reader.Read(position + 2, nameLength);
            TransformNekoNamedDat(name, ref nameKey, reader.Cancellation);
            var fields = reader.Read(position + 2 + nameLength, 8);
            rows.Add((CString(name), U32(fields), U32(fields.AsSpan(4)), head[0]));
            position += 10 + nameLength;
        }
        foreach (var row in rows)
        {
            Check(row.Offset >= position);
            reader.Add(row.Name, row.Offset, row.Length, row.Key == 0 ? Storage.Plain : Storage.NekoNamedDat, key: row.Key);
        }
    }

    private static void TransformNekoNamedDat(Span<byte> data, ref uint key, CancellationToken token)
    {
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            key = unchecked(key * 0x10dcdu);
            uint mask = key ^ (key >> 11);
            mask ^= (mask << 7) & 0x31518a63;
            mask ^= (mask << 15) & 0x17f1ca43;
            data[i] ^= (byte)(mask ^ (mask >> 18));
        }
    }

    private static void ReadNekoHashArchive(DirectoryReader reader, bool versionTwo)
    {
        var header = reader.Read(0, versionTwo ? 28 : 24);
        uint archiveKey = U32(header.AsSpan(versionTwo ? 12 : 8));
        uint indexKey = U32(header.AsSpan(16));
        var cipher = versionTwo ? new NekoSimdCipher(archiveKey) : null;
        if (cipher != null) cipher.Decode(header.AsSpan(20, 8), indexKey, reader.Cancellation);
        int length = checked((int)U32(header.AsSpan(20)));
        Check(length >= (versionTwo ? 20 : 16) && length <= 32 * 1024 * 1024 &&
              (!versionTwo || length == U32(header.AsSpan(24))));
        long start = header.Length + (versionTwo ? (length + 7) & ~7 : length);
        Check(start <= reader.Length);
        var directory = reader.Read(header.Length, length);
        if (cipher == null) DecodeNekoV1(directory, indexKey, reader.Cancellation);
        else cipher.Decode(directory, indexKey, reader.Cancellation);
        var members = ParseNekoHashIndex(directory, start, reader, versionTwo);

        uint multiplier = versionTwo ? 0x100002au : 81u;
        var mapping = NekoNameMaps.Value.AsSpan(versionTwo ? 256 : 0, 256);
        var folders = new Dictionary<uint, string>();
        foreach (var folder in NekoFolderNames)
            folders.TryAdd(NekoNameHash(NekoCp932.GetBytes(folder), mapping, archiveKey, multiplier), folder);
        var targets = members.Select(member => member.Hash).ToHashSet();
        var names = new Dictionary<uint, string>();
        foreach (var file in NekoKnownFiles.Value)
        {
            if (targets.Count == 0) break;
            uint hash = NekoNameHash(file.Encoded, mapping, archiveKey, multiplier);
            if (targets.Remove(hash)) names.Add(hash, file.Name);
        }
        foreach (var row in members)
        {
            string folder = folders.GetValueOrDefault(row.Folder) ?? row.Folder.ToString("X8");
            bool named = names.TryGetValue(row.Hash, out string? leaf);
            string name = folder + "/" + (leaf ?? row.Hash.ToString("X8"));
            AddNekoHashMember(reader, row, name, named, cipher);
        }
    }

    private static List<NekoHashMember> ParseNekoHashIndex(byte[] data, long position, DirectoryReader reader, bool versionTwo)
    {
        var files = new List<NekoHashMember>();
        int header = versionTwo ? 12 : 8;
        for (int at = 0; at < data.Length;)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(at <= data.Length - header);
            var group = data.AsSpan(at);
            uint folder = U32(group);
            int count = checked((int)U32(group[4..]));
            Check(count <= (group.Length - header) / 8 && count <= 200000 - files.Count &&
                  (!versionTwo || count == U32(group[8..])));
            at += header;
            for (int item = 0; item < count; item++, at += 8)
            {
                var row = data.AsSpan(at, 8);
                uint size = U32(row[4..]);
                long region = size + (versionTwo ? 0L : 8L);
                Check(position <= reader.Length && region <= reader.Length - position);
                files.Add(new(folder, U32(row), position, size));
                position += region;
            }
        }
        Check(files.Count > 0);
        return files;
    }

    private static uint NekoNameHash(ReadOnlySpan<byte> name, ReadOnlySpan<byte> mapping, uint seed, uint multiplier)
    {
        foreach (byte value in name)
            seed = unchecked(multiplier * (mapping[value] ^ seed));
        return seed;
    }

    private static void AddNekoHashMember(DirectoryReader reader, NekoHashMember row, string name, bool named, NekoSimdCipher? cipher)
    {
        var method = Storage.Plain;
        long position = row.Offset;
        uint size = row.Stored, key = 0;
        if (cipher == null)
        {
            var fields = reader.Read(position, 8);
            key = U32(fields);
            size = U32(fields.AsSpan(4));
            Check(size <= row.Stored);
            position += 8;
            if (key != 0) method = Storage.NekoPackedOne;
        }
        else if (row.Stored > 12)
        {
            var fields = reader.Read(position, 12);
            key = U32(fields);
            cipher.Decode(fields.AsSpan(4), key, reader.Cancellation);
            uint bytes = U32(fields.AsSpan(4));
            if (bytes == U32(fields.AsSpan(8)))
            {
                Check(bytes <= row.Stored - 12);
                size = bytes;
                position += 12;
                method = Storage.NekoPackedTwo;
            }
        }

        if (!named)
        {
            var head = reader.Read(position, (int)Math.Min(size, 16));
            if (method == Storage.NekoPackedOne) DecodeNekoV1(head, key, reader.Cancellation);
            else if (method == Storage.NekoPackedTwo) cipher!.Decode(head, key, reader.Cancellation);
            name = DecodedMediaName(name, head);
        }
        reader.Add(name, position, size, method, channels: unchecked((int)key));
    }

    private static byte[] RestoreNekoPacket(DirectoryReader reader, Entry entry, CancellationToken token)
    {
        var data = reader.Read(entry.Offset, checked((int)entry.Length), LegacyCompression.MaxOutput);
        if (entry.Method == Storage.NekoNamedDat)
        {
            uint seed = 0x9999u + entry.Key;
            TransformNekoNamedDat(data, ref seed, token);
        }
        else if (entry.Method == Storage.NekoPackedOne)
            DecodeNekoV1(data, unchecked((uint)entry.Channels), token);
        else
            new NekoSimdCipher(reader.Dword(12)).Decode(data, unchecked((uint)entry.Channels), token);
        return data;
    }

    private static void DecodeNekoV1(Span<byte> data, uint seed, CancellationToken token)
    {
        if (seed == 0) return;
        uint first = seed ^ unchecked(seed + 1566083941u);
        uint second = first ^ unchecked(seed - 899497514u);
        uint low = second ^ unchecked(first - 1894007588u);
        uint high = low ^ unchecked(second + 1812433253u);
        ulong key = low | ((ulong)high << 32);
        Span<byte> buffer = stackalloc byte[8];
        for (int i = 0; i < data.Length; i += 8)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            var block = data.Slice(i, Math.Min(8, data.Length - i));
            ulong plain = ReadNekoWord(block, buffer) ^ key;
            WriteNekoWord(block, buffer, plain);
            key = PackedLanes(key, plain, 16, true);
        }
    }

    private static ulong PackedLanes(ulong left, ulong right, int width, bool add)
    {
        ulong mask = (1UL << width) - 1;
        ulong value = 0;
        for (int bit = 0; bit < 64; bit += width)
        {
            ulong a = (left >> bit) & mask;
            ulong b = (right >> bit) & mask;
            ulong lane = unchecked(add ? a + b : a - b);
            value |= (lane & mask) << bit;
        }
        return value;
    }

    private static ulong ReadNekoWord(ReadOnlySpan<byte> data, Span<byte> buffer)
    {
        if (data.Length == 8) return BinaryPrimitives.ReadUInt64LittleEndian(data);
        buffer.Clear();
        data.CopyTo(buffer);
        return BinaryPrimitives.ReadUInt64LittleEndian(buffer);
    }

    private static void WriteNekoWord(Span<byte> data, Span<byte> buffer, ulong value)
    {
        if (data.Length == 8) BinaryPrimitives.WriteUInt64LittleEndian(data, value);
        else
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buffer, value);
            buffer[..data.Length].CopyTo(data);
        }
    }

    private sealed class NekoSimdCipher
    {
        private static readonly int[] LaneWidth = [0, 8, 16, 32, 8, 16, 32, 0, 8, 16, 32, 8, 16, 32];
        private readonly (int Operation, int Register)[] instructions = new (int, int)[4];
        private readonly int[] shuffle = new int[6];
        private readonly ulong[] seeds = new ulong[40];

        internal NekoSimdCipher(uint key)
        {
            for (int i = 3; i >= 0; i--)
            {
                int operation = (((int)(key & 0xffff) >> (4 * i)) + 7 + (int)(key >> 28)) % LaneWidth.Length;
                int operand = ((int)((key >> 16) & 0xfff) >> (3 * i)) % 6;
                instructions[3 - i] = (operation, operand);
            }
            for (int i = 0; i < shuffle.Length; i++)
                shuffle[i] = (int)(unchecked(key + (uint)i) % 6);
            uint a = 0, b = 0, bits = key;
            do
            {
                b ^= 1;
                a = (((a << 1) | b) << (int)(bits & 1)) | b;
                bits >>= 1;
            } while ((a & 0x80000000) == 0);
            uint seed = a << 1;
            uint current = unchecked(seed + BinaryPrimitives.ReverseEndianness(seed));
            int warmup = (byte)seed;
            if (warmup == 0) warmup = 256;
            for (int i = 0; i < warmup; i++) current = Mix(current, seed);
            for (int i = 0; i < seeds.Length; i++)
            {
                uint low = Mix(current, seed);
                current = Mix(low, seed);
                seeds[i] = low | ((ulong)current << 32);
            }
        }

        private static uint Mix(uint value, uint seed)
        {
            uint x = seed ^ value;
            return (x << 4) ^ (x >> 4) ^ (x << 3) ^ (x >> 3) ^ x;
        }

        internal void Decode(Span<byte> data, uint seed, CancellationToken token)
        {
            Span<ulong> keys = stackalloc ulong[6];
            for (int i = 0; i < keys.Length; i++)
            {
                keys[i] = seeds[seed % 40];
                seed /= 40;
            }
            Span<byte> buffer = stackalloc byte[8];
            for (int i = 0; i < data.Length; i += 8)
            {
                if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
                var dataWord = data.Slice(i, Math.Min(8, data.Length - i));
                ulong word = ReadNekoWord(dataWord, buffer);
                foreach (var (operation, register) in instructions)
                {
                    int width = LaneWidth[operation];
                    word = width == 0 ? word ^ keys[register] :
                        PackedLanes(word, keys[register], width, operation is <= 3 or >= 11);
                }
                WriteNekoWord(dataWord, buffer, word);
                foreach (int register in shuffle)
                    keys[register] = unchecked(keys[register] + keys[(register + 1) % keys.Length]);
            }
        }
    }
}

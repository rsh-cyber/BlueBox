using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record RepiProfile(string Title, uint[] Key);

    private static readonly Encoding RepiCodePage = Encoding.GetEncoding(932);
    private static readonly Lazy<RepiProfile[]> RepiProfiles = new(() =>
    {
        using var input = typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.RepiProfiles")!;
        return JsonSerializer.Deserialize<RepiProfile[]>(input)!;
    });
    private static readonly Lazy<Dictionary<Guid, string>> RepiNames = new(ReadRepiNames);

    private static void ReadRepiPack(DirectoryReader reader)
    {
        var header = reader.Read(0, 20);
        uint version = U32(header.AsSpan(8));
        Check(version is 2 or 3 or 5);
        uint nameSize = U32(header.AsSpan(12));
        long start = 20L + nameSize;
        Check(nameSize >= 4 && start <= reader.Length);
        var filename = RepiCodePage.GetBytes(reader.FileName);
        Check(filename.Length >= 4);
        uint keyId = U32(header.AsSpan(16)) ^ U32(filename);
        var profile = RepiProfiles.Value.FirstOrDefault(profile => profile.Key[0] == keyId);
        if (profile == null) throw new InvalidDataException("RepiPack 缺少与文件名匹配的目录方案。");
        var encryption = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(encryption, profile.Key[2]);
        BinaryPrimitives.WriteUInt32LittleEndian(encryption.AsSpan(4), profile.Key[1]);
        int count = Count(reader.Dword(start - 4));
        int rowSize = version == 5 ? 0x20 : 0x50;
        var directory = reader.Read(start, count * rowSize);
        long dataStart = start + directory.Length;
        for (int item = 0; item < count; item++)
        {
            var row = directory.AsSpan(item * rowSize, rowSize);
            UndoRepiWords(row, profile.Key[2], profile.Key[1], reader.Cancellation);
            if (version == 5)
            {
                var hash = row[..16];
                uint offset = U32(row[16..]), size = U32(row[20..]), expanded = U32(row[24..]);
                Check(offset >= dataStart);
                if (RepiNames.Value.TryGetValue(new Guid(hash), out var name))
                    AddRepiMember(reader, name, offset, size, expanded, -1, encryption);
                else
                    reader.Add(Convert.ToHexString(hash).ToLowerInvariant(), offset, size);
            }
            else
            {
                string name = CString(row[..64], encoding: RepiCodePage);
                uint offset = U32(row[64..]), expanded = U32(row[68..]), size = U32(row[72..]);
                int mode = BinaryPrimitives.ReadInt32LittleEndian(row[76..]);
                Check(offset >= dataStart);
                AddRepiMember(reader, name, offset, size, expanded, mode, encryption);
            }
        }
    }

    private static void AddRepiMember(DirectoryReader reader, string name, uint offset, uint size, uint expanded, int mode, byte[] encryption)
    {
        byte[]? mask = null;
        if (mode == -1)
        {
            mask = RepiFoldedName(name);
            Array.Reverse(mask);
        }
        else if (mode is 1 or 2) mask = encryption;

        bool packed = size != expanded;
        if (mask == null && !packed) reader.Add(name, offset, size);
        else reader.Add(name, offset, size, Storage.RepiPayload,
            expanded: packed ? checked((int)expanded) : 0, key: packed ? (byte)1 : (byte)0,
            bits: mode, mask: mask);
    }

    private static Dictionary<Guid, string> ReadRepiNames()
    {
        using var resource = typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.RepiFileNames")!;
        using var gzip = new GZipStream(resource, CompressionMode.Decompress);
        using var lines = new StreamReader(gzip, Encoding.UTF8);
        var result = new Dictionary<Guid, string>();
        Span<byte> digest = stackalloc byte[16];
        while (lines.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            MD5.HashData(RepiFoldedName(line), digest);
            result[new Guid(digest)] = line;
        }
        return result;
    }

    private static byte[] RepiFoldedName(string name)
    {
        var bytes = RepiCodePage.GetBytes(name);
        for (int i = 0; i < bytes.Length; i++)
        {
            byte value = bytes[i];
            if (value is >= (byte)'A' and <= (byte)'Z') bytes[i] = (byte)(value + 0x20);
            else if (value is > 0x7f and < 0xa1 or > 0xdf) i++;
        }
        return bytes;
    }

    private static void UndoRepiWords(Span<byte> data, uint key, uint seed, CancellationToken token)
    {
        for (int i = 0; i <= data.Length - 4; i += 4)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            uint decoded = U32(data[i..]) ^ key;
            BinaryPrimitives.WriteUInt32LittleEndian(data[i..], decoded);
            key = unchecked(key + (BitOperations.RotateLeft(decoded, 16) ^ seed));
        }
    }

    private static byte[] RestoreRepi(DirectoryReader reader, Entry entry, CancellationToken token)
    {
        var payload = reader.Read(entry.Offset, checked((int)entry.Length), LegacyCompression.MaxOutput);
        switch (entry.Bits)
        {
            case -1:
                UndoRepiHashMask(payload, entry.Buffer!, token);
                break;
            case 1:
                UndoRepiWords(payload, U32(entry.Buffer!), U32(entry.Buffer!.AsSpan(4)), token);
                break;
            case 2:
                for (int i = 0; i < payload.Length; i++)
                {
                    if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
                    int value = payload[i];
                    payload[i] = (byte)((value >> 2 | value << 6) ^ entry.Buffer![0]);
                }
                break;
        }
        if (entry.Key == 0) return payload;
        var expanded = LegacyCompression.Lzss(payload, token, entry.Expanded == 0 ? null : entry.Expanded);
        Check(expanded.Length == entry.Expanded);
        return expanded;
    }

    private static void UndoRepiHashMask(byte[] payload, byte[] reversedName, CancellationToken token)
    {
        Check(reversedName.Length != 0);
        int bytes = Math.Min(payload.Length, 1024);
        Span<uint> state = stackalloc uint[] { 0x67452301, 0xefcdab89, 0x98badcfe, 0x10325476 };
        Span<byte> block = stackalloc byte[64];
        Span<byte> mask = stackalloc byte[16];
        ulong bits = 0;
        for (int i = 0; i * 16 < bytes; i++)
        {
            token.ThrowIfCancellationRequested();
            var input = reversedName.AsSpan(i % reversedName.Length);
            bits += (ulong)input.Length * 8;
            while (input.Length >= 64)
            {
                RepiMd5Block(state, input[..64]);
                input = input[64..];
            }
            block.Clear();
            input.CopyTo(block);
            block[input.Length] = 0x80;
            if (input.Length >= 56)
            {
                RepiMd5Block(state, block);
                block.Clear();
            }
            // The engine finalizes every fragment but carries the state and total bit count into the next one.
            BinaryPrimitives.WriteUInt64LittleEndian(block[56..], bits);
            RepiMd5Block(state, block);
            for (int word = 0; word < state.Length; word++)
                BinaryPrimitives.WriteUInt32LittleEndian(mask[(word * 4)..], state[word]);
            int position = i * 16;
            for (int n = 0; n < Math.Min(16, bytes - position); n++)
                payload[position + n] ^= mask[n];
        }
    }

    private static readonly int[] RepiMd5Shift =
        [7, 12, 17, 22, 5, 9, 14, 20, 4, 11, 16, 23, 6, 10, 15, 21];
    private static readonly uint[] RepiMd5Sine =
    [
        0xd76aa478, 0xe8c7b756, 0x242070db, 0xc1bdceee, 0xf57c0faf, 0x4787c62a, 0xa8304613, 0xfd469501,
        0x698098d8, 0x8b44f7af, 0xffff5bb1, 0x895cd7be, 0x6b901122, 0xfd987193, 0xa679438e, 0x49b40821,
        0xf61e2562, 0xc040b340, 0x265e5a51, 0xe9b6c7aa, 0xd62f105d, 0x02441453, 0xd8a1e681, 0xe7d3fbc8,
        0x21e1cde6, 0xc33707d6, 0xf4d50d87, 0x455a14ed, 0xa9e3e905, 0xfcefa3f8, 0x676f02d9, 0x8d2a4c8a,
        0xfffa3942, 0x8771f681, 0x6d9d6122, 0xfde5380c, 0xa4beea44, 0x4bdecfa9, 0xf6bb4b60, 0xbebfbc70,
        0x289b7ec6, 0xeaa127fa, 0xd4ef3085, 0x04881d05, 0xd9d4d039, 0xe6db99e5, 0x1fa27cf8, 0xc4ac5665,
        0xf4292244, 0x432aff97, 0xab9423a7, 0xfc93a039, 0x655b59c3, 0x8f0ccc92, 0xffeff47d, 0x85845dd1,
        0x6fa87e4f, 0xfe2ce6e0, 0xa3014314, 0x4e0811a1, 0xf7537e82, 0xbd3af235, 0x2ad7d2bb, 0xeb86d391
    ];

    private static void RepiMd5Block(Span<uint> state, ReadOnlySpan<byte> block)
    {
        Span<uint> words = stackalloc uint[16];
        for (int i = 0; i < words.Length; i++) words[i] = U32(block[(i * 4)..]);
        uint a = state[0], b = state[1], c = state[2], d = state[3];
        unchecked
        {
            for (int round = 0; round < 64; round++)
            {
                var (mix, word) = (round >> 4) switch
                {
                    0 => ((b & c) | (~b & d), round),
                    1 => ((d & b) | (~d & c), (5 * round + 1) & 15),
                    2 => (b ^ c ^ d, (3 * round + 5) & 15),
                    _ => (c ^ (b | ~d), (7 * round) & 15)
                };
                int shift = RepiMd5Shift[(round >> 4) * 4 + (round & 3)];
                uint next = b + BitOperations.RotateLeft(a + mix + words[word] + RepiMd5Sine[round], shift);
                a = d;
                d = c;
                c = b;
                b = next;
            }
            state[0] += a;
            state[1] += b;
            state[2] += c;
            state[3] += d;
        }
    }
}

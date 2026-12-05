using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static bool HasGPlayVersion(ReadOnlySpan<byte> header)
    {
        if (header.Length < 16 || !header.StartsWith("AA"u8)) return false;
        foreach (byte value in header.Slice(2, 10))
            if (value is < (byte)'0' or > (byte)'9') return false;
        return true;
    }

    private static void ReadGPlayYsk(DirectoryReader reader)
    {
        byte[] header = reader.Read(0, 16);
        Check(HasGPlayVersion(header));
        int count = Count(U32(header.AsSpan(12)));
        const int rowLength = 24;
        byte[] table = reader.Read(16, count * rowLength);
        long position = 16L + table.Length;
        for (int i = 0; i < count; i++)
        {
            var row = table.AsSpan(i * rowLength, rowLength);
            string name = CString(row[..20]);
            long length = U32(row[20..]);
            var method = Path.GetExtension(name).ToLowerInvariant() is ".txt" or ".dat" or ".jpg" or ".bmp"
                ? Storage.GPlayPayload : Storage.Plain;
            reader.Add(name, position, length, method);
            position += length;
        }
    }

    private static byte[] RestoreGPlayPayload(byte[] data, string name, CancellationToken token)
    {
        string extension = Path.GetExtension(name).ToLowerInvariant();
        int start = 0, step = extension == ".jpg" ? 0x1000 : 8;
        int limit = data.Length;
        if (extension == ".bmp")
        {
            Check(data.Length >= 30);
            int depth = U16(data.AsSpan(0x1c));
            if (depth == 4) data[0x1c] = 8;
            if (depth == 16) data[0x1c] = 24;
            start = 0x36 + 0x493aa;
            step = 0xa0;
            limit -= 7;
        }
        else if (extension is ".txt" or ".dat" && data.Length > 0 && data[0] is (byte)'#' or (byte)'*') return data;

        if (start >= limit) return data;
        var cipher = GPlayDecoder.Value;
        Span<byte> block = stackalloc byte[8];
        for (int position = start; position < limit; position += step)
        {
            token.ThrowIfCancellationRequested();
            var part = data.AsSpan(position, Math.Min(8, data.Length - position));
            block.Clear();
            part.CopyTo(block);
            ulong decoded = cipher.Decode(BinaryPrimitives.ReadUInt64LittleEndian(block));
            BinaryPrimitives.WriteUInt64LittleEndian(block, decoded);
            block[..part.Length].CopyTo(part);
        }
        return data;
    }

    private static readonly Lazy<GPlayBlockCipher> GPlayDecoder = new(() =>
    {
        using var input = typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.GPlayCipherTables")
            ?? throw new InvalidDataException("GPlay YSK 变换参数缺失。");
        var tables = new byte[800];
        input.ReadExactly(tables);
        return new GPlayBlockCipher(tables);
    });

    private sealed class GPlayBlockCipher
    {
        private readonly ulong[] keys = new ulong[16];
        private readonly byte[] inputHigh, inputLow, outputOrder, roundOrder;
        private readonly uint[] boxes = new uint[512];

        internal GPlayBlockCipher(byte[] tables)
        {
            for (int i = 0; i < keys.Length; i++) keys[i] = BinaryPrimitives.ReadUInt64LittleEndian(tables.AsSpan(8 * i));
            inputHigh = tables[128..160];
            inputLow = tables[160..192];
            outputOrder = tables[192..256];
            roundOrder = tables[256..288];
            for (int lane = 0; lane < 8; lane++)
            {
                for (int index = 0; index < 64; index++)
                {
                    int row = 2 * (index & 1) + (index >> 5);
                    int column = ReverseNibble((index >> 1) & 15);
                    int value = tables[288 + lane * 64 + row * 16 + column];
                    boxes[lane * 64 + index] = (uint)ReverseNibble(value) << (4 * lane);
                }
            }
        }

        internal ulong Decode(ulong block)
        {
            uint left = (uint)SelectBits(block, inputHigh);
            uint right = (uint)SelectBits(block, inputLow);
            for (int round = keys.Length - 1; round >= 0; round--)
            {
                uint result = 0;
                ulong key = keys[round];
                for (int lane = 0; lane < 8; lane++)
                {
                    int expanded = (int)((BitOperations.RotateRight(right, 4 * lane - 1) ^ key) & 63);
                    result |= boxes[lane * 64 + expanded];
                    key >>= 6;
                }
                uint next = left ^ (uint)SelectBits(result, roundOrder);
                left = right;
                right = next;
            }
            return SelectBits(((ulong)left << 32) | right, outputOrder);
        }

        private static ulong SelectBits(ulong value, byte[] order)
        {
            ulong output = 0;
            for (int i = 0; i < order.Length; i++) output |= (value >> order[i] & 1) << i;
            return output;
        }

        private static int ReverseNibble(int value) => (value & 1) << 3 | (value & 2) << 1 | (value & 4) >> 1 | (value & 8) >> 3;
    }

    private sealed record SeleneProfile(string Title, string PassPhrase);
    private static readonly Lazy<byte[][]> SeleneMasks = new(() =>
    {
        using var input = typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.SeleneKcapProfiles")
            ?? throw new InvalidDataException("Selene KCAP 方案表缺失。");
        var profiles = JsonSerializer.Deserialize<SeleneProfile[]>(input, DataJson.Options)
            ?? throw new InvalidDataException("Selene KCAP 方案表不可用。");
        return profiles.Select(item => item.PassPhrase.Length < 8 ? "Selene.Default.Password" : item.PassPhrase)
            .Distinct(StringComparer.Ordinal).Select(BuildSeleneMask).ToArray();
    });

    private static void ReadSeleneKcap(DirectoryReader reader)
    {
        int count = Count(reader.Dword(4));
        const int rowLength = 84;
        byte[] table = reader.Read(8, rowLength * count);
        long first = 8L + table.Length;
        var entries = new List<(string Name, long Offset, long Length, bool Encrypted)>(count);
        var candidates = new List<byte[]>();
        bool hasEncrypted = false;
        bool hasEvidence = false;
        Span<byte> plain = stackalloc byte[12];
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = table.AsSpan(i * rowLength, rowLength);
            string name = CatalogArchives.SafeName(CString(row[..64]));
            long offset = U32(row[72..]);
            long length = U32(row[76..]);
            bool encrypted = U32(row[80..]) != 0;
            Check(offset >= first && offset <= reader.Length && length <= reader.Length - offset);
            entries.Add((name, offset, length, encrypted));
            if (!encrypted) continue;
            if (!hasEncrypted) candidates.AddRange(SeleneMasks.Value);
            hasEncrypted = true;
            var (signatureLength, extension) = SeleneSignature(name);
            if (signatureLength == 0) continue;
            Check(length >= signatureLength);
            hasEvidence = true;
            byte[] stored = reader.Read(offset, signatureLength);
            for (int trial = candidates.Count - 1; trial >= 0; trial--)
            {
                byte[] key = candidates[trial];
                for (int index = 0; index < stored.Length; index++) plain[index] = (byte)(stored[index] ^ key[index]);
                if (!MatchesSeleneSignature(plain[..signatureLength], length, extension)) candidates.RemoveAt(trial);
            }
        }

        if (hasEncrypted && (!hasEvidence || candidates.Count != 1))
            throw new InvalidDataException("Selene KCAP 条目头无法确认唯一的口令方案。");
        foreach (var entry in entries)
            reader.Add(entry.Name, entry.Offset, entry.Length, entry.Encrypted ? Storage.RepeatingMask : Storage.Plain,
                mask: entry.Encrypted ? candidates[0] : null);
    }

    private static (int Length, string Extension) SeleneSignature(string name)
    {
        string extension = Path.GetExtension(name).ToLowerInvariant();
        int length = extension switch
        {
            ".png" => 8,
            ".wav" => 12,
            ".ogg" => 5,
            ".bmp" => 10,
            ".jpg" or ".jpeg" => 3,
            ".gif" => 6,
            _ => 0
        };
        return (length, extension);
    }

    private static bool MatchesSeleneSignature(ReadOnlySpan<byte> header, long length, string extension) => extension switch
    {
        ".png" => header.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
        ".wav" => header.StartsWith("RIFF"u8) && header[8..].SequenceEqual("WAVE"u8),
        ".ogg" => header.SequenceEqual("OggS\0"u8),
        ".bmp" => header.StartsWith("BM"u8) && U32(header[2..]) == length && U32(header[6..]) == 0,
        ".jpg" or ".jpeg" => header[0] == 255 && header[1] == 216 && header[2] == 255,
        ".gif" => header.SequenceEqual("GIF87a"u8) || header.SequenceEqual("GIF89a"u8),
        _ => false
    };

    private static byte[] BuildSeleneMask(string passPhrase)
    {
        const int width = 624, stride = 397;
        var state = new int[width];
        state[0] = unchecked((int)CatalogArchives.Crc32(Japanese.GetBytes(passPhrase)));
        for (int i = 1; i < width; i++)
        {
            int previous = state[i - 1];
            state[i] = unchecked(i + 0x6c078965 * (previous ^ previous >> 30));
        }
        var table = new byte[65536];
        for (int i = 0; i < table.Length; i++)
        {
            int index = i % width;
            if (index == 0)
            {
                for (int word = 0; word < width; word++)
                {
                    int value = (state[word] & int.MinValue) | (state[(word + 1) % width] & int.MaxValue);
                    state[word] = state[(word + stride) % width] ^ (value >> 1) ^ ((value & 1) * -1727483681);
                }
            }
            int key = state[index];
            key ^= key >> 11;
            key ^= (key << 7) & unchecked((int)0x9d2c5680);
            key ^= (key << 15) & unchecked((int)0xefc60000);
            key ^= key >> 18;
            table[i] = (byte)(passPhrase[i % passPhrase.Length] ^ (key >> 16));
        }
        return table;
    }

    private static void ReadAquaSdat(DirectoryReader reader)
    {
        const int namesBase = 16;
        long endNames = reader.Dword(12);
        long firstName = namesBase + (long)reader.Dword(namesBase);
        long packStart = (endNames + 7) & ~7L;
        Check(firstName < endNames && packStart <= reader.Length - 20);
        int count = Whole(firstName - namesBase, 4);
        var header = reader.Read(packStart, 20);
        Check(header.AsSpan().StartsWith("Pack        "u8) && U32(header.AsSpan(16)) == count);
        long tableStart = packStart + header.Length;
        const int rowLength = 8;
        byte[] rows = reader.Read(tableStart, count * rowLength);
        var names = reader.Read(namesBase, count * 4);
        long firstBody = tableStart + rows.Length;
        for (int i = 0; i < count; i++)
        {
            long nameAt = namesBase + (long)U32(names.AsSpan(i * 4));
            Check(nameAt >= firstName && nameAt < endNames);
            string name = CString(reader.Read(nameAt, (int)Math.Min(4096, endNames - nameAt)), true, Utf8);
            if (name[0] == '\\') name = name[1..];
            var row = rows.AsSpan(i * rowLength, rowLength);
            long offset = U32(row);
            long length = U32(row[4..]);
            Check(offset >= firstBody);
            reader.Add(name, offset, length);
        }
    }
}

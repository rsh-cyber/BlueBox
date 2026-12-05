using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record MalieProfile(int Alignment, uint[]? Camellia, byte[]? Cfi, uint[]? Rotate);

    private static readonly Lazy<MalieProfile[]> MalieProfiles = new(() =>
    {
        using var source = typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.MalieLibpProfiles")!;
        return JsonSerializer.Deserialize<MalieProfile[]>(source)!;
    });

    private static bool IsMalieLibpCandidate(ReadOnlySpan<byte> header)
    {
        if (header.Length < 16)
            return false;
        // Plain LIB and LIBU have separate registered readers.
        if (At(header, "LIB"u8))
            return At(header, "LIBP"u8);

        Span<byte> decoded = stackalloc byte[16];
        foreach (var profile in MalieProfiles.Value)
        {
            header[..16].CopyTo(decoded);
            DecryptMalieBlock(decoded, 0, profile);
            if (At(decoded, "LIBP"u8) || At(decoded, "LIBU"u8))
                return true;
        }
        return false;
    }

    private static void ReadMalieLibp(DirectoryReader archive)
    {
        var header = archive.Read(0, 16);
        if (At(header, "LIBP"u8))
        {
            ReadMalieSectorDirectory(archive, header, MalieProfiles.Value[0].Alignment);
            return;
        }
        Check(!At(header, "LIB"u8));

        Span<byte> decoded = stackalloc byte[16];
        foreach (var profile in MalieProfiles.Value)
        {
            archive.Cancellation.ThrowIfCancellationRequested();
            header.AsSpan().CopyTo(decoded);
            DecryptMalieBlock(decoded, 0, profile);
            bool sectorDirectory = At(decoded, "LIBP"u8);
            if (!sectorDirectory && !At(decoded, "LIBU"u8))
                continue;
            archive.MalieCrypto = profile;
            try
            {
                if (sectorDirectory)
                    ReadMalieSectorDirectory(archive, decoded, profile.Alignment);
                else
                    ReadMalieUnicodeDirectory(archive, 0, archive.Length, "", 0);
                Check(archive.Rows.Count > 0);
                return;
            }
            catch (Exception e) when (e is InvalidDataException or OverflowException or System.Text.DecoderFallbackException)
            {
                archive.Rows.Clear();
                archive.MalieCrypto = null;
            }
        }
        Check(false);
    }

    private static void ReadMalieSectorDirectory(DirectoryReader archive, ReadOnlySpan<byte> header, int alignment)
    {
        const int RecordSize = 32;
        int recordCount = Count(U32(header[4..]));
        int offsetCount = Count(U32(header[8..]));
        int recordBytes = recordCount * RecordSize;
        int offsetBytes = offsetCount * 4;
        long directoryEnd = 16L + recordBytes + offsetBytes;
        long dataStart = (directoryEnd + alignment - 1) & -alignment;
        Check(dataStart <= archive.Length);
        byte[] records = ReadMalieRegion(archive, 16, recordBytes);
        byte[] offsets = ReadMalieRegion(archive, 16L + recordBytes, offsetBytes);
        int visits = 0;
        Visit("", 0, 1, 0);

        void Visit(string parent, int start, int count, int depth)
        {
            Check(start >= 0 && count >= 0 && count <= recordCount - start && depth <= 64);
            for (int i = 0; i < count; i++)
            {
                archive.Cancellation.ThrowIfCancellationRequested();
                Check(++visits <= recordCount);
                var record = records.AsSpan((start + i) * RecordSize, RecordSize);
                var nameBytes = record[..20];
                int terminator = nameBytes.IndexOf((byte)0);
                string name = Japanese.GetString(terminator < 0 ? nameBytes : nameBytes[..terminator]);
                if (name.StartsWith('/'))
                    name = name[1..];
                string path = Path.Combine(parent, name);
                uint flags = U32(record[20..]);
                int offset = BinaryPrimitives.ReadInt32LittleEndian(record[24..]);
                uint length = U32(record[28..]);
                if ((flags & 0x30000) == 0)
                {
                    Check(offset > start && offset <= recordCount && length <= recordCount - offset);
                    Visit(path, offset, (int)length, depth + 1);
                    continue;
                }

                Check(!string.IsNullOrWhiteSpace(name) && offset >= 0 && offset < offsetCount);
                long position = dataStart + ((long)U32(offsets.AsSpan(offset * 4)) << 10);
                AddMalieMember(archive, path, position, length);
            }
        }
    }

    private static void ReadMalieUnicodeDirectory(DirectoryReader archive, long start, long end, string parent, int depth)
    {
        const int RecordSize = 80;
        Check(depth <= 64 && start >= 0 && end <= archive.Length && end - start >= 16);
        byte[] header = ReadMalieRegion(archive, start, 16);
        Check(At(header, "LIBU"u8));
        int count = Count(U32(header.AsSpan(8)));
        int bytes = count * RecordSize;
        long dataStart = start + 16 + bytes;
        Check(dataStart <= end);
        byte[] table = ReadMalieRegion(archive, start + 16, bytes);
        for (int i = 0; i < count; i++)
        {
            archive.Cancellation.ThrowIfCancellationRequested();
            var record = table.AsSpan(i * RecordSize, RecordSize);
            string name = CStringUtf16(record[..68]);
            uint length = U32(record[68..]);
            long position = checked(start + BinaryPrimitives.ReadInt64LittleEndian(record[72..]));
            Check(position >= dataStart && position <= end && length <= end - position);
            string path = Path.Combine(parent, name);
            if (!name.Contains('.') && length >= 16 && At(ReadMalieRegion(archive, position, 4), "LIBU"u8))
                ReadMalieUnicodeDirectory(archive, position, position + length, path, depth + 1);
            else
                AddMalieMember(archive, path, position, length);
        }
    }

    private static void AddMalieMember(DirectoryReader archive, string name, long offset, long length)
    {
        bool restore = archive.MalieCrypto != null || name.EndsWith(".txtz", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".psbz", StringComparison.OrdinalIgnoreCase);
        archive.Add(name, offset, length, restore ? Storage.MalieLibp : Storage.Plain);
    }

    private static byte[] RestoreMalieMember(DirectoryReader archive, Entry entry, CancellationToken token)
    {
        var data = ReadMalieRegion(archive, entry.Offset, checked((int)entry.Length));
        if (entry.Name.EndsWith(".txtz", StringComparison.OrdinalIgnoreCase))
            return LegacyCompression.Inflate(data, token);
        if (entry.Name.EndsWith(".psbz", StringComparison.OrdinalIgnoreCase) && At(data, "PSBZ"u8))
        {
            Check(data.Length > 8 && U32(data.AsSpan(4)) <= int.MaxValue);
            return LegacyCompression.Inflate(data.AsSpan(8), token);
        }
        return data;
    }

    private static byte[] ReadMalieRegion(DirectoryReader archive, long start, int length)
    {
        if (archive.MalieCrypto is not { } profile || length == 0)
            return archive.Read(start, length, LegacyCompression.MaxOutput);
        long from = start & ~15L;
        int padding = (int)(start - from);
        int physical = checked((padding + length + 15) & ~15);
        byte[] data = archive.Read(from, physical, LegacyCompression.MaxOutput);
        for (int i = 0; i < data.Length; i += 16)
        {
            if ((i & 0x3ffff) == 0)
                archive.Cancellation.ThrowIfCancellationRequested();
            DecryptMalieBlock(data.AsSpan(i, 16), from + i, profile);
        }
        return length == data.Length ? data : data.AsSpan(padding, length).ToArray();
    }

    private static void DecryptMalieBlock(Span<byte> block, long offset, MalieProfile profile)
    {
        if (profile.Camellia is { } schedule)
        {
            MalieCamelliaBlock(block, offset, schedule);
            return;
        }

        var key = profile.Cfi!;
        var rotate = profile.Rotate!;
        byte first = block[0];
        for (int i = 1; i < block.Length; i++)
            block[i] ^= first;
        int blockIndex = (int)(offset >> 4) & 31;
        ReadOnlySpan<int> wordOffset = [12, 15, -14, -11];
        for (int i = 0; i < rotate.Length; i++)
        {
            int keyBits = key[(blockIndex + i * 3) & 31] ^ 0xa5;
            int wordBits = key[(blockIndex + wordOffset[i]) & 31] ^ 0xa5;
            var word = block[(i * 4)..];
            uint data = U32(word) ^ ((i & 1) == 0 ? BitOperations.RotateRight(rotate[i], keyBits) :
                BitOperations.RotateLeft(rotate[i], keyBits));
            data = (i & 1) == 0 ? BitOperations.RotateRight(data, wordBits) : BitOperations.RotateLeft(data, wordBits);
            BinaryPrimitives.WriteUInt32LittleEndian(word, data);
        }
    }
}

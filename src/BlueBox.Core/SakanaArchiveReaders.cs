using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private const uint SakanaDefaultKey = 0x2e76034b;
    private sealed record SakanaFile(int Volume, int Flags, long Offset, int Stored);

    private static string? SakanaCompanion(string path)
    {
        string directory = Path.GetDirectoryName(path)!;
        string stem = Path.GetFileNameWithoutExtension(path);
        if (stem.Length < 4 || stem.EndsWith("(00)", StringComparison.Ordinal)) return null;
        string candidate = Path.Combine(directory, stem[..4] + "(00).sx");
        if (File.Exists(candidate)) return candidate;
        int trailing = stem.LastIndexOf('-');
        if (trailing <= 0 || trailing == stem.Length - 1) return null;
        candidate = Path.Combine(directory, stem[..trailing] + "(00).sx");
        return File.Exists(candidate) ? candidate : null;
    }

    private static void ReadSakanaArchive(DirectoryReader reader)
    {
        var companion = SakanaCompanion(reader.PathName);
        Check(companion != null && SafeFiles.Within(companion, reader.Root));
        using var source = File.OpenRead(companion!);
        Check(source.Length is > 20 and <= LegacyCompression.MaxOutput);
        Span<byte> header = stackalloc byte[16];
        source.ReadExactly(header);
        Check(header.StartsWith("SSXXDEFL"u8));
        var packed = new byte[(int)source.Length - header.Length];
        source.ReadExactly(packed);
        long key = BinaryPrimitives.ReadInt32BigEndian(header[8..]);
        long seed = key ^ (961 * (key + packed.Length) - 124789) ^ SakanaDefaultKey;
        ApplySakanaMask(packed, unchecked((uint)seed), unchecked((uint)(seed >> 32)) ^ 0x2e6, reader.Cancellation);
        var index = new SakanaIndex(ReadSakanaZstandard(packed, reader.Cancellation));
        index.Read(8);
        var names = new string[Count(index.Dword())];
        for (int i = 0; i < names.Length; i++)
        {
            var field = index.Read(index.Read(1)[0]);
            int terminator = field.IndexOf((byte)0);
            names[i] = Utf8.GetString(terminator < 0 ? field : field[..terminator]);
        }
        var files = new SakanaFile[Count(index.Dword())];
        for (int i = 0; i < files.Length; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            int volume = index.Word(), flags = index.Word();
            long offset = (long)index.Dword() << 4;
            uint stored = index.Dword();
            Check(stored <= LegacyCompression.MaxOutput);
            files[i] = new(volume, flags, offset, (int)stored);
        }
        int volumes = index.Word(), current = -1;
        Check(volumes > 0);
        for (int i = 0; i < volumes; i++)
        {
            index.Read(12);
            long length = (long)index.Dword() << 4;
            if (length == reader.Length) current = i;
            index.Read(24);
        }
        Check(volumes == 1 || current >= 0);
        int additional = index.Word();
        index.Read(24 * additional);
        var paths = new string[files.Length];
        ReadSakanaTree(ref index, names, paths, "", 0, reader.Cancellation);
        for (int i = 0; i < files.Length; i++)
        {
            var file = files[i];
            Check(paths[i] != null && file.Volume < volumes);
            if (volumes > 1 && file.Volume != current) continue;
            bool transformed = (file.Flags & 0x10) == 0 || (file.Flags & 3) != 0;
            reader.Add(paths[i], file.Offset, file.Stored, transformed ? Storage.SakanaPayload : Storage.Plain, bits: file.Flags);
        }
        Check(reader.Rows.Count > 0);
    }

    private static void ReadSakanaTree(ref SakanaIndex index, string[] names, string[] paths,
                                       string parent, int depth, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Check(depth <= 64);
        int children = index.Word();
        uint nameSlot = index.Dword(), fileSlot = index.Dword();
        Check(nameSlot < names.Length);
        string part = names[nameSlot];
        Check((depth == 0 || part.Length > 0) && part is not ("." or "..") && part.AsSpan().IndexOfAny('/', '\\', ':') < 0);
        string name = parent.Length == 0 ? part : parent + "/" + part;
        if (fileSlot == uint.MaxValue)
        {
            for (int i = 0; i < children; i++)
                ReadSakanaTree(ref index, names, paths, name, depth + 1, token);
            return;
        }

        Check(children == 0 && fileSlot < paths.Length && paths[fileSlot] == null);
        paths[fileSlot] = name;
    }

    private static byte[] RestoreSakanaPayload(DirectoryReader reader, Entry entry, CancellationToken token)
    {
        var stored = reader.Read(entry.Offset, checked((int)entry.Length), LegacyCompression.MaxOutput);
        if ((entry.Bits & 0x10) == 0)
        {
            uint size = (uint)entry.Length;
            ApplySakanaMask(stored, (uint)(entry.Offset >> 4) ^ (size << 16) ^ SakanaDefaultKey, (size >> 16) ^ 0x2e6, token);
        }
        return (entry.Bits & 3) != 0 ? ReadSakanaZstandard(stored, token) : stored;
    }

    private static byte[] ReadSakanaZstandard(ReadOnlySpan<byte> packed, CancellationToken token)
    {
        Check(packed.Length > 4);
        int length = BinaryPrimitives.ReadInt32BigEndian(packed);
        Check(length is >= 0 and <= LegacyCompression.MaxOutput);
        var result = new byte[length];
        LegacyCompression.Zstandard(packed[4..], result, token);
        return result;
    }

    private static void ApplySakanaMask(Span<byte> source, uint low, uint high, CancellationToken token)
    {
        uint first = high ^ 0x075bcd15;
        first ^= first << 11;
        first ^= (first >> 8) ^ 0x0549139a;
        uint second = SakanaMix(first, low ^ 0x159a55e5);
        uint third = second ^ (second >> 19) ^ 0x8e415c26;
        uint fourth = third ^ (third >> 19) ^ 0x4d9d5bb8;
        for (int i = 0; i <= source.Length - 4; i += 4)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            uint a = SakanaMix(fourth, first), b = SakanaMix(a, second);
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(source[i..]);
            BinaryPrimitives.WriteUInt32LittleEndian(source[i..], word ^ ((a >> 4) ^ (b << 12)));
            (first, second, third, fourth) = (third, fourth, a, b);
        }
    }

    private static uint SakanaMix(uint previous, uint word)
    {
        uint transition = word ^ (word << 11);
        return previous ^ transition ^ ((transition ^ (previous >> 11)) >> 8);
    }

    private ref struct SakanaIndex(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> remaining = bytes;
        internal uint Dword() => BinaryPrimitives.ReadUInt32BigEndian(Read(4));
        internal int Word() => BinaryPrimitives.ReadUInt16BigEndian(Read(2));
        internal ReadOnlySpan<byte> Read(int size)
        {
            Check(size >= 0 && size <= remaining.Length);
            var value = remaining[..size];
            remaining = remaining[size..];
            return value;
        }
    }
}

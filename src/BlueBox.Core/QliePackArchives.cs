using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private enum QlieCipher { First, Length, Version3, Unicode }
    private sealed record QlieGameProfile(string Title, string[] Names, byte[]? Key);
    private sealed record QlieMember(string Name, byte[] RawName, long Offset, uint Size, bool Packed, int Method);
    private sealed record QlieKeySources(string? FileKey, string? Program, byte[]? GameKey);
    private sealed record QliePackPayload(QlieCipher Cipher, uint ArchiveKey, byte[]? GameKey, List<QlieMember> Members, byte[]?[] FileKeys);

    private static readonly Lazy<QlieGameProfile[]> QlieGameProfiles = new(() =>
    {
        using var stream = typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.QlieGameProfiles")!;
        return JsonSerializer.Deserialize<QlieGameProfile[]>(stream)!;
    });

    private static bool QlieFooter(ReadOnlySpan<byte> footer) =>
        footer.Length == 28 && At(footer, "FilePackVer"u8) && footer[12] == '.' &&
        (footer[11] is (byte)'1' or (byte)'2' && footer[13] is >= (byte)'0' and <= (byte)'9' ||
         footer[11] == '3' && footer[13] is (byte)'0' or (byte)'1');

    private static bool HasQlieFooter(ScanFile file)
    {
        if (file.Length <= 28) return false;
        try
        {
            using var input = File.OpenRead(file.Path);
            input.Position = file.Length - 28;
            Span<byte> footer = stackalloc byte[28];
            return input.ReadAtLeast(footer, footer.Length, false) == footer.Length && QlieFooter(footer);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return false; }
    }

    private static void ReadQliePack(DirectoryReader reader)
    {
        long footerAt = reader.Length - 28;
        var footer = reader.Read(footerAt, 28);
        Check(QlieFooter(footer));
        int major = footer[11] - '0', minor = footer[13] - '0';
        int count = Count(U32(footer.AsSpan(16)));
        long start = BinaryPrimitives.ReadInt64LittleEndian(footer.AsSpan(20));
        Check(start >= 0 && start <= footerAt && count <= (footerAt - start) / 27);
        var cipher = major switch { 1 => QlieCipher.First, 2 => QlieCipher.Length, _ => minor == 1 ? QlieCipher.Unicode : QlieCipher.Version3 };
        uint archiveKey = major >= 3 ? QlieArchiveKey(reader.Read(reader.Length - 0x41c, 0x100), minor == 1) : 0;

        List<QlieMember>? files = null;
        if (major == 1)
        {
            foreach (var layout in new[] { (QlieCipher.First, false), (QlieCipher.Length, false), (QlieCipher.Length, true) })
            {
                try { files = ReadQliePackIndex(reader, start, footerAt, count, layout.Item1, layout.Item2, 0); }
                catch (Exception error) when (error is InvalidDataException or DecoderFallbackException or OverflowException) { }
                if (files != null)
                {
                    cipher = layout.Item1;
                    break;
                }
            }
        }
        else files = ReadQliePackIndex(reader, start, footerAt, count, cipher, true, archiveKey);
        if (files == null) throw new InvalidDataException("QLIE 目录缺少可读取的版本布局。");

        QlieKeySources? sources = major == 3 ? LocateQlieKeys(reader.PathName, reader.Root, minor == 0) : null;
        byte[]? fileKey = null;
        if (sources?.FileKey is { } path)
        {
            using var key = File.OpenRead(path);
            Check(key.Length <= 32 * 1024 * 1024);
            fileKey = new byte[(int)key.Length];
            key.ReadExactly(fileKey);
        }
        var fileKeys = new byte[]?[files.Count];
        var payload = new QliePackPayload(cipher, archiveKey, sources?.GameKey, files, fileKeys);
        reader.QliePayload = payload;
        bool replace = fileKey != null;
        for (int i = 0; i < files.Count; i++)
        {
            var entry = files[i];
            fileKeys[i] = fileKey;
            reader.Add(entry.Name, entry.Offset, entry.Size,
                entry.Packed || entry.Method != 0 ? Storage.QliePackMember : Storage.Plain);
            if (replace && entry.Name.Contains("pack_keyfile", StringComparison.Ordinal))
            {
                fileKey = RestoreQliePack(reader, i, reader.Cancellation);
                replace = false;
            }
        }
    }

    private static List<QlieMember> ReadQliePackIndex(DirectoryReader reader, long start, long end, int count, QlieCipher cipher,
        bool hasHash, uint archiveKey)
    {
        long at = start;
        var entries = new List<QlieMember>(count);
        int size = hasHash ? 28 : 24;
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(at <= end - size - 3);
            int countChars = reader.Word(at);
            Check(countChars is > 0 and <= 256);
            int bytes = cipher == QlieCipher.Unicode ? countChars * 2 : countChars;
            Check(bytes <= end - at - size - 2);
            var name = reader.Read(at + 2, bytes);
            UndoQlieName(name, cipher, archiveKey);
            string title = (cipher == QlieCipher.Unicode ? Unicode : Japanese).GetString(name);
            CatalogArchives.SafeName(title);
            var fields = reader.Read(at + 2 + bytes, size);
            long position = BinaryPrimitives.ReadInt64LittleEndian(fields);
            uint length = U32(fields.AsSpan(8));
            Check(position >= 0 && position <= end && length <= end - position);
            bool packed = U32(fields.AsSpan(16)) != 0;
            int method = BinaryPrimitives.ReadInt32LittleEndian(fields.AsSpan(20));
            entries.Add(new(title, name, position, length, packed, method));
            at += 2 + bytes + size;
        }
        foreach (var entry in entries)
            Check(entry.Size == 0 || entry.Offset + entry.Size <= start || entry.Offset >= at);
        return entries;
    }

    private static void UndoQlieName(byte[] data, QlieCipher cipher, uint archiveKey)
    {
        if (cipher == QlieCipher.Unicode)
        {
            int count = data.Length / 2;
            int hash = (((count * count) ^ count ^ 0x3e13) ^ (int)(archiveKey >> 16) ^ (int)archiveKey) & 0xffff;
            int state = hash;
            for (int i = 0; i < count; i++)
            {
                state = (hash + i + 8 * state) & 0xffff;
                int p = i * 2;
                data[p] ^= (byte)state;
                data[p + 1] ^= (byte)(state >> 8);
            }
            return;
        }
        int key = (int)(cipher == QlieCipher.Version3 ? archiveKey : 0xc4) ^ 0x3e;
        if (cipher != QlieCipher.First) key += data.Length;
        for (int i = 0; i < data.Length; i++)
            data[i] ^= (byte)(((i + 1) ^ key) + i + 1);
    }

    private static uint QlieArchiveKey(ReadOnlySpan<byte> data, bool unicode)
    {
        ulong constant = unicode ? 0xa35793a7a35793a7UL : 0x0307030703070307UL;
        ulong hash = 0, key = 0;
        for (int i = 0; i < data.Length; i += 8)
        {
            hash = PackedLanes(hash, constant, 16, true);
            key = PackedLanes(key, BinaryPrimitives.ReadUInt64LittleEndian(data[i..]) ^ hash, 16, true);
            if (unicode)
                key = BitOperations.RotateLeft((uint)key, 3) | ((ulong)BitOperations.RotateLeft((uint)(key >> 32), 3) << 32);
        }
        uint combined = unicode ? unchecked((uint)((short)key * (short)(key >> 32) +
            (short)(key >> 16) * (short)(key >> 48))) : (uint)(key ^ (key >> 32));
        return combined & 0x0fffffffu;
    }

    private static QlieKeySources LocateQlieKeys(string path, string root, bool withGameKey)
    {
        string folder = Path.GetDirectoryName(path)!;
        string parent = Path.GetDirectoryName(folder) ?? folder;
        string[] folders = [folder, parent, Path.Combine(parent, "DLL"), Path.Combine(folder, "DLL")];
        var keyFile = folders.Select(item => Path.Combine(item, "key.fkey"))
            .FirstOrDefault(item => SafeFiles.Within(item, root) && File.Exists(item));
        if (keyFile == null) return new(null, null, null);
        ProjectOrganizer.CheckPath(root, keyFile);
        if (!withGameKey) return new(keyFile, null, null);
        var programs = Directory.EnumerateFiles(folder, "*.exe");
        bool parentWithin = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).Equals(parent, StringComparison.OrdinalIgnoreCase) ||
                            SafeFiles.Within(parent, root);
        if (!parent.Equals(folder, StringComparison.OrdinalIgnoreCase) && parentWithin)
            programs = programs.Concat(Directory.EnumerateFiles(parent, "*.exe"));
        var matches = programs.Select(program => (Program: program, Profile: QlieGameProfiles.Value.FirstOrDefault(profile =>
                profile.Names.Contains(Path.GetFileName(program), StringComparer.OrdinalIgnoreCase))))
            .Where(item => item.Profile != null).DistinctBy(item => item.Profile).Take(2).ToArray();
        if (matches.Length == 0) return new(keyFile, null, null);
        if (matches.Length != 1) throw new InvalidDataException("QLIE 同目录中的多个方案匹配，无法确定加密参数。");
        ProjectOrganizer.CheckPath(root, matches[0].Program);
        return new(keyFile, matches[0].Program, matches[0].Profile!.Key);
    }

    private static IEnumerable<string> QliePackCompanions(string path, string? root)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length <= 28) return [];
        stream.Position = stream.Length - 28;
        Span<byte> footer = stackalloc byte[28];
        stream.ReadExactly(footer);
        if (!QlieFooter(footer) || footer[11] != '3') return [];
        var keys = LocateQlieKeys(path, root ?? Path.GetDirectoryName(path)!, footer[13] == '0');
        return keys.FileKey == null ? [] : keys.Program == null ? [keys.FileKey] : [keys.FileKey, keys.Program];
    }

    private static byte[] RestoreQliePack(DirectoryReader reader, int index, CancellationToken token)
    {
        var context = reader.QliePayload!;
        var entry = context.Members[index];
        byte[] data = reader.Read(entry.Offset, checked((int)entry.Size), LegacyCompression.MaxOutput);
        if (entry.Method != 0 && data.Length >= 8)
        {
            var key = context.FileKeys[index];
            if (context.Cipher == QlieCipher.Unicode)
                UndoQlieUnicodePayload(data, entry, context.ArchiveKey, key, token);
            else if (context.Cipher == QlieCipher.Version3 && key != null && context.GameKey?.Length != 0)
                UndoQlieTwistedPayload(data, entry.RawName, context.ArchiveKey, key, context.GameKey, token);
            else
                UndoQlieClassicPayload(data, context.ArchiveKey, context.Cipher != QlieCipher.First, token);
        }
        return entry.Packed && data.Length >= 4 && U32(data) == 0xff435031u ? RestoreQliePairs(data, token) : data;
    }

    private static void UndoQlieClassicPayload(Span<byte> data, uint key, bool includeLength, CancellationToken token)
    {
        ulong hash = 0xa73c5f9da73c5f9dUL;
        ulong last = (key + (includeLength ? (uint)data.Length : 0)) ^ 0xfec9753eu;
        last |= last << 32;
        for (int i = 0; i <= data.Length - 8; i += 8)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            hash = PackedLanes(hash, 0xce24f523ce24f523UL, 32, true) ^ last;
            last = hash ^ BinaryPrimitives.ReadUInt64LittleEndian(data[i..]);
            BinaryPrimitives.WriteUInt64LittleEndian(data[i..], last);
        }
    }

    private static uint QliePayloadSeed(string name, byte[]? rawName, uint archiveKey, int length, bool alternate)
    {
        uint hash = alternate ? 0x86f7e2u : 0x85f532u;
        uint seed = alternate ? 0x4437f1u : 0x33f641u;
        for (int i = 0; i < (rawName?.Length ?? name.Length); i++)
        {
            uint word = rawName == null ? (uint)name[i] << (i & 7) : (uint)((i & 255) * rawName[i]);
            hash = unchecked(hash + word);
            seed ^= hash;
        }
        uint bytes = (uint)length;
        uint multiplier = alternate ? 13u : 7u;
        uint constant = alternate ? 0x56e213u : 0x8f32dcu;
        seed = unchecked(seed + (archiveKey ^ (multiplier * (bytes & 0xffffffu) + bytes + hash + (hash ^ bytes ^ constant))));
        return (alternate ? 13u : 9u) * (seed & 0xffffffu);
    }

    private static void UndoQlieTwistedPayload(Span<byte> data, byte[] name, uint archiveKey, byte[] fileKey,
        byte[]? gameKey, CancellationToken token)
    {
        uint seed = QliePayloadSeed("", name, archiveKey, data.Length, false);
        if (gameKey != null) seed ^= 0x453a;
        var random = new QlieTwister(seed);
        random.Fold(fileKey);
        if (gameKey != null) random.Fold(gameKey);
        var mask = new ulong[16];
        for (int i = 0; i < mask.Length; i++) mask[i] = random.Next64();
        for (int i = 0; i < 9; i++) random.Next();
        ulong start = random.Next64();
        UndoQlieFeedback(data, start, mask, null, (int)(random.Next() & 15), token);
    }

    private static void UndoQlieUnicodePayload(Span<byte> data, QlieMember entry, uint archiveKey, byte[]? fileKey, CancellationToken token)
    {
        bool alternate = entry.Method != 1;
        uint seed = QliePayloadSeed(entry.Name, null, archiveKey, data.Length, alternate);
        uint factor = alternate ? 0x8a77f473u : 0x8df21431u;
        var mask = new ulong[16];
        for (int i = 0; i < mask.Length; i++)
        {
            uint low = QlieWord(seed, factor);
            seed = QlieWord(low, factor);
            mask[i] = low | ((ulong)seed << 32);
        }
        ulong[]? overlay = alternate ? QlieKeyTable(fileKey) : null;
        int start = alternate ? 8 * ((int)mask[4] & 13) : (int)((mask[6] >> 32) & 15);
        UndoQlieFeedback(data, mask[3], mask, overlay, start, token);
    }

    private static uint QlieWord(uint seed, uint factor)
    {
        ulong product = (ulong)factor * (seed ^ factor);
        return unchecked((uint)(product + (product >> 32)));
    }

    private static ulong[] QlieKeyTable(byte[]? fileKey)
    {
        Span<byte> bytes = stackalloc byte[1024];
        for (int i = 0; i < 256; i++)
        {
            int value = (i + 7) * (i % 3 == 0 ? i + 3 : -(i + 3));
            BinaryPrimitives.WriteInt32LittleEndian(bytes[(i * 4)..], value);
        }
        if (fileKey is { Length: >= 128 })
        {
            int p = fileKey[49] % 73 + 128;
            int step = fileKey[79] % 7 + 7;
            for (int i = 0; i < bytes.Length; i++)
            {
                p = (p + step) % fileKey.Length;
                bytes[i] ^= fileKey[p];
            }
        }
        var output = new ulong[128];
        for (int i = 0; i < output.Length; i++) output[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(i * 8)..]);
        return output;
    }

    private static void UndoQlieFeedback(Span<byte> data, ulong state, ulong[] mask, ulong[]? overlay, int cursor, CancellationToken token)
    {
        int wrap = overlay == null ? 15 : 127;
        for (int i = 0; i <= data.Length - 8; i += 8)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            ulong key = mask[cursor & 15];
            if (overlay != null) key ^= overlay[cursor];
            state = PackedLanes(state ^ key, key, 32, true);
            ulong plain = BinaryPrimitives.ReadUInt64LittleEndian(data[i..]) ^ state;
            BinaryPrimitives.WriteUInt64LittleEndian(data[i..], plain);
            state = PackedLanes(state, plain, 8, true) ^ plain;
            ulong shifted = ((uint)state << 1) | ((ulong)((uint)(state >> 32) << 1) << 32);
            state = PackedLanes(shifted, plain, 16, true);
            cursor = (cursor + 1) & wrap;
        }
    }

    private sealed class QlieTwister
    {
        private readonly uint[] state = new uint[64];
        private int position = 64;

        internal QlieTwister(uint seed)
        {
            state[0] = seed;
            for (int i = 1; i < state.Length; i++)
            {
                uint previous = state[i - 1];
                state[i] = unchecked(0x6611bc19u * (previous ^ (previous >> 30)) + (uint)i);
            }
        }

        internal void Fold(ReadOnlySpan<byte> data)
        {
            for (int i = 0; i < Math.Min(data.Length / 4, state.Length); i++)
                state[i] ^= U32(data[(i * 4)..]);
        }

        internal uint Next()
        {
            if (position == state.Length)
            {
                for (int i = 0; i < state.Length; i++)
                {
                    int next = (i + 1) & 63;
                    uint combined = (state[i] & 0x80000000u) | ((state[next] & 0x7fffffffu) >> 1);
                    uint parity = state[i == 63 ? 62 : next] & 1;
                    state[i] = state[(i + 39) & 63] ^ combined ^ (parity == 0 ? 0u : 0x9908b0dfu);
                }
                position = 0;
            }
            uint value = state[position++];
            value ^= value >> 11;
            value ^= (value << 7) & 0x9c4f88e3u;
            value ^= (value << 15) & 0xe7f70000u;
            return value ^ (value >> 18);
        }

        internal ulong Next64() => Next() | ((ulong)Next() << 32);
    }
}

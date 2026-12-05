using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record NoaProfile(string Title, string[] Names, Dictionary<string, string> Passwords);
    private sealed record NoaMember(string Name, long Offset, int Size, uint Cipher, uint Multiplier);

    private const uint NoaSimple32 = 0x20000000;
    private const uint NoaBshf = 0x40000000;
    private const uint NoaNemesis = 0x80000010;
    private const uint NoaEncryptedNemesis = 0xc0000010;

    private static readonly Lazy<NoaProfile[]> NoaProfiles = new(() =>
    {
        using var input = typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.NoaProfiles")!;
        return JsonSerializer.Deserialize<NoaProfile[]>(input)!;
    });

    private static bool HasNoaHeader(ReadOnlySpan<byte> header) =>
        header.Length >= 64 && (At(header, "Entis\x1a"u8) || At(header, "VIST\x1a"u8)) &&
        U32(header[8..]) == 0x02000400;

    private static void ReadNoa(DirectoryReader reader)
    {
        Check(HasNoaHeader(reader.Read(0, 64)));
        var members = new List<NoaMember>();
        ReadNoaDirectory(reader, 64, "", 0, [], members);
        byte[]? password = null;
        if (members.Any(member => member.Cipher is NoaSimple32 or NoaBshf))
        {
            string? found = NoaProfileForFile(reader.PathName, reader.Root).Password;
            found ??= VerifyNoaKnownPassword(reader, members);
            if (found != null) password = Encoding.UTF8.GetBytes(found);
        }
        foreach (var member in members)
        {
            if (member.Cipher == 0 || member.Size == 0)
                reader.Add(member.Name, member.Offset, member.Size);
            else
                reader.Add(member.Name, member.Offset, member.Size, Storage.NoaPayload,
                    channels: unchecked((int)member.Multiplier), bits: unchecked((int)member.Cipher), mask: password);
        }
    }

    private static void ReadNoaDirectory(DirectoryReader reader, long position, string parent, int depth, HashSet<long> visited,
        List<NoaMember> members)
    {
        Check(depth < 128 && visited.Add(position));
        var section = reader.Read(position, 16);
        Check(At(section, "DirEntry"u8));
        long bytes = BinaryPrimitives.ReadInt64LittleEndian(section.AsSpan(8));
        Check(bytes is >= 4 and <= 32 * 1024 * 1024);
        var data = reader.Read(position + 16, (int)bytes);
        uint count = U32(data);
        Check(count <= 200000 && count <= (data.Length - 4) / 40);
        int at = 4;
        for (int item = 0; item < count; item++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(at <= data.Length - 40);
            var row = data.AsSpan(at);
            uint attr = U32(row[8..]);
            uint cipher = U32(row[12..]);
            long relative = BinaryPrimitives.ReadInt64LittleEndian(row[16..]);
            long address = checked(position + relative);
            int extraCount = checked((int)U32(row[32..]));
            Check(extraCount <= row.Length - 40);
            int nameCount = checked((int)U32(row[(36 + extraCount)..]));
            Check(nameCount > 0 && nameCount <= row.Length - 40 - extraCount);
            string leaf = CString(row.Slice(40 + extraCount, nameCount));
            string name = parent.Length == 0 ? leaf : parent + "/" + leaf;
            at += 40 + extraCount + nameCount;
            if (attr is 0x20 or 0x40) break;
            Check(address >= 64 && address <= reader.Length - 16);
            if (attr == 0x10)
            {
                ReadNoaDirectory(reader, address + 16, name, depth + 1, visited, members);
                continue;
            }
            long stored = BinaryPrimitives.ReadInt64LittleEndian(reader.Read(address + 8, 8));
            Check(stored >= 0 && stored <= int.MaxValue && stored <= reader.Length - address - 16 && members.Count < 200000);
            if (cipher == NoaSimple32 && (attr & 0x70) == 0) Check(extraCount >= 8);
            uint multiplier = cipher == NoaSimple32 && extraCount >= 8 ? U32(row[40..]) : 0;
            members.Add(new(name, address + 16, stored <= 4 ? 0 : (int)stored, cipher, multiplier));
        }
    }

    private static string? LookupNoaPassword(NoaProfile profile, string name) =>
        profile.Passwords.GetValueOrDefault(name);

    private static (string? Password, string? Program) NoaProfileForFile(string source, string? root)
    {
        var filename = Path.GetFileName(source).ToLowerInvariant();
        var profiles = NoaProfiles.Value.Where(profile => profile.Passwords.ContainsKey(filename)).ToArray();
        var direct = profiles.FirstOrDefault(profile => profile.Names.Contains(filename, StringComparer.OrdinalIgnoreCase));
        if (direct != null) return (LookupNoaPassword(direct, filename), null);
        string directory = Path.GetDirectoryName(source)!;
        var markers = Directory.EnumerateFiles(directory, "*.exe");
        if (root != null && Path.GetDirectoryName(directory) is { } parent && SafeFiles.Within(parent, root))
            markers = markers.Concat(Directory.EnumerateFiles(parent, "*.exe"));
        var matches = markers.Select(marker => (Profile: profiles.FirstOrDefault(profile =>
                profile.Names.Contains(Path.GetFileName(marker), StringComparer.OrdinalIgnoreCase)), Marker: marker))
            .Where(match => match.Profile != null).DistinctBy(match => match.Profile!.Passwords[filename]).Take(2).ToArray();
        return matches.Length == 1 ? (matches[0].Profile!.Passwords[filename], matches[0].Marker) : default;
    }

    private static IEnumerable<string> NoaCompanions(string path, string? root)
    {
        var program = NoaProfileForFile(path, root).Program;
        return program == null ? [] : [program];
    }

    private static string? VerifyNoaKnownPassword(DirectoryReader reader, List<NoaMember> members)
    {
        string filename = Path.GetFileName(reader.PathName).ToLowerInvariant();
        var candidates = NoaProfiles.Value.Select(profile => LookupNoaPassword(profile, filename))
            .Where(password => !string.IsNullOrEmpty(password)).Distinct(StringComparer.Ordinal);
        string? verified = null;
        foreach (var candidate in candidates)
        {
            var password = Encoding.UTF8.GetBytes(candidate!);
            if (!members.Any(member => TestNoaPassword(reader, member, password))) continue;
            if (verified != null) return null;
            verified = candidate;
        }
        return verified;
    }

    private static bool TestNoaPassword(DirectoryReader reader, NoaMember member, byte[] password)
    {
        reader.Cancellation.ThrowIfCancellationRequested();
        string extension = Path.GetExtension(member.Name).ToLowerInvariant();
        if (extension is not (".png" or ".ogg" or ".wav" or ".eri" or ".emi") || member.Size < 16) return false;
        byte[] prefix;
        if (member.Cipher == NoaSimple32 && password.Length >= 4)
        {
            prefix = reader.Read(member.Offset, 16);
            DecodeNoaSimple32(prefix, password, member.Multiplier, reader.Cancellation);
        }
        else if (member.Cipher == NoaBshf && member.Size >= 32)
        {
            prefix = new byte[32];
            DecodeNoaBshfBlock(reader.Read(member.Offset, 32), prefix, NoaBshfPhrase(password), 0);
        }
        else return false;
        return extension switch
        {
            ".png" => At(prefix, [0x89, 0x50, 0x4e, 0x47, 0xd, 0xa, 0x1a, 0xa, 0, 0, 0, 13]) &&
                At(prefix.AsSpan(12), "IHDR"u8),
            ".ogg" => At(prefix, "OggS"u8) && prefix[4] == 0 && prefix[5] <= 7,
            ".wav" => At(prefix, "RIFF"u8) && At(prefix.AsSpan(8), "WAVE"u8),
            _ => (At(prefix, "Entis\x1a"u8) || At(prefix, "VIST\x1a"u8)) &&
                U32(prefix.AsSpan(8)) is 0x03000100 or 0x02000100
        };
    }

    private static byte[] RestoreNoa(DirectoryReader reader, Entry entry, CancellationToken token)
    {
        uint cipher = unchecked((uint)entry.Bits);
        if (cipher is NoaNemesis or NoaEncryptedNemesis || cipher == 0xa0000010)
            throw new InvalidDataException("NOA 的 ERISA Nemesis 压缩段需要相应的解码器。");
        if (cipher is not (NoaSimple32 or NoaBshf))
            throw new InvalidDataException($"NOA 加密方式 0x{cipher:X8} 缺少解码器。");
        if (entry.Buffer == null)
            throw new InvalidDataException("NOA 缺少可唯一验证的档案口令。");
        var payload = reader.Read(entry.Offset, checked((int)entry.Length), LegacyCompression.MaxOutput);
        if (cipher == NoaSimple32)
        {
            DecodeNoaSimple32(payload, entry.Buffer, unchecked((uint)entry.Channels), token);
            return payload;
        }
        Check((payload.Length & 31) == 0);
        var phrase = NoaBshfPhrase(entry.Buffer);
        var output = new byte[payload.Length - 4];
        Span<byte> block = stackalloc byte[32];
        for (int i = 0; i < payload.Length; i += 32)
        {
            token.ThrowIfCancellationRequested();
            DecodeNoaBshfBlock(payload.AsSpan(i, 32), block, phrase, i / 32);
            block[..Math.Min(32, output.Length - i)].CopyTo(output.AsSpan(i));
        }
        return output;
    }

    private static void DecodeNoaSimple32(byte[] payload, byte[] password, uint multiplier, CancellationToken token)
    {
        Check((payload.Length & 3) == 0 && password.Length >= 4);
        uint factor = multiplier ^ CatalogArchives.Crc32(password);
        var mask = new byte[password.Length & ~3];
        for (int i = 0; i < mask.Length; i++)
        {
            int value = (byte)~password[i];
            mask[i] = (byte)(value ^ (value * 7));
        }
        for (int i = 0; i < payload.Length; i += 4)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            var word = payload.AsSpan(i, 4);
            uint decoded = unchecked(U32(word) * factor) ^ U32(mask.AsSpan(i % mask.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(word, decoded);
        }
    }

    private static byte[] NoaBshfPhrase(byte[] password)
    {
        var ascii = Encoding.ASCII.GetBytes(Encoding.UTF8.GetString(password));
        if (ascii.Length >= 32) return ascii;
        var phrase = new byte[32];
        ascii.CopyTo(phrase, 0);
        phrase[ascii.Length] = 0x1b;
        int length = ascii.Length + 1;
        for (int i = length; i < phrase.Length; i++)
            phrase[i] = (byte)(phrase[i % length] + phrase[i - 1]);
        return phrase;
    }

    private static void DecodeNoaBshfBlock(ReadOnlySpan<byte> source, Span<byte> output, byte[] phrase, int blockIndex)
    {
        Span<byte> occupied = stackalloc byte[32];
        occupied.Clear();
        output.Clear();
        int at = 0;
        int password = blockIndex % phrase.Length;
        for (int bit = 0; bit < 256; bit++)
        {
            at = (at + phrase[password]) & 255;
            password = (password + 1) % phrase.Length;
            int target = at >> 3;
            int mask = 0x80 >> (at & 7);
            while (occupied[target] == 0xff)
            {
                at = (at + 8) & 255;
                target = at >> 3;
            }
            while ((occupied[target] & mask) != 0)
            {
                at++;
                mask >>= 1;
                if (mask != 0) continue;
                at = (at + 8) & 255;
                target = at >> 3;
                mask = 0x80;
            }
            occupied[target] |= (byte)mask;
            if ((source[bit >> 3] & (0x80 >> (bit & 7))) != 0)
                output[target] |= (byte)mask;
        }
    }
}

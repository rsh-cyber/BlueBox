using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace BlueBox.Core;

internal sealed record Xp3HxName(string RelativePath, string NameSource, string Reason = "",
    bool Collision = false, string OriginalResolvedPath = "");

/// <summary>Task-local lookup. A file-hash probe alone is never sufficient to assign a name.</summary>
internal sealed partial class Xp3HxNameResolver
{
    internal static IReadOnlyList<string> BuiltIns { get; } = Array.AsReadOnly(new[]
    {
        "startup.tjs", "cglist.csv", "imagediffmap.csv", "main/cglist.csv", "main/imagediffmap.csv",
        "saveload.tjs", "config.tjs", "scnlist.csv",
        "charalist.csv", "voicelist.csv", "bgmlist.csv", "bglist.csv", "system.tjs", "main.tjs", "first.ks"
    });
    private readonly Dictionary<string, string?>? names;
    private readonly Dictionary<string, string?> pairs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> probes = new(StringComparer.OrdinalIgnoreCase);

    internal Xp3HxNameResolver(string? namesRoot = null, IEnumerable<string>? candidateNames = null,
        CancellationToken token = default, byte[]? key = null, string? extra = null,
        IEnumerable<string>? catalogNames = null)
    {
        token.ThrowIfCancellationRequested();
        if (key is { Length: not (0 or 16 or 32) } || extra?.Length > 256)
            throw new InvalidDataException("invalid-hx-name-parameters");
        if (namesRoot != null) names = Xp3HxIndex.ReadTaskNames(namesRoot, token);

        string[] salts = extra == null ? ["", "xp3hnp"] : [extra];
        int count = 0;
        foreach (string raw in BuiltIns.Concat(candidateNames ?? []))
        {
            token.ThrowIfCancellationRequested();
            if (++count > BuiltIns.Count + 4096 || !IsSafePath(raw))
                throw new InvalidDataException("invalid-hx-candidate");
            string path = raw.Replace('\\', '/').ToLowerInvariant();
            int slash = path.LastIndexOf('/');
            foreach (string salt in salts)
            {
                // Both a root-relative logical file and a separate mounted domain can carry subdirectories.
                Add("", path, salt, path);
                if (slash >= 0)
                {
                    Add(path[..slash], path[(slash + 1)..], salt, path);
                    Add(path[..(slash + 1)], path[(slash + 1)..], salt, path);
                }
            }
        }

        // A catalog supplies root filenames only. Never expose its potentially large list in
        // per-package probe dictionaries on the signed wire. The verified member retains its name.
        foreach (string file in catalogNames ?? [])
        {
            token.ThrowIfCancellationRequested();
            if (++count > BuiltIns.Count + 4096 || !IsSafePath(file) || file.AsSpan().ContainsAny('/', '\\'))
                throw new InvalidDataException("invalid-hx-candidate");
            foreach (string salt in salts) Add("", file, salt, file, probe: false);
        }

        void Add(string domain, string file, string salt, string path, bool probe = true)
        {
            string fileHash = FileHash(file, salt, key);
            string pair = DomainHash(domain, salt, key) + fileHash;
            if (!pairs.TryAdd(pair, path) && pairs[pair] != path) pairs[pair] = null;
            if (!probe) return;
            if (!probes.TryGetValue(fileHash, out var candidates)) probes.Add(fileHash, candidates = []);
            if (!candidates.Contains(file)) candidates.Add(file);
        }
    }

    internal IReadOnlyList<string> ProbeFiles(string fileHash) =>
        probes.TryGetValue(fileHash, out var matches) ? matches : [];

    internal Xp3HxName Resolve(CoHxMemberIdentity id, bool isProtected, string magic)
    {
        Xp3HxName Checked(string path, string source) => IsSafePath(path)
            ? new(path.Replace('\\', '/'), source) : Anonymous(id, magic, "unsafe-name");
        if (!isProtected) return Checked(id.StoredName, "outer-plain");
        if (id.DomainHash.Length != 16 || id.FileHash.Length != 64)
            return Anonymous(id, magic, "missing-hash");

        if (names != null)
        {
            bool hasDirectory = names.TryGetValue(id.DomainHash, out string? directory);
            bool hasFile = names.TryGetValue(id.FileHash, out string? file);
            if ((hasDirectory && directory == null) || (hasFile && file == null))
                return Anonymous(id, magic, "unsafe-or-conflicting-hx-name");
            if (hasDirectory && hasFile)
                return Checked(directory == "" ? file! : directory + "/" + file, "hx-names");
        }
        if (!pairs.TryGetValue(id.DomainHash + id.FileHash, out string? candidate))
            return Anonymous(id, magic, "no-name-match");
        return candidate == null ? Anonymous(id, magic, "ambiguous-candidate") : Checked(candidate, "candidate-hash");
    }

    private static Xp3HxName Anonymous(CoHxMemberIdentity id, string magic, string reason)
    {
        string archive = Path.GetFileNameWithoutExtension(id.Archive.Replace('\\', '/'));
        if (!IsSafePath(archive)) archive = "archive";
        string extension = magic switch
        {
            "PNG" => "png", "WebP" => "webp", "TLG" => "tlg", "PSB" => "psb", "PIMG" => "pimg",
            "OGG" => "ogg", "WAV" => "wav", "WMV" => "wmv", "MPG" => "mpg", "MP4" => "mp4",
            "TJS" => "tjs", "MDF" => "mdf", "JPEG" => "jpg", "PBD" => "pbd", "SLI" => "sli",
            "UTF-8" or "UTF-16LE" or "UTF-16BE" or "KirikiriText" => "txt",
            _ => "bin"
        };
        return new($"{archive}/{id.OuterIndex:D6}_{Hash8(id)}.{extension}", "anonymous", reason);
    }

    private static string Hash8(CoHxMemberIdentity id)
    {
        string hash = id.FileHash.Length == 64 ? id.FileHash : id.ExpectedAdler32;
        if (hash.Length < 8 || !hash[..8].All(char.IsAsciiHexDigit)) throw new InvalidDataException("invalid-name-hash");
        return hash[..8].ToUpperInvariant();
    }

    // The caller owns the case-insensitive reservation table across all packages and previous attempts.
    internal Xp3HxName Disambiguate(CoHxMemberIdentity id, Xp3HxName name, Func<string, bool> occupied)
    {
        string path = name.RelativePath;
        if (!IsSafePath(path)) throw new InvalidDataException("invalid-resolved-path");
        if (!occupied(path)) return name;
        int split = path.LastIndexOf('/') + 1;
        string stem = Path.GetFileNameWithoutExtension(path);
        string extension = Path.GetExtension(path);
        if (extension.Length > 200) extension = SafeFiles.TruncateFileName(extension, 200).TrimEnd(' ', '.');
        string suffix = $"__idx{id.OuterIndex}_{Hash8(id)}";
        for (int attempt = 0; attempt < 1024; attempt++)
        {
            string tail = suffix + (attempt == 0 ? "" : "_" + attempt) + extension;
            int room = Math.Min(255, 4096 - split) - tail.Length;
            string target = room < 1 ? "member" + tail : path[..split] + SafeFiles.TruncateFileName(stem, room) + tail;
            if (IsSafePath(target) && !occupied(target))
                return name with { Collision = true, OriginalResolvedPath = name.Collision ? name.OriginalResolvedPath : path,
                    RelativePath = target };
        }
        throw new IOException("hx-name-collision-limit");
    }

    internal static bool IsSafePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || path.Any(char.IsControl)) return false;
        string normalized = path.Replace('\\', '/');
        if (normalized.AsSpan().ContainsAny("<>:\"|?*")) return false;
        foreach (string part in normalized.Split('/'))
        {
            if (part.Length is 0 or > 255 || part.EndsWith(' ') || part.EndsWith('.')) return false;
            // Reject malformed UTF-16 rather than serializing a different identity into the JSONL checkpoint.
            for (int i = 0; i < part.Length; i++)
            {
                if (!char.IsSurrogate(part[i])) continue;
                if (!char.IsSurrogatePair(part, i)) return false;
                i++;
            }
            int dot = part.IndexOf('.');
            string stem = (dot < 0 ? part : part[..dot]).TrimEnd(' ').ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                    stem.StartsWith("LPT", StringComparison.Ordinal)) && (char.IsDigit(stem[3]) || stem[3] is '¹' or '²' or '³')))
                return false;
        }
        return true;
    }

    internal static string Magic(ReadOnlySpan<byte> header, string path, CancellationToken token)
    {
        if (KirikiriSoundLoop.Candidate(header))
        {
            using var loop = File.OpenRead(path);
            if (KirikiriSoundLoop.Matches(loop, false, token)) return "SLI";
        }
        if (!KirikiriPbdReader.HasHeader(header)) return Magic(header);
        try
        {
            using var stream = File.OpenRead(path);
            _ = KirikiriPbdReader.Read(stream, token);
            return "PBD";
        }
        catch (InvalidDataException) { return "unknown"; }
    }

    internal static string Magic(ReadOnlySpan<byte> header)
    {
        if (KirikiriPbdReader.HasHeader(header))
        {
            try { _ = KirikiriPbdReader.Read(header); return "PBD"; }
            catch (InvalidDataException) { return "unknown"; }
        }
        header = header[..Math.Min(header.Length, 64)];
        string format = Xp3Hxv4Compat.Magic(header);
        if (format != "unknown") return format;
        if (header.Length >= 12 && header.StartsWith("RIFF"u8) && header[8..].StartsWith("WAVE"u8)) return "WAV";
        if (header is [0x30, 0x26, 0xb2, 0x75, 0x8e, 0x66, 0xcf, 0x11,
            0xa6, 0xd9, 0x00, 0xaa, 0x00, 0x62, 0xce, 0x6c, ..]) return "WMV";
        if (header is [0, 0, 1, 0xba or 0xb3, ..]) return "MPG";
        if (header.Length >= 12 && header[4..].StartsWith("ftyp"u8)) return "MP4";
        if (header is [0xfe, 0xfe, _, 0xff, 0xfe, ..]) return "KirikiriText";
        if (header is [0xff, 0xfe, ..]) return "UTF-16LE";
        if (header is [0xfe, 0xff, ..]) return "UTF-16BE";
        if (header is [0xef, 0xbb, 0xbf, ..]) return "UTF-8";
        if (header.Length < 3) return "unknown";
        if (header.Length >= 8 && header.Contains((byte)0))
        {
            // BOM-less UTF-16 is inferred only for a consistent run of narrow characters.
            bool le = true, be = true;
            for (int i = 0; i + 1 < header.Length; i += 2)
            {
                le &= header[i + 1] == 0 && Narrow(header[i]);
                be &= header[i] == 0 && Narrow(header[i + 1]);
            }
            return le ? "UTF-16LE" : be ? "UTF-16BE" : "unknown";
        }

        bool bounded = header.Length == 64;
        while (!header.IsEmpty)
        {
            var status = Rune.DecodeFromUtf8(header, out var rune, out int used);
            if (bounded && status == OperationStatus.NeedMoreData) break;
            if (status != OperationStatus.Done || (Rune.IsControl(rune) && rune.Value is not (9 or 10 or 13)))
                return "unknown";
            header = header[used..];
        }
        return "UTF-8";

        static bool Narrow(byte value) => value is 9 or 10 or 13 or >= 32 and <= 126;
    }

    internal static string DomainHash(string domain, string extra, ReadOnlySpan<byte> key = default) =>
        SipHash24(Encoding.Unicode.GetBytes(domain.ToLowerInvariant() + extra), key.IsEmpty ? default : key[..16]);

    internal static string FileHash(string file, string extra, ReadOnlySpan<byte> key = default)
    {
        Span<byte> digest = stackalloc byte[32];
        KirikiriBlake2s.Hash(Encoding.Unicode.GetBytes(file.ToLowerInvariant() + extra), key, digest);
        return Convert.ToHexString(digest);
    }

    internal static string SipHash24(ReadOnlySpan<byte> data, ReadOnlySpan<byte> key = default)
    {
        if (key.Length is not (0 or 16)) throw new ArgumentException("SipHash key length.");
        ulong k0 = key.IsEmpty ? 0 : BinaryPrimitives.ReadUInt64LittleEndian(key);
        ulong k1 = key.IsEmpty ? 0 : BinaryPrimitives.ReadUInt64LittleEndian(key[8..]);
        ulong a = 0x736f6d6570736575UL ^ k0, b = 0x646f72616e646f6dUL ^ k1;
        ulong c = 0x6c7967656e657261UL ^ k0, d = 0x7465646279746573UL ^ k1;
        ulong tail = (ulong)data.Length << 56;
        while (data.Length >= 8)
        {
            Compress(BinaryPrimitives.ReadUInt64LittleEndian(data));
            data = data[8..];
        }
        for (int i = 0; i < data.Length; i++) tail |= (ulong)data[i] << (8 * i);
        Compress(tail);
        c ^= 0xff;
        for (int i = 0; i < 4; i++) Round();
        Span<byte> result = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(result, a ^ b ^ c ^ d);
        return Convert.ToHexString(result);

        void Compress(ulong block)
        {
            d ^= block;
            Round();
            Round();
            a ^= block;
        }

        void Round()
        {
            unchecked
            {
                a += b; b = BitOperations.RotateLeft(b, 13) ^ a; a = BitOperations.RotateLeft(a, 32);
                c += d; d = BitOperations.RotateLeft(d, 16) ^ c;
                a += d; d = BitOperations.RotateLeft(d, 21) ^ a;
                c += b; b = BitOperations.RotateLeft(b, 17) ^ c; c = BitOperations.RotateLeft(c, 32);
            }
        }
    }
}

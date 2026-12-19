using System.Buffers.Binary;
using System.Security.Cryptography;

namespace BlueBox.Core;

public sealed record CoHxIndex(int Flag, int EncryptedBytes, bool Authenticated, int ExpandedBytes, int Records, int OuterEntries);
public sealed record CoHxMember(int Index, string StoredName, long PlainBytes, long StoredBytes, int ArchiveSlot, int FilterFlag,
    string DomainHash, string FileHash);
public sealed record CoHxPayload(int Segments, int Bytes, string ProfileSource);
public sealed record CoHxVerify(string ExpectedAdler32, string ActualAdler32, bool Matches, string Magic, string Sha256);
public sealed record CoHxEvidence(string EditionId, string BootstrapSha256, string Stage, string Code,
    CoHxIndex? Index = null, CoHxMember? MemberMap = null, CoHxPayload? Payload = null, CoHxVerify? Verify = null)
{
    public string? MemberDisposition => (Code, Verify?.Matches) switch
    {
        ("unknown-format", true) => "verified-opaque",
        ("adler-mismatch", false) => "rejected",
        _ => null
    };
    public string? Guidance => MemberDisposition switch
    {
        "verified-opaque" => "该成员校验通过，仅文件头未知。单件探针不写文件，使用 extract-hxv4 可安全保留原件。",
        "rejected" => "索引认证通过，但该成员 Adler-32 不匹配，已拒收该成员。请单独核对来源，不能据此判定整包损坏。",
        _ => null
    };
}

/// <summary>Authenticated single-member compatibility probe. Never added to the ordinary reader catalogue.</summary>
internal static class Xp3Hxv4Compat
{
    internal sealed record Mapping(int ArchiveSlot, int FilterFlag, string DomainHash, string FileHash, ulong Key);
    internal sealed record Result(CoHxEvidence Evidence, byte[]? VerifiedBytes = null);

    internal static Result Verify(string path, Xp3Hxv4CompatProfile profile, int? entryIndex = null,
        CancellationToken token = default) => Xp3Archive.VerifyHxMember(AgentPaths.Input(path, false), profile, entryIndex, token);

    // HChaCha20 takes the outer words of the permuted state without feed-forward.
    internal static byte[] Subkey(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce)
    {
        if (key.Length != 32 || nonce.Length != 16) throw new InvalidDataException("hx-parameters");
        Span<uint> state = stackalloc uint[16];
        state[0] = 0x61707865;
        state[1] = 0x3320646e;
        state[2] = 0x79622d32;
        state[3] = 0x6b206574;
        for (int i = 0; i < 8; i++) state[4 + i] = BinaryPrimitives.ReadUInt32LittleEndian(key[(4 * i)..]);
        for (int i = 0; i < 4; i++) state[12 + i] = BinaryPrimitives.ReadUInt32LittleEndian(nonce[(4 * i)..]);
        for (int round = 0; round < 20; round++)
        {
            int d = round & 1;
            for (int i = 0; i < 4; i++)
                Xp3HxChaCha.Quarter(ref state[i], ref state[4 + ((i + d) & 3)], ref state[8 + ((i + 2*d) & 3)],
                    ref state[12 + ((i + 3*d) & 3)]);
        }
        byte[] derived = new byte[32];
        for (int i = 0; i < 8; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(derived.AsSpan(i * 4), state[i < 4 ? i : i + 8]);
        CryptographicOperations.ZeroMemory(System.Runtime.InteropServices.MemoryMarshal.AsBytes(state));
        return derived;
    }

    internal static void Authenticate(Span<byte> block, byte[] key, byte[] nonce)
    {
        if (nonce.Length != 24 || block.Length < 26) throw new InvalidDataException("hx-block");
        Span<byte> iv = stackalloc byte[12];
        iv.Clear();
        nonce.AsSpan(16).CopyTo(iv[4..]);
        var subkey = Subkey(key, nonce.AsSpan(0, 16));
        try
        {
            using var cipher = new ChaCha20Poly1305(subkey);
            cipher.Decrypt(iv, block[16..], block[..16], block[16..]);
        }
        finally { CryptographicOperations.ZeroMemory(subkey); }
    }

    internal static List<Mapping> ReadMappings(byte[] table, CancellationToken token)
    {
        var reader = new Xp3HxIndex.IndexReader(table, token);
        int groups = reader.ReadPairCount();
        var maps = new List<Mapping>();
        for (int g = 0; g < groups; g++)
        {
            string domain = Convert.ToHexString(reader.ReadHash(8));
            int count = reader.ReadPairCount();
            if (count > 200000 - maps.Count) throw new InvalidDataException("hx-index-count");
            for (int i = 0; i < count; i++)
            {
                string file = Convert.ToHexString(reader.ReadHash(32));
                if (reader.ReadArrayCount() != 2) throw new InvalidDataException("hx-mapping-shape");
                ulong packed = reader.ReadInteger();
                // Patch flags occupy the upper 32 bits. Only the two low words address a member.
                int archiveSlot = (int)((packed >> 16) & 0xFFFF);
                int filterFlag = (int)(packed & 0xFFFF);
                maps.Add(new(archiveSlot, filterFlag, domain, file, reader.ReadInteger()));
            }
        }
        if (!reader.AtEnd) throw new InvalidDataException("hx-index-tail");
        return maps;
    }

    internal static string Magic(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1..].StartsWith("PNG\r\n\x1a\n"u8)) return "PNG";
        if (bytes.StartsWith("RIFF"u8) && bytes.Length >= 12 && bytes[8..].StartsWith("WEBP"u8)) return "WebP";
        if (bytes.StartsWith("TLG0.0"u8) || bytes.StartsWith("TLG5.0"u8) || bytes.StartsWith("TLG6.0"u8)) return "TLG";
        if (bytes.StartsWith("PSB\0"u8)) return "PSB";
        if (bytes.StartsWith("PIMG"u8)) return "PIMG";
        if (bytes.StartsWith("OggS"u8)) return "OGG";
        if (bytes.StartsWith("TJS2"u8)) return "TJS";
        if (bytes.StartsWith("MDF\0"u8) || bytes.StartsWith("mdf\0"u8)) return "MDF";
        if (bytes.Length >= 3 && bytes[0] == 255 && bytes[1] == 216 && bytes[2] == 255) return "JPEG";
        return "unknown";
    }
}

public static partial class Xp3Archive
{
    private sealed class HxOuter
    {
        public bool AllowPlain, Plain;
        public int Flags;
        public ModernIndexBlock Block;
        public List<Entry> Entries = [];
    }

    private sealed class HxDirectoryError(string code) : Exception(code);

    private static Dictionary<int, Xp3Hxv4Compat.Mapping> AuthenticateHx(FileStream input, HxOuter hx,
        Xp3Hxv4CompatProfile profile, CancellationToken token, ref CoHxEvidence proof)
    {
        int flag = hx.Flags & 1;
        var index = new CoHxIndex(flag, hx.Block.Stored, false, 0, 0, hx.Entries.Count);
        proof = proof with { Index = index, Code = "invalid-block" };
        input.Position = hx.Block.Position;
        byte[] block = new byte[hx.Block.Stored];
        input.ReadExactly(block);
        token.ThrowIfCancellationRequested();
        Xp3Hxv4Compat.Authenticate(block, profile.Key, flag == 0 ? profile.Nonce0 : profile.Nonce1);
        index = index with { Authenticated = true };
        proof = proof with { Index = index, Code = "invalid-compressed-index" };
        int size = BinaryPrimitives.ReadInt32LittleEndian(block.AsSpan(16));
        if (size is < 5 or > MaxIndexBytes) throw new HxDirectoryError("invalid-index-length");
        byte[] table = new byte[size];
        using (var compressed = new MemoryStream(block, 20, block.Length - 20, false))
            Inflate(compressed, block.Length - 20, table, token);
        proof = proof with { Code = "invalid-index-table" };
        var rows = Xp3Hxv4Compat.ReadMappings(table, token);
        proof = proof with { Index = index with { ExpandedBytes = size, Records = rows.Count },
            Stage = "member-map", Code = "missing-member" };
        // The warning and startup records belong to the outer archive. FilterFlag addresses the entry,
        // whereas the descriptor bit selects the nonce and the Drip stream mode.
        int offset = hx.Entries.Count > 1 && hx.Entries[1].Name.Equals("startup.tjs", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        var byIndex = new Dictionary<int, Xp3Hxv4Compat.Mapping>();
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (row.ArchiveSlot != 0) continue;
            int slot = row.FilterFlag + offset;
            if (slot >= hx.Entries.Count) throw new HxDirectoryError("member-out-of-range");
            if (!byIndex.TryAdd(slot, row)) throw new HxDirectoryError("ambiguous-member");
        }
        return byIndex;
    }

    internal static Xp3Hxv4Compat.Result VerifyHxMember(string path, Xp3Hxv4CompatProfile profile, int? entryIndex,
        CancellationToken token)
    {
        var proof = new CoHxEvidence(profile.EditionId, profile.BootstrapSha256, "index", "invalid-directory");
        Xp3Hxv4Compat.Result Fail(string code) => new(proof with { Code = code });
        try
        {
            using var input = File.OpenRead(path);
            var hx = new HxOuter();
            ReadDirectory(input, path, 0, token, hx: hx);
            var byIndex = AuthenticateHx(input, hx, profile, token, ref proof);
            int selected = entryIndex ?? byIndex.Keys.Where(i => hx.Entries[i] is { Protected: true, Plain: > 0 and <= MaxProbePayloadBytes }
                && !IsBootstrap(hx.Entries[i].Name)).DefaultIfEmpty(-1).Min();
            if (!byIndex.TryGetValue(selected, out var map) || !hx.Entries[selected].Protected ||
                IsBootstrap(hx.Entries[selected].Name)) return Fail("missing-member");
            Entry member = hx.Entries[selected];
            proof = proof with { MemberMap = new(selected, member.Name, member.Plain, member.Stored,
                map.ArchiveSlot, map.FilterFlag, map.DomainHash, map.FileHash), Stage = "payload", Code = "invalid-segments" };
            if (member.Plain is <= 0 or > MaxProbePayloadBytes || member.Stored is <= 0 or > MaxProbePayloadBytes ||
                member.Segments.Sum(s => s.Plain) != member.Plain || member.Segments.Sum(s => s.Stored) != member.Stored)
                return Fail("invalid-segments");
            byte[] bytes = ReadSegments(input, member, token);
            proof = proof with { Code = "drip-failed" };
            profile.Transform(bytes, map.Key, hx.Flags & 1, token);
            token.ThrowIfCancellationRequested();
            proof = proof with { Stage = "verify", Code = "adler-mismatch",
                Payload = new(member.Segments.Length, bytes.Length, profile.Source) };
            uint actual = Adler.Of(bytes);
            string magic = Xp3Hxv4Compat.Magic(bytes);
            proof = proof with { Verify = new($"{member.Hash:X8}", $"{actual:X8}", actual == member.Hash, magic,
                Convert.ToHexString(SHA256.HashData(bytes))) };
            if (actual != member.Hash) return Fail("adler-mismatch");
            if (magic == "unknown") return Fail("unknown-format");
            return new(proof with { Code = "verified" }, bytes);
        }
        catch (HxDirectoryError e) { return Fail(e.Message); }
        catch (AuthenticationTagMismatchException) { return Fail("mac-mismatch"); }
        catch (CryptographicException) { return Fail("authentication-failed"); }
        catch (PlatformNotSupportedException) { return Fail("aead-unavailable"); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or OverflowException) { return Fail(proof.Code); }
    }
}

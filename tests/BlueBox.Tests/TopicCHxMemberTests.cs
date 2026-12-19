using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using BlueBox.Core;
using static Task029CliTests;

internal static class TopicCHxMemberTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        var evidence = new Dictionary<string, CoHxEvidence>();
        string folder = Directory.CreateDirectory(Path.Combine(root, "c04-members")).FullName;
        test("TASK-083 HChaCha20 matches draft-irtf-cfrg-xchacha-03 section 2.2.1", () =>
        {
            byte[] key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
            var nonce = Convert.FromHexString("000000090000004A0000000031415927");
            const string expected = "82413B4227B27BFED30E42508A877D73A0F9E4D58A74A853C12EC41326D3ECDC";
            Require(Convert.ToHexString(Xp3Hxv4Compat.Subkey(key, nonce)) == expected, "HChaCha20 vector mismatch.");
        });

        foreach (var (variant, flag) in new[] { ("valid-0", 0), ("valid-1", 1), ("wide-local", 0), ("signed-wide-local", 1) })
        {
            test($"TASK-083 Hxv4 {variant} flag {flag} authenticates the map and recovers an exact two-segment member", () =>
            {
                byte[] plain = Task024ProjectTests.Picture(37);
                int slot = flag + 1; // flag 1 fixture also carries a literal startup record.
                var result = Probe(variant, plain, flag, flag == 0 ? slot : null);
                var proof = result.Evidence;
                string sum = MappedPayload.Adler(plain).ToString("X8");
                Require(proof is { Stage: "verify", Code: "verified",
                    Index: { Authenticated: true, Records: 1, ExpandedBytes: > 0, EncryptedBytes: > 26 },
                    MemberMap: { StoredName: "sample.bin", ArchiveSlot: 0, FilterFlag: 1 },
                    Payload: { Segments: 2, ProfileSource: "external-drip-json" },
                    Verify: { Magic: "PNG", Matches: true } } &&
                    proof.Index.Flag == flag && proof.Index.OuterEntries == slot + 1 &&
                    proof.MemberMap.Index == slot && proof.MemberMap.PlainBytes == plain.Length &&
                    proof.MemberMap.DomainHash == "122436485A6C7E80" && proof.MemberMap.FileHash == new string('A', 64) &&
                    proof.Payload.Bytes == plain.Length && proof.Verify.ActualAdler32 == sum &&
                    proof.Verify.ExpectedAdler32 == sum && proof.Verify.Sha256 == Convert.ToHexString(SHA256.HashData(plain)),
                    $"Unexpected Hxv4 proof at {proof.Stage} ({proof.Code}).");
                Require(result.VerifiedBytes.AsSpan().SequenceEqual(plain), "Recovered bytes do not match the original.");
            });
        }

        Reject("tag", "index", "mac-mismatch");
        Reject("foreign-slot", "member-map", "missing-member");
        Reject("wide-foreign-slot", "member-map", "missing-member");
        Reject("signed-foreign-slot", "member-map", "missing-member");
        Reject("wide-out-of-range", "member-map", "member-out-of-range");
        Reject("wide-duplicate", "member-map", "ambiguous-member");
        Reject("missing-index", "member-map", "missing-member", 99);
        Reject("broken-segment", "payload", "invalid-segments");
        Reject("damaged-member", "verify", "adler-mismatch");
        Reject("unknown-magic", "verify", "unknown-format");
        test("TASK-095 opaque verified member and rejected checksum have distinct actionable guidance", () =>
        {
            var counts = new CoHxExtractSummary();
            counts.Count("verified", magic: "unknown");
            counts.Count("adler-mismatch");
            Require(evidence["unknown-magic"] is { MemberDisposition: "verified-opaque", Guidance: not null } retained &&
                retained.Guidance.Contains("extract-hxv4", StringComparison.Ordinal) &&
                evidence["damaged-member"] is { MemberDisposition: "rejected", Guidance: not null } rejected &&
                rejected.Guidance.Contains("Adler-32", StringComparison.Ordinal) &&
                counts is { UnknownFormatRetainedCount: 1, RejectedChecksumCount: 1, ExtractedCount: 1, FailedCount: 1 },
                "Opaque originals and refused members were conflated.");
        });
        DataJson.Save(Path.Combine(root, "synthetic.json"), evidence);

        void Reject(string name, string stage, string code, int? requested = null)
        {
            test($"TASK-083 Hxv4 {name} stops at {stage} without returning a member", () =>
            {
                byte[] plain = name == "unknown-magic" ? new byte[72] : Task024ProjectTests.Picture(37);
                var result = Probe(name, plain, 1, requested);
                var proof = result.Evidence;
                Require(proof.Stage == stage && proof.Code == code && result.VerifiedBytes == null &&
                    proof.Index?.Authenticated == (stage != "index") &&
                    (proof.MemberMap != null) == (stage is "payload" or "verify") &&
                    (proof.Payload != null) == (stage == "verify") &&
                    (proof.Verify != null) == (stage == "verify"),
                    $"Incorrect failure evidence for {name}, got {proof.Stage} ({proof.Code}).");
                if (name == "tag")
                    Require(proof.Index is { Records: 0, ExpandedBytes: 0 }, "Unauthenticated index unpacked.");
                if (name == "damaged-member")
                    Require(proof.Verify is { Matches: false } v && v.ExpectedAdler32 != v.ActualAdler32,
                        "Changed payload passed the outer checksum.");
                if (name == "unknown-magic")
                    Require(proof.Verify is { Matches: true, Magic: "unknown" }, "Checksum alone must not prove a member.");
            });
        }

        Xp3Hxv4Compat.Result Probe(string name, byte[] plain, int flag, int? requested)
        {
            var profile = Xp3CoCompatProfile.Parse(TopicCDripTests.CreateJson(), new string('B', 32), new string('C', 64),
                Xp3CoCompatProfile.External);
            string work = Directory.CreateDirectory(Path.Combine(folder, name)).FullName;
            string archive = Path.Combine(work, "fixture.xp3");
            Task067Xp3ModernTests.WriteCoHx(archive, plain, flag, name);
            var original = File.ReadAllBytes(archive);
            var result = Xp3Hxv4Compat.Verify(archive, profile, requested);
            evidence.Add(name, result.Evidence);
            Require(Directory.EnumerateFileSystemEntries(work).Single() == archive &&
                File.ReadAllBytes(archive).SequenceEqual(original), "Probe changed its input or wrote an unexpected output.");
            return result;
        }
    }
}

// Reuse the offline XP3 chunk and zlib writers. The fixture does not call the reader's
// transform, nonce selection, subkey, or verification methods to generate its ciphertext.
internal static partial class Task067Xp3ModernTests
{
    internal static void WriteCoHx(string path, byte[] plain, int flag, string variant,
        string? domainHash = null, string? fileHash = null, bool protectedStartup = false, bool ledgerFixture = false)
    {
        // Known stream prefix and suffix for the small lanes in TopicCDripTests.
        var mask = Convert.FromHexString(flag == 0
            ? "801607807FE9F87F807D510C7F82AEF381818181A4"
            : "FD21DE8002DE027FFC03BA0003FC45FFFDFDFDFDFDFDFDDEDEDEDEDEDEDEDEDEDE75DE");
        byte[] encoded = plain.Select((b, i) => (byte)(b ^ mask[Math.Min(i, mask.Length - 1)])).ToArray();
        if (variant is "damaged-member" or "wide-damaged-member") encoded[9] ^= 1;

        // A protected startup occupies outer #1 but uses filter index zero.
        using var table = new MemoryStream();
        using var row = new BinaryWriter(table, Encoding.UTF8, true);
        void Field(byte tag, int count) { row.Write(tag); row.Write(BinaryPrimitives.ReverseEndianness(count)); }
        Field(0x81, 2);
        Field(3, 8);
        row.Write(Convert.FromHexString(domainHash ?? FixtureDirHash));
        // Keep the low slot and filter independent of the signed or unsigned patch flags.
        ulong[] packed = variant switch
        {
            "wide-local" or "wide-damaged-member" => [0x0000_0001_0000_0001UL],
            "signed-wide-local" => [0x8123_ABCD_0000_0001UL],
            "foreign-slot" => [0x10001UL],
            "wide-foreign-slot" => [0x0123_4567_0001_0001UL],
            "signed-foreign-slot" => [0xFFFF_FFFF_FFFF_0001UL],
            "wide-out-of-range" => [0x8000_0000_0000_0002UL],
            "wide-duplicate" => [0x0000_0001_0000_0001UL, 0x8000_0000_0000_0001UL],
            _ => [protectedStartup ? 0UL : 1UL]
        };
        Field(0x81, packed.Length * 2);
        for (int i = 0; i < packed.Length; i++)
        {
            Field(3, 32);
            row.Write(fileHash == null ? Enumerable.Repeat((byte)(0xaa + i), 32).ToArray() : Convert.FromHexString(fileHash));
            Field(0x81, 2);
            row.Write((byte)4);
            row.Write(BinaryPrimitives.ReverseEndianness(packed[i]));
            row.Write((byte)5);
            row.Write(BinaryPrimitives.ReverseEndianness(0x55FFC6D391FFFA88UL));
        }
        byte[] compressed = Zlib(table.ToArray());
        byte[] clear = new byte[4 + compressed.Length];
        BinaryPrimitives.WriteInt32LittleEndian(clear, checked((int)table.Length));
        compressed.CopyTo(clear, 4);

        // Independently calculated HChaCha20 results for key 00..1f with nonce heads 20..2f / 38..47.
        byte[] subkey = Convert.FromHexString(flag == 0
            ? "621BFA259B56FE080A65D9762D6B455A245AA56338A6B8E6B0FDB31735A9827C"
            : "C10C27C6AD9D62A316F38F853A863B7D2EF3B7AC57EA7D53259DDE16026138E0");
        byte[] iv = Convert.FromHexString(flag == 0 ? "000000003031323334353637" : "0000000048494A4B4C4D4E4F");
        byte[] sealedIndex = new byte[clear.Length + 16];
        using (var aead = new ChaCha20Poly1305(subkey))
            aead.Encrypt(iv, clear, sealedIndex.AsSpan(16), sealedIndex.AsSpan(0, 16));
        if (variant == "tag") sealedIndex[0] ^= 1;

        using var output = File.Create(path);
        using var file = new BinaryWriter(output);
        file.Write(Convert.FromHexString("5850330D0A200A1A8B6701"));
        file.Write(0L);
        using var outer = new MemoryStream();
        using var directory = new BinaryWriter(outer, Encoding.UTF8, true);
        long start = output.Position;
        file.Write(sealedIndex);
        WriteChunk(directory, "Hxv4", body =>
        {
            body.Write(start);
            body.Write(sealedIndex.Length);
            body.Write((ushort)flag);
        });
        Entry(protectedStartup ? "__xp3_mapped__/" + new string('A', 32) + "/startup.tjs" : "notice.txt",
            "notice"u8.ToArray(), false);
        if (flag == 1) Entry("startup.tjs", "startup"u8.ToArray(), false);
        Entry(protectedStartup ? "startup.tjs" : "sample.bin", encoded, true);
        if (ledgerFixture)
        {
            for (int i = 2; i < 187; i++) Entry($"items/{i}.bin", [0, (byte)i, 1], false);
            Entry("items/hidden.bin", "MZ opaque executable"u8.ToArray(), false);
        }
        long position = output.Position;
        file.Write((byte)0);
        file.Write(outer.Length);
        file.Write(outer.ToArray());
        output.Position = 11;
        file.Write(position);

        void Entry(string name, byte[] bytes, bool protectedMember)
        {
            long offset = output.Position;
            const int split = 17;
            int first = protectedMember ? split : bytes.Length;
            byte[] tail = protectedMember ? Zlib(bytes[first..]) : [];
            if (protectedMember && variant == "broken-segment") tail[^1] ^= 1;
            file.Write(bytes, 0, first);
            file.Write(tail);
            WriteChunk(directory, "File", member =>
            {
                WriteChunk(member, "info", info =>
                {
                    info.Write(protectedMember ? 0x80000000u : 0u);
                    info.Write((long)bytes.Length);
                    info.Write((long)first + tail.Length);
                    info.Write((ushort)name.Length);
                    info.Write(Encoding.Unicode.GetBytes(name));
                });
                WriteChunk(member, "segm", segments =>
                {
                    segments.Write(0u);
                    segments.Write(offset);
                    segments.Write((long)first);
                    segments.Write((long)first);
                    if (!protectedMember) return;
                    segments.Write(1u);
                    segments.Write(offset + first);
                    segments.Write((long)bytes.Length - first);
                    segments.Write((long)tail.Length);
                });
                WriteChunk(member, "adlr", check => check.Write(MappedPayload.Adler(protectedMember ? plain : bytes)));
            });
        }
    }
}

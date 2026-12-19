using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using BlueBox.Core;

internal static partial class Task067Xp3ModernTests
{
    private const string FixtureDirHash = "122436485A6C7E80";
    private static readonly byte[] FixtureIndexKey = Enumerable.Range(0, 32).Select(i => (byte)(213 - i)).ToArray();
    private static readonly byte[] FixtureNonce = Enumerable.Range(0, 16).Select(i => (byte)(i * 8 + 3)).ToArray();
    private sealed record FixtureAsset(string Name, string StoredName, byte[] Plain, ulong Id, ulong Key, bool Segmented = false);
    private sealed record FixturePayload(FixtureAsset Asset, byte[] Cipher);
    private sealed record AuxiliaryIndex(string Tag, byte[] Packed, int Expanded = 0, uint? BadStoredSize = null);

    private static void RunArchives(string directory, Action<string, Action> test)
    {
        foreach (var kind in Enum.GetValues<Xp3ModernKind>().Where(kind => kind != Xp3ModernKind.Unknown))
        {
            test($"TASK-067 {kind} XP3 restores file names and exact script/image/audio payloads", () =>
            {
                string folder = Directory.CreateDirectory(Path.Combine(directory, kind.ToString())).FullName;
                var profile = FixtureProfile(kind, useDictionary: kind == Xp3ModernKind.HxCrypt);
                var files = FixtureAssets(kind);
                string archive = WriteFixture(folder, "content.xp3", profile, files);
                VerifyFixture(archive, new([profile], []), files, kind);
            });
        }

        test("TASK-067 Hxv4 proves a global-key archive and retains anonymous IDs without a companion list", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "hx-fallback")).FullName;
            var profile = FixtureProfile(Xp3ModernKind.HxCrypt, useDictionary: false);
            var files = FixtureAssets(profile.Kind);
            string archive = WriteFixture(folder, "global.xp3", profile, files, writeNames: false);
            var catalog = new Xp3CxCatalog.Snapshot([profile], []);
            var probe = Xp3Archive.Inspect(archive, 0, catalog);
            Require(probe.Protection is { Status: "profile-verified" } && probe.DirectoryEntries == files.Length &&
                probe.MappedEntries == 0 && probe.Warning.Contains("保留条目编号", StringComparison.Ordinal), probe.Warning);
            var recovered = Xp3Archive.Read(archive, 0, [], default, profiles: catalog).ToArray();
            Require(recovered.Select(item => item.Name).SequenceEqual(files.Select(file => $"__xp3_hx__/{(uint)file.Id:X8}")) &&
                recovered.Select(item => item.Decoded!).Zip(files).All(pair => pair.First.AsSpan().SequenceEqual(pair.Second.Plain)),
                "A verified anonymous archive lost a payload or claimed an inferred name.");
        });

        test("TASK-067 verifies cached profile per archive and replaces it on a same-directory key change", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "cache")).FullName;
            var first = FixtureProfile(Xp3ModernKind.RiddleCxCrypt);
            var second = FixtureProfile(Xp3ModernKind.RiddleCxCrypt, alternative: true);
            var catalog = new Xp3CxCatalog.Snapshot([second, first], []);
            var files = FixtureAssets(first.Kind);
            const uint yuzTag = 0x3a7a7579;
            VerifyFixture(WriteFixture(folder, "first.xp3", first, files), catalog, files, first.Kind);
            Require(ReferenceEquals(catalog.Prefer(folder, yuzTag), first), "Verified profile was not cached.");
            VerifyFixture(WriteFixture(folder, "same.xp3", first, files), catalog, files, first.Kind);
            VerifyFixture(WriteFixture(folder, "different.xp3", second, files), catalog, files, second.Kind);
            Require(ReferenceEquals(catalog.Prefer(folder, yuzTag), second) &&
                catalog.Prefer(Path.Combine(folder, "other"), yuzTag) == null,
                "Cache retained the old key or leaked a choice to another directory.");
        });

        test("TASK-067 rejects malformed index bounds, wrong name keys and wrong contextual payloads", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "reject")).FullName;
            var correct = FixtureProfile(Xp3ModernKind.RiddleCxCrypt);
            var wrongIndex = FixtureProfile(correct.Kind, alternative: true);
            var wrongPayload = Xp3ModernProfile.Create(correct.Parameters with { Key1 = correct.Parameters.Key1 ^ 0x87654321 })!;
            var files = FixtureAssets(correct.Kind);
            string archive = WriteFixture(folder, "ordinary.xp3", correct, files);
            foreach (var wrong in new[] { wrongIndex, wrongPayload })
            {
                var catalog = new Xp3CxCatalog.Snapshot([wrong], []);
                var probe = Xp3Archive.Inspect(archive, 0, catalog);
                Require(probe.Protection is { Status: "profile-unverified" } && probe.Verified == 0 &&
                    !Xp3Archive.Read(archive, 0, [], default, profiles: catalog).Any(),
                    "A wrong index or payload key exposed files as verified.");
            }
            string malformed = WriteFixture(folder, "bounds.xp3", correct, files, badIndex: true);
            var validCatalog = new Xp3CxCatalog.Snapshot([correct], []);
            var invalid = Xp3Archive.Inspect(malformed, 0, validCatalog);
            Require(invalid.Verified == 0 && invalid.Protection is not { Status: "profile-verified" },
                "An out-of-range auxiliary index was treated as verified.");
        });

        test("TASK-067 exact MD5 identity wins over an order match within duplicate Adler values", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "duplicate-adler")).FullName;
            var profile = FixtureProfile(Xp3ModernKind.RiddleCxCrypt);
            var files = FixtureAssets(profile.Kind).Select(file => file with
            {
                StoredName = Convert.ToHexString(MD5.HashData(Encoding.Unicode.GetBytes(file.Name.ToLowerInvariant())))
            }).ToArray();
            string archive = WriteFixture(folder, "order.xp3", profile, files, nameRows: [files[0], files[1], files[3], files[2]]);
            VerifyFixture(archive, new([profile], []), files, profile.Kind);
        });

        test("TASK-067 a checksum-only name row cannot claim two encoded entries", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "short-names")).FullName;
            var profile = FixtureProfile(Xp3ModernKind.RiddleCxCrypt);
            var files = FixtureAssets(profile.Kind);
            string archive = WriteFixture(folder, "missing-alias.xp3", profile, files, nameRows: files[..3]);
            var catalog = new Xp3CxCatalog.Snapshot([profile], []);
            var probe = Xp3Archive.Inspect(archive, 0, catalog);
            Require(probe.RejectedEntries == 2 &&
                Xp3Archive.Read(archive, 0, [], default, profiles: catalog).Select(item => item.Name)
                    .SequenceEqual(files[..2].Select(file => file.Name)),
                "An ambiguous checksum row was used as a display name.");
        });

        test("TASK-067 an earlier failed payload disqualifies a directed index candidate", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "contradiction")).FullName;
            var profile = FixtureProfile(Xp3ModernKind.RiddleCxCrypt);
            var files = FixtureAssets(profile.Kind);
            string archive = WriteFixture(folder, "damaged.xp3", profile, files, damage: "assets/picture.png");
            var catalog = new Xp3CxCatalog.Snapshot([profile], []);
            Require(Xp3Archive.Inspect(archive, 0, catalog).Protection is { Status: "profile-unverified" } &&
                catalog.Prefer(folder, profile.IndexTag) == null, "A contradicted profile was treated as verified.");
        });

        test("TASK-067 nameless Hx partial PNG signature does not constitute a structural sample", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "unverified-format")).FullName;
            var profile = FixtureProfile(Xp3ModernKind.HxCrypt);
            byte[] partial = [137, 80, 78, 71, 0, 0, 0, 0];
            string archive = WriteFixture(folder, "partial.xp3", profile,
                [new FixtureAsset("assets/partial.png", "倁", partial, 1, 5)], writeNames: false);
            var probe = Xp3Archive.Inspect(archive, 0, new Xp3CxCatalog.Snapshot([profile], []));
            Require(probe.Protection is { Status: "profile-unverified" } && probe.Verified == 0,
                "A PNG prefix without valid chunk structure was counted as verified.");
        });

        test("TASK-067 a stale cached payload key cannot consume the only affordable XP3 sample", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "wide-cache")).FullName;
            var stale = FixtureProfile(Xp3ModernKind.RiddleCxCrypt);
            var actual = Xp3ModernProfile.Create(stale.Parameters with { Key1 = stale.Parameters.Key1 ^ 0x12345678 })!;
            var catalog = new Xp3CxCatalog.Snapshot([stale, actual], []);
            var small = FixtureAssets(stale.Kind);
            VerifyFixture(WriteFixture(folder, "small.xp3", stale, small), catalog, small, stale.Kind);
            const int length = 33 * 1024 * 1024;
            string path = WriteFixture(folder, "thirty-three.xp3", actual, [LargeVideo(length)]);
            var probe = Xp3Archive.Inspect(path, 0, catalog);
            Require(probe.Protection is { Status: "profile-verified", MatchingSamples: 1 } &&
                ReferenceEquals(catalog.Prefer(folder, actual.IndexTag), actual),
                "An earlier key consumed the archive's bounded disk-read budget.");
        });

        test("TASK-067 larger verified extraction keeps the ordinary XP3 probe read limit", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "extract-budget")).FullName;
            var profile = Xp3ModernProfile.Catalog.Value.First(item => item.Kind == Xp3ModernKind.RiddleCxCrypt);
            var file = LargeVideo(65 * 1024 * 1024);
            string path = WriteFixture(folder, "sixty-five.xp3", profile, [file]);
            var catalog = new Xp3CxCatalog.Snapshot([profile], []);
            var probe = Xp3Archive.Inspect(path, 0, catalog);
            Require(probe.Protection is { Status: "profile-unverified" } && probe.Verified == 0 &&
                probe.DirectoryEntries == 1 && probe.DeferredContentSamples == 1 && probe.MappedEntries == 0,
                "Scan exceeded its budget or failed to retain a deferred directory without its unverified names.");
            var scan = new GameScanner().Scan(folder);
            var candidate = GameScanner.SelectDefaultExtractionCandidate(scan.Candidates, scoped: false);
            Require(candidate is { EngineId: "kirikiri", CanStart: true, CanExtract: false } &&
                candidate.Packages.Contains(path, StringComparer.OrdinalIgnoreCase), "Deferred XP3 did not reach the normal extraction route.");
            var extracted = Xp3Archive.Read(path, 0, [], default, profiles: catalog).SingleOrDefault();
            Require(extracted?.Decoded is { } data && data.AsSpan().SequenceEqual(file.Plain),
                "An explicitly read archive could not verify a larger bounded entry.");
            WriteInventoryPayload(folder, damaged: false);
            var report = KirikiriEditionInventory.Inspect(folder);
            Require(report is { StaticCandidateCount: 1, ApprovableCount: 0, RecommendedRoute: "normal-readonly",
                DeferredPackages: ["sixty-five.xp3"], BlockedPackages.Length: 0 } &&
                report.Guidance.Contains("提取时核验") && report.AgentHint().Contains("sixty-five.xp3"),
                "TASK-113 the deferred sample was advertised as a sandbox failure.");
        });

        test("TASK-067 malformed modern metadata preserves independently bound legacy entries", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "mixed-index")).FullName;
            var profile = FixtureProfile(Xp3ModernKind.YuzuCrypt);
            var files = FixtureAssets(profile.Kind).Select(file => file with
            {
                StoredName = Convert.ToHexString(MD5.HashData(Encoding.Unicode.GetBytes(file.Name.ToLowerInvariant())))
            }).ToArray();
            var cipher = files.Select(file =>
            {
                byte[] bytes = (byte[])file.Plain.Clone();
                profile.Decrypt(bytes, new(file.Name, file.StoredName, MappedPayload.Adler(bytes), bytes.Length, 0,
                    Protected: true), default);
                return new FixturePayload(file, bytes);
            }).ToArray();
            string path = WriteArchive(folder, "bad-auxiliary.xp3", cipher,
                new("yuz:", new byte[6], BadStoredSize: uint.MaxValue), inlineNames: true);
            var catalog = new Xp3CxCatalog.Snapshot([profile], []);
            var probe = Xp3Archive.Inspect(path, 0, catalog);
            Require(probe.Protection is { Status: "profile-unverified" } && probe.Verified == files.Length &&
                probe.Warning.Contains("区块声明无效", StringComparison.Ordinal), probe.Warning);
            var recovered = Xp3Archive.Read(path, 0, [], default, profiles: catalog).ToArray();
            Require(recovered.Length == files.Length && recovered.Zip(files).All(pair => pair.First.Name == pair.Second.Name &&
                pair.First.Decoded is { } bytes && bytes.AsSpan().SequenceEqual(pair.Second.Plain)),
                "Malformed auxiliary index discarded an independently bound legacy entry.");
        });

        test("TASK-067 contextual single-pass decryption keeps source bytes intact across losing candidates", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "directional")).FullName;
            var files = FixtureAssets(Xp3ModernKind.HxCryptLite);
            var cipher = files.Select(file => new FixturePayload(file,
                file.Plain.Select(value => unchecked((byte)(value + 13))).ToArray())).ToArray();
            string archive = WriteArchive(folder, "one-way.xp3", cipher, null, false);
            var wrong = new DirectionalFixtureProfile(41);
            var good = new DirectionalFixtureProfile(13);
            var catalog = new Xp3CxCatalog.Snapshot([wrong, good], []);
            Require(Xp3Archive.Inspect(archive, 0, catalog).Protection?.VerifiedProfile == good.Label,
                "Profile votes depended on applying a losing transform twice.");
            var extracted = Xp3Archive.Read(archive, 0, [], default, profiles: catalog).ToArray();
            Require(extracted.Length == files.Length &&
                extracted.Zip(files).All(pair => pair.First.Decoded!.AsSpan().SequenceEqual(pair.Second.Plain)),
                "Contextual decryption did not reproduce complete segments.");
        });

        test("TASK-067 ordinary archive modern votes retain independent legacy fallback for a different payload", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "mixed-payload")).FullName;
            var profile = FixtureProfile(Xp3ModernKind.YuzuCrypt);
            var files = FixtureAssets(Xp3ModernKind.HxCryptLite);
            var cipher = files.Select(file =>
            {
                byte[] bytes = (byte[])file.Plain.Clone();
                profile.Decrypt(bytes, new(file.Name, file.StoredName, MappedPayload.Adler(bytes), bytes.Length, 0,
                    Protected: true), default);
                if (file.Name.EndsWith(".png", StringComparison.Ordinal))
                    for (int i = 0; i < bytes.Length; i++) bytes[i] ^= 0x5a;
                return new FixturePayload(file, bytes);
            }).ToArray();
            string archive = WriteArchive(folder, "mixed.xp3", cipher, null, false);
            VerifyFixture(archive, new([profile], []), files, profile.Kind);
        });
    }

    private static FixtureAsset LargeVideo(int length)
    {
        byte[] bytes = new byte[length];
        Convert.FromHexString("3026B2758E66CF11A6D900AA0062CE6C1E00000000000000010000000102").CopyTo(bytes, 0);
        return new("assets/large.wmv", "00000000000000000000000000000001", bytes, 0, 0);
    }

    private sealed class DirectionalFixtureProfile(int shift) : IXp3PayloadProfile
    {
        public string Label => $"fixture shift {shift}";
        public void Transform(byte[] bytes, uint hash, CancellationToken token) =>
            throw new InvalidOperationException("The hash-only API cannot decode this fixture.");
        public void Decrypt(byte[] bytes, Xp3EntryContext entry, CancellationToken token)
        {
            Require(entry.Offset >= 19 && entry.Name.Contains('/') && entry.Length == bytes.Length &&
                (!entry.Name.EndsWith(".ks", StringComparison.Ordinal) || entry.SegmentCount == 2),
                "The archive did not pass name, position, length and segment context.");
            for (int i = 0; i < bytes.Length; i++) bytes[i] = unchecked((byte)(bytes[i] - shift));
        }
    }

    private static FixtureAsset[] FixtureAssets(Xp3ModernKind kind)
    {
        byte[] script = [239, 187, 191, .. "*start\n[speaker name=A]\nSynthetic scenario text for a verified XP3 archive.\n[p]\n"u8];
        byte[] tone = Task023Fsb5Tests.VorbisTone();
        var rows = new List<(string Name, byte[] Bytes)> {
            ("story.ks", script), ("picture.png", Task024ProjectTests.Picture(37)), ("voice.ogg", tone)
        };
        if (kind == Xp3ModernKind.RiddleCxCrypt) rows.Add(("voice-alias.ogg", tone));
        return rows.Select((row, index) =>
        {
            string real = $"assets/{row.Name}";
            string stored = kind switch
            {
                Xp3ModernKind.HxCrypt => ((char)(0x5001 + index)).ToString(),
                Xp3ModernKind.HxCryptLite => real,
                _ => (index + 64).ToString("X32")
            };
            ulong id = (uint)(index + 1) | (index == 1 ? 0x1_0000_0000UL : 0);
            return new FixtureAsset(real, stored, row.Bytes, id, 0xDEADC0DE0013AB81UL, Segmented: index == 0);
        }).ToArray();
    }

    private static Xp3ModernProfile FixtureProfile(Xp3ModernKind kind, bool useDictionary = false, bool alternative = false)
    {
        var baseProfile = MakeHxVectorProfile(kind, randomType: 1);
        var parameters = baseProfile with
        {
            Kind = kind, Titles = [alternative ? "synthetic alternative" : "synthetic index"],
            IndexKey1 = useDictionary ? new byte[32] : FixtureIndexKey,
            IndexKey2 = useDictionary ? new byte[16] : FixtureNonce,
            IndexKeys = useDictionary ? new() { ["content.xp3"] = new(FixtureIndexKey, FixtureNonce) } : null,
            NamesFile = "HxNames.lst",
            RandomSeed = 0x857ac4f1,
            NameListKey = [alternative ? 0x76a012d3u : 0x243f6a88u, 0xc037243a, 0x2326cabc, 0xabcd3542, 0xc8ba1bff, 0x03055261],
            Key1 = 0x134a2dfe, Key2 = 0x872cba90
        };
        if (kind == Xp3ModernKind.HxCryptLite)
            parameters = parameters with { HeaderKey = Convert.FromHexString("E94231AEC1207716"), HeaderSplitPosition = 23 };
        return Xp3ModernProfile.Create(parameters) ?? throw new InvalidDataException("Synthetic profile rejected.");
    }

    private static string WriteFixture(string folder, string basename, Xp3ModernProfile profile, FixtureAsset[] files,
        bool writeNames = true, bool badIndex = false, FixtureAsset[]? nameRows = null, string? damage = null)
    {
        var payloads = files.Select(file =>
        {
            var data = (byte[])file.Plain.Clone();
            profile.Decrypt(data, new(file.Name, file.StoredName, MappedPayload.Adler(data), data.Length,
                0, file.Id, file.Key, Protected: true), default);
            if (file.Name == damage) data[^1] ^= 0x55;
            return new FixturePayload(file, data);
        }).ToArray();

        AuxiliaryIndex? index = null;
        if (profile.Kind == Xp3ModernKind.HxCrypt)
        {
            string NameHash(int n) => (n + 1).ToString("X64");
            if (writeNames)
            {
                var names = files.Select((file, n) => $"{NameHash(n)}:{Path.GetFileName(file.Name)}");
                File.WriteAllLines(Path.Combine(folder, "HxNames.lst"), [$"{FixtureDirHash}:assets", .. names]);
            }
            var entries = files.Select((file, n) => (FixtureDirHash, NameHash(n), file.Id, file.Key)).ToArray();
            index = new("Hxv4", Task067HxIndexTests.EncodeSyntheticIndex(FixtureIndexKey, FixtureNonce, entries));
        }
        else if (profile.IndexTag != 0)
        {
            using var names = new MemoryStream();
            using var writer = new BinaryWriter(names, Encoding.UTF8, leaveOpen: true);
            foreach (var file in nameRows ?? files)
                WriteChunk(writer, "name", chunk => WriteName(chunk, MappedPayload.Adler(file.Plain), file.Name));
            byte[] packed = Zlib(names.ToArray());
            if (profile.Kind is Xp3ModernKind.NanaCxCrypt or Xp3ModernKind.RiddleCxCrypt)
                Xp3Yuzu.TransformNameListPrefix(profile.Parameters, packed);
            index = new(Encoding.ASCII.GetString(BitConverter.GetBytes(profile.IndexTag)), packed, (int)names.Length,
                badIndex ? uint.MaxValue : null);
        }
        return WriteArchive(folder, basename, payloads, index, profile.Kind == Xp3ModernKind.YuzuCrypt);
    }

    private static string WriteArchive(string folder, string basename, FixturePayload[] payloads, AuxiliaryIndex? index, bool inlineNames)
    {
        string path = Path.Combine(folder, basename);
        using var file = File.Create(path);
        using var writer = new BinaryWriter(file);
        writer.Write(new byte[] { 0x58, 0x50, 0x33, 13, 10, 32, 10, 26, 0x8b, 0x67, 1 });
        writer.Write(0L);

        var positions = new List<(long Start, int Size, int Stored, bool Packed)[]>();
        foreach (var payload in payloads)
        {
            var segments = new List<(long Start, int Size, int Stored, bool Packed)>();
            int firstSize = payload.Asset.Segmented ? payload.Cipher.Length / 2 : payload.Cipher.Length;
            segments.Add((file.Position, firstSize, firstSize, false));
            writer.Write(payload.Cipher.AsSpan(0, firstSize));
            if (firstSize != payload.Cipher.Length)
            {
                var tail = payload.Cipher.AsSpan(firstSize).ToArray();
                var packed = Zlib(tail);
                segments.Add((file.Position, tail.Length, packed.Length, true));
                writer.Write(packed);
            }
            positions.Add(segments.ToArray());
        }

        long auxiliary = file.Position;
        if (index != null) writer.Write(index.Packed);
        using var directory = new MemoryStream();
        using var table = new BinaryWriter(directory, Encoding.UTF8, leaveOpen: true);
        if (index != null)
        {
            WriteChunk(table, index.Tag, block =>
            {
                block.Write(auxiliary);
                if (index.Tag == "Hxv4")
                {
                    block.Write(index.Packed.Length);
                    block.Write((ushort)0);
                }
                else
                {
                    block.Write(index.Expanded);
                    block.Write(index.BadStoredSize ?? (uint)index.Packed.Length);
                }
            });
        }
        for (int i = 0; i < payloads.Length; i++)
        {
            var asset = payloads[i].Asset;
            var segments = positions[i];
            uint adler = MappedPayload.Adler(asset.Plain);
            if (inlineNames) WriteChunk(table, "Yuzu", chunk => WriteName(chunk, adler, asset.Name));
            WriteChunk(table, "File", chunk =>
            {
                WriteChunk(chunk, "info", info =>
                {
                    info.Write(0x80000000u);
                    info.Write((long)asset.Plain.Length);
                    info.Write((long)segments.Sum(segment => segment.Stored));
                    info.Write((ushort)asset.StoredName.Length);
                    info.Write(Encoding.Unicode.GetBytes(asset.StoredName));
                });
                WriteChunk(chunk, "segm", segm =>
                {
                    foreach (var segment in segments)
                    {
                        segm.Write(segment.Packed ? 1u : 0u);
                        segm.Write(segment.Start);
                        segm.Write((long)segment.Size);
                        segm.Write((long)segment.Stored);
                    }
                });
                WriteChunk(chunk, "adlr", checksum => checksum.Write(adler));
            });
        }

        long indexPosition = file.Position;
        byte[] unpacked = directory.ToArray();
        byte[] compressed = Zlib(unpacked);
        writer.Write((byte)1);
        writer.Write((long)compressed.Length);
        writer.Write((long)unpacked.Length);
        writer.Write(compressed);
        file.Position = 11;
        writer.Write(indexPosition);
        return path;
    }

    private static void WriteName(BinaryWriter writer, uint adler, string name)
    {
        writer.Write(adler);
        writer.Write((ushort)name.Length);
        writer.Write(Encoding.Unicode.GetBytes(name));
    }

    private static void WriteChunk(BinaryWriter writer, string tag, Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using (var body = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true)) write(body);
        writer.Write(Encoding.ASCII.GetBytes(tag));
        writer.Write(stream.Length);
        writer.Write(stream.GetBuffer().AsSpan(0, (int)stream.Length));
    }

    private static byte[] Zlib(byte[] raw)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZLibStream(stream, CompressionLevel.Fastest, leaveOpen: true)) zip.Write(raw);
        return stream.ToArray();
    }

    private static void VerifyFixture(string path, Xp3CxCatalog.Snapshot catalog, FixtureAsset[] files, Xp3ModernKind kind)
    {
        var report = Xp3Archive.Inspect(path, 0, catalog);
        Require(report.Protection is { Status: "profile-verified", VerifiedProfile: { } label } &&
            label.Contains(kind + "（", StringComparison.Ordinal) && report.DirectoryEntries == files.Length &&
            report.Verified == report.Sampled && report.Verified > 0, report.Warning);
        var warnings = new List<string>();
        var rejects = new List<string>();
        var recovered = Xp3Archive.Read(path, 0, warnings, default, (_, name, reason) => rejects.Add($"{name}: {reason}"),
            catalog).ToArray();
        Require(rejects.Count == 0 && recovered.Length == files.Length &&
            recovered.Zip(files).All(pair => pair.First.Name == pair.Second.Name &&
                pair.First.Decoded is { } data && pair.Second.Plain.AsSpan().SequenceEqual(data)),
            "Recovered names, file counts or payload bytes disagree with the fixture. " + string.Join(" | ", rejects));
    }
}

using System.IO;
using System.Text.Json;
using BlueBox.Core;

internal static partial class Task068Xp3Tests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "task068")).FullName;
        Catalogue("BLUEBOX_TEST_GARBRO2_V148", 464);
        Catalogue("BLUEBOX_TEST_GARBRO_V148", 494);
        Task068StatelessVectors.Run(test);
        Task068ParameterizedVectors.Run(test);
        Task068CompanionVectors.Run(test);
        TestArchives(directory, test);
        TestArchiveBoundaries(directory, test);

        void Catalogue(string environment, int total)
        {
            if (Environment.GetEnvironmentVariable(environment) is not { Length: > 0 } file) return;
            test($"TASK-068 {environment} accounts for every XP3 KnownSchemes row", () =>
            {
                var imported = Xp3CxGarbroProfiles.Read(File.ReadAllBytes(file), default);
                Require(imported.SourceRows == total && imported.SourceClasses == 51 && imported.UnknownRows == 0 &&
                    imported.Profiles.Count == total - 29 && imported.Rejected == 29,
                    $"Found {imported.Profiles.Count} usable + {imported.Rejected} rejected records, expected {total}.");
                string destination = Directory.CreateDirectory(Path.Combine(directory, environment)).FullName;
                File.Copy(file, Path.Combine(destination, "Formats.dat"));
                var merged = Xp3CxCatalog.Load(destination);
                Require(merged.Diagnostics.All(message => !message.Contains("上限", StringComparison.Ordinal)) &&
                    Xp3CxCatalog.MaxExternalProfiles == 1024, "The compact catalog clipped known records.");
                if (total == 464)
                {
                    var stock = Xp3ClassicProfile.Catalog.Value.Where(profile => profile.Kind != Xp3ClassicKind.CzCrypt).ToArray();
                    var classics = imported.Profiles.OfType<Xp3ClassicProfile>().ToArray();
                    Require(stock.Length == 80 && stock.SelectMany(profile => profile.Parameters.Titles).Count() == 303 &&
                        stock.Select(profile => profile.Fingerprint).ToHashSet(StringComparer.Ordinal)
                            .SetEquals(classics.Select(profile => profile.Fingerprint)),
                        "The embedded classic catalog differs from the public reference.");
                }
            });
        }
    }

    private static void TestArchiveBoundaries(string directory, Action<string, Action> test)
    {
        test("TASK-068 built-in stateless, single-byte and parameter profiles open without external data", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "builtin")).FullName;
            var catalog = Xp3CxCatalog.Load(Path.Combine(folder, "no-external-profiles"));
            foreach (var kind in new[] { Xp3ClassicKind.FlyingShineCrypt, Xp3ClassicKind.HashCrypt, Xp3ClassicKind.AkabeiCrypt })
            {
                var profile = catalog.Profiles.OfType<Xp3ClassicProfile>().First(candidate => candidate.Kind == kind);
                var assets = MakeEntries(folder, profile);
                VerifyArchive(WriteArchive(folder, kind + ".xp3", assets), catalog, profile, assets);
            }
        });

        test("TASK-068 external JSON loads classic records and rejects an incomplete or unsafe variant", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "json")).FullName;
            var rows = new[] { Parameters(Xp3ClassicKind.XorHashCrypt), Parameters(Xp3ClassicKind.CroixCrypt),
                Parameters(Xp3ClassicKind.GensouCrypt),
                Parameters(Xp3ClassicKind.GensouCrypt) with { Key2 = [1, 2] },
                Parameters(Xp3ClassicKind.PureMoreCrypt) with { FileListName = "../escape.lst" } };
            File.WriteAllBytes(Path.Combine(folder, "Xp3Cx.user.json"),
                JsonSerializer.SerializeToUtf8Bytes(rows, Xp3ClassicProfile.JsonOptions));
            var observed = Xp3CxCatalog.Load(folder);
            Require(observed.Diagnostics is [var warning] && warning.Contains("跳过 2 条", StringComparison.Ordinal),
                string.Join(" | ", observed.Diagnostics));
            foreach (var row in rows.Take(3))
            {
                var profile = observed.Profiles.OfType<Xp3ClassicProfile>().Single(candidate => candidate.Kind == row.Kind);
                var assets = MakeEntries(folder, profile);
                // The external catalog must supply the chosen transform, including through the normal vote.
                VerifyArchive(WriteArchive(folder, row.Kind + ".xp3", assets), observed, profile, assets);
            }
        });

        test("TASK-068 lower-priority byte masks cannot take a verified Akabei profile", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "priority")).FullName;
            var akabei = Profile(Parameters(Xp3ClassicKind.AkabeiCrypt));
            var xor = Profile(Parameters(Xp3ClassicKind.XorCrypt));
            var assets = MakeEntries(folder, akabei);
            var extra = EncryptFixture(xor, "visual/foreign.png", Task024ProjectTests.Picture(86));
            assets = [extra, .. assets];
            VerifyArchive(WriteArchive(folder, "mixed.xp3", assets), MakeCatalog(xor, akabei), akabei, assets);
            var wrong = Profile(akabei.Parameters with { Seed = akabei.Parameters.Seed ^ 0x544f3449u });
            var wrongOnly = MakeCatalog(xor, wrong);
            var report = Xp3Archive.Inspect(WriteArchive(folder, "wrong.xp3", assets), 0, wrongOnly);
            Require(report.Protection is { Status: "profile-unverified" } && wrongOnly.Prefer(folder, 0) == null,
                "A single structurally valid byte-XOR entry or a wrong seed gained archive-wide verification.");
        });

        test("TASK-068 Cx votes take priority over single-byte fallback on independently verified records", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "cx-priority")).FullName;
            var cx = Xp3CxProfile.Catalog.Value.First();
            var xor = Profile(Parameters(Xp3ClassicKind.XorCrypt));
            FixtureEntry[] assets = [
                EncryptFixture(xor, "visual/third.png", Task024ProjectTests.Picture(86)),
                EncryptFixture(cx, "visual/cx.png", Task024ProjectTests.Picture(94)),
                EncryptFixture(cx, "visual/next.png", Task024ProjectTests.Picture(52)),
                EncryptFixture(cx, "script/cx.ks", Script("Cx script sample.", 36), packed: true)
            ];
            VerifyArchive(WriteArchive(folder, "mixed-cx.xp3", assets), MakeCatalog(xor, cx), cx, assets);
        });

        test("TASK-068 stale classic directory cache is independently revalidated", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "mru")).FullName;
            var initial = Profile(Parameters(Xp3ClassicKind.AkabeiCrypt));
            var next = Profile(initial.Parameters with { Seed = 0x40ac7169, Titles = ["independent seed"] });
            var catalog = MakeCatalog(next, initial);
            foreach (var profile in new[] { initial, next })
            {
                var assets = MakeEntries(folder, profile);
                VerifyArchive(WriteArchive(folder, profile == initial ? "first.xp3" : "second.xp3", assets), catalog, profile, assets);
                Require(ReferenceEquals(catalog.Prefer(folder, 0), profile), "The directory cache kept a disproved profile.");
            }
        });

        test("TASK-068 an unproven ciphertext-checksummed PNG remains unavailable", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "cipher-adler")).FullName;
            var profile = Profile(Parameters(Xp3ClassicKind.FateCrypt));
            var asset = EncryptFixture(profile, "visual/cipher.png", Task024ProjectTests.Picture(91));
            string path = WriteArchive(folder, "one.xp3", [asset]);
            var catalog = MakeCatalog(profile);
            var report = Xp3Archive.Inspect(path, 0, catalog);
            Require(report.Protection is { Status: "profile-unverified" } && report.Verified == 0 &&
                !Xp3Archive.Read(path, 0, [], default, profiles: catalog).Any(),
                "Raw ciphertext Adler32 alone accepted a corrupt PNG.");
        });

        test("TASK-068 matching opaque Adler values cannot promote a broad byte profile", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "opaque-votes")).FullName;
            var profile = Profile(Parameters(Xp3ClassicKind.XorCrypt));
            var entries = Enumerable.Range(1, 3).Select(i =>
                EncryptFixture(profile, $"opaque/{i}.bin", Enumerable.Repeat((byte)i, 500 + i).ToArray())).ToArray();
            string path = WriteArchive(folder, "opaque.xp3", entries);
            var catalog = MakeCatalog(profile);
            var report = Xp3Archive.Inspect(path, 0, catalog);
            Require(report.Protection is { Status: "profile-unverified" } && report.Verified == 0 &&
                !Xp3Archive.Read(path, 0, [], default, profiles: catalog).Any(), report.Warning);
        });

        test("TASK-068 a cZLIB entry can verify independently of the XP3 protection flag", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "clear-wrapper")).FullName;
            byte[] script = Script("Wrapped script has its own evidence.", 28);
            byte[] wrapped = Task068StatelessVectors.WrapCz(script);
            string path = WriteArchive(folder, "script.xp3",
                [new("script/main.ks", script, wrapped, MappedPayload.Adler(wrapped), Protected: false)]);
            var result = Xp3Archive.Read(path, 0, [], default).Single();
            Require(result.Decoder == "XP3 cZLIB 条目滤镜" && ReadDecoded(result).AsSpan().SequenceEqual(script),
                "The independent cZLIB entry filter was skipped.");
        });

        test("TASK-068 equivalent default-threshold profiles recover bytes without claiming a unique variant", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "equivalent-default")).FullName;
            var chain = Profile(Parameters(Xp3ClassicKind.ChainReactionCrypt));
            var hachukano = Profile(Parameters(Xp3ClassicKind.HachukanoCrypt));
            var entries = MakeEntries(folder, chain, writeCompanion: false);
            string path = WriteArchive(folder, "default.xp3", entries);
            var catalog = MakeCatalog(hachukano, chain);
            var report = Xp3Archive.Inspect(path, 0, catalog);
            Require(report.Protection is { Status: "profile-verified", VerifiedProfile: { } label } &&
                label.Contains("ChainReactionCrypt/HachukanoCrypt", StringComparison.Ordinal), report.Warning);
            var recovered = Xp3Archive.Read(path, 0, [], default, profiles: catalog).ToArray();
            Require(recovered.Length == entries.Length &&
                recovered.Zip(entries).All(pair => ReadDecoded(pair.First).AsSpan().SequenceEqual(pair.Second.Readable)),
                "The documented equivalent defaults made the archive unreadable.");
        });

        test("TASK-068 repeated Adler aliases leave room for the next independent proof", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "aliases")).FullName;
            var cx = Xp3CxProfile.Catalog.Value.First();
            byte[] same = Task024ProjectTests.Picture(45);
            var aliases = Enumerable.Range(0, 17)
                .Select(i => EncryptFixture(cx, $"visual/alias-{i:D2}.png", same)).ToArray();
            var distinct = EncryptFixture(cx, "visual/last.png", Task024ProjectTests.Picture(174));
            string path = WriteArchive(folder, "aliases.xp3", [.. aliases, distinct]);
            var report = Xp3Archive.Inspect(path, 0, MakeCatalog(cx));
            Require(report.Protection is { Status: "profile-verified", MatchingSamples: 2 } && report.DirectoryEntries == 18,
                report.Warning);
        });

        test("TASK-068 eight large PCM entries still reach Akabei in a cold full-catalog scan", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "large-cold")).FullName;
            var catalog = Xp3CxCatalog.Load(Path.Combine(folder, "no-external"));
            var profile = catalog.Profiles.OfType<Xp3ClassicProfile>().First(item => item.Kind == Xp3ClassicKind.AkabeiCrypt);
            var inputs = Enumerable.Range(1, 8)
                .Select(i => EncryptFixture(profile, $"audio/clip-{i:D2}.wav", Wave(4 * 1024 * 1024, (short)i))).ToArray();
            string path = WriteArchive(folder, "large.xp3", inputs);
            var report = Xp3Archive.Inspect(path, 0, catalog);
            Require(report.Protection?.VerifiedProfile == profile.Label && report.Verified == 8, report.Warning);
        });

        test("TASK-068 ciphertext-Adler protection verifies BOM text and preserves expected output", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "cipher-text")).FullName;
            var profile = Profile(Parameters(Xp3ClassicKind.FateCrypt));
            FixtureEntry[] entries = [
                EncryptFixture(profile, "script/one.txt", Script("The first text sample.", 5)),
                EncryptFixture(profile, "script/two.asd", Script("The second text sample.", 11), packed: true),
                EncryptFixture(profile, "script/three.ini", Script("The third text sample.", 9))
            ];
            VerifyArchive(WriteArchive(folder, "scripts.xp3", entries), MakeCatalog(profile), profile, entries);
        });

        test("TASK-068 ordinary short UTF-16 names take priority over coincidental binary-name hashes", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "literal-unicode")).FullName;
            const string name = "ABC\u4670\u01C4";
            byte[] value = "Plain bytes under a legal XP3 name."u8.ToArray();
            string path = WriteArchive(folder, "ordinary.xp3", [new(name, value, value, MappedPayload.Adler(value), Protected: false)]);
            var result = Xp3Archive.Read(path, 0, [], default).Single();
            Require(result.Name == name && ReadDecoded(result).AsSpan().SequenceEqual(value), "The conventional name was lost.");
        });

        test("TASK-068 Rhapsody reads additional extensions with a matching companion hash", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "rhapsody-names")).FullName;
            var profile = Profile(Parameters(Xp3ClassicKind.RhapsodyCrypt));
            const string name = "tables/extra.csv";
            var baseEntries = MakeEntries(folder, profile);
            var additional = EncryptFixture(profile, name, "column,value\nalpha,beta\n"u8.ToArray());
            File.AppendAllLines(Path.Combine(folder, profile.Parameters.FileListName!), [name]);
            FixtureEntry[] entries = [.. baseEntries, additional with { NameField = RhapsodyField(name) }];
            VerifyArchive(WriteArchive(folder, "named.xp3", entries), MakeCatalog(profile), profile, entries);
        });

        test("TASK-068 an unsafe PureMore mapped name cannot vote or replace the original name", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "reserved-names")).FullName;
            var profile = Profile(Parameters(Xp3ClassicKind.PureMoreCrypt));
            string[] names = ["CON.tlg", "AUX.tlg"];
            File.WriteAllLines(Path.Combine(folder, profile.Parameters.FileListName!), names);
            var entries = names.Select((name, n) =>
            {
                var bytes = Tlg(21 + n);
                var encoded = Xp3ClassicCompanions.PureMoreName(profile.Parameters, name);
                return new FixtureEntry(encoded, bytes, bytes, MappedPayload.Adler(bytes), Protected: false);
            }).ToArray();
            string path = WriteArchive(folder, "opaque.xp3", entries);
            var catalog = MakeCatalog(profile);
            var probe = Xp3Archive.Inspect(path, 0, catalog);
            Require(probe.Protection == null && probe.DirectoryEntries == 2 && probe.MappedEntries == 0, probe.Warning);
            Require(Xp3Archive.Read(path, 0, [], default, profiles: catalog).Select(entry => entry.Name)
                .SequenceEqual(entries.Select(entry => entry.Name)), "An invalid auxiliary name replaced a safe stored name.");
        });

        test("TASK-068 an embedded threshold table is decoded with the default limits before use", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "embedded")).FullName;
            var profile = Profile(Parameters(Xp3ClassicKind.ChainReactionCrypt));
            var assets = MakeEntries(folder, profile, embedCompanion: true);
            VerifyArchive(WriteArchive(folder, "embedded.xp3", assets), MakeCatalog(profile), profile, assets);
        });

        test("TASK-068 threshold archives keep the same verified default when the table is missing, invalid, or oversized", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "threshold-fallback")).FullName;
            var profile = Profile(Parameters(Xp3ClassicKind.ChainReactionCrypt));
            var assets = MakeEntries(folder, profile, writeCompanion: false);
            string path = WriteArchive(folder, "default.xp3", assets);
            string list = Path.Combine(folder, profile.Parameters.ListBin!);
            VerifyArchive(path, MakeCatalog(profile), profile, assets);
            File.WriteAllBytes(list, new byte[165]);
            VerifyArchive(path, MakeCatalog(profile), profile, assets);
            using (FileStream input = File.Create(list)) input.SetLength(Xp3ClassicCompanions.MaxBytes + 1L);
            VerifyArchive(path, MakeCatalog(profile), profile, assets);
        });

        test("TASK-068 PureMore sidecars reached through a reparse point are ignored", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "reparse")).FullName;
            string target = Directory.CreateDirectory(Path.Combine(folder, "source")).FullName;
            string link = Path.Combine(folder, "junction");
            var profile = Profile(Parameters(Xp3ClassicKind.PureMoreCrypt));
            var entries = MakeEntries(target, profile);
            string direct = WriteArchive(target, "data.xp3", entries);
            VerifyArchive(direct, MakeCatalog(profile), profile, entries);
            try
            {
                if (OperatingSystem.IsWindows()) Task045EngineUpdateHardeningTests.CreateJunction(link, target);
                else Directory.CreateSymbolicLink(link, target);
                Require((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, "Fixture lacks its reparse point.");
                string viaLink = Path.Combine(link, "data.xp3");
                var catalog = MakeCatalog(profile);
                var report = Xp3Archive.Inspect(viaLink, 0, catalog);
                var recovered = Xp3Archive.Read(viaLink, 0, [], default, profiles: catalog).ToArray();
                Require(report.MappedEntries == 0 && report.Protection is null &&
                    recovered.Select(entry => entry.Name).SequenceEqual(entries.Select(entry => entry.Name)),
                    "Reading an archive through a link also followed its sidecar.");
            }
            finally
            {
                if (Directory.Exists(link)) Directory.Delete(link);
            }
        });
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}

using System.IO;
using System.IO.Compression;
using System.Text;
using BlueBox.Core;

internal static partial class Task068Xp3Tests
{
    private sealed record FixtureEntry(string Name, byte[] Readable, byte[] Stored, uint Hash,
        bool Protected = true, bool Packed = false, byte[]? NameField = null);

    private static readonly Xp3ClassicKind[] CompanionKinds = [
        Xp3ClassicKind.ChainReactionCrypt, Xp3ClassicKind.ChocolatCrypt, Xp3ClassicKind.HachukanoCrypt,
        Xp3ClassicKind.XanaduCrypt, Xp3ClassicKind.SisMikoCrypt, Xp3ClassicKind.PureMoreCrypt, Xp3ClassicKind.RhapsodyCrypt
    ];
    private static readonly Xp3ClassicKind[] BroadDefaults = [
        Xp3ClassicKind.HashCrypt, Xp3ClassicKind.HybridCrypt, Xp3ClassicKind.FestivalCrypt
    ];

    private static void TestArchives(string root, Action<string, Action> test)
    {
        var kinds = Task068StatelessVectors.Kinds.Concat(BroadDefaults).Concat(CompanionKinds)
            .Concat(Enum.GetValues<Xp3ClassicKind>().Where(Xp3ClassicProfile.IsParameterized)).ToArray();
        Require(kinds.Length == 45 && kinds.Distinct().Count() == 45, "One of the classic fixture routes is missing.");
        foreach (var kind in kinds)
            test($"TASK-068 {kind} XP3 normal inspect and read recover exact payloads", () =>
            {
                string folder = Directory.CreateDirectory(Path.Combine(root, kind.ToString())).FullName;
                var parameters = Parameters(kind);
                var profile = Profile(parameters);
                FixtureEntry[] entries = MakeEntries(folder, profile);
                string archive = WriteArchive(folder, "data.xp3", entries);
                VerifyArchive(archive, MakeCatalog(profile), profile, entries);
            });
    }

    private static Xp3ClassicParameters Parameters(Xp3ClassicKind kind) => new()
    {
        Kind = kind,
        Titles = ["TASK-068 synthetic parameters"],
        Key = kind is Xp3ClassicKind.XorCrypt or Xp3ClassicKind.XorHashCrypt or Xp3ClassicKind.StripeCrypt ? (byte)0x91 : null,
        Seed = kind is Xp3ClassicKind.AkabeiCrypt or Xp3ClassicKind.MadoCrypt ? 0x918a419cu : null,
        Mask = kind == Xp3ClassicKind.SmxCrypt ? 5 : null,
        KeySeq = kind == Xp3ClassicKind.SmxCrypt ? [3, 1, 9, 17, 8, 13, 6] : null,
        KeyXor = kind == Xp3ClassicKind.SmileCrypt ? 0xf0678912u : null,
        FirstXor = kind == Xp3ClassicKind.SmileCrypt ? (byte)0x56 : null,
        ZeroXor = kind == Xp3ClassicKind.SmileCrypt ? (byte)0x89 : null,
        HashTable = kind == Xp3ClassicKind.PuCaCrypt ? [1, 2] : null,
        KeyTable = kind == Xp3ClassicKind.PuCaCrypt ? [3, 4] : null,
        Key1 = kind == Xp3ClassicKind.GensouCrypt ? Enumerable.Range(0, 16).Select(i => (byte)(i * 9)).ToArray() : null,
        Key2 = kind == Xp3ClassicKind.GensouCrypt ? Enumerable.Range(1, 8192).Select(i => (uint)i * 0x89123457).ToArray() : null,
        NinkiKey1 = kind == Xp3ClassicKind.NinkiSeiyuuCrypt ? 1UL : null,
        NinkiKey2 = kind == Xp3ClassicKind.NinkiSeiyuuCrypt ? 2UL : null,
        NinkiKey3 = kind == Xp3ClassicKind.NinkiSeiyuuCrypt ? 3UL : null,
        Table2 = kind == Xp3ClassicKind.NinkiSeiyuuCrypt ? Enumerable.Range(0, 64).Select(i => (byte)(i * 11)).ToArray() : null,
        Table3 = kind == Xp3ClassicKind.NinkiSeiyuuCrypt ? Enumerable.Range(0, 64).Select(i => (byte)(i * 9)).ToArray() : null,
        SignatureDataChecksum = kind == Xp3ClassicKind.CroixCrypt ? 0x6c04b9ab66ef2ef0UL : null,
        ListBin = kind is >= Xp3ClassicKind.ChainReactionCrypt and <= Xp3ClassicKind.SisMikoCrypt ? "table.lst" : null,
        FileListName = kind is Xp3ClassicKind.PureMoreCrypt or Xp3ClassicKind.RhapsodyCrypt ? "names.lst" : null,
        CharMap = kind == Xp3ClassicKind.PureMoreCrypt ? new string(Enumerable.Range(0x4e00, 256).Select(i => (char)i).ToArray()) : null,
        LayerNameSuffix = kind == Xp3ClassicKind.PureMoreCrypt ? "_layers" : null
    };

    private static Xp3ClassicProfile Profile(Xp3ClassicParameters profile) =>
        Xp3ClassicProfile.Create(profile) ?? throw new InvalidDataException($"Invalid fixture parameters for {profile.Kind}.");

    private static Xp3CxCatalog.Snapshot MakeCatalog(params IXp3PayloadProfile[] profiles) => new(profiles, []);

    private static FixtureEntry[] MakeEntries(string folder, Xp3ClassicProfile profile, bool writeCompanion = true,
        bool embedCompanion = false)
    {
        (string Name, byte[] Bytes)[] inputs = [
            ("visual/cover.png", Task024ProjectTests.Picture(43)),
            ("visual/frame.png", Task024ProjectTests.Picture(179)),
            ("script/scene.ks", Script("Fixture dialogue with a distinct message.", 42))
        ];
        var result = new List<FixtureEntry>();
        var parameters = profile.Parameters;
        if (profile.Kind == Xp3ClassicKind.PureMoreCrypt)
        {
            string[] names = ["visual/cover.tlg", "visual/frame.tlg,cg", "visual/button.tlg"];
            File.WriteAllLines(Path.Combine(folder, parameters.FileListName!), names, new UTF8Encoding(false));
            return names.Select((name, index) =>
            {
                byte[] tlg = Tlg(index + 2);
                string storedName = Xp3ClassicCompanions.PureMoreName(parameters, name);
                return new FixtureEntry(storedName, tlg, tlg, MappedPayload.Adler(tlg), Protected: false);
            }).ToArray();
        }
        if (profile.Kind == Xp3ClassicKind.RhapsodyCrypt && writeCompanion)
            File.WriteAllLines(Path.Combine(folder, parameters.FileListName!), inputs.Select(input => input.Name), new UTF8Encoding(false));
        if (parameters.ListBin is { } list && writeCompanion)
        {
            uint mode = profile.Kind == Xp3ClassicKind.ChainReactionCrypt ? 130u : 2u;
            var text = string.Join("\r\n", inputs.Select(item => $"0x{MappedPayload.Adler(item.Bytes):X8},0x{mode:X8}"));
            byte[] table = Encoding.UTF8.GetBytes("\"\r\n" + text + "\r\n");
            if (embedCompanion)
                result.Add(EncryptFixture(profile, list, table));
            else File.WriteAllBytes(Path.Combine(folder, list), table);
            var bound = Xp3ClassicCompanions.Bind(parameters, (_, _) => table, (_, _) => null);
            Require(bound.HasCompanion, "Test fixture did not load its threshold table.");
            profile = profile.WithCompanion(bound);
        }
        foreach (var (name, data) in inputs)
        {
            var entry = EncryptFixture(profile, name, data, packed: name.EndsWith(".ks", StringComparison.Ordinal));
            if (profile.Kind == Xp3ClassicKind.RhapsodyCrypt)
                entry = entry with { NameField = RhapsodyField(name) };
            result.Add(entry);
        }
        return result.ToArray();
    }

    private static FixtureEntry EncryptFixture(IXp3PayloadProfile profile, string name, byte[] bytes, bool packed = false)
    {
        var classic = profile as Xp3ClassicProfile;
        byte[] outer = classic?.HasEntryFilter == true ? Task068StatelessVectors.WrapCz(bytes, compressed: packed) : bytes;
        uint hash = MappedPayload.Adler(outer);
        byte[] stored;
        if (classic != null && Task068StatelessVectors.Kinds.Contains(classic.Kind))
            stored = Task068StatelessVectors.Encrypt(classic.Kind, name, outer, hash);
        else
        {
            stored = (byte[])outer.Clone();
            if (classic?.Kind is Xp3ClassicKind.StripeCrypt or Xp3ClassicKind.NinkiSeiyuuCrypt or Xp3ClassicKind.CroixCrypt)
                Task068ParameterizedVectors.Encrypt(classic.Parameters, hash, stored);
            else profile.Decrypt(stored, new(name, name, hash, stored.Length, 19, Protected: true), default);
        }
        return new(name, bytes, stored, classic?.HashAfterCrypt == true ? MappedPayload.Adler(stored) : hash, Packed: packed);
    }

    private static byte[] Script(string line, int count) => Encoding.UTF8.GetBytes(
        "\uFEFF*start\n" + string.Concat(Enumerable.Repeat(line + "[p]\n", count)));

    private static byte[] RhapsodyField(string name)
    {
        using var binary = new MemoryStream();
        using var fields = new BinaryWriter(binary);
        const uint nameKey = 0xcd01a35f;
        fields.Write(nameKey);
        fields.Write(nameKey ^ Xp3ClassicCompanions.NameHash(name));
        fields.Write(nameKey ^ Xp3ClassicCompanions.NameHash(Path.GetExtension(name)));
        return binary.ToArray();
    }

    private static byte[] Wave(int length, short sample)
    {
        byte[] bytes = new byte[length];
        using var data = new MemoryStream(bytes);
        using var writer = new BinaryWriter(data);
        writer.Write("RIFF"u8);
        writer.Write(length - 8);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((ushort)1);
        writer.Write((ushort)1);
        writer.Write(22050);
        writer.Write(44100);
        writer.Write((ushort)2);
        writer.Write((ushort)16);
        writer.Write("data"u8);
        writer.Write(length - 44);
        writer.Write(sample);
        return bytes;
    }

    private static byte[] Tlg(int sample) =>
        [.. "TLG5.0\0raw\x1a"u8, 3, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 18, 0, 0, 0,
            1, 1, 0, 0, 0, (byte)sample, 1, 1, 0, 0, 0, 2, 1, 1, 0, 0, 0, 3];

    private static string WriteArchive(string folder, string name, IReadOnlyList<FixtureEntry> entries)
    {
        string path = Path.Combine(folder, name);
        using var file = File.Create(path);
        using var writer = new BinaryWriter(file);
        writer.Write(new byte[] { 0x58, 0x50, 0x33, 13, 10, 32, 10, 26, 0x8b, 0x67, 1 });
        writer.Write(0L);
        using var index = new MemoryStream();
        using var directory = new BinaryWriter(index);
        foreach (var entry in entries)
        {
            long address = file.Position;
            if (entry.Packed)
            {
                using var zlib = new ZLibStream(file, CompressionLevel.Fastest, leaveOpen: true);
                zlib.Write(entry.Stored);
            }
            else writer.Write(entry.Stored);
            long size = file.Position - address;
            Chunk(directory, "File", member =>
            {
                Chunk(member, "info", info =>
                {
                    info.Write(entry.Protected ? 0x80000000u : 0u);
                    info.Write((long)entry.Stored.Length);
                    info.Write(size);
                    if (entry.NameField is { } binary) info.Write(binary);
                    else
                    {
                        info.Write((ushort)entry.Name.Length);
                        info.Write(Encoding.Unicode.GetBytes(entry.Name));
                    }
                });
                Chunk(member, "segm", segm =>
                {
                    segm.Write(entry.Packed ? 1u : 0u);
                    segm.Write(address);
                    segm.Write((long)entry.Stored.Length);
                    segm.Write(size);
                });
                Chunk(member, "adlr", adlr => adlr.Write(entry.Hash));
            });
        }
        long indexPosition = file.Position;
        writer.Write((byte)0);
        writer.Write(index.Length);
        writer.Write(index.GetBuffer().AsSpan(0, checked((int)index.Length)));
        file.Position = 11;
        writer.Write(indexPosition);
        return path;

        static void Chunk(BinaryWriter output, string tag, Action<BinaryWriter> fill)
        {
            using var bytes = new MemoryStream();
            using var writer = new BinaryWriter(bytes);
            fill(writer);
            output.Write(Encoding.ASCII.GetBytes(tag));
            output.Write(bytes.Length);
            output.Write(bytes.GetBuffer().AsSpan(0, checked((int)bytes.Length)));
        }
    }

    private static void VerifyArchive(string path, Xp3CxCatalog.Snapshot catalog, IXp3PayloadProfile profile, FixtureEntry[] entries)
    {
        var inspected = Xp3Archive.Inspect(path, 0, catalog);
        Require(inspected.Protection is { Status: "profile-verified" } protection && protection.VerifiedProfile == profile.Label &&
            inspected.DirectoryEntries == entries.Length && inspected.Verified == entries.Length, inspected.Warning);
        var warnings = new List<string>();
        var rejected = new List<string>();
        var decoded = Xp3Archive.Read(path, 0, warnings, default, (_, name, why) => rejected.Add(name + " " + why), catalog).ToArray();
        Require(decoded.Length == entries.Length && rejected.Count == 0, string.Join(" | ", warnings.Concat(rejected)));
        for (int i = 0; i < entries.Length; i++)
        {
            string expected = profile is Xp3ClassicProfile { Kind: Xp3ClassicKind.PureMoreCrypt }
                ? new[] { "visual/cover.tlg", "visual/frame.tlg", "visual/button.tlg" }[i] : entries[i].Name;
            Require(decoded[i].Name == expected && ReadDecoded(decoded[i]).AsSpan().SequenceEqual(entries[i].Readable),
                $"{profile.Label} failed to restore {expected}. Actual: {decoded[i].Name}");
        }
    }

    private static byte[] ReadDecoded(ResourceSlice slice)
    {
        if (slice.Decoded is { } data) return data;
        using var input = File.OpenRead(slice.Source);
        input.Position = slice.Offset;
        var bytes = new byte[checked((int)slice.Length)];
        input.ReadExactly(bytes);
        return bytes;
    }
}

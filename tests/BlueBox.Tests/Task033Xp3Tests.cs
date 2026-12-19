using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using BlueBox.Core;

internal static class Task033Xp3Tests
{
    private const string KiriKiri = "GameRes.Formats.KiriKiri.";
    private sealed record Member(string Name, byte[] Clear, byte[] Stored);
    private readonly record struct Field(string Name, byte Kind, byte Primitive = 0);

    internal static void Run(string root, Action<string, Action> test)
    {
        string folder = Path.Combine(root, "task033-xp3");
        Directory.CreateDirectory(folder);

        test("TASK-033 hnfn 受保护条目使用内置 Cx 配置并还原压缩多段载荷", () =>
        {
            var profile = Xp3CxProfile.Catalog.Value.Single(row => row.Titles[0] == "ATRI -My Dear Moments-");
            Member[] members =
            [
                Protect("assets/a.bin", Bytes(4321, 15), profile),
                Protect("assets/b.bin", Bytes(4567, 27), profile),
            ];
            string path = Archive(folder, "builtin-cx", members);
            var catalog = new Xp3CxCatalog.Snapshot(Xp3NekoProfile.Profiles.Value, []);
            CheckVotes(path, catalog, 2, 2, 0, profile.Label);
            CheckPayloads(path, catalog, profile.Label, members);
        });

        test("TASK-033 常规池哈希不足时补采较短 hnfn 条目并使用内置 Neko 配置", () =>
        {
            var profile = Xp3NekoProfile.Profiles.Value.OfType<Xp3NekoProfile>().First();
            byte[] ordinary = Bytes(4200, 31);
            Member[] members =
            [
                Protect("large.bin", ordinary, profile),
                Protect("large-alias.bin", ordinary, profile),
                Protect("small.bin", Bytes(121, 37), profile),
            ];
            string path = Archive(folder, "builtin-neko-small", members);
            var catalog = new Xp3CxCatalog.Snapshot(Xp3NekoProfile.Profiles.Value, []);
            CheckVotes(path, catalog, 2, 2, 0, profile.Label);
            CheckPayloads(path, catalog, profile.Label, members);
        });

        test("TASK-033 hnfn 受保护条目使用外置 JSON 配置", () =>
        {
            string external = Path.Combine(folder, "json-profile");
            Directory.CreateDirectory(external);
            var profile = NewCxProfile();
            DataJson.Save(Path.Combine(external, "Xp3Cx.user.json"), new[]
            {
                new { profile.Mask, profile.Offset, profile.Leaves, profile.Pairs, profile.Singles, profile.Table, profile.Titles }
            });
            var catalog = Xp3CxCatalog.Load(external);
            Member[] members =
            [
                Protect("mapped/a.bin", Bytes(4333, 43), profile),
                Protect("mapped/b.bin", Bytes(2489, 53), profile),
            ];
            string path = Archive(folder, "json-cx", members);
            CheckVotes(path, catalog, 2, 2, 0, profile.Label);
            CheckPayloads(path, catalog, profile.Label, members);
        });

        test("TASK-033 单保护哈希须有独立的脚本结构证据", () =>
        {
            var profile = NewCxProfile();
            var catalog = new Xp3CxCatalog.Snapshot([profile], []);
            byte[] script = Encoding.Unicode.GetPreamble()
                .Concat(Encoding.Unicode.GetBytes("/* patch */\nfunction onPatchLoaded() { return 1; }\n")).ToArray();
            var patch = Protect("script/patch.tjs", script, profile);
            string path = Archive(folder, "single-script", patch);
            CheckVotes(path, catalog, 1, 1, 0, profile.Label);
            CheckPayloads(path, catalog, profile.Label, patch);

            var blob = Protect("script/opaque.bin", script, profile);
            string unrecognized = Archive(folder, "single-opaque", blob);
            CheckVotes(unrecognized, catalog, 1, 1, 0, null);
            Check(Read(unrecognized, catalog).Length == 0, "未知文件类型没有独立的格式证据。");

            byte[] invalid = "TJS2100\0"u8.ToArray().Concat(Bytes(216, 67)).ToArray();
            string invalidHeader = Archive(folder, "single-bad-header", Protect("script/invalid.tjs", invalid, profile));
            CheckVotes(invalidHeader, catalog, 1, 1, 0, null);
            Check(Read(invalidHeader, catalog).Length == 0, "损坏的 TJS2 头不能证明配置有效。");
        });

        test("TASK-033 多保护哈希封包不能因为只有一条可抽样而使用单票规则", () =>
        {
            var profile = NewCxProfile();
            var catalog = new Xp3CxCatalog.Snapshot([profile], []);
            var page = Protect("voice/patch.ogg", OggPage(83), profile);
            var tiny = Protect("misc/tiny.bin", Bytes(40, 61), profile);
            string path = Archive(folder, "multiple-hashes-one-sample", page, tiny);
            CheckVotes(path, catalog, 1, 1, 0, null);
            Check(Read(path, catalog).All(e => e.Decoder != profile.Label), "第二个哈希不可抽样时仍须达到多票门槛。");
        });

        test("TASK-033 单文件封包保留并列候选拒绝规则", () =>
        {
            var profile = NewCxProfile();
            var alternate = NewCxProfile(profile.Offset + 1, "fixture alternate Cx");
            var catalog = new Xp3CxCatalog.Snapshot([profile, alternate], []);
            var page = Protect("voice/tie.ogg", OggPage(97), profile);
            string path = Archive(folder, "single-tied", page);
            CheckVotes(path, catalog, 1, 1, 1, null);
            Check(Read(path, catalog).All(e => e.Decoder != profile.Label && e.Decoder != alternate.Label),
                "不同配置在一个载荷上得到相同结果时不能确认其中一套。");
        });

        test("TASK-033 单文件 .opus 同时核对 OpusHead 与 Ogg 页面 CRC", () =>
        {
            var profile = Xp3NekoProfile.Profiles.Value.OfType<Xp3NekoProfile>().First();
            var catalog = new Xp3CxCatalog.Snapshot([profile], []);
            byte[] head = new byte[27];
            "OpusHead"u8.CopyTo(head);
            head[8] = 1;
            head[9] = 6;
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(12), 48000);
            new byte[] { 1, 4, 2, 0, 4, 1, 2, 3, 5 }.CopyTo(head, 18);
            byte[] tags = new byte[16];
            "OpusTags"u8.CopyTo(tags);
            var opus = OggPage(head, 0, 2).Concat(OggPage(tags, 1, 0))
                .Concat(OggPage([0xfc, 0xff, 0xfe], 2, 4)).ToArray();
            var valid = Protect("voice/surround.opus", opus, profile);
            string validPath = Archive(folder, "single-opus", valid);
            CheckVotes(validPath, catalog, 1, 1, 0, profile.Label);
            CheckPayloads(validPath, catalog, profile.Label, valid);

            string wrongCodec = Archive(folder, "single-opus-wrong-codec",
                Protect("voice/unknown.opus", OggPage(109), profile));
            CheckVotes(wrongCodec, catalog, 1, 1, 0, null);
            opus[^1] ^= 1;
            string damaged = Archive(folder, "single-opus-bad-crc", Protect("voice/broken.opus", opus, profile));
            CheckVotes(damaged, catalog, 1, 1, 0, null);
        });

        test("TASK-033 映射载荷的格式校验用于投票与逐条解码", () =>
        {
            var profile = Xp3NekoProfile.Profiles.Value.OfType<Xp3NekoProfile>().First();
            var catalog = new Xp3CxCatalog.Snapshot([profile], []);
            var first = Protect("first.bin", Bytes(186, 67), profile);
            var second = Protect("second.bin", Bytes(212, 71), profile);
            byte[] broken = OggPage(89);
            broken[^1] ^= 0x40;
            var invalid = Protect("voice/incomplete.ogg", broken, profile);
            string one = Archive(folder, "media-votes", first, invalid);
            CheckVotes(one, catalog, 2, 1, 0, null);

            string two = Archive(folder, "media-decode", first, second, invalid);
            CheckVotes(two, catalog, 3, 2, 0, profile.Label);
            CheckPayloads(two, catalog, profile.Label, first, second);
        });

        test("TASK-033 XP3 的已知配置核验 PNG 后的最短 8 字节对齐零填充", () =>
        {
            var profile = Xp3NekoProfile.Profiles.Value.OfType<Xp3NekoProfile>().First();
            var catalog = new Xp3CxCatalog.Snapshot([profile], []);
            byte[] png = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
            byte[] aligned = [.. png, .. new byte[4]];
            byte[] nonzero = (byte[])aligned.Clone();
            nonzero[^1] = 1;
            byte[] badCrc = (byte[])aligned.Clone();
            badCrc[png.Length - 1] ^= 1;
            var first = Protect("first.bin", Bytes(4201, 159), profile);
            var second = Protect("second.bin", Bytes(4203, 161), profile);
            var valid = Protect("image/aligned.png", aligned, profile);
            string path = Archive(folder, "png-alignment", first, second, valid,
                Protect("image/nonzero-tail.png", nonzero, profile),
                Protect("image/under-aligned.png", aligned[..^1], profile),
                Protect("image/extra-zero-block.png", [.. aligned, .. new byte[8]], profile),
                Protect("image/bad-crc.png", badCrc, profile));

            CheckVotes(path, catalog, 7, 3, 0, profile.Label);
            CheckPayloads(path, catalog, profile.Label, first, second, valid);
            Check(!MappedPngRepair.Validate(aligned, default),
                "普通 PNG 验证应继续要求 IEND 结束数据流。");

            string single = Archive(folder, "single-png-alignment", valid);
            CheckVotes(single, catalog, 1, 1, 0, profile.Label);
            CheckPayloads(single, catalog, profile.Label, valid);

            byte[] masked = aligned.Select(value => (byte)(value ^ 0x6e)).ToArray();
            string unkeyed = Archive(folder, "unkeyed-png-alignment", new Member("image/unkeyed.png", aligned, masked));
            Check(Read(unkeyed, new([], [])).Length == 0, "PNG 头推断的恢复路径仍须执行严格的 PNG 结束边界。");
        });

        test("TASK-033 通用配置与 Cx 204/2F9、分段格式校验可在同一封包内使用", () =>
        {
            var profile = NewCxProfile();
            var catalog = new Xp3CxCatalog.Snapshot([profile], []);
            Member[] governed = Enumerable.Range(0, 2)
                .Select(i => Protect($"governed-{i}.bin", Bytes(800 + i, 77 + i), profile)).ToArray();
            byte[] clear = new byte[65521];
            Array.Fill(clear, (byte)255, 0, 247);
            clear[32506] = 22;
            byte[] stored = clear.Select((b, i) => (byte)(b ^ (i < 1273 ? 1 : 0x43))).ToArray();
            stored[0x84ea] ^= 0xf8;
            stored[0xf843] ^= 0xea;
            var specialized = new Member("movie-vector.fixture", clear, stored);
            byte[] script = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("@wait time=20\n", 140)));
            int split = 761 + (int)(Adler(script) & 0x204);
            var fallback = new Member("script/scene.ks", script,
                script.Select((b, i) => (byte)(b ^ (i < split ? 0xe1 : 0x92))).ToArray());
            string path = Archive(folder, "legacy-mixed", [.. governed, specialized, fallback]);
            CheckVotes(path, catalog, 4, 2, 0, profile.Label);
            var exported = Read(path, catalog).ToDictionary(e => e.Name);
            Check(governed.All(m => exported[m.Name].Decoded!.SequenceEqual(m.Clear)) &&
                exported[specialized.Name].Decoder == "XP3 Cx 204/2F9" &&
                exported[specialized.Name].Decoded!.SequenceEqual(specialized.Clear) &&
                exported[fallback.Name].Decoder == "XP3 分段与格式校验" &&
                exported[fallback.Name].Decoded!.SequenceEqual(fallback.Clear), "映射专用路径应继续还原各自的载荷。");
        });

        test("TASK-033 外置 Formats.dat 的公开单字节 XOR 原型按已知字段导入并去重", () =>
        {
            string external = Path.Combine(folder, "formats-profile");
            Directory.CreateDirectory(external);
            string formats = Path.Combine(external, "Formats.dat");
            WriteFormats(formats);
            var baseline = Xp3NekoProfile.Profiles.Value;
            var imported = Xp3CxGarbroProfiles.Read(File.ReadAllBytes(formats), default);
            var catalog = Xp3CxCatalog.Load(external);
            int added = baseline.OfType<Xp3ClassicProfile>().Any(p =>
                p.Kind == Xp3ClassicKind.XorCrypt && p.Parameters.Key == 0x9c) ? 1 : 2;
            Check(imported.Profiles.Count == 6 && imported.Rejected == 3 && imported.UnknownRows == 1 &&
                catalog.Profiles.Length == baseline.Length + added && catalog.Diagnostics.Single().Contains("3 条"),
                "四种单字节 XOR、等效别名和 NekoWorks 应按不同参数合入内置库，并报告三项无效记录。");

            (string Name, Func<uint, byte> Mask)[] examples =
            [
                ("XorCrypt", _ => 0x9c),
                ("HashCrypt", h => (byte)(h & 0xff)),
                ("HybridCrypt", h => (byte)((h & 0x1fe0) / 32)),
                ("FestivalCrypt", h => (byte)(255 - (h & 0x7f80) / 128)),
            ];
            foreach (var (name, mask) in examples)
            {
                Member[] members = Enumerable.Range(0, 3).Select(i =>
                {
                    byte[] clear = PgdPng.Encode(new PgdRaster
                    {
                        Width = 32 + i, Height = 43, Bgra = Bytes((32 + i) * 43 * 4, 113 + i * 23)
                    });
                    byte key = mask(Adler(clear));
                    return new Member($"mapped/{i}.png", clear, clear.Select(value => (byte)(value ^ key)).ToArray());
                }).ToArray();
                string path = Archive(folder, name, members);
                var kind = Xp3ClassicProfile.KindFor(name);
                string label = catalog.Profiles.OfType<Xp3ClassicProfile>().First(p => p.Kind == kind &&
                    (kind != Xp3ClassicKind.XorCrypt || p.Parameters.Key == 0x9c)).Label;
                CheckVotes(path, catalog, 3, 3, 0, label);
                CheckPayloads(path, catalog, label, members);
            }

            var neko = catalog.Profiles.OfType<Xp3NekoProfile>().Single(p => p.Titles[0] == "fixture NekoWorks");
            Member[] nekoMembers =
            [
                Protect("mapped/a.neko", Bytes(231, 91), neko),
                Protect("mapped/b.neko", Bytes(223, 93), neko),
            ];
            string nekoPath = Archive(folder, "formats-neko", nekoMembers);
            CheckVotes(nekoPath, catalog, 2, 2, 0, neko.Label);
            CheckPayloads(nekoPath, catalog, neko.Label, nekoMembers);
        });

        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_GARBRO_V148") is { Length: > 0 } reference)
            test("TASK-033 本机 GARbro v148 含四种可校验的公开单字节 XOR 配置", () =>
            {
                var source = Xp3CxGarbroProfiles.Read(File.ReadAllBytes(reference), default);
                var names = new[] { "XorCrypt", "HashCrypt", "HybridCrypt", "FestivalCrypt" };
                Check(names.All(name => source.Profiles.Any(profile =>
                        profile.Label.StartsWith($"XP3 GARbro {name}（", StringComparison.Ordinal))),
                    "v148 配置未识别全部有实证的简单原型。");
            });
    }

    private static void WriteFormats(string path)
    {
        const int version = 149;
        const string indexFlag = "ICrypt+<ObfuscatedIndex>k__BackingField";
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        void Class(int id, string name, int library, params Field[] fields)
        {
            writer.Write((byte)(library == 0 ? 4 : 5));
            writer.Write(id);
            writer.Write(name);
            writer.Write(fields.Length);
            foreach (var field in fields) writer.Write(field.Name);
            foreach (var field in fields) writer.Write(field.Kind);
            foreach (var field in fields)
                if (field.Kind is 0 or 7) writer.Write(field.Primitive);
            if (library != 0) writer.Write(library);
        }

        void Ref(int id)
        {
            writer.Write((byte)9);
            writer.Write(id);
        }

        void Dictionary(int id, string valueType, params (string Title, int Value)[] entries)
        {
            string Generic(string type) => $"System.Collections.Generic.{type}`2[[System.String, mscorlib],[{valueType}]]";
            string pair = Generic("KeyValuePair");
            Class(id, Generic("Dictionary"), 0, new("HashSize", 0, 8), new("KeyValuePairs", 2));
            writer.Write(entries.Length);
            Ref(id + 1);
            writer.Write((byte)7);
            writer.Write(id + 1);
            writer.Write((byte)0);
            writer.Write(1);
            writer.Write(entries.Length);
            writer.Write((byte)3);
            writer.Write(pair);
            for (int i = 0; i < entries.Length; i++)
            {
                Class(-(id * 100 + i), pair, 0, new("key", 1), new("value", 2));
                writer.Write((byte)6);
                writer.Write(id * 100 + i);
                writer.Write(entries[i].Title);
                Ref(entries[i].Value);
            }
        }

        writer.Write((byte)0);
        writer.Write(1);
        writer.Write(-1);
        writer.Write(1);
        writer.Write(0);
        foreach (var (id, name) in new[] { (2, "GameRes"), (3, "ArcFormats"), (4, "UnknownLibrary") })
        {
            writer.Write((byte)12);
            writer.Write(id);
            writer.Write(name);
        }
        Class(1, "GameRes.SchemeDataBase", 2, new("Version", 0, 8), new("SchemeMap", 2));
        writer.Write(version);
        Ref(10);
        Dictionary(10, "GameRes.ResourceScheme, GameRes", ("XP3", 12));
        Class(12, KiriKiri + "Xp3Scheme", 3, new Field("KnownSchemes", 2));
        Ref(13);
        Dictionary(13, KiriKiri + "ICrypt, ArcFormats", ("fixture XorCrypt", 20), ("Xor alias", 21),
            ("fixture HashCrypt", 22), ("fixture HybridCrypt", 23), ("fixture FestivalCrypt", 24),
            ("wrong key primitive", 25), ("obfuscated index", 26), ("wrong library", 27), ("unrecognized", 28),
            ("fixture NekoWorks", 29));
        for (int id = 20; id <= 21; id++)
        {
            Class(id, KiriKiri + "XorCrypt", 3, new Field("m_key", 0, 2));
            writer.Write((byte)0x9c);
        }
        Class(22, KiriKiri + "HashCrypt", 3);
        Class(23, KiriKiri + "HybridCrypt", 3);
        Class(24, KiriKiri + "FestivalCrypt", 3);
        Class(25, KiriKiri + "XorCrypt", 3, new Field("m_key", 0, 15));
        writer.Write(0x9cu);
        Class(26, KiriKiri + "HashCrypt", 3, new Field(indexFlag, 0, 1));
        writer.Write(true);
        Class(27, KiriKiri + "FestivalCrypt", 4);
        Class(28, KiriKiri + "SimpleCrypt", 3);
        Class(29, KiriKiri + "NekoWorksCrypt", 3, new Field("DefaultKey", 7, 2));
        Ref(30);
        writer.Write((byte)15);
        writer.Write(30);
        writer.Write(31);
        writer.Write((byte)2);
        writer.Write(Bytes(31, 97));
        writer.Write((byte)11);

        using var output = File.Create(path);
        output.Write("GARbroDB"u8);
        output.Write(BitConverter.GetBytes(version));
        using var zip = new ZLibStream(output, CompressionLevel.Fastest);
        zip.Write(stream.GetBuffer().AsSpan(0, (int)stream.Length));
    }

    private static void CheckVotes(string path, Xp3CxCatalog.Snapshot catalog, int samples, int matches,
        int runnerUp, string? profile)
    {
        var probe = Xp3Archive.Inspect(path, 0, catalog);
        Check(probe.Protection is { } votes && votes.VoteSamples == samples && votes.MatchingSamples == matches &&
            votes.RunnerUpSamples == runnerUp && votes.VerifiedProfile == profile && probe.RejectedEntries == 0,
            probe.Warning + $"（配置实测 {probe.Protection}）");
    }

    private static ResourceSlice[] Read(string path, Xp3CxCatalog.Snapshot catalog) =>
        Xp3Archive.Read(path, 0, [], default, profiles: catalog).ToArray();

    private static void CheckPayloads(string path, Xp3CxCatalog.Snapshot catalog, string label, params Member[] members)
    {
        var exported = Read(path, catalog).ToDictionary(e => e.Name);
        Check(exported.Count == members.Length && members.All(m => exported.TryGetValue(m.Name, out var file) &&
            file.Decoder == label && file.Decoded!.SequenceEqual(m.Clear)), "逐条还原的内容或配置归属不符。");
    }

    internal static Xp3CxProfile NewCxProfile(int offset = 1024, string title = "TASK-033 fixture Cx") => new()
    {
        Mask = 0x173,
        Offset = offset,
        Leaves = [2, 0, 1],
        Pairs = [1, 5, 0, 4, 3, 2],
        Singles = [6, 0, 5, 1, 4, 7, 2, 3],
        Table = Bytes(4096, 9271),
        Titles = [title]
    };

    private static Member Protect(string name, byte[] clear, IXp3PayloadProfile profile)
    {
        byte[] stored = (byte[])clear.Clone();
        profile.Transform(stored, Adler(clear), default);
        return new(name, clear, stored);
    }

    internal static string ProtectedFixture(string folder, string name, IXp3PayloadProfile profile,
        params (string Name, byte[] Bytes)[] members) =>
        Archive(folder, name, members.Select(member => Protect(member.Name, member.Bytes, profile)).ToArray());

    private static byte[] Bytes(int size, int seed)
    {
        byte[] data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static uint Adler(byte[] bytes)
    {
        uint a = 1, b = 0;
        foreach (byte value in bytes)
        {
            a = (a + value) % 65521;
            b = (b + a) % 65521;
        }
        return (b << 16) | a;
    }

    private static byte[] OggPage(int size) => OggPage(Bytes(size, size + 73), 0, 6);

    private static byte[] OggPage(byte[] body, int pageNumber, byte flags)
    {
        byte[] page = new byte[28 + body.Length];
        "OggS"u8.CopyTo(page);
        page[5] = flags;
        page[14] = 9;
        BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(18), pageNumber);
        page[26] = 1;
        page[27] = (byte)body.Length;
        body.CopyTo(page, 28);
        uint crc = 0;
        foreach (byte value in page)
        {
            crc ^= (uint)value << 24;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc << 1) ^ ((crc & 0x80000000u) != 0 ? 0x04C11DB7u : 0);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(22), crc);
        return page;
    }

    private static string Archive(string folder, string name, params Member[] members)
    {
        string path = Path.Combine(folder, name + ".xp3");
        using var output = new BinaryWriter(File.Create(path));
        using var index = new MemoryStream();
        using var directory = new BinaryWriter(index);
        output.Write(new byte[] { 0x58, 0x50, 0x33, 13, 10, 32, 10, 26, 0x8b, 0x67, 1 });
        output.Write(0L);
        foreach (var member in members)
        {
            uint hash = Adler(member.Clear);
            string storedName = Convert.ToHexString(MD5.HashData(Encoding.Unicode.GetBytes(member.Name))).ToLowerInvariant();
            long firstAt = output.BaseStream.Position;
            int split = member.Stored.Length / 2;
            output.Write(member.Stored.AsSpan(0, split));
            long secondAt = output.BaseStream.Position;
            using (var zip = new ZLibStream(output.BaseStream, CompressionLevel.Fastest, leaveOpen: true))
                zip.Write(member.Stored.AsSpan(split));
            long packed = output.BaseStream.Position - secondAt;

            Chunk(directory, "File", file =>
            {
                Chunk(file, "info", info =>
                {
                    info.Write(0x80000000u);
                    info.Write((long)member.Clear.Length);
                    info.Write(split + packed);
                    info.Write((ushort)storedName.Length);
                    info.Write(Encoding.Unicode.GetBytes(storedName));
                });
                Chunk(file, "segm", segment =>
                {
                    segment.Write(0u);
                    segment.Write(firstAt);
                    segment.Write((long)split);
                    segment.Write((long)split);
                    segment.Write(1u);
                    segment.Write(secondAt);
                    segment.Write((long)(member.Stored.Length - split));
                    segment.Write(packed);
                });
                Chunk(file, "adlr", adler => adler.Write(hash));
            });
            Chunk(directory, "hnfn", map =>
            {
                map.Write(hash);
                map.Write((ushort)member.Name.Length);
                map.Write(Encoding.Unicode.GetBytes(member.Name));
            });
        }
        long indexAt = output.BaseStream.Position;
        output.Write((byte)0);
        output.Write(index.Length);
        output.Write(index.GetBuffer().AsSpan(0, (int)index.Length));
        output.BaseStream.Position = 11;
        output.Write(indexAt);
        return path;
    }

    private static void Chunk(BinaryWriter writer, string tag, Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using var contents = new BinaryWriter(stream);
        write(contents);
        writer.Write(Encoding.ASCII.GetBytes(tag));
        writer.Write(stream.Length);
        writer.Write(stream.GetBuffer().AsSpan(0, (int)stream.Length));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

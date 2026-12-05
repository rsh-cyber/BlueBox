using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BlueBox.Core;

internal static class Task027CxProfilesTests
{
    private const string Json = "Xp3Cx.user.json";
    private const string Formats = "Formats.dat";
    private const string Kirikiri = "GameRes.Formats.KiriKiri.";

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-027 XP3 用户配置支持重新读取并通过不同 Adler32 样本投票", () =>
        {
            string folder = FixtureFolder(root, "reload");
            var profile = MakeProfile("TASK027 local sample");
            string archive = MakeArchive(folder, "valid.xp3", profile, (1, false), (2, false));
            string config = Path.Combine(folder, Json);
            var before = Xp3Archive.Inspect(archive, 0, Xp3CxCatalog.Load(folder));
            Check(before.Verified == 0, "内置配置不应匹配合成归档。");
            DataJson.Save(config, new[] { JsonRow(profile) });
            var saved = new FileInfo(config);
            long originalLength = saved.Length;
            DateTime originalTime = saved.LastWriteTimeUtc;
            var after = Xp3Archive.Inspect(archive, 0, Xp3CxCatalog.Load(folder));
            Check(after.Verified == 2 && after.Warning.Contains(profile.Titles[0], StringComparison.Ordinal),
                "显式配置应通过两条不同哈希的载荷校验。");
            DataJson.Save(config, new[] { JsonRow(MakeProfile("TASK027 wrong sample", 1)) });
            Check(new FileInfo(config).Length == originalLength, "替换测试要求文件长度相同。");
            File.SetLastWriteTimeUtc(config, originalTime);
            Check(Xp3Archive.Inspect(archive, 0, Xp3CxCatalog.Load(folder)).Verified == 0,
                "同长度同时间的配置替换后应读取新内容。");
            File.Delete(config);
            Check(Xp3CxCatalog.Load(folder).Profiles.Length == Xp3NekoProfile.Profiles.Value.Length, "删除后配置仍然存在。");
        });

        test("TASK-027 XP3 外置配置拒绝单票、重复 Adler32 样本和单条坏载荷", () =>
        {
            string folder = FixtureFolder(root, "votes");
            var profile = MakeProfile("TASK027 vote sample");
            DataJson.Save(Path.Combine(folder, Json), new[] { JsonRow(profile) });
            var profiles = Xp3CxCatalog.Load(folder);
            string one = MakeArchive(folder, "one.xp3", profile, (1, false), (2, true));
            string duplicate = MakeArchive(folder, "duplicate.xp3", profile, (1, false), (1, false));
            Check(Xp3Archive.Inspect(one, 0, profiles).Verified == 0, "只有一条正确投票时不应选用外置配置。");
            Check(Xp3Archive.Inspect(duplicate, 0, profiles).Verified == 0, "重复 Adler32 不应计为独立投票。");

            string two = MakeArchive(folder, "third-bad.xp3", profile, (1, false), (2, false), (3, true));
            var warnings = new List<string>();
            var exported = Xp3Archive.Read(two, 0, warnings, default, profiles: profiles).ToArray();
            Check(exported.Length == 2 && exported[0].Decoded!.SequenceEqual(Plain(1)) &&
                exported[1].Decoded!.SequenceEqual(Plain(2)) && exported.All(e => e.Decoder.Contains(profile.Titles[0])),
                "配置命中后仍须逐条校验并跳过坏载荷。");
        });

        test("TASK-027 XP3 外置配置在候选票数并列或只领先一票时不生效", () =>
        {
            string folder = FixtureFolder(root, "vote-margin");
            var cx = MakeProfile("fixture Cx");
            var neko = new Xp3NekoProfile
            {
                Seed = Enumerable.Range(0, 31).Select(i => (byte)(3 * i + 4)).ToArray(),
                Titles = ["fixture Neko"]
            };
            File.WriteAllBytes(Path.Combine(folder, Formats), MakeFormats(cx, neko.Seed));
            var profiles = Xp3CxCatalog.Load(folder);
            string tie = MakeArchive(folder, "tie.xp3",
                (cx, 1, false), (cx, 2, false), (neko, 4, false), (neko, 5, false));
            Check(Xp3Archive.Inspect(tie, 0, profiles).Verified == 0,
                "不能在两票相同时提前选用先匹配的配置。");
            string narrow = MakeArchive(folder, "narrow.xp3",
                (cx, 1, false), (cx, 2, false), (cx, 3, false), (neko, 4, false), (neko, 5, false));
            Check(Xp3Archive.Inspect(narrow, 0, profiles).Verified == 0,
                "领先一条样本时证据不足。");
            string clear = MakeArchive(folder, "clear.xp3",
                (cx, 1, false), (cx, 2, false), (cx, 3, false), (cx, 7, false), (neko, 4, false), (neko, 5, false));
            Check(Xp3Archive.Inspect(clear, 0, profiles).Verified == 4,
                "领先两条样本的配置应只还原通过逐条校验的载荷。");
        });

        test("TASK-027 XP3 用户 JSON 校验字段、大小及重复配置", () =>
        {
            string folder = FixtureFolder(root, "json");
            string config = Path.Combine(folder, Json);
            var profile = MakeProfile("TASK027 JSON fixture");
            var normal = JsonRow(profile);
            JsonObject Edit(Action<JsonObject> change)
            {
                var copy = normal.DeepClone().AsObject();
                change(copy);
                return copy;
            }
            var duplicateCase = JsonNode.Parse(normal.ToJsonString())!.AsObject();
            duplicateCase["Mask"] = profile.Mask;
            object[] rows =
            [
                normal,
                JsonRow(MakeProfile("alias of JSON fixture")),
                Edit(row => row["mask"] = -1),
                Edit(row => row["offset"] = (long)int.MaxValue + 1),
                Edit(row => row.Remove("offset")),
                Edit(row => row["pairs"] = Convert.ToBase64String([1, 1, 0, 4, 3, 2])),
                Edit(row => row["singles"] = Convert.ToBase64String([6, 8, 5, 1, 4, 7, 2, 3])),
                Edit(row => row["table"] = Convert.ToBase64String(new byte[4095])),
                Edit(row => row["table"] = "%%%INVALID%%%"),
                Edit(row => row["titles"] = new JsonArray("broken\nlabel")),
                Edit(row => row["titles"] = new JsonArray()),
                duplicateCase
            ];
            File.WriteAllText(config, JsonSerializer.Serialize(rows), new UTF8Encoding(true));
            var loaded = Xp3CxCatalog.Load(folder);
            int embedded = Xp3NekoProfile.Profiles.Value.Length;
            Check(loaded.Profiles.Length == embedded + 1 && loaded.Profiles[^1].Label == profile.Label &&
                loaded.Diagnostics.Length == 1 && loaded.Diagnostics[0].Contains("跳过 10 条"),
                "JSON 应拒绝无效字段并合并重复参数。");

            using (FileStream oversized = File.Create(config)) oversized.SetLength(Xp3CxCatalog.MaxJsonBytes + 1L);
            var ignored = Xp3CxCatalog.Load(folder);
            Check(ignored.Profiles.Length == embedded && ignored.Diagnostics.Single().Contains("文件长度"),
                "超过文件上限的 JSON 应在解析前拒绝。");
        });

        test("TASK-027 XP3 错误 JSON 及无效 Unicode 不影响内置配置", () =>
        {
            string folder = FixtureFolder(root, "json-text");
            string config = Path.Combine(folder, Json);
            string profile = JsonRow(MakeProfile("profile-label")).ToJsonString();
            int embedded = Xp3NekoProfile.Profiles.Value.Length;
            foreach (string json in new[] { "[", profile, "[" + profile.Replace("profile-label", @"\uD800") + "]" })
            {
                File.WriteAllText(config, json);
                var ignored = Xp3CxCatalog.Load(folder);
                Check(ignored.Profiles.Length == embedded && ignored.Diagnostics.Single().StartsWith("XP3 配置 " + Json),
                    "无效 Unicode、JSON 结构或根值应报告并保留内置配置。");
            }
            File.WriteAllBytes(config, [(byte)'[', (byte)'"', 0xFF, (byte)'"', (byte)']']);
            Check(Xp3CxCatalog.Load(folder).Diagnostics.Single().Contains("UTF-8"), "应在解释字段前拒绝无效 UTF-8。");
        });

        test("TASK-027 GARbro 静态配置仅读取 XP3 的完整 Cx 和 NekoWorks 记录", () =>
        {
            string folder = FixtureFolder(root, "garbro");
            var cx = MakeProfile("fixture Cx");
            var nekoSeed = Enumerable.Range(0, 31).Select(i => (byte)(3 * i + 4)).ToArray();
            byte[] data = MakeFormats(cx, nekoSeed);
            File.WriteAllBytes(Path.Combine(folder, Formats), data);
            var loaded = Xp3CxCatalog.Load(folder);
            var added = loaded.Profiles.Skip(Xp3NekoProfile.Profiles.Value.Length).ToArray();
            Check(added is [Xp3CxProfile importedCx, Xp3NekoProfile importedNeko] &&
                SameCx(cx, importedCx) && importedCx.Titles is ["fixture Cx"] &&
                importedNeko.Seed.SequenceEqual(nekoSeed) && importedNeko.Titles is ["fixture Neko"],
                "GARbro 的完整配置、数组格式或重复别名处理不符。");
            Check(loaded.Diagnostics.Length == 1 && loaded.Diagnostics[0].Contains("跳过 1 条") &&
                loaded.Diagnostics[0].Contains(Formats), "缺少控制表的记录应跳过。");

            var neko = new Xp3NekoProfile { Seed = nekoSeed, Titles = ["fixture Neko"] };
            string archive = MakeArchive(folder, "neko.xp3", neko, (4, false), (5, false));
            Check(Xp3Archive.Inspect(archive, 0, loaded).Verified == 2, "已导入的 NekoWorks 应经过正常投票路径。");

            DataJson.Save(Path.Combine(folder, Json), new[] { JsonRow(cx) });
            Check(Xp3CxCatalog.Load(folder).Profiles.Length == loaded.Profiles.Length,
                "JSON 与 GARbro 的等效配置不可形成两份竞争投票。");
        });

        test("TASK-027 GARbro 损坏包头、zlib 和 NRBF 均回退到其他配置", () =>
        {
            string folder = FixtureFolder(root, "garbro-invalid");
            var profile = MakeProfile("fixture Cx");
            byte[] valid = MakeFormats(profile, new byte[31]);
            var badChecksum = valid.ToArray();
            badChecksum[^1] ^= 0x80;
            var badVersion = valid.ToArray();
            badVersion[8] ^= 1;
            var appendedFooter = valid.Concat(valid[^4..]).ToArray();
            string path = Path.Combine(folder, Formats);
            DataJson.Save(Path.Combine(folder, Json), new[] { JsonRow(profile) });
            byte[][] corrupted =
            [
                "wrong header"u8.ToArray(),
                valid[..^3],
                badChecksum,
                badVersion,
                appendedFooter,
                MakeFormats(profile, new byte[31], danglingReference: true),
                MakeFormats(profile, new byte[31], trailingRecord: true),
                MakeFormats(profile, new byte[31], excessiveArray: true)
            ];
            int embedded = Xp3NekoProfile.Profiles.Value.Length;
            for (int i = 0; i < corrupted.Length; i++)
            {
                File.WriteAllBytes(path, corrupted[i]);
                var fallback = Xp3CxCatalog.Load(folder);
                Check(fallback.Profiles.Length == embedded + 1 && fallback.Profiles[^1].Label == profile.Label &&
                    fallback.Diagnostics.Single().Contains(Formats),
                    $"Formats.dat 损坏样本 {i} 未回退到内置与有效 JSON 配置。");
            }

            using (FileStream oversized = File.Create(path)) oversized.SetLength(Xp3CxCatalog.MaxFormatsBytes + 1L);
            var ignored = Xp3CxCatalog.Load(folder);
            Check(ignored.Profiles.Length == embedded + 1 && ignored.Diagnostics.Single().Contains("文件长度"),
                "超过压缩文件上限的 Formats.dat 应直接拒绝。");
        });

        test("TASK-027 GARbro 展开上限阻断超量数据", () =>
        {
            string folder = FixtureFolder(root, "garbro-expand");
            using (var file = File.Create(Path.Combine(folder, Formats)))
            {
                file.Write("GARbroDB"u8);
                file.Write(BitConverter.GetBytes(149));
                using var zip = new ZLibStream(file, CompressionLevel.Fastest);
                byte[] buffer = new byte[65536];
                for (int i = 0; i < Xp3CxGarbroProfiles.MaxExpandedBytes; i += buffer.Length) zip.Write(buffer);
                zip.WriteByte(0);
            }
            var snapshot = Xp3CxCatalog.Load(folder);
            Check(snapshot.Profiles.Length == Xp3NekoProfile.Profiles.Value.Length &&
                snapshot.Diagnostics.Single().Contains("展开数据超过"), "解压前后都应限制文件尺寸。");
        });

        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_GARBRO_V148") is { Length: > 0 } reference)
            test("TASK-027 本机公版 GARbro v148 Cx 与 NekoWorks 参数比对", () =>
            {
                using var file = File.OpenRead(reference);
                Check(file.Length == 1830323, "本机参考配置长度不符。");
                byte[] bytes = new byte[(int)file.Length];
                file.ReadExactly(bytes);
                Check(Convert.ToHexString(SHA256.HashData(bytes)) ==
                    "DC44A2675989DBDD9F6BAB074D31EEECF9CEDD5BBFF4931A0FEEE6BBEE4DBE8F", "本机参考配置指纹不符。");
                var loaded = Xp3CxGarbroProfiles.Read(bytes, default);
                var importedCx = loaded.Profiles.OfType<Xp3CxProfile>().ToArray();
                var importedNeko = loaded.Profiles.OfType<Xp3NekoProfile>().ToArray();
                Check(importedCx.Length == 109 && importedNeko.Length == 9 && loaded.Rejected == 29,
                    $"v148 记录数异常 Cx={importedCx.Length} Neko={importedNeko.Length} 拒绝={loaded.Rejected}。");
                Check(Xp3CxProfile.Catalog.Value.All(embedded => importedCx.Any(cx => SameCx(embedded, cx))) &&
                    Xp3NekoProfile.Profiles.Value.OfType<Xp3NekoProfile>()
                        .All(embedded => importedNeko.Any(neko => neko.Seed.SequenceEqual(embedded.Seed))),
                    "内置参数应逐字段匹配本机参考库中的完整记录。");
            });
    }

    private static string FixtureFolder(string root, string name)
    {
        string folder = Path.Combine(root, "task027-cx-" + name);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static bool SameCx(Xp3CxProfile left, Xp3CxProfile right) =>
        left.Mask == right.Mask && left.Offset == right.Offset && left.Leaves.SequenceEqual(right.Leaves) &&
        left.Pairs.SequenceEqual(right.Pairs) && left.Singles.SequenceEqual(right.Singles) &&
        left.Table.SequenceEqual(right.Table);

    private static JsonObject JsonRow(Xp3CxProfile profile) => JsonSerializer.SerializeToNode(new
    {
        profile.Mask, profile.Offset, profile.Leaves, profile.Pairs, profile.Singles, profile.Table, profile.Titles
    }, DataJson.Options)!.AsObject();

    private readonly record struct Field(string Name, byte Kind, byte Primitive = 0);

    private static byte[] MakeFormats(Xp3CxProfile cx, byte[] nekoSeed, bool danglingReference = false,
        bool trailingRecord = false, bool excessiveArray = false)
    {
        const int version = 149;
        const string resource = "GameRes.ResourceScheme, GameRes";
        const string crypt = Kirikiri + "ICrypt, ArcFormats";
        using var records = new MemoryStream();
        using var writer = new BinaryWriter(records, new UTF8Encoding(false, true), leaveOpen: true);

        void Class(int id, string name, int library, params Field[] fields)
        {
            writer.Write((byte)(library == 0 ? 4 : 5));
            writer.Write(id);
            writer.Write(name);
            writer.Write(fields.Length);
            foreach (var field in fields) writer.Write(field.Name);
            foreach (var field in fields) writer.Write(field.Kind);
            foreach (var field in fields)
                if (field.Kind is 0 or 7)
                    writer.Write(field.Primitive);
            if (library != 0) writer.Write(library);
        }

        void Like(int id, int metadata)
        {
            writer.Write((byte)1);
            writer.Write(id);
            writer.Write(metadata);
        }

        void Library(int id, string name)
        {
            writer.Write((byte)12);
            writer.Write(id);
            writer.Write(name);
        }

        void Ref(int id)
        {
            writer.Write((byte)9);
            writer.Write(id);
        }

        void Title(int id, string label)
        {
            writer.Write((byte)6);
            writer.Write(id);
            writer.Write(label);
        }

        void PrimitiveArray(int id, byte primitive, int count, byte[] bytes)
        {
            writer.Write((byte)15);
            writer.Write(id);
            writer.Write(count);
            writer.Write(primitive);
            writer.Write(bytes);
        }

        string Generic(string name, string valueType) =>
            $"System.Collections.Generic.{name}`2[[System.String, mscorlib],[{valueType}]]";

        void Dictionary(int id, int pairIds, string valueType, params (string Title, int ValueId)[] entries)
        {
            Class(id, Generic("Dictionary", valueType), 0, new("HashSize", 0, 8), new("KeyValuePairs", 2));
            writer.Write(entries.Length);
            Ref(pairIds);

            string pairType = Generic("KeyValuePair", valueType);
            writer.Write((byte)7);
            writer.Write(pairIds);
            writer.Write((byte)0);
            writer.Write(1);
            writer.Write(entries.Length);
            writer.Write((byte)3);
            writer.Write(pairType);
            int baseId = pairIds * 100;
            for (int i = 0; i < entries.Length; i++)
            {
                if (i == 0) Class(-baseId, pairType, 0, new("key", 1), new("value", 2));
                else Like(-baseId - i, -baseId);
                Title(baseId + i, entries[i].Title);
                Ref(entries[i].ValueId);
            }
        }

        writer.Write((byte)0);
        writer.Write(1);
        writer.Write(-1);
        writer.Write(1);
        writer.Write(0);
        Library(2, "GameRes, Version=1.5.44.321");
        Library(10, "ArcFormats, Version=1.2.48.2200");
        Class(1, "GameRes.SchemeDataBase", 2, new("Version", 0, 8), new("SchemeMap", 2), new("GameMap", 2));
        writer.Write(version);
        Ref(3);
        writer.Write((byte)10);
        Dictionary(3, 4, resource, ("XP3", 7));
        Class(7, Kirikiri + "Xp3Scheme", 10, new Field("KnownSchemes", 2));
        Ref(8);
        Dictionary(8, 9, crypt, (cx.Titles[0], 20), ("same Cx alias", 20), ("fixture Neko", 21),
            ("unrelated configuration", 22), ("incomplete Cx", 23));

        Class(20, Kirikiri + "CxEncryption", 10, new("m_mask", 0, 15), new("m_offset", 0, 15),
            new("PrologOrder", 7, 2), new("OddBranchOrder", 7, 2), new("EvenBranchOrder", 7, 2),
            new("ControlBlock", 7, 15));
        writer.Write((uint)cx.Mask);
        writer.Write((uint)cx.Offset);
        Ref(30);
        Ref(31);
        Ref(32);
        Ref(danglingReference ? 98 : 33);
        Class(21, Kirikiri + "NekoWorksCrypt", 10, new Field("DefaultKey", 7, 2));
        Ref(34);
        Class(22, "Unknown.Format.CxEncryption", 10);
        Like(23, 20);
        writer.Write((uint)cx.Mask);
        writer.Write((uint)cx.Offset);
        Ref(30);
        Ref(31);
        Ref(32);
        writer.Write((byte)10);

        PrimitiveArray(30, 2, 3, cx.Leaves);
        PrimitiveArray(31, 2, 6, cx.Pairs);
        PrimitiveArray(32, 2, 8, cx.Singles);
        PrimitiveArray(33, 15, excessiveArray ? int.MaxValue : 1024, cx.Table);
        PrimitiveArray(34, 2, 32, [.. nekoSeed, 0xFE]);
        writer.Write((byte)11);
        if (trailingRecord) writer.Write((byte)11);

        using var output = new MemoryStream();
        output.Write("GARbroDB"u8);
        output.Write(BitConverter.GetBytes(version));
        using (var compress = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true))
            compress.Write(records.GetBuffer(), 0, (int)records.Length);
        return output.ToArray();
    }

    private static Xp3CxProfile MakeProfile(string title, uint salt = 0)
    {
        var table = new byte[4096];
        uint state = 0x76B319EB + salt;
        for (int offset = 0; offset < table.Length; offset += 4)
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(offset), Next(ref state));
        return new()
        {
            Mask = 0x1D7,
            Offset = 0xB3,
            Leaves = [2, 0, 1],
            Pairs = [1, 5, 0, 4, 3, 2],
            Singles = [6, 0, 5, 1, 4, 7, 2, 3],
            Table = table,
            Titles = [title]
        };
    }

    private static uint Next(ref uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return state;
    }

    private static byte[] Plain(uint seed)
    {
        var plain = new byte[4608];
        uint state = 0x9AB832FD + seed;
        for (int i = 0; i < plain.Length; i++) plain[i] = (byte)Next(ref state);
        return plain;
    }

    private static uint Adler32(byte[] bytes)
    {
        uint a = 1;
        uint b = 0;
        foreach (byte value in bytes)
        {
            a = (a + value) % 65521;
            b = (b + a) % 65521;
        }
        return (b << 16) | a;
    }

    private static string MakeArchive(string folder, string filename, IXp3PayloadProfile profile,
        params (uint Seed, bool Corrupt)[] rows) =>
        MakeArchive(folder, filename, rows.Select(row => (profile, row.Seed, row.Corrupt)).ToArray());

    private static string MakeArchive(string folder, string filename,
        params (IXp3PayloadProfile Profile, uint Seed, bool Corrupt)[] rows)
    {
        string path = Path.Combine(folder, filename);
        using var output = new BinaryWriter(File.Create(path), Encoding.Unicode);
        using var index = new MemoryStream();
        using var directory = new BinaryWriter(index, Encoding.Unicode);
        output.Write(new byte[] { 0x58, 0x50, 0x33, 13, 10, 32, 10, 26, 0x8b, 0x67, 1 });
        output.Write(0L);
        foreach (var (profile, seed, corrupt) in rows)
        {
            byte[] data = Plain(seed);
            uint hash = Adler32(data);
            profile.Transform(data, hash, default);
            if (corrupt) data[^1] ^= 0x5A;
            long position = output.BaseStream.Position;
            output.Write(data);

            using var info = new MemoryStream();
            using var fields = new BinaryWriter(info, Encoding.Unicode);
            string name = $"payload-{position}.bin";
            Chunk(fields, "info", 22 + name.Length * 2, () =>
            {
                fields.Write(0x80000000u);
                fields.Write((long)data.Length);
                fields.Write((long)data.Length);
                fields.Write((ushort)name.Length);
                fields.Write(Encoding.Unicode.GetBytes(name));
            });
            Chunk(fields, "segm", 28, () =>
            {
                fields.Write(0u);
                fields.Write(position);
                fields.Write((long)data.Length);
                fields.Write((long)data.Length);
            });
            Chunk(fields, "adlr", 4, () => fields.Write(hash));
            Chunk(directory, "File", info.Length, () => directory.Write(info.ToArray()));
        }
        long directoryPosition = output.BaseStream.Position;
        output.Write((byte)0);
        output.Write(index.Length);
        output.Write(index.ToArray());
        output.BaseStream.Position = 11;
        output.Write(directoryPosition);
        return path;
    }

    private static void Chunk(BinaryWriter writer, string tag, long length, Action write)
    {
        writer.Write(Encoding.ASCII.GetBytes(tag));
        writer.Write(length);
        write();
    }

    private static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }
}

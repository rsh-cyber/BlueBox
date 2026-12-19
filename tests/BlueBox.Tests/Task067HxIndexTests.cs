using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using BlueBox.Core;

internal static class Task067HxIndexTests
{
    private const string DirectoryHash = "0102030405060708";
    private const string NameHash = "101112131415161718191a1b1c1d1e1f202122232425262728292a2b2c2d2e2f";
    private static readonly byte[] ArchiveKey = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] ArchiveNonce = Convert.FromHexString("01020304050607080A0B0C0D0E0F1011");

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-067 Hx ChaCha20 的计数器进位和尾块与 OpenSSL 一致", () =>
        {
            byte[] bytes = new byte[67];
            Xp3HxChaCha.Apply(ArchiveKey, ArchiveNonce, uint.MaxValue, bytes, default);
            byte[] expected = Convert.FromHexString(
                "3B6550A12F42A6BC3C696DFA385E898F5DB8BB3D08902AE6A37D320CF856254C" +
                "28BF3490780956D9131F7B5B0D4005A5F1264332BBF464B45FCC4BCB6D5F6C4304220A");
            if (!bytes.AsSpan().SequenceEqual(expected)) throw new Exception("Hx ChaCha20 字节不符。");
        });

        test("TASK-067 Hx 索引选用封包键及回退键，恢复名表路径和 64 位元数据", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, "hx-index-mapped")).FullName;
            string archive = Path.Combine(folder, "DATA.xp3");
            File.WriteAllText(Path.Combine(folder, "HxNames.lst"),
                $"{DirectoryHash}:脚本/剧情{Environment.NewLine}{NameHash}:序章.tjs{Environment.NewLine}");

            var profile = TestProfile();
            profile.IndexKeys!.Add("data.xp3", new(ArchiveKey, ArchiveNonce));
            profile.IndexKeys.Add("sound", new(ArchiveKey, ArchiveNonce));
            const ulong id = 0x1_0000_0041, key = 0xFEDCBA9876543210;
            var entry = (DirectoryHash, NameHash, id, key);
            byte[] block = EncodeSyntheticIndex(ArchiveKey, ArchiveNonce, entry);
            foreach (string name in new[] { "DATA.xp3", "sound.xp3" })
            {
                var mapped = Xp3HxIndex.Read(profile, archive, name, block, 4096, default);
                if (!mapped.TryGetValue("\u5041", out var member) ||
                    member is not { Name: "脚本/剧情/序章.tjs", Id: id, Key: key })
                    throw new Exception("Hx 索引名称、编号或条目键不符。");
            }

            block = EncodeSyntheticIndex(profile.IndexKey1!, profile.IndexKey2!, entry);
            var fallback = Xp3HxIndex.Read(profile, archive, "patch.xp3", block, 4096, default);
            if (fallback["\u5041"].Name != "脚本/剧情/序章.tjs")
                throw new Exception("Hx 备用索引键未使用。");
            ExpectInvalid(() => Xp3HxIndex.Read(profile, archive, "DATA.xp3", block, 4096, default));
        });

        test("TASK-067 Hx 索引拒绝畸形对象、重复编号、越界和截断", () =>
        {
            var profile = TestProfile();
            string archive = Path.Combine(root, "hx-index-bad", "data.xp3");
            var entry = (DirectoryHash, NameHash, 1UL, 7UL);
            byte[] key = profile.IndexKey1!;
            byte[] nonce = profile.IndexKey2!;

            byte[] badCount = SealIndex([0x81, 0, 0, 0, 2, 0x03, 0x7F, 0xFF, 0xFF, 0xFF], key, nonce);
            byte[] oddArray = SealIndex([0x81, 0, 0, 0, 1, 0], key, nonce);
            byte[] duplicate = EncodeSyntheticIndex(key, nonce, entry, (DirectoryHash, NameHash, 0x100000001UL, 7UL));
            byte[] valid = EncodeSyntheticIndex(key, nonce, entry);
            byte[] deepValue = Enumerable.Repeat(new byte[] { 0x81, 0, 0, 0, 1 }, 50)
                .SelectMany(value => value).Append((byte)0).ToArray();
            byte[] deep = SealIndex(SerializeIndex([entry], deepValue), key, nonce);
            foreach (byte[] malformed in new[] { badCount, oddArray, duplicate, valid[..^1], deep })
                ExpectInvalid(() => Xp3HxIndex.Read(profile, archive, "data.xp3", malformed, 4096, default));
            ExpectInvalid(() => Xp3HxIndex.Read(profile, archive, "data.xp3", valid, 8, default));
            try
            {
                Xp3HxIndex.Read(profile, archive, "data.xp3", valid, 4096, new CancellationToken(true));
            }
            catch (OperationCanceledException) { return; }
            throw new Exception("Hx 索引未响应取消。");
        });

        test("TASK-067 Hx 索引跳过越界名表、超预算名表和不安全的映射名称", () =>
        {
            string parent = Directory.CreateDirectory(Path.Combine(root, "hx-index-sidecar")).FullName;
            string folder = Directory.CreateDirectory(Path.Combine(parent, "game")).FullName;
            string archive = Path.Combine(folder, "data.xp3");
            var profile = TestProfile();
            string map = $"{DirectoryHash}:{Environment.NewLine}{NameHash}:legal.tjs{Environment.NewLine}";
            File.WriteAllText(Path.Combine(parent, "escape.lst"), map);
            File.WriteAllText(Path.Combine(folder, "oversized.lst"), map + new string('a', 4096));
            File.WriteAllLines(Path.Combine(folder, "unsafe.lst"), [$"{DirectoryHash}:", $"{NameHash}:../escape.tjs"]);
            byte[] block = EncodeSyntheticIndex(profile.IndexKey1!, profile.IndexKey2!,
                (DirectoryHash, NameHash, 1UL, 7UL));
            foreach (string namesFile in new[] { "../escape.lst", "oversized.lst", "unsafe.lst" })
            {
                var member = Xp3HxIndex.Read(TestProfile(namesFile), archive, "data.xp3", block, 256, default)["\u5001"];
                if (member.Name != null || member.Key != 7)
                    throw new Exception("Hx 索引使用了不安全的名表或丢失了条目元数据。");
            }
        });

        test("TASK-067 Hx 索引区分缺失目录名与明确映射到根目录", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, "hx-index-root-map")).FullName;
            string archive = Path.Combine(folder, "data.xp3");
            const string rootHash = "1112131415161718";
            File.WriteAllLines(Path.Combine(folder, "HxNames.lst"), [$"{rootHash}:", $"{NameHash}:asset.tjs"]);
            var profile = TestProfile();
            byte[] block = EncodeSyntheticIndex(profile.IndexKey1!, profile.IndexKey2!,
                (DirectoryHash, NameHash, 1, 7), (rootHash, NameHash, 2, 8));
            var members = Xp3HxIndex.Read(profile, archive, "data.xp3", block, 4096, default);

            if (members["\u5001"] is not { Name: null, Id: 1, Key: 7 } ||
                members["\u5002"] is not { Name: "asset.tjs", Id: 2, Key: 8 })
                throw new Exception("Hx 索引错误地将缺失目录映射为根目录。");
        });

        test("TASK-067 Hx 名表保留冲突状态并接受一致的重复映射", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, "hx-index-name-conflicts")).FullName;
            string archive = Path.Combine(folder, "data.xp3");
            var profile = TestProfile();
            byte[] block = EncodeSyntheticIndex(profile.IndexKey1!, profile.IndexKey2!, (DirectoryHash, NameHash, 1, 7));
            string directory = $"{DirectoryHash}:assets";
            string file = $"{NameHash}:asset.tjs";
            string namesFile = Path.Combine(folder, "HxNames.lst");

            foreach (string[] rows in new string[][]
            {
                [directory, $"{DirectoryHash}:scenes", directory, file],
                [directory, file, $"{NameHash.ToUpperInvariant()}:scene.tjs", file]
            })
            {
                File.WriteAllLines(namesFile, rows);
                var member = Xp3HxIndex.Read(profile, archive, "data.xp3", block, 4096, default)["\u5001"];
                if (member is not { Name: null, Id: 1, Key: 7 })
                    throw new Exception("Hx 名表采用了存在冲突的哈希映射。");
            }

            File.WriteAllLines(namesFile, [directory, directory + "/", file, $"{NameHash.ToUpperInvariant()}:asset.tjs"]);
            var repeated = Xp3HxIndex.Read(profile, archive, "data.xp3", block, 4096, default)["\u5001"];
            if (repeated is not { Name: "assets/asset.tjs", Id: 1, Key: 7 })
                throw new Exception("Hx 名表丢失了一致的重复映射。");
        });

        test("TASK-067 Hx 名表拼接路径遵守展开预算", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, "hx-index-name-budget")).FullName;
            string archive = Path.Combine(folder, "data.xp3");
            string relativeDirectory = new('a', 230);
            File.WriteAllText(Path.Combine(folder, "HxNames.lst"),
                $"{DirectoryHash}:{relativeDirectory}{Environment.NewLine}{NameHash}:asset.tjs");
            var profile = TestProfile();
            var entries = Enumerable.Range(1, 8).Select(id => (DirectoryHash, NameHash, (ulong)id, 7UL)).ToArray();
            byte[] block = EncodeSyntheticIndex(profile.IndexKey1!, profile.IndexKey2!, entries);
            var members = Xp3HxIndex.Read(profile, archive, "data.xp3", block, 1024, default);
            if (members.Count != 8 || members["\u5001"].Name != relativeDirectory + "/asset.tjs" ||
                members["\u5008"].Name != null)
                throw new Exception("Hx 名表路径拼接没有限制展开量。");
        });
    }

    internal static byte[] EncodeSyntheticIndex(byte[] key, byte[] nonce,
        params (string DirectoryHash, string NameHash, ulong Id, ulong Key)[] entries) =>
        SealIndex(SerializeIndex(entries), key, nonce);

    private static Xp3ModernParameters TestProfile(string? namesFile = null) => new()
    {
        Titles = ["synthetic Hx index"],
        IndexKey1 = new byte[32],
        IndexKey2 = new byte[16],
        IndexKeys = new(StringComparer.OrdinalIgnoreCase),
        NamesFile = namesFile
    };

    private static byte[] SerializeIndex((string DirectoryHash, string NameHash, ulong Id, ulong Key)[] entries,
        ReadOnlySpan<byte> extraValue = default)
    {
        using var index = new MemoryStream();
        using var writer = new BinaryWriter(index, Encoding.UTF8, leaveOpen: true);
        var directories = entries.GroupBy(e => e.DirectoryHash).ToArray();
        WriteArrayHeader(writer, directories.Length * 2);
        foreach (var directory in directories)
        {
            WriteHash(writer, directory.Key);
            WriteArrayHeader(writer, directory.Count() * 2);
            foreach (var entry in directory)
            {
                WriteHash(writer, entry.NameHash);
                WriteArrayHeader(writer, extraValue.IsEmpty ? 2 : 3);
                WriteInteger(writer, 0x04, entry.Id);
                WriteInteger(writer, 0x05, entry.Key);
                writer.Write(extraValue);
            }
        }
        return index.ToArray();
    }

    private static byte[] SealIndex(byte[] index, byte[] key, byte[] nonce)
    {
        using var block = new MemoryStream();
        block.Position = 16;
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, index.Length);
        block.Write(length);
        using (var zip = new ZLibStream(block, CompressionLevel.Fastest, leaveOpen: true)) zip.Write(index);
        byte[] bytes = block.ToArray();
        Xp3HxChaCha.Apply(key, nonce, 1, bytes.AsSpan(16), default);
        return bytes;
    }

    private static void WriteArrayHeader(BinaryWriter writer, int count)
    {
        writer.Write((byte)0x81);
        writer.Write(BinaryPrimitives.ReverseEndianness(count));
    }

    private static void WriteHash(BinaryWriter writer, string hex)
    {
        byte[] hash = Convert.FromHexString(hex);
        writer.Write((byte)0x03);
        writer.Write(BinaryPrimitives.ReverseEndianness(hash.Length));
        writer.Write(hash);
    }

    private static void WriteInteger(BinaryWriter writer, byte tag, ulong value)
    {
        writer.Write(tag);
        writer.Write(BinaryPrimitives.ReverseEndianness(value));
    }

    private static void ExpectInvalid(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new Exception("Hx 索引接受了无效数据。");
    }
}

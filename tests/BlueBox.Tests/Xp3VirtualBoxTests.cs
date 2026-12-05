using System.Buffers.Binary;
using System.IO;
using System.Text;
using BlueBox.Core;

internal static class Xp3VirtualBoxTests
{
    internal static byte[] Wrap(out long[] origins, params (string Name, byte[] Payload)[] members)
    {
        using var package = new MemoryStream();
        using var writer = new BinaryWriter(package);
        writer.Write(30u);
        writer.Write(Enumerable.Range(10, 30).Select(value => (byte)value).ToArray());
        writer.Write(new byte[14]);
        writer.Write(0L);
        writer.Write(0u);
        writer.Write(64u);
        writer.Write(45356d);
        writer.Write(1u);
        writer.Write(1u);
        writer.Write(120L);
        writer.Write(0L);
        writer.Write(0L);
        writer.Write(0L);
        writer.Write(0L);

        writer.Write(15u);
        writer.Write(0L);
        writer.Write(1u);
        writer.Write((ushort)0);
        writer.Write((byte)0);

        void WriteNode(string name, byte kind, int children, byte[] metadata)
        {
            writer.Write(15 + name.Length * 2 + metadata.Length);
            writer.Write(1u);
            writer.Write(1u);
            writer.Write(children);
            writer.Write(Encoding.Unicode.GetBytes(name));
            writer.Write((ushort)0);
            writer.Write(kind);
            writer.Write(metadata);
        }

        WriteNode("%DEFAULT FOLDER%", 3, members.Length, new byte[29]);
        origins = new long[members.Length];
        for (int i = 0; i < members.Length; i++)
        {
            var (name, payload) = members[i];
            var metadata = new byte[49];
            BinaryPrimitives.WriteInt64LittleEndian(metadata.AsSpan(2), payload.LongLength);
            BinaryPrimitives.WriteInt64LittleEndian(metadata.AsSpan(41), payload.LongLength);
            WriteNode(name, 2, 0, metadata);
            origins[i] = package.Position;
            writer.Write(payload);
        }

        long length = package.Length;
        package.Position = 48;
        writer.Write(length - 56);
        package.Position = 88;
        writer.Write(length - 120);
        package.Position = 104;
        writer.Write(length);
        return package.ToArray();
    }

    private static byte[] BuildRawXp3(string name, byte[] payload, uint checksum, out int segmentOffset)
    {
        using var archive = new MemoryStream();
        using var writer = new BinaryWriter(archive);
        writer.Write(Convert.FromHexString("5850330D0A200A1A8B6701"));
        writer.Write(19L + payload.Length);
        writer.Write(payload);
        int nameBytes = name.Length * 2;
        long indexSize = 12 + 12 + 22 + nameBytes + 12 + 28 + 12 + 4;
        void WriteChunk(string tag, long size)
        {
            writer.Write(Encoding.ASCII.GetBytes(tag));
            writer.Write(size);
        }
        writer.Write((byte)0);
        writer.Write(indexSize);
        WriteChunk("File", indexSize - 12);
        WriteChunk("info", 22 + nameBytes);
        writer.Write(0u);
        writer.Write(payload.LongLength);
        writer.Write(payload.LongLength);
        writer.Write((ushort)name.Length);
        writer.Write(Encoding.Unicode.GetBytes(name));
        WriteChunk("segm", 28);
        writer.Write(0u);
        segmentOffset = (int)archive.Position;
        writer.Write(19L);
        writer.Write(payload.LongLength);
        writer.Write(payload.LongLength);
        WriteChunk("adlr", 4);
        writer.Write(checksum);
        return archive.ToArray();
    }

    internal static void Run(string root, Action<string, Action> test)
    {
        string Fixture(string name)
        {
            string folder = Path.Combine(root, "XP3外置封装", name);
            Directory.CreateDirectory(folder);
            return Path.Combine(folder, "layer.xp3");
        }

        test("Enigma 外置包通过普通 XP3 扫描与提取入口保留物理来源和虚拟成员", () =>
        {
            string path = Fixture("读取");
            byte[] payload = "fictional scenario"u8.ToArray();
            File.WriteAllBytes(path, Wrap(out var origins,
                ("notes.bin", Xp3Tests.Make("decoy.ks", "side file"u8.ToArray())),
                ("patch12.xp3", Xp3Tests.Make("scene/start.ks", payload)),
                ("last.bin", [13, 15, 17])));

            var probe = Xp3Archive.Inspect(path, 0);
            if (probe.VerifiedContent != 1) throw new Exception(probe.Warning);
            var candidate = new GameScanner().Scan(Path.GetDirectoryName(path)!).Candidates.Single(c => c.EngineId == "kirikiri");
            if (!candidate.CanExtract || candidate.PackageOrigins.GetValueOrDefault(path) != origins[1])
                throw new Exception("普通扫描未定位指定的虚拟包成员。");
            var project = new ExtractionService().Extract(candidate, Path.Combine(root, "XP3外置封装结果"));
            var asset = project.Assets.Single();
            if (asset.Package != "layer.xp3" || asset.ArchiveMember != "patch12.xp3" || asset.Name != "scene/start.ks" ||
                asset.ArchiveLayout != Xp3Archive.VirtualBoxExternalLayout ||
                !File.ReadAllBytes(asset.RawPath).SequenceEqual(payload))
                throw new Exception("成员内容、物理路径或虚拟成员名丢失。");
        });

        test("Enigma 外置包拒绝指向相邻成员的 XP3 续索引", () =>
        {
            string path = Fixture("续索引越界");
            byte[] valid = Xp3Tests.Make("scene.ks", "fictional scenario"u8.ToArray());
            int indexOffset = (int)BinaryPrimitives.ReadInt64LittleEndian(valid.AsSpan(28));
            byte[] boxed = Wrap(out var origins, ("patch.xp3", valid), ("side.bin", valid[indexOffset..]));
            BinaryPrimitives.WriteInt64LittleEndian(boxed.AsSpan((int)origins[0] + 28), origins[1] - origins[0]);
            File.WriteAllBytes(path, boxed);
            var probe = Xp3Archive.Inspect(path, origins[0]);
            if (probe.DirectoryEntries != 0 || !probe.Warning.Contains("越界", StringComparison.Ordinal))
                throw new Exception("续索引越界后仍能读取相邻成员。" + probe.Warning);
        });

        test("Enigma 外置包拒绝指向相邻成员的 XP3 分段", () =>
        {
            string path = Fixture("分段越界");
            byte[] payload = "ABC"u8.ToArray();
            byte[] valid = BuildRawXp3("scene.ks", payload, 0x018D00C7, out int segmentOffset);
            byte[] boxed = Wrap(out var origins, ("patch.xp3", valid), ("side.bin", payload));
            BinaryPrimitives.WriteInt64LittleEndian(boxed.AsSpan((int)origins[0] + segmentOffset), origins[1] - origins[0]);
            File.WriteAllBytes(path, boxed);
            var probe = Xp3Archive.Inspect(path, origins[0]);
            if (probe.Verified != 0 || probe.RejectedEntries != 1 || !probe.Warning.Contains("越界", StringComparison.Ordinal))
                throw new Exception("分段越界后仍能读取相邻成员。" + probe.Warning);
        });

        test("Enigma 外置包中的越界路径与长度错误保留诊断", () =>
        {
            string path = Fixture("坏包装");
            byte[] valid = Xp3Tests.Make("scene.ks", "fictional scenario"u8.ToArray());
            File.WriteAllBytes(path, Wrap(out _, ("../patch.xp3", valid)));
            var unsafePath = Xp3Archive.Inspect(path, 0);
            if (unsafePath.Verified != 0 || !unsafePath.Warning.Contains("路径", StringComparison.Ordinal))
                throw new Exception(unsafePath.Warning);

            byte[] wrongSize = Wrap(out var origins, ("patch.xp3", valid));
            BinaryPrimitives.WriteInt64LittleEndian(wrongSize.AsSpan((int)origins[0] - 8), valid.LongLength + 1);
            File.WriteAllBytes(path, wrongSize);
            var badLength = Xp3Archive.Inspect(path, 0);
            if (badLength.Verified != 0 || !badLength.Warning.Contains("长度", StringComparison.Ordinal))
                throw new Exception(badLength.Warning);
        });

        test("XP3 校验通过的打包器提示计为占位", () =>
        {
            string path = Fixture("打包器提示");
            byte[] stockWarning = Convert.FromHexString(
                "5761726E696E673A2045787472616374696E6720746869732061726368697665206D617920696E6672696E6765206F6E20617574686F722773207269676874732E208C788D90203A2082B182CC8341815B834A8343837582F093578A4A82B782E982B182C682C982E682E8814182A082C882BD82CD92988DEC8ED282CC8CA0979882F0904E8A5182B782E982A882BB82EA82AA82A082E882DC82B78142");
            string name = "$$$ This is a protected archive. " + new string('x', 254) + ".txt";
            File.WriteAllBytes(path, BuildRawXp3(name, stockWarning, 0xB1354C15, out _));
            var notice = Xp3Archive.Inspect(path, 0);
            if (notice.PlaceholderEntries != 1 || notice.RejectedEntries != 0 || notice.DirectoryEntries != 0)
                throw new Exception(notice.Warning);

            stockWarning[72] ^= 1;
            File.WriteAllBytes(path, BuildRawXp3(name, stockWarning, 0xB1354C15, out _));
            var damaged = Xp3Archive.Inspect(path, 0);
            if (damaged.PlaceholderEntries != 0 || damaged.RejectedEntries != 1)
                throw new Exception("损坏的提示载荷误认作占位。" + damaged.Warning);
        });
    }
}

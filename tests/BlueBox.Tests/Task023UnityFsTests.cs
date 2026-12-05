using System.Buffers.Binary;
using System.IO;
using System.Text;
using BlueBox.Core;

internal static class Task023UnityFsTests
{
    private sealed record Block(byte[] Bytes, int Length, int Codec = 0);
    private sealed record Member(string Name, long Offset, long Length);

    internal static void Run(string root, Action<string, Action> test)
    {
        string fixtures = Path.Combine(root, "task023-unityfs");
        Directory.CreateDirectory(fixtures);

        test("TASK-023 UnityFS v6 preserves mixed stored and LZ4 members", () =>
        {
            string path = Path.Combine(fixtures, "v6.bundle");
            WriteBundle(path, 6, 0x40, [Stored("begin"u8), Lz4("end"u8)], [new("slice.txt", 2, 5)]);
            AssertSlice(path, "slice.txt", "ginen"u8);
        });

        test("TASK-023 UnityFS reads front and end tables with v7 and backported v6 alignment", () =>
        {
            foreach (int flags in new[] { 0x40, 0x243, 0x2c3 })
            {
                string path = Path.Combine(fixtures, $"v7-{flags:x}.bundle");
                WriteBundle(path, 7, flags, [Lz4("front-"u8, 3), Stored("back"u8)], [new("span.txt", 4, 5)]);
                AssertSlice(path, "span.txt", "t-bac"u8);
            }

            string v6 = Path.Combine(fixtures, "v6-aligned-end.bundle");
            WriteBundle(v6, 6, 0x2c0, [Stored("aligned"u8)], [new("note.txt", 0, 7)]);
            AssertSlice(v6, "note.txt", "aligned"u8);

            string backported = Path.Combine(fixtures, "v6-aligned-header.bundle");
            WriteBundle(backported, 6, 0x42, [Stored("backport"u8)], [new("note.txt", 0, 8)], alignVersion6Header: true);
            AssertSlice(backported, "note.txt", "backport"u8);
        });

        test("TASK-023 UnityFS reads LZMA blocks and LZMA info tables", () =>
        {
            // liblzma FORMAT_ALONE with the eight-byte size removed gives the UnityFS block encoding.
            byte[] payload = Convert.FromHexString("5d00008000002a1a092764199e584b3b8b4cd3d1ded3b58dbfe13960284a76ae20a67195f1f5b07cf799dd7270c24e7d3e9295fffa91a000");
            byte[] table = Convert.FromHexString("5d00008000000066da6790342da1edcc18072c34f23bf0e5e83a6df059553a2a7e76b523bf07fffffbba0000");
            string path = Path.Combine(fixtures, "lzma.bundle");
            WriteBundle(path, 6, 0x41, [new(payload, 700, 1)], [new("notice.txt", 0, 700)], encodedTable: table);
            AssertSlice(path, "notice.txt", Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("This bundle spans compressed data. ", 20))));

            using var packed = new MemoryStream(payload);
            byte[] tail = new byte[35];
            UnityFsLzma.DecodeSlice(packed, 700, 665, tail, CancellationToken.None);
            if (!tail.AsSpan().SequenceEqual("This bundle spans compressed data. "u8))
                throw new InvalidOperationException("The streamed LZMA range did not preserve the requested tail.");

            string malformed = Path.Combine(fixtures, "lzma-short-table.bundle");
            WriteBundle(malformed, 6, 0x41, [new(payload, 700, 1)], [new("notice.txt", 0, 700)], encodedTable: table[..12]);
            AssertRejected(malformed);
        });

        test("TASK-023 UnityFS single-byte XOR restores a CAB for arbitrary keys", () =>
        {
            byte[] cab = SerializedCab();
            foreach (byte key in new byte[] { 0x15, 0xa7 })
            {
                string path = Path.Combine(fixtures, $"obfuscated-{key:x}.dat");
                WriteBundle(path, 7, 0x242, [Lz4(cab.AsSpan(0, 14)), Stored(cab.AsSpan(14))],
                    [new("CAB-valid", 0, cab.Length)], key);
                if (!LegacyArchives.ProbeUnityFs(path, CancellationToken.None))
                    throw new InvalidOperationException("Structurally valid XOR bundle was not recognised.");
                AssertSlice(path, "note.txt", "recovered TextAsset"u8);
            }

            byte[] lzmaCab = Convert.FromHexString("5d0000800000006811c0bfaa3058f57cffadb842258533a9f5209550a51175647611841f55b54201a6db40e7c372d91e7905d9c7b8fb365d249a5824ecfea9b4663de413c8024e81ca954f61d7140a732099a953fff7676c00");
            string lzma = Path.Combine(fixtures, "obfuscated-lzma.dat");
            WriteBundle(lzma, 7, 0xc0, [new(lzmaCab, cab.Length, 1)], [new("CAB-valid", 0, cab.Length)], 0x69);
            if (!LegacyArchives.ProbeUnityFs(lzma, CancellationToken.None))
                throw new InvalidOperationException("XOR CAB could not be validated from a streamed LZMA header.");
            AssertSlice(lzma, "note.txt", "recovered TextAsset"u8);
        });

        test("TASK-023 UnityFS rejects each failed XOR validation", () =>
        {
            byte[] cab = SerializedCab();
            Block[] blocks = [Stored(cab)];
            Member[] directory = [new("CAB-valid", 0, cab.Length)];
            const byte key = 0x19;

            string signature = Path.Combine(fixtures, "invalid-signature.bin");
            WriteBundle(signature, 7, 0x40, blocks, directory, key, breakSignature: true);
            AssertRejected(signature);
            string version = Path.Combine(fixtures, "invalid-version.bin");
            WriteBundle(version, 8, 0x40, blocks, directory, key);
            AssertRejected(version);
            string length = Path.Combine(fixtures, "invalid-length.bin");
            WriteBundle(length, 7, 0x40, blocks, directory, key, sizeDelta: 1);
            AssertRejected(length);
            string badBlock = Path.Combine(fixtures, "invalid-block.bin");
            WriteBundle(badBlock, 7, 0x40, [new(cab, cab.Length + 1)], directory, key);
            AssertRejected(badBlock);
            string shortBlock = Path.Combine(fixtures, "short-lzma-block.bin");
            WriteBundle(shortBlock, 7, 0x40, [Stored(cab), new([0], 1, 1)], directory, key);
            AssertRejected(shortBlock);
            string badTable = Path.Combine(fixtures, "invalid-table.bin");
            WriteBundle(badTable, 7, 0x40, blocks, directory, key, extraTableByte: true);
            AssertRejected(badTable);
            string badMember = Path.Combine(fixtures, "invalid-member.bin");
            WriteBundle(badMember, 7, 0x40, blocks, [new("CAB-overflow", 1, long.MaxValue)], key);
            AssertRejected(badMember);
            string noCab = Path.Combine(fixtures, "no-cab.bin");
            WriteBundle(noCab, 7, 0x40, blocks, [new("serialized.assets", 0, cab.Length)], key);
            AssertRejected(noCab);

            string badMetadataRange = Path.Combine(fixtures, "cab-metadata-outside-header.bin");
            int dataOffset = BinaryPrimitives.ReadInt32BigEndian(cab.AsSpan(12));
            BinaryPrimitives.WriteInt32BigEndian(cab, dataOffset - 1);
            WriteBundle(badMetadataRange, 7, 0x40, [Stored(cab)], directory, key);
            AssertRejected(badMetadataRange);

            string badCab = Path.Combine(fixtures, "invalid-cab.bin");
            cab = SerializedCab();
            cab[7] ^= 1;
            WriteBundle(badCab, 7, 0x40, [Stored(cab)], directory, key);
            AssertRejected(badCab);
        });

        test("TASK-023 UnityFS reads a member slice crossing blocks beyond 2 GiB", () =>
        {
            const int count = 129, length = 16 * 1024 * 1024;
            long tail = (long)length * count;
            var filler = new Block(MatchingBlock(length), length, 2);
            Block[] blocks = [.. Enumerable.Repeat(filler, count), Lz4("one:"u8), Stored("two"u8)];
            string path = Path.Combine(fixtures, "large-logical-span.bundle");
            WriteBundle(path, 7, 0x240, blocks, [new("CAB-large.resS", 0, tail), new("late.txt", tail + 2, 5)]);
            AssertSlice(path, "late.txt", "e:two"u8);
        });
    }

    private static void AssertSlice(string path, string name, ReadOnlySpan<byte> expected)
    {
        var resource = LegacyArchives.Read(path, "UNITY/FS", CancellationToken.None, null, Path.GetDirectoryName(path))
            .SingleOrDefault(resource => resource.Name == name);
        if (resource?.Decoded is not byte[] bytes || !bytes.AsSpan().SequenceEqual(expected))
            throw new InvalidOperationException($"UnityFS member {name} did not contain the expected bytes.");
    }

    private static void AssertRejected(string path)
    {
        if (LegacyArchives.ProbeUnityFs(path, CancellationToken.None))
            throw new InvalidOperationException($"Malformed UnityFS archive recognised: {Path.GetFileName(path)}.");
        using var source = File.OpenRead(path);
        try
        {
            LegacyArchives.Inspect(source, "UNITY/FS", CancellationToken.None, Path.GetDirectoryName(path)!);
        }
        catch (InvalidDataException)
        {
            return;
        }
        throw new InvalidOperationException($"Malformed UnityFS archive accepted: {Path.GetFileName(path)}.");
    }

    private static Block Stored(ReadOnlySpan<byte> bytes) => new(bytes.ToArray(), bytes.Length);

    private static Block Lz4(ReadOnlySpan<byte> bytes, int codec = 2)
    {
        using var packed = new MemoryStream();
        packed.WriteByte((byte)(Math.Min(bytes.Length, 15) << 4));
        if (bytes.Length >= 15) Lz4Length(packed, bytes.Length - 15);
        packed.Write(bytes);
        return new(packed.ToArray(), bytes.Length, codec);
    }

    private static byte[] MatchingBlock(int length)
    {
        using var packed = new MemoryStream();
        packed.Write([0x1f, (byte)'A', 1, 0]);
        Lz4Length(packed, length - 20 - 5);
        packed.WriteByte(0x50);
        packed.Write("AAAAA"u8);
        return packed.ToArray();
    }

    private static void Lz4Length(Stream packed, int length)
    {
        for (; length >= 255; length -= 255) packed.WriteByte(255);
        packed.WriteByte((byte)length);
    }

    private static byte[] SerializedCab()
    {
        using var body = new MemoryStream();
        using var payload = new BinaryWriter(body, Encoding.UTF8, leaveOpen: true);
        payload.Write(8);
        payload.Write("note.txt"u8);
        payload.Write("recovered TextAsset"u8.Length);
        payload.Write("recovered TextAsset"u8);

        using var serialization = new MemoryStream();
        serialization.Write(new byte[20]);
        using var metadata = new BinaryWriter(serialization, Encoding.UTF8, leaveOpen: true);
        metadata.Write("2019.4.20f1\0"u8);
        metadata.Write(5);
        metadata.Write(false);
        metadata.Write(1);
        metadata.Write(49);
        metadata.Write(false);
        metadata.Write((short)-1);
        metadata.Write(new byte[16]);
        metadata.Write(1);
        Pad(serialization, 4);
        metadata.Write(1L);
        metadata.Write(0);
        metadata.Write((int)body.Length);
        metadata.Write(0);
        metadata.Write(0);
        metadata.Write(0);
        metadata.Write((byte)0);
        int metadataLength = (int)serialization.Length - 20;
        Pad(serialization, 16);
        int dataStart = (int)serialization.Length;
        body.WriteTo(serialization);
        serialization.Position = 0;
        WriteInt(serialization, metadataLength);
        WriteInt(serialization, (int)serialization.Length);
        WriteInt(serialization, 17);
        WriteInt(serialization, dataStart);
        return serialization.ToArray();
    }

    private static void WriteBundle(string path, int version, int flags, Block[] blocks, Member[] members,
        byte key = 0, byte[]? encodedTable = null, bool extraTableByte = false, int sizeDelta = 0, bool breakSignature = false,
        bool alignVersion6Header = false)
    {
        using var index = new MemoryStream();
        index.Write(new byte[16]);
        WriteInt(index, blocks.Length);
        foreach (var block in blocks)
        {
            WriteInt(index, block.Length);
            WriteInt(index, block.Bytes.Length);
            index.Write([0, (byte)block.Codec]);
        }
        WriteInt(index, members.Length);
        foreach (var member in members)
        {
            WriteLong(index, member.Offset);
            WriteLong(index, member.Length);
            WriteInt(index, 0);
            index.Write(Encoding.UTF8.GetBytes(member.Name));
            index.WriteByte(0);
        }
        if (extraTableByte) index.WriteByte(42);
        byte[] table = index.ToArray();
        encodedTable ??= (flags & 63) is 2 or 3 ? Lz4(table).Bytes : table;

        using var file = new MemoryStream();
        file.Write(breakSignature ? "UnityFX\0"u8 : "UnityFS\0"u8);
        WriteInt(file, version);
        file.Write("5.x.x\0"u8);
        file.Write("2019.4.20f1\0"u8);
        long fileSizeOffset = file.Position;
        WriteLong(file, 0);
        WriteInt(file, encodedTable.Length);
        WriteInt(file, table.Length);
        WriteInt(file, flags);
        if (version >= 7 || alignVersion6Header) Pad(file, 16);
        if ((flags & 0x80) == 0) file.Write(encodedTable);
        if ((flags & 0x200) != 0) Pad(file, 16);
        foreach (var block in blocks) file.Write(block.Bytes);
        if ((flags & 0x80) != 0) file.Write(encodedTable);
        file.Position = fileSizeOffset;
        WriteLong(file, file.Length + sizeDelta);
        byte[] result = file.ToArray();
        for (int i = 0; i < result.Length && key != 0; i++) result[i] ^= key;
        File.WriteAllBytes(path, result);
    }

    private static void Pad(Stream stream, int alignment)
    {
        while (stream.Position % alignment != 0) stream.WriteByte(0);
    }

    private static void WriteInt(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteLong(Stream stream, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        stream.Write(bytes);
    }
}

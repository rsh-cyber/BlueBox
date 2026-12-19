using System.Buffers.Binary;
using System.IO;
using System.Text;
using BlueBox.Core;

internal static class Task069UdfFixtures
{
    private const int Block = 2048;
    private const int Partition = 320;
    private enum Map { Physical, Virtual, LegacyVat, Metadata, Sparable }

    internal static IReadOnlyDictionary<string, byte[]> Expected { get; } = new Dictionary<string, byte[]>
    {
        ["readme.txt"] = "inline"u8.ToArray(),
        ["資料/日本語.bin"] = "sector-data"u8.ToArray()
    };

    internal static byte[] Create(bool extended = false) => Build(extended, Map.Physical);

    private static void Word(Span<byte> data, int offset, int value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(data[offset..], (ushort)value);

    private static void Dword(Span<byte> data, int offset, int value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(data[offset..], (uint)value);

    private static void Tag(Span<byte> data, int id, int location, int length, bool extended)
    {
        Word(data, 0, id);
        Word(data, 2, extended ? 3 : 2);
        Word(data, 6, 1);
        Word(data, 10, length - 16);
        Dword(data, 12, location);
        ushort crc = 0;
        foreach (var value in data[16..length])
        {
            crc ^= (ushort)(value << 8);
            for (int bit = 0; bit < 8; bit++)
                crc = (ushort)((crc << 1) ^ ((crc & 0x8000) == 0 ? 0 : 0x1021));
        }
        Word(data, 8, crc);
        data[4] = 0;
        for (int i = 0; i < 16; i++)
            if (i != 4) data[4] += data[i];
    }

    private static byte[] Build(bool extended, Map map, int anchor = 256)
    {
        byte[] image = new byte[768 * Block];
        Span<byte> At(int sector) => image.AsSpan(sector * Block, Block);
        int origin = map switch
        {
            Map.Metadata or Map.Virtual or Map.LegacyVat => Partition + 16,
            Map.Sparable => 544,
            _ => Partition
        };
        int reference = map is Map.Physical or Map.Sparable ? 0 : 1;
        int revision = map switch
        {
            Map.Metadata => 0x250,
            Map.LegacyVat => 0x150,
            _ => extended ? 0x201 : 0x102
        };

        void Address(Span<byte> data, int offset, int sector, int bytes = Block)
        {
            Dword(data, offset, bytes);
            Dword(data, offset + 4, sector);
            Word(data, offset + 8, reference);
        }

        void Entry(int sector, int location, int type, int mode, int bytes, ReadOnlySpan<byte> descriptors)
        {
            var data = At(sector);
            data[27] = (byte)type;
            Word(data, 20, 4);
            Word(data, 24, 1);
            Word(data, 34, mode);
            Word(data, 48, 1);
            Dword(data, 56, bytes);
            if (extended) Dword(data, 64, bytes);
            if (mode != 3) Dword(data, extended ? 72 : 64, (bytes + Block - 1) / Block);
            int start = extended ? 216 : 176;
            Dword(data, start - 4, descriptors.Length);
            descriptors.CopyTo(data[start..]);
            Tag(data, extended ? 266 : 261, location, start + descriptors.Length, extended);
        }

        int Fid(Span<byte> data, int location, int target, string name, int flags, bool wide = false)
        {
            Word(data, 16, 1);
            data[18] = (byte)flags;
            Address(data, 20, target);
            if (name.Length > 0)
            {
                data[38] = wide ? (byte)16 : (byte)8;
                var encoding = wide ? Encoding.BigEndianUnicode : Encoding.Latin1;
                data[19] = (byte)(1 + encoding.GetBytes(name, data[39..]));
            }
            int length = (38 + data[19] + 3) & ~3;
            Tag(data, 257, location, length, extended);
            return length;
        }

        "BEA01"u8.CopyTo(At(16)[1..]);
        (extended ? "NSR03"u8 : "NSR02"u8).CopyTo(At(17)[1..]);
        "TEA01"u8.CopyTo(At(18)[1..]);
        for (int i = 16; i <= 18; i++) At(i)[6] = 1;
        Dword(At(anchor), 16, 16 * Block);
        Dword(At(anchor), 20, 257);
        Tag(At(anchor), 2, anchor, 512, extended);
        Word(At(257), 56, 1);
        Word(At(257), 58, 1);
        Tag(At(257), 1, 257, 512, extended);
        var pd = At(258);
        Dword(pd, 16, 1);
        Word(pd, 20, 1);
        (extended ? "+NSR03"u8 : "+NSR02"u8).CopyTo(pd[25..]);
        Dword(pd, 188, Partition);
        Dword(pd, 192, map is Map.Virtual or Map.LegacyVat ? 448 : 160);
        Tag(pd, 5, 258, 512, extended);
        var lvd = At(259);
        Dword(lvd, 16, 2);
        Dword(lvd, 212, Block);
        "*OSTA UDF Compliant"u8.CopyTo(lvd[217..]);
        Word(lvd, 240, revision);
        Address(lvd, 248, 0);
        int mapBytes = map == Map.Physical ? 6 : 64 + reference * 6;
        Dword(lvd, 264, mapBytes);
        Dword(lvd, 268, reference + 1);
        var maps = lvd[440..];
        if (map != Map.Sparable)
        {
            maps[0] = 1;
            maps[1] = 6;
            Word(maps, 2, 1);
            maps = maps[6..];
        }
        if (map != Map.Physical)
        {
            maps[0] = 2;
            maps[1] = 64;
            Word(maps, 28, revision);
            Word(maps, 36, 1);
        }
        if (map == Map.Metadata)
        {
            "*UDF Metadata Partition"u8.CopyTo(maps[5..]);
            Dword(maps, 40, 1);
            Dword(maps, 44, -1);
            Dword(maps, 48, -1);
            Dword(maps, 52, 16);
            Word(maps, 56, 1);
            byte[] allocation = new byte[8];
            Dword(allocation, 0, 16 * Block);
            Dword(allocation, 4, 16);
            Entry(Partition + 1, 1, 250, 0, 16 * Block, allocation);
        }
        if (map is Map.Virtual or Map.LegacyVat)
        {
            "*UDF Virtual Partition"u8.CopyTo(maps[5..]);
            int header = map == Map.Virtual ? 152 : 0;
            byte[] vat = new byte[header + 32 + (header == 0 ? 36 : 0)];
            if (header != 0) Word(vat, 0, header);
            else "*UDF Virtual Alloc Tbl"u8.CopyTo(vat.AsSpan(33));
            for (int i = 0; i < 8; i++) Dword(vat, header + 4 * i, 16 + i);
            Entry(767, 447, header == 0 ? 0 : 248, 3, vat.Length, vat);
        }
        if (map == Map.Sparable)
        {
            "*UDF Sparable Partition"u8.CopyTo(maps[5..]);
            Word(maps, 40, 32);
            maps[42] = 1;
            Dword(maps, 44, 64);
            Dword(maps, 48, 288);
            var table = At(288);
            "*UDF Sparing Table"u8.CopyTo(table[17..]);
            Word(table, 48, 1);
            Dword(table, 60, origin);
            Tag(table, 0, 288, 64, extended);
        }
        Tag(lvd, 6, 259, 440 + mapBytes, extended);
        Tag(At(260), 8, 260, 512, extended);

        Address(At(origin), 400, 1);
        Tag(At(origin), 256, 0, 512, extended);
        var root = At(origin + 2);
        int count = Fid(root, 2, 1, "", 10);
        count += Fid(root[count..], 2, 3, "readme.txt", 0);
        count += Fid(root[count..], 2, 4, "資料", 2, true);
        var ad = new byte[16];
        Address(ad, 0, 2, count);
        Entry(origin + 1, 1, 4, 0, count, ad.AsSpan(0, 8));
        Entry(origin + 3, 3, 5, 3, 6, "inline"u8);
        var sub = At(origin + 5);
        count = Fid(sub, 5, 1, "", 10);
        count += Fid(sub[count..], 5, 6, "日本語.bin", 0, true);
        Address(ad, 0, 5, count);
        Entry(origin + 4, 4, 4, 1, count, ad);
        Address(ad, 0, 7, 11);
        Entry(origin + 6, 6, 5, 1, 11, ad);
        "sector-data"u8.CopyTo(At(origin + 7));
        return image;
    }

    internal static void Run(string root, Action<string, Action> test)
    {
        root = Path.Combine(root, "task069-udf");
        void Read(byte[] image, byte[]? expectedLargeFile = null)
        {
            Directory.CreateDirectory(root);
            string path = Path.Combine(root, "mapping.udf");
            File.WriteAllBytes(path, image);
            using var reader = new DiscSectorReader(new TrackInfo(1, path, 0, image.Length / Block, TrackMode.Mode1, Block));
            var contents = UdfDiscFileSystem.Read(reader, root, default);
            if (contents?.Files.Count != Expected.Count) throw new Exception("Unexpected UDF directory");
            foreach (var file in contents.Files)
            {
                if (expectedLargeFile != null && file.Name == "資料/日本語.bin" && file.Extents.Count != 3)
                    throw new Exception("Nonadjacent UDF extents were lost");
                var data = file.InlineData ?? new byte[file.Length];
                int offset = 0;
                foreach (var extent in file.Extents)
                {
                    if (!extent.Zero) reader.ReadExactly(extent.Offset, data.AsSpan(offset, (int)extent.Length));
                    offset += (int)extent.Length;
                }
                var expected = expectedLargeFile != null && file.Name == "資料/日本語.bin"
                    ? expectedLargeFile : Expected[file.Name];
                if (!expected.AsSpan().SequenceEqual(data)) throw new Exception(file.Name);
            }
        }
        foreach (var map in Enum.GetValues<Map>())
            test($"TASK-069 UDF {map} partition", () => Read(Build(map != Map.LegacyVat, map)));
        foreach (int location in new[] { 511, 767 })
            test($"TASK-069 UDF alternate anchor {location}", () => Read(Build(false, Map.Physical, location)));

        test("TASK-069 UDF damaged primary anchor recovers from N-256", () =>
        {
            var image = Build(false, Map.Physical, 511);
            var primary = image.AsSpan(256 * Block, Block);
            image.AsSpan(511 * Block, Block).CopyTo(primary);
            Dword(primary, 20, 766);
            Tag(primary, 2, 256, 512, false);
            primary[4] ^= 1;
            Read(image);
        });
        test("TASK-069 UDF nonadjacent long ADs with an unallocated block", () =>
        {
            var image = Create(true);
            var entry = image.AsSpan((Partition + 6) * Block);
            byte[] expected = new byte[2 * Block + 11];
            expected.AsSpan(0, Block).Fill(0xa5);
            "sector-data"u8.CopyTo(expected.AsSpan(2 * Block));
            expected.AsSpan(0, Block).CopyTo(image.AsSpan((Partition + 12) * Block));
            Dword(entry, 56, expected.Length);
            Dword(entry, 64, expected.Length);
            Dword(entry, 72, 2);
            Dword(entry, 212, 48);
            entry[216..232].CopyTo(entry[248..]);
            Dword(entry, 216, Block);
            Dword(entry, 220, 12);
            Dword(entry, 232, unchecked((int)0x80000800));
            Tag(entry, 266, 6, 264, true);
            Read(image, expected);
        });

        test("TASK-069 UDF reserve VDS after invalid primary", () =>
        {
            var image = Create();
            var anchor = image.AsSpan(256 * Block);
            anchor[16..24].CopyTo(anchor[24..]);
            Dword(anchor, 20, 766);
            Tag(anchor, 2, 256, 512, false);
            Read(image);
        });
        test("TASK-069 UDF metadata mirror after damaged primary ICB", () =>
        {
            var image = Build(true, Map.Metadata);
            var logical = image.AsSpan(259 * Block);
            Dword(logical, 446 + 44, 1);
            Dword(logical, 446 + 40, 2);
            Tag(logical, 6, 259, 510, true);
            Read(image);
        });
        test("TASK-069 UDF allocation descriptor continuation", () =>
        {
            var image = Create();
            var entry = image.AsSpan((Partition + 6) * Block);
            var continuation = image.AsSpan((Partition + 8) * Block);
            entry[176..192].CopyTo(continuation[24..]);
            Dword(continuation, 20, 16);
            Tag(continuation, 258, 8, 40, false);
            Dword(entry, 176, unchecked((int)0xc0000800));
            Dword(entry, 180, 8);
            Tag(entry, 261, 6, 192, false);
            Read(image);
        });

        void Reject(string reason, Action<byte[]> corrupt) => test("TASK-069 UDF rejects " + reason, () =>
        {
            var image = Create();
            corrupt(image);
            try { Read(image); }
            catch (InvalidDataException) { return; }
            throw new Exception("Accepted " + reason);
        });
        Reject("out-of-partition AD", image =>
        {
            var entry = image.AsSpan((Partition + 6) * Block);
            Dword(entry, 180, 160);
            Tag(entry, 261, 6, 192, false);
        });
        Reject("directory cycle", image =>
        {
            var fid = image.AsSpan((Partition + 2) * Block + 92);
            Dword(fid, 24, 1);
            Tag(fid, 257, 2, 44, false);
        });
        Reject("unsafe CS0 name", image =>
        {
            var fid = image.AsSpan((Partition + 2) * Block + 40);
            "../bad.txt"u8.CopyTo(fid[39..]);
            Tag(fid, 257, 2, 52, false);
        });
        Reject("invalid descriptor checksum", image => image[(Partition + 6) * Block + 4] ^= 1);
        Reject("invalid descriptor CRC", image => image[(Partition + 6) * Block + 180] ^= 1);
        Reject("truncated inline data", image =>
        {
            var entry = image.AsSpan((Partition + 3) * Block);
            Dword(entry, 56, 7);
            Tag(entry, 261, 3, 182, false);
        });
    }
}

using System.Buffers.Binary;
using System.IO;
using System.Text;

internal static class Task069TocFixtures
{
    internal static IReadOnlyList<string> Create(string directory, byte[] cookedIso, byte[] pcm)
    {
        Directory.CreateDirectory(directory);
        return [
            Mds(directory, cookedIso, pcm, 2352),
            Mds(directory, cookedIso, pcm, 2448),
            Ccd(directory, cookedIso, pcm),
            C2d(directory, cookedIso, pcm, false),
            C2d(directory, cookedIso, pcm, true),
            Nrg(directory, cookedIso, pcm, false, false),
            Nrg(directory, cookedIso, pcm, true, false),
            Nrg(directory, cookedIso, pcm, false, true),
            Nrg(directory, cookedIso, pcm, true, true),
            Cdi(directory, cookedIso, pcm, 4),
            Cdi(directory, cookedIso, pcm, 5),
            Cdi(directory, cookedIso, pcm, 6)
        ];
    }

    internal static IReadOnlyList<string> CreateMalformed(string directory)
    {
        var files = Create(directory, new byte[32 * 2048], new byte[2352]);
        foreach (string path in files)
        {
            using var file = File.OpenWrite(path);
            switch (Path.GetExtension(path))
            {
                case ".mds":
                    file.Position = 80;
                    file.Write(BitConverter.GetBytes(uint.MaxValue));
                    break;
                case ".ccd":
                    file.SetLength(0);
                    file.Write("[CloneCD]\n[Entry 0]\nPoint=1\nControl=4\nPLBA=-1\n"u8);
                    break;
                case ".c2d":
                    file.Position = 196 + 12;
                    file.Write(BitConverter.GetBytes(long.MaxValue));
                    break;
                case ".nrg":
                    file.SetLength(file.Length - 1);
                    break;
                case ".cdi":
                    file.Position = file.Length - 4;
                    file.Write(BitConverter.GetBytes(uint.MaxValue));
                    break;
            }
        }
        return files;
    }

    private static byte[] Raw(byte[] iso, byte[] pcm, int stride)
    {
        int sectors = iso.Length / 2048;
        var bytes = new byte[(sectors + pcm.Length / 2352) * stride];
        for (int i = 0; i < bytes.Length / stride; i++)
        {
            Span<byte> frame = bytes.AsSpan(i * stride, stride);
            if (i < sectors)
            {
                frame.Slice(1, 10).Fill(0xff);
                frame[15] = 1;
                iso.AsSpan(i * 2048, 2048).CopyTo(frame[16..]);
            }
            else pcm.AsSpan((i - sectors) * 2352, 2352).CopyTo(frame);
            frame[2352..].Fill(0xda);
        }
        return bytes;
    }

    private static string Ccd(string directory, byte[] iso, byte[] pcm)
    {
        string path = Path.Combine(directory, "clone.ccd");
        File.WriteAllBytes(Path.ChangeExtension(path, ".img"), Raw(iso, pcm, 2352));
        File.WriteAllText(path, $"""
            [CloneCD]
            Version=3
            [Disc]
            TocEntries=5
            Sessions=1
            DataTracksScrambled=0
            [Entry 0]
            Session=1
            Point=0xa0
            PMin=1
            [Entry 1]
            Session=1
            Point=0xa1
            PMin=2
            [Entry 2]
            Session=1
            Point=0xa2
            PLBA={iso.Length / 2048 + pcm.Length / 2352}
            [Entry 3]
            Session=1
            Point=0x01
            Control=0x04
            PLBA=0
            [Entry 4]
            Session=1
            Point=0x02
            Control=0
            PLBA={iso.Length / 2048}
            [TRACK 1]
            MODE=1
            INDEX 1=0
            [TRACK 2]
            MODE=0
            INDEX 1={iso.Length / 2048}
            """);
        return path;
    }

    internal static string Mds(string directory, byte[] iso, byte[] pcm, int stride)
    {
        string path = Path.Combine(directory, $"alcohol{stride}.mds");
        byte[] raw = Raw(iso, pcm, stride);
        File.WriteAllBytes(Path.ChangeExtension(path, ".mdf"), raw);
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("MEDIA DESCRIPTOR"u8);
        writer.Write((ushort)0x0501);
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.BaseStream.Position = 80;
        writer.Write(88);
        writer.Write(0);
        writer.Write(-150);
        writer.Write(raw.Length / stride);
        writer.Write((ushort)1);
        writer.Write((byte)5);
        writer.Write((byte)3);
        writer.Write((ushort)1);
        writer.Write((ushort)2);
        writer.Write(0);
        writer.Write(112);
        const int extra = 112 + 5 * 80;
        for (int i = 0; i < 5; i++)
        {
            int entry = 112 + 80 * i;
            writer.BaseStream.Position = entry;
            writer.Write((byte)(i == 4 ? 0xa9 : 0xaa));
            writer.Write((byte)(stride == 2448 ? 8 : 0));
            writer.Write((byte)(i == 4 ? 0x10 : 0x14));
            writer.Write((byte)0);
            writer.Write((byte)(i < 3 ? 0xa0 + i : i - 2));
            if (i < 3) continue;
            writer.BaseStream.Position = entry + 12;
            writer.Write(extra + (i - 3) * 8);
            writer.Write((ushort)stride);
            writer.BaseStream.Position = entry + 36;
            int lba = i == 3 ? 0 : iso.Length / 2048;
            writer.Write(lba);
            writer.Write((long)lba * stride);
            writer.Write(1);
            writer.Write(extra + 16);
        }
        writer.BaseStream.Position = extra;
        writer.Write(150);
        writer.Write(iso.Length / 2048);
        writer.Write(0);
        writer.Write(pcm.Length / 2352);
        writer.Write(extra + 32);
        writer.Write(1);
        writer.Write(0L);
        writer.Write(Encoding.Unicode.GetBytes("*.mdf\0"));
        return path;
    }

    private static string C2d(string directory, byte[] iso, byte[] pcm, bool roxio)
    {
        string path = Path.Combine(directory, roxio ? "roxio.c2d" : "adaptec.c2d");
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write(roxio ? "Roxio Image File Format 3.0"u8 : "Adaptec CeQuadrat VirtualCD File"u8);
        writer.BaseStream.Position = 32;
        writer.Write((ushort)196);
        writer.BaseStream.Position = 50;
        writer.Write((ushort)3);
        writer.Write(0);
        writer.Write(196);
        writer.BaseStream.Position = 196;
        const int offset = 196 + 3 * 44;
        int sectors = iso.Length / 2048;
        WriteIndex(1, 1, 0, sectors - 2, offset);
        WriteIndex(1, 2, sectors - 1, sectors - 1, uint.MaxValue);
        WriteIndex(2, 1, sectors, sectors + pcm.Length / 2352 - 1, offset + iso.Length);
        writer.Write(iso);
        writer.Write(pcm);
        return path;

        void WriteIndex(byte point, byte index, int start, int end, long imageOffset)
        {
            writer.Write(44);
            writer.Write(start);
            writer.Write(end);
            writer.Write(imageOffset);
            writer.Write(point == 1 ? 2048 : 2352);
            writer.Write(new byte[12]);
            writer.Write((byte)(point == 1 ? 4 : 0));
            writer.Write((byte)1);
            writer.Write(point);
            writer.Write(index);
            writer.Write((byte)(point == 1 ? 1 : 0));
            writer.Write(new byte[3]);
        }
    }

    private static string Nrg(string directory, byte[] iso, byte[] pcm, bool wide, bool dao)
    {
        string path = Path.Combine(directory, $"nero{(wide ? 2 : 1)}-{(dao ? "dao" : "tao")}.nrg");
        using var writer = new BinaryWriter(File.Create(path));
        if (dao) writer.Write(new byte[2048]);
        long dataStart = writer.BaseStream.Position;
        writer.Write(iso);
        long audioStart = writer.BaseStream.Position;
        writer.Write(pcm);
        long toc = writer.BaseStream.Position;
        if (dao)
        {
            writer.Write(wide ? "CUEX"u8 : "CUES"u8);
            Big(4 * 8);
            Cue(0x41, 0, 0, -150);
            Cue(0x41, 1, 1, 0);
            Cue(0x01, 2, 1, iso.Length / 2048);
            Cue(0x01, 0xaa, 1, iso.Length / 2048 + pcm.Length / 2352);
            writer.Write(wide ? "DAOX"u8 : "DAOI"u8);
            int length = 22 + 2 * (wide ? 42 : 30);
            Big(length);
            writer.Write(length);
            writer.Write(new byte[16]);
            writer.Write((byte)1);
            writer.Write((byte)2);
        }
        else
        {
            writer.Write(wide ? "ETN2"u8 : "ETNF"u8);
            Big(2 * (wide ? 32 : 20));
        }
        Track(dataStart, audioStart, 0, 0);
        Track(audioStart, toc, 7, iso.Length / 2048);
        writer.Write("END!"u8);
        Big(0);
        writer.Write(wide ? "NER5"u8 : "NERO"u8);
        Address(toc);
        return path;

        void Big(int value) => writer.Write(BinaryPrimitives.ReverseEndianness(value));
        void Address(long value)
        {
            if (wide) writer.Write(BinaryPrimitives.ReverseEndianness(value));
            else Big((int)value);
        }
        void Track(long start, long end, byte mode, int lba)
        {
            if (dao)
            {
                writer.Write(new byte[12]);
                writer.Write(BinaryPrimitives.ReverseEndianness((ushort)(mode == 7 ? 2352 : 2048)));
                writer.Write(mode);
                writer.Write(new byte[] { 0, 0, 1 });
                Address(mode == 7 ? start : 0);
                Address(start);
                Address(end);
            }
            else
            {
                Address(start);
                Address(end - start);
                Big(mode);
                Big(lba);
                Big(0);
                if (wide) Big((int)(end - start) / (mode == 7 ? 2352 : 2048));
            }
        }
        void Cue(byte control, byte point, byte index, int lba)
        {
            writer.Write(control);
            writer.Write(point);
            writer.Write(index);
            writer.Write((byte)0);
            if (wide) Big(lba);
            else
            {
                int frames = lba + 150;
                writer.Write((byte)0);
                writer.Write(Bcd(frames / 4500));
                writer.Write(Bcd(frames / 75 % 60));
                writer.Write(Bcd(frames % 75));
            }
        }
    }

    private static byte Bcd(int value) => (byte)(value / 10 * 16 + value % 10);

    private static string Cdi(string directory, byte[] iso, byte[] pcm, int version)
    {
        string path = Path.Combine(directory, $"discjuggler{version}.cdi");
        using var writer = new BinaryWriter(File.Create(path));
        bool pq = version == 6;
        writer.Write(new byte[pq ? 2368 : 2048]);
        writer.Write(pq ? Raw(iso, [], 2368) : iso);
        writer.Write(new byte[pq ? 2368 : 2352]);
        writer.Write(pq ? Raw([], pcm, 2368) : pcm);
        int toc = (int)writer.BaseStream.Position;
        writer.Write((ushort)1);
        writer.Write((ushort)2);
        Track(1, 0, iso.Length / 2048);
        Track(0, iso.Length / 2048 + 1, pcm.Length / 2352);
        writer.Write(new byte[version == 4 ? 12 : 13]);
        writer.Write(0x80000000u + (uint)version);
        writer.Write(version == 6 ? (int)writer.BaseStream.Position + 4 - toc : toc);
        return path;

        void Track(int mode, int lba, int length)
        {
            writer.Write(0);
            for (int i = 0; i < 2; i++)
                writer.Write(new byte[] { 0, 0, 1, 0, 0, 0, 255, 255, 255, 255 });
            writer.Write(0);
            writer.Write((byte)5);
            writer.Write("d.bin"u8);
            writer.Write(new byte[23]);
            writer.Write((ushort)2);
            writer.Write(1);
            writer.Write(length);
            writer.Write(new byte[6]);
            writer.Write(mode);
            writer.Write(new byte[8]);
            writer.Write(mode == 1 ? 0 : 1);
            writer.Write(lba);
            writer.Write(1 + length);
            writer.Write(new byte[16]);
            writer.Write(pq ? 3 : mode == 1 ? 0 : 2);
            writer.Write(new byte[29]);
            if (version == 4) return;
            writer.Write(new byte[5]);
            writer.Write(version == 6 ? -1 : 0);
            if (version == 6) writer.Write(new byte[78]);
        }
    }
}

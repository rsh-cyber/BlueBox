using System.Buffers.Binary;
using System.Globalization;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadAdditional(DirectoryReader r, string tag)
    {
        switch (tag)
        {
            case "DAF1": case "DAF2": Den(r, tag == "DAF2"); break;
            case "FFA/JDAT": Jordan(r); break;
            case "FFA/ARC": Ffa(r); break;
            case "DRS": Drs(r); break;
            case "PX/IVORY": Ivory(r); break;
            case "PAK/ScrPlayer": ScrPlayer(r); break;
            case "SPD/SLG": Slg(r); break;
            case "PKG/ARCHIVE": TailPackage(r); break;
            case "SUD": Sud(r); break;
            case "IFP": Ifp(r); break;
            case "BIN/Xuse": XuseBin(r); break;
            case "GD/Xuse": XuseGd(r); break;
            case "XARC/XUSE": XuseXarc(r); break;
            case "VOL/ELF": ElfVolume(r); break;
            case "ARC/ADVSYS3": case "ARC/TYPES": StreamRecords(r, tag == "ARC/ADVSYS3"); break;
            case "DAT/BLD": BellTable(r); break;
            case "DAT/BR": RainbowTable(r); break;
            case "PAC/VC": ValkyrieTable(r); break;
            case "DAT/TRIANGLE": TriangleTable(r); break;
            case "FL2/AARU": case "FL3/AARU": case "ML2": VariableNames(r, tag); break;
            case "X/AKATOMBO": case "DAT/W/VOICE": SimpleOffsets(r, tag == "X/AKATOMBO"); break;
            case "DAT/PACK": case "BND/IDX": case "PAC/IDX": ExternalFixed(r, tag); break;
            case "PEL": case "DAT/YOUKAI/2": SequentialEntries(r, tag == "PEL"); break;
            case "PAQ/FORCE": ForcePaq(r); break;
            case "DAT/PAC": KeroPac(r); break;
            case "FLK": Liddell(r); break;
            case "PAC/PLANTECH": SingleBitmap(r); break;
            case "BCD": case "DAT/MIRIS": ExternalText(r, tag); break;
            case "ARC/WITCH": Witch(r); break;
            case "DAT/yanepkEx": case "DAT/yanepkDx": Yaneurao(r, tag.EndsWith("Ex", StringComparison.Ordinal)); break;
            case "DAT/YOUKAI/3": YoukaiVoice(r); break;
            case "WSM1": Wsm1(r); break;
            case "AM2": Am2(r); break;
            default: EngineDirectory(r,tag);break;
        }
    }

    private static uint Number(string? text)
    {
        Check(uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out uint n));
        return n;
    }

    private static byte[] Sidecar(DirectoryReader r, string filename)
    {
        string path = CatalogArchives.SafeName(filename);
        Check(!path.Contains('/'));
        var info = new FileInfo(Path.Combine(Path.GetDirectoryName(r.PathName)!, path));
        Check(info.Exists && (info.Attributes & FileAttributes.ReparsePoint) == 0 && info.Length is >0 and <= 32*1024*1024);
        return File.ReadAllBytes(info.FullName);
    }

    private static void Den(DirectoryReader r, bool v2)
    {
        long origin;
        long start;
        uint key = 0;
        byte[] table;
        int count, nameAt;
        if (v2)
        {
            key = (uint)(r.Byte(32)<<24 | r.Byte(37)<<16 | r.Byte(42)<<8 | r.Byte(47));
            count = Count(r.Dword(8)^key);
            int packed = checked((int)(r.Dword(16)^key));
            int unpacked = checked((int)(r.Dword(20)^key));
            bool compressed = r.Dword(24) == 1;
            start = compressed ? 48L+packed : r.Dword(28)^key;
            table = compressed ? LegacyCompression.Inflate(r.Read(48, packed), r.Cancellation, unpacked) : r.Read(48, unpacked);
            origin = start;
            nameAt = 52;
        }
        else
        {
            count = Count(r.Dword(8));
            long index = r.Dword(4);
            start = r.Dword(16);
            Check(index >= 20 && start > index);
            table = r.Read(index, checked((int)(start-index)));
            origin = 0;
            nameAt = 24;
        }
        int pos = 0;
        for (int i = 0; i < count; i++)
        {
            Check(pos <= table.Length - nameAt);
            var rest = table.AsSpan(pos);
            int rowSize = checked((int)(U32(rest)^key));
            Check(rowSize > nameAt && rowSize <= rest.Length && rowSize - nameAt <= 1024);
            string name = CString(rest[nameAt..rowSize]);
            long at = origin+(U32(rest[4..])^key);
            long size = U32(rest[8..])^key;
            bool compressed = U32(rest[(nameAt-4)..]) != 0;
            int expanded = compressed ? checked((int)(U32(rest[12..])^key)) : 0;
            Check(at >= start);
            r.Add(name, at, size, compressed ? Storage.Zlib : Storage.Plain, expanded);
            pos += rowSize;
        }
    }

    private static void Jordan(DirectoryReader r)
    {
        long table = r.Dword(0);
        Check(table >= 4);
        int count = Whole(r.Length-table, 52);
        for (int i = 0; i < count; i++)
        {
            var row = r.Read(table+i*52L, 52);
            long offset = 4L+U32(row.AsSpan(32)), size = U32(row.AsSpan(36));
            AddFfaMember(r,CString(row.AsSpan(0,32)),offset,size,table);
        }
    }

    private static void Ffa(DirectoryReader r)
    {
        var magic = r.Read(0,10);
        Check(At(magic, "M2TYPE_WAV"u8) || At(magic, "M2T_BMP"u8) || At(magic, "M2T_WORD"u8));
        long bytes = r.Dword(r.Length-12);
        int count = Count(r.Dword(r.Length-8));
        long table = r.Length-20-bytes;
        Check(table >= 10 && bytes >= count*24L);
        for (int i = 0; i < count; i++)
        {
            var row = r.Read(table+i*24L,24);
            long offset = U32(row.AsSpan(16)), size = U32(row.AsSpan(20));
            Check(size <= table-offset);
            r.Add(CString(row.AsSpan(0,16)), offset, size);
        }
    }

    private static void Drs(DirectoryReader r)
    {
        int bytes = r.Word(0);
        int count = Count(Whole(bytes,16)-1);
        var table = r.Read(2,bytes);
        Check(table[0] > 32);
        long current = U32(table.AsSpan(12));
        Check(current >= 2+bytes);
        for (int i = 0; i < count; i++)
        {
            int pos = i*16;
            long next = U32(table.AsSpan(pos+28));
            r.Add(CString(table.AsSpan(pos,12)),current,next-current);
            current = next;
        }
    }

    private static void Ivory(DirectoryReader r)
    {
        Check(r.Dword(4) == r.Length);
        for (long pos = 8; pos < r.Length;)
        {
            var header = r.Read(pos,12);
            Check(At(header,"cTRK"u8));
            long length = U32(header.AsSpan(4));
            Check(length >= 32);
            r.Add($"{r.Stem}#{U32(header.AsSpan(8)):D4}.trk",pos,length);
            pos += length;
        }
    }

    private static readonly uint[] ScrPlayerKey = [0x305325a0,0x306f308c,0x672c5742,0x5c0b5343,0x8457306e,0x72694f5c,0x30423067,0x308b];

    private static void ScrPlayer(DirectoryReader r)
    {
        var table = r.Read(8,checked((int)r.Dword(4)));
        Check(table.Length >= 16);
        int kind = r.Byte(3);
        Check(kind == 'k' || kind == '2');
        if (kind == '2')
        {
            Check(table.Length % 4 == 0);
            for (int i = 0; i < table.Length; i += 4)
                BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(i), U32(table.AsSpan(i)) ^ ScrPlayerKey[(i / 4) % ScrPlayerKey.Length]);
        }
        bool align8 = false;
        int possible = (table[8]+9)/8*8+8;
        if (possible <= table.Length-4)
            align8 = (U32(table)+U32(table.AsSpan(4))+7L)/8*8 == U32(table.AsSpan(possible));
        if (align8)
        {
            try { Parse(8); return; }
            catch (InvalidDataException) { r.Rows.Clear(); }
        }
        Parse(4);

        void Parse(int align)
        {
            int pos=0;
            while (pos < table.Length)
            {
                Check(pos <= table.Length - 4);
                var row = table.AsSpan(pos);
                long offset = U32(row);
                if (offset == 0) break;
                Check(row.Length >= 9 && offset >= 8+table.Length);
                int length = row[8], rowSize = (length+1+align)/align*align+8;
                Check(length>0 && rowSize<=row.Length && length<=rowSize-9);
                r.Add(CString(row.Slice(9,length)),offset,U32(row[4..]));
                pos += rowSize;
            }
            Check(r.Rows.Count>0);
        }
    }

    private static void Slg(DirectoryReader r)
    {
        byte[] index = Sidecar(r,r.Stem+".spl");
        Check(index.Length >= 48 && At(index,"SFP\0"u8));
        uint align = U32(index.AsSpan(12));
        int names = checked((int)U32(index.AsSpan(32)));
        Check(align > 0 && names <= index.Length);
        int count = Whole(names-32,16);
        for (int i = 0; i < count; i++)
        {
            int row = 32+i*16;
            int name = checked((int)U32(index.AsSpan(row)));
            Check(name >= names && name < index.Length);
            long offset = checked((long)U32(index.AsSpan(row+8))*align);
            r.Add(CString(index.AsSpan(name,Math.Min(index.Length-name,1024)),true),offset,U32(index.AsSpan(row+4)));
        }
    }

    private static void TailPackage(DirectoryReader r)
    {
        int count = Count(r.Dword(4));
        for (int i = 0; i < count; i++)
        {
            long offset = r.Dword(8+i*8L), size = r.Dword(12+i*8L);
            Check(offset >= 8+count*8L);
            string name = $"{r.Stem}#{i:D4}";
            r.Add(r.Stem.Equals("cg",StringComparison.OrdinalIgnoreCase) ? name : r.Auto(name,offset,size),offset,size);
        }
    }

    private static void Sud(DirectoryReader r)
    {
        int records=0;
        for (long pos=0; pos < r.Length;)
        {
            r.Cancellation.ThrowIfCancellationRequested();
            Check(++records<=200000);
            long size = r.Dword(pos);
            Check(size <= r.Length-pos-4);
            if (size != 0)
            {
                bool ogg=size>=4 && At(r.Read(pos+4,4),"OggS"u8);
                Check(ogg || r.Rows.Count>0);
                if(ogg)r.Add($"{r.Rows.Count:D5}.ogg",pos+4,size);
            }
            pos += size+4;
        }
    }

    private static void Ifp(DirectoryReader r)
    {
        Check(r.Dword(16) == 1);
        int count = Count(Whole(r.Dword(24),16)-1);
        long tableEnd=32+16L*count;
        for (int i = 0; i < count; i++)
        {
            var row = r.Read(32+i*16L,16);
            int type = U16(row);
            if (type == 0) continue;
            string stem = $"{r.Stem}#{i:D5}";
            string categoryExtension = type switch { 11=>".bmp",12=>".png",13=>".jpg",_=>"" };
            long offset = U32(row.AsSpan(4)), size = U32(row.AsSpan(8)), mask = U32(row.AsSpan(12));
            Check(offset >= tableEnd);
            r.Add(stem+categoryExtension,offset,size);
            if (U16(row.AsSpan(2)) == 11 && mask != 0) r.Add(stem+"M.bmp",offset+size,mask);
        }
    }

    private static void XuseBin(DirectoryReader r)
    {
        long start = r.Dword(8), last = 0;
        Check(start > 20 && start < r.Length);
        int count = Whole(start-4,16);
        for (int i = 0; i < count; i++)
        {
            long size = r.Dword(4+i*16L), offset = r.Dword(8+i*16L);
            if (offset == 0) break;
            Check(offset > last && offset >= start);
            string name = $"{r.Stem}#{i:D4}";
            // The Xuse BIN directory synthesizes this extension before the payload's WAV header is examined.
            name = size >= 4 && At(r.Read(offset,4),"RIFF"u8) ? name+".koe" : r.Auto(name,offset,size);
            r.Add(name,offset,size);
            last = offset;
        }
    }

    private static void XuseGd(DirectoryReader r)
    {
        Check((r.Word(0) & 0xffff) != 0x5a4d);
        Count(r.Dword(0));
        var table = Sidecar(r,r.Stem+".dll");
        int count = Whole(table.Length-4,8);
        long last = 3;
        for (int i = 0; i < count; i++)
        {
            long offset = U32(table.AsSpan(4+i*8)), size = U32(table.AsSpan(8+i*8));
            Check(offset > last);
            r.Add(r.Auto($"{r.Stem}#{i:D5}",offset,size),offset,size);
            last = offset;
        }
    }

    private static void XuseXarc(DirectoryReader r)
    {
        int count = Count(r.Dword(4));
        Check(r.Dword(8) == 10L+4L*count);
        for (int i = 0; i < count; i++)
        {
            long pos = r.Dword(8+4L*i);
            byte[] fields = r.Read(pos,32);
            Check(pos >= 10L+4L*count && At(fields,"DATA"u8));
            int nameLength = U16(fields.AsSpan(24));
            byte[] name = r.Read(pos+32,nameLength,1024);
            for (int j = 0; j < name.Length; j++) name[j] = (byte)((name[j]>>4) | (name[j]<<4));
            r.Add(Japanese.GetString(name),pos+34+nameLength,U32(fields.AsSpan(28)));
        }
    }

    private static void Am2(DirectoryReader r)
    {
        int count=Count(r.Dword(4));
        long start=12L+r.Dword(0);
        Check(start>=12+12L*count && start<r.Length);
        for(int i=0;i<count;i++)
        {
            long row=12+12L*i;
            r.Add($"{r.Stem}#{i:D4}.MG2",start+r.Dword(row),r.Dword(row+4));
        }
    }

    private static void ElfVolume(DirectoryReader r)
    {
        long start = r.Dword(0), previous = start;
        Check(start >= 16 && start % 16 == 0 && start < r.Length);
        int count = Count(start/4);
        for (int i = 1; i < count; i++)
        {
            long next = r.Dword(i*4L);
            Check(next >= previous && next <= r.Length);
            if (next != previous) r.Add(r.Auto($"{r.Stem}#{i-1:D4}",previous,next-previous),previous,next-previous);
            previous = next;
            if (next == r.Length) break;
        }
    }
}

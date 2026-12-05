using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadSupplementalPack(DirectoryReader reader,string tag)
    {
        switch(tag)
        {
            case "DAT/CRG": RhssCgr(reader);break;
            case "ZLK": NyokenRecords(reader);break;
            case "GX": ScoopArchive(reader);break;
            case "MFS": FusionArchive(reader);break;
            case "QPK": PlayStationQpk(reader);break;
            case "DAT/CPN": MarronIndex(reader);break;
            case "BND": ShapeShifterDirectory(reader);break;
            case "ARC/Tactics/0": TacticsCompanion(reader);break;
            case "PAK/MELTY": MeltyIndex(reader);break;
            case "MCD/TSD": TsdDirectory(reader);break;
            default: ReadMaskedPack(reader,tag);break;
        }
    }

    private static void RhssCgr(DirectoryReader reader)
    {
        int count=Count(reader.Dword(4));
        long end=8+60L*count;
        Check(end<reader.Length);
        for(long index=8;index<end;index+=60)
        {
            byte[] row=reader.Read(index,60);
            long offset=U32(row),length=U32(row.AsSpan(4));
            Check(offset>=end && offset<=reader.Length-length);
            string name=CString(row.AsSpan(8,48));
            bool compressed=length>=80 && At(reader.Read(offset,4),"CMP\0"u8);
            if(compressed)
                reader.Add(name,offset+80,length-80,Storage.InvertedZlib,OutputLength(reader.Dword(offset+76)));
            else reader.Add(name,offset,length);
        }
    }

    private static void NyokenRecords(DirectoryReader reader)
    {
        Check(reader.Dword(4) is >0 and <=100);
        int count=Count(reader.Dword(8));
        long index=12,first=reader.Length;
        for(int i=0;i<count;i++)
        {
            byte[] h=reader.Read(index,14);
            long offset=U32(h),length=U32(h.AsSpan(4));
            bool packed=h[12]!=0;
            int width=h[13];
            Check(width>0 && offset>=12);
            string name=CString(reader.Read(index+14,width));
            uint declared=U32(h.AsSpan(8));
            reader.Add(name,offset,length,packed?Storage.Zlib:Storage.Plain,
                packed && declared!=0?OutputLength(declared):0);
            first=Math.Min(first,offset);
            index+=14+width;
        }
        Check(index<=first);
    }

    private static void ScoopArchive(DirectoryReader reader)
    {
        int count=Count(reader.Word(10));
        long names=16+18L*count,packed=reader.Dword(12);
        Check(count<=short.MaxValue && names<=packed && packed<reader.Length);
        for(long at=16;at<names;at+=18)
        {
            var h=reader.Read(at,18);
            long position=U32(h.AsSpan(2)),offset=U32(h.AsSpan(6)),length=U32(h.AsSpan(10));
            bool zipped=U16(h)>1;
            Check(position>=names && position<packed && offset>=packed);
            string name=reader.CString(position,packed);
            uint declared=U32(h.AsSpan(14));
            reader.Add(name,offset,length,zipped?Storage.Zlib:Storage.Plain,
                zipped && declared!=0?OutputLength(declared):0);
        }
    }

    internal static ReadOnlySpan<byte> FusionSignature=>[119,119,119,119,0x49,0x87,0x47,0x12];

    private static void FusionArchive(DirectoryReader reader)
    {
        long origin=reader.Word(0)==0x5a4d?PeOverlayStart(reader):0;
        Check(At(reader.Read(origin,8),FusionSignature));
        int count=Count(reader.Dword(origin+28));
        long at=origin+32;
        for(int i=0;i<count;i++)
        {
            int chars=reader.Word(at);
            Check(chars is >0 and <=260);
            string name=Unicode.GetString(reader.Read(at+2,2*chars));
            at+=2+2L*chars;
            long size=reader.Dword(at+4);
            at+=8;
            Check(size>0);
            reader.Add(name,at,size,name=="mmfs2.dll"?Storage.Plain:Storage.Zlib);
            at+=size;
        }
    }

    private static long PeOverlayStart(DirectoryReader reader)
    {
        try
        {
            using var input=File.OpenRead(reader.PathName);
            using var pe=new PEReader(input);
            var head=pe.PEHeaders;
            Check(head.PEHeader!=null && !head.SectionHeaders.IsEmpty && head.SectionHeaders.Length<=96);
            long end=head.PEHeader!.SizeOfHeaders;
            foreach(var section in head.SectionHeaders)
            {
                long start=section.PointerToRawData,length=section.SizeOfRawData;
                Check(start>=0 && length>=0 && start<=reader.Length-length);
                end=Math.Max(end,start+length);
            }
            Check(end>0 && end<=reader.Length-32);
            return end;
        }
        catch(BadImageFormatException e)
        {
            throw new InvalidDataException("PE 附带区的段表无效",e);
        }
    }

    private static void PlayStationQpk(DirectoryReader reader)
    {
        byte[] index=Sidecar(reader,reader.Stem+".qpi");
        Check(index.Length>=28 && At(index,"QPI\0"u8));
        int count=Count(U32(index.AsSpan(4)));
        Check(28+8L*count<=index.Length);
        bool texture=reader.Stem.Equals("TGA",StringComparison.OrdinalIgnoreCase);
        var active=new List<(int Ordinal,long Offset,uint Word)>();
        for(int i=0;i<count;i++)
        {
            var h=index.AsSpan(28+i*8,8);
            long offset=U32(h);
            uint word=U32(h[4..]);
            Check(offset<=reader.Length);
            if(word is >0 and <0x80000000)active.Add((i,offset,word));
        }
        for(int i=0;i<active.Count;i++)
        {
            var (original,offset,word)=active[i];
            long next=i+1==active.Count?reader.Length:active[i+1].Offset;
            Check(offset<next);
            string name=AssetOrdinal(reader.Stem,original,5)+(texture?".tga":"");
            if((word&0x40000000)!=0 && next-offset>=12 && At(reader.Read(offset,4),"CZL\0"u8))
            {
                uint stored=reader.Dword(offset+4),length=word&0x3fffffffu;
                Check(stored>0 && stored<=next-offset-12);
                reader.Add(name,offset+12,stored,Storage.Zlib,length==0?0:OutputLength(length));
            }
            else reader.Add(name,offset,next-offset);
        }
    }

    private static readonly Regex CpnRecords=new(@"#(?:\./)?(?<name>[^$]+)\$(?<position>[0-9]+)\*(?<size>[0-9]+)\+",
        RegexOptions.CultureInvariant|RegexOptions.NonBacktracking);

    private static void MarronIndex(DirectoryReader reader)
    {
        byte[] raw=Sidecar(reader,reader.Stem+".cpn");
        Check(raw.Length>=4);
        byte mask=raw[0];
        for(int i=1;i<raw.Length;i++)
        {
            if((i&0xffff)==0)reader.Cancellation.ThrowIfCancellationRequested();
            raw[i]^=mask;
        }
        string lines=Japanese.GetString(raw,1,raw.Length-1);
        int start=lines.IndexOf('#',1);
        Check(start>1 && lines[1..start].Equals(reader.FileName,StringComparison.OrdinalIgnoreCase));
        for(Match entry=CpnRecords.Match(lines,start);entry.Success;entry=entry.NextMatch())
        {
            Check(uint.TryParse(entry.Groups["position"].Value,NumberStyles.None,CultureInfo.InvariantCulture,out uint offset));
            Check(uint.TryParse(entry.Groups["size"].Value,NumberStyles.None,CultureInfo.InvariantCulture,out uint size));
            reader.Add(entry.Groups["name"].Value,offset,size,mask==0?Storage.Plain:Storage.Xor,key:mask);
        }
    }

    private static void ShapeShifterDirectory(DirectoryReader reader)
    {
        int count=Count(reader.Dword(0));
        long floor=4+12L*count;
        Check(reader.Dword(4)==floor && floor<reader.Length);
        string name=reader.Stem.ToUpperInvariant();
        for(int i=0;i<count;i++)
        {
            long p=4+12L*i;
            var row=reader.Read(p,12);
            long offset=U32(row),length=U32(row.AsSpan(8));
            uint expanded=U32(row.AsSpan(4));
            Check(offset>=floor && offset<=reader.Length-length && length>0);
            bool zip=length!=expanded;
            string member=AssetOrdinal(name,i,4);
            if(name is not ("SCR" or "VOICE" or "SE" or "PICT") && length>=4)
            {
                uint signature=reader.Dword(offset);
                if(zip && (signature&0xffff)==0x4d42 || !zip && (signature&0xffff07)==0x4d4207)
                    member+=".bmp";
            }
            reader.Add(member,offset,length,zip?Storage.Lzss:Storage.Plain,zip?OutputLength(expanded):0);
        }
    }

    private static void TacticsCompanion(DirectoryReader reader)
    {
        byte[] index=Sidecar(reader,reader.FileName+".dll");
        int count=Whole(index.Length,70);
        long previous=0;
        for(int i=0;i<count;i++)
        {
            var row=index.AsSpan(i*70,70);
            int end=row[..65].IndexOf((byte)0);
            if(end<0)end=65;
            Check(end>0);
            for(int n=0;n<end;n++)row[n]^=85;
            string name=CString(row[..end]);
            int mode=row[69];
            if(mode is 0 or 1)name=Path.ChangeExtension(name,mode==0?".bmp":".jpg");
            long offset=U32(row[65..]),next=i+1==count?reader.Length:U32(index.AsSpan((i+1)*70+65));
            Check(offset>=previous && next>=offset);
            reader.Add(name,offset,next-offset,mode==3?Storage.Xor:Storage.Plain,key:85);
            previous=next;
        }
    }

    private static void MeltyIndex(DirectoryReader reader)
    {
        long end=reader.Length-8;
        int count=Count(reader.Dword(end));
        long at=end-reader.Dword(end+4),payload=at;
        Check(at>0);
        for(int i=0;i<count;i++)
        {
            var row=reader.Read(at,16);
            long offset=U32(row),size=U32(row.AsSpan(4)),chars=U32(row.AsSpan(12));
            uint expanded=U32(row.AsSpan(8));
            Check(chars is >0 and <=256 && at+16+2*chars<=end && offset<=payload-size);
            string name=Unicode.GetString(reader.Read(at+16,2*(int)chars));
            bool zip=expanded!=uint.MaxValue;
            reader.Add(name,offset,size,zip?Storage.Zlib:Storage.Plain,zip && expanded!=0?OutputLength(expanded):0);
            at+=16+2*chars;
        }
        Check(at==end);
    }

    private static void TsdDirectory(DirectoryReader reader)
    {
        long tail=reader.Length-8;
        long start=reader.Dword(tail);
        int count=Count(reader.Dword(tail+4));
        Check(start>=11 && start+8L*count<=tail);
        for(int i=0;i<count;i++)
        {
            long at=start+8L*i,offset=reader.Dword(at),size=reader.Dword(at+4);
            Check(offset>=11 && offset<=start-size);
            Storage method=Storage.Plain;
            if(size>=54 && reader.Word(offset)==0 && reader.Dword(offset+2)==size && reader.Dword(offset+14)==40)
                method=Storage.BmMarker;
            reader.Add(AssetOrdinal(reader.Stem,i,4),offset,size,method);
        }
    }
}

using System.Globalization;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void StreamRecords(DirectoryReader r, bool addExtension)
    {
        if (addExtension) Check(r.FileName.StartsWith("arc",StringComparison.OrdinalIgnoreCase));
        for (long pos=0; pos<r.Length;)
        {
            long size=r.Dword(pos);
            if (size==0)
            {
                Check(r.Length-pos==4);
                break;
            }
            int nameSize=r.Word(pos+8);
            Check(nameSize is >0 and <=256);
            string name=CString(r.Read(pos+10,nameSize));
            long offset=pos+10+nameSize;
            if (addExtension)
                name=size>=7 && At(r.Read(offset+4,3),"GWD"u8)?Path.ChangeExtension(name,".gwd"):r.Auto(name,offset,size);
            r.Add(name,offset,size);
            pos=offset+size;
        }
    }

    private static void BellTable(DirectoryReader r)
    {
        var version=CString(r.Read(4,4)).TrimEnd('\x1a');
        Check(version is "0" or "1" or "12" or "3");
        int count=Count(r.Word(8));
        long table=r.Dword(10), start=16;
        Check(table>=16);
        for (int i=0;i<count;i++)
        {
            var row=r.Read(table+16L*i,16);
            long size=U32(row.AsSpan(12));
            Check(size<=table-start);
            r.Add(CString(row.AsSpan(0,12)),start,size);
            start+=size;
        }
    }

    private static void RainbowTable(DirectoryReader r)
    {
        int count=Count(r.Dword(8));
        long start=r.Dword(12);
        Check(start>=16+4L*count && start<r.Length);
        var offsets=new List<long>(count);
        for (int i=0;i<count;i++)
        {
            uint delta=r.Dword(16+4L*i);
            if (delta!=uint.MaxValue) offsets.Add(start+delta);
        }
        offsets.Sort();
        for (int i=0;i<offsets.Count;i++)
        {
            long at=offsets[i],next=i+1<offsets.Count?offsets[i+1]:r.Length;
            Check(next-at>=36);
            var nameBytes=r.Read(at,36);
            string name=nameBytes[0]!=0?CString(nameBytes):$"{i:D2}_{r.Stem}#{i:D2}";
            if (nameBytes[0]==0 && next-at>=40 && At(r.Read(at+36,4),"_BMD"u8)) name+=".bmd";
            r.Add(name,at+36,next-at-36);
        }
    }

    private static void ValkyrieTable(DirectoryReader r)
    {
        int count=Count(r.Dword(4));
        long start=r.Dword(8);
        Check(r.Dword(12)==r.Length && start>=32+56L*count && start<r.Length);
        for (int i=0;i<count;i++)
        {
            byte[] row=r.Read(32+56L*i,56);
            r.Add(CString(row.AsSpan(0,32)),start+U32(row.AsSpan(36)),U32(row.AsSpan(32)));
        }
    }

    private static void TriangleTable(DirectoryReader r)
    {
        int count=Count(r.Dword(0)-1L);
        long previous=r.Dword(4);
        Check(previous==4L+(count+1)*17L);
        for (int i=0;i<count;i++)
        {
            var row=r.Read(8+i*17L,17);
            long next=U32(row.AsSpan(13));
            r.Add(CString(row.AsSpan(0,13)),previous,next-previous);
            previous=next;
        }
    }

    private static void VariableNames(DirectoryReader r,string tag)
    {
        int count;
        long offset,index;
        int byteLength;
        if (tag=="FL3/AARU")
        {
            offset=r.Word(8);
            index=r.Dword(14);
            byteLength=checked((int)r.Dword(10));
            count=Count(r.Dword(18));
        }
        else
        {
            offset=r.Word(6);
            index=r.Dword(16);
            byteLength=checked((int)r.Dword(12));
            count=tag=="ML2"?Count(r.Dword(8)):Count(r.Word(8));
        }
        long end=index+byteLength;
        long tableStart=index;
        Check(offset>=20 && tableStart>=20 && end<=r.Length);
        for (int i=0;i<count;i++)
        {
            Check(index<=end-4);
            uint size=r.Dword(index);
            if (size==uint.MaxValue) break;
            Check(index<=end-5);
            int nameLength=r.Byte(index+4);
            Check(nameLength>0 && nameLength<=end-index-5);
            string name=CString(r.Read(index+5,nameLength));
            Check(offset>=end || size<=tableStart-offset);
            r.Add(name,offset,size);
            index+=5+nameLength;
            offset+=size;
        }
    }

    private static void SimpleOffsets(DirectoryReader r,bool shortCount)
    {
        int rawAt=shortCount?2:4;
        int count=Count(shortCount?r.Word(0):r.Dword(0));
        long tableEnd=rawAt+4L*(count+1);
        long previous=r.Dword(rawAt);
        Check(previous>=tableEnd && (!shortCount || previous==tableEnd) && r.Dword(tableEnd-4)==r.Length);
        bool audioEvidence=false;
        for (int i=0;i<count;i++)
        {
            long next=r.Dword(rawAt+4L*(i+1));
            string name=$"{r.Stem}#{i:D4}";
            if(!shortCount)
            {
                name+=".wav";
                if(!audioEvidence && next-previous>=12)
                {
                    var header=r.Read(previous,(int)Math.Min(96,next-previous));
                    audioEvidence=At(header,"RIFF"u8) && At(header.AsSpan(8),"WAVE"u8) ||
                        LegacyAudio.Candidate(header,".wav",next-previous)!=null;
                }
            }
            else if (next-previous>=2 && !At(r.Read(previous,2),"FB"u8)) name=r.Auto(name,previous,next-previous);
            r.Add(name,previous,next-previous);
            previous=next;
        }
        // This offset table is shared by unrelated script archives. Require an audio payload.
        Check(shortCount || audioEvidence);
    }

    private static void ExternalFixed(DirectoryReader r,string tag)
    {
        bool aos=tag=="DAT/PACK", pochette=tag=="PAC/IDX";
        byte[] table=Sidecar(r,aos?"index.idx":r.Stem+".idx");
        int width=aos?60:pochette?16:24;
        int count=Whole(table.Length,width);
        for (int i=0;i<count;i++)
        {
            var row=table.AsSpan(i*width,width);
            int nameLength=aos?52:pochette?row[0]:16;
            if (aos && row[0]==0) break;
            Check(nameLength>0 && (!pochette || nameLength<=7));
            string name=CString(row.Slice(pochette?1:0,nameLength));
            uint first=U32(row[^8..]),second=U32(row[^4..]);
            r.Add(name,aos||pochette?first:second,aos||pochette?second:first);
        }
    }

    private static void SequentialEntries(DirectoryReader r,bool pel)
    {
        int count=Count(pel?r.Word(0):r.Dword(0)), nameLength=pel?20:256;
        long at=pel?2:4;
        for (int i=0;i<count;i++)
        {
            byte[] row=r.Read(at,nameLength+4);
            uint size=U32(row.AsSpan(nameLength));
            string name=CString(row.AsSpan(0,nameLength));
            at+=nameLength+4;
            r.Add(name,at,size);
            at+=size;
        }
        Check(pel || at==r.Length);
    }

    private static void ForcePaq(DirectoryReader r)
    {
        int count=Count(r.Dword(0));
        long offset=4+count*8L;
        for (int i=0;i<count;i++)
        {
            long size=r.Dword(8+i*8L);
            r.Add(r.Auto($"{r.Stem}#{i:D4}",offset,size),offset,size);
            offset+=size;
        }
    }

    private static void KeroPac(DirectoryReader r)
    {
        int count=Count(r.Dword(4));
        Check(int.TryParse(r.Stem,NumberStyles.None,CultureInfo.InvariantCulture,out int number) && number>0);
        byte[] index=Sidecar(r,(number-1).ToString("D3",CultureInfo.InvariantCulture)+".dat");
        Check(index.Length>=8+24L*count && index[0]==0x89 && At(index.AsSpan(1),"HDR"u8) && U32(index.AsSpan(4))==count);
        for (int i=0;i<count;i++)
        {
            var row=index.AsSpan(8+i*24,24);
            r.Add(CString(row[..16]),U32(row[20..]),U32(row[16..]));
        }
    }

    private static void Liddell(DirectoryReader r)
    {
        long table=0;
        var row=r.Read(table,16);
        int origin=row[3]*256;
        long offset=U16(row)*16L+origin;
        Check(offset>=32 && offset<r.Length);
        long directoryEnd=offset;
        while (row[4]!=0)
        {
            string name=CString(row.AsSpan(4,12));
            int tail=row[2];
            table+=16;
            Check(table+16<=directoryEnd);
            row=r.Read(table,16);
            long next=(U16(row)+65536L*row[3])*16+origin;
            long size=next-offset+(tail==0?0:tail-16);
            r.Add(name,offset,size);
            offset=next;
        }
    }

    private static void SingleBitmap(DirectoryReader r)
    {
        Check(r.Dword(0)==0 && At(r.Read(8,2),"BM"u8) && r.Dword(4)==r.Dword(10) && r.Dword(4)==r.Length-8);
        r.Add(r.Stem+".BMP",8,r.Length-8);
    }

    private static void ExternalText(DirectoryReader r,string tag)
    {
        if (tag=="DAT/MIRIS")
        {
            byte[] packed=Sidecar(r,r.Stem+"l.dat");
            var text=Japanese.GetString(LegacyCompression.Inflate(packed,r.Cancellation));
            foreach (string row in text.TrimEnd('\r','\n').Split('#',StringSplitOptions.RemoveEmptyEntries))
            {
                var fields=row.Split(',');
                Check(fields.Length==3);
                r.Add(fields[0],Number(fields[2]),Number(fields[1]));
            }
            return;
        }
        using var input=new StringReader(Japanese.GetString(Sidecar(r,r.Stem+".bcl")));
        Check(input.ReadLine()=="[BinaryCombineData]");
        Check(r.FileName.Equals(input.ReadLine(),StringComparison.OrdinalIgnoreCase));
        input.ReadLine();
        while (input.ReadLine() is {} name)
        {
            Check(name.Length>2 && name[0]=='[' && name[^1]==']');
            r.Add(name[1..^1],Number(input.ReadLine()),Number(input.ReadLine()));
            input.ReadLine();
        }
    }

    private static void Witch(DirectoryReader r)
    {
        Check(r.Dword(4)==0);
        for (long pos=16;pos<=r.Length-8;)
        {
            if (!At(r.Read(pos,8),"DIR \0\0\0\0"u8)) break;
            int length=checked((int)r.Dword(pos+12));
            string name=CString(r.Read(pos+40,length,1024));
            r.Add(name,r.Dword(pos+36),r.Dword(pos+32));
            pos+=40+length;
        }
    }

    private static void Yaneurao(DirectoryReader r,bool shortNames)
    {
        int width=shortNames?32:256;
        int count=shortNames?Count(r.Dword(8)):Whole(r.Dword(12+width)-12L,width+12);
        long end=12L+count*(width+12L);
        for (int i=0;i<count;i++)
        {
            var row=r.Read(12+i*(width+12L),width+12);
            long at=U32(row.AsSpan(width));
            uint expanded=U32(row.AsSpan(width+4)),size=U32(row.AsSpan(width+8));
            Check(at>=end);
            bool compressed=expanded!=size;
            r.Add(CString(row.AsSpan(0,width)),at,size,compressed?Storage.Lzss:Storage.Plain,
                compressed?checked((int)expanded):0);
        }
    }

    private static void YoukaiVoice(DirectoryReader r)
    {
        long start=r.Dword(0);
        int count=Count(r.Dword(4));
        Check(start>=8+264L*count);
        for (int i=0;i<count;i++)
        {
            var row=r.Read(8+i*264L,264);
            long offset=U32(row.AsSpan(260));
            Check(offset>=start);
            r.Add(CString(row.AsSpan(0,256)),offset,U32(row.AsSpan(256)));
        }
    }

    private static void Wsm1(DirectoryReader r)
    {
        int count=Count(r.Dword(8)),length=checked((int)r.Dword(4));
        byte[] index=r.Read(0,length);
        Check(length>=16+4L*count && length<r.Length);
        for (int i=0;i<count;i++)
        {
            int pos=checked((int)U32(index.AsSpan(16+i*4)));
            Check(pos>=16+4L*count && pos<length);
            int nameLength=index[pos];
            Check(nameLength>=2 && pos<=length-nameLength-16);
            string name=CString(index.AsSpan(pos+1,nameLength-1));
            var fields=index.AsSpan(pos+nameLength,16);
            int channels=fields[2],bits=fields[3],rate=checked((int)U32(fields[4..]));
            long offset=U32(fields[8..]);
            int size=checked((int)U32(fields[12..]));
            Check(offset>=length && channels is >=1 and <=8 && bits is 8 or 16 or 24 or 32 && rate is >=1000 and <=384000 && size%(channels*(bits/8))==0);
            r.Add(name+".wav",offset,size,Storage.Pcm,rate,channels:channels,bits:bits);
        }
    }
}

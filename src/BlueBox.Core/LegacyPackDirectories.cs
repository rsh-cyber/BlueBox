using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadLegacyPack(DirectoryReader r,string tag)
    {
        switch(tag)
        {
            case "PD":FlyingPack(r);break;
            case "PD/2":FlyingShine2(r);break;
            case "DAT/AGS":AgsArchive(r);break;
            case "DATA/UCOM":UcomDirectory(r);break;
            case "PAN":PanDirectory(r);break;
            case "CDT/UMA":UmaRecords(r);break;
            case "SDT/UMA":UmaSound(r);break;
            case "PAC/TMR-HIRO":TmrDirectory(r);break;
            case "PAC/UMPK":UmUtilityDirectory(r);break;
            case "PK/B-ROOM/E":case "CPC":BRoomDirectory(r,tag=="CPC");break;
            case "DAT/0verflow":SectorDirectory(r);break;
            case "DAT/UNKNOWN":NibbleDirectory(r);break;
            case "ARC/REC":RecDirectory(r);break;
            case "ARC/LSD":LsdSidecar(r);break;
            case "SDA/SD":SquadraDirectory(r);break;
            default:ReadLzssArchive(r,tag);break;
        }
    }

    private static long Offset64(ReadOnlySpan<byte> bytes)=>BinaryPrimitives.ReadInt64LittleEndian(bytes);

    private static void FlyingPack(DirectoryReader r)
    {
        var mark=r.Read(4,4);
        bool masked=At(mark,"Plus"u8);
        Check(masked || At(mark,"Only"u8));
        int count=Count(r.Dword(64));
        long end=72+144L*count;
        Check(end<r.Length);
        for(long row=72;row<end;row+=144)
        {
            var h=r.Read(row,144);
            long at=Offset64(h.AsSpan(128)),length=U32(h.AsSpan(136));
            Check(at>=end);
            r.Add(CString(h.AsSpan(0,128)),at,length,masked?Storage.Xor:Storage.Plain,key:masked?(byte)255:(byte)0);
        }
    }

    private static void FlyingShine2(DirectoryReader r)
    {
        int count=Count(r.Dword(28));
        byte mask=(byte)r.Byte(20);
        long end=32+48L*count;
        Check(end<r.Length);
        for(long row=32;row<end;row+=48)
        {
            var h=r.Read(row,48);
            for(int n=0;n<h.Length;n++)h[n]^=mask;
            var name=CString(h.AsSpan(0,36),true);
            long bias=U32(h.AsSpan(36)),at=U32(h.AsSpan(40))-bias,length=U32(h.AsSpan(44))-bias;
            Check(at>=end && length>=0);
            string extension=Path.GetExtension(name).ToLowerInvariant();
            var method=extension==".ogg" && length>34 || (extension is ".def" or ".dsf") && length>=2?
                Storage.FlyingShine2:Storage.Plain;
            r.Add(name,at,length,method);
        }
    }

    private sealed record AgsMask(string Name,byte Seed,byte Step);
    private sealed record AgsConfiguration(AgsMask[] Known,string[] Encrypted);
    private static readonly Lazy<AgsConfiguration> AgsData = new(()=>{
        using var input=typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.AgsMasks")
            ??throw new InvalidDataException("缺少 AGS 格式参数");
        return JsonSerializer.Deserialize<AgsConfiguration>(input,new JsonSerializerOptions{PropertyNameCaseInsensitive=true})
            ??throw new InvalidDataException("AGS 格式参数读取失败");
    });

    private static void AgsArchive(DirectoryReader r)
    {
        int count=Count(r.Word(4));Check(count<=32767);
        long end=6+24L*count;
        Check(end<r.Length);
        for(long row=6;row<end;row+=24)
        {
            var index=r.Read(row,24);
            long at=U32(index.AsSpan(16)),length=U32(index.AsSpan(20));
            Check(at>=end);
            r.Add(CString(index.AsSpan(0,16)),at,length);
        }
        var config=AgsData.Value;
        if(!config.Encrypted.Contains(r.FileName,StringComparer.OrdinalIgnoreCase))return;
        var candidates=config.Known.Where(p=>p.Name.Equals(r.FileName,StringComparison.OrdinalIgnoreCase))
            .Select(p=>(p.Seed,p.Step)).Append((Seed:(byte)0,Step:(byte)0)).Distinct().ToArray();
        var matching=new List<(byte Seed,byte Step)>();
        var evidence=r.Rows.Where(e=>e.Length>=12 && AgsMediaExtension(e.Name)).Take(12)
            .Select(e=>(Path.GetExtension(e.Name).ToLowerInvariant(),Head:r.Read(e.Offset,(int)Math.Min(64,e.Length)),e.Length)).ToArray();
        foreach(var mask in candidates)
        {
            if(evidence.Length==0)break;
            bool fits=true;
            foreach(var (extension,header,length) in evidence)
            {
                byte[] trial=header.ToArray();
                ApplyAgsMask(trial,mask.Seed,mask.Step,r.Cancellation);
                fits=extension switch
                {
                    ".wav"=>At(trial,"RIFF"u8) && At(trial.AsSpan(8),"WAVE"u8) && U32(trial.AsSpan(4))+8L==length,
                    ".png"=>trial[0]==137 && At(trial.AsSpan(1),"PNG\r\n\u001a\n"u8),
                    ".bmp"=>At(trial,"BM"u8) && U32(trial.AsSpan(2))==length,
                    ".ogg"=>At(trial,"OggS\0"u8),
                    ".jpg"=>At(trial,[255,216,255]),
                    _=>false,
                };
                if(!fits)break;
            }
            if(fits)matching.Add(mask);
        }
        for(int i=0;i<r.Rows.Count;i++)
        {
            Entry entry=r.Rows[i];
            if(matching.Count!=1)r.Rows[i]=entry with{Method=Storage.Unsupported};
            else if(matching[0]!=(0,0))
                r.Rows[i]=entry with{Method=Storage.AgsProgression,Key=matching[0].Seed,Expanded=matching[0].Step};
        }
    }

    private static bool AgsMediaExtension(string name)=>Path.GetExtension(name).ToLowerInvariant() is ".wav" or ".png" or ".bmp" or ".ogg" or ".jpg";

    private static void UcomDirectory(DirectoryReader r)
    {
        byte[] index=Sidecar(r,"data01");
        Check(index.Length>=4 && At(index,"IF"u8));
        int count=Count(U16(index.AsSpan(2)));
        Check(count<=32767 && 4+24L*count<=index.Length);
        for(int n=0;n<count;n++)
        {
            var row=index.AsSpan(4+24*n,24);
            long at=U32(row[16..]);
            Check(at>=2);
            r.Add(CString(row[..16]),at,U32(row[20..]),Storage.UcomPeriodic);
        }
    }

    private static void PanDirectory(DirectoryReader r)
    {
        int count=Count(r.Dword(16));
        long first=r.Length-44L*count;
        Check(first>=20);
        for(long row=first;row<r.Length;row+=44)
        {
            var index=r.Read(row,44);
            int expanded=checked((int)U32(index.AsSpan(32)));
            long at=U32(index.AsSpan(36)),length=U32(index.AsSpan(40));
            Check(expanded is >0 and <=LegacyCompression.MaxOutput && at>=20 && at<=first-length);
            r.Add(CString(index.AsSpan(0,32)),at,length,Storage.Lzss,expanded);
        }
    }

    private static void UmaRecords(DirectoryReader r)
    {
        for(long row=0;row<r.Length;)
        {
            byte[] index=r.Read(row,28);
            long stored=U32(index.AsSpan(20));
            bool compressed=U32(index.AsSpan(24))!=0;
            int expanded=compressed?checked((int)U32(index.AsSpan(16))):0;
            Check(stored>0 && expanded<=LegacyCompression.MaxOutput && (!compressed || expanded>0));
            r.Add(CString(index.AsSpan(0,16)),row+28,stored,compressed?Storage.Lzss:Storage.Plain,expanded);
            row+=28+stored;
        }
    }

    private static void UmaSound(DirectoryReader r)
    {
        for(long row=0;row<r.Length;)
        {
            uint packed=r.Dword(row),length=r.Dword(row+4);
            Check(packed<=1 && length is >0 and <=LegacyCompression.MaxOutput);
            long at=row+8;
            var nameBytes=r.Read(at,(int)Math.Min(1025,r.Length-at));
            int nameLength=Array.IndexOf(nameBytes,(byte)0);
            Check(nameLength>0);
            string name=Path.ChangeExtension(CString(nameBytes.AsSpan(0,nameLength)),".wav");
            at+=nameLength+1;
            int formatLength=checked((int)r.Dword(at));at+=4;
            Check(formatLength is >=16 and <=256 && at<=r.Length-formatLength-length && r.Word(at)>0);
            r.Add(name,at,formatLength+length,Storage.UmaWave,formatLength,key:(byte)packed);
            row=at+formatLength+length;
        }
    }

    private static void TmrDirectory(DirectoryReader r)
    {
        int count=Count(r.Word(0)),names=r.Byte(2);
        long start=r.Dword(3);
        long shortIndex=7+(names+8L)*count;
        bool wide=start==shortIndex+4L*count;
        Check(count<=32767 && names>0 && (wide || start==shortIndex) && start<r.Length);
        int width=names+(wide?12:8);
        for(long row=7;row<start;row+=width)
        {
            byte[] h=r.Read(row,width);
            string name=CString(h.AsSpan(0,names));
            long relative=wide?Offset64(h.AsSpan(names)):U32(h.AsSpan(names));
            long at=checked(start+relative),length=U32(h.AsSpan(width-4));
            Check(at>=start && at<=r.Length-length);
            var media=r.Read(at,(int)Math.Min(length,12));
            var method=Storage.Plain;
            if(At(media,"OggS"u8))name=Path.ChangeExtension(name,".ogg");
            else if(media.Length>0 && media[0] is 1 or 2 && r.Stem.Contains("grd",StringComparison.OrdinalIgnoreCase))
                name=Path.ChangeExtension(name,".grd");
            else if(media.Length>=10 && U16(media.AsSpan(4))==6 && U32(media.AsSpan(6))==0x140050)
            {
                if(r.Stem.Equals("srp",StringComparison.OrdinalIgnoreCase))name=Path.ChangeExtension(name,".srp");
                method=Storage.TmrScript;
            }
            r.Add(name,at,length,method);
        }
    }

    private static void UmUtilityDirectory(DirectoryReader r)
    {
        long head=26+r.Byte(24),row=head+12;
        Check(r.Dword(head)==0);
        int count=Count(r.Dword(head+8));
        long earliest=r.Length;
        for(int i=0;i<count;i++)
        {
            var index=r.Read(row,20);
            long record=U32(index)+4L,length=U32(index.AsSpan(4)),at=head+8+U32(index.AsSpan(8));
            int nameBytes=checked((int)U32(index.AsSpan(16)));
            Check(nameBytes is >0 and <=1024 && record>=20+nameBytes && row+record<=r.Length);
            uint id=U32(index.AsSpan(12)),raw=unchecked((uint)length+id);
            string name=CString(r.Read(row+20,nameBytes));
            uint sum=unchecked(raw+(raw>>8)+(raw>>16)+(raw>>24)+(uint)name.Sum(c=>(int)c));
            r.Add(name,at,length,Storage.Xor,key:(byte)(sum%256==0?0x37:sum%256));
            earliest=Math.Min(earliest,at);row+=record;
        }
        Check(row<=earliest);
    }

    private static readonly Lazy<byte[]> BRoomData=new(()=>{
        using var input=typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.BRoomTables")
            ??throw new InvalidDataException("缺少 B-Room 格式参数");
        byte[] table=new byte[230];input.ReadExactly(table);return table;
    });

    private static void BRoomDirectory(DirectoryReader r,bool cpc)
    {
        var table=BRoomData.Value.AsSpan();
        int count=Count(r.Dword(cpc?4:0)^0xff559977u),width=cpc?56:24;
        long start=cpc?12:4,end=start+width*(long)count;
        Check(end<r.Length);
        bool revised=cpc && (r.Byte(8)^0x8a)!=0;
        int code=cpc?r.Byte(9)^0xce:0;
        Check(!revised || code<5);
        for(int i=0;i<count;i++)
        {
            var row=r.Read(start+width*(long)i,width);
            Span<byte> text=row.AsSpan(8,cpc?48:14);
            var mask=cpc?table[..48]:table[216..];
            for(int j=0;j<text.Length;j++)text[j]^=mask[j];
            string name=CString(text);
            uint offsetMask,sizeMask;
            if(revised)
            {
                uint step=(uint)U16(table[(48+2*(i&63))..]);
                offsetMask=step^U32(table[(176+4*code)..]);
                sizeMask=step^U32(table[(196+4*code)..]);
            }
            else
            {
                uint checksum=(uint)i;
                if(!cpc)
                {
                    checksum=0;
                    for(int j=0;j<text.Length && text[j]!=0;j++)checksum=unchecked(checksum+((uint)text[j]<<(8*(j&3))));
                    checksum&=1023;
                    if(Path.GetExtension(name).ToLowerInvariant() is "" or ".e" or ".er")
                        name=Path.ChangeExtension(name,".Erp");
                }
                offsetMask=0x35846u^checksum;sizeMask=0x57982525u^checksum;
            }
            long at=U32(row)^offsetMask,length=U32(row.AsSpan(4))^sizeMask;
            Check(at>=end);
            r.Add(name,at,length);
        }
    }

    private static void SectorDirectory(DirectoryReader r)
    {
        long floor=512L*r.Dword(0);
        Check(floor>=1536 && floor<r.Length && 512L*r.Dword(1036)==floor);
        long position=floor;
        for(long row=1024;row+32<=floor;row+=16)
        {
            var h=r.Read(row,12);
            if(h.All(v=>v==255))return;
            byte[] name=new byte[16];
            for(int i=0;i<4;i++)
            {
                int code=h[3*i]<<16|h[3*i+1]<<8|h[3*i+2];
                for(int n=0;n<4;n++)name[4*i+n]=(byte)(32+((code>>(18-6*n))&63));
            }
            string title=Encoding.ASCII.GetString(name,0,12).TrimEnd();
            string ext=Encoding.ASCII.GetString(name,12,4).TrimEnd();
            Check(title.Length>0);
            long next=512L*r.Dword(row+28);
            Check(next>position);
            r.Add(ext.Length==0?title:title+"."+ext,position,next-position);
            position=next;
            if(r.Read(row+16,12).All(v=>v==255))return;
        }
        throw new InvalidDataException("分区目录缺少结束记录");
    }

    private static void NibbleDirectory(DirectoryReader r)
    {
        int count=Count(r.Dword(0)),width=checked((int)r.Dword(4));
        long end=r.Dword(8);
        Check(width is >=12 and <=16 && end==12+count*(long)width && end<r.Length);
        for(long row=12;row<end;row+=width)
        {
            byte[] index=r.Read(row,width);
            for(int i=0;i<index.Length;i++)index[i]=SwapNibbles(index[i]);
            int id=unchecked((int)U32(index));
            long at=U32(index.AsSpan(8)),length=U32(index.AsSpan(4));
            Check(at>=end && at<=r.Length-length);
            string name=$"{r.Stem}#{id:D4}";
            if(length>=4)
            {
                var probe=r.Read(at,(int)Math.Min(length,12));
                for(int i=0;i<probe.Length;i++)probe[i]=SwapNibbles(probe[i]);
                name=DecodedMediaName(name,probe);
            }
            r.Add(name,at,length,Storage.SwapNibbles);
        }
    }

    private static void RecDirectory(DirectoryReader r)
    {
        int width=checked((int)r.Dword(0)),allocation=Count(r.Dword(4)),count=Count(r.Dword(8));
        long header=16+width*(allocation+2L);
        Check(width is >=16 and <=512 && allocation>=count && header<=r.Length-16);
        int offsets=Count(r.Dword(header+4));
        Check(r.Dword(header)==4 && r.Dword(header+8)==count && offsets>=count);
        long index=header+16,data=index+4L*(offsets+3);
        Check(data<r.Length);
        for(int i=0;i<count;i++)
        {
            string name=CString(r.Read(16+i*(long)width,width));
            long at=data+r.Dword(index+4L*i);
            var kind=AssetKinds.Classify(name).Kind;
            var probe=r.Read(at,(int)Math.Min(16,r.Length-at));
            int w=probe.Length>=16?unchecked((int)U32(probe)):0;
            int h=probe.Length>=16?unchecked((int)U32(probe.AsSpan(4))):0;
            bool image=kind=="image" && w>0 && h>0 && (long)w*h<=16*1024*1024 && U32(probe.AsSpan(8))==4L*w*h;
            if(image)
            {
                var frame=new FrameGeometry(0,0,w,h,4);
                r.Add(name,at+16,U32(probe.AsSpan(12)),Storage.RecFrame,frame.ByteCount,frame:frame);
            }
            else r.Add(name,at+4,r.Dword(at));
        }
    }

    private static void LsdSidecar(DirectoryReader r)
    {
        byte[] index=Sidecar(r,r.Stem+".bin");
        Check(index.Length>=16 && At(index,"LSDARC V.100"u8));
        int count=Count(U32(index.AsSpan(12)));
        int row=16;
        for(int i=0;i<count;i++)
        {
            Check(row<=index.Length-17);
            var fields=index.AsSpan(row,16);
            bool flagged=U32(fields)!=0;
            long at=U32(fields[4..]),stored=U32(fields[12..]);
            int nameLength=Array.IndexOf(index,(byte)0,row+16);
            Check(nameLength>row+16 && nameLength-row-16<=1024);
            string name=CString(index.AsSpan(row+16,nameLength-row-16));
            row=nameLength+1;
            Check(at<=r.Length-stored);
            if(!flagged || stored<12 || !At(r.Read(at,4),"LSD\u001a"u8))
            {
                r.Add(name,at,stored);
                continue;
            }
            var h=r.Read(at,12);
            int expanded=checked((int)U32(h.AsSpan(6)));
            bool transform=h[4] is 0 or (byte)' ' or (byte)'N' && h[5] is 0 or (byte)'R';
            Check(expanded is >0 and <=LegacyCompression.MaxOutput);
            r.Add(name,at+12,stored-12,transform?Storage.LsdExpand:Storage.Unsupported,expanded,key:h[5]);
        }
    }

    private static void SquadraDirectory(DirectoryReader r)
    {
        long end=r.Dword(4);
        int count=Whole(end-8,20);
        Check(end<r.Length);
        for(int i=0;i<count;i++)
        {
            byte[] row=r.Read(8+20L*i,20);
            string name=CString(row.AsSpan(0,12)).Trim();
            long position=end+U32(row.AsSpan(12)),length=U32(row.AsSpan(16));
            Check(length>=4 && position<=r.Length-length);
            int decoded=checked((int)r.Dword(position));
            Check(decoded is >0 and <=LegacyCompression.MaxOutput);
            r.Add(name,position+4,length-4,Storage.SquadraLz,decoded);
        }
    }
}

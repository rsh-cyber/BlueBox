using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadSizedGameArchive(DirectoryReader r,string tag)
    {
        switch(tag)
        {
            case "ARCX": ReadSizedRows(r,16,Count(r.Dword(4)),128,100,100,104,108,119);break;
            case "DAT/TASKFORCE":case "PAK/ASURA":
                ReadSizedRows(r,12,Count(r.Dword(8)),268,256,256,264,260);break;
            case "LAC": ReadSizedRows(r,8,Count(r.Dword(4)),120,62,88,76,80,62,wide:true);break;
            case "NPP": NitroComponents(r);break;
            case "KAR": CadathKar(r);break;
            case "NFS": Nags(r);break;
            case "PAC1": RiddlePack(r);break;
            case "DAT/FWA": FrontWingData(r);break;
            case "PAC/PENGUIN": PenguinArchive(r);break;
            case "SDA/yane": YaneDirectories(r);break;
            case "PAK/SP": BlackRainbowScript(r);break;
            case "DAT/BK": MaikaBk(r);break;
            case "DAT/MK": WitchGrayscale(r);break;
            case "ARC/LIBIDO": Libido(r);break;
            case "BIN/EBG_SYSTEM": EbgRasterIndex(r);break;
            case "ANM/KAGUYA" :case "AN10/KAGUYA" :case "AN20/KAGUYA" :case "AN21/KAGUYA" :case "PLT/KAGUYA" :case "PL10":KaguyaFrames(r,tag);break;
            default:ReadAdditionalDirectory(r,tag);break;
        }
    }

    private static void ReadSizedRows(DirectoryReader r,int start,int count,int width,int nameBytes,int off,int stored,
        int original,int flag=-1,bool wide=false)
    {
        long end=start+count*(long)width;
        Check(end<r.Length);
        for(int i=0;i<count;i++)
        {
            byte[] row=r.Read(start+i*(long)width,width);
            string name=CString(row.AsSpan(0,nameBytes),true);
            long position=wide?BinaryPrimitives.ReadInt64LittleEndian(row.AsSpan(off)):U32(row.AsSpan(off));
            long size=U32(row.AsSpan(stored));
            int expanded=checked((int)U32(row.AsSpan(original)));
            bool packed=flag<0?expanded!=size:row[flag]!=0;
            Check(position>=end);
            r.Add(name,position,size,packed?(wide?Storage.LacSpaceLzss:Storage.Lzss):Storage.Plain,expanded);
        }
    }

    private static void NitroComponents(DirectoryReader r)
    {
        int count=Count(r.Dword(4));
        long end=8+144L*count;
        Check(end<r.Length);
        for(int i=0;i<count;i++)
        {
            var row=r.Read(8+144L*i,144);
            string name=CString(row.AsSpan(80,64),true);
            if(row[16]!=0)name=CString(row.AsSpan(16,64),true)+"/"+name;
            long offset=U32(row),size=U32(row.AsSpan(4));
            int expanded=checked((int)U32(row.AsSpan(8)));
            Check(offset>=end);
            r.Add(name,offset,size,U16(row.AsSpan(12))==0?Storage.Plain:Storage.Lzss,expanded);
        }
    }

    private static void CadathKar(DirectoryReader r)
    {
        int count=Count(r.Dword(4));long end=12+40L*count;
        for(int i=0;i<count;i++)
        {
            byte[] row=r.Read(12+40L*i,40);
            string name=CString(row.AsSpan(0,32));
            long size=U32(row.AsSpan(32)),offset=U32(row.AsSpan(36));
            Check(offset>=end);
            string ext=Path.GetExtension(name).ToLowerInvariant();
            byte mask=ext==".ns6"?(byte)(size/7):ext==".ns5"?(byte)(size/13):(byte)0;
            r.Add(name,offset,size,mask==0?Storage.Plain:Storage.Xor,key:mask);
        }
    }

    private static void Nags(DirectoryReader r)
    {
        int count=Count(r.Dword(0));long start=4+32L*count;
        Check(start<r.Length);
        byte key=(byte)count;
        for(int i=0;i<count;i++)
        {
            byte[] row=r.Read(4+32L*i,32);
            for(int j=0;j<row.Length;j++)row[j]^=key;
            string name=CString(row.AsSpan(0,24),true);
            uint relative=U32(row.AsSpan(24));
            Check(i!=0 || relative==0);
            bool script=name.EndsWith(".scb",StringComparison.OrdinalIgnoreCase);
            r.Add(name,start+relative,U32(row.AsSpan(28)),script?Storage.Xor:Storage.Plain,key:255);
        }
    }

    private static void RiddlePack(DirectoryReader r)
    {
        int count=Count(r.Dword(4));long pos=8+32L*count;
        for(int i=0;i<count;i++)
        {
            var row=r.Read(8+32L*i,32);
            string name=CString(row.AsSpan(0,16),true);
            long size=U32(row.AsSpan(16));
            Check(pos<=r.Length-size);
            if(size>12 && name.EndsWith(".scp",StringComparison.OrdinalIgnoreCase) &&
               At(row.AsSpan(20),"CMP1"u8) && At(r.Read(pos,4),"CMP1"u8))
                r.Add(name,pos+12,size-12,Storage.RiddleBits,checked((int)r.Dword(pos+4)));
            else r.Add(name,pos,size);
            pos+=size;
        }
        Check(pos==r.Length);
    }

    private static void FrontWingData(DirectoryReader r)
    {
        int count=Count(r.Dword(12));long at=r.Dword(16)+4L*count;
        Check(at>=20+4L*count && at+64L*count<=r.Length);
        long first=r.Length;
        for(int i=0;i<count;i++)
        {
            var row=r.Read(at,64);
            long recordSize=U32(row),offset=U32(row.AsSpan(4)),size=U32(row.AsSpan(8));
            first=Math.Min(first,offset);
            Check(recordSize>=64 && at<=first-recordSize && offset<=r.Length-size);
            at+=recordSize;
            string name=CString(row.AsSpan(16,48));
            uint marker=size>32?r.Dword(offset):0;
            if(marker is 0x46574353 or 0x46574343)
            {
                long raw=r.Dword(offset+16);
                bool packed=marker==0x46574353;
                Check(packed || raw<=size-32);
                r.Add(name,offset+32,packed?size-32:raw,packed?Storage.Lzss:Storage.Plain,packed?checked((int)raw):0);
            }
            else r.Add(name,offset,size);
        }
    }

    private static string? PenguinFileSuffix(string name)=>name.ToUpperInvariant() switch {
        "VIS"=>".BMP","TAK"=>".BIN","EFT"=>".WAV","BGM"=>".STR",_=>null};

    private static void PenguinArchive(DirectoryReader r)
    {
        int count=Count(r.Dword(0));long end=4+12L*count;
        string stem=r.Stem.ToUpperInvariant();
        string suffix=PenguinFileSuffix(stem)??throw new InvalidDataException("缺少企鹅资源目录对应的用途");
        for(int i=0;i<count;i++)
        {
            var row=r.Read(4+i*12L,12);
            long offset=U32(row.AsSpan(4)),size=U32(row.AsSpan(8));
            Check(offset>=end && offset<=r.Length-size);
            bool packed=size>=13 && At(r.Read(offset+2,3),"ike"u8);
            r.Add(FormattableString.Invariant($"{stem}{U32(row):D4}{suffix}"),
                offset,size,packed?Storage.PenguinIke:Storage.Plain);
        }
    }

    private static void YaneDirectories(DirectoryReader r)
    {
        int count=Count(r.Dword(16));long end=20+24L*count;
        for(int i=0;i<count;i++)
        {
            byte[] folder=r.Read(20+24L*i,24);
            long first=U32(folder);
            int n=Count(U32(folder.AsSpan(4)));
            Check(first>=end && first+48L*n<=r.Length);
            string relative=CString(folder.AsSpan(8,10));
            string ext=CString(folder.AsSpan(18,4));
            for(int j=0;j<n;j++)
            {
                byte[] row=r.Read(first+48L*j,48);
                string name=Path.ChangeExtension(relative+"/"+CString(row.AsSpan(0,40)),ext);
                long offset=U32(row.AsSpan(40)),size=U32(row.AsSpan(44));
                Check(offset>=first+48L*n);
                r.Add(name,offset,size);
            }
        }
    }

    private static void BlackRainbowScript(DirectoryReader r)
    {
        byte key=r.Dword(0)==0x69695669?(byte)0x07:(byte)0x9c;
        int count=Count(r.Dword(4));
        long start=8+4L*count;
        Check(start<r.Length);
        long offset=start+r.Dword(8);
        for(int i=0;i<count;i++)
        {
            long end=i+1<count?start+r.Dword(12+i*4L):r.Length;
            Check(end>offset);
            r.Add(FormattableString.Invariant($"{r.Stem}#{i:D4}"),offset,end-offset,Storage.SpScripts,key:key);
            offset=end;
        }
    }

    private static void MaikaBk(DirectoryReader r)
    {
        long at=r.Dword(0);
        int packed=checked((int)r.Dword(4));
        Check(at>=8 && packed>0 && at+packed==r.Length);
        var index=new BitArchiveReader(r.Read(at,packed),10,5,1,0);
        Span<byte> field=stackalloc byte[272];
        index.Read(field[..4],r.Cancellation);
        int count=Count(U32(field));
        for(int i=0;i<count;i++)
        {
            index.Read(field,r.Cancellation);
            long pos=U32(field),size=U32(field[4..]);
            int expanded=checked((int)U32(field[8..]));
            Check(pos>=8 && pos<=at-size);
            string name=CString(field[12..]);
            byte mask=name.EndsWith(".gpa",StringComparison.OrdinalIgnoreCase)?(byte)255:(byte)0;
            r.Add(name,pos,size,size==expanded?Storage.Plain:Storage.MaikaBits,expanded,key:mask);
        }
    }

    private static void WitchGrayscale(DirectoryReader r)
    {
        int count=Count(r.Dword(4));
        long at=8,end=r.Length;
        for(int i=0;i<count;i++)
        {
            int nameSize=checked((int)r.Dword(at));
            Check(nameSize is >0 and <=4096 && at+nameSize+20<=end);
            string name=CString(r.Read(at+4,nameSize));
            var row=r.Read(at+4+nameSize,16);
            int w=checked((int)U32(row)),h=checked((int)U32(row.AsSpan(4)));
            long size=U32(row.AsSpan(8)),offset=U32(row.AsSpan(12));
            at+=20+nameSize;end=Math.Min(end,offset);
            Check(w>0 && h>0 && (long)w*h<=16777216 && size>=w*(long)h && at<=end);
            r.Add(name,offset,size,Storage.WitchGray,channels:w,bits:h);
        }
    }

    private static void Libido(DirectoryReader r)
    {
        int count=Count(r.Dword(0));long end=4+count*32L;
        bool masked=r.Read(4,20).Contains((byte)255);
        for(int i=0;i<count;i++)
        {
            var row=r.Read(4+i*32L,32);
            if(masked)for(int j=0;j<20;j++)row[j]^=255;
            string name=CString(row.AsSpan(0,20),true);
            int expanded=checked((int)U32(row.AsSpan(20)));
            long size=U32(row.AsSpan(24)),pos=U32(row.AsSpan(28));
            Check(pos>=end);
            r.Add(name,pos,size,size==expanded?Storage.Plain:Storage.Lzss,expanded);
        }
    }

    private const int EbgImageBytes=640*480*2;
    private static void EbgRasterIndex(DirectoryReader r)
    {
        int count=Whole(r.Length,EbgImageBytes);
        for(int i=0;i<count;i++)
            r.Add(FormattableString.Invariant($"{i:D4}.bmp"),i*(long)EbgImageBytes,EbgImageBytes,Storage.EbgRaster);
    }

    private ref struct BitArchiveReader(ReadOnlySpan<byte> data,int positionBits,int lengthBits,int start,int fillUntil)
    {
        private BurikoBits bits=new(data);
        private readonly byte[] ring=Prepare(positionBits,fillUntil);
        private int position=start,pending,source;
        private static byte[] Prepare(int size,int fillUntil)
        {
            byte[] arr=new byte[1<<size];
            if(fillUntil>0)arr.AsSpan(0,fillUntil).Fill(32);
            return arr;
        }
        public void Read(scoped Span<byte> target,CancellationToken token)
        {
            int mask=ring.Length-1;
            for(int dst=0;dst<target.Length;)
            {
                if((dst&0xffff)==0)token.ThrowIfCancellationRequested();
                if(pending==0)
                {
                    if(bits.Take(1)!=0)
                    {
                        byte v=(byte)bits.Take(8);
                        ring[position++&mask]=v;
                        target[dst++]=v;
                        continue;
                    }
                    source=bits.Take(positionBits);
                    pending=bits.Take(lengthBits)+2;
                }
                int n=Math.Min(pending,target.Length-dst);
                for(int i=0;i<n;i++)
                {
                    byte v=ring[source++&mask];
                    ring[position++&mask]=v;
                    target[dst++]=v;
                }
                pending-=n;
            }
        }
    }

    private static byte[] ReadSizedArchivePayload(byte[] data,Entry e,CancellationToken token)
    {
        switch(e.Method)
        {
            case Storage.PenguinIke:return LegacyAudio.Ike(data,token);
            case Storage.LacSpaceLzss:return LegacyCompression.Lzss(data,token,e.Expanded,0x20);
            case Storage.SpScripts:
                for(int i=0;i<data.Length;i++)
                {
                    if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                    int n=data[i]^e.Key;
                    data[i]=(byte)((n>>2)|(n<<6));
                }
                return data;
            case Storage.MaikaBits:case Storage.RiddleBits:
                Check(e.Expanded>0 && e.Expanded<=LegacyCompression.MaxOutput);
                bool pac=e.Method==Storage.RiddleBits;
                var decoder=pac?new BitArchiveReader(data,11,4,0x7ef,0x7ef):new BitArchiveReader(data,10,5,1,0);
                var output=new byte[e.Expanded];decoder.Read(output,token);
                if(e.Key!=0)
                    for(int i=0;i<output.Length;i++)
                    {
                        if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                        output[i]^=e.Key;
                    }
                return output;
            case Storage.WitchGray:return LegacyPictures.ArchiveGray(e.Channels,e.Bits,data,token);
            case Storage.EbgRaster:return LegacyPictures.ArchiveBgr555(data,token);
            default:throw new InvalidDataException("缺少条目解码实现");
        }
    }
}

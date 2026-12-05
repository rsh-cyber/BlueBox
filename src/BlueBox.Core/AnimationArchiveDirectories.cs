using System.Buffers.Binary;
using System.Numerics;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadAnimationArchive(DirectoryReader r,string tag)
    {
        switch(tag)
        {
            case "ANIM/MARBLE": MarbleAnimDirectory(r);break;
            case "AMPV": BlueGaleAmvDirectory(r);break;
            case "ANI/PAZ": MusicaAniDirectory(r);break;
            case "PLA": SquadraPlaDirectory(r);break;
            case "PACK/DX": BlackRainbowDx(r);break;
            case "CPZ2": PurpleCpzDirectory(r);break;
            case "PAK/MORNING": MorningPakDirectory(r);break;
            default:ReadIndexedGamePackage(r,tag);break;
        }
    }

    private static void MarbleAnimDirectory(DirectoryReader r)
    {
        int count=Count(r.Dword(0)),w=checked((int)r.Dword(8)),h=checked((int)r.Dword(12));
        Check(r.Dword(4)==33 && w is >0 and <=4096 && h is >0 and <=4096);
        long offsetTable=24L+6L*count,sizeTable=offsetTable+4L*count,end=sizeTable+4L*count;
        Check(end<r.Length);
        long audio=r.Dword(16),source=r.Dword(20);
        Check(audio==0 || source>=end && source<=r.Length-audio);
        int encoded=0;
        for(int i=0;i<count;i++)
        {
            long at=r.Dword(offsetTable+4L*i),size=r.Dword(sizeTable+4L*i);
            Check(at>=end && size>=4 && at<=r.Length-size);
            string name=AssetOrdinal(r.Stem,i,5)+".jpg";
            var lead=r.Read(at,3);
            if(lead[0]==255 && lead[1]==216 && lead[2]==255)
            {
                r.Add(name,at,size,frame:new(0,0,w,h,3,0));
                encoded++;
            }
            else r.Add(name,at,size,Storage.Unsupported);
        }
        Check(encoded>0);
        if(audio>0)r.Add(r.Stem+"#audio.way",source,audio);
    }

    private static void BlueGaleAmvDirectory(DirectoryReader r)
    {
        Check(r.Word(4)==1 && r.Length>54);
        int w=checked((int)r.Dword(26)),h=checked((int)r.Dword(30)),count=Count(r.Dword(42));
        Check(w>0 && h>0 && (long)w*h<=16*1024*1024);
        int decoded=OutputLength(checked(r.Dword(22)+54));
        long p=50;
        for(int i=0;i<count;i++)
        {
            long length=r.Dword(p),at=p+4;
            Check(length>1 && at<=r.Length-length);
            r.Add(AssetOrdinal(r.Stem,i,4)+".bmp",at,length,Storage.BlueGaleFrame,decoded,
                  frame:new(0,0,w,h,3,0));
            p=at+length;
        }
    }

    private static void MusicaAniDirectory(DirectoryReader r)
    {
        int count=Count(r.Word(2));
        Check(r.Word(0)==0x100 && count<=32767 && r.Dword(4)==0);
        long pos=8;
        for(int i=0;i<count;i++)
        {
            string tile=r.CString(pos,r.Length);
            long at=pos+Japanese.GetByteCount(tile)+1;
            var header=r.Read(at,10);
            int w=U16(header),h=U16(header.AsSpan(2)),depth=U16(header.AsSpan(4));
            int x=unchecked((short)U16(header.AsSpan(6))),y=unchecked((short)U16(header.AsSpan(8)));
            Check(w>0 && h>0 && depth is 8 or 16 or 24 or 32 && (long)w*h<=16*1024*1024);
            int stride=depth/8,size=checked(10+w*h*stride);
            string name=r.Stem+"#"+tile;
            r.Add(name,at,size,Storage.MusicaAniFrame,frame:new(x,y,w,h,stride,0));
            pos=at+size;
        }
        Check(pos==r.Length);
    }

    private static void SquadraPlaDirectory(DirectoryReader r)
    {
        uint size=r.Dword(4);
        Check(size==r.Length && r.Dword(16)==2 && ((size&0xd5555555u)<<1 | size&0xaaaaaaaau)==r.Dword(8));
        int count=Count(r.Word(14));
        long metadata=20L+4L*count,addresses=metadata+16L*count,end=addresses+4L*count;
        Check(end<r.Length);
        for(int i=0;i<count;i++)
        {
            uint rate=r.Dword(metadata+16L*i+4);
            uint channels=r.Dword(metadata+16L*i+8);
            Check(rate is >=1000 and <=384000 && channels is >=1 and <=8 && 8*channels<=r.Length-end);
            end+=8*channels;
        }
        long from=r.Dword(addresses);
        Check(from>=end);
        for(int i=0;i<count;i++)
        {
            int number=unchecked((int)r.Dword(20+4L*i));
            string name=FormattableString.Invariant($"{number:D5}");
            long to=i+1==count?r.Length:r.Dword(addresses+4L*(i+1));
            Check(to>from && to<=r.Length);
            r.Add(name,from,to-from);
            from=to;
        }
    }

    private static void BlackRainbowDx(DirectoryReader r)
    {
        int index=OutputLength(r.Dword(4));
        Check(index>=16 && index<r.Length && index<=32*1024*1024);
        var data=r.Read(0,index);
        int records=0;
        Walk(8,index,"",0);

        void Walk(int start,long baseOffset,string prefix,int depth)
        {
            Check(depth<32 && baseOffset>=index && baseOffset<=r.Length && start>=8 && start<=data.Length-8);
            int sub=unchecked((int)U32(data.AsSpan(start)));
            int pos=start+4;
            Check(sub>=0 && sub<=200000-records && sub<=(data.Length-pos-4)/40);
            records+=sub;
            for(int i=0;i<sub;i++,pos+=40)
            {
                r.Cancellation.ThrowIfCancellationRequested();
                var row=data.AsSpan(pos,40);
                string name=CatalogArchives.SafeName(CString(row[..32]));
                uint offset=U32(row[32..]),baseNext=U32(row[36..]);
                Check(offset>pos && offset<=data.Length-8);
                Walk((int)offset,baseNext,prefix+name+"/",depth+1);
            }
            int count=unchecked((int)U32(data.AsSpan(pos)));
            pos+=4;
            Check(count>=0 && count<=200000-records && count<=(data.Length-pos)/40);
            records+=count;
            for(int i=0;i<count;i++,pos+=40)
            {
                var row=data.AsSpan(pos,40);
                string name=prefix+CString(row[..32]);
                var method=name.EndsWith(".hse",StringComparison.OrdinalIgnoreCase)?Storage.NegateBytes:Storage.Plain;
                r.Add(name,baseOffset+U32(row[32..]),U32(row[36..]),method);
            }
        }
    }

    private static readonly uint[] Cpz2Words=[
        0x3a68cdbf,0xd3c3a711,0x8414876e,0x657befdb,0xcdd7c125,0x09328580,0x288ffedd,0x99ebf13a,
        0x5a471f95,0x1ea3f4f1,0xf4ff524e,0xd358e8a9,0xc5b71015,0xa913046f,0x2d6fd2bd,0x68c8be19];

    private static void PurpleCpzDirectory(DirectoryReader r)
    {
        int count=Count(r.Dword(4)^0xe47c59f3u);
        long length=r.Dword(8)^0x3f71de2au;
        Check(length>=25L*count && length<=r.Length-20);
        var data=r.Read(20,checked((int)length));
        TransformCpz2(data,r.Dword(16)^0x40de832cu,r.Cancellation);
        long body=20+length;
        int at=0;
        for(int i=0;i<count;i++)
        {
            Check(at<=data.Length-25);
            var row=data.AsSpan(at);
            int width=checked((int)U32(row));
            Check(width>=25 && width<=row.Length);
            string name=CString(row[24..width],true);
            r.Add(name,body+U32(row[8..]),U32(row[4..]),Storage.Cpz2Payload,
                  mask:BitConverter.GetBytes(U32(row[20..])^0x796c3afdu));
            at+=width;
        }
        Check(at==length);
    }

    private static void TransformCpz2(Span<byte> data,uint key,CancellationToken token)
    {
        int amount=5,table=0;
        for(int n=0;n<32;n+=4)amount^=(int)(key>>n)&15;
        amount+=8;
        int pos=0;
        for(;pos<=data.Length-4;pos+=4)
        {
            if((pos&0xffff)==0)token.ThrowIfCancellationRequested();
            uint mix=unchecked(Cpz2Words[table++&15]+key);
            uint value=unchecked((U32(data[pos..])^mix)-0x15c3e7u);
            BinaryPrimitives.WriteUInt32LittleEndian(data[pos..],BitOperations.RotateRight(value,amount));
        }
        for(int shift=0;pos<data.Length;shift+=4,pos++)
        {
            uint word=unchecked(Cpz2Words[table++&15]+key);
            data[pos]=unchecked((byte)((data[pos]^(word>>shift))+0x37u));
        }
    }

    private static readonly Lazy<byte[]> MorningIndexBytes=new(()=>LoadEmbeddedKey("BlueBox.MorningIndex",512));

    private static void MorningPakDirectory(DirectoryReader r)
    {
        int count=Count(r.Dword(4));
        Check(count<=65535);
        long dataAt=8+512L*count;
        Check(dataAt<r.Length);
        var table=MorningIndexBytes.Value;
        for(int i=0;i<count;i++)
        {
            var sector=r.Read(8+512L*i,512);
            MaskArchiveBytes(sector,table,0,r.Cancellation);
            int rows=Count(U32(sector));
            Check(rows<=42);
            int names=4+12*rows;
            for(int j=0;j<rows;j++)
            {
                var row=sector.AsSpan(4+12*j,12);
                long label=U32(row),at=U32(row[4..]),size=U32(row[8..]);
                Check(label>=names && label<512 && at>=dataAt && at<=r.Length-size);
                string name=CString(sector.AsSpan((int)label),true);
                bool png=size>8 && At(r.Read(at,8),"\0\0\0\rIHDR"u8);
                r.Add(name,at,size,png?Storage.PngStamp:Storage.Plain);
            }
        }
    }
}

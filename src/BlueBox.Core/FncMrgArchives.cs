using System.Buffers.Binary;
using System.Numerics;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadFncMrg(DirectoryReader reader,bool overture)
    {
        int version=reader.Word(6),count=Count(reader.Dword(12)),width=overture?87:32;
        long dataAt=reader.Dword(8);
        Check(overture?version>=2:version<2 && (version==0 || reader.Word(4)!=0));
        Check(dataAt>=16L+width*count+width && dataAt<=reader.Length && reader.Length<=uint.MaxValue);
        byte[] table=reader.Read(16,checked((int)dataAt)-16);
        uint archiveId=0;
        if(overture)
        {
            archiveId=FncNameChecksum(reader.FileName);
            MaskArchiveBytes(table,FncMask(archiveId,0x285EE76F),0,reader.Cancellation);
        }
        else
        {
            byte last=table[^1];
            long countBytes=table.Length;
            byte seed=unchecked((byte)((last<<1|last>>7)^((uint)reader.Length>>24)));
            byte first=unchecked((byte)(seed-(countBytes*(countBytes+1)/2-1)));
            ApplyFncMask(table,first,reader.Cancellation);
            Check(U32(table.AsSpan(table.Length-4))==reader.Length);
        }
        int pointer=overture?79:28;
        long at=U32(table.AsSpan(pointer));
        for(int i=0;i<count;i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row=table.AsSpan(i*width);
            string name=CString(row[..(overture?64:14)]);
            long end=U32(row[(width+pointer)..]);
            Check(at>=dataAt && end>=at && end<=reader.Length);
            int method=overture?U16(row[69..]):row[18];
            uint raw=U32(row[(overture?65:14)..]);
            Storage format=method switch
            {
                0=>overture?Storage.RepeatingMask:Storage.Plain,
                1 or 2 or 3=>Storage.FncMrgBlock,
                _=>Storage.Unsupported
            };
            bool lz=method==1 || method==(overture?3:2);
            int expanded=0;
            if(lz)
            {
                if(raw is 0 or >LegacyCompression.MaxOutput)format=Storage.Unsupported;
                else expanded=(int)raw;
            }
            byte[]? mask=format==Storage.RepeatingMask?FncMask(FncNameChecksum(name),archiveId):null;
            reader.Add(name,at,end-at,format,expanded,key:(byte)method,mask:mask);
            at=end;
        }
        Check(overture || at==reader.Length);
    }

    private static uint FncNameChecksum(string name)
    {
        uint total=name.Length==0?0u:char.ToUpperInvariant(name[0]);
        foreach(char c in name)
        {
            if(c!='.')total=unchecked(total+char.ToUpperInvariant(c)+(total<<6));
        }
        return total;
    }

    private static byte[] FncMask(uint initial,uint key)
    {
        byte[] table=new byte[256];
        for(int i=0;i<table.Length;i++)
        {
            uint n=unchecked(key+BitOperations.RotateLeft(initial,16));
            key=initial;
            initial=unchecked(initial+n);
            table[i]=(byte)initial;
        }
        return table;
    }

    internal static void ApplyFncMask(Span<byte> bytes,byte initial,CancellationToken token)
    {
        int state=initial;
        for(int i=0,size=bytes.Length;i<bytes.Length;i++,size--)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            int value=bytes[i];
            bytes[i]=unchecked((byte)((value<<1|value>>7)^state));
            state=unchecked(state+size);
        }
    }

    private static byte[] RestoreFncMrg(byte[] data,Entry row,CancellationToken token)
    {
        if(row.Key>=2)
        {
            Check(data.Length>=264);
            int count=OutputLength(U32(data)^U32(data.AsSpan(260)));
            int start=4;
            data=ExpandFncRange(data,ref start,count,0,token);
        }
        return row.Expanded==0?data:
            LegacyCompression.Lzss(data,token,row.Expanded,positionThenLength:true);
    }

    internal static byte[] ExpandFncRange(ReadOnlySpan<byte> source,ref int at,int count,byte seed,CancellationToken token)
    {
        Check(count is >0 and <=LegacyCompression.MaxOutput && at>=0 && at<=source.Length-260);
        Span<int> steps=stackalloc int[256];
        Span<int> frequency=stackalloc int[256];
        int total=0;
        byte key=seed;
        for(int i=0;i<256;i++)
        {
            int value=source[at++];
            if(seed!=0)
            {
                value=((value<<1|value>>7)^key)&255;
                key=unchecked((byte)(key-i));
            }
            frequency[i]=value;
            steps[i]=total;
            total+=value;
        }
        Check(total>0);
        byte[] lookup=new byte[total];
        for(int i=0;i<256;i++)lookup.AsSpan(steps[i],frequency[i]).Fill((byte)i);

        uint scale=65536u/(uint)total,mask=255;
        for(int bits=(total-1)>>8;bits>0;bits>>=1)mask=(mask<<1)|1;
        uint low=0,range=uint.MaxValue;
        uint code=BinaryPrimitives.ReadUInt32BigEndian(source[at..]);at+=4;
        byte[] decoded=new byte[count];
        for(int i=0;i<count;i++)
        {
            if((i&4095)==0)token.ThrowIfCancellationRequested();
            uint unit=unchecked((range>>8)*scale)>>8;
            Check(unit>0);
            uint symbolIndex=unchecked(code-low)/unit;
            Check(symbolIndex<total);
            int symbol=lookup[symbolIndex];
            decoded[i]=(byte)symbol;
            low=unchecked(low+(uint)steps[symbol]*unit);
            range=(uint)frequency[symbol]*unit;
            while(((unchecked(range+low)^low)&0xff000000)==0)
            {
                if(at==source.Length)
                {
                    Check(i+1==count);
                    return decoded;
                }
                code=(code<<8)|source[at++];
                low<<=8;
                range<<=8;
            }
            while(range<=mask)
            {
                if(at==source.Length)
                {
                    Check(i+1==count);
                    return decoded;
                }
                range=(~low&mask)<<8;
                code=(code<<8)|source[at++];
                low<<=8;
            }
        }
        return decoded;
    }

    private sealed record MotionMcaPart(string Name,long Offset,long Length,int Payload,int Pixels,FrameGeometry Frame);

    private static void ReadFncMca(DirectoryReader reader)
    {
        long index=reader.Dword(16);
        int color=checked((int)reader.Dword(20)),count=Count(reader.Dword(32));
        Check(index>=36 && color is 8 or 24);
        byte[] palette=color==8?reader.Read(index,1024):[];
        index+=palette.Length;
        var locations=reader.Read(index,4*count);
        long minimum=index+locations.Length;
        var frames=new List<MotionMcaPart>();
        for(int i=0;i<count;i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            long start=U32(locations.AsSpan(i*4)),end=i==count-1?reader.Length:U32(locations.AsSpan((i+1)*4));
            Check(start>=minimum && end>=start && end<=reader.Length);
            if(end-start<=32)continue;
            var head=reader.Read(start,32);
            int kind=checked((int)U32(head)),w=checked((int)U32(head.AsSpan(12))),
                h=checked((int)U32(head.AsSpan(16))),packed=checked((int)U32(head.AsSpan(20)));
            Check(kind is 0 or 1);
            var geometry=new FrameGeometry(0,0,w,h,color/8,kind);
            _=geometry.ByteCount;
            int pix=((w*geometry.Depth+3)&~3)*h;
            Check(packed>0 && packed<=end-start-32 &&
                (kind==0?packed==pix:U32(head.AsSpan(24))==pix));
            frames.Add(new(AssetOrdinal(reader.Stem,i,4),start,end-start,packed,pix,geometry));
        }

        var candidates=Enumerable.Range(0,256).Select(i=>(byte)i).ToList();
        int checkedFrames=0;
        foreach(var check in frames.Where(f=>f.Frame.Packing==1 && f.Payload<=1024*1024)
                                  .OrderBy(f=>f.Payload).Take(6))
        {
            byte[] payload=reader.Read(check.Offset+32,check.Payload);
            candidates.RemoveAll(key=>!FncLzShape(payload,check.Pixels,key,reader.Cancellation));
            checkedFrames++;
            if(candidates.Count==0 || candidates.Count==1 && checkedFrames>=2)break;
        }
        if(checkedFrames==0 || candidates.Count!=1)
            throw new InvalidDataException("MCA 图像没有唯一通过压缩结构校验的方案。");

        foreach(var f in frames)
        {
            reader.Add(f.Name,f.Offset,f.Length,Storage.FncMcaFrame,f.Pixels,candidates[0],bits:f.Payload,
                mask:palette,frame:f.Frame);
        }
    }

    internal static bool FncLzShape(ReadOnlySpan<byte> source,int expected,byte? condition,CancellationToken token,int unmaskedTail=0)
    {
        int at=0,done=0,ctrl=0,bits=0,state=condition??0;
        int masked=condition.HasValue?source.Length-unmaskedTail:0;
        while(at<source.Length && done<expected)
        {
            if((at&4095)==0)token.ThrowIfCancellationRequested();
            if(bits==0)
            {
                ctrl=FncWireByte(source,ref at,ref state,masked);
                bits=8;
                if(at==source.Length)return false;
            }
            if((ctrl&1)!=0)
            {
                FncWireByte(source,ref at,ref state,masked);
                done++;
            }
            else
            {
                if(at>=source.Length-1)return false;
                FncWireByte(source,ref at,ref state,masked);
                done+=3+(FncWireByte(source,ref at,ref state,masked)>>4);
            }
            ctrl>>=1;
            bits--;
        }
        return done==expected && at==source.Length;
    }

    private static byte FncWireByte(ReadOnlySpan<byte> data,ref int at,ref int state,int masked)
    {
        if(at>=masked)return data[at++];
        int value=data[at];
        byte result=unchecked((byte)((value<<1|value>>7)^state));
        state=unchecked(state+masked-at++);
        return result;
    }

    private static byte[] RestoreFncMca(DirectoryReader reader,Entry row,CancellationToken token)
    {
        var data=reader.Read(row.Offset+32,row.Bits,LegacyCompression.MaxOutput);
        ApplyFncMask(data,row.Key,token);
        if(row.Frame!.Packing==1)data=LegacyCompression.Lzss(data,token,row.Expanded,positionThenLength:true);
        return LegacyPictures.EncodeFncMca(row.Frame.Width,row.Frame.Height,row.Frame.Depth,data,row.Buffer!,token);
    }
}

internal static partial class LegacyPictures
{
    internal static byte[] EncodeFncMca(int w,int h,int depth,byte[] pixels,byte[] palette,CancellationToken token)
    {
        int pitch=(w*depth+3)&~3;
        return depth==1?FromPalette(w,h,pixels,palette,pitch,token,false).Body:
            Raster(w,h,pixels,3,false,false,token,pitch).Body;
    }
}

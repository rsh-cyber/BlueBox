using System.Buffers.Binary;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record PvnsKeys(byte[] Archive,byte[] Script);
    private static readonly Lazy<PvnsKeys> PvnsReleaseKeys=new(()=>
    {
        using var stream=typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.PvnsKeys")
            ??throw new InvalidDataException("PBZ 方案数据缺失。");
        var selected=JsonSerializer.Deserialize<PvnsKeys>(stream,DataJson.Options)
            ??throw new InvalidDataException("PBZ 方案数据损坏。");
        Check(selected.Archive.Length>0 && selected.Script.Length>0);
        return selected;
    });

    private static bool BdfHeader(ReadOnlySpan<byte> source,long size)=>
        source.Length>=32 && U32(source) is >0 and <=100 && U32(source[4..])==0 &&
        4+28L*U32(source)+U32(source[8..])<=size && U32(source[8..])>=4 &&
        U32(source[24..])>0 && U32(source[28..])>0;

    private static void ReadZyxBdf(DirectoryReader reader)
    {
        Check(BdfHeader(reader.Read(0,32),reader.Length));
        int count=checked((int)reader.Dword(0));
        int begin=4+28*count,w=0,h=0;
        var rows=reader.Read(4,count*28);
        for(int i=0;i<count;i++)
        {
            var row=rows.AsSpan(i*28,28);
            long at=begin+U32(row),length=U32(row[4..]);
            if(length==0)continue;
            bool delta=U32(row[8..])!=0;
            int width=checked((int)U32(row[20..])),height=checked((int)U32(row[24..]));
            Check(length>=4 && (!delta || w==width && h==height));
            var layout=new FrameGeometry(0,0,width,height,3,delta?1:0);
            _=layout.ByteCount;
            reader.Add(AssetOrdinal(reader.Stem,i,2),at,length,Storage.BdfFrame,frame:layout);
            w=width;h=height;
        }
    }

    private static byte[] RestoreZyxFrame(DirectoryReader reader,Entry entry,FrameSequence state,CancellationToken token)
    {
        var frame=entry.Frame!;
        bool delta=frame.Packing!=0;
        byte[] pixels=delta && state.Previous?.Length==frame.ByteCount?(byte[])state.Previous.Clone():
            delta?throw new InvalidDataException("BDF 差分帧需要可用的前帧。"):new byte[frame.ByteCount];
        var wire=reader.Read(entry.Offset,checked((int)entry.Length),LegacyCompression.MaxOutput);
        int at=0,pos=0,baseOp=delta?6:4,steps=0;
        while(pos<pixels.Length && at<wire.Length)
        {
            if((steps++&2047)==0)token.ThrowIfCancellationRequested();
            int command=TakeCaf(wire,ref at,1);
            int count=command switch
            {
                0 or 1 or 2=>TakeCaf(wire,ref at,1),
                3 or 4=>1,
                5 when delta=>TakeCaf(wire,ref at,1),
                6 when delta=>TakeCaf(wire,ref at,2),
                _=>command-baseOp
            };
            Check(count>=0 && count<=(pixels.Length-pos)/3);
            int bytes=3*count;
            if(command<=4)
            {
                int distance=command==0?3:
                    3*TakeCaf(wire,ref at,command is 2 or 4?2:1);
                Check(distance>0 && distance<=pos);
                for(int i=0;i<bytes;i++,pos++)pixels[pos]=pixels[pos-distance];
                continue;
            }
            if(!delta || command>6)
            {
                Check(bytes<=wire.Length-at);
                wire.AsSpan(at,bytes).CopyTo(pixels.AsSpan(pos,bytes));
                at+=bytes;
            }
            pos+=bytes;
        }
        Check(delta?steps>0:pos==pixels.Length);
        state.Previous=pixels;
        return LegacyPictures.EncodeBgrFrame(frame.Width,frame.Height,pixels,token);
    }

    private static void ReadIkuraGan(DirectoryReader reader)
    {
        Check(At(reader.Read(0,8),"GANM0100"u8));
        int count=Count(reader.Dword(12));
        Check(count<=10000);
        const int index=0x2010;
        int start=index+16*count;
        var table=reader.Read(index,16*count);
        var first=new Dictionary<int,int>();
        for(int i=0;i<count;i++)
        {
            int id=unchecked((int)U32(table.AsSpan(16*i)));
            first.TryAdd(id,i);
        }
        for(int i=0;i<count;i++)
        {
            var row=table.AsSpan(16*i,16);
            int refId=unchecked((int)U32(row[4..]));
            int parent=refId==0?-1:first.GetValueOrDefault(refId,-1);
            if(parent==i)parent=-1;
            long at=U32(row[8..]),len=U32(row[12..]);
            Check(at>=start && len>0);
            reader.Add(AssetOrdinal(reader.Stem,i,2),at,len,Storage.GanFrame,
                frame:new(0,0,800,600,3,parent));
        }
    }

    private static byte[] RestoreGanFrame(DirectoryReader reader,int index,FrameSequence state,CancellationToken token)
    {
        // Retain at most one decoded frame, even when the directory contains many reference chains.
        var chain=new List<int>();
        var seen=new HashSet<int>();
        int current=index;
        while(current>=0 && (current!=state.Ordinal || state.Previous==null))
        {
            token.ThrowIfCancellationRequested();
            Check(seen.Add(current));
            chain.Add(current);
            current=reader.Rows[current].Frame!.Packing;
        }
        var frame=reader.Rows[index].Frame!;
        byte[] pixels=current<0?new byte[frame.ByteCount]:(byte[])state.Previous!.Clone();
        for(int i=chain.Count-1;i>=0;i--)
        {
            var entry=reader.Rows[chain[i]];
            var data=reader.Read(entry.Offset,checked((int)entry.Length),LegacyCompression.MaxOutput);
            if(entry.Frame!.Packing<0)ReadGanColors(data,pixels,token);
            else ApplyGanChanges(data,pixels,token);
        }
        state.Ordinal=index;
        state.Previous=pixels;
        return LegacyPictures.EncodeBgrFrame(frame.Width,frame.Height,pixels,token);
    }

    private static void ReadGanColors(ReadOnlySpan<byte> data,Span<byte> pixels,CancellationToken token)
    {
        int source=0,cursor=0,prior=-1,repeat=0;
        while(cursor<pixels.Length)
        {
            if((cursor&4095)==0)token.ThrowIfCancellationRequested();
            ReadGanRun(data,ref source,ref prior,ref repeat,pixels,ref cursor,pixels.Length-cursor);
        }
    }

    private static void ApplyGanChanges(ReadOnlySpan<byte> data,Span<byte> pixels,CancellationToken token)
    {
        int boundary=0;
        int size=TakeCaf(data,ref boundary,4);
        Check(size>=4 && size<=data.Length);
        var map=data[4..size];
        int changes=0,source=size,cursor=0,prior=-1,repeat=0;
        while(changes<map.Length && cursor<pixels.Length)
        {
            token.ThrowIfCancellationRequested();
            int amount=GanNumber(map,ref changes);
            Check(amount<=(pixels.Length-cursor)/3);
            int end=cursor+3*amount;
            while(cursor<end)ReadGanRun(data,ref source,ref prior,ref repeat,pixels,ref cursor,end-cursor);
            if(changes==map.Length)break;
            int skip=GanNumber(map,ref changes);
            Check(skip<=(pixels.Length-cursor)/3);
            cursor+=3*skip;
        }
        Check(repeat==0);
    }

    private static void ReadGanRun(ReadOnlySpan<byte> encoded,ref int source,ref int prior,ref int repeat,
        Span<byte> pixels,ref int cursor,int capacity)
    {
        if(repeat==0)
        {
            Check(source<=encoded.Length-3);
            int color=encoded[source]|(encoded[source+1]<<8)|(encoded[source+2]<<16);
            encoded.Slice(source,3).CopyTo(pixels.Slice(cursor,3));
            source+=3;
            cursor+=3;
            if(color==prior)repeat=Math.Max(0,GanNumber(encoded,ref source)-2);
            prior=color;
        }
        else
        {
            int count=Math.Min(repeat,capacity/3);
            for(int i=0;i<count;i++,cursor+=3)
            {
                pixels[cursor]=(byte)prior;
                pixels[cursor+1]=(byte)(prior>>8);
                pixels[cursor+2]=(byte)(prior>>16);
            }
            repeat-=count;
        }
    }

    private static int GanNumber(ReadOnlySpan<byte> data,ref int cursor)
    {
        int n=TakeCaf(data,ref cursor,1);
        if(n>=128)n=((n&127)<<8)|TakeCaf(data,ref cursor,1);
        if(n==32767)n=TakeCaf(data,ref cursor,4);
        Check(n>=0);
        return n;
    }

    private static void ReadPvnsPbz(DirectoryReader reader)
    {
        int count=Count(reader.Dword(4)),length=checked((int)reader.Dword(8));
        Check(length>=count*25L);
        byte[] table=reader.Read(16,length);
        DecodePvnsMask(table,PvnsReleaseKeys.Value.Archive,reader.Cancellation);
        int at=0;
        long start=16L+length;
        for(int i=0;i<count;i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(at<=table.Length-25);
            var row=table.AsSpan(at);
            int span=checked((int)U32(row));
            Check(span>=25 && span<=row.Length);
            string name=CString(row.Slice(24,span-24));
            reader.Add(name,start+U32(row[8..]),U32(row[4..]),Storage.PbzEntry);
            at+=span;
        }
    }

    private static void DecodePvnsMask(Span<byte> data,ReadOnlySpan<byte> key,CancellationToken token)
    {
        for(int i=0;i<data.Length;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            data[i]=unchecked((byte)((data[i]^key[i%key.Length])+128));
        }
    }

    private static byte[] RestorePvnsEntry(byte[] data,Entry entry,CancellationToken token)
    {
        var scheme=PvnsReleaseKeys.Value;
        DecodePvnsMask(data,scheme.Archive,token);
        if(!Path.GetExtension(entry.Name).Equals(".scr",StringComparison.OrdinalIgnoreCase) ||
            data.Length<=20 || !At(data,"PSRA"u8))return data;

        for(int i=4;i<20;i++)data[i]=unchecked((byte)((data[i]^245)-16));
        var body=data.AsSpan(20);
        uint mask=0x817543;
        for(int i=0;i<=body.Length-4;i+=4)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            BinaryPrimitives.WriteUInt32LittleEndian(body[i..],U32(body[i..])^mask);
            mask=unchecked(mask+0x1352467u);
        }
        uint expected=U32(data.AsSpan(4)),check=0;
        for(int i=0;i<body.Length;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            byte value=body[i];
            check+=value;
            body[i]=(byte)((value>>3)|(value<<5));
        }
        Check(check==expected);
        for(int i=0;i<body.Length-1;i+=2)(body[i],body[i+1])=(body[i+1],body[i]);
        for(int i=0;i<body.Length;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            body[i]=unchecked((byte)((body[i]^scheme.Script[i%scheme.Script.Length])+53));
        }
        int headerSize=checked((int)U32(data.AsSpan(8))),size=OutputLength(U32(data.AsSpan(16)));
        Check(headerSize>0 && headerSize<body.Length);
        var flags=new BurikoBits(body[..headerSize]);
        var bytes=body[headerSize..];
        byte[] output=new byte[size];
        for(int at=0,src=0;at<size;)
        {
            if((at&4095)==0)token.ThrowIfCancellationRequested();
            if(flags.Take(1)==0)output[at++]=(byte)(TakeCaf(bytes,ref src,1)^0x7E);
            else
            {
                int code=TakeCaf(bytes,ref src,2),dist=1+(code>>5),count=3+(code&31);
                Check(dist<=at && count<=size-at);
                for(int i=0;i<count;i++,at++)output[at]=output[at-dist];
            }
        }
        return output;
    }
}

internal static partial class LegacyPictures
{
    internal static byte[] EncodeBgrFrame(int width,int height,byte[] bgr,CancellationToken token) =>
        Raster(width,height,bgr,3,false,false,token).Body;
}

using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static (byte[] Body,string Ext) ReadKidPrt(byte[] data,CancellationToken token)
    {
        Need(data.Length>=20);
        int version=U(data,4),bits=U(data,6),paletteAt=U(data,8),at=U(data,10);
        int w=U(data,12),h=U(data,14),total=PixelCount(w,h),size=bits/8;
        bool alpha=I(data,16)!=0;
        Need(version is 101 or 102 && bits is 8 or 24 or 32 && at>=(version==102?28:20));
        int stride=(w*size+3)&~3;
        long body= (long)stride*h;
        Need(body+(alpha?total:0)<=data.Length-at);
        ReadOnlySpan<byte> index=data.AsSpan(at,(int)body);
        if(bits==8)Need(paletteAt>=(version==102?28:20) && paletteAt<=at-1024);
        var palette=bits==8?data.AsSpan(paletteAt,1024):Span<byte>.Empty;
        if(!alpha)return bits==8?FromPalette(w,h,index,palette,stride,token):
            Raster(w,h,index,size,true,false,token,stride);

        ReadOnlySpan<byte> opacity=data.AsSpan(at+(int)body,total);
        byte[] pixels=new byte[total*4];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            int row=(h-1-y)*stride;
            for(int x=0;x<w;x++)
            {
                var color=bits==8?palette.Slice(4*index[row+x],3):index.Slice(row+x*size,3);
                int p=y*w+x;
                color.CopyTo(pixels.AsSpan(4*p));
                pixels[4*p+3]=opacity[p];
            }
        }
        return Encode(w,h,pixels,token);
    }

    internal static byte[] AiryuBgrPng(int width,int height,byte[] pixels,CancellationToken token)=>
        Rgb16(width,height,pixels,true,token,false).Body;

    internal static byte[] ReadXusePng(int width,int height,byte[] bytes,bool masked,CancellationToken token)
    {
        int count=PixelCount(width,height);
        var palette=bytes.AsSpan(bytes.Length-1024);
        var colors=bytes.AsSpan(0,count);
        if(!masked)return FromPalette(width,height,colors,palette,width,token).Body;

        int stride=(width/8+1)&~1;
        ReadOnlySpan<byte> alpha=bytes.AsSpan(count,stride*height);
        var output=new byte[4*count];
        for(int y=0;y<height;y++)
        {
            token.ThrowIfCancellationRequested();
            int row=height-1-y;
            for(int x=0;x<width;x++)
            {
                var pixel=output.AsSpan(4*(y*width+x),4);
                palette.Slice(colors[row*width+x]*4,3).CopyTo(pixel);
                bool transparent=(alpha[row*stride+x/8]&(128>>(x&7)))!=0;
                pixel[3]=transparent?(byte)0:(byte)255;
            }
        }
        return Encode(width,height,output,token).Body;
    }

    private sealed record ArkCode(int Symbol,ArkCode? Left=null,ArkCode? Right=null);

    private static (byte[] Body,string Ext) ReadArkCmp(byte[] data,CancellationToken token)
    {
        Need(data.Length>=137);
        int w=U(data,0),h=U(data,2),size=PixelCount(w,h);
        int start=data[4]==0?5:9;
        int head=start+132;
        Need(head<data.Length && I(data,head-4)==data.Length-head);
        var codes=new PriorityQueue<ArkCode,(uint Total,int Tie)>();
        int seq=0;
        for(int i=0;i<255;i++)
        {
            uint weight=i<32?(uint)I(data,start+4*i):0;
            codes.Enqueue(new(i),(weight,-seq++));
        }
        while(codes.Count>1)
        {
            codes.TryDequeue(out var a,out var first);
            codes.TryDequeue(out var b,out var second);
            codes.Enqueue(new(-1,a,b),(unchecked(first.Total+second.Total),-seq++));
        }

        var root=codes.Dequeue();
        byte[] planes=new byte[size*3];
        int running=0;
        var bits=new BurikoBits(data.AsSpan(head));
        for(int i=0;i<planes.Length;i++)
        {
            if((i&0x3fff)==0)token.ThrowIfCancellationRequested();
            ArkCode current=root;
            while(current.Symbol<0)current=bits.Take(1)!=0?current.Left!:current.Right!;
            Need(current.Symbol<32);
            running=(running+current.Symbol)&31;
            planes[i]=(byte)running;
        }
        byte[] pixels=new byte[size*2];
        for(int i=0;i<size;i++)
        {
            if((i&0x3fff)==0)token.ThrowIfCancellationRequested();
            int word=planes[i]|(planes[size+i]<<5)|(planes[2*size+i]<<10);
            BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(2*i),(ushort)word);
        }
        return Rgb16(w,h,pixels,true,token,false);
    }
}

using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? Pc98Candidate(ReadOnlySpan<byte> data,string ext,long length)
    {
        if(ext is ".pr1" or ".an1" && length>60 && U(data,8)>0 && U(data,10)>0 &&
            8L*U(data,8)*U(data,10)<=MaxPixels)return ext==".pr1"?"PR1":"AN1";
        if(ext==".ug" && length>40 && Pc98Shape(8*(U(data,4)-U(data,0)+1),U(data,6)-U(data,2)+1,512))return "UG";
        if(ext==".dpc" && data.Length>=40 && length>40 && U(data,36)>0 && U(data,38)>0 &&
            (short)U(data,32)>=0 && (short)U(data,34)>=0 && U(data,32)+U(data,36)<=2048 &&
            U(data,34)+U(data,38)<=2048)return "DPC";
        if(ext==".gra" && data.Length>=48 && TiareHeader(data[..48])>=0)return "GRA/TIARE";
        if(ext is ".g" or "" && length>=61 && Pc98Shape(Be(data,6),Be(data,8)))return "G/SYSTEM98";
        if(ext is ".des" or "" && length>52 && Pc98Shape(Be(data,0),Be(data,2)))return "DES98";
        return null;
    }

    private static bool Pc98Shape(int w,int h,int maxHeight=400)=>w is >0 and <=640 && h>0 && h<=maxHeight && (w&7)==0;
    private static int Be(ReadOnlySpan<byte> bytes,int at)=>BinaryPrimitives.ReadUInt16BigEndian(bytes[at..]);

    private static int TiareHeader(ReadOnlySpan<byte> input)
    {
        int mark=input.IndexOf((byte)0x1a);
        if(mark<0)return -1;
        int stop=input[(mark+1)..].IndexOf((byte)0);
        if(stop<0)return -1;
        int h=mark+2+stop;
        return h<=input.Length-4 && input[h+3]==4?h:-1;
    }

    private static (byte[] Body,string Ext) ReadPc98Image(byte[] data,string tag,CancellationToken token)
    {
        if(tag is "PR1" or "AN1")return ReadDiscoveryPlanes(data,tag=="AN1",token);
        int start,w,h;
        Span<byte> colors=stackalloc byte[64];
        switch(tag)
        {
            case "DPC":
                w=U(data,36);h=U(data,38);start=40;
                for(int i=0;i<16;i++)
                {
                    int item=U(data,2*i);
                    colors[4*i]=(byte)(((item>>2)&15)*17);
                    colors[4*i+1]=(byte)((item>>12)*17);
                    colors[4*i+2]=(byte)(((item>>7)&15)*17);
                    colors[4*i+3]=(item&1)==0?(byte)255:(byte)0;
                }
                break;
            case "UG":
                w=8*(U(data,4)-U(data,0)+1);h=U(data,6)-U(data,2)+1;start=40;
                for(int i=0;i<16;i++)
                {
                    int item=U(data,8+2*i);
                    colors[4*i]=(byte)((item&15)*17);
                    colors[4*i+1]=(byte)(((item>>8)&15)*17);
                    colors[4*i+2]=(byte)(((item>>4)&15)*17);
                    colors[4*i+3]=255;
                }
                break;
            case "GRA/TIARE":
                int header=TiareHeader(data.AsSpan(0,48));
                Need(header>=0 && header<=data.Length-10);
                int pos=header+10+Be(data,header+8);
                Need(pos<=data.Length-4);
                w=Be(data,pos);h=Be(data,pos+2);start=pos+4;
                if((data[header]&128)==0)
                {
                    Need(start<=data.Length-48);
                    Pc98RgbPalette(data.AsSpan(start,48),colors);
                    start+=48;
                }
                else for(int i=0;i<16;i++)
                {
                    int level=i<8?119:255;
                    colors[4*i]=(i&1)==0?(byte)0:(byte)level;
                    colors[4*i+1]=(i&4)==0?(byte)0:(byte)level;
                    colors[4*i+2]=(i&2)==0?(byte)0:(byte)level;
                    colors[4*i+3]=255;
                }
                break;
            default:
                int dimensions=tag=="G/SYSTEM98"?6:0;
                w=Be(data,dimensions);h=Be(data,dimensions+2);
                start=dimensions+52;
                Need(Pc98Shape(w,h) && start<=data.Length);
                Pc98RgbPalette(data.AsSpan(dimensions+4,48),colors);
                break;
        }
        Need((w&1)==0 && w<=32768 && h<=32768 && start<data.Length);
        int count=PixelCount(w,h);
        byte[] indices=ReadPc98Pairs(data.AsSpan(start),w,h,tag=="UG",count,token);
        return IndexedColors(w,h,indices,colors,token);
    }

    private static void Pc98RgbPalette(ReadOnlySpan<byte> rgb,Span<byte> colors)
    {
        for(int i=0;i<16;i++)
        {
            colors[4*i]=rgb[3*i+2];
            colors[4*i+1]=rgb[3*i+1];
            colors[4*i+2]=rgb[3*i];
            colors[4*i+3]=255;
        }
    }

    private static (byte[] Body,string Ext) IndexedColors(int w,int h,ReadOnlySpan<byte> indices,ReadOnlySpan<byte> colors,CancellationToken token)
    {
        int count=PixelCount(w,h);
        Need(indices.Length==count && colors.Length is >=4 and <=1024 && (colors.Length&3)==0);
        int paletteSize=colors.Length/4;
        var pixels=new byte[4*count];
        for(int i=0;i<count;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            Need(indices[i]<paletteSize);
            colors.Slice(4*indices[i],4).CopyTo(pixels.AsSpan(4*i,4));
        }
        return Encode(w,h,pixels,token);
    }

    private static byte[] ReadPc98Pairs(ReadOnlySpan<byte> bytes,int w,int h,bool vertical,int count,CancellationToken token)
    {
        byte[] result=new byte[count];
        int baseBytes=vertical?4*h:2*w,end=3*baseBytes,mode=0,write=baseBytes,outAt=0;
        var block=new byte[end];
        Span<byte> predictor=stackalloc byte[256];
        for(int high=0;high<16;high++)
            for(int low=0;low<16;low++)predictor[16*high+low]=(byte)(((high-low)&15)<<4);
        var bits=new BurikoBits(bytes);
        byte first=ReadPc98Sample(ref bits,predictor,0);
        byte second=ReadPc98Sample(ref bits,predictor,first);
        for(int i=0;i<baseBytes+(vertical?2:0);i+=2){block[i]=first;block[i+1]=second;}
        while(outAt<(vertical?w:count))
        {
            token.ThrowIfCancellationRequested();
            int reference=vertical?-2*h:-w;
            bool pairRepeat=false;
            if(bits.Take(1)==0)
            {
                if(bits.Take(1)==0)
                {
                    reference=-4;
                    pairRepeat=block[write-1]==block[write-2];
                }
            }
            else if(bits.Take(1)==0)reference=vertical?reference+4:2*reference;
            else if(bits.Take(1)==0)reference=vertical?reference-4:reference+1;
            else reference=vertical?2*reference:reference-1;
            if(reference==mode)
            {
                do
                {
                    first=ReadPc98Sample(ref bits,predictor,block[write-1]);
                    second=ReadPc98Sample(ref bits,predictor,first);
                    block[write++]=first;block[write++]=second;
                    if(write==Boundary() && Flush())return result;
                }
                while(bits.Take(1)!=0);
                mode=0;
                continue;
            }
            mode=reference;
            int pos=write+(pairRepeat?-2:reference),pairs=1;
            if(bits.Take(1)!=0)
            {
                int width=1;
                while(bits.Take(1)!=0)
                {
                    width++;
                    Need(width<=24);
                }
                pairs=(1<<width)|bits.Take(width);
            }
            while(pairs>0)
            {
                int take=Math.Min(pairs,(Boundary()-write)/2);
                Need(pos>=0 && pos<=end-2*take);
                for(int i=0;i<2*take;i++)block[write+i]=block[pos+i];
                write+=2*take;pos+=2*take;pairs-=take;
                if(write!=Boundary())continue;
                if(Flush())return result;
                pos-=2*baseBytes;
            }
        }
        return result;

        int Boundary()=>vertical?end:baseBytes+Math.Min(end-baseBytes,count-outAt);

        bool Flush()
        {
            if(vertical)
            {
                for(int y=0;y<h;y++)
                    for(int pair=0;pair<4;pair++)
                    {
                        int at=baseBytes+2*(pair*h+y),dst=y*w+outAt+2*pair;
                        result[dst]=(byte)(block[at]>>4);
                        result[dst+1]=(byte)(block[at+1]>>4);
                    }
                outAt+=8;
            }
            else
            {
                int n=Math.Min(count-outAt,end-baseBytes);
                for(int i=0;i<n;i++)result[outAt++]=(byte)(block[baseBytes+i]>>4);
            }
            block.AsSpan(2*baseBytes,baseBytes).CopyTo(block);
            write=baseBytes;
            return outAt>=(vertical?w:count);
        }
    }

    private static byte ReadPc98Sample(ref BurikoBits bits,scoped Span<byte> dictionary,int index)
    {
        int rank;
        if(bits.Take(1)!=0)rank=bits.Take(1);
        else
        {
            rank=1;
            if(bits.Take(1)!=0)
            {
                if(bits.Take(1)!=0)rank=2+bits.Take(1);
                rank=2*rank+bits.Take(1);
            }
            rank=2*rank+bits.Take(1);
        }
        byte value=dictionary[index+rank];
        if(rank!=0)
        {
            dictionary.Slice(index,rank).CopyTo(dictionary[(index+1)..]);
            dictionary[index]=value;
        }
        return value;
    }
}

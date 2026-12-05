using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? ReaderForStudioRaster(ReadOnlySpan<byte> h,string ext,long length)
    {
        if(h.StartsWith("MCG"u8) && h.Length>=16 && h[3]<=5 && BigWord(h,12)>0 && BigWord(h,14)>0)
            return "MCG/MEBIUS";
        if(h.StartsWith("CP2\0"u8) && h.Length>=32 && I(h,12) is 8 or 24 or 32 && I(h,4)>0 && I(h,8)>0)
            return "CP2";
        if(h[0]==0x89 && h[1..].StartsWith("KGD"u8) && h.Length>=25 && I(h,4)==16 && h[8]==1)
            return "KGD";
        if(h.Length>=12 && (ext==".gss" || I(h,0) is 0x20575a52 or 0x20574242 or 0x20574346) && GssHeader(h))
            return "GSS";
        if(ext==".cii" && CiiHeader(h,length))return "CII";
        if(ext==".spl" && U(h,0)<=256 && length>6+8L*U(h,0))return "SPL";
        if(ext==".mag" && BananaMagHeader(h,length))return "MAG";
        return null;
    }

    private static bool BananaMagHeader(ReadOnlySpan<byte> h,long length)
    {
        if(h.Length<36 || length<=36 || I(h,16)!=0 || I(h,20)!=0)return false;
        long x=I(h,0),y=I(h,4),w=I(h,8)-x,height=I(h,12)-y,backWidth=I(h,24),backHeight=I(h,28),alpha=I(h,32);
        if(backWidth is <=0 or >8192 || backHeight is <=0 or >8192 || x>=backWidth || y>=backHeight ||
            w<=0 || w>backWidth || height<=0 || height>backHeight || w*height>MaxPixels)return false;
        return alpha==0 || alpha>0 && alpha<length-36 && x>=0 && y>=0 &&
            x+w<=backWidth && y+height<=backHeight && backWidth*backHeight<=MaxPixels;
    }

    internal static (byte[] Body,string Ext) ReadBananaMag(byte[] data,CancellationToken token,out int x,out int y)
    {
        Need(BananaMagHeader(data,data.Length));
        x=I(data,0);y=I(data,4);
        int width=I(data,8)-x,height=I(data,12)-y,stride=width*3,alpha=I(data,32);
        int colorBytes=alpha==0?data.Length-36:alpha;
        byte[] colors=LegacyCompression.Lzss(data.AsSpan(36,colorBytes),token,stride*height,budget:MaxBytes);
        for(int at=3;at<stride;at++)colors[at]=(byte)(colors[at]+colors[at-3]);
        for(int row=1;row<height;row++)
        {
            token.ThrowIfCancellationRequested();
            int offset=row*stride;
            for(int j=0;j<stride;j++)colors[offset+j]=(byte)(colors[offset+j]+colors[offset+j-stride]);
        }
        if(alpha==0)return Raster(width,height,colors,3,true,false,token);
        int fullWidth=I(data,24),fullHeight=I(data,28);
        byte[] mask=LegacyCompression.Lzss(data.AsSpan(36+alpha),token,fullWidth*fullHeight,budget:MaxBytes);
        byte[] merged=new byte[width*height*4];
        for(int row=0;row<height;row++)
        {
            token.ThrowIfCancellationRequested();
            int source=(height-1-row)*stride,maskAt=(fullHeight-1-y-row)*fullWidth+x;
            for(int column=0,dest=row*width*4;column<width;column++,dest+=4,source+=3)
            {
                colors.AsSpan(source,3).CopyTo(merged.AsSpan(dest));
                merged[dest+3]=mask[maskAt+column];
            }
        }
        return Encode(width,height,merged,token);
    }

    internal static (byte[] Body,string Ext) ReadMebiusMcg(byte[] data,CancellationToken token,out int x,out int y)
    {
        Need(data.Length>=16 && data.AsSpan().StartsWith("MCG"u8) && data[3]<=5);
        int method=data[3],w=BigWord(data,12),h=BigWord(data,14),count=PixelCount(w,h);
        x=(short)BigWord(data,8);y=(short)BigWord(data,10);
        if(method is 1 or 4)
        {
            var raw=data.AsSpan(16);
            return method==4?Gray(w,h,raw,true,token):Raster(w,h,raw,4,true,false,token);
        }
        int step=method==5?1:4,planes=method==5?1:method==3?4:3;
        byte[] bytes=new byte[count*step];
        if(method==0)
        {
            Need(data.Length==16+3*count);
            for(int channel=0;channel<3;channel++)
            {
                token.ThrowIfCancellationRequested();
                for(int i=0;i<count;i++)bytes[i*4+channel]=data[16+channel*count+i];
            }
        }
        else
        {
            Need(data.Length>17);
            int marker=data[16],at=17;
            for(int c=0;c<planes;c++)
            {
                int written=0;
                while(written<count)
                {
                    if((written&4095)==0)token.ThrowIfCancellationRequested();
                    Need(at<data.Length);
                    byte value=data[at++];
                    int repeat=1;
                    if(value==marker)
                    {
                        Need(at<=data.Length-2);
                        repeat=data[at++];
                        value=data[at++];
                    }
                    Need(repeat<=count-written);
                    for(int j=0;j<repeat;j++,written++)bytes[written*step+c]=value;
                }
            }
            Need(at==data.Length);
        }
        return method==5?Gray(w,h,bytes,true,token):Raster(w,h,bytes,4,true,method==3,token);
    }

    private static int BigWord(ReadOnlySpan<byte> data,int at)=>BinaryPrimitives.ReadUInt16BigEndian(data[at..]);

    private static bool GssHeader(ReadOnlySpan<byte> input)
    {
        uint key=(uint)I(input,0)^0x00535347u;
        Span<byte> prefix=stackalloc byte[12];
        input[..12].CopyTo(prefix);
        LegacyCompression.ApplyAgs32Mask(prefix,key,default);
        int output=I(prefix,4);
        return output is >40 and <=MaxBytes && (prefix[8]&15)==8 && (prefix[8]*256+prefix[9])%31==0;
    }

    private static (byte[] Body,string Ext) ReadStudioGss(byte[] input,CancellationToken token)
    {
        Need(input.Length>=12 && GssHeader(input));
        LegacyCompression.ApplyAgs32Mask(input,(uint)I(input,0)^0x00535347u,token);
        byte[] dib=LegacyCompression.Inflate(input.AsSpan(8),token,I(input,4));
        int body=I(dib,0),w=I(dib,4),h=I(dib,8),depth=U(dib,14)/8;
        Need(body>=40 && body<dib.Length && U(dib,14) is 24 or 32);
        return Raster(w,h,dib.AsSpan(body),depth,true,depth==4,token);
    }

    private static bool CiiHeader(ReadOnlySpan<byte> h,long length)
    {
        int type=U(h,0),w=U(h,2),height=U(h,4),colors=U(h,6);
        if(w==0 || height==0 || w>32767 || height>32767 || (long)w*height>MaxPixels)return false;
        return type switch
        {
            5=>w>=2 && w%2==0 && height>=2 && 6L+6L*(w/2)*(height/2)==length,
            2 or 0x8002=>w%2==0 && colors is >0 and <=16 && 8+4L*colors<length,
            3 or 0x8003=>colors is >0 and <=256 && 8+4L*colors<length,
            _=>false
        };
    }

    private static (byte[] Body,string Ext) ReadUncannyCii(byte[] input,CancellationToken token)
    {
        Need(input.Length>=8 && CiiHeader(input,input.Length));
        int type=U(input,0),w=U(input,2),h=U(input,4),colors=U(input,6),at=8;
        if(type==5)
        {
            at=6;
            int pitch=3*w;
            byte[] pixels=new byte[pitch*h];
            for(int y=0;y<h-1;y+=2)
            {
                token.ThrowIfCancellationRequested();
                for(int x=0;x<w-1;x+=2)
                {
                    int a=(sbyte)input[at++],b=(sbyte)input[at++];
                    int blue=(29145*b-21601*a)>>14,green=(-5312*a-11083*b)>>14,red=(18651*a+10638*b)>>14;
                    for(int cell=0;cell<4;cell++)
                    {
                        int dest=pitch*(y+(cell>>1))+3*(x+(cell&1));
                        int light=input[at++];
                        pixels[dest]=Saturated(light+blue);
                        pixels[dest+1]=Saturated(light+green);
                        pixels[dest+2]=Saturated(light+red);
                    }
                }
            }
            return Raster(w,h,pixels,3,false,false,token);
        }
        bool nibble=(type&0x7fff)==2;
        var palette=input.AsSpan(at,4*colors);
        at+=palette.Length;
        int pitchIndex=nibble?w/2:w;
        int storedSize=pitchIndex*((h+1)&~1),visibleSize=pitchIndex*h;
        byte[] indices=new byte[storedSize];
        if((type&0x8000)==0)
        {
            Need(input.Length-at==storedSize);
            input.AsSpan(at).CopyTo(indices);
        }
        else
        {
            for(int dest=0;dest<indices.Length;)
            {
                token.ThrowIfCancellationRequested();
                Need(at<input.Length);
                int code=input[at++],amount=(code&127)+1;
                Need(amount<=indices.Length-dest);
                if(code>=128)
                {
                    Need(at<input.Length);
                    indices.AsSpan(dest,amount).Fill(input[at++]);
                }
                else
                {
                    Need(amount<=input.Length-at);
                    input.AsSpan(at,amount).CopyTo(indices.AsSpan(dest));
                    at+=amount;
                }
                dest+=amount;
            }
            Need(at==input.Length);
        }
        if(!nibble)return FromPalette(w,h,indices.AsSpan(0,visibleSize),palette,w,token,false);
        byte[] expanded=new byte[w*h];
        for(int i=0;i<visibleSize;i++)
        {
            expanded[2*i]=(byte)(indices[i]>>4);
            expanded[2*i+1]=(byte)(indices[i]&15);
        }
        return FromPalette(w,h,expanded,palette,w,token,false);

        static byte Saturated(int value)=>(byte)Math.Clamp(value,0,255);
    }

    private static (byte[] Body,string Ext) ReadAquariumCp2(byte[] input,CancellationToken token)
    {
        Need(input.Length>=32 && input.AsSpan().StartsWith("CP2\0"u8));
        int w=I(input,4),h=I(input,8),depth=I(input,12),flags=I(input,20),at=32;
        int count=PixelCount(w,h);
        Need(depth is 8 or 24 || depth==32 && (flags&32)==0);
        int channels=depth/8,rowWidth=(w+31)&~31,pitch=rowWidth*channels;
        Need(depth!=8 || input.Length-at>=1024);
        var palette=depth==8?input.AsSpan(at,1024):Span<byte>.Empty;
        at+=palette.Length;
        byte[] color=TakePlane(checked(pitch*h));
        if((flags&32)==0)
            return depth==8?FromPalette(w,h,color,palette,pitch,token):Raster(w,h,color,channels,true,false,token,pitch);

        byte[] alpha=TakePlane(checked(rowWidth*h));
        byte[] merged=new byte[4*count];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            int source=(h-1-y)*pitch,a=y*rowWidth;
            for(int x=0,dest=y*w*4;x<w;x++,source+=channels,dest+=4)
            {
                var rgb=depth==8?palette.Slice(color[source]*4,3):color.AsSpan(source,3);
                rgb.CopyTo(merged.AsSpan(dest));
                merged[dest+3]=alpha[a+x];
            }
        }
        return Encode(w,h,merged,token);

        byte[] TakePlane(int size)
        {
            Need(size<=MaxBytes && at<=input.Length);
            if((flags&15)==0)
            {
                Need(size<=input.Length-at);
                byte[] raw=input.AsSpan(at,size).ToArray();
                at+=size;
                return raw;
            }
            Need(at<=input.Length-8);
            int stored=I(input,at);
            Need(stored>0 && stored<=input.Length-at-8);
            byte[] decoded=LegacyCompression.ExpandAquarium(input.AsSpan(at+8,stored),size,token);
            at+=8+stored;
            return decoded;
        }
    }

    private static (byte[] Body,string Ext) ReadZyxSpl(byte[] input,CancellationToken token)
    {
        int tiles=U(input,0),at=2+8*tiles;
        Need(tiles<=256 && input.Length>at+4);
        int w=U(input,at),h=U(input,at+2),count=PixelCount(w,h);
        Need(w<=32767 && h<=32767);
        for(int i=0;i<tiles;i++)
        {
            int offset=2+8*i,x=U(input,offset),y=U(input,offset+2),right=U(input,offset+4),bottom=U(input,offset+6);
            Need(x<right && right<=w && y<bottom && bottom<=h);
        }
        at+=4;
        byte[] pixels=new byte[3*count];
        for(int outAt=0;outAt<pixels.Length;)
        {
            token.ThrowIfCancellationRequested();
            int code=Take();
            if(code>=5)
            {
                int total=3*(code-4);
                Need(total<=input.Length-at && total<=pixels.Length-outAt);
                input.AsSpan(at,total).CopyTo(pixels.AsSpan(outAt));
                at+=total;
                outAt+=total;
                continue;
            }
            int repeat=code<3?Take():1,distance=code switch {0=>1,1 or 3=>Take(),_=>TakeWord()};
            int bytes=3*repeat;
            Need(distance>0 && 3*distance<=outAt && bytes<=pixels.Length-outAt);
            int start=outAt-3*distance;
            for(int i=0;i<bytes;i++)pixels[outAt++]=pixels[start+i];
        }
        Need(at==input.Length);
        return Raster(w,h,pixels,3,false,false,token);

        int Take(){Need(at<input.Length);return input[at++];}
        int TakeWord(){int low=Take();return low+(Take()<<8);}
    }

    private static (byte[] Body,string Ext) ReadKgdChunks(byte[] input,CancellationToken token)
    {
        Need(input.Length>=30 && input[0]==0x89 && input.AsSpan(1).StartsWith("KGD"u8) && I(input,4)==16 && input[8]==1);
        int w=I(input,9),h=I(input,13),depth=input[17],color=input[18];
        PixelCount(w,h);
        Need(color==0 && depth is 1 or 2 or 4 or 8 || color is 2 or 4 or 6 && depth==8);
        using var png=new MemoryStream();
        png.Write([137,80,78,71,13,10,26,10]);
        Span<byte> header=stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteInt32BigEndian(header,w);
        BinaryPrimitives.WriteInt32BigEndian(header[4..],h);
        header[8]=(byte)depth;
        header[9]=(byte)color;
        PgdPng.Chunk(png,"IHDR"u8,header);
        int at=25,blocks=0;
        while(at<input.Length)
        {
            token.ThrowIfCancellationRequested();
            Need(at<=input.Length-5);
            int size=I(input,at),type=input[at+4];
            at+=5;
            if(type!=2)
            {
                Need(size==0 && at==input.Length);
                break;
            }
            Need(size>0 && size<=input.Length-at);
            PgdPng.Chunk(png,"IDAT"u8,input.AsSpan(at,size));
            at+=size;
            blocks++;
        }
        Need(blocks>0);
        PgdPng.Chunk(png,"IEND"u8,[]);
        var raster=WrappedPictures.DecodePngPixels(png.ToArray(),token);
        if(color is 2 or 6)
        {
            for(int i=0;i<raster.Bgra.Length;i+=4)
            {
                if((i&65535)==0)token.ThrowIfCancellationRequested();
                (raster.Bgra[i],raster.Bgra[i+2])=(raster.Bgra[i+2],raster.Bgra[i]);
            }
        }
        return (PgdPng.Encode(raster,token),".png");
    }
}

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? LegacyBitmapCandidate(ReadOnlySpan<byte> h,string ext,long size)
    {
        if(h.StartsWith("tbl\0"u8) && h.Length>=20)return "TBL/PAN";
        if(h.StartsWith("FRM\0"u8) && h.Length>=16)return "FRM";
        if(h.StartsWith("CP3X"u8) && h.Length>=60)return "CP3";
        if(h.StartsWith("MSK0"u8) && h.Length>=16)return "MSK0";
        if(h.StartsWith("KSLM"u8) && h.Length>=20)return "KSL";
        if((h.StartsWith("cwd format  - version 1.00 -"u8) || h.StartsWith("cwd format - version 1.00 -"u8)) && h.Length>=56)return "CWD";
        if(h.StartsWith("!WBM"u8) && h.Length>=14)return "WBM/HYPATIA";
        if(h.StartsWith("BC"u8) && h.Length>=54 && I(h,2)==size &&
            I(h,10)>=54 && I(h,10)<=size-10 && U(h,28) is 8 or 16 or 24 or 32)return "BC";
        if(ext==".wmk" && ExactPlane(I(h,0),I(h,4),size-16,1))return "WMK";
        if(ext==".mbp" && ExactPlane(I(h,0),I(h,4),size-8,2))return "MBP";
        if(ext==".msk" && U(h,0)<=0x1000 && U(h,2)<=0x1000 && ExactPlane(U(h,0),U(h,2),size-4,1))return "MSK/G16";
        if(ext==".ard" && size==0x12c000)return "ARD";
        if(ext==".alp" && size==0x25800)return "ALP/BeF";
        return CherryPictureCandidate(h,ext,size)??AdditionalRasterCandidate(h,ext,size);
    }

    private static bool ExactPlane(int w,int h,long size,int depth)=>
        w>0 && h>0 && (long)w*h<=MaxPixels && (long)w*h*depth==size;

    private static (byte[] Body,string Ext) RestoreLegacyBitmap(byte[] source,string tag,CancellationToken token)
    {
        switch(tag)
        {
            case "TBL/PAN":return UnscaledMask(source,12,16,20,token);
            case "MSK0":return UnscaledMask(source,8,12,16,token);
            case "WMK":return UnscaledMask(source,0,4,8,token);
            case "KSL":
                int w=I(source,12),h=I(source,16),sample=PixelCount(w,h);
                Need(I(source,8)==sample && source.Length>=20+sample);
                var gray=source.AsSpan(20,sample);
                Xor(gray,[(byte)(source[4]^source[5])],token);
                return Gray(w,h,gray,false,token);
            case "ALP/BeF":return ScaledMask(source,0,320,480,64,token);
            case "MSK/G16":return ScaledMask(source,4,U(source,0),U(source,2),8,token);
            case "WBM/HYPATIA":return HypatiaBitmap(source,null,token);
            case "CP3":
                w=I(source,52);h=I(source,56);sample=PixelCount(w,h);
                Need(source.Length>=60+4*sample);
                return Raster(w,h,source.AsSpan(60,4*sample),4,true,true,token);
            case "ARD":
                for(int i=0;i<source.Length;i+=4)
                {
                    if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                    (source[i],source[i+1],source[i+2],source[i+3])=(source[i+1],source[i+2],source[i+3],source[i]);
                }
                return Raster(640,480,source,4,false,true,token);
            case "CWD":
                int salt=0x259a+source[52];
                w=unchecked(I(source,44)+salt);h=unchecked(I(source,48)+salt);sample=PixelCount(w,h);
                Need(source.Length>=56+2*sample);
                return Rgb16(w,h,source.AsSpan(56,2*sample),false,token,false);
            case "MBP":
                return Rgb16(I(source,0),I(source,4),source.AsSpan(8),false,token,false);
            case "FRM":
                w=I(source,4);h=I(source,8);
                PixelCount(w,h);
                int pitch=I(source,12);
                Need(pitch>=w && (long)pitch*h<=source.Length-1040);
                return FromPalette(w,h,source.AsSpan(1040,pitch*h),source.AsSpan(16,1024),pitch,token,false);
            case "BC":return RestoreTx04(source,token);
            default:return RestoreCherryBitmap(source,tag,token);
        }
    }

    private static (byte[] Body,string Ext) UnscaledMask(byte[] source,int x,int y,int start,CancellationToken token)
    {
        int w=I(source,x),h=I(source,y),n=PixelCount(w,h);
        Need(source.Length>=start+n);
        return Gray(w,h,source.AsSpan(start,n),false,token);
    }

    private static (byte[] Body,string Ext) ScaledMask(byte[] source,int offset,int w,int h,int max,CancellationToken token)
    {
        int n=PixelCount(w,h);
        Need(source.Length==offset+n);
        var pixels=source.AsSpan(offset,n);
        for(int i=0;i<n;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            pixels[i]=unchecked((byte)(255*pixels[i]/max));
        }
        return Gray(w,h,pixels,false,token);
    }

    internal static (byte[] Body,string Ext) HypatiaBitmap(byte[] input,string? directory,CancellationToken token)
    {
        int w=U(input,4),h=U(input,6),size=PixelCount(w,h);
        Need(input.Length>=12+size);
        var pixels=input.AsSpan(12,size);
        if(directory!=null && HypatiaPalettePath(directory) is {} palettePath)
        {
            var paletteFile=new FileInfo(palettePath);
            Need((paletteFile.Attributes&FileAttributes.ReparsePoint)==0 && paletteFile.Length is >=768 and <=772);
            byte[] rgb=File.ReadAllBytes(palettePath),colors=new byte[1024];
            for(int n=0;n<256;n++)
            {
                colors[4*n]=rgb[3*n+2];colors[4*n+1]=rgb[3*n+1];
                colors[4*n+2]=rgb[3*n];colors[4*n+3]=255;
            }
            return FromPalette(w,h,pixels,colors,w,token,false);
        }
        return Gray(w,h,pixels,false,token);
    }

    internal static string? HypatiaPalettePath(string directory)
    {
        string path=Path.Combine(directory,"data.act");
        return File.Exists(path)?path:null;
    }

    private static (byte[] Body,string Ext) RestoreTx04(byte[] input,CancellationToken token)
    {
        int w=I(input,18),h=I(input,22),depth=U(input,28)/8,position=I(input,10);
        PixelCount(w,h);
        Need(position>=54 && position<=input.Length-10 && input.AsSpan(position).StartsWith("TX04"u8) &&
            U(input,position+6)==h);
        int stride=U(input,position+4),pitch=(stride+3)&~3;
        Need(depth is >=1 and <=4 && stride>=w*depth && (long)pitch*h<=MaxBytes);
        byte[] pixels=ExpandTx04(input,position+8,stride,pitch*h,token);

        if(depth>1)
            for(int y=0;y<h;y++)
            {
                token.ThrowIfCancellationRequested();
                int row=y*stride;
                for(int x=depth;x<w*depth;x++)pixels[row+x]=unchecked((byte)(pixels[row+x]+pixels[row+x-depth]));
            }
        if(depth==2)return Rgb16(w,h,pixels,true,token,false,pitch);
        if(depth>=3)return Raster(w,h,pixels,depth,true,depth==4,token,pitch);
        int colors=I(input,46);
        if(colors<=0)colors=256;
        Need(colors<=256 && 54+4*colors<=I(input,10));
        return FromPalette(w,h,pixels,input.AsSpan(54,colors*4),pitch,token);

    }

    private static byte[] ExpandTx04(byte[] input,int position,int stride,int length,CancellationToken token)
    {
        Need(length>=2);
        byte[] pixels=new byte[length];
        pixels[0]=Code();pixels[1]=Code();
        for(int dest=2;dest<pixels.Length;)
        {
            if((position&0xfff)==0)token.ThrowIfCancellationRequested();
            int control=Code(),count,read;
            if(control>=0xe0)
            {
                count=Math.Min(1+(control&31),pixels.Length-dest);
                Need(count<=input.Length-position);
                input.AsSpan(position,count).CopyTo(pixels.AsSpan(dest));position+=count;dest+=count;
                continue;
            }
            if(control>=0xc0)
            {
                _=Code();count=Code();read=dest-1-(control&31);
            }
            else if(control<0x40)
            {
                count=(control&7)==7?Code():2+(control&7);
                read=dest-1-((control>>3)&7);
            }
            else
            {
                count=(control&3)==3?Code():2+(control&3);
                read=dest-stride*(control<0x80?1:2)+((control>>2)&15)-8;
            }
            count=Math.Min(count,pixels.Length-dest);
            Need(count==0 || read>=0 && read<dest);
            for(int i=0;i<count;i++)pixels[dest++]=pixels[read++];
        }

        return pixels;
        byte Code(){Need(position<input.Length);return input[position++];}
    }

    private static string? CherryPictureCandidate(ReadOnlySpan<byte> h,string ext,long size)
    {
        if(ext!=".grp" || h.Length<24)return null;
        if(h.Length>=40 && I(h,8)==0xffff && I(h,24) is 8 or 24 or 32 &&
            ValidCherrySize(I(h,16),I(h,20),I(h,0),40,size))return "GRP/CHERRY3";
        if(h[3]==0xa5 && h[7]==0x35 && I(h,8) is 8 or 24 &&
            ValidCherrySize(I(h,0)^unchecked((int)0xa53cc35a),I(h,4)^0x35421005,I(h,12),24,size))return "GRP/ENC";
        if(I(h,8) is 8 or 24 && ValidCherrySize(I(h,0),I(h,4),I(h,12),24,size) && I(h,16)>0)
            return "GRP/CHERRY";
        return null;
    }

    private static bool ValidCherrySize(int w,int h,int packed,int header,long size)=>
        w>0 && h>0 && w<=0x7fff && h<=0x7fff && (long)w*h<=MaxPixels && packed>=0 && packed<=size-header;

    private static (byte[] Body,string Ext) RestoreCherryBitmap(byte[] input,string tag,CancellationToken token)
    {
        bool third=tag=="GRP/CHERRY3",encrypted=tag=="GRP/ENC";
        if(encrypted)LegacyArchives.CherryHeader(input);
        int w=I(input,third?16:0),h=I(input,third?20:4),depth=I(input,third?24:8)/8;
        int packed=I(input,third?0:12),expanded=I(input,third?4:16),offset=third?0xffff:I(input,20);
        int header=third?40:24,paletteSize=depth==1?1024:0,bytes=checked(PixelCount(w,h)*depth);
        Need(depth is 1 or 3 or 4 && bytes>0 && expanded>0 && packed>=0);
        bool explicitPalette=(depth==1 && offset==1048) || (depth==3 && offset==24);
        bool v2=offset==0x0f0f0f0f && (long)header+(packed==0?expanded:packed)==input.Length;
        bool flip=offset!=0xffff;
        ReadOnlySpan<byte> palette=[];
        byte[] pixels;
        if(explicitPalette)
        {
            Need(packed>0 && header+paletteSize+(long)packed<=input.Length && expanded>=bytes);
            if(paletteSize>0)palette=input.AsSpan(header,paletteSize);
            var data=input.AsSpan(header+paletteSize,packed);
            for(int i=0;i<data.Length;i++)
            {
                if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                data[i]^=(byte)i;
            }
            pixels=LegacyCompression.Lzss(data,token,bytes,budget:MaxBytes);
        }
        else
        {
            int length=checked(bytes+paletteSize);
            var stored=input.AsSpan(header);
            if(encrypted && !v2)LegacyArchives.CherryPayload(stored,token);
            byte[] raw=v2 && packed==0?stored.ToArray():LegacyCompression.Lzss(stored,token,length,budget:MaxBytes);
            Need(raw.Length==length);
            if(paletteSize>0)palette=raw.AsSpan(0,paletteSize);
            pixels=raw[paletteSize..];
        }
        return depth==1?FromPalette(w,h,pixels,palette,w,token,flip):
            Raster(w,h,pixels,depth,flip,third && depth==4 && I(input,36)!=0,token);
    }
}

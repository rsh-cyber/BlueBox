namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? IndexedStillCandidate(ReadOnlySpan<byte> b,string ext,long length)
    {
        if(b.Length<20)return null;
        if(b.StartsWith("IES2"u8) && length>0x420 && I(b,16) is 8 or 24)return "IES";
        if(b.StartsWith("METAL"u8) && b.Length>=44 && I(b,16)==40 && b[21]!=0)return "MTL";
        if(b.StartsWith("GR"u8) && b[2] is >=(byte)'1' and <=(byte)'3' && U(b,3) is 8 or 16 or 24 or 32 &&
            I(b,5)>0 && I(b,9)>0 && I(b,5)*1L*I(b,9)<=MaxPixels)return "GR3";
        if(I(b,0)==unchecked((int)0x9a925a98) && b[4..].StartsWith("8_00"u8) && length>788)return "RC8";
        if(b.StartsWith("BCF\0"u8) && length>32)return "BCF";
        if(b.StartsWith("CMP1"u8) && I(b,4) is >=54 and <=MaxBytes && I(b,8)>0 && I(b,8)<=length-12)return "GCP";
        if(ext==".grb" && I(b,0) is 1 or 8 && U(b,4)*1L*U(b,6) is >0 and <=MaxPixels && I(b,8)>=24 &&
            I(b,8)<length && I(b,16)>=24 && I(b,16)<length)return "GRB";
        if(ext==".tgf" && I(b,0) is >=54 and <=0xffffff && I(b,4)>0 && I(b,4)<=I(b,0))return "TGF";
        if(ext==".pmg" && I(b,0) is >0 and <=0x800 && I(b,4)>0 && I(b,4)*4L*I(b,0)<=MaxPixels &&
            I(b,8)>0 && I(b,12)>I(b,8) && I(b,16)>0 && 24L+I(b,12)+I(b,16)<=length)return "PMG";
        return null;
    }

    private static (byte[] Body,string Ext) ReadIndexedStill(byte[] data,string tag,CancellationToken token) => tag switch
    {
        "IES"=>ReadIes(data,token),
        "GRB"=>ReadCrossNetGrb(data,token),
        "MTL"=>ReadZyxMtl(data,token),
        "GR3"=>ReadNexasGrp(data,token),
        "TGF"=>(ReadTacticsTgf(data,token),".bmp"),
        "RC8"=>ReadMajiroRc8(data,token),
        "PMG"=>ReadAcmePmg(data,token),
        "BCF"=>ReadBasilBcf(data,token),
        "GCP"=>ReadRiddleGcp(data,token),
        _=>throw new InvalidDataException("图像布局未实现")
    };

    private static (byte[] Body,string Ext) ReadIes(byte[] b,CancellationToken token)
    {
        int w=I(b,8),h=I(b,12),bits=I(b,16),count=PixelCount(w,h);
        const int start=0x420;
        Need(bits is 8 or 24 && b.Length>=start+(long)count*(bits==8?1:4));
        if(bits==8)
            return IndexedColors(w,h,b.AsSpan(start,count),ReadStillPalette(b.AsSpan(32,1024),256,4,rgb:true),token);
        return JoinAlpha(w,h,b.AsSpan(start,3*count),b.AsSpan(start+3*count,count),w*3,false,token);
    }

    private static (byte[] Body,string Ext) ReadCrossNetGrb(byte[] b,CancellationToken token)
    {
        int depth=I(b,0),w=U(b,4),h=U(b,6),count=PixelCount(w,h);
        Need(depth is 1 or 8);
        int stride=depth==1?((w+31)/32)*4:(w+3)&~3,colors=1<<depth;
        int rows=24+4*colors,controls=I(b,8),literal=I(b,16),numberOfControls=stride/4*h;
        Need(rows+h<=b.Length && controls>=rows+h && controls<=b.Length-numberOfControls && literal>=rows+h && literal<b.Length &&
            (literal>=controls+numberOfControls || literal<controls));
        int literalEnd=literal<controls?controls:b.Length;
        byte[] decoded=new byte[stride*h];
        ReadOnlySpan<int> offsets=[
            0,-1,-stride,-stride-1,
            0,-1,-2,-3,
            0,-stride,-2*stride,-3*stride,
            0,-stride-1,-stride,-stride+1
        ];
        int dst=0;
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            int mode=b[rows+y];
            Need(mode<4);
            for(int x=0;x<stride/4;x++)
            {
                int flags=b[controls++];
                for(int shift=6;shift>=0;shift-=2)
                {
                    int op=(flags>>shift)&3;
                    if(op==0)
                    {
                        Need(literal<literalEnd);
                        decoded[dst++]=b[literal++];
                        continue;
                    }
                    int at=dst+offsets[mode*4+op];
                    Need(at>=0 && at<dst);
                    decoded[dst++]=decoded[at];
                }
            }
        }
        var indices=new byte[count];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            var line=decoded.AsSpan((h-y-1)*stride,stride);
            if(depth==8)line[..w].CopyTo(indices.AsSpan(y*w));
            else for(int x=0;x<w;x++)indices[y*w+x]=(byte)((line[x/8]>>(7-(x&7)))&1);
        }
        return IndexedColors(w,h,indices,ReadStillPalette(b.AsSpan(24,4*colors),colors,4),token);
    }

    private static (byte[] Body,string Ext) ReadZyxMtl(byte[] b,CancellationToken token)
    {
        int w=I(b,32),h=I(b,36),count=PixelCount(w,h),nameLength=I(b,40);
        Need(nameLength>0 && nameLength<=b.Length-52);
        int table=44+nameLength;
        Need(I(b,table)==12);
        int frames=I(b,table+4);
        Need(frames>0 && frames<=(b.Length-table-8)/24);
        int read=table+8+24*frames,pixel=0;
        var output=new byte[count*4];
        ReadOnlySpan<int> near=[1,w,w+1,w-1];
        while(pixel<count)
        {
            token.ThrowIfCancellationRequested();
            Need(read<b.Length);
            int op=b[read++],run,distance;
            if(op<128)
            {
                run=op+1;
                Need(run<=count-pixel && 3*run<=b.Length-read);
                for(int j=0;j<run;j++,read+=3)b.AsSpan(read,3).CopyTo(output.AsSpan(4*(pixel+j),3));
                pixel+=run;
                continue;
            }
            if(op<192)
            {
                run=(op&63)+1;
                Need(run<=count-pixel);
                pixel+=run;
                continue;
            }
            if(op<224)
            {
                run=(op&31)+2;
                Need(run<=count-pixel && read<=b.Length-3);
                b.AsSpan(read,3).CopyTo(output.AsSpan(4*pixel++,3));
                read+=3;
                distance=1;
                run--;
            }
            else if(op<240)
            {
                run=1;
                distance=near[op&3];
            }
            else
            {
                int distanceWidth=1+(op&1),countWidth=1+((op>>1)&1);
                Need(read<=b.Length-distanceWidth);
                distance=1+(distanceWidth==1?b[read]:U(b,read));
                read+=distanceWidth;
                run=1;
                if((op&8)!=0)
                {
                    Need(read<=b.Length-countWidth);
                    run+=countWidth==1?b[read]:U(b,read);
                    read+=countWidth;
                }
            }
            Need(distance>0 && distance<=pixel && run<=count-pixel);
            for(int i=0;i<run;i++,pixel++)output.AsSpan(4*(pixel-distance),4).CopyTo(output.AsSpan(4*pixel));
        }
        return Raster(w,h,output,4,false,false,token);
    }

    private static (byte[] Body,string Ext) ReadNexasGrp(byte[] b,CancellationToken token)
    {
        int version=b[2]-'0',bits=U(b,3),w=I(b,5),h=I(b,9),count=PixelCount(w,h);
        int size=count*(bits/8)+(bits==8?768:0);
        byte[] output;
        if(version==1)
        {
            Need(size<=b.Length-13);
            output=b.AsSpan(13,size).ToArray();
        }
        else
        {
            Need(b.Length>=25 && I(b,13)==size);
            int flags=I(b,17);
            Need(flags>0);
            long bytes=(flags+7L)/8;
            Need(bytes<=b.Length-25);
            output=ReadSplitRaster(b.AsSpan(21,(int)bytes),b.AsSpan(25+(int)bytes),size,version==3?3:5,1,token);
        }
        return bits switch
        {
            8=>IndexedColors(w,h,output.AsSpan(0,count),ReadStillPalette(output.AsSpan(count),256,3,rgb:true),token),
            16=>Rgb16(w,h,output,false,token),
            24 or 32=>Raster(w,h,output,bits/8,false,false,token),
            _=>throw new InvalidDataException("GRP 色深无效")
        };
    }

    private static byte[] ReadTacticsTgf(byte[] b,CancellationToken token)
    {
        int size=I(b,0),chunk=I(b,4),read=8,dst=0;
        Need(size is >=54 and <=0xffffff && chunk>0 && chunk<=size);
        var bitmap=new byte[size];
        while(dst<size)
        {
            token.ThrowIfCancellationRequested();
            Need(read<b.Length);
            int opcode=b[read++],copy,n;
            if(opcode<2)
            {
                Need(read<b.Length);
                long amount=b[read++]*1L*(opcode==0?1:chunk);
                n=copy=(int)Math.Min(amount,size-dst);
            }
            else
            {
                copy=chunk;
                n=(int)Math.Min((long)opcode*chunk,size-dst);
                if(n<copy)break;
                n-=n%chunk;
            }
            Need(copy<=b.Length-read);
            b.AsSpan(read,copy).CopyTo(bitmap.AsSpan(dst));
            read+=copy;
            for(int i=copy;i<n;i++)bitmap[dst+i]=bitmap[dst+i-copy];
            dst+=n;
        }
        return bitmap;
    }

    private static (byte[] Body,string Ext) ReadMajiroRc8(byte[] b,CancellationToken token)
    {
        Need(b.Length>788);
        int w=I(b,8),h=I(b,12),count=PixelCount(w,h),read=788,dst=0,literal=1;
        byte[] plane=new byte[count];
        ReadOnlySpan<sbyte> direction=[-16,-32,-48,-64,49,33,17,1,-15,-31,-47,34,18,2,-14,-30];
        while(dst<count)
        {
            token.ThrowIfCancellationRequested();
            Need(literal<=count-dst && literal<=b.Length-read);
            b.AsSpan(read,literal).CopyTo(plane.AsSpan(dst));
            dst+=literal;read+=literal;
            while(dst<count)
            {
                Need(read<b.Length);
                int code=b[read++];
                if(code<128)
                {
                    literal=code+1;
                    if(code==127){Need(read<=b.Length-2);literal+=U(b,read);read+=2;}
                    break;
                }
                int run=code&7;
                if(run==7){Need(read<=b.Length-2);run+=U(b,read);read+=2;}
                run+=3;
                int hint=direction[(code>>3)&15],back=(hint&15)*w-(hint>>4);
                Need(back>0 && back<=dst && run<=count-dst);
                for(int i=0;i<run;i++)plane[dst+i]=plane[dst+i-back];
                dst+=run;
            }
        }
        return IndexedColors(w,h,plane,ReadStillPalette(b.AsSpan(20,768),256,3,rgb:true),token);
    }

    private static (byte[] Body,string Ext) ReadBasilBcf(byte[] b,CancellationToken token)
    {
        Need(b.Length>=32);
        int w=U(b,4),h=U(b,6),stride=I(b,8),count=PixelCount(w,h);
        Need(stride>=3*w && stride*1L*h<=MaxBytes && b[12]<=4);
        int data=I(b,16),flags=I(b,20),alpha=I(b,24),alphaFlags=I(b,28);
        int end=alpha==0?b.Length:alpha;
        Need(data>=32 && flags>data && end>flags && end<=b.Length);
        var pixels=ReadSplitRaster(b.AsSpan(flags,end-flags),b.AsSpan(data,flags-data),stride*h,b[12]+3,3,token);
        if(alpha==0)return Raster(w,h,pixels,3,true,false,token,stride);
        Need(alphaFlags>alpha && alphaFlags<b.Length && b[13]<=4);
        var transparency=ReadSplitRaster(b.AsSpan(alphaFlags),b.AsSpan(alpha,alphaFlags-alpha),count,b[13]+3,3,token);
        return JoinAlpha(w,h,pixels,transparency,stride,true,token);
    }

    private static byte[] ReadSplitRaster(ReadOnlySpan<byte> bits,ReadOnlySpan<byte> data,int size,int lengthBits,int minimum,CancellationToken token)
    {
        byte[] pixels=new byte[size];
        int read=0,dst=0;
        var control=new ArchiveLittleBits(bits);
        while(dst<size)
        {
            if((dst&0x3fff)==0)token.ThrowIfCancellationRequested();
            Need(read<data.Length);
            if(control.Take(1)==0){pixels[dst++]=data[read++];continue;}
            Need(read<=data.Length-2);
            int word=U(data,read),n=minimum+(word&((1<<lengthBits)-1)),distance=1+(word>>lengthBits);
            read+=2;
            Need(distance<=dst && n<=size-dst);
            for(int i=0;i<n;i++)pixels[dst+i]=pixels[dst-distance+i];
            dst+=n;
        }
        return pixels;
    }

    private static (byte[] Body,string Ext) JoinAlpha(int w,int h,ReadOnlySpan<byte> pixels,ReadOnlySpan<byte> alpha,
        int stride,bool flip,CancellationToken token)
    {
        var result=new byte[4*w*h];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            int from=flip?h-y-1:y;
            for(int x=0;x<w;x++)
            {
                int dst=4*(y*w+x);
                pixels.Slice(from*stride+3*x,3).CopyTo(result.AsSpan(dst,3));
                result[dst+3]=alpha[from*w+x];
            }
        }
        return Encode(w,h,result,token);
    }
}

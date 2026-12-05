using System.Security.Cryptography;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? StudioPaletteCandidate(ReadOnlySpan<byte> data,string ext,long size)
    {
        if(data.Length>=24 && data.StartsWith("GRD "u8) && data[4] is 8 or 24)return "GRD/SJ";
        if(ext==".grc" && data.Length>=32 && I(data,0) is 8 or 0x8008 &&
            U(data,4)>0 && U(data,6)>0 && I(data,8)>=1056+U(data,6) && I(data,16)>I(data,8))
            return "GRC";
        if(data.Length>=38 && (ext==".dat" || I(data,0) is 0x010003 or 0x010007 or 0x01000b or 0x010046) &&
            data[1]==0 && data[2]==1 && I(data,4)==0 && U(data,22) is >0 and <=8192 &&
            U(data,24) is >0 and <=8192 && U(data,30)<=256 && I(data,34)>=0 &&
            38+4L*U(data,30)+I(data,34)<=size)
            return "DAT/SPEED";
        if(ext==".bpc" && data.Length>=40 && I(data,0)==40 && I(data,4)>0 && I(data,8)>0 &&
            U(data,14) is 1 or 8 or 24)
            return "BPC";
        return null;
    }

    private static (byte[] Body,string Ext) ReadSjGrc(byte[] input,CancellationToken token)
    {
        const int colorsAt=32,rowsAt=colorsAt+1024;
        int w=U(input,4),h=U(input,6),count=PixelCount(w,h),bitsAt=I(input,8),bitsLength=I(input,12),
            dataAt=I(input,16),dataLength=I(input,20),alphaAt=I(input,24);
        Need(w%4==0 && bitsAt>=rowsAt+h && bitsLength>=count/4 && bitsAt<=input.Length-bitsLength &&
            dataAt>=bitsAt+bitsLength && dataAt<=input.Length && dataLength>=0 && dataLength<=input.Length-dataAt);
        int end=dataLength>0?dataAt+dataLength:alphaAt>dataAt && alphaAt<=input.Length?alphaAt:input.Length;
        bool encrypted=(input[1]&128)!=0;
        var (indexes,source)=encrypted?UniqueSjProfile(input,colorsAt,Decode,token):(Decode(input),input);
        return FromPalette(w,h,indexes,source.AsSpan(colorsAt,1024),w,token);

        byte[] Decode(byte[] material)
        {
            int pos=dataAt,bits=bitsAt,outAt=0;
            byte[] result=new byte[count];
            ReadOnlySpan<int> offsets=[0,-1,-w,-w-1, 0,-1,-2,-3, 0,-w,-2*w,-3*w, 0,-w-1,-w,-w+1];
            for(int row=0;row<h;row++)
            {
                token.ThrowIfCancellationRequested();
                int mode=material[rowsAt+row];
                Need(mode<4);
                for(int group=0;group<w/4;group++)
                {
                    int packed=material[bits++];
                    for(int shift=6;shift>=0;shift-=2)
                    {
                        int c=(packed>>shift)&3;
                        if(c==0)
                        {
                            Need(pos<end);
                            result[outAt++]=material[pos++];
                        }
                        else
                        {
                            int at=outAt+offsets[4*mode+c];
                            Need(at>=0 && at<outAt);
                            result[outAt++]=result[at];
                        }
                    }
                }
            }
            if(encrypted && dataLength!=0)Need(pos==end);
            return result;
        }
    }

    private static (byte[] Body,string Ext) ReadSjGrd(byte[] input,CancellationToken token)
    {
        int w=U(input,6),h=U(input,8),count=PixelCount(w,h),depth=input[4],packed=I(input,12),alphaLen=I(input,20);
        Need(depth is 8 or 24 && packed>0 && packed<=input.Length-24 && alphaLen is >=0 and <=MaxBytes);
        int pitch=depth==8?(w+3)&~3:3*w,table=depth==8?1024:0,rasterAt=40+table;
        var body=input.AsSpan(24,packed).ToArray();
        if((input[5]&128)!=0)body=SjBlockTransform(body,0,0xf0,token);
        var raw=LegacyCompression.Lzss(body,token,checked(rasterAt+pitch*h));
        var indices=raw.AsSpan(rasterAt);
        if(depth==24)return Raster(w,h,indices,3,true,false,token);
        var pal=raw.AsSpan(40,table);
        if(alphaLen==0)return FromPalette(w,h,indices,pal,pitch,token);

        var opacity=LegacyCompression.Lzss(input.AsSpan(24+packed),token,alphaLen);
        int entriesAt=checked(6*h);
        Need(entriesAt<=opacity.Length);
        byte[] result=new byte[count*4];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            int dest=y*w*4,start=(h-1-y)*pitch;
            for(int x=0;x<w;x++)
            {
                byte code=indices[start+x];
                pal.Slice(4*code,3).CopyTo(result.AsSpan(dest+4*x));
                result[dest+4*x+3]=code==0?(byte)0:(byte)255;
            }
            int entries=U(opacity,2*y),index=I(opacity,2*h+4*y);
            Need(index>=0 && index<=(opacity.Length-entriesAt)/4-entries);
            int p=entriesAt+4*index;
            for(int i=0;i<entries;i++,p+=4)
            {
                int x=U(opacity,p),a=Math.Min(15,(int)opacity[p+3]);
                Need(x<w);
                int px=dest+4*x;
                if(a!=0)pal.Slice(4*opacity[p+2],3).CopyTo(result.AsSpan(px));
                result[px+3]=(byte)(a*17);
            }
        }
        return Encode(w,h,result,token);
    }

    private static (byte[] Body,string Ext) ReadSjDat(byte[] input,CancellationToken token)
    {
        int w=U(input,22),h=U(input,24),count=PixelCount(w,h),colors=U(input,30),packed=I(input,34);
        int dataAt=38+4*colors;
        bool encrypted=(input[0]&8)!=0;
        var palette=input.AsSpan(38,4*colors);
        int storedLength=packed==0?count:packed;
        int rest=checked(dataAt+storedLength);
        Need(rest<=input.Length);
        int alphaPacked=0;
        if((input[0]&0xf4)==4)
        {
            Need(rest<=input.Length-4);
            alphaPacked=I(input,rest);
            rest+=4;
            Need(alphaPacked>=0 && alphaPacked<=input.Length-rest);
            if(alphaPacked!=0)Need(colors>0 && w%2==0);
        }
        byte[] indexes;
        byte[]? opacity=null;
        if(!encrypted || packed==0 && alphaPacked==0)
        {
            indexes=ReadSjRle(input.AsSpan(dataAt,storedLength),packed,count,token);
            if(alphaPacked!=0)opacity=ReadSjRle(input.AsSpan(rest,alphaPacked),alphaPacked,count/2,token);
        }
        else
        {
            byte[]? found=null,foundAlpha=null;
            foreach(byte key in SjKeys)
            {
                byte[] candidate;
                byte[]? candidateAlpha;
                try
                {
                    var field=input.AsSpan(dataAt,packed==0?count:packed);
                    candidate=ReadSjRle(packed==0?field.ToArray():SjBlockTransform(field.ToArray(),0,key,token),packed,count,token);
                    if(colors is >0 and <256)Need(candidate.AsSpan().IndexOfAnyInRange((byte)colors,byte.MaxValue)<0);
                    candidateAlpha=alphaPacked==0?null:ReadSjRle(SjBlockTransform(input.AsSpan(rest,alphaPacked).ToArray(),0,key,token),alphaPacked,count/2,token);
                }
                catch(InvalidDataException){continue;}
                if(found!=null && (!candidate.AsSpan().SequenceEqual(found) || !candidateAlpha.AsSpan().SequenceEqual(foundAlpha)))
                    throw new InvalidDataException("DAT/SPEED 存在多种可用参数，像素待核。");
                found=candidate;
                foundAlpha=candidateAlpha;
            }
            indexes=found??throw new InvalidDataException("DAT/SPEED 没有通过像素指令校验的参数。");
            opacity=foundAlpha;
        }
        if(colors>0 && opacity==null)return FromPalette(w,h,indexes,palette,w,token);
        byte[] output=new byte[count*4];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            int src=(h-1-y)*w,dst=y*w*4;
            for(int x=0;x<w;x++,dst+=4)
            {
                if(opacity==null)
                {
                    byte value=(byte)(17*((indexes[src+x/2]>>(4*(1-x%2)))&15));
                    output[dst]=output[dst+1]=output[dst+2]=value;
                    output[dst+3]=255;
                }
                else
                {
                    int value=4*indexes[src+x];
                    Need(value<=palette.Length-4);
                    palette.Slice(value,3).CopyTo(output.AsSpan(dst));
                    output[dst+3]=(byte)(17*((opacity[(src+x)/2]>>(4*(1-x%2)))&15));
                }
            }
        }
        return Encode(w,h,output,token);
    }

    private static byte[] ReadSjRle(ReadOnlySpan<byte> body,int packed,int length,CancellationToken token)
    {
        if(packed==0)
        {
            Need(body.Length==length);
            return body.ToArray();
        }
        Need(body.Length==packed);
        byte[] result=new byte[length];
        int i=0,o=0;
        while(i<body.Length && o<length)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            byte current=body[i++];
            result[o++]=current;
            if(i>=body.Length || o==length || body[i]!=current)continue;
            i++;
            result[o++]=current;
            if(o==length && i==body.Length)break;
            Need(i<body.Length);
            int repeat=body[i++]-2;
            Need(repeat>=0 && repeat<=length-o);
            result.AsSpan(o,repeat).Fill(current);
            o+=repeat;
        }
        Need(i==body.Length && o==length);
        return result;
    }

    // The known profiles reduce to three effective eight-byte DES keys at the first zero nibble.
    private static readonly byte[] SjKeys=[0xc5,0xa0,0xf0];

    private static (byte[] Pixels,byte[] Material) UniqueSjProfile(byte[] input,int offset,Func<byte[],byte[]> decode,CancellationToken token)
    {
        byte[]? found=null,material=null;
        foreach(byte key in SjKeys)
        {
            byte[] bytes=SjBlockTransform(input,offset,key,token);
            byte[] pixels;
            try{pixels=decode(bytes);}
            catch(InvalidDataException){continue;}
            if(found!=null && (!pixels.AsSpan().SequenceEqual(found) ||
                !bytes.AsSpan(offset,1024).SequenceEqual(material.AsSpan(offset,1024))))
                throw new InvalidDataException("GRC 存在多种可用参数，像素待核。");
            found=pixels;
            material=bytes;
        }
        return found==null?throw new InvalidDataException("GRC 没有通过行与像素指令校验的参数。"):(found,material!);
    }

    private static byte[] SjBlockTransform(byte[] source,int offset,byte firstKeyByte,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var dest=source.ToArray();
        int blocks=(source.Length-offset)&~7;
        if(blocks==0)return dest;
        using var decoder=DES.Create();
        decoder.Key=[firstKeyByte,0,0,0,0,0,0,0];
        decoder.DecryptEcb(source.AsSpan(offset,blocks),dest.AsSpan(offset,blocks),PaddingMode.None);
        return dest;
    }

    private static (byte[] Body,string Ext) ReadCsBpc(byte[] data,CancellationToken token)
    {
        int w=I(data,4),h=I(data,8),depth=U(data,14),count=PixelCount(w,h),at=40;
        if(depth==1)
        {
            Need(w%8==0 && data.Length>=48+count/8);
            byte[] indexes=new byte[count];
            for(int i=0;i<count;i++)indexes[i]=(byte)((data[48+i/8]>>(7-i%8))&1);
            return FromPalette(w,h,indexes,data.AsSpan(40,8),w,token);
        }
        if(depth==8)
        {
            at+=1024;
            Need(at<=data.Length-5);
            int size=I(data,at);at+=4;
            byte marker=data[at++],markerIndex=0;
            if(marker==245){Need(at<data.Length);markerIndex=data[at++];}
            Need(size>0 && size<=data.Length-at);
            byte[] result=new byte[count];
            ExpandBpcPlane(data.AsSpan(at,size),result,0,1,marker,markerIndex,token);
            return FromPalette(w,h,result,data.AsSpan(40,1024),w,token);
        }
        Need(depth==24 && data.Length>=58);
        byte[] pixels=new byte[3*count];
        for(int c=0,pos=58;c<3;c++)
        {
            int size=I(data,40+4*c);
            Need(size>0 && size<=data.Length-pos);
            ExpandBpcPlane(data.AsSpan(pos,size),pixels,c,3,data[52+c],data[55+c],token);
            pos+=size;
        }
        return Raster(w,h,pixels,3,true,false,token);
    }

    private static void ExpandBpcPlane(ReadOnlySpan<byte> body,byte[] dest,int at,int step,byte marker,byte extended,CancellationToken token)
    {
        for(int i=0;i<body.Length;)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            int pos=i;
            byte value=body[i++];
            int copies=1;
            if(value==marker)
            {
                Need(i<body.Length);
                if(marker!=245 || body[i]==extended)
                {
                    if(marker==245)i++;
                    Need(pos>0 && i<body.Length);
                    value=body[pos-1];
                    copies=body[i++];
                }
            }
            Need(copies<=(dest.Length-at+step-1)/step);
            for(int j=0;j<copies;j++,at+=step)dest[at]=value;
        }
        Need(at>=dest.Length);
    }
}

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static readonly byte[] SiglusJpegMask=Convert.FromHexString("450C85C07514E55D8B55ECC05B8BC38B81FF0000040085FF6A0076B043007649008B7DE88B75A1E00C85C0C0757830440085FF7637811DD0FF000075448BB04345F88D55FC52007668000004006A438BB143006A05FF50FFD3A1E0040056152C440085C07409C3A15F5E338BE55DE030040081C6000081EF04008530440000005DC38B55F88D5E5B4DFC51C4045F8BE54300EBD88B45FF15E883C05756522CB101008B7DE88900E845F48B20506A4728005053FF1534E46AB143000C8B45006A8B4DEC89088A85C045F0848B45107405F528010083C4526A08894583C22000E8E8F4FBFFFF8B8B5D450C83C074C5F853C40885C0755630448B1DD0F0A1E00083");
    private static readonly byte[] PngImageHeader=[137,80,78,71,13,10,26,10,0,0,0,13,73,72,68,82];

    private static string? EmbeddedCandidate(ReadOnlySpan<byte> h,string ext,long size)
    {
        if(h.StartsWith("MICO"u8) && h[4..].StartsWith("CG01"u8))return "MG2";
        if(h.StartsWith("RPGMV"u8) && ext is ".rpgmvp" or ".png_")return "RPGMVP";
        if(h[0]==3 && h[5]==(255^SiglusJpegMask[0]) && h[6]==(216^SiglusJpegMask[1]) &&
            h[7]==(255^SiglusJpegMask[2]) && U(h,1)>0 && U(h,3)>0)return "G00/JPEG";
        if(h.StartsWith("WG"u8) && (h[2]&15)==1 && h[4]==32 && h[5]==0)return "WCG";
        if(h.Length<16 || h[0]!='C' || U(h,8)==0 || U(h,10)==0 || I(h,12)<=0)return null;
        if(h[1]=='B' && U(h,2) is >0 and <=256 && size>16L+3L*U(h,2))return "CB";
        if(h[3]!=0)return null;
        if(h[1]=='T')return "CT";
        if(h[1]=='X')return "CX";
        if(h[1]=='F')return "CF";
        return null;
    }

    private static (byte[] Body,string Ext) EmbeddedPicture(byte[] data,string tag,CancellationToken token)
    {
        switch(tag)
        {
            case "RPGMVP":
                Need(data.Length>=49);
                var png=data[16..];
                PngImageHeader.CopyTo(png,0);
                return (png,".png");
            case "G00/JPEG":
                Xor(data.AsSpan(5),SiglusJpegMask,token);
                var jpeg=data[5..];
                var dimensions=HgJpeg.Dimensions(jpeg);
                Need(dimensions==(U(data,1),U(data,3)));
                return (jpeg,".jpg");
            case "MG2": return Mg2(data,token);
            case "WCG": return Wcg(data,token);
            case "CB": case "CF": case "CT": case "CX": return Seraph(data,tag,token);
            default: return PlanarPicture(data,tag,token);
        }
    }

    private static (byte[] Body,string Ext) Mg2(byte[] input,CancellationToken token)
    {
        Need(input.Length>=16);
        int length=I(input,8),maskLength=I(input,12);
        Need(length>0 && maskLength>=0 && 16L+length+maskLength==input.Length);
        foreach(bool vertical in new[]{false,true})
        {
            token.ThrowIfCancellationRequested();
            var body=input.AsSpan(16,length).ToArray();
            ChangePrefix(body,vertical);
            string? ext=Format(body);
            if(ext==null)continue;
            if(!vertical && maskLength==0)return (body,ext);

            var (w,h)=Dimensions(body,ext);
            int count=PixelCount(w,h);
            byte[] raw=HgJpeg.Decode(body,w,h);
            if(maskLength>0)
            {
                var mask=input.AsSpan(16+length,maskLength).ToArray();
                ChangePrefix(mask,vertical);
                string? maskFormat=Format(mask);
                Need(maskFormat!=null && Dimensions(mask,maskFormat)==(w,h));
                byte[] alpha=HgJpeg.Decode(mask,w,h);
                for(int i=0;i<count;i++)
                {
                    int j=4*i;
                    Need(alpha[j]==alpha[j+1] && alpha[j]==alpha[j+2]);
                    raw[j+3]=alpha[j];
                }
            }
            return Raster(w,h,raw,4,vertical,true,token);
        }
        throw new InvalidDataException("MG2 图像及蒙版未形成有效的标准图像");

        static void ChangePrefix(Span<byte> bytes,bool version2)
        {
            int limit=version2?Math.Min(bytes.Length,25):bytes.Length/5;
            int mask=version2?bytes.Length:0;
            for(int i=0;i<limit;i++)bytes[i]^=unchecked((byte)(mask+i));
        }
        static string? Format(byte[] body)
        {
            if(body.AsSpan().StartsWith(PngImageHeader) && TrialExtractor.WholeMedia(body)==".png")return ".png";
            if(body.Length<4 || body[0]!=255 || body[1]!=216 || body[2]!=255 || body[3]!=224)return null;
            try{HgJpeg.Dimensions(body);return ".jpg";}catch(InvalidDataException){return null;}
        }
        static (int Width,int Height) Dimensions(byte[] bytes,string ext) =>
            ext==".jpg"?HgJpeg.Dimensions(bytes):
            (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16)),
             System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20)));
    }

    private static (byte[] Body,string Ext) Wcg(byte[] input,CancellationToken token)
    {
        Need(input.Length>=16);
        int w=I(input,8),h=I(input,12),count=PixelCount(w,h),next=16;
        byte[] output=new byte[count*4];
        for(int plane=2;plane>=0;plane-=2)
        {
            Need(next<=input.Length-12 && I(input,next)==count*2);
            int packed=I(input,next+4),colors=U(input,next+8),start=next+12+2*colors;
            Need(colors>0 && packed>0 && start<=input.Length-packed);
            var palette=input.AsSpan(next+12,2*colors);
            var bits=new BurikoBits(input.AsSpan(start,packed));
            int prefix=colors<4098?3:4;
            for(int written=0;written<count;)
            {
                if((written&0xffff)==0)token.ThrowIfCancellationRequested();
                int run=1,n=bits.Take(prefix);
                if(n==0){run=2+bits.Take(4);n=bits.Take(prefix);}
                Need(n>0 && run<=count-written);
                int width=n-1;
                if(width>=(prefix==3?6:14))
                    while(bits.Take(1)!=0){width++;Need(width<=16);}
                int index=width==0?bits.Take(1):(1<<width)|bits.Take(width);
                Need(index<colors);
                var word=palette.Slice(2*index,2);
                for(int j=0;j<run;j++,written++)
                {
                    output[4*written+plane]=word[0];
                    output[4*written+plane+1]=plane==2?(byte)~word[1]:word[1];
                }
            }
            next=start+packed;
        }
        return Encode(w,h,output,token);
    }

    private static (byte[] Body,string Ext) Seraph(byte[] b,string tag,CancellationToken token)
    {
        int w=U(b,8),h=U(b,10),count=PixelCount(w,h);
        int declared=I(b,12);
        if(tag=="CB")
        {
            int colors=U(b,2);
            int start=16+colors*3;
            Need(colors is >0 and <=256 && start<b.Length && declared<=b.Length-16);
            var palette=new byte[colors*4];
            for(int i=0;i<colors;i++)
            {
                palette[i*4]=b[16+3*i+2];palette[i*4+1]=b[16+3*i+1];palette[i*4+2]=b[16+3*i];
            }
            byte[] index=SeraphPlane(b,start,b.Length,w,count,1,token);
            return FromPalette(w,h,index,palette,w,token);
        }
        int channels=tag=="CX"?4:3;
        Need(declared>0 && declared<=b.Length-16);
        int bound=16+declared;
        byte[] main=SeraphPlane(b,16,bound,w,count,channels,token);
        if(tag!="CT")return Raster(w,h,main,channels,true,channels==4,token);
        Need(bound<=b.Length-5);
        byte[] alpha=SeraphPlane(b,bound+4,b.Length,w,count,1,token);
        var rgba=new byte[count*4];
        for(int i=0;i<count;i++)
        {
            main.AsSpan(3*i,3).CopyTo(rgba.AsSpan(4*i));
            rgba[4*i+3]=(byte)(255-Math.Min(alpha[i]*255/100,255));
        }
        return Raster(w,h,rgba,4,true,true,token);
    }

    private static byte[] SeraphPlane(byte[] source,int pos,int end,int width,int count,int channels,CancellationToken token)
    {
        int stride=width*channels;
        var dst=new byte[count*channels];
        for(int done=0;done<dst.Length;)
        {
            if((done&0xffff)==0)token.ThrowIfCancellationRequested();
            int flag=Get(),length;
            Need(flag<240);
            if(flag<64)
            {
                length=flag+1;
                Literal(done,length);
            }
            else if(flag<128)
            {
                length=(flag&63)+2;
                Fill(done,length,(byte)Get());
            }
            else if(flag<192)
            {
                int n=Get()+((flag&15)<<8);
                int rows=(flag>>4)&3;
                length=n+(rows==0?2:1);
                if(rows==0)Fill(done,length,(byte)Get());
                else Copy(done-(1<<(rows-1))*stride,done,length);
            }
            else if(channels>1 && flag<208 || channels==1 && flag<224)
            {
                int times=Get()+((flag&7)<<8)+2;
                int unit=channels==1?2<<((flag>>3)&3):channels*((flag&8)!=0?2:1);
                Literal(done,unit);
                length=times*unit;
                Copy(done,done+unit,length-unit);
            }
            else
            {
                int delta=Get()+((flag&15)<<8)+1;
                length=Get()+1;
                if(channels>1 && flag<224){delta*=channels;length=Math.Min(length*channels,dst.Length-done);}
                Copy(done-delta,done,length);
            }
            done+=length;
        }
        return dst;
        int Get(){Need(pos<end);return source[pos++];}
        void Literal(int at,int length)
        {
            Need(length<=dst.Length-at && length<=end-pos);
            source.AsSpan(pos,length).CopyTo(dst.AsSpan(at));pos+=length;
        }
        void Fill(int at,int length,byte value)
        {
            Need(length<=dst.Length-at);
            dst.AsSpan(at,length).Fill(value);
        }
        void Copy(int from,int at,int length)
        {
            Need(from>=0 && from<at && length>0 && length<=dst.Length-at);
            for(int k=0;k<length;k++)dst[at+k]=dst[from+k];
        }
    }
}

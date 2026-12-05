using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace BlueBox.Core;

internal sealed class Hg3Image
{
    internal sealed record Frame(int Id, int Width, int Height, int Bits, int X, int Y, int CanvasWidth,
        int CanvasHeight, (int At,int Size) Image, (int At,int Size) Alpha, bool Jpeg, bool SwapRgb, string Error="");
    private readonly byte[] file;
    internal List<Frame> Frames { get; } = [];
    private static int Word(ReadOnlySpan<byte> data,int at) => BinaryPrimitives.ReadInt32LittleEndian(data.Slice(at,4));
    private static InvalidDataException Bad(string reason) => new("HG-3：" + reason);

    internal Hg3Image(byte[] data)
    {
        file=data;
        if (data.Length<20 || !data.AsSpan(0,4).SequenceEqual("HG-3"u8) || Word(data,8)!=0x300)
            throw Bad("文件头或版本不受支持。");
        int start=Word(data,4);
        if(start<12 || start>data.Length-8)throw Bad("首帧位置无效。");
        long totalPixels=0;
        while(true){
            int next=Word(data,start), id=Word(data,start+4);
            if(next!=0 && (next<24 || next>data.Length-start-8))throw Bad("帧范围无效。");
            if(id<0 || Frames.Count>=8192)throw Bad("帧编号或数量超出范围。");
            int end=next==0?data.Length:start+next;
            Frame frame;
            try{frame=ReadFrame(start+8,end,id);}
            catch(InvalidDataException ex){frame=new(id,0,0,0,0,0,0,0,default,default,false,false,ex.Message);}
            totalPixels+=(long)frame.Width*frame.Height;
            if(totalPixels>512_000_000)throw Bad("文件展开像素总数超过上限。");
            Frames.Add(frame);
            if(next==0)break;
            start=end;
        }
    }

    private Frame ReadFrame(int pos,int end,int id)
    {
        (int At,int Size) image=default,alpha=default;
        int w=0,h=0,bits=0,x=0,y=0,cw=0,ch=0;
        bool jpeg=false,swap=false;
        while(true){
            if(end-pos<16)throw Bad("标签头截断。");
            var name=file.AsSpan(pos,8);
            int nul=name.IndexOf((byte)0);
            string tag=Encoding.ASCII.GetString(nul<0?name:name[..nul]);
            int next=Word(file,pos+8), size=Word(file,pos+12), at=pos+16;
            if(size<0 || size>end-at || (next!=0 && (next<16L+size || next>end-pos-16)))
                throw Bad("标签范围无效。");
            if(tag=="stdinfo"){
                if(size<40 || w!=0)throw Bad("帧信息无效。");
                w=Word(file,at); h=Word(file,at+4); bits=Word(file,at+8);
                x=Word(file,at+12); y=Word(file,at+16); cw=Word(file,at+20); ch=Word(file,at+24);
                if(w<=0 || h<=0 || (long)w*h>PgdDecoder.MaxPixels || bits is not (24 or 32) || cw<=0 || ch<=0)
                    throw Bad("像素尺寸或色深不受支持。");
            }else if(tag=="imgmode")swap=true;
            else if(tag=="img_al"){
                if(alpha.At!=0)throw Bad("透明层重复。");
                alpha=(at,size);
            }else if(tag.StartsWith("img",StringComparison.Ordinal)){
                if(tag is not ("img0000" or "img_jpg") || image.At!=0)throw Bad("尚不支持的图像段 "+tag+"。");
                image=(at,size); jpeg=tag=="img_jpg";
            }
            if(next==0)break;
            pos+=next;
        }
        if(w==0 || image.At==0 || (!jpeg && alpha.At!=0))throw Bad("图像数据不完整。");
        return new(id,w,h,bits,x,y,cw,ch,image,alpha,jpeg,swap);
    }

    internal PgdRaster Decode(Frame frame,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var data=file.AsSpan(frame.Image.At,frame.Image.Size);
        byte[] pixels;
        if(frame.Jpeg){
            pixels=HgJpeg.Read(data,frame.Width,frame.Height);
            byte[]? alpha=null;
            if(frame.Alpha.At!=0){
                var mask=file.AsSpan(frame.Alpha.At,frame.Alpha.Size);
                if(mask.Length<8 || Word(mask,0)!=mask.Length-8 || Word(mask,4)!=pixels.Length/4)
                    throw Bad("JPEG 透明层尺寸不符。");
                try{alpha=Inflate(frame.Alpha.At+8,mask.Length-8,pixels.Length/4);}
                catch(Exception ex) when(ex is InvalidDataException or EndOfStreamException){
                    throw new InvalidDataException("HG-3 JPEG 透明层的 zlib 压缩数据损坏。",ex);
                }
            }
            for(int i=0;i<pixels.Length;i+=4){
                if(frame.SwapRgb)(pixels[i],pixels[i+2])=(pixels[i+2],pixels[i]);
                pixels[i+3]=alpha==null?(byte)255:alpha[i/4];
            }
        }else pixels=Lossless(frame,data,token);
        return new(){Width=frame.Width,Height=frame.Height,OffsetX=frame.X,OffsetY=frame.Y,
            Variant=frame.Jpeg?"HG-3 JPEG":"HG-3 无损",Bgra=pixels};
    }

    private byte[] Inflate(int at,int size,int expected)=>InflateExact(file,at,size,expected);

    internal static byte[] InflateExact(byte[] source,int at,int size,int expected)
    {
        if(size<6 || at<0 || size>source.Length-at || expected<0)throw Bad("zlib 数据截断。");
        using var stream=new MemoryStream(source,at,size,false);
        using var zip=new ZLibStream(stream,CompressionMode.Decompress);
        byte[] bytes=new byte[expected];
        zip.ReadExactly(bytes);
        if(zip.ReadByte()!=-1)throw Bad("zlib 展开长度不符。");
        // The stream API may accept a truncated checksum when all pixels were produced.
        uint a=1,b=0;
        for(int i=0;i<bytes.Length;){
            int limit=i+Math.Min(5552,bytes.Length-i);
            for(;i<limit;i++){a+=bytes[i];b+=a;}
            a%=65521;b%=65521;
        }
        if(BinaryPrimitives.ReadUInt32BigEndian(source.AsSpan(at+size-4,4))!=((b<<16)|a))throw Bad("zlib 校验失败。");
        return bytes;
    }

    private byte[] Lossless(Frame f,ReadOnlySpan<byte> tag,CancellationToken token)
    {
        if(tag.Length<24 || Word(tag,0)!=0 || Word(tag,4)!=f.Height)throw Bad("暂不支持该分片布局。");
        int channels=f.Bits/8, stride=(f.Width*channels+3)&~3;
        int rawSize=checked(stride*f.Height), limit=Math.Max(1024,rawSize);
        int dataLen=Word(tag,8), literalsLen=Word(tag,12), cmdLen=Word(tag,16), bitsLen=Word(tag,20);
        if(dataLen<0 || cmdLen<0 || 24L+dataLen+cmdLen!=tag.Length || literalsLen<0 || literalsLen>limit ||
            bitsLen<1 || bitsLen>limit+32)throw Bad("压缩段长度无效。");
        byte[] literals=Inflate(f.Image.At+24,dataLen,literalsLen);
        byte[] commands=Inflate(f.Image.At+24+dataLen,cmdLen,bitsLen);
        return DecodePlanes(literals,commands,f.Width,f.Height,channels,stride,true,token);
    }

    internal static byte[] DecodePlanes(byte[] literals,byte[] commands,int width,int height,int channels,
        int stride,bool bottomUp,CancellationToken token)
    {
        int rawSize=checked(stride*height),aligned=checked(rawSize+3)&~3;
        int limit=Math.Max(1024,aligned);
        var bits=new Commands(commands);
        bool copy=bits.Bit()!=0;
        int count=bits.Gamma();
        if(count!=aligned && count!=limit)throw Bad("平面尺寸不符。");
        byte[] planes=new byte[count];
        int pos=0,src=0;
        while(pos<count){
            if((pos&0xffff)==0)token.ThrowIfCancellationRequested();
            int run=bits.Gamma();
            if(run>count-pos || (copy && run>literals.Length-src))throw Bad("游程越界。");
            if(copy){literals.AsSpan(src,run).CopyTo(planes.AsSpan(pos));src+=run;}
            pos+=run;copy=!copy;
        }
        if(src!=literals.Length)throw Bad("游程与像素数据长度不符。");
        // Each plane contributes two bits to each of four successive channel bytes.
        int quarter=count/4;
        var delta=new byte[aligned];
        for(int i=0;i<aligned/4;i++){
            uint packed=(Spread[planes[i]]<<6) | (Spread[planes[quarter+i]]<<4) |
                        (Spread[planes[2*quarter+i]]<<2) | Spread[planes[3*quarter+i]];
            uint values=((packed>>1)&0x7f7f7f7fu) ^ ((packed&0x01010101u)*255u);
            BinaryPrimitives.WriteUInt32LittleEndian(delta.AsSpan(i*4),values);
        }
        var bgra=new byte[width*height*4];
        for(int row=0;row<height;row++){
            token.ThrowIfCancellationRequested();
            int at=row*stride,back=row==0?channels:stride;
            for(int j=row==0?channels:0;j<stride;j++)delta[at+j]=unchecked((byte)(delta[at+j]+delta[at+j-back]));
            int dest=(bottomUp?height-row-1:row)*width*4;
            if(channels==4)delta.AsSpan(at,width*4).CopyTo(bgra.AsSpan(dest));
            else for(int j=0;j<width;j++,at+=3,dest+=4){
                bgra[dest]=delta[at]; bgra[dest+1]=delta[at+1]; bgra[dest+2]=delta[at+2]; bgra[dest+3]=255;
            }
        }
        return bgra;
    }

    private static readonly uint[] Spread=Enumerable.Range(0,256).Select(n=>
        (uint)((n&3)|((n&12)<<6)|((n&48)<<12)|((n&192)<<18))).ToArray();

    private sealed class Commands(byte[] bytes)
    {
        private int pos;
        internal int Bit(){
            if((pos>>3)>=bytes.Length)throw Bad("游程指令截断。");
            int bit=(bytes[pos>>3]>>(pos&7))&1;pos++;return bit;
        }
        internal int Gamma(){
            int zeros=0;
            while(Bit()==0)if(++zeros>29)throw Bad("游程长度过大。");
            int n=1;
            for(int i=0;i<zeros;i++)n=(n<<1)|Bit();
            return n;
        }
    }
}

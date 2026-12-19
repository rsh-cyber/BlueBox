using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static (byte[] Body,string Ext) ReadWillPicture(byte[] data,CancellationToken token)
    {
        Need(data.Length>=32 && data.AsSpan().StartsWith("WIPF"u8));
        int frames=U(data,4),depth=U(data,6),w=I(data,8),h=I(data,12);
        int pixels=PixelCount(w,h),packed=I(data,28);
        int paletteBytes=depth==8?1024:0;
        long start=8+24L*frames;
        Need(frames>0 && depth is 8 or 24 && packed>0 && start+paletteBytes+packed<=data.Length);

        var palette=data.AsSpan((int)start,paletteBytes);
        ReadOnlySpan<byte> wire=data.AsSpan((int)start+paletteBytes,packed);
        byte[] raw=new byte[pixels*(depth==8?1:3)];
        byte[] history=new byte[4096];
        int write=0,ring=1,from=0;
        while(from<wire.Length)
        {
            token.ThrowIfCancellationRequested();
            int control=wire[from++];
            Need(from<wire.Length);
            for(int flag=1;flag<=128 && from<wire.Length;flag<<=1)
            {
                if((control&flag)!=0)Emit(wire[from++]);
                else
                {
                    Need(from<=wire.Length-2);
                    int link=(wire[from]<<8)|wire[from+1];
                    from+=2;
                    int copy=link>>4,count=2+(link&15);
                    for(int n=0;n<count;n++)Emit(history[copy++&4095]);
                }
            }
        }
        Need(write==raw.Length);
        byte[] rgba=new byte[pixels*4];
        for(int p=0;p<pixels;p++)
        {
            if((p&0xffff)==0)token.ThrowIfCancellationRequested();
            int index=p*4;
            if(depth==8)
            {
                var color=palette.Slice(raw[p]*4,3);
                rgba[index]=color[2];rgba[index+1]=color[1];rgba[index+2]=color[0];
            }
            else
            {
                rgba[index]=raw[p];rgba[index+1]=raw[p+pixels];rgba[index+2]=raw[p+2*pixels];
            }
            rgba[index+3]=255;
        }
        return Encode(w,h,rgba,token);

        void Emit(byte value)
        {
            Need(write<raw.Length);
            raw[write++]=value;
            history[ring++&4095]=value;
        }
    }

    internal sealed record GameSystemImage(int RgbEnd,int X,int Y,int Width,int Height);
    internal sealed record GameSystemLayer(int X,int Y,int Width,int Rows,int Frames)
    {
        internal int Height=>checked(Rows*Frames);
    }

    internal static GameSystemImage GameSystemImageHeader(ReadOnlySpan<byte> head,long length)
    {
        Need(head.Length>=32 && I(head,0)==length);
        int end=I(head,4),w=I(head,8),h=I(head,12),x=I(head,16),y=I(head,20);
        PixelCount(w,h);
        Need(end>32 && end<=length && x>=0 && y>=0 && x+(long)w<=32768 && y+(long)h<=32768);
        return new(end,x,y,w,h);
    }

    internal static GameSystemLayer GameSystemLayerHeader(ReadOnlySpan<byte> head,long length)
    {
        Need(head.Length>=16);
        int count=I(head,4),x=(short)U(head,8),y=(short)U(head,10),w=(short)U(head,12),h=(short)U(head,14);
        Need(count is >0 and <=200000 && h>0 && w>0);
        int height=checked(h*count),pixels=PixelCount(w,height);
        Need(16+4L*pixels<=length);
        return new(x,y,w,h,count);
    }

    private static (byte[] Body,string Ext) ReadGameSystemPicture(byte[] data,CancellationToken token,bool singleRaster=false)
    {
        var info=GameSystemImageHeader(data,data.Length);
        byte[] pixels=GameSystemBaseline(data.AsSpan(32,info.RgbEnd-32),info.Width,info.Height,token);
        if(info.RgbEnd<data.Length)
        {
            var extension=data.AsSpan(info.RgbEnd);
            Need(extension.Length>=4);
            int size=I(extension,0);
            if(singleRaster && size!=extension.Length-4)throw MultipleRasters();
            if(size>0)
            {
                Need(size<=extension.Length-4);
                ReadOnlySpan<byte> first=extension.Slice(4,size);
                var layer=GameSystemLayerHeader(first,size);
                int x=layer.X-info.X,y=info.Height+info.Y-(layer.Y-info.Y)-layer.Rows;
                if(singleRaster && layer.Frames!=1)throw MultipleRasters();
                if(singleRaster && (x<0 || y<0))throw new InvalidDataException("CHR 扩展图层超出画布。");
                if(x>=0 && y>=0)
                {
                    Need((long)x+layer.Width<=info.Width && (long)y+layer.Rows<=info.Height);
                    for(int row=0;row<layer.Rows;row++)
                    {
                        token.ThrowIfCancellationRequested();
                        var dst=pixels.AsSpan(4*((y+row)*info.Width+x),layer.Width*4);
                        first.Slice(16+4*row*layer.Width,dst.Length).CopyTo(dst);
                        NormalizeGameSystemAlpha(dst);
                    }
                }
            }
        }
        return Raster(info.Width,info.Height,pixels,4,true,true,token);
    }

    internal static byte[] GameSystemBasePng(byte[] body,int width,int height,CancellationToken token)
    {
        Need(body.Length>32);
        return Raster(width,height,GameSystemBaseline(body.AsSpan(32),width,height,token),4,true,true,token).Body;
    }

    internal static byte[] GameSystemLayerPng(byte[] body,int width,int height,CancellationToken token)
    {
        byte[] pixels=body.AsSpan(16,4*PixelCount(width,height)).ToArray();
        NormalizeGameSystemAlpha(pixels);
        return Raster(width,height,pixels,4,true,true,token).Body;
    }

    private static void NormalizeGameSystemAlpha(Span<byte> pixels)
    {
        for(int i=3;i<pixels.Length;i+=4)pixels[i]=unchecked((byte)(pixels[i]*255/128));
    }

    private static byte[] GameSystemBaseline(ReadOnlySpan<byte> body,int width,int height,CancellationToken token)
    {
        byte[] pixels=new byte[PixelCount(width,height)*4];
        int read=0;
        for(int row=0;row<height;row++)
        {
            token.ThrowIfCancellationRequested();
            int x=0;
            while(true)
            {
                Need(read<body.Length);
                int control=body[read++];
                if(control==255)break;
                int count=control<127?1:control<159?control-126:control-158;
                Need(count<=width-x);
                if(control<159)
                {
                    Need(read<=body.Length-3);
                    byte alpha=control<127?(byte)(1+2*control):(byte)255;
                    int to=4*(row*width+x);
                    for(int i=0;i<count;i++,to+=4)
                    {
                        body.Slice(read,3).CopyTo(pixels.AsSpan(to));
                        pixels[to+3]=alpha;
                    }
                    read+=3;
                }
                x+=count;
            }
        }
        return pixels;
    }

    private static (byte[] Body,string Ext) ReadAbmp6(byte[] data)
    {
        Need(data.Length>=20 && data.AsSpan().StartsWith("ABMP6\0"u8));
        int start=checked(16+I(data,12));
        Need(start>=16 && start<=data.Length-8);
        int length=I(data,start);
        ReadOnlySpan<byte> payload=data.AsSpan(start+4);
        string ext;
        if(payload.StartsWith("BM"u8))
        {
            ext=".bmp";
            length=I(payload,2);
        }
        else if(payload.StartsWith<byte>([255,216,255]))ext=".jpg";
        else
        {
            Need(payload.StartsWith<byte>([137,80,78,71,13,10,26,10]));
            ext=".png";
        }
        Need(length>0 && length<=payload.Length);
        return (payload[..length].ToArray(),ext);
    }
}

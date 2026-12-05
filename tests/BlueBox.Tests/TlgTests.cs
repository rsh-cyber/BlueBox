using System.IO;
using System.Text;
using BlueBox.Core;

internal static class TlgTests
{
    private static byte[] Block(params (byte Mode,byte[] Data)[] planes)
    {
        using var buffer=new MemoryStream();using var writer=new BinaryWriter(buffer);
        foreach(var (mode,data) in planes){writer.Write(mode);writer.Write(data.Length);writer.Write(data);}
        return buffer.ToArray();
    }
    private static byte[] Image(int width,int height,int channels,int blockHeight,params byte[][] blocks)
    {
        using var buffer=new MemoryStream();using var writer=new BinaryWriter(buffer);
        writer.Write("TLG5.0\0raw\x1a"u8);writer.Write((byte)channels);
        writer.Write(width);writer.Write(height);writer.Write(blockHeight);
        foreach(var b in blocks)writer.Write(b.Length);
        foreach(var b in blocks)writer.Write(b);
        return buffer.ToArray();
    }
    private static byte[] Wrap(byte[] raw)
    {
        using var buffer=new MemoryStream();using var writer=new BinaryWriter(buffer);
        writer.Write("TLG0.0\0sds\x1a"u8);writer.Write(raw.Length);writer.Write(raw);
        writer.Write("tags"u8);writer.Write(4);writer.Write("meta"u8);return buffer.ToArray();
    }
    internal static void Run(string root,Action<string,Action> test)
    {
        test("TLG5 RGB 和 BGRA 逐像素还原，TLG0 包装保留跨块预测",()=>{
            var upper=Block((1,[246,0]),(1,[20,30]),(1,[10,0]),(1,[40,30]));
            var lower=Block((1,[5,25]),(1,[246,90]),(1,[251,221]),(1,[236,206]));
            byte[] wanted=[10,20,30,40, 40,50,60,70, 5,10,15,20, 150,130,100,0];
            var raw=Image(2,2,4,1,upper,lower);
            foreach(var input in new[]{raw,Wrap(raw)})
            {
                var decoded=TlgImage.Decode(input);
                if(decoded.Width!=2||decoded.Height!=2||!wanted.SequenceEqual(decoded.Bgra))throw new Exception("BGRA 像素不符");
                using var stream=new MemoryStream(PgdPng.Encode(decoded));
                var decoder=new System.Windows.Media.Imaging.PngBitmapDecoder(stream,System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                var bitmap=new System.Windows.Media.Imaging.FormatConvertedBitmap(decoder.Frames[0],System.Windows.Media.PixelFormats.Bgra32,null,0);
                var pixels=new byte[16];bitmap.CopyPixels(pixels,8,0);
                if(!wanted.SequenceEqual(pixels))throw new Exception("导出 PNG 像素不符");
            }
            var rgb=TlgImage.Decode(Image(1,1,3,4,Block((1,[3]),(1,[7]),(1,[12]))));
            if(!rgb.Bgra.SequenceEqual(new byte[]{10,7,19,255}))throw new Exception("RGB 通道不符");
        });
        test("TLG5 图像独立于末尾的文本标签长度偏差",()=>{
            var raw=Image(1,1,3,1,Block((1,[1]),(1,[2]),(1,[3])));
            using var buffer=new MemoryStream();using var writer=new BinaryWriter(buffer);
            writer.Write("TLG0.0\0sds\x1a"u8);writer.Write(raw.Length);writer.Write(raw);
            writer.Write("tags"u8);writer.Write(7);writer.Write("1:x=1:t,,"u8);
            var valid=buffer.ToArray();
            if(!TlgImage.Decode(valid).Bgra.SequenceEqual(TlgImage.Decode(raw).Bgra))throw new Exception("标签残余影响了像素");
            valid[^2]=0;
            try{TlgImage.Decode(valid);throw new Exception("二进制尾部未检出");}catch(InvalidDataException){}
        });
        test("TLG5 压缩平面的长回溯、重叠与共享字典",()=>{
            var block=Block((0,[2,1,0,240,1]),(1,Enumerable.Repeat((byte)2,20).ToArray()),(0,[1,20,240,2]),(0,[1,0,240,2]));
            var image=TlgImage.Decode(Image(20,1,4,1,block));
            for(int i=1;i<=20;i++)
            {
                byte[] wanted=[(byte)(i*3),(byte)(i*2),(byte)(i*2),(byte)i];
                if(!image.Bgra.AsSpan((i-1)*4,4).SequenceEqual(wanted))throw new Exception("历史或扩展长度错误");
            }
        });
        test("TLG6、截断分块、越界回溯和损坏外层分别报告",()=>{
            var good=Image(1,1,3,1,Block((1,[1]),(1,[2]),(1,[3])));
            var corrupt=Image(1,1,3,1,Block((0,[1,0,0]),(1,[2]),(1,[3])));
            foreach(var bytes in new[]{good[..^1],Wrap(good)[..^1],corrupt,"TLG6.0\0raw\x1a"u8.ToArray()})
            {
                try{TlgImage.Decode(bytes);throw new Exception("不安全的输入被接受");}
                catch(InvalidDataException){}
            }
        });
    }
}

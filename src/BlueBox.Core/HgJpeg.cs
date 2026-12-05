using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace BlueBox.Core;

// Use the Windows JPEG codec. HG coordinates and the separate alpha plane stay in Hg3Image.
internal static class HgJpeg
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Startup { public uint Version; public nint Callback; public int NoThread,NoExternal; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int X,Y,Width,Height; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapData { public uint Width,Height; public int Stride,Format; public nint Scan,Reserved; }

    [DllImport("gdiplus",ExactSpelling=true)] private static extern int GdiplusStartup(out nuint token,ref Startup input,nint output);
    [DllImport("gdiplus",ExactSpelling=true)] private static extern void GdiplusShutdown(nuint token);
    [DllImport("shlwapi",ExactSpelling=true)] private static extern nint SHCreateMemStream(byte[] bytes,uint length);
    [DllImport("gdiplus",ExactSpelling=true)] private static extern int GdipCreateBitmapFromStream(nint stream,out nint bitmap);
    [DllImport("gdiplus",ExactSpelling=true)] private static extern int GdipGetImageWidth(nint image,out uint width);
    [DllImport("gdiplus",ExactSpelling=true)] private static extern int GdipGetImageHeight(nint image,out uint height);
    [DllImport("gdiplus",ExactSpelling=true)] private static extern int GdipBitmapLockBits(nint bitmap,ref Rect rect,uint flags,int format,ref BitmapData data);
    [DllImport("gdiplus",ExactSpelling=true)] private static extern int GdipBitmapUnlockBits(nint bitmap,ref BitmapData data);
    [DllImport("gdiplus",ExactSpelling=true)] private static extern int GdipDisposeImage(nint image);

    internal static byte[] Read(ReadOnlySpan<byte> bytes,int width,int height)
    {
        var dimensions=Dimensions(bytes);
        if(dimensions!=(width,height))throw new InvalidDataException("JPEG 帧头或尺寸不符。");
        return Decode(bytes,width,height);
    }

    internal static bool CheckStandalone(byte[] bytes)
    {
        var (width,height)=Dimensions(bytes);
        if(width<=0 || height<=0 || (long)width*height>16*1024*1024)return false;
        return Decode(bytes,width,height).Length==width*height*4;
    }

    internal static (int Width,int Height) Dimensions(ReadOnlySpan<byte> bytes)
    {
        if(!OperatingSystem.IsWindows())throw new NotSupportedException("HG-3 JPEG 需要 Windows 图像编解码器。");
        if(bytes.Length<4 || bytes[0]!=255 || bytes[1]!=216 || bytes[^2]!=255 || bytes[^1]!=217)
            throw new InvalidDataException("HG-3 JPEG 文件头或结尾无效。");
        // Check the encoded size before handing the compressed pixels to the OS.
        int offset=2;
        while(offset<bytes.Length && bytes[offset++]==255){
            while(offset<bytes.Length && bytes[offset]==255)offset++;
            if(offset>=bytes.Length)break;
            byte marker=bytes[offset++];
            if(marker is 0xDA or 0xD9 || offset>bytes.Length-2)break;
            int length=BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset,2));
            if(length<2 || length>bytes.Length-offset)break;
            if(marker is 0xC0 or 0xC1 or 0xC2){
                if(length<8)break;
                return (BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset+5,2)),BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset+3,2)));
            }
            offset+=length;
        }
        throw new InvalidDataException("JPEG 帧头无效。");
    }

    internal static byte[] Decode(ReadOnlySpan<byte> bytes,int width,int height)
    {
        void Check(int status){
            if(status!=0)throw new InvalidDataException("Windows 图像解码失败，状态 "+status+"。");
        }
        var startup=new Startup{Version=1};
        Check(GdiplusStartup(out var library,ref startup,0));
        nint stream=0,bitmap=0;
        try{
            stream=SHCreateMemStream(bytes.ToArray(),(uint)bytes.Length);
            if(stream==0)throw new IOException("无法打开 HG-3 JPEG 内存流。");
            Check(GdipCreateBitmapFromStream(stream,out bitmap));
            Check(GdipGetImageWidth(bitmap,out var w));Check(GdipGetImageHeight(bitmap,out var h));
            if(width!=w || height!=h)throw new InvalidDataException("HG-3 JPEG 与帧尺寸不符。");
            var rect=new Rect{Width=width,Height=height};
            var data=new BitmapData();
            Check(GdipBitmapLockBits(bitmap,ref rect,1,0x26200A,ref data)); // PixelFormat32bppARGB
            try{
                int rowBytes=checked(width*4);
                var result=new byte[checked(rowBytes*height)];
                for(int y=0;y<height;y++)Marshal.Copy(data.Scan+y*data.Stride,result,y*rowBytes,rowBytes);
                return result;
            }finally{GdipBitmapUnlockBits(bitmap,ref data);}
        }finally{
            if(bitmap!=0)GdipDisposeImage(bitmap);
            if(stream!=0)Marshal.Release(stream);
            GdiplusShutdown(library);
        }
    }
}

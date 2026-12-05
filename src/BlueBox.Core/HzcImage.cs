using System.Buffers.Binary;
using System.IO.Compression;

namespace BlueBox.Core;

internal static class HzcImage
{
    internal static string Status(ProjectSession p){
        var images=p.Assets.Where(a=>a.Kind=="image" && a.Name.EndsWith(".hzc",StringComparison.OrdinalIgnoreCase)).ToList();
        var standalone=p.Assets.Where(a=>a.Name.EndsWith(".hzcframe",StringComparison.OrdinalIgnoreCase)).ToList();
        if(standalone.Count>0 && images.Count==0)return $"HZC 帧已转 PNG {standalone.Count(a=>a.CanPreview):N0} / {standalone.Count:N0}";
        return $"HZC 已转 PNG {images.Count(a=>a.HgFrames is {Count:>0}):N0} / {images.Count:N0} 项，共 {images.Sum(a=>a.HgFrames?.Count??0):N0} 帧";
    }
    internal static void Restore(ProjectSession p,OrganizationReport report,CancellationToken token){
        bool changed=false;
        foreach(var asset in p.Assets.Where(a=>a.Kind=="image" && a.Name.EndsWith(".hzc",StringComparison.OrdinalIgnoreCase))){
            token.ThrowIfCancellationRequested();
            try{
                if(asset.HgFrames is {Count:>0} frames && frames.All(f=>File.Exists(SafeFiles.Child(p.Root,f.Path))))continue;
                ProjectOrganizer.CheckPath(p.Root,asset.RawPath);
                if(SafeFiles.HashFile(asset.RawPath)!=asset.Sha256)throw new IOException("HZC 原件哈希已变化");
                Convert(asset,p.Root,token);asset.Error="";changed=true;
            }catch(Exception e) when(e is IOException or InvalidDataException or OverflowException){report.Issues.Add(asset.Name+"："+e.Message);}
        }
        if(changed)ProjectRepository.WriteAssetIndex(p);
        p.Document.ImageConversionStatus=Status(p);
    }
    internal sealed record FrameInfo(int Width,int Height,int Type,int Frames,int FrameBytes,int X,int Y);
    internal static FrameInfo Header(FileStream f)
    {
        byte[] h=new byte[44];f.ReadExactly(h);
        int Int(int i)=>BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(i));
        int Short(int i)=>BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(i));
        int type=Short(18),width=Short(20),height=Short(22),frames=Int(32),header=Int(8);
        if(!h.AsSpan(0,4).SequenceEqual("hzc1"u8) || !h.AsSpan(12,4).SequenceEqual("NVSG"u8) ||
           header<32 || 12L+header>=f.Length || frames is <0 or >4096 || width<1 || height<1 ||
           (long)width*height>PgdDecoder.MaxPixels || type>4)throw new InvalidDataException("HZC 图像头无效");
        frames=Math.Max(1,frames);
        int channels=type==0?3:type<=2?4:1;
        int bytes=checked(width*height*channels);
        if((long)bytes*frames!=Int(4))throw new InvalidDataException("HZC 像素数与各帧长度不符");
        f.Position=12L+header;
        return new(width,height,type,frames,bytes,BinaryPrimitives.ReadInt16LittleEndian(h.AsSpan(24)),BinaryPrimitives.ReadInt16LittleEndian(h.AsSpan(26)));
    }
    internal static byte[] Bgra(byte[] source,int type)
    {
        if(type is 1 or 2)return source;
        int channels=type==0?3:1;
        byte[] pixels=new byte[checked(source.Length/channels*4)];
        for(int i=0,j=0;i<source.Length;i+=channels,j+=4){
            byte v=source[i];
            if(type==4){if(v>1)throw new InvalidDataException("未知 HZC 调色板索引");v=(byte)(255*v);}
            pixels[j]=v;pixels[j+1]=channels==3?source[i+1]:v;
            pixels[j+2]=channels==3?source[i+2]:v;pixels[j+3]=255;
        }
        return pixels;
    }
    internal static IEnumerable<ResourceSlice> ReadFrames(string path,CancellationToken token)
    {
        using var file=File.OpenRead(path);var h=Header(file);
        using var z=new ZLibStream(file,CompressionMode.Decompress);
        for(int i=0;i<h.Frames;i++){
            token.ThrowIfCancellationRequested();
            byte[] frame=new byte[h.FrameBytes];z.ReadExactly(frame);
            if(i==h.Frames-1 && z.ReadByte()!=-1)throw new InvalidDataException("HZC 帧末仍有像素");
            string member=$"{Path.GetFileNameWithoutExtension(path)}#{i:D3}";
            yield return new(path,member+".hzcframe",(long)i*h.FrameBytes,h.FrameBytes,frame,"HZC/MULTI"){
                OriginalName=member,ArchiveIndex=i,W=h.Width,H=h.Height,X=h.X,Y=h.Y,FrameInfo=h.Type.ToString(System.Globalization.CultureInfo.InvariantCulture)};
        }
    }
    internal static void PreviewFrame(ResourceSlice slice,AssetRecord asset,string output,CancellationToken token)
    {
        int type=int.Parse(slice.FrameInfo,System.Globalization.CultureInfo.InvariantCulture);
        byte[] png=PgdPng.Encode(new(){Width=slice.W,Height=slice.H,Bgra=Bgra(slice.Decoded!,type)},token);
        string target=SafeFiles.Child(Path.Combine(output,"PNG"),Path.ChangeExtension(asset.Id,".png"));
        asset.PreviewSha256=SafeFiles.WriteNew(target,png);asset.PreviewPath=target;asset.PreviewByteLength=png.Length;
        asset.Width=slice.W;asset.Height=slice.H;asset.OffsetX=slice.X;asset.OffsetY=slice.Y;asset.State="HZC 帧已转 PNG";
    }
    internal static void Convert(AssetRecord asset,string root,CancellationToken token){
        using var f=File.OpenRead(asset.RawPath);
        var info=Header(f);int w=info.Width,height=info.Height,frames=info.Frames,x=info.X,y=info.Y;
        using var z=new ZLibStream(f,CompressionMode.Decompress);
        var files=new List<HgFrameFile>();byte[] src=new byte[info.FrameBytes];
        for(int i=0;i<frames;i++){
            token.ThrowIfCancellationRequested();z.ReadExactly(src);
            byte[] pixels=Bgra(src,info.Type);
            string stem=Path.GetFileNameWithoutExtension(asset.Name);string relative=Path.Combine("PNG","HZC",asset.Id,frames==1?stem+".png":$"{stem}_{i:D4}.png");
            string target=SafeFiles.Child(root,relative);ProjectOrganizer.CheckPath(root,target);
            var png=PgdPng.Encode(new(){Width=w,Height=height,Bgra=pixels},token);string hash=SafeFiles.WriteNew(target,png);
            files.Add(new(i,relative,hash,png.Length,w,height,x,y,w,height,"HZC",i));
        }
        if(z.ReadByte()!=-1)throw new InvalidDataException("HZC 声明帧之外还有像素");
        var first=files[0];asset.HgFrames=files;asset.PreviewPath=SafeFiles.Child(root,first.Path);asset.PreviewSha256=first.Sha256;
        asset.PreviewByteLength=first.Bytes;asset.Width=w;asset.Height=height;asset.OffsetX=x;asset.OffsetY=y;asset.ImageVariant="HZC";asset.State=$"HZC 已转 PNG，共 {frames} 帧";
    }
}
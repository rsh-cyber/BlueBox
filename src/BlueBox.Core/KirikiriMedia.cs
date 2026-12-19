using System.Buffers.Binary;
using System.Diagnostics;

namespace BlueBox.Core;

public static class KirikiriMedia
{
    internal const long MaxWebpBytes=128L*1024*1024;
    internal const long MaxWebpPixels=33554432;

    public static string Identify(string path)
    {
        using var file = File.OpenRead(path);
        return Identify(file);
    }

    public static string Identify(FileStream file) => Identify(file, requireAudioPayload: false);

    internal static string Identify(FileStream file, bool requireAudioPayload) =>
        Identify(file, file.Name, requireAudioPayload);

    internal static string Identify(Stream file, string name, bool requireAudioPayload)
    {
        long position = file.Position;
        try
        {
            file.Position = 0;
            return IdentifyHeader(file, name, requireAudioPayload);
        }
        finally { file.Position = position; }
    }

    private static string IdentifyHeader(Stream file, string name, bool requireAudioPayload)
    {
        Span<byte> header=stackalloc byte[512];
        var h=header[..file.ReadAtLeast(header,header.Length,false)];
        if(!Path.GetExtension(name).Equals(".png",StringComparison.OrdinalIgnoreCase) && h.Length>=33 &&
            h[..8].SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}) && h[12..16].SequenceEqual("IHDR"u8))return ".png";
        if(h.Length>=20 && h.StartsWith("RIFF"u8) && h[8..].StartsWith("WEBP"u8) &&
            BinaryPrimitives.ReadUInt32LittleEndian(h[4..])+8L==file.Length &&
            (h[12..].StartsWith("VP8 "u8) || h[12..].StartsWith("VP8L"u8) || h[12..].StartsWith("VP8X"u8)))
            return ".webp";
        if(HasOpusHeader(h))return ".opus";
        if(h.Length>=16 && h[4..].StartsWith("ftyp"u8)){
            uint end=BinaryPrimitives.ReadUInt32BigEndian(h);
            if(end>=16 && end<=h.Length && (end%4)==0 && HasAudioTrack(file, requireAudioPayload))return ".m4a";
        }
        return "";
    }

    internal static bool HasOpusHeader(ReadOnlySpan<byte> header)
    {
        if(header.Length<28 || !header.StartsWith("OggS\0"u8) || (header[5]&3)!=2 || header[26]==0)return false;
        int body=27+header[26];
        return body+19<=header.Length && header[27]>=19 && header[body..].StartsWith("OpusHead"u8) &&
            header[body+8] is >=1 and <=15 && header[body+9]>0;
    }

    private static bool HasAudioTrack(Stream file, bool requirePayload)
    {
        bool audio=false,video=false,localMedia=false;
        int budget=8192;
        bool Scan(long start,long end,int depth){
            Span<byte> h=stackalloc byte[16];
            for(long pos=start;pos<end;){
                if(--budget<0 || end-pos<8)return false;
                file.Position=pos;file.ReadExactly(h[..8]);
                long size=BinaryPrimitives.ReadUInt32BigEndian(h);
                int header=8;
                if(size==1){
                    if(end-pos<16)return false;
                    file.ReadExactly(h[8..]);size=BinaryPrimitives.ReadInt64BigEndian(h[8..]);header=16;
                }else if(size==0)size=end-pos;
                if(size<header || size>end-pos)return false;
                var kind=h.Slice(4,4);
                if(depth==0 && kind.SequenceEqual("mdat"u8) && size>header)localMedia=true;
                if((depth==0 && kind.SequenceEqual("moov"u8)) || (depth==1 && kind.SequenceEqual("trak"u8)) ||
                   (depth==2 && kind.SequenceEqual("mdia"u8))){
                    if(!Scan(pos+header,pos+size,depth+1))return false;
                }else if(depth==3 && kind.SequenceEqual("hdlr"u8)){
                    if(size-header<12)return false;
                    file.Position=pos+header+8;file.ReadExactly(h[..4]);
                    audio|=h[..4].SequenceEqual("soun"u8);video|=h[..4].SequenceEqual("vide"u8);
                }
                pos+=size;
            }
            return true;
        }
        return Scan(0,file.Length,0) && audio && !video && (!requirePayload || localMedia);
    }

    private static (int Width,int Height) FrameSize(Stream file){
        if(file.Length>MaxWebpBytes)throw new InvalidDataException("WebP 压缩长度超出预算。");
        Span<byte> header=stackalloc byte[8],payload=stackalloc byte[10];
        (int Width,int Height) frame=default,canvas=default;
        int chunks=0;
        for(long at=12;at<file.Length;){
            if(++chunks>8192 || file.Length-at<8)throw new InvalidDataException("WebP 分块表异常。");
            file.Position=at;file.ReadExactly(header);
            long size=BinaryPrimitives.ReadUInt32LittleEndian(header[4..]),next=at+8+size+(size&1);
            if(next>file.Length)throw new InvalidDataException("WebP 分块越界。");
            file.ReadExactly(payload[..(int)Math.Min(size,payload.Length)]);
            var tag=header[..4];
            int w,h;
            if(tag.SequenceEqual("VP8X"u8) && size==10){
                w=1+payload[4]+(payload[5]<<8)+(payload[6]<<16);h=1+payload[7]+(payload[8]<<8)+(payload[9]<<16);
                canvas=(w,h);
            }else if(TryWebpFrameSize(tag,payload[..(int)Math.Min(size,payload.Length)],out w,out h)){
                if(frame!=default)throw new InvalidDataException("静态 WebP 有多个像素块。");frame=(w,h);
            }else{at=next;continue;}
            CheckWebpDimensions(w,h);
            at=next;
        }
        if(frame==default || (canvas!=default && canvas!=frame))throw new InvalidDataException("WebP 画布与静态帧尺寸不符。");
        return frame;
    }

    internal static bool TryWebpFrameSize(ReadOnlySpan<byte> tag,ReadOnlySpan<byte> payload,out int width,out int height)
    {
        if(tag.SequenceEqual("VP8 "u8) && payload.Length>=10 && payload[3]==0x9d && payload[4]==1 && payload[5]==0x2a)
        {
            width=BinaryPrimitives.ReadUInt16LittleEndian(payload[6..])&16383;
            height=BinaryPrimitives.ReadUInt16LittleEndian(payload[8..])&16383;
            return true;
        }
        if(tag.SequenceEqual("VP8L"u8) && payload.Length>=5 && payload[0]==47)
        {
            uint size=BinaryPrimitives.ReadUInt32LittleEndian(payload[1..]);
            width=1+(int)(size&16383);height=1+(int)((size>>14)&16383);
            return true;
        }
        width=height=0;
        return false;
    }

    internal static void CheckWebpDimensions(int width,int height)
    {
        if(width<=0 || height<=0 || (long)width*height>MaxWebpPixels)
            throw new InvalidDataException("WebP 像素尺寸超出范围。");
    }

    internal static bool Prepare(AssetRecord asset,string root,CancellationToken token)
    {
        if(asset.Kind is not ("audio" or "image"))return false;
        string type=Identify(asset.RawPath);
        asset.MediaExtension=type;
        if(type!=".webp" || asset.Kind!="image"){asset.MediaInspected=true;return false;}
        asset.PreviewPath="";
        (int Width,int Height) expected;
        using(var file=File.OpenRead(asset.RawPath)){
            Span<byte> header=stackalloc byte[21];file.ReadExactly(header);
            if(header[12..].StartsWith("VP8X"u8) && (header[20]&2)!=0){
                asset.State="动态 WebP，保留全部帧";asset.MediaInspected=true;return true;
            }
            expected=FrameSize(file);
        }
        var png=ConvertWebpToPng(asset.RawPath,expected.Width,expected.Height,token);
        string target=SafeFiles.Child(root,Path.Combine("PNG","WebP",asset.Id,Path.ChangeExtension(Path.GetFileName(asset.Name),".png")));
        ProjectOrganizer.CheckPath(root,target);
        asset.PreviewSha256=SafeFiles.WriteNew(target,png);asset.PreviewPath=target;asset.PreviewByteLength=png.Length;
        asset.Width=BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16));asset.Height=BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20));
        asset.ImageVariant="WebP";asset.State="WebP 已转 PNG";asset.MediaInspected=true;return true;
    }

    internal static byte[] ConvertWebpToPng(string path,int width,int height,CancellationToken token)
    {
        var png=ConvertFile(path,"webp",true,token);
        if(png.Length<33 || !png.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}))
            throw new InvalidDataException("WebP 未能生成 PNG。");
        if(BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16))!=width || BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20))!=height)
            throw new InvalidDataException("WebP 输出像素尺寸与原图不符。");
        return png;
    }

    internal static void Upgrade(ProjectSession project,OrganizationReport report,CancellationToken token){
        if(project.Document.Engine!="Kirikiri / XP3")return;
        bool changed=false;
        bool RetryTlg(AssetRecord a)=>project.Document.OrganizerRevision<7 && a.Name.EndsWith(".tlg",StringComparison.OrdinalIgnoreCase) && a.PreviewPath.Length==0;
        foreach(var asset in project.Assets.Where(a=>a.Kind is ("audio" or "image") && (!a.MediaInspected || RetryTlg(a) ||
            project.Document.OrganizerRevision<6 && a.MediaExtension.Length==0 && Path.GetExtension(a.Name).ToLowerInvariant() is (".bmp" or ".ogg" or ".wav")))){
            token.ThrowIfCancellationRequested();
            try{
                ProjectOrganizer.CheckPath(project.Root,asset.RawPath);
                if(SafeFiles.HashFile(asset.RawPath)!=asset.Sha256)throw new IOException("提取原件的哈希已改变。");
                if(RetryTlg(asset))TlgImage.WritePreview(asset,project.Root,asset.Id,token);
                else Prepare(asset,project.Root,token);
                changed=true;
            }catch(Exception ex) when(ex is IOException or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception){
                report.Issues.Add(asset.Name+"："+ex.Message);
            }
        }
        if(!changed)return;
        ProjectRepository.WriteAssetIndex(project);
    }

    public static byte[] DecodeAudio(string path,string type,CancellationToken token)
    {
        string format=type switch {".opus"=>"ogg",".m4a"=>"mov",".mp3"=>"mp3",".wma"=>"asf",_=>throw new NotSupportedException()};
        return DecodePcmWave(path,format,2,48000,false,token);
    }

    internal static byte[] DecodePcmWave(string path,string format,int channels,int rate,bool floatingPoint,CancellationToken token)
    {
        byte[] wave=ConvertFile(path,format,false,token,channels,rate,floatingPoint);
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(4),wave.Length-8);
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(40),wave.Length-44);
        return wave;
    }

    internal static (int Width, int Height) StaticWebpSize(byte[] data)
    {
        if (data.Length < 20 || !data.AsSpan().StartsWith("RIFF"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4)) + 8L != data.Length ||
            !data.AsSpan(8).StartsWith("WEBP"u8))
            throw new InvalidDataException("WebP 片段头部无效。");
        if (data.AsSpan(12).StartsWith("VP8X"u8) && (data.Length < 21 || (data[20] & 2) != 0))
            throw new InvalidDataException("WebP 片段需要静态画面。");
        using var stream = new MemoryStream(data, false);
        return FrameSize(stream);
    }

    internal static PgdRaster DecodeStaticWebp(byte[] data, (int Width, int Height) expected, CancellationToken token)
    {
        byte[] png = ConvertFile("", "webp", true, token, imageInput: data);
        if (png.Length < 33 || BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)) != expected.Width ||
            BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)) != expected.Height)
            throw new InvalidDataException("WebP 片段输出尺寸与纹理头部不符。");
        return WrappedPictures.DecodePngPixels(png, token);
    }

    private static byte[] ConvertFile(string path,string format,bool image,CancellationToken token,int channels=2,int rate=48000,bool floatingPoint=false,
        ReadOnlyMemory<byte> imageInput=default)
    {
        token.ThrowIfCancellationRequested();
        int bytesPerSample=floatingPoint?4:2;
        string tool=image?Path.Combine(AppContext.BaseDirectory,"tools","webp","dwebp.exe"):
            VideoConversionService.Tool("ffmpeg")??throw new IOException("缺少 FFmpeg。");
        bool stdinImage = !imageInput.IsEmpty;
        var info=new ProcessStartInfo(tool){
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,RedirectStandardInput=stdinImage};
        void Args(params string[] args){foreach(var arg in args)info.ArgumentList.Add(arg);}
        if(image)Args("-quiet","-o","-","--",stdinImage ? "-" : Path.GetFullPath(path));
        else{
            Args("-nostdin","-hide_banner","-loglevel","error","-xerror","-protocol_whitelist","file","-threads","1","-f",format);
            if(format=="mov")Args("-enable_drefs","0","-use_absolute_path","0");
            Args("-i",Path.GetFullPath(path),"-map","0:a:0","-ac",channels.ToString(System.Globalization.CultureInfo.InvariantCulture),"-ar",rate.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-c:a",floatingPoint?"pcm_f32le":"pcm_s16le","-f",floatingPoint?"f32le":"s16le","pipe:1");
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            return MediaToolProcess.Run(info, timeout.Token, CaptureAsync);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new IOException("媒体转换超时。", error);
        }

        async Task<byte[]> CaptureAsync(Process process, CancellationToken cancellation)
        {
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, cancellation);
            try
            {
                using var output = new MemoryStream();
                if (!image)
                {
                    using var header = new BinaryWriter(output, System.Text.Encoding.ASCII, leaveOpen: true);
                    header.Write("RIFF"u8);
                    header.Write(0);
                    header.Write("WAVEfmt "u8);
                    header.Write(16);
                    header.Write((short)(floatingPoint ? 3 : 1));
                    header.Write((short)channels);
                    int align = channels * bytesPerSample;
                    header.Write(rate);
                    header.Write(rate * align);
                    header.Write((short)align);
                    header.Write((short)(8 * bytesPerSample));
                    header.Write("data"u8);
                    header.Write(0);
                }
                if (stdinImage)
                {
                    // dwebp reads the complete input stream before emitting any output.
                    using var stdin = process.StandardInput.BaseStream;
                    await stdin.WriteAsync(imageInput, cancellation).ConfigureAwait(false);
                }
                var buffer = new byte[65536];
                int count;
                var stream = process.StandardOutput.BaseStream;
                while ((count = await stream.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false)) > 0)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (output.Length + count > (image ? 128L : 192L) * 1024 * 1024)
                        throw new InvalidDataException("媒体展开超过内存上限。");
                    output.Write(buffer, 0, count);
                }
                await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
                await errors.ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                if (process.ExitCode != 0 || output.Length <= (image ? 0 : 44))
                    throw new InvalidDataException("媒体流未通过解码验证。");
                return output.ToArray();
            }
            finally
            {
                if (!errors.IsCompletedSuccessfully) MediaToolProcess.ObserveFault(errors);
            }
        }
    }
}

using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class VideoTests
{
    internal static string? Tool(string name)
    {
        string bundled=Path.Combine(AppContext.BaseDirectory,"tools","ffmpeg",name+".exe");if(File.Exists(bundled))return bundled;
        return (Environment.GetEnvironmentVariable("PATH")??"").Split(Path.PathSeparator)
            .Select(p=>p.Trim('"',' ')).Where(Path.IsPathFullyQualified).Select(p=>Path.Combine(p,name+".exe")).FirstOrDefault(File.Exists);
    }
    internal static string ProcessOutput(string file,params string[] args)
    {
        var info=new ProcessStartInfo(file){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var arg in args)info.ArgumentList.Add(arg);
        using var p=Process.Start(info)??throw new Exception("未能启动测试媒体工具。");
        var text=p.StandardOutput.ReadToEndAsync();var error=p.StandardError.ReadToEndAsync();
        if(!p.WaitForExit(30000)){p.Kill(true);throw new Exception("测试样本生成或核对超时。");}
        if(p.ExitCode!=0)throw new Exception(error.GetAwaiter().GetResult());
        return text.GetAwaiter().GetResult();
    }
    private static AssetRecord Asset(string path)=>new(){Id="movies/"+Path.GetFileName(path),Name=Path.GetFileName(path),RawPath=path,
        Category="视频",Kind="video",Sha256=SafeFiles.HashFile(path),DecodedSize=new FileInfo(path).Length};
    private static ProjectSession Session(string root)
    {
        Directory.CreateDirectory(root);return new(){Root=root,Document=new(){Engine="测试"}};
    }
    internal static void Run(string root,Action<string,Action> test)
    {
        string? ff=Tool("ffmpeg"),probe=Tool("ffprobe");
        if(ff==null||probe==null){
            test("缺少 FFmpeg 或 ffprobe 的开发环境会记录视频待处理并保留原件",()=>{
                var p=Session(Path.Combine(root,"开发环境缺少工具"));string path=Path.Combine(p.Root,"sample.avi");
                File.WriteAllText(path,"RIFF0000AVI ");p.Assets.Add(Asset(path));var report=VideoConversionService.Run(p);
                if(report.Failed!=1||p.Assets[0].VideoMp4!=""||!File.Exists(path))throw new Exception("缺少工具时误报成功。");
            });
            return;
        }
        test("视频正常入口生成有声/无声 MP4、逐字节复用兼容 MP4 并保护编辑",()=>{
            var p=Session(Path.Combine(root,"视频测试"));
            string mpg=Path.Combine(p.Root,"with sound.mpg"),silent=Path.Combine(p.Root,"silent.avi"),native=Path.Combine(p.Root,"native.mp4");
            const string pattern="testsrc2=size=96x64:rate=25";const string tone="sine=frequency=500:sample_rate=44100";
            ProcessOutput(ff,"-nostdin","-v","error","-y","-f","lavfi","-i",pattern,"-f","lavfi","-i",tone,"-t","0.5","-c:v","mpeg1video","-c:a","mp2",mpg);
            ProcessOutput(ff,"-nostdin","-v","error","-y","-f","lavfi","-i",pattern,"-t","0.5","-an","-c:v","mpeg4",silent);
            ProcessOutput(ff,"-nostdin","-v","error","-y","-f","lavfi","-i",pattern,"-t","0.5","-an","-c:v","libx264","-pix_fmt","yuv420p",native);
            p.Assets.AddRange(new[]{mpg,silent,native}.Select(Asset));
            var report=VideoConversionService.Run(p);
            if(report.Failed!=0 || report.Converted!=3)throw new Exception(string.Join(" / ",report.Issues));
            foreach(var a in p.Assets){
                if(a.VideoMp4.Length==0 || !File.Exists(a.PreviewPath) || a.VideoSha256!=SafeFiles.HashFile(a.PreviewPath) || a.Sha256!=SafeFiles.HashFile(a.RawPath))
                    throw new Exception("视频索引、来源或成品校验失败。");
                using var doc=JsonDocument.Parse(ProcessOutput(probe,"-v","error","-show_entries","stream=codec_name,codec_type","-of","json","-i",a.PreviewPath));
                var codecs=doc.RootElement.GetProperty("streams").EnumerateArray().Select(s=>s.GetProperty("codec_name").GetString()).ToList();
                if(!codecs.Contains("h264")||(a.RawPath==mpg?!codecs.Contains("aac"):codecs.Count!=1))throw new Exception("视频或音轨与预期不同。");
            }
            var copy=p.Assets.Single(a=>a.RawPath==native);
            if(copy.Sha256!=copy.VideoSha256)throw new Exception("兼容 MP4 发生重复压制。");
            if(VideoConversionService.Run(p).Reused!=3)throw new Exception("重复运行未复用。");
            string edited=copy.PreviewPath;File.WriteAllText(edited,"保留编辑",Encoding.UTF8);
            if(VideoConversionService.Run(p).Failed!=1 || File.ReadAllText(edited)!="保留编辑"||copy.VideoIssue.Length==0)throw new Exception("已有编辑被覆盖。");
        });
        test("旧导入目录的 AVI 可单独另存 MP4，输入、旧项目和失败目标均保留", () =>
        {
            string import = Directory.CreateDirectory(Path.Combine(root, "旧视频目录")).FullName;
            string exports = Directory.CreateDirectory(Path.Combine(root, "另存视频")).FullName;
            string original = Path.Combine(import, "片头.avi");
            string target = Path.Combine(exports, "片头.mp4");
            ProcessOutput(ff, "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i",
                "testsrc2=size=96x64:rate=25", "-t", "0.5", "-an", "-c:v", "mpeg4", original);
            string sourceHash = SafeFiles.HashFile(original);
            File.WriteAllText(target, "已确认覆盖的旧目标");
            VideoConversionService.ExportMp4(original, target);
            string savedHash = SafeFiles.HashFile(target);
            string codec = ProcessOutput(probe, "-v", "error", "-select_streams", "v:0", "-show_entries",
                "stream=codec_name", "-of", "default=nw=1:nk=1", target).Trim();
            if (codec != "h264" || Directory.GetFileSystemEntries(import).Length != 1 || SafeFiles.HashFile(original) != sourceHash)
                throw new Exception("单独另存的编码或导入目录内容与预期不符。");

            string damaged = Path.Combine(import, "损坏.avi");
            File.WriteAllText(damaged, "RIFF0000AVI ");
            bool invalid = false;
            try { VideoConversionService.ExportMp4(damaged, target); }
            catch (InvalidDataException) { invalid = true; }
            if (!invalid || SafeFiles.HashFile(target) != savedHash || Directory.GetFiles(exports).Length != 1)
                throw new Exception("损坏输入应保留原有目标并清除临时文件。");

            bool cancelled = false;
            try { VideoConversionService.ExportMp4(original, target, new CancellationToken(true)); }
            catch (OperationCanceledException) { cancelled = true; }
            if (!cancelled || SafeFiles.HashFile(target) != savedHash) throw new Exception("取消另存后目标发生改动。");
        });
        test("伪装为视频的播放列表不产生 MP4，取消不发布半成品",()=>{
            var p=Session(Path.Combine(root,"损坏视频"));string path=Path.Combine(p.Root,"list.mp4");File.WriteAllText(path,"#EXTM3U\nunavailable.ts");
            p.Assets.Add(Asset(path));var report=VideoConversionService.Run(p);
            if(report.Failed!=1||p.Assets[0].VideoMp4.Length>0||report.Issues.Count!=1)throw new Exception("无效视频误报成功。");
            var token=new CancellationToken(true);bool cancelled=false;
            try{VideoConversionService.Run(p,null,token);}catch(OperationCanceledException){cancelled=true;}
            if(!cancelled||Directory.GetFiles(Path.Combine(p.Root,"MP4"),"*.mp4",SearchOption.AllDirectories).Length!=0)throw new Exception("取消后留下 MP4。");
        });
    }
}

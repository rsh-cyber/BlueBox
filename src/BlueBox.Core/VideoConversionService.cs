using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

public sealed class VideoConversionReport
{
    public int Total { get; set; }
    public int Converted { get; set; }
    public int Reused { get; set; }
    public int Preserved { get; set; }
    public int Failed { get; set; }
    public List<string> Issues { get; }=[];
    public List<VideoConversionFailure> Failures { get; } = [];
    public List<Mpeg2RecoveryEvidence> Mpeg2Recoveries { get; } = [];
}

public sealed record VideoConversionFailure(string Asset, string? Original, bool OriginalVerified, string Reason);

public sealed record Mpeg2RecoveryEvidence(string Asset, int BadVideoFrames, int BadAudioFrames, long DecodedVideoFrames,
    long VideoPayloadBytes, long AudioPayloadBytes, double InputSeconds, double Mp4Seconds);

public static class VideoConversionService
{
    private const string PreservedOmvState = "原始 OMV 已保留，颜色与透明度待重建";
    private sealed record Track(int Index, int Id, string Codec, long Packets, double Duration, int SampleRate);
    private sealed record Media(string Container, Track Video, int Width, int Height, string Pixels,
        List<Track> Audio, double Duration, bool Mp4, int VideoCount, int StreamCount);
    private sealed record ToolResult(int ExitCode, string Output, string Log, bool OutputTruncated, bool LogTruncated);
    private sealed record DecodedTrack(long Packets, long Bytes, long Frames, long Errors, long Samples);
    private sealed record Recovery(DecodedTrack Video, List<DecodedTrack> Audio, int BadVideoFrames, int BadAudioFrames);

    private static readonly Regex InputTrackSummary = new(
        @"^\[in#0/mpeg @ [0-9a-fA-F]+\] \[verbose\]\s+Input stream #0:(\d+) \((video|audio)\): (\d+) packets read \((\d+) bytes\); (\d+) frames decoded; (\d+) decode errors(?: \((\d+) samples\))?;\s*$",
        RegexOptions.CultureInvariant);
    private static readonly Regex CorruptFrame = new(
        @"^\[(vist|aist)#0:(\d+)/(mpeg2video|ac3) @ [0-9a-fA-F]+\] \[dec:\3 @ [0-9a-fA-F]+\] \[warning\] corrupt decoded frame$",
        RegexOptions.CultureInvariant);
    private static readonly Regex ConcealedFrame = new(
        @"^\[mpeg2video @ [0-9a-fA-F]+\] \[info\] concealing \d+ DC, \d+ AC, \d+ MV errors in [IPB] frame$",
        RegexOptions.CultureInvariant);
    private static readonly Regex VideoFault = new(
        @"^\[mpeg2video @ [0-9a-fA-F]+\] \[error\] (?:ac-tex damaged at \d+ \d+|Warning MVs not available)$",
        RegexOptions.CultureInvariant);
    private static readonly Regex AudioFault = new(
        @"^\[ac3 @ [0-9a-fA-F]+\] \[error\] incomplete frame$", RegexOptions.CultureInvariant);

    private static bool Compatible(Media m) => m.Mp4 && m.Video.Codec == "h264" &&
        m.Pixels is "yuv420p" or "yuvj420p" && m.Audio.All(track => track.Codec == "aac");

    public static bool IsPreservedOmv(AssetRecord asset) => asset.Kind == "video" && IsOmv(asset.RawPath) &&
        asset.Error.Length == 0 && asset.State == PreservedOmvState && asset.VideoIssue == SiglusOmv.AlphaPreviewIssue;

    public static VideoConversionReport Run(ProjectSession project,IProgress<WorkProgress>? progress=null,CancellationToken token=default)
    {
        if(project.Document.Imported)throw new InvalidOperationException("导入结果为只读。");
        var assets=project.Assets.Where(a=>a.Kind=="video").ToList();
        var report=new VideoConversionReport{Total=assets.Count};
        if(assets.Count==0)return report;
        string? ffprobe=Tool("ffprobe"),ffmpeg=Tool("ffmpeg");
        string folder=SafeFiles.Child(project.Root,"MP4");
        CheckPath(project.Root,folder);Directory.CreateDirectory(folder);
        string diagnostics=SafeFiles.Child(project.Root,"诊断");CheckPath(project.Root,diagnostics);Directory.CreateDirectory(diagnostics);
        using var guard=new FileStream(Path.Combine(folder,".video.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None,1,FileOptions.DeleteOnClose);
        int processed=0;
        try{
            foreach(var a in assets){
                token.ThrowIfCancellationRequested();
                progress?.Report(new(){Stage="视频转 MP4",Message=a.Name,Current=processed,Total=assets.Count});
                string? verifiedPath = null;
                try{
                    if(project.Document.Engine==BurikoArchive.Engine && a.MediaExtension==".bm")
                        throw new InvalidDataException("BF_Movie 动画原件已导出，当前尚无 MP4 转换器。");
                    CheckPath(project.Root,a.RawPath);
                    if(!File.Exists(a.RawPath))throw new FileNotFoundException("视频原文件缺失。");
                    using var sourceGuard = File.Open(a.RawPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    string original=FileHash(a.RawPath,token);
                    if(!string.Equals(original,a.Sha256,StringComparison.OrdinalIgnoreCase))throw new IOException("视频原件与提取记录的 SHA-256 不一致。");
                    verifiedPath = Path.GetRelativePath(project.Root, a.RawPath);
                    if (IsOmv(a.RawPath) && a.Error.Length > 0) throw new InvalidDataException(a.Error);
                    if (IsOmv(a.RawPath) && SiglusOmv.Inspect(a.RawPath).PreviewIssue.Length > 0)
                    {
                        var info = SiglusOmv.Analyze(a.RawPath, token);
                        a.VideoIssue = info.PreviewIssue;
                        a.VideoMp4 = "";
                        a.PreviewPath = "";
                        a.PreviewSha256 = "";
                        a.PreviewByteLength = 0;
                        a.VideoRecovery = null;
                        a.State = PreservedOmvState;
                        report.Preserved++;
                        report.Issues.Add(a.Name + "：" + info.PreviewIssue);
                        processed++;
                        continue;
                    }
                    if(ffprobe==null)throw new FileNotFoundException("未找到本地 ffprobe，无法验证视频编码。");
                    string id=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(a.Id)));
                    string stem=SafeFiles.Slug(Path.GetFileNameWithoutExtension(a.RawPath));
                    string target=SafeFiles.Child(folder,Path.Combine(id,stem+".mp4"));CheckPath(project.Root,target);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    if(File.Exists(target)&&a.VideoSha256.Length>0){
                        string actual=FileHash(target,token);
                        if(!actual.Equals(a.VideoSha256,StringComparison.OrdinalIgnoreCase))throw new IOException("MP4 副本已被修改，保留现有文件。");
                        if(!Compatible(Probe(ffprobe,target,token)))throw new InvalidDataException("已有 MP4 编码验证未通过。");
                        SetResult(project,a,target,actual);report.Reused++;
                    }else{
                        string temp = TemporaryMp4(target);
                        try{
                            var recovery = WriteVerifiedMp4(a.RawPath, temp, ffprobe, ffmpeg, token);
                            string hash=FileHash(temp,token);token.ThrowIfCancellationRequested();
                            if(File.Exists(target)){
                                if(!string.Equals(FileHash(target,token),hash,StringComparison.OrdinalIgnoreCase))
                                    throw new IOException("目标位置已有不同文件，已保留。");
                                report.Reused++;
                            }else{File.Move(temp,target);report.Converted++;}
                            a.VideoRecovery = recovery is null ? null : recovery with { Asset = a.Name };
                            SetResult(project,a,target,hash);
                        }finally{DeleteTemporaryOutput(temp);}
                    }
                    if (a.VideoRecovery is { } evidence) report.Mpeg2Recoveries.Add(evidence);
                }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException or JsonException or System.ComponentModel.Win32Exception){
                    a.VideoIssue=ex.Message;a.VideoMp4="";a.PreviewPath="";a.PreviewSha256="";a.PreviewByteLength=0;a.VideoRecovery=null;
                    a.State = verifiedPath != null ? "原视频已保留，MP4 未完成" : "原件未通过核对，MP4 未完成";
                    report.Failures.Add(new(a.Name, verifiedPath, verifiedPath != null, ex.Message));
                    report.Failed++;
                    report.Issues.Add(a.Name+"："+ex.Message);
                }
                processed++;
            }
        }finally{
            string index=SafeFiles.Child(project.Root,"assets.jsonl");CheckPath(project.Root,index);
            string temp=index+"."+Guid.NewGuid().ToString("N")+".tmp";
            try{File.WriteAllLines(temp,project.Assets.Select(a=>JsonSerializer.Serialize(a,DataJson.LineOptions)),new UTF8Encoding(false));File.Move(temp,index,true);}
            finally{DeleteTemporaryOutput(temp);}
            DataJson.Save(Path.Combine(diagnostics,"视频转换报告.json"),report);
        }
        string preserved = report.Preserved == 0 ? "" : $"，{report.Preserved} 项保留原格式";
        progress?.Report(new(){Stage="视频转 MP4",Message=$"{report.Converted+report.Reused} 个 MP4，{report.Failed} 项待处理" + preserved,Current=processed,Total=assets.Count});
        return report;
    }


    public static void ExportMp4(string source, string destination, CancellationToken token = default) =>
        _ = ExportMp4WithEvidence(source, destination, token);

    internal static Mpeg2RecoveryEvidence? ExportMp4WithEvidence(string source, string destination, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        source = Path.GetFullPath(source);
        destination = Path.GetFullPath(destination);
        if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
            throw new IOException("请选择与视频原件不同的保存位置。");

        using var sourceGuard = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        string temp = TemporaryMp4(destination);
        try
        {
            var recovery = WriteVerifiedMp4(source, temp, Tool("ffprobe"), Tool("ffmpeg"), token);
            token.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: true);
            return recovery;
        }
        finally { DeleteTemporaryOutput(temp); }
    }

    private static string TemporaryMp4(string target) =>
        Path.Combine(Path.GetDirectoryName(target)!, "." + Guid.NewGuid().ToString("N") + ".mp4");

    internal static void DeleteTemporaryOutput(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool IsOmv(string path) => Path.GetExtension(path).Equals(".omv", StringComparison.OrdinalIgnoreCase);

    private static Mpeg2RecoveryEvidence? WriteVerifiedMp4(string sourcePath, string temp, string? ffprobe, string? ffmpeg,
        CancellationToken token)
    {
        if (!IsOmv(sourcePath)) return WriteContainerMp4(sourcePath, temp, RequireProbe(ffprobe), ffmpeg, null, token);

        var omv = SiglusOmv.Inspect(sourcePath);
        if (omv.PreviewIssue.Length > 0) throw new InvalidDataException(SiglusOmv.Analyze(sourcePath, token).PreviewIssue);
        var probe = RequireProbe(ffprobe);
        string ogv = Path.ChangeExtension(temp, ".ogv");
        try
        {
            omv = SiglusOmv.ExportOgg(sourcePath, ogv, token);
            return WriteContainerMp4(ogv, temp, probe, ffmpeg, omv, token);
        }
        finally { DeleteTemporaryOutput(ogv); }
    }

    private static string RequireProbe(string? ffprobe) => ffprobe ??
        throw new FileNotFoundException("未找到本地 ffprobe，无法验证视频编码。");

    private static Mpeg2RecoveryEvidence? WriteContainerMp4(string sourcePath, string temp, string ffprobe, string? ffmpeg,
        SiglusOmvInfo? omv, CancellationToken token)
    {
        Media source = Probe(ffprobe, sourcePath, token);
        if (omv != null && (source.Video.Codec != "theora" || source.VideoCount != 1 ||
            source.Width != omv.Width || source.Height != omv.Height || source.Pixels != omv.PixelFormat))
            throw new InvalidDataException("ffprobe 返回的 Theora 流与已验证的 OMV 布局不符。");

        Recovery? recovery = null;
        if (Compatible(source))
        {
            Copy(sourcePath, temp, token);
        }
        else
        {
            if (ffmpeg == null) throw new FileNotFoundException("未找到本地 ffmpeg，无法转换视频。");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(ConversionTimeout(source.Duration));
            var conversion = timeout.Token;
            try
            {
                var strict = RunTool(ffmpeg, ConversionArguments(sourcePath, source, temp, omv, strict: true), conversion);
                if (strict.ExitCode != 0)
                {
                    if (!CanRetryMpeg2(source, strict)) throw ToolError(ffmpeg, strict);
                    var payloads = Mpeg2ProgramStream.VerifyPayloadLengths(sourcePath, conversion);
                    var tracks = new[] { source.Video }.Concat(source.Audio).ToArray();
                    if (payloads.Count != tracks.Length || tracks.Any(track => !payloads.ContainsKey(track.Id)))
                        throw new InvalidDataException("MPEG-2 PS 载荷与 ffprobe 的音视频流无法逐一对应。");

                    if (File.Exists(temp)) File.Delete(temp);
                    var retry = RunTool(ffmpeg, ConversionArguments(sourcePath, source, temp, null, strict: false), conversion, 64 * 1024);
                    if (retry.ExitCode != 0) throw ToolError(ffmpeg, retry);
                    recovery = VerifyMpeg2Recovery(retry, source, payloads);
                }
            }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                throw new IOException("ffmpeg 视频转换超时。", error);
            }
        }

        var output = Probe(ffprobe, temp, token, countPackets: recovery != null || omv != null);
        static bool Fits(int actual, int original) => actual >= original && actual - original <= 1;
        bool sameSize = Fits(output.Width, source.Width) && Fits(output.Height, source.Height);
        bool rotated = Fits(output.Width, source.Height) && Fits(output.Height, source.Width);
        bool durationMismatch = source.Container == "mov" && source.Duration > 0 && output.Duration > 0 &&
            Math.Abs(source.Duration - output.Duration) > Math.Max(2, source.Duration * 0.03);
        if (!Compatible(output) || output.Audio.Count != source.Audio.Count || !(sameSize || rotated) || durationMismatch)
            throw new InvalidDataException("输出 MP4 的视频、尺寸或音轨未通过复核。");
        if (omv != null && (!sameSize || output.Video.Packets != omv.FrameCount ||
            !SimilarDuration(omv.FrameCount * (double)omv.FrameRateDenominator / omv.FrameRateNumerator, output.Video.Duration)))
            throw new InvalidDataException("输出 MP4 的帧数或时长与已验证的 OMV 时间轴不符。");

        if (recovery == null) return null;
        if (!sameSize || output.VideoCount != 1 || output.StreamCount != source.StreamCount ||
            output.Video.Packets != recovery.Video.Frames || !SimilarDuration(source.Duration, output.Duration) ||
            !SimilarDuration(source.Video.Duration, output.Video.Duration) ||
            output.Audio.Zip(source.Audio).Zip(recovery.Audio).Any(pair => pair.First.First.Packets <= 0 ||
                !SimilarDuration(pair.First.Second.Duration, pair.First.First.Duration) ||
                !SimilarDuration(pair.Second.Samples / (double)pair.First.Second.SampleRate, pair.First.First.Duration)))
            throw new InvalidDataException("MPEG-2 PS 恢复所得 MP4 的帧数、有效音轨或时长未通过复核。");
        return new(Path.GetFileName(sourcePath), recovery.BadVideoFrames, recovery.BadAudioFrames, recovery.Video.Frames,
            recovery.Video.Bytes, recovery.Audio.Sum(track => track.Bytes), source.Duration, output.Duration);
    }

    internal static TimeSpan ConversionTimeout(double durationSeconds) =>
        TimeSpan.FromSeconds(Math.Clamp(ValidDuration(durationSeconds) ? 60 + durationSeconds * 3 : 120, 120, 1800));

    private static List<string> ConversionArguments(string path, Media source, string temp, SiglusOmvInfo? omv, bool strict)
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-n" };
        if (strict) args.AddRange(["-v", "repeat+level+error", "-xerror"]);
        else args.AddRange(["-v", "repeat+level+verbose", "-nostats", "-max_error_rate", "0", "-threads:v", "1",
            "-abort_on", "empty_output_stream"]);
        args.AddRange(Input(source.Container, path));
        args.AddRange(["-map", "0:" + source.Video.Index.ToString(CultureInfo.InvariantCulture), "-map", "0:a?",
            "-map_metadata", "-1", "-map_chapters", "-1", "-sn", "-dn"]);

        const string pad = "pad=ceil(iw/2)*2:ceil(ih/2)*2";
        string filter = omv?.Mode switch
        {
            0 => "mergeplanes=0x010002:gbrp,scale=out_color_matrix=bt709:out_range=tv," + pad,
            2 => "scale=in_range=pc:in_color_matrix=bt601:out_color_matrix=bt601:out_range=tv," + pad,
            _ => pad
        };
        if (!strict || omv != null) args.AddRange(["-fps_mode", "passthrough"]);
        if (omv != null)
        {
            // FFmpeg skips zero-byte Theora repeat packets. Reproduce the indexed presentation interval.
            string rate = FormattableString.Invariant($"{omv.FrameRateNumerator}/{omv.FrameRateDenominator}");
            string frames = omv.FrameCount.ToString(CultureInfo.InvariantCulture);
            filter += $",fps=fps={rate}:start_time=0,tpad=stop={frames}:stop_mode=clone,trim=end_frame={frames}";
            string colorspace = omv.Mode == 0 ? "bt709" : "smpte170m";
            args.AddRange(["-colorspace", colorspace, "-color_primaries", colorspace, "-color_trc", colorspace, "-color_range", "tv"]);
        }
        args.AddRange(["-vf", filter, "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p",
            "-threads:v", "4", "-c:a", "aac", "-b:a", "160k", "-movflags", "+faststart", "-f", "mp4", temp]);
        return args;
    }

    private static bool CanRetryMpeg2(Media source, ToolResult strict) =>
        source.Container == "mpeg" && source.Video.Codec == "mpeg2video" && source.VideoCount == 1 &&
        source.StreamCount == 1 + source.Audio.Count && source.Audio.Count <= 8 && ValidDuration(source.Duration) &&
        ValidDuration(source.Video.Duration) && source.Audio.All(track => track.Codec is "ac3" or "mp1" or "mp2" or "mp3" &&
            track.SampleRate > 0 && ValidDuration(track.Duration)) &&
        strict.Log.Contains("[fatal] corrupt decoded frame", StringComparison.Ordinal) &&
        strict.Log.Split('\n').Any(line => VideoFault.IsMatch(line.TrimEnd()) || AudioFault.IsMatch(line.TrimEnd()));

    private static Recovery VerifyMpeg2Recovery(ToolResult result, Media source, Dictionary<int, long> payloads)
    {
        if (result.LogTruncated) throw RecoveryRejected();
        var decoded = new Dictionary<int, DecodedTrack>();
        int badVideo = 0, badAudio = 0, conceals = 0, videoErrors = 0, audioErrors = 0;
        foreach (string raw in result.Log.Split('\n'))
        {
            string line = raw.TrimEnd();
            var summary = InputTrackSummary.Match(line);
            if (summary.Success)
            {
                long Read(int i) => long.Parse(summary.Groups[i].ValueSpan, CultureInfo.InvariantCulture);
                int index = checked((int)Read(1));
                bool expectedType = index == source.Video.Index ? summary.Groups[2].Value == "video" :
                    summary.Groups[2].Value == "audio" && source.Audio.Any(track => track.Index == index);
                if (!expectedType || !decoded.TryAdd(index,
                    new(Read(3), Read(4), Read(5), Read(6), summary.Groups[7].Success ? Read(7) : 0)))
                    throw RecoveryRejected();
                continue;
            }

            var corrupt = CorruptFrame.Match(line);
            if (corrupt.Success)
            {
                int index = int.Parse(corrupt.Groups[2].ValueSpan, CultureInfo.InvariantCulture);
                if (corrupt.Groups[1].Value == "vist" && corrupt.Groups[3].Value == "mpeg2video" && index == source.Video.Index)
                    badVideo++;
                else if (corrupt.Groups[1].Value == "aist" && corrupt.Groups[3].Value == "ac3" &&
                    source.Audio.Any(track => track.Index == index && track.Codec == "ac3"))
                    badAudio++;
                else throw RecoveryRejected();
            }
            else if (ConcealedFrame.IsMatch(line)) conceals++;
            else if (VideoFault.IsMatch(line)) videoErrors++;
            else if (AudioFault.IsMatch(line)) audioErrors++;
            else if (line.Contains(" [warning] ", StringComparison.Ordinal) || line.Contains("[error] ", StringComparison.Ordinal) ||
                line.Contains("[fatal] ", StringComparison.Ordinal) || line.Contains("[panic] ", StringComparison.Ordinal))
                throw RecoveryRejected();
        }

        const int minimumFrames = 100;
        if (badVideo > 1 || badAudio > 1 || badVideo + badAudio == 0 || conceals != badVideo || audioErrors != badAudio ||
            videoErrors < badVideo || videoErrors > 2 * badVideo)
            throw RecoveryRejected();
        DecodedTrack ReadTrack(Track track)
        {
            if (!decoded.TryGetValue(track.Index, out var proof) || proof.Bytes != payloads[track.Id] ||
                proof.Frames < minimumFrames || proof.Packets != proof.Frames || proof.Errors != 0)
                throw RecoveryRejected();
            return proof;
        }
        var video = ReadTrack(source.Video);
        var audio = source.Audio.Select(ReadTrack).ToList();
        if (audio.Any(track => track.Samples <= 0)) throw RecoveryRejected();
        return new(video, audio, badVideo, badAudio);
    }

    private static InvalidDataException RecoveryRejected() =>
        new("MPEG-2 PS 的坏帧数量、解码日志或有效载荷统计超出恢复范围。");

    private static bool ValidDuration(double value) => double.IsFinite(value) && value > 0;
    private static bool SimilarDuration(double expected, double actual) => ValidDuration(expected) && ValidDuration(actual) &&
        Math.Abs(expected - actual) <= Math.Max(0.5, expected * 0.005);

    private static void SetResult(ProjectSession project,AssetRecord a,string target,string hash)
    {
        a.VideoMp4=Path.GetRelativePath(project.Root,target);a.VideoSha256=hash;a.VideoIssue="";
        a.PreviewPath=target;a.PreviewSha256=hash;a.PreviewByteLength=new FileInfo(target).Length;
        a.State = a.VideoRecovery == null ? "MP4 已验证" : "MP4 已验证（MPEG-2 PS 少量坏帧已恢复）";
    }

    internal static string? Tool(string name)
    {
        string bundled=Path.Combine(AppContext.BaseDirectory,"tools","ffmpeg",name+".exe");
        if(File.Exists(bundled))return bundled;
        foreach(string item in (Environment.GetEnvironmentVariable("PATH")??"").Split(Path.PathSeparator,StringSplitOptions.RemoveEmptyEntries)){
            string directory=item.Trim().Trim('"');
            if(!Path.IsPathFullyQualified(directory))continue;
            string file=Path.Combine(directory,name+".exe");if(File.Exists(file))return file;
        }
        return null;
    }

    internal static bool VerifyScriptSource(string root, AssetRecord asset, CancellationToken token)
    {
        if (asset.Kind != "video" || asset.Error.Length != 0 || asset.Sha256.Length != 64)
            return false;
        try
        {
            CheckPath(root, asset.RawPath);
            using var original = File.Open(asset.RawPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (original.Length != asset.DecodedSize ||
                !string.Equals(FileHash(asset.RawPath, token), asset.Sha256, StringComparison.OrdinalIgnoreCase))
                return false;
            if (IsOmv(asset.RawPath)) _ = SiglusOmv.Analyze(asset.RawPath, token);
            else if (Tool("ffprobe") is { } probe) _ = Probe(probe, asset.RawPath, token);
            else return false;
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or JsonException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static void CheckPath(string root,string path)
    {
        if(!SafeFiles.Within(path,root))throw new InvalidDataException("视频路径超出项目范围。");
        for(string? p=Path.GetFullPath(path);p!=null;p=Path.GetDirectoryName(p)){
            try{if((File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)throw new IOException("跳过指向其他位置的链接："+p);}
            catch(FileNotFoundException){}catch(DirectoryNotFoundException){}
            if(string.Equals(Path.TrimEndingDirectorySeparator(p),Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),StringComparison.OrdinalIgnoreCase))break;
        }
    }
    private static string FileHash(string path,CancellationToken token)
    {
        using var input=File.OpenRead(path);using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer=new byte[128*1024];int n;
        while((n=input.Read(buffer))>0){token.ThrowIfCancellationRequested();hash.AppendData(buffer,0,n);}
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    private static void Copy(string source,string target,CancellationToken token)
    {
        using var input=File.OpenRead(source);using var output=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        byte[] buffer=new byte[128*1024];int n;
        while((n=input.Read(buffer))>0){token.ThrowIfCancellationRequested();output.Write(buffer,0,n);}
    }
    private static string Format(string path,out bool mp4)
    {
        using var file=File.OpenRead(path);Span<byte> buffer=stackalloc byte[512];
        var b=buffer[..file.ReadAtLeast(buffer,buffer.Length,false)];mp4=false;
        if(b.Length>=16 && b.Slice(4,4).SequenceEqual("ftyp"u8)){
            var brand=Encoding.ASCII.GetString(b.Slice(8,4));
            mp4=brand.StartsWith("iso",StringComparison.Ordinal)||brand is "mp41" or "mp42" or "avc1" or "M4V " or "MSNV";
            return "mov";
        }
        if(b.Length>=8 && (b.Slice(4,4).SequenceEqual("moov"u8)||b.Slice(4,4).SequenceEqual("mdat"u8)||b.Slice(4,4).SequenceEqual("wide"u8)))return "mov";
        if(b.Length>=12 && b[..4].SequenceEqual("RIFF"u8) && b.Slice(8,4).SequenceEqual("AVI "u8))return "avi";
        if(b.StartsWith(new byte[]{0x30,0x26,0xb2,0x75,0x8e,0x66,0xcf,0x11}))return "asf";
        if(b.StartsWith(new byte[]{0x1a,0x45,0xdf,0xa3}))return "matroska";
        if(b.StartsWith("OggS"u8))return "ogg";
        if(b.StartsWith("FLV"u8))return "flv";
        if(b.StartsWith(new byte[]{0,0,1,0xba})||b.StartsWith(new byte[]{0,0,1,0xe0}))return "mpeg";
        if(b.StartsWith(new byte[]{0,0,1,0xb3}))return "mpegvideo";
        if((b.Length>=377 && b[0]==0x47 && b[188]==0x47 && b[376]==0x47) || (b.Length>=389 && b[4]==0x47 && b[196]==0x47 && b[388]==0x47))return "mpegts";
        throw new InvalidDataException("未识别为支持的本地视频容器。");
    }
    private static IEnumerable<string> Input(string container,string path)
    {
        yield return "-protocol_whitelist";yield return "file";yield return "-f";yield return container;
        if(container=="mov"){yield return "-enable_drefs";yield return "0";yield return "-use_absolute_path";yield return "0";}
        yield return "-i";yield return path;
    }
    private static Media Probe(string exe, string path, CancellationToken token, bool countPackets = false)
    {
        string container = Format(path, out bool mp4);
        var args = new List<string> { "-v", "error", "-show_entries",
            "stream=index,id,codec_type,codec_name,pix_fmt,width,height,sample_rate,duration,nb_read_packets:stream_disposition=attached_pic:format=duration",
            "-of", "json" };
        if (countPackets) args.Add("-count_packets");
        args.AddRange(Input(container, path));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        ToolResult result;
        try { result = RunTool(exe, args, timeout.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new IOException("ffprobe 探测超时。"); }
        if (result.ExitCode != 0 || (countPackets && !string.IsNullOrWhiteSpace(result.Log))) throw ToolError(exe, result);
        if (result.OutputTruncated) throw new InvalidDataException("ffprobe 媒体流数据超出读取范围。");

        using var json = JsonDocument.Parse(result.Output);
        static string Str(JsonElement e, string k) => e.TryGetProperty(k, out var value) ? value.ToString() : "";
        static int Num(JsonElement e, string k) => int.TryParse(Str(e, k), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : 0;
        static double Sec(JsonElement e) => double.TryParse(Str(e, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out double s) ? s : 0;
        static Track ReadTrack(JsonElement e)
        {
            string idText = Str(e, "id");
            int id = idText.StartsWith("0x", StringComparison.Ordinal) && int.TryParse(idText.AsSpan(2),
                NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int value) ? value : -1;
            long.TryParse(Str(e, "nb_read_packets"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long packets);
            return new(Num(e, "index"), id, Str(e, "codec_name"), packets, Sec(e), Num(e, "sample_rate"));
        }

        if (!json.RootElement.TryGetProperty("streams", out var streamList) || streamList.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("ffprobe 未返回媒体流。");
        var streams = streamList.EnumerateArray().ToList();
        var videos = streams.Where(s => Str(s, "codec_type") == "video" &&
            (!s.TryGetProperty("disposition", out var d) || Num(d, "attached_pic") == 0)).ToList();
        var video = videos.FirstOrDefault();
        if (video.ValueKind != JsonValueKind.Object || Num(video, "width") <= 0 || Num(video, "height") <= 0)
            throw new InvalidDataException("没有可用视频流。");
        var audio = streams.Where(s => Str(s, "codec_type") == "audio").Select(ReadTrack).ToList();
        double duration = json.RootElement.TryGetProperty("format", out var format) ? Sec(format) : 0;
        return new(container, ReadTrack(video), Num(video, "width"), Num(video, "height"), Str(video, "pix_fmt"),
            audio, duration, mp4, videos.Count, streams.Count);
    }

    private static InvalidDataException ToolError(string exe, ToolResult result) =>
        new(Path.GetFileNameWithoutExtension(exe) + " 失败：" + result.Log.Trim());

    private static ToolResult RunTool(string exe, IEnumerable<string> args, CancellationToken token, int logLimit = 2048)
    {
        token.ThrowIfCancellationRequested();
        var info=new ProcessStartInfo(exe){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=Path.GetDirectoryName(exe)!,
            RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8};
        info.Environment["AV_LOG_FORCE_NOCOLOR"] = "1";
        foreach(string arg in args)info.ArgumentList.Add(arg);
        return MediaToolProcess.Run(info, token, async (process, cancellation) =>
        {
            var stdout = Drain(process.StandardOutput, 256 * 1024, cancellation);
            var stderr = Drain(process.StandardError, logLimit, cancellation);
            var streams = Task.WhenAll(stdout, stderr);
            try
            {
                await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
                var parts = await streams.ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                return new ToolResult(process.ExitCode, parts[0].Text, parts[1].Text, parts[0].Truncated, parts[1].Truncated);
            }
            finally
            {
                if (!streams.IsCompletedSuccessfully) MediaToolProcess.ObserveFault(streams);
            }
        });
    }
    private static async Task<(string Text, bool Truncated)> Drain(StreamReader reader,int limit,CancellationToken token)
    {
        char[] chars=new char[4096];var result=new StringBuilder();int n;
        bool truncated = false;
        while((n=await reader.ReadAsync(chars.AsMemory(),token).ConfigureAwait(false))!=0){
            int keep=Math.Min(n,limit-result.Length);if(keep>0)result.Append(chars,0,keep);truncated |= keep != n;
        }
        return (result.ToString(), truncated);
    }
}

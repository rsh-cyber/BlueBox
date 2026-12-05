using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using BlueBox.Core;

internal static class SiglusVideoTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        if (VideoTests.Tool("ffmpeg") is not { } ffmpeg || VideoTests.Tool("ffprobe") is not { } ffprobe)
            return;

        string directory = Directory.CreateDirectory(Path.Combine(root, "Siglus 视频")).FullName;
        test("Siglus OMV 的标准 Theora 可另存为经核验的 MP4", () =>
        {
            string source = WriteOmv(ffmpeg, directory, "opaque", mode: 2, sound: true);
            string target = Path.Combine(directory, "opaque.mp4");
            string originalHash = SafeFiles.HashFile(source);
            VideoConversionService.ExportMp4(source, target);
            using var output = Probe(ffprobe, target);
            var streams = output.RootElement.GetProperty("streams");
            var video = streams[0];
            if (video.GetProperty("codec_name").GetString() != "h264" ||
                video.GetProperty("width").GetInt32() != 64 || video.GetProperty("height").GetInt32() != 48 ||
                video.GetProperty("nb_read_packets").GetString() != "12" ||
                streams.GetArrayLength() != 2 || streams[1].GetProperty("codec_name").GetString() != "aac" ||
                SafeFiles.HashFile(source) != originalHash)
                throw new Exception("标准 OMV 视频的编码、尺寸、音轨或原件校验不符。");
        });

        test("Siglus 透明 OMV 把透明度平面布局报告为待预览并保留目标", () =>
        {
            string source = WriteOmv(ffmpeg, directory, "alpha", mode: 1);
            string target = Path.Combine(directory, "existing.mp4");
            File.WriteAllText(target, "existing");
            string originalHash = SafeFiles.HashFile(source);
            string error = Invalid(() => VideoConversionService.ExportMp4(source, target));
            if (!error.Contains("透明", StringComparison.Ordinal) || !error.Contains("Theora", StringComparison.Ordinal) ||
                File.ReadAllText(target) != "existing" || SafeFiles.HashFile(source) != originalHash)
                throw new Exception("透明 OMV 的颜色/透明度布局诊断不准确，或原件/目标发生变化：" + error);
        });

        test("Siglus 模式 0 的 BGR 平面按原颜色另存", () =>
        {
            string source = WriteOmv(ffmpeg, directory, "rgb-planes", mode: 0, input:
                "color=size=64x48:rate=25,format=yuv444p,geq=lum=32:cb=64:cr=224");
            string target = Path.Combine(directory, "rgb-planes.mp4");
            VideoConversionService.ExportMp4(source, target);
            using var output = Probe(ffprobe, target);
            if (output.RootElement.GetProperty("streams")[0].GetProperty("nb_read_packets").GetString() != "12")
                throw new Exception("Theora 的空重复帧被跳过，静止画面时长不完整。");
            string rgb = Path.Combine(directory, "rgb-planes.bin");
            VideoTests.ProcessOutput(ffmpeg, "-nostdin", "-v", "error", "-y", "-i", target, "-frames:v", "1",
                "-pix_fmt", "rgb24", "-f", "rawvideo", rgb);
            byte[] pixels = File.ReadAllBytes(rgb);
            if (pixels.Length != 64 * 48 * 3 || pixels[0] < 200 || pixels[1] is < 40 or > 85 || pixels[2] > 55)
                throw new Exception("OMV 的颜色平面被解释成普通 YUV 或通道顺序颠倒。");
        });

        test("Siglus OMV 逐字节导出 Ogg，保留修改过的既有目标", () =>
        {
            string source = WriteOmv(ffmpeg, directory, "ogg-payload", mode: 1);
            string target = Path.Combine(directory, "verified-payload.ogv");
            var info = SiglusOmv.ExportOgg(source, target);
            byte[] expected = File.ReadAllBytes(Path.ChangeExtension(source, ".ogv"));
            if (!SiglusOmv.LooksLike(source) || info.Mode != 1 || info.Width != 64 || info.Height != 48 ||
                info.PictureHeight != 64 || info.PixelFormat != "yuv444p" || info.PreviewIssue.Length == 0 ||
                info.PayloadLength != expected.Length || info.FrameCount != 12 || !File.ReadAllBytes(target).SequenceEqual(expected))
                throw new Exception("OMV 元数据或 Ogg 载荷与源流不符。");
            _ = SiglusOmv.ExportOgg(source, target);
            File.WriteAllText(target, "edited");
            bool conflict = false;
            try { _ = SiglusOmv.ExportOgg(source, target); }
            catch (IOException) { conflict = true; }
            if (!conflict || File.ReadAllText(target) != "edited")
                throw new Exception("Ogg 导出覆盖了已被修改的目标。");

            var project = new ProjectSession { Root = directory, Document = new() { Engine = "SiglusEngine" } };
            var asset = VideoAsset(source);
            project.Assets.Add(asset);
            var report = VideoConversionService.Run(project);
            if (report.Preserved != 1 || report.Failed != 0 || report.Converted != 0 ||
                !VideoConversionService.IsPreservedOmv(asset) || asset.PreviewPath.Length != 0)
                throw new Exception("整理把有效透明 OMV 统计为视频转换失败，或标为可播放 MP4。");
        });

        test("Siglus OMV 拒绝错误版本、布局、索引及 Ogg CRC，且不发布半成品", () =>
        {
            string source = WriteOmv(ffmpeg, directory, "bounds", mode: 1);
            var info = SiglusOmv.Analyze(source);
            byte[] original = File.ReadAllBytes(source);
            var mutations = new (int Offset, uint Value, bool RejectAtProbe)[]
            {
                (0, 161, true), (4, 0x0201, true), (40, 0, true), (44, 4096, true), (76, uint.MaxValue, true),
                (168 + 28 + 12, uint.MaxValue, false),
                (168 + info.PageCount * 28 + 4, uint.MaxValue, false),
                (original.Length - 4, uint.MaxValue, false)
            };
            string target = Path.Combine(directory, "bad-payload.ogv");
            foreach (var (offset, value, rejectAtProbe) in mutations)
            {
                var broken = (byte[])original.Clone();
                BinaryPrimitives.WriteUInt32LittleEndian(broken.AsSpan(offset), value);
                File.WriteAllBytes(source, broken);
                if (rejectAtProbe && SiglusOmv.LooksLike(source))
                    throw new Exception("OMV 快速探测误收无效外层头。");
                _ = Invalid(() => SiglusOmv.ExportOgg(source, target));
                if (File.Exists(target) || Directory.EnumerateFiles(directory, ".*.part").Any())
                    throw new Exception("OMV 校验失败时留下了载荷产物。");
            }
        });

        test("MPEG-2 PS 单个解码坏帧仍可生成完整有声 MP4", () =>
        {
            string source = Path.Combine(directory, "single-fault.mpg");
            File.WriteAllBytes(source, DamageMpegPicture(GenerateMpeg2(ffmpeg, directory), 23));
            var project = new ProjectSession { Root = directory, Document = new() { Engine = "SiglusEngine" } };
            var damaged = VideoAsset(source);
            var clean = VideoAsset(Path.Combine(directory, "clean.mpg"));
            project.Assets.AddRange([damaged, clean]);
            var report = VideoConversionService.Run(project);
            if (report.Converted != 2 || report.Failed != 0)
                throw new Exception("MPEG-2 PS 转换失败：" + string.Join(" / ", report.Issues));
            if (report.Mpeg2Recoveries is not [{ BadVideoFrames: 1, BadAudioFrames: 0, DecodedVideoFrames: 150,
                VideoPayloadBytes: > 0, AudioPayloadBytes: > 0 }] || damaged.VideoRecovery != report.Mpeg2Recoveries[0] ||
                clean.VideoRecovery != null || damaged.VideoIssue.Length != 0)
                throw new Exception("恢复留证没有按坏帧和有效载荷区分严格转换。");
            using var output = Probe(ffprobe, damaged.PreviewPath);
            var streams = output.RootElement.GetProperty("streams");
            if (streams.GetArrayLength() != 2 || streams[0].GetProperty("codec_name").GetString() != "h264" ||
                streams[0].GetProperty("nb_read_packets").GetString() != "150" ||
                streams[1].GetProperty("codec_name").GetString() != "aac" ||
                SafeFiles.HashFile(source) != damaged.Sha256 || SafeFiles.HashFile(damaged.PreviewPath) != damaged.VideoSha256)
                throw new Exception("单个坏帧恢复缺少完整帧、音轨或原件校验。");
            var rerun = VideoConversionService.Run(project);
            if (rerun.Reused != 2 || !rerun.Mpeg2Recoveries.SequenceEqual(report.Mpeg2Recoveries))
                throw new Exception("复用时丢失了经过核验的 MPEG-2 PS 恢复证据。");
        });

        test("MPEG-2 PS 拒绝多坏帧、结构损坏和伪装头部", () =>
        {
            byte[] healthy = GenerateMpeg2(ffmpeg, directory);
            byte[] many = DamageMpegPicture(DamageMpegPicture(healthy, 23), 43);
            byte[] malformed = DamageMpegPicture(healthy, 23);
            if (!malformed.AsSpan(2048, 4).SequenceEqual(new byte[] { 0, 0, 1, 0xba }))
                throw new Exception("合成 MPEG-2 PS 缺少预期的第二个包。");
            malformed[2048 + 12] &= 0xfc;
            var inputs = new[] { many, malformed, healthy[..14] };
            string target = Path.Combine(directory, "recovery-target.mp4");
            File.WriteAllText(target, "existing");
            for (int i = 0; i < inputs.Length; i++)
            {
                string source = Path.Combine(directory, $"rejected-{i}.mpg");
                File.WriteAllBytes(source, inputs[i]);
                _ = Invalid(() => VideoConversionService.ExportMp4(source, target));
                if (File.ReadAllText(target) != "existing" || Directory.EnumerateFiles(directory, ".*.mp4").Any())
                    throw new Exception("坏视频覆盖了既有目标或留下了临时 MP4。");
            }
        });
    }

    private static AssetRecord VideoAsset(string path) => new()
    {
        Id = Path.GetFileName(path), Name = Path.GetFileName(path), RawPath = path, Kind = "video", Category = "视频",
        MediaExtension = Path.GetExtension(path), Sha256 = SafeFiles.HashFile(path), DecodedSize = new FileInfo(path).Length
    };

    private static string WriteOmv(string ffmpeg, string directory, string name, int mode, string? input = null, bool sound = false)
    {
        string ogvPath = Path.Combine(directory, name + ".ogv");
        string omvPath = Path.Combine(directory, name + ".omv");
        int height = mode == 1 ? 64 : 48;
        var args = new List<string> { "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i",
            input ?? $"testsrc2=size=64x{height}:rate=25" };
        if (sound) args.AddRange(["-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000", "-c:a", "libvorbis"]);
        args.AddRange(["-t", "0.48", "-c:v", "libtheora", "-pix_fmt", "yuv444p", ogvPath]);
        VideoTests.ProcessOutput(ffmpeg, args.ToArray());
        byte[] ogv = File.ReadAllBytes(ogvPath);
        uint serial = BinaryPrimitives.ReadUInt32LittleEndian(ogv.AsSpan(14));
        using var pages = new MemoryStream();
        using var frames = new MemoryStream();
        using var pageWriter = new BinaryWriter(pages);
        using var frameWriter = new BinaryWriter(frames);
        int pageIndex = 0, frameIndex = 0, keyFrame = 0, keyPage = 0, packet = 0;
        byte packetType = 0;
        bool continued = false;
        for (int pos = 0; pos < ogv.Length;)
        {
            if (!ogv.AsSpan(pos, 4).SequenceEqual("OggS"u8)) throw new Exception("合成 Theora 页未对齐。");
            int segments = ogv[pos + 26], body = pos + 27 + segments;
            if (BinaryPrimitives.ReadUInt32LittleEndian(ogv.AsSpan(pos + 14)) != serial)
            {
                pos = body;
                for (int i = 0; i < segments; i++) pos += ogv[body - segments + i];
                continue;
            }
            int pageFrames = 0, firstFrame = frameIndex;
            for (int i = 0; i < segments; i++)
            {
                int length = ogv[pos + 27 + i];
                if (!continued) packetType = length > 0 ? ogv[body] : (byte)0x40;
                body += length;
                continued = length == 255;
                if (continued || packet++ < 3) continue;
                bool key = (packetType & 0x40) == 0;
                if (key) { keyFrame = frameIndex; keyPage = pageIndex; }
                foreach (int value in new[] { frameIndex, pageIndex, pageFrames++, key ? 1 : 0,
                    keyFrame, keyPage, frameIndex * 40, (frameIndex + 1) * 40 })
                    frameWriter.Write(value);
                frameIndex++;
            }
            pageWriter.Write(pageIndex);
            pageWriter.Write((byte)((ogv[pos + 5] >> 2) & 1));
            pageWriter.Write((byte)(1 - (ogv[pos + 5] & 1)));
            pageWriter.Write((ushort)0);
            pageWriter.Write(body - pos);
            pageWriter.Write(pos);
            pageWriter.Write(pageIndex);
            pageWriter.Write(pageFrames == 0 ? -1 : pageFrames);
            pageWriter.Write(pageFrames == 0 ? -1 : firstFrame);
            pos = body;
            pageIndex++;
        }

        byte[] header = new byte[168];
        void Set(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(offset), value);
        Set(0, 168); Set(4, 257); Set(40, mode); Set(44, 64); Set(48, 48); Set(60, 40000);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(64), serial);
        Set(68, 0); Set(72, 1); Set(76, pageIndex); Set(80, frameIndex);
        using var output = File.Create(omvPath);
        output.Write(header);
        pages.WriteTo(output);
        frames.WriteTo(output);
        output.Write(ogv);
        return omvPath;
    }

    private static JsonDocument Probe(string ffprobe, string path) => JsonDocument.Parse(VideoTests.ProcessOutput(ffprobe,
        "-v", "error", "-count_packets", "-show_entries", "stream=codec_name,width,height,nb_read_packets:format=duration",
        "-of", "json", "-i", path));

    private static byte[] GenerateMpeg2(string ffmpeg, string directory)
    {
        string clean = Path.Combine(directory, "clean.mpg");
        if (!File.Exists(clean))
            VideoTests.ProcessOutput(ffmpeg, "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i",
                "testsrc2=size=160x96:rate=25", "-f", "lavfi", "-i", "sine=frequency=500:sample_rate=48000",
                "-t", "6", "-c:v", "mpeg2video", "-g", "12", "-bf", "0", "-threads:v", "1",
                "-c:a", "ac3", "-b:a", "128k", "-f", "vob", clean);
        return File.ReadAllBytes(clean);
    }

    private static byte[] DamageMpegPicture(byte[] original, int picture)
    {
        byte[] data = (byte[])original.Clone();
        int current = -1;
        for (int i = 0; i + 14 <= data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1) continue;
            if (data[i + 3] == 0) current++;
            if (current != picture || data[i + 3] is < 1 or > 0xaf) continue;
            data.AsSpan(i + 8, 6).Fill(0xff);
            return data;
        }
        throw new Exception("合成 MPEG-2 PS 的目标图像片段缺失。");
    }

    private static string Invalid(Action action)
    {
        try { action(); }
        catch (InvalidDataException ex) { return ex.Message; }
        throw new Exception("输入应被拒绝，现有文件不应发布为验证结果。");
    }
}

using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static class ExternalMediaProbe
{
    private const int ImageLimit = 128 * 1024 * 1024;
    private const int AudioLimit = 256 * 1024 * 1024;
    private const int TextLimit = 16 * 1024 * 1024;
    internal const string UnsupportedFormat = "文件头或文档内容未匹配受支持的外部资源格式。";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".exe", ".dll", ".com", ".scr", ".msi", ".sys", ".bat", ".cmd", ".ps1", ".lnk", ".url", ".hta", ".vbs", ".wsf", ".cpl" };
    private static readonly HashSet<string> ScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".md", ".ks", ".tjs", ".rpy", ".ast", ".csv", ".json", ".ini", ".xml", ".lua", ".nss" };
    private static readonly HashSet<string> NonOpaqueExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".wav", ".ogg", ".opus", ".mp3", ".mp4", ".m4a", ".m4v", ".mov",
        ".scn", ".ybn", ".bsc", ".nwa", ".fsb", ".fsb5", ".tlg", ".pgd", ".g00", ".webp", ".psb", ".lz4", ".pbd", ".wmv", ".asf",
        ".sh", ".bash", ".zsh", ".fish", ".py", ".pyc", ".js", ".jse", ".mjs", ".cjs", ".ts", ".vbe", ".rb", ".php",
        ".pl", ".jar", ".class", ".wasm", ".so", ".dylib", ".psm1", ".reg", ".msp", ".msix", ".appx", ".pif"
    };

    internal sealed record Media(string Format, string Kind, string Category, string? Extension = null,
        int Width = 0, int Height = 0, bool RequiresDecode = false, bool Playable = false, bool HasVerifiedContent = true);

    internal const string ExecutableWarning = "：跳过可执行文件、运行库或系统快捷方式。";

    internal static bool IsExecutable(string file, string relative)
    {
        using var input = File.OpenRead(file);
        return IsExecutable(input, relative);
    }

    internal static bool IsExecutable(Stream input, string path)
    {
        Span<byte> head = stackalloc byte[4];
        int count = input.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        input.Position = 0;
        var prefix = head[..count];
        return IsExecutablePath(path) || prefix.StartsWith("MZ"u8) ||
            prefix.SequenceEqual(new byte[] { 0x7f, 0x45, 0x4c, 0x46 }) ||
            count == 4 && BinaryPrimitives.ReadUInt32BigEndian(prefix) is 0xfeedface or 0xfeedfacf or 0xcefaedfe or 0xcffaedfe;
    }

    internal static bool IsExecutablePath(string? path) => Path.GetExtension(path) is { } ext && ExecutableExtensions.Contains(ext);

    internal static bool IsEditableTextPath(string path)
    {
        string ext = Path.GetExtension(path);
        return ScriptExtensions.Contains(ext) || ext.ToLowerInvariant() is ".jsonl" or ".toml" or ".yaml" or ".yml"
            or ".tsv" or ".html" or ".srt" or ".vtt" or ".ass" or ".po" or ".log";
    }

    internal static bool CanRetainUnknown(Stream input, string name)
    {
        string extension = Path.GetExtension(name);
        if (IsExecutablePath(name) || ScriptExtensions.Contains(extension) || NonOpaqueExtensions.Contains(extension) ||
            StaticScenarioFiles.IsRenpyCompiled(name))
            return false;
        Span<byte> head = stackalloc byte[4];
        input.Position = 0;
        int count = input.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        return !head[..count].StartsWith("#!"u8) && !head[..count].StartsWith("\0asm"u8) &&
            (count < 4 || BinaryPrimitives.ReadUInt32BigEndian(head) is not (0xcafebabe or 0xcafebabf or 0xbebafeca or 0xbfbafeca));
    }

    internal static Media Inspect(Stream input, string name, string fingerprint, CancellationToken token) =>
        TryInspect(input, name, fingerprint, token) ?? throw new InvalidDataException(UnsupportedFormat);

    internal static Media? TryInspect(Stream input, string name, string fingerprint, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Span<byte> head = stackalloc byte[64];
        var h = head[..input.ReadAtLeast(head, head.Length, false)];
        input.Position = 0;
        if (AsfVideo.HasHeader(h)) return AsfVideo.Inspect(input, token);
        bool namedLoop = Path.GetExtension(name).Equals(".sli", StringComparison.OrdinalIgnoreCase);
        if (KirikiriSoundLoop.Candidate(h) && KirikiriSoundLoop.Matches(input, namedLoop, token))
            return new("sli", "metadata", KirikiriSoundLoop.Category, ".sli");
        if (KirikiriPbdReader.HasHeader(h))
        {
            var root = KirikiriPbdReader.Read(input, token);
            return new("pbd", "metadata", KirikiriStandParser.HasLayers(root, token) ? "PBD 立绘表" : "PBD 数据", ".pbd");
        }
        if (h.StartsWith("TJS2"u8))
        {
            // Check both section boundaries, without evaluating any object or instruction.
            if (h.Length < 20 || !h.StartsWith("TJS2100\0"u8) ||
                BinaryPrimitives.ReadUInt32LittleEndian(h[8..]) != input.Length || !h[12..].StartsWith("DATA"u8))
                throw new InvalidDataException("TJS2 字节码头或 DATA 段无效。");
            long data = BinaryPrimitives.ReadUInt32LittleEndian(h[16..]);
            if (data < 8 || data > input.Length - 20) throw new InvalidDataException("TJS2 数据段越界。");
            Span<byte> objects = stackalloc byte[8];
            input.Position = 12 + data;
            input.ReadExactly(objects);
            input.Position = 0;
            if (!objects.StartsWith("OBJS"u8) || BinaryPrimitives.ReadUInt32LittleEndian(objects[4..]) != input.Length - 12 - data)
                throw new InvalidDataException("TJS2 对象段越界。");
            return new("tjs2", "other", "TJS2 字节码", HasVerifiedContent: false);
        }
        if (KirikiriTextStream.IsEncoded(h))
        {
            // Only the envelope is identified. A text container may hold settings, a table or code.
            if (h.Length < 5 || h[2] > 2 || h[3] != 0xff || h[4] != 0xfe)
                throw new InvalidDataException("KirikiriText 文本容器头无效。");
            if (h[2] == 2)
            {
                long size = h.Length >= 21 ? BinaryPrimitives.ReadInt64LittleEndian(h[13..]) : -1;
                if (h.Length < 29 || BinaryPrimitives.ReadInt64LittleEndian(h[5..]) != input.Length - 21 ||
                    size < 0 || (size & 1) != 0 ||
                    (h[21] & 15) != 8 || (h[21] >> 4) > 7 || (h[22] & 32) != 0 ||
                    BinaryPrimitives.ReadUInt16BigEndian(h[21..]) % 31 != 0)
                    throw new InvalidDataException("KirikiriText 压缩头或长度无效。");
            }
            else if ((input.Length - 5) % 2 != 0) throw new InvalidDataException("KirikiriText 文本容器长度无效。");
            return new("kirikiri-text-" + h[2], "other", $"KirikiriText 文本容器（模式 {h[2]}）", HasVerifiedContent: false);
        }
        if (h.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
        {
            var raster = WrappedPictures.DecodePngPixels(Read(input, ImageLimit, token), token, allowAlignedZeroPadding: true);
            return Image("png", ".png", raster.Width, raster.Height);
        }
        if (h.StartsWith(new byte[] { 0xff, 0xd8 }))
        {
            var bytes = Read(input, ImageLimit, token);
            var (width, height) = HgJpeg.Dimensions(bytes);
            ValidatePixels(width, height);
            _ = HgJpeg.Decode(bytes, width, height);
            return Image("jpeg", ".jpg", width, height);
        }
        if (h.StartsWith("GIF87a"u8) || h.StartsWith("GIF89a"u8))
        {
            if (h.Length < 14) throw new InvalidDataException("GIF 文件头截断。");
            int width = BinaryPrimitives.ReadUInt16LittleEndian(h[6..]), height = BinaryPrimitives.ReadUInt16LittleEndian(h[8..]);
            ValidatePixels(width, height);
            var data = Read(input, ImageLimit, token);
            if (data[^1] != 0x3b) throw new InvalidDataException("GIF 文件缺少结束标记。");
            _ = HgJpeg.Decode(data, width, height);
            return Image("gif", ".gif", width, height);
        }
        if (h.StartsWith("BM"u8))
        {
            if (h.Length < 54 || BinaryPrimitives.ReadUInt32LittleEndian(h[2..]) != input.Length ||
                BinaryPrimitives.ReadUInt32LittleEndian(h[14..]) < 40)
                throw new InvalidDataException("BMP 文件头与大小不符。");
            int width = BinaryPrimitives.ReadInt32LittleEndian(h[18..]);
            int height = checked((int)Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(h[22..])));
            ValidatePixels(width, height);
            _ = HgJpeg.Decode(Read(input, ImageLimit, token), width, height);
            return Image("bmp", ".bmp", width, height);
        }
        if ((h.Length >= 12 && h.StartsWith("RIFF"u8) && h[8..].StartsWith("WAVE"u8)) ||
            h.StartsWith("OggS"u8) || h.StartsWith("fLaC"u8))
        {
            if (input.Length > AudioLimit) throw new InvalidDataException("音轨超过 256 MiB 验证上限。");
            string? digest = ScriptAudioProof.VerifiedDigest(input, token, out string? extension, out string? failureReason);
            if (digest == null || extension == null || !StringComparer.OrdinalIgnoreCase.Equals(fingerprint, digest))
            {
                const string message = "WAV、Ogg/Vorbis、Ogg/Opus 或 FLAC 音轨未通过结构与指纹校验";
                throw new InvalidDataException(failureReason == null ? message + "。" : message + "：" + failureReason);
            }
            return Audio(extension[1..]);
        }
        if (h.StartsWith("ID3"u8) || h.Length >= 4 && h[0] == 255 && (h[1] & 0xe0) == 0xe0)
        {
            if (!MpegAudioFrames.Valid(Read(input, AudioLimit, token), token))
                throw new InvalidDataException("MPEG 音频帧未通过校验。");
            return Audio("mp3");
        }
        if (h.Length >= 16 && h[4..].StartsWith("ftyp"u8))
        {
            bool audio = KirikiriMedia.Identify(input, name, requireAudioPayload: true) == ".m4a";
            if (!ExternalIsoMedia.Verify(input, audio, token))
                throw new InvalidDataException("ISO 媒体缺少可核验的本地采样索引。");
            return audio ? Audio("m4a") : new("mp4", "video", "视频", ".mp4", Playable: true);
        }
        if (h.StartsWith("RENPY RPC2"u8) || StaticScenarioFiles.IsRenpyCompiled(name))
        {
            var script = RenpyCompiledScripts.ReadScenario(Read(input, RenpyCompiledScripts.MaxContainerBytes, token), token);
            return new("script-binary", "script", "脚本与文案",
                HasVerifiedContent: script.Nodes.Any(node => node.Kind.Length > 0));
        }
        if (h.StartsWith("YSTB"u8) || h.StartsWith("YSTL"u8) ||
            h.StartsWith("BurikoCompiledScriptVer1.00"u8))
        {
            if (input.Length < 24) throw new InvalidDataException("编译脚本文档截断。");
            return new("script-binary", "script", "脚本与文案", HasVerifiedContent: false);
        }
        if ((h.StartsWith("PSB\0"u8) || h.StartsWith("mdf\0"u8) || Lz4Frame.HasMarker(h)) &&
            PsbScenario.IsVerifiedScript(input, token))
            return new("script-binary", "script", "脚本与文案");
        input.Position = 0;
        string? special = AgentDecoder.Detect(input);
        if (special is "nwa" or "fsb5")
            return new(special, "audio", "其他音频", RequiresDecode: true);
        if (special is "tlg" or "pgd" or "g00" or "webp")
            return new(special, "image", "待解码资源", RequiresDecode: true);
        if (special is "psb" or "lz4")
            return new(special, "other", "待解码资源", RequiresDecode: true);
        string ext = Path.GetExtension(name);
        if (ScriptExtensions.Contains(ext) && ReadText(input, token) is { } text)
            return new("script-text", "script", "脚本与文案", HasVerifiedContent: !string.IsNullOrWhiteSpace(text));
        return null;
    }

    internal static string? ReadText(Stream input, CancellationToken token) => DecodeText(Read(input, TextLimit, token));

    internal static string? DecodeText(byte[] data)
    {
        if (data.Length == 0) return null;
        string value;
        try
        {
            value = data.AsSpan().StartsWith(new byte[] { 0xff, 0xfe }) ?
                new UnicodeEncoding(false, true, true).GetString(data, 2, data.Length - 2) :
                Utf8.GetString(data).TrimStart('\ufeff');
        }
        catch (DecoderFallbackException)
        {
            try { value = DataJson.Japanese.GetString(data); }
            catch (DecoderFallbackException) { return null; }
        }
        return value.Any(ch => char.IsControl(ch) && ch is not ('\r' or '\n' or '\t')) ? null : value;
    }

    private static Media Image(string format, string extension, int width, int height) =>
        new(format, "image", "其他图像", extension, width, height, Playable: true);
    private static Media Audio(string format) => new(format, "audio", "其他音频", "." + format, Playable: true);

    private static void ValidatePixels(int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > PgdDecoder.MaxPixels)
            throw new InvalidDataException("图像尺寸超出解码预算。");
    }

    private static byte[] Read(Stream stream, int maximum, CancellationToken token)
    {
        if (stream.Length > maximum) throw new InvalidDataException("资源超过该格式的验证字节预算。");
        stream.Position = 0;
        byte[] bytes = new byte[(int)stream.Length];
        for (int position = 0; position < bytes.Length;)
        {
            token.ThrowIfCancellationRequested();
            int size = Math.Min(65536, bytes.Length - position);
            stream.ReadExactly(bytes.AsSpan(position, size));
            position += size;
        }
        return bytes;
    }
}

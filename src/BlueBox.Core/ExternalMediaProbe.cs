using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static class ExternalMediaProbe
{
    private const int ImageLimit = 128 * 1024 * 1024;
    private const int AudioLimit = 256 * 1024 * 1024;
    private const int TextLimit = 16 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".exe", ".dll", ".com", ".scr", ".msi", ".sys", ".bat", ".cmd", ".ps1", ".lnk", ".url", ".hta", ".vbs", ".wsf", ".cpl" };
    private static readonly HashSet<string> ScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".md", ".ks", ".tjs", ".rpy", ".ast", ".csv", ".json", ".ini", ".xml", ".lua", ".nss" };

    internal sealed record Media(string Format, string Kind, string Category, string? Extension = null,
        int Width = 0, int Height = 0, bool RequiresDecode = false, bool Playable = false);

    internal static bool IsExecutable(Stream input, string path)
    {
        Span<byte> head = stackalloc byte[4];
        int count = input.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        input.Position = 0;
        var prefix = head[..count];
        return ExecutableExtensions.Contains(Path.GetExtension(path)) || prefix.StartsWith("MZ"u8) ||
            prefix.SequenceEqual(new byte[] { 0x7f, 0x45, 0x4c, 0x46 }) ||
            count == 4 && BinaryPrimitives.ReadUInt32BigEndian(prefix) is 0xfeedface or 0xfeedfacf or 0xcefaedfe or 0xcffaedfe;
    }

    internal static Media Inspect(FileStream input, string name, string fingerprint, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Span<byte> head = stackalloc byte[64];
        var h = head[..input.ReadAtLeast(head, head.Length, false)];
        input.Position = 0;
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
        if (h.Length >= 12 && h.StartsWith("RIFF"u8) && h[8..].StartsWith("WAVE"u8) || h.StartsWith("OggS"u8))
        {
            if (input.Length > AudioLimit ||
                !StringComparer.OrdinalIgnoreCase.Equals(fingerprint, ScriptAudioProof.VerifiedDigest(input, token, out string? extension)) ||
                extension == null)
                throw new InvalidDataException("WAV、Ogg/Vorbis 或 Ogg/Opus 音轨未通过结构与指纹校验。");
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
            bool audio = KirikiriMedia.Identify(input, requireAudioPayload: true) == ".m4a";
            if (!ExternalIsoMedia.Verify(input, audio, token))
                throw new InvalidDataException("ISO 媒体缺少可核验的本地采样索引。");
            return audio ? Audio("m4a") : new("mp4", "video", "视频", ".mp4", Playable: true);
        }
        if (h.StartsWith("RENPY RPC2"u8) || StaticScenarioFiles.IsRenpyCompiled(name))
        {
            _ = RenpyCompiledScripts.ReadScenario(Read(input, RenpyCompiledScripts.MaxContainerBytes, token), token);
            return new("script-binary", "script", "脚本与文案");
        }
        if (h.StartsWith("YSTB"u8) || h.StartsWith("YSTL"u8) ||
            h.StartsWith("BurikoCompiledScriptVer1.00"u8))
        {
            if (input.Length < 24) throw new InvalidDataException("编译脚本文档截断。");
            return new("script-binary", "script", "脚本与文案");
        }
        if (name.EndsWith(".scn", StringComparison.OrdinalIgnoreCase) && PsbScenario.IsVerifiedScript(input, token))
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
        if (ScriptExtensions.Contains(ext) && ReadText(input, token) != null)
            return new("script-text", "script", "脚本与文案");
        throw new InvalidDataException("文件头或文档内容未匹配受支持的外部资源格式。");
    }

    internal static string? ReadText(Stream input, CancellationToken token)
    {
        byte[] data = Read(input, TextLimit, token);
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

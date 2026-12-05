using System.Text;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static class SiglusImages
{
    internal const string FrameFormat = "G00/Siglus";
    internal const int MaxRegions = 16_384;
    private const long MaxFramePixels = 64L * 1024 * 1024;
    internal const int MaxInputBytes = 128 * 1024 * 1024;

    internal static bool HasHeader(byte[] prefix, long length)
    {
        if (prefix.Length < 9 || length < 13 || prefix[0] > 2) return false;
        int width = RealLiveBinary.U(prefix, 1), height = RealLiveBinary.U(prefix, 3);
        if (width == 0 || height == 0 || (long)width * height > PgdDecoder.MaxPixels) return false;
        int value = RealLiveBinary.I(prefix, 5);
        return prefix[0] == 2 ? value is > 0 and <= MaxRegions && 17L + 24L * value <= length : value == length - 5;
    }

    internal static IEnumerable<RealLiveRaster.Frame> DecodeFrames(byte[] raw, CancellationToken token)
    {
        if (!HasHeader(raw, raw.Length)) throw new InvalidDataException("G00 目录或画布头不符。");
        long pixels = 0;
        foreach (var frame in RealLiveRaster.Frames(raw))
        {
            token.ThrowIfCancellationRequested();
            pixels += (long)frame.Raster.Width * frame.Raster.Height;
            if (pixels > MaxFramePixels) throw new InvalidDataException("G00 全部区域的像素总量超出范围。");
            yield return frame;
        }
        if (pixels == 0) throw new InvalidDataException("G00 无可预览的非空区域。");
    }

    internal static void Publish(ProjectSession project, AssetRecord asset, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            ProjectOrganizer.CheckPath(project.Root, asset.RawPath);
            using var input = File.OpenRead(asset.RawPath);
            if (input.Length is < 13 or > MaxInputBytes) throw new InvalidDataException("G00 来源长度超出范围。");
            var raw = new byte[(int)input.Length];
            input.ReadExactly(raw);
            var decoded = DecodeFrames(raw, token).ToArray();
            var previews = new List<HgFrameFile>(decoded.Length);
            int width = RealLiveBinary.U(raw, 1), height = RealLiveBinary.U(raw, 3);
            foreach (var frame in decoded)
            {
                string relative = Path.Combine("PNG", "Siglus", asset.Package, $"{asset.Name}.{frame.Index:D4}.png");
                string target = SafeFiles.Child(project.Root, relative);
                ProjectOrganizer.CheckPath(project.Root, target);
                byte[] png = PgdPng.Encode(frame.Raster, token);
                string hash = SafeFiles.WriteNew(target, png);
                previews.Add(new(frame.Index, relative, hash, png.Length, frame.Raster.Width, frame.Raster.Height,
                    frame.X, frame.Y, width, height, FrameFormat, frame.Index));
            }
            var first = previews[0];
            asset.HgFrames = previews;
            asset.ImageVariant = FrameFormat;
            asset.PreviewPath = SafeFiles.Child(project.Root, first.Path);
            asset.PreviewSha256 = first.Sha256;
            asset.PreviewByteLength = first.Bytes;
            asset.Width = first.Width; asset.Height = first.Height;
            asset.OffsetX = first.OffsetX; asset.OffsetY = first.OffsetY;
            asset.Kind = "image";
            (asset.Category, string evidence) = Role(asset.Name);
            bool localized = Path.GetExtension(asset.Name).Equals(".g01", StringComparison.OrdinalIgnoreCase);
            asset.State = $"Siglus {(localized ? "G01 覆盖" : "G00")} · type {raw[0]} · {previews.Count} 个 PNG 区域";
            asset.EntranceCategoryEvidence = "Siglus g00 资源目录 · " + evidence + (localized ? " · 独立 G01 覆盖来源" : "");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or OverflowException or ArgumentException)
        {
            asset.Kind = "other";
            asset.Category = "待解码资源";
            asset.Error = error.Message;
            asset.State = "Siglus 图像原件已保留，PNG 待核";
        }
    }

    internal static (string Category, string Evidence) Role(string name)
    {
        string stem = Path.GetFileNameWithoutExtension(name).ToUpperInvariant();
        if (Regex.IsMatch(stem, @"^BG[0-9_]")) return ("背景", "BG 图名惯例，待指令复核");
        if (Regex.IsMatch(stem, @"^(?:(?:ST|TACHI)[0-9_]|FG[A-Z]{0,6}[0-9_])")) return ("立绘", "ST/FG 图名惯例，待指令复核");
        if (Regex.IsMatch(stem, @"^(?:MN|MENU|UI|SYS)[0-9_]")) return ("界面", "菜单或界面图名惯例，待指令复核");
        return ("其他图像", "G00 像素和区域结构已核验");
    }

    internal static Dictionary<string, string> Gallery(ProjectSession project, CancellationToken token)
    {
        var verified = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var encoding = (Encoding)DataJson.Japanese.Clone();
        encoding.DecoderFallback = DecoderFallback.ExceptionFallback;
        foreach (var asset in project.Assets.Where(asset => asset.Kind == "metadata" &&
            asset.EntranceEngine == null && asset.Package.Replace('\\', '/').StartsWith("dat/", StringComparison.OrdinalIgnoreCase) &&
            asset.Name.EndsWith(".cgm", StringComparison.OrdinalIgnoreCase)))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                ProjectOrganizer.CheckPath(project.Root, asset.RawPath);
                using var stream = File.OpenRead(asset.RawPath);
                if (stream.Length != asset.DecodedSize || stream.Length is < 40 or > 4 * 1024 * 1024) continue;
                byte[] bytes = new byte[(int)stream.Length];
                stream.ReadExactly(bytes);
                if (asset.Sha256 != Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))) continue;
                foreach (var name in ReadGallery(bytes, encoding, token, out string format))
                    verified.TryAdd(name, $"{asset.Package} · {format} 鉴赏条目同名 · 源 SHA-256 {asset.Sha256}");
            }
            catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
            {
                // Keep the source as metadata; only a complete validated table can classify image usage.
            }
        }
        return verified;
    }

    private static string[] ReadGallery(byte[] bytes, Encoding encoding, CancellationToken token, out string format)
    {
        // https://github.com/xmoezzz/siglus_rs/blob/main/crates/siglus_assets/src/cgm.rs
        format = Encoding.ASCII.GetString(bytes, 0, 16).TrimEnd('\0');
        int width = format switch { "CGTABLE" => 36, "CGTABLE2" => 60, _ => 0 };
        int count = RealLiveBinary.I(bytes, 16);
        if (width == 0 || count is <= 0 or > 100_000 || RealLiveBinary.I(bytes, 20) is not (0 or 1) ||
            RealLiveBinary.I(bytes, 24) != 0 || RealLiveBinary.I(bytes, 28) != 0)
            throw new InvalidDataException("CGM 表头未通过核验。");
        byte[] decoded = RealLiveBinary.ExpandGallery(bytes, width * count);
        var names = new string[count];
        for (int row = 0, offset = 0; row < count; row++, offset += width)
        {
            token.ThrowIfCancellationRequested();
            int end = Array.IndexOf(decoded, (byte)0, offset, 32);
            if (end <= offset || width == 60 && RealLiveBinary.I(decoded, offset + 56) is < 0 or > 5)
                throw new InvalidDataException("CGM 条目名称或分组边界无效。");
            string name = encoding.GetString(decoded, offset, end - offset);
            if (StaticScenarioFiles.Member(name) is not { } member || member.Contains('/'))
                throw new InvalidDataException("CGM 鉴赏名称越出资源目录。");
            names[row] = member;
        }
        return names;
    }
}

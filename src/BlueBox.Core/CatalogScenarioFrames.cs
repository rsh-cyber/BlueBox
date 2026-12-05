using System.Buffers.Binary;
using System.Security.Cryptography;

namespace BlueBox.Core;

internal static class CatalogScenarioFrames
{
    internal const string Abmp = "ABMP/QLIE", Eri = "ERI/MULTI";
    internal const int MaxFrames = 512;
    private const long MaxBytes = 64L * 1024 * 1024, MaxPixels = 64L * 1024 * 1024;

    internal static bool IsFrameContainer(string variant) => variant is Abmp or Eri or SiglusImages.FrameFormat;

    private static string? Reader(string profile, string name)
    {
        string extension = Path.GetExtension(name).ToLowerInvariant();
        return (profile, extension) switch
        {
            (StaticScenarioFiles.Qlie, ".b") => Abmp,
            (StaticScenarioFiles.Entis, ".eri") => Eri,
            _ => null,
        };
    }

    internal static bool RestoreExisting(ProjectSession project, string profile, CancellationToken token)
    {
        if (profile is not (StaticScenarioFiles.Qlie or StaticScenarioFiles.Entis)) return false;
        var inventory = new StaticScenarioInventory(project, profile);
        bool changed = false;
        foreach (var asset in project.Assets)
        {
            token.ThrowIfCancellationRequested();
            if (asset.EntranceEngine == null && asset.ParentResource == null && inventory.IsArchiveAsset(asset))
                changed |= Restore(project, asset, profile, token);
        }
        return changed;
    }

    internal static bool Restore(ProjectSession project, AssetRecord asset, string profile, CancellationToken token)
    {
        if (Reader(profile, asset.Name) is not { } reader ||
            asset.ImageVariant == reader && asset.HgFrames is { Count: > 0 }) return false;
        bool recognized = false;
        try
        {
            token.ThrowIfCancellationRequested();
            ProjectOrganizer.CheckPath(project.Root, asset.RawPath);
            using var input = File.OpenRead(asset.RawPath);
            Span<byte> header = stackalloc byte[(int)Math.Min(80, input.Length)];
            input.ReadExactly(header);
            int expectedFrames = 0;
            if (reader == Abmp)
            {
                if (header.Length < 16 || !header.StartsWith("abmp1"u8) ||
                    header[5] is not ((byte)'0' or (byte)'1' or (byte)'2') || header[6] != 0) return false;
                recognized = true;
            }
            else
            {
                if (!LegacyArchives.HasEriFrameHeader(header)) return false;
                var info = LegacyArchives.InspectEmbeddedEri(input, token);
                if (info.Count <= 1) return false;
                recognized = true;
                expectedFrames = info.Count;
                if (info.ExternalReference || expectedFrames > MaxFrames || info.Pixels * expectedFrames > MaxPixels)
                    throw new InvalidDataException("多帧 ERI 有外部参照或超出总帧预算。");
            }
            input.Position = 0;
            if (input.Length != asset.DecodedSize || input.Length > MaxBytes ||
                !StaticScenarioFiles.Names.Equals(asset.Sha256, Convert.ToHexString(SHA256.HashData(input))))
                throw new InvalidDataException("母体原件长度或 SHA-256 未通过核验。");

            if (reader == Abmp && LegacyArchives.Inspect(input, Abmp, token, project.Root) is <= 0 or > MaxFrames)
                throw new InvalidDataException("媒体容器条目数超出核验范围。");
            var frames = ReadFrames(input, project.Root, reader, expectedFrames, token);
            if (frames.Count == 0) return false;
            var published = new List<HgFrameFile>(frames.Count);
            string typeFolder = reader == Abmp ? "ABMP" : "ERI";
            string parentName = Path.GetFileNameWithoutExtension(asset.Name);
            foreach (var frame in frames)
            {
                token.ThrowIfCancellationRequested();
                string relative = Path.Combine("PNG", typeFolder, asset.Id, $"{parentName}_{frame.Index:D4}.png");
                string target = SafeFiles.Child(project.Root, relative);
                ProjectOrganizer.CheckPath(project.Root, target);
                string hash = SafeFiles.WriteNew(target, frame.Png);
                published.Add(new(frame.Index, relative, hash, frame.Png.Length, frame.Width, frame.Height,
                    0, 0, frame.Width, frame.Height, reader, frame.Index));
            }
            var first = published[0];
            asset.HgFrames = published;
            asset.Kind = "image";
            asset.Category = "其他图像";
            asset.ImageVariant = reader;
            asset.PreviewPath = SafeFiles.Child(project.Root, first.Path);
            asset.PreviewSha256 = first.Sha256;
            asset.PreviewByteLength = first.Bytes;
            asset.Width = first.Width;
            asset.Height = first.Height;
            asset.PayloadReader = LegacyArchives.Owner(reader);
            asset.Error = "";
            asset.State = $"{reader} 已核验 {published.Count} 个图像帧";
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or OverflowException)
        {
            if (!recognized) return false;
            asset.Kind = "other";
            asset.Category = "待解码资源";
            asset.HgFrames = null;
            asset.Error = error.Message;
            asset.PreviewPath = "";
            asset.PreviewSha256 = "";
            asset.PreviewByteLength = 0;
            asset.State = $"{reader} 原件已保留，图像帧待核";
            return true;
        }
    }

    private sealed record Frame(int Index, byte[] Png, int Width, int Height);

    private static List<Frame> ReadFrames(FileStream input, string root, string reader,
        int expectedFrames, CancellationToken token)
    {
        var result = new List<Frame>();
        long bytes = 0, pixels = 0;
        var frames = reader == Eri ? LegacyArchives.ReadEmbeddedEriFrames(input, token) : ReadAbmpFrames(input, root, token);
        foreach (var (index, png) in frames)
        {
            token.ThrowIfCancellationRequested();
            bytes += png.Length;
            if (bytes > MaxBytes || !MappedPngRepair.Validate(png, token))
                throw new InvalidDataException("容器的图像帧未通过像素校验或超出总字节预算。");
            int width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16));
            int height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20));
            pixels += (long)width * height;
            if (pixels > MaxPixels) throw new InvalidDataException("容器超出总像素预算。");
            result.Add(new(index, png, width, height));
        }
        if (expectedFrames > 0 && result.Count != expectedFrames)
            throw new InvalidDataException("ERI 实际图像帧数与目录不一致。");
        return result;
    }

    private static IEnumerable<(int Index, byte[] Png)> ReadAbmpFrames(FileStream input, string root, CancellationToken token)
    {
        foreach (var slice in LegacyArchives.Read(input.Name, Abmp, token, (_, name, reason) =>
            throw new InvalidDataException(name + " · " + reason), root))
        {
            token.ThrowIfCancellationRequested();
            if (slice.Role == "unparsed") throw new InvalidDataException("ABMP 含待核的容器区段。");
            if (slice.Role != "image") continue;
            if (slice.ArchiveIndex is not int index) throw new InvalidDataException("ABMP 图像帧缺少目录编号。");
            yield return (index, ReadAbmpImage(input, slice, token));
        }
    }

    private static byte[] ReadAbmpImage(FileStream input, ResourceSlice slice, CancellationToken token)
    {
        string extension = Path.GetExtension(slice.Name).ToLowerInvariant();
        long size = slice.Decoded?.Length ?? slice.Length;
        if (size is < 10 or > MaxBytes) throw new InvalidDataException("ABMP 图像帧超出字节预算。");
        Span<byte> prefix = stackalloc byte[(int)Math.Min(96, size)];
        input.Position = slice.Offset;
        if (slice.Decoded is { } decoded) decoded.AsSpan(0, prefix.Length).CopyTo(prefix);
        else input.ReadExactly(prefix);
        string? tag = WrappedPictures.Candidate(prefix, extension, size);
        if (tag is not ("PNG" or "DPNG" or "ARGB"))
            throw new InvalidDataException("ABMP 包含无法验证的图像帧：" + slice.Name);
        byte[] raw;
        if (slice.Decoded is { } existing) raw = existing;
        else
        {
            raw = new byte[(int)size];
            input.Position = slice.Offset;
            input.ReadExactly(raw);
        }
        var picture = WrappedPictures.Restore(raw, tag, extension, token);
        if (picture.Ext != ".png") throw new InvalidDataException("ABMP 图像帧没有可核验的 PNG 结果。");
        return picture.Body;
    }
}

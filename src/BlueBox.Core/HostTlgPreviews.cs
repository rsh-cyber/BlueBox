using System.Security.Cryptography;

namespace BlueBox.Core;

public sealed record KirikiriImageReadiness(int PreviewableCount, int ComposableRecipeCount, int RawOnlyCount)
{
    public string Scope => "预览和仅原件按 TLG 文件统计，配方按有明确绑定的 PBD 组合统计。";
    public string Description => $"TLG 可预览 {PreviewableCount:N0} 张 · 立绘可组装配方 {ComposableRecipeCount:N0} 套 · TLG 仅原件 {RawOnlyCount:N0} 张";
}

internal static class HostTlgPreviews
{
    internal const int MaxBytes = 64 << 20;
    // Bound a decoded BGRA canvas to 80 MiB, including tall portrait sheets.
    internal const int MaxPixels = (80 << 20) / 4;

    internal static void Write(ProjectSession project, AssetRecord asset, CoCommitIo io,
        ProjectAssetAliases? aliases, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        void Retain(string reason)
        {
            asset.Error = reason;
            asset.State = "TLG 原件已保留，未生成预览 · " + reason;
            asset.Category = "待解码资源";
        }
        if (!io.PreviewBudgetAvailable) { Retain("preview-budget"); return; }
        ProjectOrganizer.CheckPath(project.Root, asset.RawPath);
        using var source = File.OpenRead(asset.RawPath);
        if (source.Length != asset.StoredSize) throw new InvalidDataException("TLG 原件长度发生变化。");
        if (source.Length > MaxBytes) { Retain("tlg-size-limit"); return; }
        byte[] data = new byte[(int)source.Length];
        source.ReadExactly(data);
        if (!StringComparer.OrdinalIgnoreCase.Equals(Convert.ToHexString(SHA256.HashData(data)), asset.Sha256))
            throw new InvalidDataException("TLG 原件摘要发生变化。");
        PgdRaster image;
        byte[] png;
        try
        {
            image = TlgImage.Decode(data, MaxPixels, token);
            png = PgdPng.Encode(image, token);
        }
        catch (Exception ex) when (ex is InvalidDataException or OverflowException or ArgumentException or
            IndexOutOfRangeException or NotSupportedException or EndOfStreamException)
        {
            Retain("tlg-invalid-or-pixel-limit");
            return;
        }
        if (png.Length > MaxBytes) { Retain("png-size-limit"); return; }
        if (!io.ReservePreview(png.Length)) { Retain("preview-budget"); return; }
        // Include the raw extension and the patch namespace. Never overwrite a same-stem preview.
        string path = SafeFiles.Child(project.Root, "PNG/" + asset.Id + ".png");
        ProjectOrganizer.CheckPath(project.Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        ProjectOrganizer.CheckPath(project.Root, path);
        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            for (int pos = 0; pos < png.Length; pos += 1 << 20)
            {
                token.ThrowIfCancellationRequested();
                int bytes = Math.Min(1 << 20, png.Length - pos);
                io.Check(bytes);
                output.Write(png, pos, bytes);
                io.Copied(bytes);
            }
            output.Flush();
            aliases?.Created(output);
        }
        asset.PreviewPath = path;
        asset.PreviewByteLength = png.Length;
        asset.PreviewSha256 = Convert.ToHexString(SHA256.HashData(png));
        asset.Width = image.Width;
        asset.Height = image.Height;
        asset.MediaExtension = ".png";
        asset.Category = "其他图像";
        asset.State = "TLG 已核验并生成 PNG 预览";
    }

    internal static KirikiriImageReadiness? Measure(ProjectSession project, CancellationToken token, int? refreshed = null)
    {
        int previews = 0, raw = 0;
        bool table = false;
        foreach (var a in project.Assets)
        {
            token.ThrowIfCancellationRequested();
            if (a.ExternalMediaFormat == "pbd") table = true;
            if (a.ExternalMediaFormat != "tlg" || a.ExternalParentAssetId != null) continue;
            if (a.PreviewPath.Length != 0 && a.PreviewSha256.Length == 64 && a.PreviewByteLength > 0 &&
                a.PreviewPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) &&
                SafeFiles.Within(a.PreviewPath, SafeFiles.Child(project.Root, "PNG")) && ValidPreview(a)) previews++;
            else raw++;
        }
        if (previews + raw == 0 && !table) return null;
        return new(previews, refreshed ?? KirikiriStandRecipes.Count(project, token), raw);

        bool ValidPreview(AssetRecord a)
        {
            try
            {
                ProjectOrganizer.CheckPath(project.Root, a.PreviewPath);
                using var f = File.OpenRead(a.PreviewPath);
                return f.Length == a.PreviewByteLength && f.Length <= MaxBytes &&
                    StringComparer.OrdinalIgnoreCase.Equals(SafeFiles.HashStream(f, token), a.PreviewSha256);
            }
            catch (Exception ex) when (ExternalIntake.IsInputWarning(ex)) { return false; }
        }
    }
}

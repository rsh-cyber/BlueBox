using System.IO.Compression;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    internal static (byte[] Body, string Ext) ReadMnoVioletDif(byte[] data, string directory,
        string name, string? zip, CancellationToken token)
    {
        const int header = 0x7C;
        Need(data.Length > header && data.AsSpan().StartsWith("dif\0"u8));
        var field = data.AsSpan(4, 100);
        int terminated = field.IndexOf((byte)0);
        string stem = DataJson.Japanese.GetString(terminated < 0 ? field : field[..terminated]);
        Need(stem.Length > 0 && !stem.Contains('/') && !stem.Contains('\\'));
        SafeFiles.Child(directory, stem);
        Need(!stem.Equals(Path.GetFileNameWithoutExtension(name), StringComparison.OrdinalIgnoreCase));

        int indexPacked = I(data, 0x68), indexSize = I(data, 0x6C);
        int diffPacked = I(data, 0x70), diffSize = I(data, 0x74), runs = I(data, 0x78);
        Need(runs > 0 && indexSize == 8L * runs && indexSize <= MaxBytes &&
            diffSize is > 0 and <= MaxBytes && indexPacked > 0 && diffPacked > 0 &&
            header + (long)indexPacked + diffPacked == data.Length);
        var indices = LegacyCompression.Lzss(data.AsSpan(header, indexPacked), token, indexSize, budget: MaxBytes);
        var values = LegacyCompression.Lzss(data.AsSpan(header + indexPacked, diffPacked), token, diffSize, budget: MaxBytes);

        var (baseName, body) = zip == null
            ? ReadDifFileSibling(directory, stem, token)
            : CatalogArchives.ReadZipSibling(zip, name, stem, MaxBytes, token);
        string ext = Path.GetExtension(baseName).ToLowerInvariant();
        string? tag = WrappedPictures.Candidate(body.AsSpan(0, Math.Min(96, body.Length)), ext, body.Length);
        Need(tag is "PNG" or "GRA");
        var (encoded, outputExt) = WrappedPictures.Restore(body, tag!, ext, token);
        Need(outputExt == ".png");
        var image = WrappedPictures.DecodePngPixels(encoded, token);
        int width = image.Width, height = image.Height;
        int stride = (width * 3 + 3) & ~3;
        Need((long)stride * height <= MaxBytes);
        var pixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            var row = pixels.AsSpan((height - 1 - y) * stride, width * 3);
            var bgra = image.Bgra.AsSpan(y * width * 4, width * 4);
            for (int x = 0; x < width; x++) bgra.Slice(x * 4, 3).CopyTo(row.Slice(x * 3, 3));
        }
        int source = 0;
        for (int i = 0; i < runs; i++)
        {
            token.ThrowIfCancellationRequested();
            int offset = I(indices, 8 * i), bytes = I(indices, 8 * i + 4);
            Need(offset >= 0 && bytes > 0 && offset <= pixels.Length - bytes && bytes <= values.Length - source);
            values.AsSpan(source, bytes).CopyTo(pixels.AsSpan(offset, bytes));
            source += bytes;
        }
        Need(source == values.Length);
        return Raster(width, height, pixels, 3, true, false, token, stride);
    }

    private static (string Name, byte[] Body) ReadDifFileSibling(string directory, string stem, CancellationToken token)
    {
        string? file = null;
        foreach (string candidate in Directory.EnumerateFiles(directory))
        {
            token.ThrowIfCancellationRequested();
            if (!Path.GetFileNameWithoutExtension(candidate).Equals(stem, StringComparison.OrdinalIgnoreCase)) continue;
            if (file != null) throw new InvalidDataException("DIF 底图重名。");
            file = candidate;
        }
        if (file == null) throw new InvalidDataException("找不到同目录 DIF 底图。");
        ProjectOrganizer.CheckPath(directory, file);
        using var stream = File.OpenRead(file);
        long length = stream.Length;
        Need(length is > 0 and <= MaxBytes);
        token.ThrowIfCancellationRequested();
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        return (file, bytes);
    }
}

internal static partial class CatalogArchives
{
    internal static (string Name, byte[] Body) ReadZipSibling(string path, string name, string stem, int budget,
        CancellationToken token, bool exactName = false)
    {
        string location = Path.GetDirectoryName(SafeName(name)) ?? "";
        using var file = File.OpenRead(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, true, ZipText("ZIP"));
        ZipArchiveEntry? found = null;
        foreach (var entry in ZipEntries(zip))
        {
            token.ThrowIfCancellationRequested();
            string entryName = SafeName(entry.FullName);
            string parent = Path.GetDirectoryName(entryName) ?? "";
            if (!parent.Equals(location, StringComparison.OrdinalIgnoreCase) ||
                !(exactName ? Path.GetFileName(entryName) : Path.GetFileNameWithoutExtension(entryName)).Equals(stem, StringComparison.OrdinalIgnoreCase))
                continue;
            if (found != null) throw new InvalidDataException("ZIP 中同目录的底图重名。");
            found = entry;
        }
        if (found == null) throw new InvalidDataException("ZIP 中找不到同目录底图。");
        return (SafeName(found.FullName), ReadZipEntry(found, budget, token));
    }

    internal static byte[] ReadZipEntry(ZipArchiveEntry entry, int budget, CancellationToken token)
    {
        if (entry.IsEncrypted || entry.Length > budget)
            throw new InvalidDataException("ZIP 加密或超出单项内存预算");
        using var input = entry.Open();
        var bytes = new byte[(int)entry.Length];
        for (int at = 0; at < bytes.Length;)
        {
            token.ThrowIfCancellationRequested();
            int n = input.Read(bytes, at, Math.Min(65536, bytes.Length - at));
            if (n == 0) throw new InvalidDataException("ZIP 条目过短");
            at += n;
        }
        if (input.ReadByte() != -1 || Crc32(bytes) != entry.Crc32)
            throw new InvalidDataException("ZIP 长度或 CRC 校验失败");
        return bytes;
    }
}

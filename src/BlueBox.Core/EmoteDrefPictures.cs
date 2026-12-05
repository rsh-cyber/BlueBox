using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static bool EmoteDrefCandidate(ReadOnlySpan<byte> head, string extension, long size) =>
        extension == ".dref" && head.Length >= 4 && size is >= 4 and <= 1024 * 1024 &&
        I(head, 0) is 0x0070feff or 0x70bfbbef or 0x00730070;

    internal static (byte[] Body, string Ext) ReadEmoteDref(ReadOnlySpan<byte> text, string directory, string name,
        string? zip, CancellationToken token, out int x, out int y)
    {
        Need(EmoteDrefCandidate(text, ".dref", text.Length));
        string references = text.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })
            ? new UTF8Encoding(false, true).GetString(text[3..])
            : new UnicodeEncoding(false, false, true).GetString(text[(text[0] == 0xff ? 2 : 0)..]);
        using var reader = new StringReader(references);
        PsbResources.DrefPictureBundle? bundle = null;
        string? current = null;
        PgdRaster? canvas = null;
        x = y = 0;
        try
        {
            while (reader.ReadLine() is { } line)
            {
                token.ThrowIfCancellationRequested();
                Need(line.StartsWith("psb://", StringComparison.Ordinal) && !line.Contains('\0'));
                int delimiter = line.IndexOf('/', 6);
                Need(delimiter > 6 && delimiter < line.Length - 1);
                string file = line[6..delimiter];
                Need(file is not ("." or "..") && file.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
                     !file.Contains('\\') && !file.Contains(':'));
                if (!file.Equals(current, StringComparison.OrdinalIgnoreCase))
                {
                    bundle?.Dispose();
                    bundle = null;
                    Stream input;
                    if (zip != null)
                    {
                        var packed = CatalogArchives.ReadZipSibling(zip, name, file, 128 * 1024 * 1024, token, exactName: true);
                        input = new MemoryStream(packed.Body, false);
                    }
                    else
                    {
                        string path = SafeFiles.Child(directory, file);
                        ProjectOrganizer.CheckPath(directory, path);
                        input = File.OpenRead(path);
                    }
                    bundle = new PsbResources.DrefPictureBundle(input, token);
                    current = file;
                }

                var (layer, left, top) = bundle!.ReadPicture(line[(delimiter + 1)..], token);
                if (canvas == null)
                {
                    canvas = layer;
                    x = left;
                    y = top;
                }
                else
                    BlendDrefLayer(canvas, layer, left, top, token);
            }
        }
        finally { bundle?.Dispose(); }

        var result = canvas ?? throw new InvalidDataException("DREF 没有图层引用。");
        return (PgdPng.Encode(result, token), ".png");
    }

    private static void BlendDrefLayer(PgdRaster canvas, PgdRaster layer, int offsetX, int offsetY,
        CancellationToken token)
    {
        int left = Math.Max(offsetX, 0), top = Math.Max(offsetY, 0);
        int right = (int)Math.Min((long)offsetX + layer.Width, canvas.Width);
        int bottom = (int)Math.Min((long)offsetY + layer.Height, canvas.Height);
        if (right <= left || bottom <= top) return;
        for (int y = top; y < bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            int src = 4 * ((y - offsetY) * layer.Width + left - offsetX);
            int dst = 4 * (y * canvas.Width + left);
            for (int x = left; x < right; x++, src += 4, dst += 4)
            {
                int alpha = layer.Bgra[src + 3];
                if (alpha == 0) continue;
                if (alpha == 255)
                {
                    layer.Bgra.AsSpan(src, 4).CopyTo(canvas.Bgra.AsSpan(dst));
                    continue;
                }
                for (int channel = 0; channel < 3; channel++)
                    canvas.Bgra[dst + channel] = (byte)((layer.Bgra[src + channel] * alpha +
                        canvas.Bgra[dst + channel] * (255 - alpha)) / 255);
                canvas.Bgra[dst + 3] = (byte)Math.Max(alpha, canvas.Bgra[dst + 3]);
            }
        }
    }
}

internal static partial class PsbResources
{
    internal sealed class DrefPictureBundle : IDisposable
    {
        private readonly Stream input;
        private readonly MemoryStream? expanded;
        private readonly List<PsbResourceEntry> entries;

        internal DrefPictureBundle(Stream input, CancellationToken token)
        {
            this.input = input;
            try
            {
                expanded = Unwrap(input, 0, input.Length, token);
                Stream source = expanded ?? input;
                entries = Index(source, 0, source.Length, token);
            }
            catch
            {
                expanded?.Dispose();
                input.Dispose();
                throw;
            }
        }

        internal (PgdRaster Raster, int X, int Y) ReadPicture(string name, CancellationToken token)
        {
            var entry = entries.Find(candidate => candidate.Name.Equals(name, StringComparison.Ordinal))
                ?? throw Bad("DREF 中指定的图层不存在。");
            if (entry.Length > MaxDataLength) throw Bad("DREF 引用的图层超过处理上限。");
            byte[] pixels = ReadRange(expanded ?? input, entry.Offset, entry.Length);
            var decoded = Decode(entry, pixels, token);
            PgdRaster image = ReadDrefPayload(decoded.Body, decoded.Name, token);
            return (image, entry.Texture ? 0 : entry.X, entry.Texture ? 0 : entry.Y);
        }

        public void Dispose()
        {
            expanded?.Dispose();
            input.Dispose();
        }

        private static PgdRaster ReadDrefPayload(byte[] payload, string name, CancellationToken token)
        {
            string extension = Path.GetExtension(name).ToLowerInvariant();
            string? tag = WrappedPictures.Candidate(payload.AsSpan(0, Math.Min(WrappedPictures.ProbeLength(extension), payload.Length)),
                extension, payload.Length);
            if (tag is null or "DREF") throw Bad("DREF 引用的块没有图像读取器。");
            if (tag == "TLG") return TlgImage.Decode(payload, token);
            var (encoded, output) = WrappedPictures.Restore(payload, tag, extension, token);
            if (output == ".png") return WrappedPictures.DecodePngPixels(encoded, token);
            int width, height;
            if (output == ".jpg") (width, height) = HgJpeg.Dimensions(encoded);
            else if (output == ".bmp" && encoded.Length >= 54)
            {
                width = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(encoded.AsSpan(18));
                height = Math.Abs(System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(encoded.AsSpan(22)));
            }
            else throw Bad("DREF 引用的块不能转换为像素。");
            if (width <= 0 || height <= 0 || (long)width * height > PgdDecoder.MaxPixels)
                throw Bad("DREF 引用的块尺寸无效。");
            return new() { Width=width, Height=height, Bgra=HgJpeg.Decode(encoded, width, height) };
        }
    }
}

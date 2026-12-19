using System.Security.Cryptography;

namespace BlueBox.Core;

internal sealed record PimgRender(byte[] Png, string PixelSha256);
internal sealed record PimgProof(int Width, int Height, int NonTransparentPixels, int OpaquePixels, long Bytes,
    string PixelSha256, string FileSha256);

/// <summary>Composes only an explicitly selected dependency chain. All pixels are straight, top-down BGRA.</summary>
internal static class PsbPimgComposer
{
    // Allow a full uncompressible 32 MP BGRA frame plus codec framing.
    private const int MaxEncodedBytes = 160 << 20;

    internal static PimgRender Render(Stream input, PimgContainer container, PimgPlan plan, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (plan.Error is { } error) throw new InvalidDataException(error);
        CheckSize(container.Width, container.Height);
        if (plan.Stack.Length == 0) throw new InvalidDataException("missing-base");
        var baseLayer = plan.Stack[0];
        if (baseLayer.IsPartial(container.Width, container.Height) ||
            plan.ExplicitStack && (!baseLayer.CoversCanvas(container.Width, container.Height) || baseLayer.Opacity == 0))
            throw new InvalidDataException("partial-layer-without-base");
        var canvas = new PgdRaster
        {
            Width = container.Width, Height = container.Height,
            Bgra = new byte[container.Width * container.Height * 4]
        };
        foreach (var layer in plan.Stack)
        {
            token.ThrowIfCancellationRequested();
            var image = ReadLayer(input, layer, token);
            // Selection is explicit. The editor's Visible flag is retained as metadata; opacity controls blending.
            if (layer.Opacity == 0) continue;
            // ltOpaque covers the source rectangle at layer opacity, even if the texture has an alpha channel.
            bool opaque = layer.Type == "1";
            int right = (int)Math.Min(canvas.Width, (long)layer.Left + image.Width);
            int bottom = (int)Math.Min(canvas.Height, (long)layer.Top + image.Height);
            int left = Math.Max(0, layer.Left), top = Math.Max(0, layer.Top);
            if (right <= left || bottom <= top) throw new InvalidDataException("invalid-geometry");
            for (int y = top; y < bottom; ++y)
            {
                token.ThrowIfCancellationRequested();
                int src = ((y - layer.Top) * image.Width + left - layer.Left) * 4;
                int dst = (y * canvas.Width + left) * 4;
                for (int x = left; x < right; ++x, src += 4, dst += 4)
                {
                    int alpha = opaque ? layer.Opacity : (image.Bgra[src + 3] * layer.Opacity + 127) / 255;
                    if (alpha > 0)
                        MultiLayerPortraitComposer.BlendPixel(canvas.Bgra, dst, image.Bgra, src, alpha);
                }
            }
            // A transparent full-size placeholder plus a small patch would otherwise pass the final nonempty check.
            if (plan.ExplicitStack && ReferenceEquals(layer, baseLayer) && CountPixels(canvas.Bgra, token).NonTransparent == 0)
                throw new InvalidDataException("partial-layer-without-base");
        }
        token.ThrowIfCancellationRequested();
        if (CountPixels(canvas.Bgra, token).NonTransparent == 0) throw new InvalidDataException("empty-canvas");
        return new(PgdPng.Encode(canvas, token), Digest(canvas.Bgra, token));
    }

    // Adoption of a native chain into a CSV stack applies precisely the same base checks as Render.
    internal static void ValidateExplicitBase(Stream input, PimgContainer container, PimgLayer layer,
        CancellationToken token) =>
        Render(input, container, new(layer, [layer], null) { ExplicitStack = true }, token);

    private static PgdRaster ReadLayer(Stream input, PimgLayer layer, CancellationToken token)
    {
        CheckSize(layer.Width, layer.Height);
        if (layer.Opacity is < 0 or > 255) throw new InvalidDataException("invalid-geometry");
        if (layer.Resource is not { } resource || resource.Length is <= 0 or > MaxEncodedBytes ||
            resource.Offset < 0 || resource.Offset > input.Length - resource.Length)
            throw new InvalidDataException("missing-resource");
        input.Position = resource.Offset;
        byte[] bytes = ReadBytes(input, resource.Length, token);
        PgdRaster raster;
        try
        {
            raster = resource.Format switch
            {
                "TLG" => TlgImage.Decode(bytes, token),
                "PNG" => PsbPimgRaster.Png(bytes, token),
                "BMP" => PsbPimgRaster.Bitmap(bytes, token),
                "WEBP" => PsbPimgWebp.Decode(bytes, token),
                _ => throw new InvalidDataException()
            };
        }
        catch (Exception ex) when (IsCodecError(ex)) { throw new InvalidDataException("decode-failed", ex); }
        if (layer.Width != raster.Width || layer.Height != raster.Height)
            throw new InvalidDataException("invalid-geometry");
        return raster;
    }

    private static bool IsCodecError(Exception error) =>
        error is IOException or InvalidDataException or OverflowException or ArgumentException or IndexOutOfRangeException or NotSupportedException;

    internal static PimgProof Reopen(string actualPath, int width, int height, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        CheckSize(width, height);
        using var file = File.OpenRead(actualPath);
        if (file.Length is < 45 or > MaxEncodedBytes) throw new InvalidDataException("decode-failed");
        byte[] png = ReadBytes(file, (int)file.Length, token);
        PgdRaster raster;
        try { raster = PsbPimgRaster.Png(png, token); }
        catch (Exception e) when (IsCodecError(e)) { throw new InvalidDataException("decode-failed", e); }
        if (raster.Width != width || raster.Height != height) throw new InvalidDataException("invalid-geometry");
        var (visible, opaque) = CountPixels(raster.Bgra, token);
        if (visible == 0) throw new InvalidDataException("empty-canvas");
        return new(width, height, visible, opaque, file.Length, Digest(raster.Bgra, token), Digest(png, token));
    }

    private static void CheckSize(int width, int height)
    {
        if (width is < 1 or > 32768 || height is < 1 or > 32768 || (long)width * height > PgdDecoder.MaxPixels)
            throw new InvalidDataException("invalid-geometry");
    }

    private static (int NonTransparent, int Opaque) CountPixels(byte[] pixels, CancellationToken token)
    {
        int visible = 0, opaque = 0;
        for (int i = 3; i < pixels.Length; i += 4)
        {
            if ((i & 65535) == 3) token.ThrowIfCancellationRequested();
            if (pixels[i] > 0) visible++;
            if (pixels[i] == 255) opaque++;
        }
        return (visible, opaque);
    }

    private static byte[] ReadBytes(Stream input, int length, CancellationToken token)
    {
        byte[] data = GC.AllocateUninitializedArray<byte>(length);
        for (int offset = 0; offset < length; offset += 65536)
        {
            token.ThrowIfCancellationRequested();
            input.ReadExactly(data.AsSpan(offset, Math.Min(65536, length - offset)));
        }
        return data;
    }

    private static string Digest(byte[] bytes, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int offset = 0; offset < bytes.Length; offset += 65536)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(bytes.AsSpan(offset, Math.Min(65536, bytes.Length - offset)));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}

using System.Buffers.Binary;
using System.Globalization;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private const int ConsoleLayWidth = 1920, ConsoleLayHeight = 1080, ConsoleLayTileSize = 32;
    private sealed record ConsoleLayTile(int X, int Y, int SourceX, int SourceY);
    private sealed record ConsoleLayLayer(uint Id, int Start, int Count);

    private sealed record ConsoleLayArchive(string Atlas, int Width, int Height, ConsoleLayTile[] Tiles,
        ConsoleLayLayer[] Layers, Dictionary<uint, ConsoleLayLayer> ById)
    {
        internal byte[]? Pixels { get; set; }
    }

    private static void ReadMagesLay(DirectoryReader reader)
    {
        const int headerSize = 8, layerSize = 12, tileSize = 16;
        int layersCount = Count(reader.Dword(0)), tileCount = Count(reader.Dword(4));
        Check(layersCount <= 4096);
        byte[] directory = reader.Read(headerSize, layerSize * layersCount + tileSize * tileCount);
        string atlas = ConsoleAtlasPath(reader.PathName);
        ProjectOrganizer.CheckPath(reader.Root, atlas);
        var (atlasWidth, atlasHeight) = ReadConsoleAtlasHeader(atlas);
        var tiles = new ConsoleLayTile[tileCount];
        int start = layersCount * layerSize;
        for (int i = 0; i < tiles.Length; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = directory.AsSpan(start + tileSize * i, tileSize);
            float x = BinaryPrimitives.ReadSingleLittleEndian(row) + 1,
                y = BinaryPrimitives.ReadSingleLittleEndian(row[4..]) + 1;
            float sx = BinaryPrimitives.ReadSingleLittleEndian(row[8..]) - 1,
                sy = BinaryPrimitives.ReadSingleLittleEndian(row[12..]) - 1;
            Check(float.IsFinite(x) && float.IsFinite(y) && x == MathF.Truncate(x) && y == MathF.Truncate(y) &&
                x is >= -1000000 and <= 1000000 && y is >= -1000000 and <= 1000000 &&
                sx >= 0 && sx <= atlasWidth - ConsoleLayTileSize && sy >= 0 && sy <= atlasHeight - ConsoleLayTileSize);
            tiles[i] = new((int)x + ConsoleLayWidth / 2, (int)y + ConsoleLayHeight / 2, (int)sx, (int)sy);
        }

        string stem = reader.Stem.TrimEnd('_');
        var layers = new ConsoleLayLayer[layersCount];
        var byId = new Dictionary<uint, ConsoleLayLayer>();
        for (int i = 0; i < layers.Length; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = directory.AsSpan(layerSize * i, layerSize);
            uint id = U32(row), first = U32(row[4..]), length = U32(row[8..]);
            Check(first <= tileCount && length <= tileCount - first);
            var layer = new ConsoleLayLayer(id, (int)first, (int)length);
            layers[i] = layer;
            byId[id] = layer;
            reader.Add(stem + "#" + id.ToString("X8", CultureInfo.InvariantCulture), 0, 0);
        }
        reader.ConsoleLay = new(atlas, atlasWidth, atlasHeight, tiles, layers, byId);
    }

    private static (int Width, int Height) ReadConsoleAtlasHeader(string path)
    {
        using var input = File.OpenRead(path);
        Span<byte> header = stackalloc byte[24];
        Check(input.Length is >= 24 and <= LegacyCompression.MaxOutput);
        input.ReadExactly(header);
        Check(header.StartsWith(new byte[] {137, 80, 78, 71, 13, 10, 26, 10}) && U32Be(header[8..]) == 13 &&
            header[12..16].SequenceEqual("IHDR"u8));
        int width = checked((int)U32Be(header[16..])), height = checked((int)U32Be(header[20..]));
        CheckConsolePixels(width, height);
        return (width, height);
    }

    private static PgdRaster RenderConsoleLay(ConsoleLayArchive archive, int index, CancellationToken token)
    {
        if (archive.Pixels == null)
        {
            using var input = File.OpenRead(archive.Atlas);
            Check(input.Length is >= 24 and <= LegacyCompression.MaxOutput);
            byte[] encoded = new byte[(int)input.Length];
            input.ReadExactly(encoded);
            archive.Pixels = HgJpeg.Decode(encoded, archive.Width, archive.Height);
        }
        byte[] canvas = new byte[ConsoleLayWidth * ConsoleLayHeight * 4];
        var frame = archive.Layers[index];
        if (frame.Id != 1 && archive.ById.TryGetValue(1, out var basis)) Draw(basis);
        if ((frame.Id >> 28) == 4)
        {
            uint face = 0x20000000 | ((frame.Id >> 8) & 15);
            if (archive.ById.TryGetValue(face, out var expression) || archive.ById.TryGetValue(face - 1, out expression))
                Draw(expression);
        }
        Draw(frame);
        UnpremultiplyConsoleLay(canvas, token);
        return new() { Width = ConsoleLayWidth, Height = ConsoleLayHeight, Bgra = canvas };

        void Draw(ConsoleLayLayer layer)
        {
            byte[] pixels = archive.Pixels!;
            for (int i = layer.Start; i < layer.Start + layer.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var tile = archive.Tiles[i];
                int firstX = Math.Max(0, -tile.X), endX = Math.Min(ConsoleLayTileSize, ConsoleLayWidth - tile.X);
                int firstY = Math.Max(0, -tile.Y), endY = Math.Min(ConsoleLayTileSize, ConsoleLayHeight - tile.Y);
                for (int y = firstY; y < endY; y++)
                {
                    int src = 4 * ((tile.SourceY + y) * archive.Width + tile.SourceX + firstX);
                    int dst = 4 * ((tile.Y + y) * ConsoleLayWidth + tile.X + firstX);
                    for (int x = firstX; x < endX; x++, src += 4, dst += 4)
                    {
                        int alpha = pixels[src + 3];
                        if (alpha == 0) continue;
                        if (alpha == 255)
                        {
                            pixels.AsSpan(src, 4).CopyTo(canvas.AsSpan(dst, 4));
                            continue;
                        }
                        int remain = 255 - alpha;
                        for (int channel = 0; channel < 3; channel++)
                            canvas[dst + channel] = (byte)((pixels[src + channel] * alpha + canvas[dst + channel] * remain + 127) / 255);
                        canvas[dst + 3] = (byte)(alpha + (canvas[dst + 3] * remain + 127) / 255);
                    }
                }
            }
        }
    }

    private static void UnpremultiplyConsoleLay(Span<byte> pixels, CancellationToken token)
    {
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            int alpha = pixels[i + 3];
            if (alpha is 0 or 255) continue;
            for (int channel = 0; channel < 3; channel++)
                pixels[i + channel] = (byte)Math.Min(255, (pixels[i + channel] * 255 + alpha / 2) / alpha);
        }
    }

    private static int CheckConsolePixels(int width, int height)
    {
        Check(width > 0 && height > 0 && (long)width * height <= 16 * 1024 * 1024);
        return width * height;
    }

    private static void ReadHunexMzp(DirectoryReader reader)
    {
        const int recordSize = 8;
        int count = Count(reader.Word(6));
        Check(count is >= 2 and <= short.MaxValue);
        var directory = reader.Read(recordSize, recordSize * count);
        long payloadStart = recordSize + directory.Length;
        byte[]? metadata = null;
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = directory.AsSpan(recordSize * i, recordSize);
            long position = payloadStart + 0x800L * U16(row) + U16(row[2..]);
            int high = U16(row[4..]);
            long length = (high - 1L) / 32 * 65536 + U16(row[6..]);
            Check(high > 0 && length > 0 && position <= reader.Length && length <= reader.Length - position);
            if (i == 0)
            {
                Check(length >= 16);
                var header = reader.Read(position, 16);
                int depth = HunexMzpDepth(U16(header.AsSpan(12)), header[14]);
                CheckConsolePixels(U16(header.AsSpan(4)), U16(header.AsSpan(6)));
                int paletteBytes = depth <= 8 ? 4 * (1 << depth) : 0;
                Check(length >= 16 + paletteBytes);
                metadata = paletteBytes == 0 ? header : reader.Read(position, 16 + paletteBytes);
                continue;
            }
            reader.Add(AssetOrdinal(reader.Stem, i, 3), position, length, mask: metadata, role: "image");
        }
    }

    private static int HunexMzpDepth(int mode, int depth) => (mode, depth) switch
    {
        (1, _) when (depth & 15) == 0 => 4,
        (1, _) when (depth & 15) == 1 => 8,
        (8, 0x14) => 24,
        (0xb, 0x14) or (0xc, 0x11) => 32,
        _ => throw new InvalidDataException("MZP 图块位深和类型不匹配")
    };

    private static PgdRaster RestoreHunexMzp(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> metadata, CancellationToken token)
    {
        if (payload.StartsWith("MZX0"u8)) payload = RestoreHunexMzx(payload, token);
        int mode = U16(metadata[12..]), depthField = metadata[14];
        int width = U16(metadata[4..]), height = U16(metadata[6..]);
        if (mode == 0xc)
        {
            Check(payload.Length >= 32 && payload.StartsWith("HEP\0"u8));
            width = checked((int)U32(payload[20..]));
            height = checked((int)U32(payload[24..]));
            int count = CheckConsolePixels(width, height);
            Check(payload.Length >= 32 + count + 1024);
            return HunexPaletteRaster(width, height, 8, false, payload.Slice(32, count), payload[(32 + count)..], token);
        }
        int pixels = CheckConsolePixels(width, height);
        int depth = HunexMzpDepth(mode, depthField);
        if (depth <= 8)
        {
            Check(payload.Length >= (depth == 4 ? (pixels + 1) / 2 : pixels));
            return HunexPaletteRaster(width, height, depth, depthField is 0x11 or 0x91, payload, metadata[16..], token);
        }

        Check(payload.Length >= (depth == 32 ? 4 : 3) * pixels);
        byte[] bgra = new byte[pixels * 4];
        for (int i = 0; i < pixels; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            int rgb565 = U16(payload[(i * 2)..]), low = payload[2 * pixels + i], at = 4 * i;
            bgra[at] = (byte)((rgb565 & 31) << 3 | (low & 7));
            bgra[at + 1] = (byte)((rgb565 >> 3 & 252) | (low >> 3 & 3));
            bgra[at + 2] = (byte)((rgb565 >> 8 & 248) | (low >> 5));
            bgra[at + 3] = depth == 32 ? payload[3 * pixels + i] : (byte)255;
        }
        return new() { Width = width, Height = height, Bgra = bgra };
    }

    private static PgdRaster HunexPaletteRaster(int width, int height, int depth, bool swapBanks, ReadOnlySpan<byte> indices,
        ReadOnlySpan<byte> palette, CancellationToken token)
    {
        byte[] output = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            int index = depth == 4 ? (indices[i / 2] >> ((i & 1) * 4) & 15) : indices[i];
            if (swapBanks && (index & 24) is 8 or 16) index ^= 24;
            int p = 4 * index, dst = 4 * i, alpha = palette[p + 3];
            output[dst] = palette[p + 2];
            output[dst + 1] = palette[p + 1];
            output[dst + 2] = palette[p];
            output[dst + 3] = alpha >= 128 ? (byte)255 : (byte)((alpha << 1) | (alpha >> 6));
        }
        return new() { Width = width, Height = height, Bgra = output };
    }

    private static byte[] RestoreHunexMzx(ReadOnlySpan<byte> source, CancellationToken token)
    {
        Check(source.Length >= 8);
        int size = OutputLength(U32(source[4..]));
        byte[] output = new byte[size], ring = new byte[128];
        int at = 8, written = 0, ringAt = 0, remaining = 0;
        while (written < size)
        {
            token.ThrowIfCancellationRequested();
            Check(at < source.Length);
            if (remaining <= 0) remaining = 0x1000;
            int command = source[at++], words = (command >> 2) + 1, length = 2 * words;
            int bytes = Math.Min(length, size - written);
            switch (command & 3)
            {
                case 0:
                    if (remaining == 0x1000) written += bytes;
                    else
                    {
                        Check(written >= 2);
                        for (int i = 0; i < bytes; i++, written++) output[written] = output[written - 2];
                    }
                    break;
                case 1:
                    Check(at < source.Length);
                    int distance = 2 * (source[at++] + 1);
                    Check(distance <= written);
                    for (int i = 0; i < bytes; i++, written++) output[written] = output[written - distance];
                    break;
                case 2:
                    int ringIndex = 2 * (words - 1);
                    output[written++] = ring[ringIndex];
                    if (written < size) output[written++] = ring[ringIndex + 1];
                    words = 1;
                    break;
                case 3:
                    Check(length <= source.Length - at);
                    source.Slice(at, bytes).CopyTo(output.AsSpan(written));
                    written += bytes;
                    for (int i = 0; i < length; i++) ring[ringAt++ & 127] = source[at++];
                    break;
            }
            remaining -= words;
        }
        return output;
    }

    private static IEnumerable<ResourceSlice> ReadConsoleLayerPayloads(DirectoryReader reader, string key,
        CancellationToken token, Action<string, string, string>? reject)
    {
        bool atlas = key == "LAY/MAGES";
        for (int i = 0; i < reader.Rows.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = reader.Rows[i];
            PgdRaster picture;
            byte[] png;
            try
            {
                picture = atlas ? RenderConsoleLay(reader.ConsoleLay!, i, token) : RestoreHunexMzp(
                    reader.Read(row.Offset, checked((int)row.Length), LegacyCompression.MaxOutput), row.Buffer!, token);
                png = PgdPng.Encode(picture, token);
            }
            catch (Exception e) when (e is InvalidDataException or IOException or OverflowException)
            {
                reject?.Invoke(reader.PathName, row.Name, e.Message);
                continue;
            }
            string name = atlas ? row.Name + ".png" : row.Name;
            yield return new(reader.PathName, name, row.Offset, row.Length, atlas ? png : null, key)
            {
                ArchiveIndex = i, OriginalName = row.Name, Role = "image", FrameInfo = key,
                W = picture.Width, H = picture.Height, PreviewPng = atlas ? null : png
            };
        }
    }
}

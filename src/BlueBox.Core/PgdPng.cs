using System.Buffers.Binary;
using System.IO.Compression;

namespace BlueBox.Core;

public static class PgdPng
{
    private static readonly uint[] CrcTable = CreateCrcTable();
    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            var crc = i;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            table[i] = crc;
        }
        return table;
    }
    public static byte[] Encode(PgdRaster raster, CancellationToken token = default) =>
        Encode(raster, PgdDecoder.MaxPixels, bottomUp: false, token);

    internal static byte[] Encode(PgdRaster raster, int maxPixels, bool bottomUp, CancellationToken token)
    {
        int stride = checked(raster.Width * 4);
        if (raster.Width < 1 || raster.Height < 1 || (long)raster.Width * raster.Height > maxPixels ||
            raster.Bgra.Length != (long)stride * raster.Height) throw new InvalidDataException("PNG 输入像素尺寸不符。");
        using var packed = new MemoryStream();
        using (var zip = new ZLibStream(packed, CompressionLevel.Fastest, true))
        {
            var row = new byte[stride + 1]; row[0] = 1;
            for (var y = 0; y < raster.Height; y++)
            {
                token.ThrowIfCancellationRequested(); var source = (bottomUp ? raster.Height - 1 - y : y) * stride;
                for (var at = 0; at < stride; at++)
                {
                    var channel = at & 3; var bgrChannel = channel == 0 ? 2 : channel == 2 ? 0 : channel;
                    var value = raster.Bgra[source + (at & ~3) + bgrChannel];
                    var previous = at < 4 ? 0 : raster.Bgra[source + (at & ~3) - 4 + bgrChannel];
                    row[at + 1] = unchecked((byte)(value - previous));
                }
                zip.Write(row);
            }
        }
        using var png = new MemoryStream(); png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var ihdr = new byte[13]; BinaryPrimitives.WriteInt32BigEndian(ihdr, raster.Width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), raster.Height); ihdr[8] = 8; ihdr[9] = 6;
        Chunk(png, "IHDR"u8, ihdr); Chunk(png, "IDAT"u8, packed.GetBuffer().AsSpan(0, (int)packed.Length));
        Chunk(png, "IEND"u8, []); return png.ToArray();
    }
    internal static void Chunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> content)
    {
        Span<byte> word = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(word, content.Length);
        output.Write(word); output.Write(type); output.Write(content);
        uint crc = uint.MaxValue;
        foreach (var b in type) crc = CrcTable[(crc ^ b) & 255] ^ (crc >> 8);
        foreach (var b in content) crc = CrcTable[(crc ^ b) & 255] ^ (crc >> 8);
        BinaryPrimitives.WriteUInt32BigEndian(word, crc ^ uint.MaxValue); output.Write(word);
    }
}

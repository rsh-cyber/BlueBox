using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using BlueBox.Core;

internal static class LiveMakerImageTests
{
    private const int PaletteOffset = 11 + 40 + 4 + 13 + 16;

    internal static void Run(Action<string, Action> test)
    {
        test("LiveMaker GAL 8 位 zlib 索引行与独立透明度", () =>
        {
            var input = IndexedGal(0, 0, 0,
                Compressed([1, 254, 255, 129, 254, 1, 255, 249]),
                Compressed([13, 97, 201, 123, 223, 247, 159, 234]));
            CheckPixels(input,
            [
                17, 53, 91, 13, 247, 111, 31, 97, 9, 173, 235, 201,
                247, 111, 31, 223, 17, 53, 91, 247, 9, 173, 235, 159
            ]);
        });

        test("LiveMaker GAL 8 位边缘图块与同层像素回引", () =>
        {
            using var blocks = new MemoryStream();
            using var writer = new BinaryWriter(blocks);
            writer.Write(-1); writer.Write(0);
            writer.Write(-1); writer.Write(0);
            writer.Write(-2); writer.Write(0);
            writer.Write(-1); writer.Write(0);
            writer.Write(new byte[] { 1, 254, 255, 254 });

            var input = IndexedGal(1, 2, 1, blocks.ToArray(), []);
            CheckPixels(input,
            [
                17, 53, 91, 255, 247, 111, 31, 255, 9, 173, 235, 255,
                17, 53, 91, 255, 247, 111, 31, 255, 247, 111, 31, 255
            ]);
        });

        test("LiveMaker GAL 拒绝不完整的二进制调色板", () =>
        {
            var input = IndexedGal(1, 0, 0, [1, 1, 1, 0, 1, 1, 1, 0], []);
            var truncated = input[..(PaletteOffset + 4 * 256 - 1)];
            try { WrappedPictures.Restore(truncated, "GAL", ".gal", CancellationToken.None); }
            catch (InvalidDataException) { return; }
            throw new Exception("调色板尚未读齐却生成了预览。");
        });
    }

    private static void CheckPixels(byte[] input, ReadOnlySpan<byte> expected)
    {
        string? tag = WrappedPictures.Candidate(input, ".asset", input.Length);
        if (tag != "GAL") throw new Exception("GAL 载荷未按签名识别。");
        var image = WrappedPictures.Restore(input, tag, ".asset", CancellationToken.None);
        if (image.Ext != ".png") throw new Exception("GAL 未生成 PNG。");
        var raster = WrappedPictures.DecodePngPixels(image.Body, CancellationToken.None);
        if (raster.Width != 3 || raster.Height != 2 || !raster.Bgra.AsSpan().SequenceEqual(expected))
            throw new Exception("GAL 解码像素与构造样本不符。");
    }

    internal static byte[] IndexedGal(int compression, int blockWidth, int blockHeight, byte[] colors, byte[] alpha)
    {
        var header = new byte[40];
        BinaryPrimitives.WriteInt32LittleEndian(header, 105);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), 3);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), 2);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), 8);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), 1);
        header[22] = (byte)compression;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(28), blockWidth);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(32), blockHeight);

        Span<byte> palette = new byte[4 * 256];
        new byte[] { 17, 53, 91, 125 }.CopyTo(palette[(4 * 1)..]);
        new byte[] { 247, 111, 31, 172 }.CopyTo(palette[(4 * 254)..]);
        new byte[] { 9, 173, 235, 66 }.CopyTo(palette[(4 * 255)..]);

        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write("Gale105"u8);
        writer.Write(header.Length);
        writer.Write(header);
        writer.Write(0); // Frame name length.
        writer.Write(new byte[13]);
        writer.Write(1); // First frame has one layer.
        writer.Write(3);
        writer.Write(2);
        writer.Write(8);
        writer.Write(palette);
        writer.Write(0); // Left.
        writer.Write(0); // Top.
        writer.Write(true);
        writer.Write(-1);
        writer.Write(255);
        writer.Write(alpha.Length != 0);
        writer.Write(0); // Layer name length.
        writer.Write(colors.Length);
        writer.Write(colors);
        writer.Write(alpha.Length);
        writer.Write(alpha);
        return output.ToArray();
    }

    private static byte[] Compressed(byte[] source)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionMode.Compress, true)) zlib.Write(source);
        return output.ToArray();
    }
}

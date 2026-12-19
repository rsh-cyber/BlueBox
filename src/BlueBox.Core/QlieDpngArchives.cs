using System.Buffers.Binary;
using System.Text.Json;

namespace BlueBox.Core;

// Format layout follows GARbro2 DpngArchiveOpener (MIT). See Licenses/garbro2.txt.
internal static partial class LegacyArchives
{
    private sealed record DpngTile(int Index, string Name, int PosX, int PosY, int Width, int Height);

    private static void ReadDpngArchive(DirectoryReader reader)
    {
        var header = reader.Read(0, 20);
        Check(At(header, "DPNG"u8));
        int count = Count(U32(header.AsSpan(8)));
        uint width = U32(header.AsSpan(12)), height = U32(header.AsSpan(16));
        Check(width is > 0 and <= 16000 && height is > 0 and <= 16000 && 20 + 28L * count <= reader.Length);
        var tiles = new List<DpngTile>();
        long position = 20;
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var tile = reader.Read(position, 28);
            position += tile.Length;
            int x = Signed(U32(tile)), y = Signed(U32(tile.AsSpan(4)));
            int w = Signed(U32(tile.AsSpan(8))), h = Signed(U32(tile.AsSpan(12)));
            long length = U32(tile.AsSpan(16));
            if (length == 0) continue;
            Check(x >= 0 && y >= 0 && w > 0 && h > 0 && (long)x + w <= width && (long)y + h <= height &&
                (long)w * h <= LegacyPictures.MaxPixels && length is >= 45 and <= LegacyPictures.MaxBytes &&
                length <= reader.Length - position);
            var png = reader.Read(position, 33);
            Check(WrappedPictures.HasPngHeader(png, length) &&
                BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)) == w && BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)) == h &&
                reader.Read(position + length - 12, 12).AsSpan().SequenceEqual(new byte[] { 0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130 }));
            string name = $"tile_{i:D4}_{x}_{y}";
            reader.Add(name + ".png", position, length, frame: new(x, y, w, h, 4), role: "image");
            tiles.Add(new(i, name, x, y, w, h));
            position += length;
        }
        Check(tiles.Count > 0 && position == reader.Length);
        reader.Memory(".dpngmetadata", JsonSerializer.SerializeToUtf8Bytes(new { CanvasWidth = width, CanvasHeight = height, Entries = tiles }));
    }
}

namespace BlueBox.Core;

internal static partial class DiscImageToc
{
    // DiscJuggler 2/3 store an absolute offset, 3.5 stores a distance from EOF.
    // Version and record layout references: Flycast core/deps/chdpsr/cdipsr.cpp
    // and libMirage image-cdi (variable index and CD-Text arrays).
    private static List<TrackInfo> Cdi(FileStream file, string path, CancellationToken token)
    {
        byte[] footer = At(file, file.Length - 8, 8);
        uint version = U32(footer, 0);
        Require(version is 0x80000004 or 0x80000005 or 0x80000006);
        long toc = U32(footer, 4);
        if (version == 0x80000006) toc = file.Length - toc;
        long end = file.Length - 8;
        Require(toc > 0 && toc < end && end - toc <= 16 * 1024 * 1024);
        file.Position = toc;
        using var reader = new BinaryReader(file, System.Text.Encoding.UTF8, leaveOpen: true);
        int sessions = reader.ReadUInt16();
        Require(sessions is > 0 and <= 99);
        var result = new List<TrackInfo>();
        long offset = 0;
        ReadOnlySpan<byte> mark = [0, 0, 1, 0, 0, 0, 255, 255, 255, 255];
        Span<byte> actual = stackalloc byte[10];
        for (int session = 1; session <= sessions; session++)
        {
            int count = reader.ReadUInt16();
            Require(count > 0 && count + result.Count <= 99);
            for (int n = 0; n < count; n++)
            {
                token.ThrowIfCancellationRequested();
                if (reader.ReadUInt32() != 0) Skip(8);
                for (int copy = 0; copy < 2; copy++)
                {
                    file.ReadExactly(actual);
                    Require(actual.SequenceEqual(mark));
                }
                Skip(4);
                Skip(reader.ReadByte() + 19);
                if (reader.ReadUInt32() == 0x80000000) Skip(8);
                int indices = reader.ReadUInt16();
                Require(indices is >= 2 and <= 100);
                long pregap = reader.ReadUInt32();
                long sectors = 0;
                for (int index = 1; index < indices; index++) sectors += reader.ReadUInt32();

                uint texts = reader.ReadUInt32();
                Require(texts <= 99);
                for (int block = 0; block < texts; block++)
                    for (int field = 0; field < 18; field++) Skip(reader.ReadByte());
                Skip(2);
                uint mode = reader.ReadUInt32();
                Require(mode <= 2);
                Skip(12);
                long lba = reader.ReadUInt32();
                long total = reader.ReadUInt32();
                Require(sectors > 0 && pregap + sectors <= total);
                Skip(16);
                int size = reader.ReadUInt32() switch
                {
                    0 => 2048,
                    1 => 2336,
                    2 => 2352,
                    3 => 2368, // Raw with 16 bytes of P/Q subchannel
                    4 => 2448,
                    _ => throw new InvalidDataException("Unknown DiscJuggler sector type.")
                };
                Skip(29);
                if (version != 0x80000004)
                {
                    Skip(5);
                    if (reader.ReadUInt32() == uint.MaxValue) Skip(78);
                }
                Require(total <= (toc - offset) / size);
                result.Add(new(result.Count + 1, path, offset + pregap * size, sectors,
                    SimpleMode(mode, size), size, Session: session, StartLba: lba));
                offset += total * size;
            }
            Skip(version == 0x80000004 ? 12 : 13);
        }
        return result;

        void Skip(int bytes)
        {
            Require(file.Position <= end - bytes);
            file.Position += bytes;
        }
    }
}

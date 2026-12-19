using System.Text;

namespace BlueBox.Core;

// Layout and built-in schemes follow GARbro2 SpriteArcDAT (MIT). See Licenses/garbro2.txt.
internal static partial class LegacyArchives
{
    private const string NekoSpriteTag = "NEKO/SPR";
    private const int NekoSpriteHeaderSize = 1024;

    private sealed record NekoSpriteProfile(int CountAt, uint InitialMultiplier, uint InitialAdd, int InitialShift,
        uint RoundAdd, uint RoundMask, int RoundShift, int FirstPeriod, byte Addition, int SecondPeriod, byte FinalXor);

    private static readonly NekoSpriteProfile AokanaSprite = new(16, 0x1cdf, 0xa74c, 17, 56, 0xef, 1, 253, 3, 89, 153);
    private static readonly NekoSpriteProfile Extra2Sprite = new(12, 0x131c, 0xa740, 7, 156, 0xce, 3, 179, 3, 89, 119);
    private static readonly NekoSpriteProfile KoiChocoSprite = new(12, 0x1704, 0xa140, 7, 341, 0xdc, 2, 235, 31, 87, 165);

    internal static string NekoSpriteAppInfo(string dataPath) =>
        SafeFiles.Child(Path.GetDirectoryName(dataPath)!, "app.info");

    private static void ReadNekoSpriteDat(DirectoryReader reader)
    {
        string infoPath = NekoSpriteAppInfo(reader.PathName);
        using var infoStream = reader.OpenCompanion(infoPath);
        Check(infoStream.Length is > 0 and <= 64 * 1024);
        using var info = new StreamReader(infoStream, Utf8, detectEncodingFromByteOrderMarks: true);
        Check(!string.IsNullOrWhiteSpace(info.ReadLine()));
        var profile = info.ReadLine()?.Trim() switch
        {
            "Aokana" or "AokanaEXTRA1" => AokanaSprite,
            "AokanaEXTRA2" => Extra2Sprite,
            "KoiChoco" => KoiChocoSprite,
            _ => throw new InvalidDataException("Unknown NekoNyan Sprite app.info profile.")
        };

        byte[] header = reader.Read(0, NekoSpriteHeaderSize);
        // The index and name seeds are also slots in the count array.
        long count = 0;
        for (int at = profile.CountAt; at < NekoSpriteHeaderSize - 4; at += 4)
            count += Signed(U32(header.AsSpan(at)));
        int rowCount = Count(count);
        const int rowSize = 16;
        int nameStart = NekoSpriteHeaderSize + rowSize * rowCount;
        byte[] index = reader.Read(NekoSpriteHeaderSize, rowSize * rowCount);
        TransformNekoSprite(index, NekoSpriteTable(U32(header.AsSpan(0xd4)), profile), profile, 0, reader.Cancellation);
        uint dataStart = U32(index.AsSpan(12));
        long namesLength = (long)dataStart - nameStart;
        Check(namesLength is > 0 and <= 16 * 1024 * 1024 && namesLength <= reader.Length - nameStart);
        byte[] names = reader.Read(nameStart, (int)namesLength);
        TransformNekoSprite(names, NekoSpriteTable(U32(header.AsSpan(0x5c)), profile), profile, 0, reader.Cancellation);
        var uniquePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < rowCount; i++)
        {
            var row = index.AsSpan(i * rowSize, rowSize);
            int nameAt = Signed(U32(row[4..]));
            uint size = U32(row), offset = U32(row[12..]);
            Check(nameAt >= 0 && nameAt < names.Length && offset >= dataStart && offset <= reader.Length - size);
            var nameBytes = names.AsSpan(nameAt, Math.Min(1025, names.Length - nameAt));
            int end = nameBytes.IndexOf((byte)0);
            Check(end > 0);
            foreach (byte value in nameBytes[..end]) Check(value is >= 0x20 and <= 0x7e);
            string name = CatalogArchives.SafeName(Encoding.ASCII.GetString(nameBytes[..end]));
            Check(uniquePaths.Add(name));
            reader.Add(name, offset, size, expanded: Signed(U32(row[8..])));
        }
        reader.NekoSpriteCrypto = profile;
        reader.RequiredSourcePaths = [infoPath];
    }

    private static byte[] NekoSpriteTable(uint seed, NekoSpriteProfile profile)
    {
        var table = new byte[256];
        unchecked
        {
            uint state = seed * profile.InitialMultiplier + profile.InitialAdd;
            uint step = (state << profile.InitialShift) ^ state;
            for (int i = 0; i < table.Length; i++)
            {
                state = state - seed + step;
                step = state + profile.RoundAdd;
                state *= step & profile.RoundMask;
                table[i] = (byte)state;
                state >>= profile.RoundShift;
            }
        }
        return table;
    }

    private static void TransformNekoSprite(Span<byte> bytes, byte[] table, NekoSpriteProfile profile, long position,
        CancellationToken token)
    {
        for (int i = 0; i < bytes.Length; i++, position++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            int value = bytes[i] ^ table[(int)(position % profile.FirstPeriod)];
            value += profile.Addition + table[(int)(position % profile.SecondPeriod)];
            bytes[i] = unchecked((byte)(value ^ profile.FinalXor));
        }
    }

    private static IEnumerable<ResourceSlice> ReadNekoSpriteMembers(DirectoryReader reader, CancellationToken token)
    {
        var profile = reader.NekoSpriteCrypto!;
        string path = reader.PathName, root = reader.Root;
        for (int i = 0; i < reader.Rows.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var entry = reader.Rows[i];
            uint seed = unchecked((uint)entry.Expanded);
            yield return new(path, entry.Name, entry.Offset, entry.Length, Decoder: NekoSpriteTag)
            {
                ArchiveIndex = i,
                OriginalName = entry.Name,
                RequiredSourcePaths = reader.RequiredSourcePaths,
                OpenPayload = () =>
                {
                    ProjectOrganizer.CheckPath(root, path);
                    return new NekoSpriteStream(path, entry.Offset, entry.Length, seed, profile, token);
                }
            };
        }
    }

    private sealed class NekoSpriteStream : Stream
    {
        private readonly FileStream input;
        private readonly byte[] table;
        private readonly NekoSpriteProfile profile;
        private readonly CancellationToken token;
        private readonly long length;
        private long position;

        internal NekoSpriteStream(string path, long offset, long length, uint seed, NekoSpriteProfile profile, CancellationToken token)
        {
            this.profile = profile;
            this.token = token;
            this.length = length;
            table = NekoSpriteTable(seed, profile);
            input = File.OpenRead(path);
            if (offset < 0 || offset > input.Length - length)
            {
                input.Dispose();
                throw new InvalidDataException("NekoNyan Sprite DAT payload range changed.");
            }
            input.Position = offset;
        }

        public override bool CanRead => input.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            int read = input.Read(buffer[..(int)Math.Min(buffer.Length, length - position)]);
            TransformNekoSprite(buffer[..read], table, profile, position, token);
            position += read;
            return read;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) input.Dispose();
            base.Dispose(disposing);
        }
    }
}

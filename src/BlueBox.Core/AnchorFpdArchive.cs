using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private const int AnchorKeyBytes = 65536, AnchorCipherBytes = 4168;
    private static readonly Lazy<byte[]> AnchorFpdProfile = new(() =>
    {
        using var input = typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.AnchorFpdProfile")
            ?? throw new InvalidDataException("缺少 aNCHOR FPD 固定参数");
        Check(input.Length == AnchorKeyBytes + AnchorCipherBytes);
        var bytes = new byte[AnchorKeyBytes + AnchorCipherBytes];
        input.ReadExactly(bytes);
        return bytes;
    });

    private static void ReadAnchorFpd(DirectoryReader reader)
    {
        const int indexAt = 56, recordSize = 32;
        var head = reader.Read(0, indexAt).AsSpan();
        Check(U32Be(head[4..]) == 2);
        int count = Count(BinaryPrimitives.ReadInt64BigEndian(head[8..]));
        long payload = BinaryPrimitives.ReadInt64BigEndian(head[16..]);
        Check(payload > indexAt + recordSize * (long)count && payload <= reader.Length &&
            payload - indexAt <= LegacyCompression.MaxOutput);
        byte[] index = reader.Read(indexAt, (int)(payload - indexAt), LegacyCompression.MaxOutput);
        DecodeAnchorKey(index, reader.Cancellation);
        byte[] names = LegacyCompression.Inflate(index.AsSpan(recordSize * count), reader.Cancellation);
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = index.AsSpan(recordSize * i, recordSize);
            long nameAt = BinaryPrimitives.ReadInt64BigEndian(row), relative = BinaryPrimitives.ReadInt64BigEndian(row[8..]);
            long length = BinaryPrimitives.ReadInt64BigEndian(row[16..]), expanded = BinaryPrimitives.ReadInt64BigEndian(row[24..]);
            Check(nameAt >= 0 && nameAt < names.Length && relative >= 0 && relative <= reader.Length - payload &&
                expanded is >= 0 and <= LegacyCompression.MaxOutput);
            string name = CString(names.AsSpan((int)nameAt, Math.Min(names.Length - (int)nameAt, 4097)), true, Utf8);
            reader.Add(name, payload + relative, length, Storage.AnchorFpd, (int)expanded);
        }
    }

    private static void DecodeAnchorKey(Span<byte> data, CancellationToken token)
    {
        var key = AnchorFpdProfile.Value.AsSpan(0, AnchorKeyBytes);
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & (AnchorKeyBytes - 1)) == 0) token.ThrowIfCancellationRequested();
            data[i] ^= key[i & (AnchorKeyBytes - 1)];
        }
    }

    private static byte[] RestoreAnchorFpd(byte[] stored, Entry entry, CancellationToken token)
    {
        DecodeAnchorKey(stored, token);
        var data = entry.Expanded > 0 ? LegacyCompression.Inflate(stored, token, entry.Expanded) : stored;
        if (!entry.Name.EndsWith(".epk", StringComparison.Ordinal)) return data;
        Check(data.Length >= 32 && (data.Length & 7) == 0);
        uint length = U32Be(data.AsSpan(data.Length - 32));
        Check(length <= data.Length - 32);
        byte[] key = Utf8.GetBytes(Path.GetFileNameWithoutExtension(entry.Name));
        var cipher = new AnchorEpkCipher(key, AnchorFpdProfile.Value.AsSpan(AnchorKeyBytes));
        cipher.Decode(data.AsSpan(0, ((int)length + 7) & ~7), token);
        return data[..(int)length];
    }

    private sealed class AnchorEpkCipher
    {
        private readonly uint[] words = new uint[286];

        internal AnchorEpkCipher(ReadOnlySpan<byte> key, ReadOnlySpan<byte> context)
        {
            Check(!key.IsEmpty && context.Length == AnchorCipherBytes);
            for (int i = 0; i < 18; i++)
            {
                uint mask = 0;
                for (int j = 0; j < 4; j++) mask = mask << 8 | key[(4 * i + j) % key.Length];
                words[i] = U32Be(context[(4 * i)..]) ^ mask;
            }
            // The Mk2 key expansion uses deliberately overlapping lookup windows.
            for (int bank = 0; bank < 4; bank++)
                for (int i = 0; i < 256; i++)
                    words[18 + 4 * bank + i] = U32Be(context[(4 * (18 + 256 * bank + i))..]);

            uint left = 0, right = 0;
            Expand(0, 18);
            for (int bank = 0; bank < 4; bank++) Expand(18 + 4 * bank, 256);

            void Expand(int start, int length)
            {
                for (int i = start; i < start + length; i += 2)
                {
                    (left, right) = Apply(left, right, 0, 1);
                    words[i] = left;
                    words[i + 1] = right;
                }
            }
        }

        internal void Decode(Span<byte> bytes, CancellationToken token)
        {
            for (int i = 0; i < bytes.Length; i += 8)
            {
                if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
                var (left, right) = Apply(U32Be(bytes[i..]), U32Be(bytes[(i + 4)..]), 17, -1);
                BinaryPrimitives.WriteUInt32BigEndian(bytes[i..], left);
                BinaryPrimitives.WriteUInt32BigEndian(bytes[(i + 4)..], right);
            }
        }

        private (uint Left, uint Right) Apply(uint left, uint right, int start, int step)
        {
            for (int i = 0; i < 16; i++)
            {
                left ^= words[start + i * step];
                int a = (int)(left >> 24), b = (int)(left >> 16 & 255), c = (int)(left >> 8 & 255), d = (int)(left & 255);
                uint mixed = unchecked(words[18 + a] + words[22 + b]) ^ words[26 + c] ^ words[30 + d];
                (left, right) = (right ^ mixed, left);
            }
            return (right ^ words[start + 17 * step], left ^ words[start + 16 * step]);
        }
    }
}

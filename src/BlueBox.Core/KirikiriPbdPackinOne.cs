using System.Buffers.Binary;
using System.Numerics;

namespace BlueBox.Core;

internal static class KirikiriPbdPackinOne
{
    private const int WindowSize = 64 * 1024;
    private const int BlockWords = 16;
    private const int MaxExpansion = 16;

    internal static ReadOnlySpan<byte> Decode(ReadOnlySpan<byte> body, uint seed, ReadOnlySpan<byte> iv,
        ushort mode, CancellationToken token)
    {
        if (mode == 0) return Decompress(body, token);
        if (mode > 6) throw Invalid("加密模式暂不支持。");
        byte[] compressed = body.ToArray();
        ApplyCipher(compressed, seed, iv, mode, token);
        return Decompress(compressed, token);
    }

    private static ReadOnlySpan<byte> Decompress(ReadOnlySpan<byte> source, CancellationToken token)
    {
        const int limit = KirikiriPbdReader.MaxDecodedBytes;
        byte[] output = [];
        int written = 0;
        try
        {
            int position = 0;
            while (position < source.Length)
            {
                token.ThrowIfCancellationRequested();
                if (source.Length - position < 2) throw Invalid("LZ4 分块长度被截断。");
                int compressedSize = BinaryPrimitives.ReadUInt16LittleEndian(source[position..]);
                position += 2;
                if (compressedSize == 0)
                {
                    if (position != source.Length) throw Invalid("LZ4 结束标记后有多余数据。");
                    break;
                }
                if (compressedSize > source.Length - position) throw Invalid("LZ4 分块内容被截断。");

                int next = Lz4Frame.ExpandBlock(source.Slice(position, compressedSize), ref output, written, limit,
                    Math.Max(0, written - WindowSize), token);
                if (next == written) throw Invalid("LZ4 分块未产生数据。");
                written = next;
                position += compressedSize;
            }
            if (written == 0) throw Invalid("LZ4 流没有数据块。");
        }
        catch (InvalidDataException) when (written == 0)
        {
            // A legacy input can contain a single LZ4 block without the length prefix.
            written = Lz4Frame.ExpandBlock(source, ref output, 0, limit, 0, token);
        }
        return output.AsSpan(0, written);
    }

    internal static void ApplyCipher(Span<byte> body, uint seed, ReadOnlySpan<byte> iv, ushort mode,
        CancellationToken token)
    {
        (int rounds, int expansion) = mode switch
        {
            1 => (8, 16), 2 => (12, 8), 3 => (20, 4),
            4 => (8, 1), 5 => (12, 1), 6 => (20, 1),
            _ => throw Invalid("加密模式暂不支持。"),
        };
        Span<byte> key = stackalloc byte[32];
        DeriveKey(seed, iv, key);
        uint nonce = Lz4Frame.Hash32(iv, seed);
        uint fallback = seed ^ nonce;
        if (fallback == 0) fallback = seed != 0 ? seed : uint.MaxValue;

        Span<uint> state = stackalloc uint[BlockWords];
        state[0] = 0x61707865;
        state[1] = 0x3320646E;
        state[2] = 0x79622D32;
        state[3] = 0x6B206574;
        for (int i = 0; i < 8; i++) state[4 + i] = BinaryPrimitives.ReadUInt32LittleEndian(key[(i * 4)..]);
        state[14] = nonce;
        state[15] = seed;

        Span<uint> storage = stackalloc uint[BlockWords * MaxExpansion];
        Span<uint> stream = storage[..(BlockWords * expansion)];
        int chunkSize = stream.Length * sizeof(uint);
        ulong counter = 0;
        for (int position = 0; position < body.Length; position += chunkSize)
        {
            token.ThrowIfCancellationRequested();
            state[12] = unchecked((uint)counter);
            state[13] = (uint)(counter >> 32);
            counter++;
            FillKeystream(state, stream, rounds, fallback);
            int length = Math.Min(chunkSize, body.Length - position);
            for (int i = 0; i < length; i++)
                body[position + i] ^= unchecked((byte)(stream[i / 4] >> ((i % 4) * 8)));
        }
    }

    private static void FillKeystream(ReadOnlySpan<uint> state, Span<uint> stream, int rounds, uint fallback)
    {
        state.CopyTo(stream);
        for (int round = 0; round < rounds; round += 2)
        {
            for (int i = 0; i < 4; i++) ChaChaQuarterRound(stream, i, i + 4, i + 8, i + 12);
            for (int i = 0; i < 4; i++)
                ChaChaQuarterRound(stream, i, 4 + ((i + 1) & 3), 8 + ((i + 2) & 3), 12 + ((i + 3) & 3));
        }
        for (int i = 0; i < BlockWords; i++) stream[i] = unchecked(stream[i] + state[i]);
        for (int i = BlockWords; i < stream.Length; i++)
        {
            uint word = stream[i - BlockWords];
            word ^= word << 13;
            word ^= word >> 17;
            word ^= word << 5;
            stream[i] = word != 0 ? word : fallback;
        }
    }

    private static void ChaChaQuarterRound(Span<uint> v, int a, int b, int c, int d)
    {
        v[a] = unchecked(v[a] + v[b]);
        v[d] = BitOperations.RotateLeft(v[d] ^ v[a], 16);
        v[c] = unchecked(v[c] + v[d]);
        v[b] = BitOperations.RotateLeft(v[b] ^ v[c], 12);
        v[a] = unchecked(v[a] + v[b]);
        v[d] = BitOperations.RotateLeft(v[d] ^ v[a], 8);
        v[c] = unchecked(v[c] + v[d]);
        v[b] = BitOperations.RotateLeft(v[b] ^ v[c], 7);
    }

    // RFC 7693 BLAKE2s-256 with the four seed bytes as its key.
    internal static void DeriveKey(uint seed, ReadOnlySpan<byte> iv, Span<byte> key)
    {
        Span<byte> seedBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(seedBytes, seed);
        KirikiriBlake2s.Hash(iv, seedBytes, key);
    }

    private static InvalidDataException Invalid(string message) => new("PackinOne " + message);
}

// Shared RFC 7693 sequential BLAKE2s-256 for PackinOne and Hxv4 names.
internal static class KirikiriBlake2s
{
    private const int BlockWords = 16;
    private static ReadOnlySpan<uint> BlakeInitialState =>
        [0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A, 0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19];

    private static ReadOnlySpan<byte> BlakeMessageOrder =>
    [
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
        14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3,
        11, 8, 12, 0, 5, 2, 15, 13, 10, 14, 3, 6, 7, 1, 9, 4,
        7, 9, 3, 1, 13, 12, 11, 14, 2, 6, 5, 10, 4, 0, 15, 8,
        9, 0, 5, 7, 2, 4, 10, 15, 14, 1, 11, 12, 6, 8, 3, 13,
        2, 12, 6, 10, 0, 11, 8, 3, 4, 13, 7, 5, 15, 14, 1, 9,
        12, 5, 1, 15, 14, 13, 4, 10, 0, 7, 6, 3, 9, 2, 8, 11,
        13, 11, 7, 14, 12, 1, 3, 9, 5, 0, 15, 4, 8, 6, 2, 10,
        6, 15, 14, 9, 11, 3, 0, 8, 12, 2, 13, 7, 1, 4, 10, 5,
        10, 2, 8, 4, 7, 6, 1, 5, 15, 11, 9, 14, 3, 12, 13, 0,
    ];

    internal static void Hash(ReadOnlySpan<byte> data, ReadOnlySpan<byte> key, Span<byte> digest)
    {
        if (key.Length > 32 || digest.Length < 32) throw new ArgumentException("BLAKE2s key or digest length.");
        Span<uint> hash = stackalloc uint[8];
        BlakeInitialState.CopyTo(hash);
        hash[0] ^= 0x01010020u | ((uint)key.Length << 8);

        Span<byte> padded = stackalloc byte[64];
        ulong length = 0;
        if (!key.IsEmpty)
        {
            padded.Clear();
            key.CopyTo(padded);
            length = (uint)padded.Length;
            CompressBlake(hash, padded, length, data.IsEmpty);
        }
        while (data.Length > padded.Length)
        {
            length += (uint)padded.Length;
            CompressBlake(hash, data[..padded.Length], length, false);
            data = data[padded.Length..];
        }
        if (key.IsEmpty || !data.IsEmpty)
        {
            padded.Clear();
            data.CopyTo(padded);
            CompressBlake(hash, padded, length + (uint)data.Length, true);
        }
        for (int i = 0; i < hash.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(digest[(i * 4)..], hash[i]);
    }

    private static void CompressBlake(Span<uint> hash, ReadOnlySpan<byte> block, ulong length, bool last)
    {
        Span<uint> words = stackalloc uint[BlockWords];
        for (int i = 0; i < words.Length; i++) words[i] = BinaryPrimitives.ReadUInt32LittleEndian(block[(i * 4)..]);

        Span<uint> state = stackalloc uint[BlockWords];
        hash.CopyTo(state);
        BlakeInitialState.CopyTo(state[8..]);
        state[12] ^= unchecked((uint)length);
        state[13] ^= (uint)(length >> 32);
        if (last) state[14] = ~state[14];

        ReadOnlySpan<byte> schedule = BlakeMessageOrder;
        for (int round = 0; round < 10; round++)
        {
            ReadOnlySpan<byte> order = schedule.Slice(round * BlockWords, BlockWords);
            for (int i = 0; i < 4; i++)
                BlakeMix(state, i, i + 4, i + 8, i + 12, words[order[2 * i]], words[order[2 * i + 1]]);
            for (int i = 0; i < 4; i++)
                BlakeMix(state, i, 4 + ((i + 1) & 3), 8 + ((i + 2) & 3), 12 + ((i + 3) & 3),
                    words[order[8 + 2 * i]], words[order[9 + 2 * i]]);
        }

        for (int i = 0; i < hash.Length; i++) hash[i] ^= state[i] ^ state[i + 8];
    }

    private static void BlakeMix(Span<uint> v, int a, int b, int c, int d, uint x, uint y)
    {
        v[a] = unchecked(v[a] + v[b] + x);
        v[d] = BitOperations.RotateRight(v[d] ^ v[a], 16);
        v[c] = unchecked(v[c] + v[d]);
        v[b] = BitOperations.RotateRight(v[b] ^ v[c], 12);
        v[a] = unchecked(v[a] + v[b] + y);
        v[d] = BitOperations.RotateRight(v[d] ^ v[a], 8);
        v[c] = unchecked(v[c] + v[d]);
        v[b] = BitOperations.RotateRight(v[b] ^ v[c], 7);
    }

}

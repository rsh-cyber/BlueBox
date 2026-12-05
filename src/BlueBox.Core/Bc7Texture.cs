using System.Buffers.Binary;
using System.Numerics;

namespace BlueBox.Core;

/// <summary>Decodes Direct3D BC7 4×4 UNORM blocks to BGRA8 pixels.</summary>
internal static class Bc7Texture
{
    private readonly record struct Mode(int Subsets, int PartitionBits, int ColorBits, int AlphaBits,
        int PrimaryIndexBits, int SecondaryIndexBits, int PBits);

    // A PBits value of 1 adds an endpoint bit, and 2 adds a shared bit per subset.
    private static readonly Mode[] Modes =
    [
        new(3, 4, 4, 0, 3, 0, 1),
        new(2, 6, 6, 0, 3, 0, 2),
        new(3, 6, 5, 0, 2, 0, 0),
        new(2, 6, 7, 0, 2, 0, 1),
        new(1, 0, 5, 6, 2, 3, 0),
        new(1, 0, 7, 8, 2, 2, 0),
        new(1, 0, 7, 7, 4, 0, 1),
        new(2, 6, 5, 5, 2, 0, 1)
    ];

    // The low 32 bits store two bits per texel for its subset; the next 16 mark index fix-ups.
    // Partition data from bcdec v0.985, copyright (c) 2022 Sergii Kudlai, MIT.
    // https://github.com/iOrange/bcdec (see Licenses/bcdec.txt).
    private static ReadOnlySpan<ulong> Partitions =>
    [
        // Two-subset partitions.
+        0x800150505050UL, 0x800140404040UL, 0x800154545454UL, 0x800154505040UL,
        0x800150404000UL, 0x800155545450UL, 0x800155545040UL, 0x800154504000UL,
        0x800150400000UL, 0x800155555450UL, 0x800155544000UL, 0x800154400000UL,
        0x800155555440UL, 0x800155550000UL, 0x800155555500UL, 0x800155000000UL,
        0x800155150100UL, 0x000500004054UL, 0x010115010000UL, 0x000500405054UL,
        0x000500004050UL, 0x010115050100UL, 0x010105010000UL, 0x800140505054UL,
        0x000500404050UL, 0x010105010100UL, 0x000514141414UL, 0x000505141450UL,
        0x010101155440UL, 0x010100555500UL, 0x000515014054UL, 0x000505414150UL,
        0x800144444444UL, 0x800155005500UL, 0x004111441144UL, 0x010105055050UL,
        0x000505500550UL, 0x010111114444UL, 0x800141144114UL, 0x800144111144UL,
        0x000515055054UL, 0x010101055040UL, 0x000505041050UL, 0x000505455150UL,
        0x000514414114UL, 0x800150050550UL, 0x800141411414UL, 0x004100141400UL,
        0x004100041504UL, 0x000500105410UL, 0x004110541000UL, 0x010104150400UL,
        0x800150410514UL, 0x800141051450UL, 0x000505415014UL, 0x000514054150UL,
        0x800141050514UL, 0x800141505014UL, 0x800140011554UL, 0x800154150140UL,
        0x800150505500UL, 0x000500555050UL, 0x000515151010UL, 0x800154540404UL,
        // Three-subset partitions.
        0x8009aa685050UL, 0x01096a5a5040UL, 0x81015a5a4200UL, 0x80095450a0a8UL,
        0x8101a5a50000UL, 0x8009a0a05050UL, 0x80095555a0a0UL, 0x81015a5a5050UL,
        0x8101aa550000UL, 0x8101aa555500UL, 0x8041aaaa5500UL, 0x804190909090UL,
        0x804194949494UL, 0x8021a4a4a4a4UL, 0x8009a9a59450UL, 0x01092a0a4250UL,
        0x8009a5945040UL, 0x01090a425054UL, 0x8101a5a5a500UL, 0x800955a0a0a0UL,
        0x8009a8a85454UL, 0x01096a6a4040UL, 0x8041a4a45000UL, 0x05011a1a0500UL,
        0x00290050a4a4UL, 0x8101aaa59090UL, 0x014114696914UL, 0x044169691400UL,
        0x8101a08585a0UL, 0x8021aa821414UL, 0x840150a4a450UL, 0x81016a5a0200UL,
        0x8101a9a58000UL, 0x80095090a0a8UL, 0x8009a8a09050UL, 0x042124242424UL,
        0x044100aa5500UL, 0x050124924924UL, 0x030124499224UL, 0x840150a50a50UL,
        0x8041500aa550UL, 0x8009aaaa4444UL, 0x810166660000UL, 0x8021a5a0a5a0UL,
        0x800950a050a0UL, 0x804169286928UL, 0x804144aaaa44UL, 0x810166666600UL,
        0x8009aa444444UL, 0x800954a854a8UL, 0x802195809580UL, 0x802196969600UL,
        0x8021a85454a8UL, 0x810180959580UL, 0x8021aa141414UL, 0x840196960000UL,
        0x8021aaaa1414UL, 0x8401a05050a0UL, 0x8101a0a5a5a0UL, 0xa00196000000UL,
        0x800940804080UL, 0x9001a9a8a9a8UL, 0x8009aaaaaa44UL, 0x01092a4a5254UL,
    ];

    internal static void Decode(ReadOnlySpan<byte> input, int width, int height, Span<byte> pixels, CancellationToken token)
    {
        Span<byte> block = stackalloc byte[64];
        for (int y = 0, offset = 0; y < height; y += 4)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x += 4, offset += 16)
            {
                DecodeBlock(input.Slice(offset, 16), block);
                int rowBytes = 4 * Math.Min(4, width - x);
                for (int row = 0; row < 4 && y + row < height; row++)
                    block.Slice(row * 16, rowBytes).CopyTo(pixels[(4 * ((y + row) * width + x))..]);
            }
        }
    }

    internal static void DecodeBlock(ReadOnlySpan<byte> input, Span<byte> pixels)
    {
        int mode = BitOperations.TrailingZeroCount((uint)input[0]);
        if (mode >= 8)
        {
            pixels[..64].Clear(); // The reserved mode decodes to transparent black.
            return;
        }

        var shape = Modes[mode];
        var bits = new BlockBits(input, mode + 1);
        ulong partition = shape.Subsets == 1 ? 1UL << 32 :
            Partitions[(shape.Subsets - 2) * 64 + bits.Take(shape.PartitionBits)];
        int rotation = shape.SecondaryIndexBits > 0 ? bits.Take(2) : 0;
        bool secondaryColor = mode == 4 && bits.Take(1) != 0;
        Span<int> endpoints = stackalloc int[24];
        ReadEndpoints(ref bits, shape, endpoints);

        Span<byte> primaryIndexes = stackalloc byte[16];
        for (int texel = 0; texel < 16; texel++)
        {
            int fixup = (int)((partition >> (32 + texel)) & 1);
            primaryIndexes[texel] = (byte)bits.Take(shape.PrimaryIndexBits - fixup);
        }
        for (int texel = 0; texel < 16; texel++)
        {
            int color = Weight(primaryIndexes[texel], shape.PrimaryIndexBits), alpha = color;
            if (shape.SecondaryIndexBits > 0)
            {
                int secondary = Weight(bits.Take(shape.SecondaryIndexBits - (texel == 0 ? 1 : 0)), shape.SecondaryIndexBits);
                if (secondaryColor) color = secondary;
                else alpha = secondary;
            }
            int start = 8 * ((int)(partition >> (texel * 2)) & 3);
            var output = pixels[(texel * 4)..];
            output[0] = Interpolate(endpoints[start + 2], endpoints[start + 6], color);
            output[1] = Interpolate(endpoints[start + 1], endpoints[start + 5], color);
            output[2] = Interpolate(endpoints[start], endpoints[start + 4], color);
            output[3] = Interpolate(endpoints[start + 3], endpoints[start + 7], alpha);
            if (rotation != 0)
                (output[3], output[3 - rotation]) = (output[3 - rotation], output[3]);
        }
    }

    private static void ReadEndpoints(ref BlockBits bits, Mode shape, Span<int> endpoints)
    {
        int count = shape.Subsets * 2;
        int components = shape.AlphaBits == 0 ? 3 : 4;
        for (int c = 0; c < components; c++)
        {
            int size = c == 3 ? shape.AlphaBits : shape.ColorBits;
            for (int i = 0; i < count; i++) endpoints[4 * i + c] = bits.Take(size);
        }

        bool hasP = shape.PBits != 0;
        int p = 0;
        for (int endpoint = 0; endpoint < count; endpoint++)
        {
            if (shape.PBits == 1 || shape.PBits == 2 && (endpoint & 1) == 0) p = bits.Take(1);
            int at = endpoint * 4;
            for (int c = 0; c < components; c++)
            {
                int value = endpoints[at + c];
                int size = c == 3 ? shape.AlphaBits : shape.ColorBits;
                if (hasP)
                {
                    value = (value << 1) | p;
                    size++;
                }
                int expanded = value << (8 - size);
                endpoints[at + c] = expanded | (expanded >> size);
            }
            if (shape.AlphaBits == 0) endpoints[at + 3] = 255;
        }
    }

    private static ReadOnlySpan<byte> Weights2 => [0, 21, 43, 64];
    private static ReadOnlySpan<byte> Weights3 => [0, 9, 18, 27, 37, 46, 55, 64];
    private static ReadOnlySpan<byte> Weights4 => [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

    private static int Weight(int index, int size) => size switch
    {
        2 => Weights2[index],
        3 => Weights3[index],
        _ => Weights4[index]
    };

    private static byte Interpolate(int a, int b, int weight) => (byte)((a * (64 - weight) + b * weight + 32) >> 6);

    private struct BlockBits(ReadOnlySpan<byte> input, int position)
    {
        private readonly ulong low = BinaryPrimitives.ReadUInt64LittleEndian(input);
        private readonly ulong high = BinaryPrimitives.ReadUInt64LittleEndian(input[8..]);
        private int at = position;

        internal int Take(int count)
        {
            ulong window;
            if (at >= 64) window = high >> (at - 64);
            else
            {
                window = low >> at;
                if (at + count > 64) window |= high << (64 - at);
            }
            at += count;
            return (int)window & ((1 << count) - 1);
        }
    }
}

using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static (byte[] Body, string Ext) ReadPola(byte[] data, CancellationToken token)
    {
        Need(data.Length >= 13 && data.AsSpan().StartsWith("*Pola"u8));
        bool newVersion = data.Length >= 8 && data.AsSpan(5, 3).SequenceEqual("*  "u8);
        int dataOffset = newVersion ? 20 : 13;
        int unpackedSize = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(8));
        Need(dataOffset <= data.Length && unpackedSize >= 16 && unpackedSize <= MaxBytes);
        byte[] unpacked = PolaCodec.Unpack(data.AsSpan(dataOffset), unpackedSize, token);
        Need(unpacked.AsSpan().StartsWith("GR2_"u8));
        int width = BinaryPrimitives.ReadUInt16LittleEndian(unpacked.AsSpan(4));
        int height = BinaryPrimitives.ReadUInt16LittleEndian(unpacked.AsSpan(6));
        int bpp = BinaryPrimitives.ReadUInt16LittleEndian(unpacked.AsSpan(12));
        Need(width > 0 && height > 0 && bpp is 2 or 3 or 4);
        int stride = (width * bpp + 3) & ~3;
        int gr2Size = checked(16 + stride * height);
        Need(gr2Size <= unpacked.Length);
        return Restore(unpacked.AsSpan(0, gr2Size).ToArray(), "GR2", ".gr2", token);
    }

    private static class PolaCodec
    {
        internal static byte[] Unpack(ReadOnlySpan<byte> compressed, int unpackedSize, CancellationToken token)
        {
            byte[] output = new byte[checked(unpackedSize + 2)];
            var reader = new BitReader(compressed);
            reader.NextBit();
            int dst = 0;
            while (dst < unpackedSize)
            {
                token.ThrowIfCancellationRequested();
                if (reader.NextBit() != 0)
                {
                    output[dst++] = reader.Byte();
                    continue;
                }

                int offset;
                int count = 0;
                if (reader.NextBit() != 0)
                {
                    offset = reader.Byte() - 256;
                    if (reader.NextBit() == 0) count += 256;
                    if (reader.NextBit() == 0)
                    {
                        offset -= 512;
                        if (reader.NextBit() == 0)
                        {
                            count *= 2;
                            if (reader.NextBit() == 0) count += 256;
                            offset -= 512;
                            if (reader.NextBit() == 0)
                            {
                                count *= 2;
                                if (reader.NextBit() == 0) count += 256;
                                offset -= 1024;
                                if (reader.NextBit() == 0)
                                {
                                    offset -= 2048;
                                    count *= 2;
                                    if (reader.NextBit() == 0) count += 256;
                                }
                            }
                        }
                    }

                    offset -= count;
                    if (reader.NextBit() != 0) count = 3;
                    else if (reader.NextBit() != 0) count = 4;
                    else if (reader.NextBit() != 0) count = 5;
                    else if (reader.NextBit() != 0) count = 6;
                    else if (reader.NextBit() != 0) count = reader.NextBit() != 0 ? 8 : 7;
                    else if (reader.NextBit() == 0)
                    {
                        count = 9;
                        if (reader.NextBit() != 0) count += 4;
                        if (reader.NextBit() != 0) count += 2;
                        if (reader.NextBit() != 0) count++;
                    }
                    else count = reader.Byte() + 17;
                    if (count > unpackedSize - dst) count = unpackedSize - dst;
                    int source = dst + offset;
                    Need(source >= 0 && source + count <= output.Length);
                    for (int i = 0; i < count; i++) output[dst++] = output[source + i];
                }
                else
                {
                    offset = reader.Byte() - 256;
                    if (reader.NextBit() == 0)
                    {
                        if (offset != -1)
                        {
                            int source = dst + offset;
                            Need(dst + 2 <= unpackedSize && source >= 0 && source + 2 <= output.Length);
                            output[dst++] = output[source++];
                            output[dst++] = output[source];
                        }
                        else if (reader.NextBit() == 0)
                        {
                            break;
                        }
                    }
                    else
                    {
                        offset -= 256;
                        if (reader.NextBit() == 0) offset -= 1024;
                        if (reader.NextBit() == 0) offset -= 512;
                        if (reader.NextBit() == 0) offset -= 256;
                        int source = dst + offset;
                        Need(dst + 2 <= unpackedSize && source >= 0 && source + 2 <= output.Length);
                        output[dst++] = output[source++];
                        output[dst++] = output[source];
                    }
                }
            }
            Need(dst == unpackedSize);
            return output;
        }

        private ref struct BitReader(ReadOnlySpan<byte> data)
        {
            private ReadOnlySpan<byte> remaining = data;
            private int bits = 2;

            internal int NextBit()
            {
                int bit = bits & 1;
                bits >>= 1;
                if (bits == 1) bits = BinaryPrimitives.ReadUInt16LittleEndian(Take(2)) | 0x10000;
                return bit;
            }

            internal byte Byte() => Take(1)[0];

            private ReadOnlySpan<byte> Take(int count)
            {
                Need(count >= 0 && count <= remaining.Length);
                ReadOnlySpan<byte> value = remaining[..count];
                remaining = remaining[count..];
                return value;
            }
        }
    }
}

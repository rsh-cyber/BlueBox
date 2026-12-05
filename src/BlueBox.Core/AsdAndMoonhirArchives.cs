using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private const uint AsdWave = 0xb713e4;
    private sealed record MoonhirMember(string Name, long Offset, int Size, bool Encrypted);

    private static void ReadAsd(DirectoryReader reader, bool ktool)
    {
        var header = reader.Read(0, 20);
        int format = header[0], count = ktool ? Count(U32(header.AsSpan(8))) : 0;
        uint first = U32(header.AsSpan(16)), offset = first;
        Check(ktool ? header.AsSpan().StartsWith("ktool210"u8) : format is 1 or 2);
        Check(first >= 24 && first <= reader.Length && first % 4 == 0);
        if (ktool) Check(20 + 4L * count <= first);
        int i = 0;
        while (ktool ? i < count : offset != uint.MaxValue)
        {
            long slot = 20 + i * 4L;
            Check(slot <= first - 4);
            uint next = reader.Dword(slot);
            long upper = !ktool && next == uint.MaxValue ? reader.Length : next;
            long length = upper - offset;
            int headSize = !ktool && format == 2 ? 16 : 32;
            Check(offset >= first && length >= headSize && upper <= reader.Length);
            string name = AssetOrdinal(reader.Stem, i, 4);
            byte[] meta = reader.Read(offset, headSize);
            if (!ktool && format == 2)
            {
                uint bytes = U32(meta);
                Check(bytes > 0 && bytes <= length - 16);
                reader.Add(name, offset + 16, bytes, bits: 2);
            }
            else if (!ktool)
            {
                uint bytes = U32(meta);
                Check(bytes > 0 && bytes == length - 32);
                reader.Add(name, offset + 32, bytes, Storage.WaveWithFormat, mask: meta.AsSpan(8, 16).ToArray());
            }
            else
            {
                uint type = U32(meta.AsSpan(12));
                int payload = 16 + U16(meta.AsSpan(10));
                if (type == AsdWave)
                {
                    Check(payload >= 32 && payload < length);
                    reader.Add(name, offset, length, Storage.AsdKtoolWave);
                }
                else if (type is 0x973768 or 0xb29ea4)
                {
                    Check(payload >= 32 && payload < length);
                    int w = U16(meta.AsSpan(16)), h = U16(meta.AsSpan(18)), depth = U16(meta.AsSpan(20));
                    int codec = U16(meta.AsSpan(8));
                    Check(depth is 24 or 32);
                    FrameGeometry frame = new(0, 0, w, h, depth / 8, codec);
                    Check(frame.ByteCount == U32(meta));
                    reader.Add(name, offset, length, Storage.AsdKtoolPicture, bits: payload, frame: frame);
                }
                else
                {
                    reader.Add(reader.Auto(name, offset, length), offset, length);
                }
            }
            offset = next;
            i++;
        }
        Check(i > 0);
    }

    private static byte[] RestoreAsdKtoolWave(DirectoryReader reader, Entry entry, CancellationToken token)
    {
        byte[] stored = reader.Read(entry.Offset, checked((int)entry.Length), LegacyCompression.MaxOutput);
        int outputLength = checked((int)U32(stored));
        int offset = 16 + U16(stored.AsSpan(10));
        int encoding = stored[8];
        var wave = LegacyPictures.ExpandSpielBytes(stored.AsSpan(offset), outputLength, encoding, token);
        return WrapArchiveWave(stored.AsSpan(16, 16), wave);
    }

    private static byte[] RestoreAsdKtoolPicture(DirectoryReader reader, Entry entry, CancellationToken token)
    {
        var geometry = entry.Frame!;
        var compressed = reader.Read(entry.Offset + entry.Bits, checked((int)(entry.Length - entry.Bits)), LegacyCompression.MaxOutput);
        return LegacyPictures.ReadSpielRaster(compressed, geometry.Width, geometry.Height, geometry.Depth * 8,
                                             geometry.Packing, token, rgb: geometry.Depth == 3).Body;
    }

    private static void ReadMoonhirFpk(DirectoryReader reader)
    {
        var header = reader.Read(0, 16);
        Check(header.AsSpan().StartsWith("FPK\0"u8) && header.AsSpan(4, 4).SequenceEqual("0100"u8));
        long table = U32(header.AsSpan(8));
        int count = Count(U32(header.AsSpan(12)));
        long end = table + 24L * count;
        Check(table >= 16 && end <= reader.Length);
        var entries = new MoonhirMember[count];
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = reader.Read(table + 24L * i, 24);
            long offset = U32(row.AsSpan(4));
            uint size = U32(row.AsSpan(8));
            Check(offset >= 16 && offset <= reader.Length && size <= reader.Length - offset && size <= LegacyCompression.MaxOutput);
            Check(size == 0 || offset + size <= table || offset >= end);
            entries[i] = new(CString(row.AsSpan(12)), offset, (int)size, U32(row) != 0);
        }
        var sample = entries.FirstOrDefault(member => member.Encrypted && member.Size > 8);
        uint? key = sample is null ? null : DetectMoonhirFpkKey(reader, sample);
        foreach (var member in entries)
        {
            bool wrapped = member.Size >= 4 && reader.Read(member.Offset, 4).AsSpan().SequenceEqual("FBX\x01"u8);
            var method = member.Encrypted || wrapped ? Storage.MoonhirFpk : Storage.Plain;
            reader.Add(member.Name, member.Offset, member.Size, method, bits: member.Encrypted ? 1 : 0,
                       mask: member.Encrypted && key.HasValue ? BitConverter.GetBytes(key.Value) : null);
        }
    }

    private static uint? DetectMoonhirFpkKey(DirectoryReader reader, MoonhirMember sample)
    {
        if (sample.Size % 4 != 0) return null;
        uint size = (uint)sample.Size;
        var footer = reader.Read(sample.Offset + sample.Size - 8, 8);
        uint left = U32(footer), right = U32(footer.AsSpan(4));
        foreach (uint key in MoonhirFpkKeys)
        {
            uint n = key + size - 4;
            uint plainRight = (right - n) ^ key;
            uint next = ((key - plainRight) >> 7) ^ ((n + key) << 7);
            uint length = (left - (n - 3)) ^ next;
            if (length <= size - 8 && ((length + 3) & ~3u) == size - 8) return key;
        }
        return null;
    }

    private static byte[] RestoreMoonhirFpk(DirectoryReader reader, Entry entry, CancellationToken token)
    {
        byte[] data = reader.Read(entry.Offset, checked((int)entry.Length), LegacyCompression.MaxOutput);
        int length = data.Length;
        if (entry.Bits != 0)
        {
            Check(length >= 8 && length % 4 == 0 && entry.Buffer?.Length == 4);
            uint state = U32(entry.Buffer!), adjustment = state + (uint)length - 4;
            for (int i = length - 4; i >= 0; i -= 4)
            {
                if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
                var word = data.AsSpan(i);
                uint value = (U32(word) - adjustment) ^ state;
                BinaryPrimitives.WriteUInt32LittleEndian(word, value);
                state = ((state - value) >> 7) ^ ((adjustment + state) << 7);
                adjustment -= 3;
            }
            uint decoded = U32(data.AsSpan(length - 8));
            Check(decoded <= length - 8 && ((decoded + 3) & ~3u) == length - 8);
            length = (int)decoded;
        }

        if (!data.AsSpan(0, length).StartsWith("FBX\x01"u8)) return data[..length];
        Check(length >= 16 && data[7] >= 16 && data[7] <= length);
        int start = data[7];
        uint packed = U32(data.AsSpan(8)), expanded = U32(data.AsSpan(12));
        Check(packed <= length - start && expanded <= LegacyCompression.MaxOutput);
        return UnpackMoonhirFbx(data.AsSpan(start, (int)packed), (int)expanded, token);
    }

    private static byte[] UnpackMoonhirFbx(ReadOnlySpan<byte> source, int length, CancellationToken token)
    {
        var output = new byte[length];
        int at = 0;
        var input = new FbxInput(source);
        while (at < length)
        {
            token.ThrowIfCancellationRequested();
            int control = input.Byte();
            for (int code = 0; code < 4 && at < length; code++, control >>= 2)
            {
                int mode = control & 3;
                if (mode == 0)
                {
                    output[at++] = (byte)input.Byte();
                    continue;
                }
                int count = 0, offset = 0;
                if (mode == 1) count = input.Byte() + 2;
                else if (mode == 2)
                {
                    int word = input.Word();
                    count = (word & 31) + 4;
                    offset = 1 + (word >> 5);
                }
                else
                {
                    int flags = input.Byte();
                    int extension = flags >> 6;
                    if (extension == 3)
                    {
                        input.Read(flags & 63);
                        break;
                    }
                    if (extension == 2) continue;
                    count = flags & 63;
                    if (extension == 0) count = (count << 8) + input.Byte() + 0x102;
                    else
                    {
                        int word = input.Word();
                        count = (count << 5) + (word & 31) + 0x24;
                        offset = 1 + (word >> 5);
                    }
                }
                count = Math.Min(count, length - at);
                if (offset == 0)
                    input.Read(count).CopyTo(output.AsSpan(at));
                else
                {
                    Check(offset <= at);
                    for (int i = 0; i < count; i++) output[at + i] = output[at + i - offset];
                }
                at += count;
            }
        }
        return output;
    }

    private ref struct FbxInput(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> remaining = bytes;
        internal int Byte() => Read(1)[0];
        internal int Word() => BinaryPrimitives.ReadUInt16BigEndian(Read(2));
        internal ReadOnlySpan<byte> Read(int size)
        {
            Check(size >= 0 && size <= remaining.Length);
            var block = remaining[..size];
            remaining = remaining[size..];
            return block;
        }
    }

    private static ReadOnlySpan<uint> MoonhirFpkKeys =>
        [0, 0x0527cc63, 0x0f24a3a9, 0x12ca06e3, 0x16a057df, 0x192a3b4c, 0x250eb69a,
         0x26e183b5, 0x2ab0ef19, 0x2f0598b4, 0x392b2a31, 0x3e14884a, 0x430a939d, 0x7a0f44e3,
         0x7b2a67e1, 0x7ef244b0, 0x902acc72, 0x90ac22b9, 0x962c0093, 0xa057df16, 0xb071cc95,
         0xc34a7bb7, 0xcf09a4e1, 0xd308a71f, 0xdf16a057, 0xe09a774b, 0xe293f307, 0xf244b07e];
}

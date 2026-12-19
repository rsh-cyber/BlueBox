// Reference algorithms derived from GARbro, Copyright (C) 2016-2017 by morkt.
// The MIT license notice appears in Xp3ClassicCrypt.cs and Xp3ClassicEntryFilters.cs.
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using BlueBox.Core;

internal static class Task068StatelessVectors
{
    internal static readonly Xp3ClassicKind[] Kinds = [
        Xp3ClassicKind.FlyingShineCrypt, Xp3ClassicKind.AppliqueCrypt, Xp3ClassicKind.DieselmineCrypt,
        Xp3ClassicKind.PoringSoftCrypt, Xp3ClassicKind.SourireCrypt, Xp3ClassicKind.NatsupochiCrypt,
        Xp3ClassicKind.NephriteCrypt, Xp3ClassicKind.PinPointCrypt, Xp3ClassicKind.HighRunningCrypt,
        Xp3ClassicKind.MizukakeCrypt, Xp3ClassicKind.AlteredPinkCrypt, Xp3ClassicKind.DameganeCrypt,
        Xp3ClassicKind.ExaCrypt, Xp3ClassicKind.FateCrypt, Xp3ClassicKind.HaikuoCrypt,
        Xp3ClassicKind.HibikiCrypt, Xp3ClassicKind.Kano2Crypt, Xp3ClassicKind.MiburoCrypt,
        Xp3ClassicKind.OkibaCrypt, Xp3ClassicKind.SeitenCrypt, Xp3ClassicKind.SyangrilaSmartCrypt,
        Xp3ClassicKind.TokidokiCrypt, Xp3ClassicKind.CzCrypt, Xp3ClassicKind.KissCrypt,
    ];

    private static readonly byte[] AlteredPinkKey = Convert.FromHexString(
        "43F8AD08DFB72644F0D9E9241AC1EEB4114BE4AF015BF0AB6A707884B0784FED" +
        "395269AFC4922A21DEDC6E639D9B63E1B194406E3A525A28084DFB2218EBBA98" +
        "4977BFAA4375F5D3837158A4AF1B53998A275BC27F7ACD8D3359EBA6FA7C0019" +
        "C4AA24F884CDF7204BABF1D5016F7C91087D8D897C7165999B6F3A1C49E3AF1F" +
        "C6A579FEAEA1CA593CEEC102BD2B8EC57D38808F72F3865DF4200A5BA0E385B5" +
        "674396BB75868D7E7EE6AA1857C4AA87DC7405AABD5E4FA9B55EC5E8116D6889" +
        "177C1005A2BA4301D6FD261957FA4D01B0ED3A55EB658ED15827ADA15E573FA0" +
        "EF593EA4EB121560BE95610B98F5F4121CD8623FFDCF013AE7C219386CC3903E");

    internal static byte[] Encrypt(Xp3ClassicKind kind, string name, byte[] plain, uint hash)
    {
        var cipher = plain.ToArray();
        if (kind == Xp3ClassicKind.CzCrypt)
            return cipher;

        var hashBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(hashBytes, hash);
        int flyingShift = hashBytes[0] == 0 ? 15 : hashBytes[0];
        int flyingMask = hashBytes[1] == 0 ? 240 : hashBytes[1];
        int low = hashBytes[0];
        string extension = Path.GetExtension(name).ToLowerInvariant();
        Encoding cp932 = CodePagesEncodingProvider.Instance.GetEncoding(932)!;
        var extensionKey = new byte[16];
        cp932.GetBytes(extension, 0, Math.Min(4, extension.Length), extensionKey, 0);
        int extensionLimit = extension.Length != 0 && ".asd.tjs.ks".Contains(extension, StringComparison.Ordinal)
            ? plain.Length : 256;
        byte[] miburoKey = kind == Xp3ClassicKind.MiburoCrypt ? MakeMiburoKey(hash) : [];

        for (int i = 0; i < cipher.Length; i++)
        {
            int value = plain[i];
            uint seiten = hash ^ (uint)i;
            switch (kind)
            {
                case Xp3ClassicKind.FlyingShineCrypt:
                    value = Roll(value, flyingShift, left: true) ^ flyingMask;
                    break;
                case Xp3ClassicKind.AppliqueCrypt:
                    if (i >= 5) value ^= (int)(hash >> 12);
                    break;
                case Xp3ClassicKind.DieselmineCrypt:
                    if (i < 123) value ^= 21 * low;
                    else if (i < 246) value += 32 * low;
                    else if (i < 369) value ^= 43 * low;
                    else value += 54 * low;
                    break;
                case Xp3ClassicKind.PoringSoftCrypt: value = 255 - (value ^ (byte)(low + 1)); break;
                case Xp3ClassicKind.SourireCrypt: value ^= low ^ 0xcd; break;
                case Xp3ClassicKind.NatsupochiCrypt: value ^= (int)(hash >> 3); break;
                case Xp3ClassicKind.NephriteCrypt: value ^= i % 2 == 0 ? low : i; break;
                case Xp3ClassicKind.PinPointCrypt:
                    int bits = 0;
                    for (int n = value; n != 0; n >>= 1) bits += n % 2;
                    value = Roll(value, bits, left: false);
                    break;
                case Xp3ClassicKind.HighRunningCrypt:
                    if (low != 0 && i % low != 0) value ^= low;
                    break;
                case Xp3ClassicKind.MizukakeCrypt:
                    value ^= i == 0x83 ? 0xb5 : i == 0x3f82 ? 0xb7 : 0xb6;
                    if (i == 0x103) value++;
                    break;
                case Xp3ClassicKind.AlteredPinkCrypt: value ^= AlteredPinkKey[i % 256]; break;
                case Xp3ClassicKind.DameganeCrypt: value ^= i % 2 == 0 ? i : low; break;
                case Xp3ClassicKind.ExaCrypt: value ^= (int)(hash >> (i % 5)); break;
                case Xp3ClassicKind.FateCrypt: value ^= i == 0x13 ? 0x37 : i == 0x2ea29 ? 0x35 : 0x36; break;
                case Xp3ClassicKind.HaikuoCrypt: value ^= low ^ hashBytes[1]; break;
                case Xp3ClassicKind.HibikiCrypt:
                    value ^= i < 101 || i % 8 > 3 ? (int)(hash >> 5) : hashBytes[1];
                    break;
                case Xp3ClassicKind.Kano2Crypt:
                    if (i % 8 == 0) value ^= low;
                    break;
                case Xp3ClassicKind.MiburoCrypt: value ^= miburoKey[i % 29]; break;
                case Xp3ClassicKind.OkibaCrypt:
                    value ^= i < 101 ? (int)(hash >> 4) : hashBytes[((i - 101) % 4) ^ 1];
                    break;
                case Xp3ClassicKind.SeitenCrypt:
                    if ((seiten & 8) != 0) value += (int)(seiten >> (int)(seiten & 16));
                    if ((seiten & 4) != 0) value -= (int)seiten;
                    if ((seiten & 2) != 0)
                        value ^= (int)((seiten >> (int)(seiten & 24)) | (seiten >> (int)(seiten & 8)));
                    break;
                case Xp3ClassicKind.SyangrilaSmartCrypt:
                    value ^= (int)(hash >> (i < 101 ? 4 : i % 4 is 0 or 1 ? 5 : i % 4 == 2 ? 7 : 1));
                    break;
                case Xp3ClassicKind.TokidokiCrypt:
                    if (i < extensionLimit) value ^= 255 - extensionKey[i % 4];
                    break;
                case Xp3ClassicKind.KissCrypt:
                    if (i % 16 == 0) value ^= (int)(hash ^ (hash >> 19) ^ 0x4a9eeff0 ^ (uint)i);
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(kind));
            }
            cipher[i] = (byte)value;
        }
        return cipher;
    }

    private static int Roll(int value, int places, bool left)
    {
        while (places-- > 0)
            value = left ? ((value * 2) % 256) + (value / 128) : (value / 2) + ((value % 2) * 128);
        return value;
    }

    private static byte[] MakeMiburoKey(uint hash)
    {
        var bits = Enumerable.Range(0, 29).Select(i => (int)((hash >> i) & 1)).ToList();
        bits.AddRange([bits[0], 0, 0]);
        var key = new byte[29];
        for (int i = 0, start = 0; i < key.Length; i++, start += 8)
        {
            for (int j = 0; j < 8; j++)
            {
                key[i] |= (byte)(bits[start + j] << j);
                bits.Add(bits[start + j + 3]);
            }
        }
        return key;
    }

    internal static byte[] WrapCz(byte[] plain, bool compressed = true)
    {
        using var packed = new MemoryStream();
        if (compressed)
        {
            using var stream = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true);
            stream.Write(plain);
        }
        else packed.Write(plain);

        int payloadLength = (int)packed.Length;
        int padding = (16 - payloadLength % 16) % 16;
        packed.SetLength(payloadLength + padding);
        byte[] payload = packed.ToArray();
        const uint seed = 0x829f0647;
        var iv = new byte[16];
        var history = new Queue<uint>([123456789, 972436830, 524018621, seed]);
        uint previous = seed;
        for (int i = 0; i < iv.Length; i++)
        {
            uint oldest = history.Dequeue();
            uint x = oldest ^ (oldest << 11);
            previous ^= x ^ (x >> 8) ^ (previous >> 19);
            history.Enqueue(previous);
            iv[i] = (byte)previous;
        }
        using var aes = Aes.Create();
        aes.Key = Convert.FromHexString("9110FC75458FB5E6FEACBA447658C21A");
        byte[] cipher = aes.EncryptCbc(payload, iv, PaddingMode.None);
        byte[] wrapper = new byte[15 + cipher.Length + 5];
        BinaryPrimitives.WriteUInt32LittleEndian(wrapper, 0xa590d7fd);
        byte type = compressed ? (byte)'C' : (byte)'R';
        wrapper[4] = (byte)(type ^ 17);
        wrapper[5] = (byte)('Z' ^ 127);
        wrapper[6] = (byte)('0' ^ 154);
        uint integerMask = 0xf29a1d9d ^ ((uint)type * 0x01010101);
        BinaryPrimitives.WriteUInt32LittleEndian(wrapper.AsSpan(7), (uint)plain.Length ^ integerMask);
        BinaryPrimitives.WriteUInt32LittleEndian(wrapper.AsSpan(11), (uint)(cipher.Length + 5) ^ integerMask);
        cipher.CopyTo(wrapper, 15);
        uint trailer = seed ^ 0xbfbfbfbf;
        wrapper[^5] = (byte)(trailer ^ (uint)padding);
        BinaryPrimitives.WriteUInt32LittleEndian(wrapper.AsSpan(wrapper.Length - 4), trailer);
        return wrapper;
    }

    internal static void Run(Action<string, Action> test)
    {
        foreach (Xp3ClassicKind kind in Kinds)
            test($"TASK-068 {kind} matches an independent payload vector", () =>
            {
                byte[] plain = Enumerable.Range(0, 200000).Select(i => (byte)(i * 117 + (i >> 9))).ToArray();
                RoundTrip(kind, "scenario.TJS", plain, 0x789abc6d);
                if (kind == Xp3ClassicKind.TokidokiCrypt)
                {
                    RoundTrip(kind, "picture.画像", plain, 0);
                    RoundTrip(kind, "noextension", plain, 0);
                }
                if (kind is Xp3ClassicKind.HighRunningCrypt or Xp3ClassicKind.FlyingShineCrypt)
                    RoundTrip(kind, "data.bin", plain, 0);
            });

        foreach (bool compressed in new[] { true, false })
            test($"TASK-068 Cz bounded filter (compressed={compressed})", () =>
            {
                byte[] plain = Enumerable.Range(0, 1729).Select(i => (byte)(i * 111 ^ (i >> 6))).ToArray();
                byte[] packed = WrapCz(plain, compressed);
                if (Xp3ClassicEntryFilters.TryDecodeCz(packed, "file.tjs", plain.Length, default) is not { } decoded ||
                    !decoded.SequenceEqual(plain))
                    throw new InvalidDataException("Cz filter returned incorrect bytes");
                if (Xp3ClassicEntryFilters.TryDecodeCz(packed, "file.tjs", plain.Length - 1, default) is not null ||
                    Xp3ClassicEntryFilters.TryDecodeCz(packed, "file.ogg", plain.Length, default) is not null ||
                    Xp3ClassicEntryFilters.TryDecodeCz(packed[..^1], "file.tjs", plain.Length, default) is not null)
                    throw new InvalidDataException("Cz filter accepted an out-of-bounds, audio or truncated frame");
            });
    }

    private static void RoundTrip(Xp3ClassicKind kind, string name, byte[] plain, uint hash)
    {
        byte[] bytes = Encrypt(kind, name, plain, hash);
        var entry = new Xp3EntryContext(name, name, hash, bytes.Length, 19, Protected: true);
        Xp3ClassicCrypt.DecryptStateless(kind, entry, bytes, default);
        if (!bytes.SequenceEqual(plain)) throw new InvalidDataException($"{kind} returned incorrect bytes");
    }
}

// XP3 payload algorithms derived from GARbro's CryptAlgorithms.cs.
// Copyright (C) 2016-2017 by morkt
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to
// deal in the Software without restriction, including without limitation the
// rights to use, copy, modify, merge, publish, distribute, sublicense, and/or
// sell copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS
// IN THE SOFTWARE.
using System.Numerics;
using System.Text;

namespace BlueBox.Core;

internal static partial class Xp3ClassicCrypt
{
    private static ReadOnlySpan<byte> AlteredPinkMask => [
        0x43,0xF8,0xAD,0x08,0xDF,0xB7,0x26,0x44,0xF0,0xD9,0xE9,0x24,0x1A,0xC1,0xEE,0xB4,
        0x11,0x4B,0xE4,0xAF,0x01,0x5B,0xF0,0xAB,0x6A,0x70,0x78,0x84,0xB0,0x78,0x4F,0xED,
        0x39,0x52,0x69,0xAF,0xC4,0x92,0x2A,0x21,0xDE,0xDC,0x6E,0x63,0x9D,0x9B,0x63,0xE1,
        0xB1,0x94,0x40,0x6E,0x3A,0x52,0x5A,0x28,0x08,0x4D,0xFB,0x22,0x18,0xEB,0xBA,0x98,
        0x49,0x77,0xBF,0xAA,0x43,0x75,0xF5,0xD3,0x83,0x71,0x58,0xA4,0xAF,0x1B,0x53,0x99,
        0x8A,0x27,0x5B,0xC2,0x7F,0x7A,0xCD,0x8D,0x33,0x59,0xEB,0xA6,0xFA,0x7C,0x00,0x19,
        0xC4,0xAA,0x24,0xF8,0x84,0xCD,0xF7,0x20,0x4B,0xAB,0xF1,0xD5,0x01,0x6F,0x7C,0x91,
        0x08,0x7D,0x8D,0x89,0x7C,0x71,0x65,0x99,0x9B,0x6F,0x3A,0x1C,0x49,0xE3,0xAF,0x1F,
        0xC6,0xA5,0x79,0xFE,0xAE,0xA1,0xCA,0x59,0x3C,0xEE,0xC1,0x02,0xBD,0x2B,0x8E,0xC5,
        0x7D,0x38,0x80,0x8F,0x72,0xF3,0x86,0x5D,0xF4,0x20,0x0A,0x5B,0xA0,0xE3,0x85,0xB5,
        0x67,0x43,0x96,0xBB,0x75,0x86,0x8D,0x7E,0x7E,0xE6,0xAA,0x18,0x57,0xC4,0xAA,0x87,
        0xDC,0x74,0x05,0xAA,0xBD,0x5E,0x4F,0xA9,0xB5,0x5E,0xC5,0xE8,0x11,0x6D,0x68,0x89,
        0x17,0x7C,0x10,0x05,0xA2,0xBA,0x43,0x01,0xD6,0xFD,0x26,0x19,0x57,0xFA,0x4D,0x01,
        0xB0,0xED,0x3A,0x55,0xEB,0x65,0x8E,0xD1,0x58,0x27,0xAD,0xA1,0x5E,0x57,0x3F,0xA0,
        0xEF,0x59,0x3E,0xA4,0xEB,0x12,0x15,0x60,0xBE,0x95,0x61,0x0B,0x98,0xF5,0xF4,0x12,
        0x1C,0xD8,0x62,0x3F,0xFD,0xCF,0x01,0x3A,0xE7,0xC2,0x19,0x38,0x6C,0xC3,0x90,0x3E,
    ];

    private static readonly Encoding ExtensionEncoding = CodePagesEncodingProvider.Instance.GetEncoding(932)!;
    private static readonly byte[] PinPointMap = BuildPinPointMap();

    internal static void DecryptStateless(Xp3ClassicKind kind, Xp3EntryContext entry, byte[] bytes,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        uint hash = entry.Hash;
        byte low = (byte)hash;
        switch (kind)
        {
            case Xp3ClassicKind.FlyingShineCrypt:
                DecryptFlyingShine(bytes, hash, token);
                break;
            case Xp3ClassicKind.AppliqueCrypt:
                XorUniform(bytes, (byte)(hash >> 12), Math.Min(5, bytes.Length), bytes.Length, token);
                break;
            case Xp3ClassicKind.DieselmineCrypt:
                DecryptDieselmine(bytes, low, token);
                break;
            case Xp3ClassicKind.PoringSoftCrypt:
                XorUniform(bytes, (byte)~(hash + 1), 0, bytes.Length, token);
                break;
            case Xp3ClassicKind.SourireCrypt:
                XorUniform(bytes, (byte)(low ^ 0xcd), 0, bytes.Length, token);
                break;
            case Xp3ClassicKind.NatsupochiCrypt:
                XorUniform(bytes, (byte)(hash >> 3), 0, bytes.Length, token);
                break;
            case Xp3ClassicKind.NephriteCrypt:
            case Xp3ClassicKind.DameganeCrypt:
                DecryptAlternating(bytes, low, kind == Xp3ClassicKind.NephriteCrypt, token);
                break;
            case Xp3ClassicKind.PinPointCrypt:
                for (int i = 0; i < bytes.Length; i++)
                {
                    if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
                    bytes[i] = PinPointMap[bytes[i]];
                }
                break;
            case Xp3ClassicKind.HighRunningCrypt:
                if (low == 0) break;
                for (int i = 0; i < bytes.Length; i++)
                {
                    if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
                    if (i % low != 0) bytes[i] ^= low;
                }
                break;
            case Xp3ClassicKind.MizukakeCrypt:
                if (bytes.Length > 0x103) bytes[0x103]--;
                XorUniform(bytes, 0xb6, 0, bytes.Length, token);
                if (bytes.Length > 0x83) bytes[0x83] ^= 3;
                if (bytes.Length > 0x3f82) bytes[0x3f82] ^= 1;
                break;
            case Xp3ClassicKind.AlteredPinkCrypt:
                XorCycle(bytes, AlteredPinkMask, 0, bytes.Length, token);
                break;
            case Xp3ClassicKind.ExaCrypt:
                XorCycle(bytes, [low, (byte)(hash >> 1), (byte)(hash >> 2), (byte)(hash >> 3), (byte)(hash >> 4)],
                    0, bytes.Length, token);
                break;
            case Xp3ClassicKind.FateCrypt:
                XorUniform(bytes, 0x36, 0, bytes.Length, token);
                if (bytes.Length > 0x13) bytes[0x13] ^= 1;
                if (bytes.Length > 0x2ea29) bytes[0x2ea29] ^= 3;
                break;
            case Xp3ClassicKind.HaikuoCrypt:
                XorUniform(bytes, (byte)(hash ^ (hash >> 8)), 0, bytes.Length, token);
                break;
            case Xp3ClassicKind.HibikiCrypt:
                DecryptHibiki(bytes, hash, token);
                break;
            case Xp3ClassicKind.Kano2Crypt:
                // The reference phases by destination buffer position. The full entry buffer starts at zero.
                for (long i = 0; i < bytes.Length; i += 8)
                {
                    if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
                    bytes[i] ^= low;
                }
                break;
            case Xp3ClassicKind.MiburoCrypt:
                DecryptMiburo(bytes, hash, token);
                break;
            case Xp3ClassicKind.OkibaCrypt:
                int okibaStart = Math.Min(101, bytes.Length);
                XorUniform(bytes, (byte)(hash >> 4), 0, okibaStart, token);
                XorCycle(bytes, [(byte)(hash >> 8), low, (byte)(hash >> 24), (byte)(hash >> 16)],
                    okibaStart, bytes.Length, token);
                break;
            case Xp3ClassicKind.SeitenCrypt:
                DecryptSeiten(bytes, hash, token);
                break;
            case Xp3ClassicKind.SyangrilaSmartCrypt:
                DecryptSyangrila(bytes, hash, token);
                break;
            case Xp3ClassicKind.TokidokiCrypt:
                DecryptTokidoki(entry.Name, bytes, token);
                break;
            case Xp3ClassicKind.CzCrypt:
                // The abstract GARbro base specifies only the post-decryption entry filter.
                break;
            case Xp3ClassicKind.KissCrypt:
                uint kissKey = hash ^ (hash >> 19) ^ 0x4a9eeff0;
                for (long i = 0; i < bytes.Length; i += 16)
                {
                    if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
                    bytes[i] ^= (byte)(kissKey ^ (uint)i);
                }
                break;
            default:
                throw new InvalidDataException($"Unknown XP3 classic stateless cipher: {kind}");
        }
    }

    private static void XorUniform(byte[] bytes, byte mask, int start, int end, CancellationToken token)
    {
        if (mask == 0) return;
        for (int i = start; i < end;)
        {
            token.ThrowIfCancellationRequested();
            int stop = i + Math.Min(64 * 1024, end - i);
            for (; i < stop; i++) bytes[i] ^= mask;
        }
    }

    private static void XorCycle(byte[] bytes, ReadOnlySpan<byte> key, int start, int end, CancellationToken token)
    {
        int phase = 0;
        for (int i = start; i < end; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            bytes[i] ^= key[phase++];
            if (phase == key.Length) phase = 0;
        }
    }

    private static void DecryptFlyingShine(byte[] bytes, uint hash, CancellationToken token)
    {
        int shift = (byte)hash;
        int rotate = (shift == 0 ? 15 : shift) & 7;
        byte mask = (byte)(hash >> 8);
        if (mask == 0) mask = 0xf0;
        for (int i = 0; i < bytes.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            int value = bytes[i] ^ mask;
            bytes[i] = (byte)((value >> rotate) | (value << (8 - rotate)));
        }
    }

    private static void DecryptDieselmine(byte[] bytes, byte key, CancellationToken token)
    {
        int second = Math.Min(123, bytes.Length);
        int third = Math.Min(246, bytes.Length);
        int fourth = Math.Min(369, bytes.Length);
        XorUniform(bytes, (byte)(21 * key), 0, second, token);
        for (int i = second; i < third; i++) bytes[i] = (byte)(bytes[i] - 32 * key);
        XorUniform(bytes, (byte)(43 * key), third, fourth, token);
        for (int i = fourth; i < bytes.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            bytes[i] = (byte)(bytes[i] - 54 * key);
        }
    }

    private static byte[] BuildPinPointMap()
    {
        var table = new byte[256];
        for (int i = 0; i < table.Length; i++)
        {
            int rotate = BitOperations.PopCount((uint)i);
            table[i] = (byte)((i << rotate) | (i >> (8 - rotate)));
        }
        return table;
    }

    private static void DecryptAlternating(byte[] bytes, byte hash, bool hashOnEven, CancellationToken token)
    {
        int hashParity = hashOnEven ? 0 : 1;
        for (int i = 0; i < bytes.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            bytes[i] ^= (i & 1) == hashParity ? hash : (byte)i;
        }
    }

    private static void DecryptHibiki(byte[] bytes, uint hash, CancellationToken token)
    {
        byte first = (byte)(hash >> 5), second = (byte)(hash >> 8);
        int start = Math.Min(101, bytes.Length);
        XorUniform(bytes, first, 0, start, token);
        for (int i = start; i < bytes.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            bytes[i] ^= (i & 4) != 0 ? first : second;
        }
    }

    private static void DecryptMiburo(byte[] bytes, uint hash, CancellationToken token)
    {
        Span<byte> key = stackalloc byte[29];
        uint state = (hash & 0x1fffffff) | ((hash & 1) << 29);
        for (int i = 0; i < key.Length; i++)
        {
            key[i] = (byte)state;
            state = (state >> 8) | ((state << 21) & 0xff000000);
        }
        XorCycle(bytes, key, 0, bytes.Length, token);
    }

    private static void DecryptSeiten(byte[] bytes, uint hash, CancellationToken token)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            uint key = hash ^ (uint)i;
            byte value = bytes[i];
            if ((key & 2) != 0)
            {
                int shift = (int)key & 0x18;
                value ^= (byte)((key >> shift) | (key >> (shift & 8)));
            }
            if ((key & 4) != 0) value += (byte)key;
            if ((key & 8) != 0) value -= (byte)(key >> ((int)key & 0x10));
            bytes[i] = value;
        }
    }

    private static void DecryptSyangrila(byte[] bytes, uint hash, CancellationToken token)
    {
        byte mask = (byte)(hash >> 5);
        int start = Math.Min(101, bytes.Length);
        XorUniform(bytes, (byte)(hash >> 4), 0, start, token);
        // Absolute offsets 101, 102 and 103 select key slots 1, 2 and 3.
        XorCycle(bytes, [mask, (byte)(hash >> 7), (byte)(hash >> 1), mask], start, bytes.Length, token);
    }

    private static void DecryptTokidoki(string name, byte[] bytes, CancellationToken token)
    {
        string ext = Path.GetExtension(name).ToLowerInvariant();
        Span<byte> encoded = stackalloc byte[16];
        encoded.Clear();
        ExtensionEncoding.GetBytes(ext.AsSpan(0, Math.Min(4, ext.Length)), encoded);
        for (int i = 0; i < 4; i++) encoded[i] = (byte)~encoded[i];
        int limit = ext.Length != 0 && ".asd.tjs.ks".Contains(ext, StringComparison.Ordinal)
            ? bytes.Length : Math.Min(256, bytes.Length);
        XorCycle(bytes, encoded[..4], 0, limit, token);
    }
}

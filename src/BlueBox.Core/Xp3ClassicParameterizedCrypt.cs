// Adapted from morkt/GARbro, ArcFormats/KiriKiri/CryptAlgorithms.cs.
// XorHash, NinkiSeiyuu and Croix follow the GARbro2 v2.0.0 static IL.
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

using System.Buffers.Binary;

namespace BlueBox.Core;

internal sealed partial record Xp3ClassicParameters
{
    public byte? Key { get; init; }
    public uint? Seed { get; init; }
    public int? Mask { get; init; }
    public byte[]? KeySeq { get; init; }
    public uint? KeyXor { get; init; }
    public byte? FirstXor { get; init; }
    public byte? ZeroXor { get; init; }
    public ulong? NinkiKey1 { get; init; }
    public ulong? NinkiKey2 { get; init; }
    public ulong? NinkiKey3 { get; init; }
    public byte[]? Table2 { get; init; }
    public byte[]? Table3 { get; init; }
    public uint[]? HashTable { get; init; }
    public byte[]? KeyTable { get; init; }
    public ulong? SignatureDataChecksum { get; init; }
    public byte[]? Key1 { get; init; }
    public uint[]? Key2 { get; init; }
}

internal static partial class Xp3ClassicCrypt
{
    internal static bool ValidParameterized(Xp3ClassicParameters parameters) => parameters.Kind switch
    {
        Xp3ClassicKind.XorCrypt or Xp3ClassicKind.XorHashCrypt or Xp3ClassicKind.StripeCrypt =>
            parameters.Key.HasValue,
        Xp3ClassicKind.AkabeiCrypt or Xp3ClassicKind.MadoCrypt => parameters.Seed.HasValue,
        Xp3ClassicKind.SmxCrypt => parameters.KeySeq is { Length: >= 2 and <= 12288 } sequence &&
            parameters.Mask is >= 0 && parameters.Mask < sequence.Length - 1,
        Xp3ClassicKind.SmileCrypt => parameters.KeyXor.HasValue && parameters.FirstXor.HasValue &&
            parameters.ZeroXor.HasValue,
        Xp3ClassicKind.NinkiSeiyuuCrypt => parameters.NinkiKey1.HasValue && parameters.NinkiKey2.HasValue &&
            parameters.NinkiKey3.HasValue && parameters.Table2 is { Length: 64 } && parameters.Table3 is { Length: 64 },
        Xp3ClassicKind.PuCaCrypt => parameters.HashTable is { Length: <= 12288 } hashes &&
            parameters.KeyTable?.Length == hashes.Length,
        Xp3ClassicKind.CroixCrypt => parameters.SignatureDataChecksum.HasValue,
        Xp3ClassicKind.GensouCrypt => parameters.Key1 is { Length: 16 } && parameters.Key2 is { Length: 8192 },
        _ => false
    };

    internal static void DecryptParameterized(Xp3ClassicParameters parameters, Xp3EntryContext entry,
        byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        uint hash = entry.Hash;
        switch (parameters.Kind)
        {
            case Xp3ClassicKind.XorCrypt:
            case Xp3ClassicKind.XorHashCrypt:
                byte key = parameters.Key!.Value;
                if (parameters.Kind == Xp3ClassicKind.XorHashCrypt) key ^= (byte)hash;
                XorUniform(bytes, key, 0, bytes.Length, token);
                break;
            case Xp3ClassicKind.StripeCrypt:
                byte stripeKey = parameters.Key!.Value;
                for (int i = 0; i < bytes.Length; i++)
                {
                    if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
                    bytes[i] = (byte)((bytes[i] ^ stripeKey) + 1);
                }
                break;
            case Xp3ClassicKind.AkabeiCrypt:
            case Xp3ClassicKind.MadoCrypt:
                Span<byte> stream = stackalloc byte[parameters.Kind == Xp3ClassicKind.MadoCrypt ? 31 : 32];
                uint state = (hash ^ parameters.Seed!.Value) & 0x7fffffff;
                state |= state << 31;
                for (int i = 0; i < stream.Length; i++)
                {
                    stream[i] = (byte)state;
                    state = ((state & ~1U) << 23) | (state >> 8);
                }
                XorCycle(bytes, stream, 0, bytes.Length, token);
                break;
            case Xp3ClassicKind.SmxCrypt:
                byte[] sequence = parameters.KeySeq!;
                int mask = parameters.Mask!.Value;
                for (int i = 0; i < bytes.Length; i++)
                {
                    if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
                    bytes[i] ^= (byte)(hash >> sequence[i <= 100 ? 0 : (i & mask) + 1]);
                }
                break;
            case Xp3ClassicKind.SmileCrypt:
                hash ^= parameters.KeyXor!.Value;
                byte folded = (byte)(hash ^ (hash >> 8) ^ (hash >> 16) ^ (hash >> 24));
                if (bytes.Length > 0) bytes[0] ^= (byte)hash == 0 ? parameters.FirstXor!.Value : (byte)hash;
                XorUniform(bytes, folded == 0 ? parameters.ZeroXor!.Value : folded, 0, bytes.Length, token);
                break;
            case Xp3ClassicKind.PuCaCrypt:
                DecryptPuCa(parameters, hash, bytes, token);
                break;
            case Xp3ClassicKind.CroixCrypt:
            case Xp3ClassicKind.NinkiSeiyuuCrypt:
                DecryptNinkiOrCroix(parameters, hash, bytes, token);
                break;
            case Xp3ClassicKind.GensouCrypt:
                for (int i = 0; i < bytes.Length; i++)
                {
                    if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
                    uint word = parameters.Key2![(ushort)i >> 3];
                    uint nibble = (word >> ((i & 7) * 4)) & 15;
                    bytes[i] ^= (byte)(parameters.Key1![nibble] ^ ((word ^ hash) >> ((i & 3) * 8)));
                }
                break;
            default:
                throw new InvalidDataException("未知 XP3 参数加密类型。");
        }
    }

    private static void DecryptPuCa(Xp3ClassicParameters parameters, uint hash, byte[] bytes, CancellationToken token)
    {
        int index = Array.IndexOf(parameters.HashTable!, hash);
        if (index >= 0)
        {
            XorUniform(bytes, parameters.KeyTable![index], 0, bytes.Length, token);
            return;
        }

        Span<byte> table = stackalloc byte[32];
        for (int i = 0; i < table.Length; i += 4)
        {
            hash = (hash & 0x7fffffff) | (hash << 31);
            BinaryPrimitives.WriteUInt32LittleEndian(table[i..], hash);
            hash >>= 1;
        }
        for (int i = 0; i < bytes.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            bytes[i] ^= (byte)(~table[(i >> 5) & 31] ^ table[i & 31]);
        }
    }

    private static void DecryptNinkiOrCroix(Xp3ClassicParameters parameters, uint hash, byte[] bytes,
        CancellationToken token)
    {
        Span<byte> add = stackalloc byte[61];
        uint tweak = 0;
        if (parameters.Kind == Xp3ClassicKind.CroixCrypt)
        {
            // The custom CRC and Adler permutations in CroixCrypt.Decrypt (IL_0000..0144)
            // depend only on the fixed IV and CRC seed. Fold them before applying the profile.
            const ulong checksumMask = 0xa457cd32f965c5d6UL;
            tweak = (uint)((parameters.SignatureDataChecksum!.Value ^ checksumMask) >> 17);
            // The two 61-bit registers have identical rotation, so track their XOR.
            ulong register = unchecked(0xa5665a5f061ec576UL + 0xe51804dae70d133eUL) & 0x1fffffffffffffffUL;
            for (int i = 0; i < add.Length; i++)
            {
                add[i] = (byte)(register ^ tweak);
                register = ((register >> 8) | ((register & 255) << 53)) ^ tweak;
            }
        }
        else
        {
            // The constructor expands the three seeds into two serialized tables.
            for (int i = 0; i < add.Length; i++)
                add[i] = (byte)(parameters.Table2![i] ^ parameters.Table3![i]);
        }

        Span<byte> xor = stackalloc byte[31];
        uint state = hash & 0x7fffffff;
        for (int i = 0; i < xor.Length; i++)
        {
            xor[i] = (byte)state;
            state = ((state >> 8) | ((uint)xor[i] << 23)) ^ tweak;
        }
        for (int i = 0; i < bytes.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            uint value = bytes[i];
            if (parameters.Kind == Xp3ClassicKind.CroixCrypt)
            {
                // Both offset XORs use the logical start of the complete payload (zero).
                int shift = (i & 3) * 8;
                value ^= (hash ^ tweak ^ 0x15c3f972U) >> shift;
                value = value - (0xe3ad9acbU >> shift) + (0xfecab9f2U >> shift);
                value ^= (hash ^ 0x27d3bca1U) >> shift;
                value = value - (0xe3779acbU >> shift) + (0xfdcab972U >> shift);
            }
            bytes[i] = (byte)((value ^ xor[i % 31]) + add[i % 61]);
        }
    }
}

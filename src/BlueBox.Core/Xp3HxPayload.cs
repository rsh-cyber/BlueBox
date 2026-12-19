// HxCrypt filter and PRNG derived from GARbro's HxCrypt.cs.
//
// Copyright (C) 2018 by morkt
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
using System.Numerics;
using System.Runtime.CompilerServices;

namespace BlueBox.Core;

internal static class Xp3HxPayload
{
    private static readonly ConditionalWeakTable<Xp3ModernParameters, CxExpression> Programs = new();

    internal static void Decrypt(Xp3ModernParameters profile, Xp3EntryContext entry, byte[] data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!entry.Protected || data.Length == 0) return;

        switch (profile.Kind)
        {
            case Xp3ModernKind.HxCrypt:
                DecryptHx(profile, entry, data, token);
                break;
            case Xp3ModernKind.HxCryptLite:
                DecryptLite(profile, entry.Hash, data, token);
                break;
            default:
                throw new InvalidDataException("未知的 XP3 Hx 载荷配置。");
        }
    }

    private static void DecryptHx(Xp3ModernParameters profile, Xp3EntryContext entry, Span<byte> data, CancellationToken token)
    {
        if (entry.Id is not { } id || entry.Key is not { } rawKey)
            throw new InvalidDataException("受保护的 HxCrypt 条目缺少 Hxv4 索引元数据。");

        ulong entryKey = (id & 0x1_0000_0000UL) == 0 ? rawKey ^ profile.FilterKey : rawKey;
        CxExpression program = Programs.GetValue(profile, CreateProgram);
        ulong headerFirst = ~Evaluate(program, (uint)~entryKey);
        ulong headerSecond = ~Evaluate(program, (uint)headerFirst);
        Span<byte> headerMask = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(headerMask, headerFirst);
        BinaryPrimitives.WriteUInt64BigEndian(headerMask[8..], headerSecond);
        XorHeader(data, 0, headerMask);

        uint split = unchecked((uint)profile.Offset + ((uint)(entryKey >> 16) & (uint)profile.Mask));
        DecryptSpans(data, split, Evaluate(program, (uint)entryKey), Evaluate(program, (uint)(entryKey >> 32)),
            zeroMask: 0xA5, applySparseBytes: true, token);
    }

    private static void DecryptLite(Xp3ModernParameters profile, uint hash, Span<byte> data, CancellationToken token)
    {
        CxExpression program = Programs.GetValue(profile, CreateProgram);
        if (profile.HeaderKey is { Length: >= 8 } headerKey)
        {
            uint mixed = hash ^ (hash << 13);
            mixed ^= mixed >> 17;
            mixed ^= mixed << 5;
            Span<byte> headerMask = stackalloc byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(headerMask,
                hash ^ BinaryPrimitives.ReadUInt32LittleEndian(headerKey.AsSpan(4)));
            BinaryPrimitives.WriteUInt32LittleEndian(headerMask[4..],
                mixed ^ BinaryPrimitives.ReadUInt32LittleEndian(headerKey));
            XorHeader(data, profile.HeaderSplitPosition, headerMask);
        }

        uint split = unchecked((uint)profile.Offset + (hash & (uint)profile.Mask));
        DecryptSpans(data, split, Evaluate(program, hash), Evaluate(program, hash ^ (hash >> 16)),
            zeroMask: 1, applySparseBytes: !profile.FileCryptFlag, token);
    }

    private static void XorHeader(Span<byte> data, long position, ReadOnlySpan<byte> mask)
    {
        if (position <= -mask.Length || position >= data.Length) return;
        int start = (int)Math.Max(0, position);
        int skip = start - (int)position;
        int count = Math.Min(mask.Length - skip, data.Length - start);
        for (int i = 0; i < count; i++)
            data[start + i] ^= mask[skip + i];
    }

    private static void DecryptSpans(Span<byte> data, uint splitPosition, ulong firstKey, ulong secondKey,
        byte zeroMask, bool applySparseBytes, CancellationToken token)
    {
        int split = (int)Math.Min((uint)data.Length, splitPosition);
        DecryptSpan(data[..split], 0, firstKey, zeroMask, applySparseBytes, token);
        DecryptSpan(data[split..], split, secondKey, zeroMask, applySparseBytes, token);
    }

    private static void DecryptSpan(Span<byte> data, int filePosition, ulong key, byte zeroMask,
        bool applySparseBytes, CancellationToken token)
    {
        byte mask = (byte)key;
        if (mask == 0) mask = zeroMask;
        for (int i = 0; i < data.Length;)
        {
            token.ThrowIfCancellationRequested();
            int end = i + Math.Min(64 * 1024, data.Length - i);
            for (; i < end; i++) data[i] ^= mask;
        }

        if (!applySparseBytes) return;
        int first = (ushort)(key >> 48);
        int second = (ushort)(key >> 32);
        if (first == second) second++;
        // Sparse positions are relative to the entry, including in the second span.
        first -= filePosition;
        second -= filePosition;
        if ((uint)first < (uint)data.Length) data[first] ^= (byte)(key >> 8);
        if ((uint)second < (uint)data.Length) data[second] ^= (byte)(key >> 16);
    }

    private static ulong Evaluate(CxExpression program, uint key)
    {
        var (value, positions) = program.Evaluate(key);
        return value | ((ulong)positions << 32);
    }

    private static CxExpression CreateProgram(Xp3ModernParameters profile)
    {
        // Lite may store more words, but the Cx VM masks every lookup with 0x3ff.
        var words = new uint[1024];
        if (profile.Table.Length < words.Length * sizeof(uint))
            throw new InvalidDataException("XP3 Hx 控制表长度异常。");

        for (int i = 0; i < words.Length; i++)
            words[i] = BinaryPrimitives.ReadUInt32LittleEndian(profile.Table.AsSpan(i * sizeof(uint)));

        Func<uint, Func<uint>>? createRandom = null;
        if (profile.Kind == Xp3ModernKind.HxCrypt)
        {
            createRandom = profile.RandomType == 0
                ? static seed => new HxRandom(seed).NextPlusPlus
                : static seed => new HxRandom(seed).NextStarStar;
        }
        else if (profile.RandomType != 0)
        {
            createRandom = static seed => ArchiveTwister.FromMt19937Seed(seed).Next;
        }
        return new CxExpression(words, profile.Leaves, profile.Pairs, profile.Singles, createRandom);
    }

    private sealed class HxRandom
    {
        private ulong first;
        private ulong second;

        internal HxRandom(uint seed)
        {
            ulong state = seed | ((ulong)~seed << 32);
            first = SplitMixNext(ref state);
            second = SplitMixNext(ref state);
        }

        internal uint NextPlusPlus()
        {
            uint result = unchecked((uint)(BitOperations.RotateLeft(first + second, 17) + first));
            ulong mixed = first ^ second;
            first = BitOperations.RotateLeft(first, 49) ^ mixed ^ (mixed << 21);
            second = BitOperations.RotateLeft(mixed, 28);
            return result;
        }

        internal uint NextStarStar()
        {
            uint result = unchecked((uint)(BitOperations.RotateLeft(5 * first, 7) * 9));
            ulong mixed = first ^ second;
            first = BitOperations.RotateLeft(first, 24) ^ mixed ^ (mixed << 16);
            second = BitOperations.RotateLeft(mixed, 37);
            return result;
        }

        private static ulong SplitMixNext(ref ulong state)
        {
            unchecked
            {
                state += 0x9E3779B97F4A7C15;
                ulong value = state;
                value = (value ^ (value >> 30)) * 0xBF58476D1CE4E5B9;
                value = (value ^ (value >> 27)) * 0x94D049BB133111EB;
                return value ^ (value >> 31);
            }
        }
    }
}

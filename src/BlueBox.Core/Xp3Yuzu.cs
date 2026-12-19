// Cx and YuzuSoft format algorithms based on GARbro by morkt.
// Copyright (C) 2014-2018 by morkt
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
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;

namespace BlueBox.Core;

internal static class Xp3Yuzu
{
    private const int MaxNameRecords = 200_000;
    private const int EncryptedNamePrefixLength = 0x100;
    private static readonly UnicodeEncoding NameEncoding = new(false, false, true);
    private static readonly ConditionalWeakTable<Xp3ModernParameters, CxExpression> Expressions = new();

    internal static void Decrypt(Xp3ModernParameters profile, Xp3EntryContext entry, byte[] data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        uint hash = entry.Hash;
        if (profile.Kind == Xp3ModernKind.YuzuCrypt)
        {
            uint folded = hash ^ 0x1ddb6e7au;
            byte mask = (byte)(folded ^ (folded >> 8) ^ (folded >> 16) ^ (folded >> 24));
            if (mask == 0) mask = 0xd0;
            for (int i = 0; i < data.Length;)
            {
                token.ThrowIfCancellationRequested();
                int end = i + Math.Min(64 * 1024, data.Length - i);
                for (; i < end; i++) data[i] ^= mask;
            }
            return;
        }

        var formula = Expressions.GetValue(profile, CreateExpression);
        if (profile.Kind == Xp3ModernKind.RiddleCxCrypt)
        {
            uint high = hash ^ (hash << 13);
            high ^= high >> 17;
            high ^= (high << 5) ^ profile.Key1;
            uint low = hash ^ profile.Key2;
            XorLittleEndian(data.AsSpan(0, Math.Min(8, data.Length)), ((ulong)high << 32) | low);
        }

        uint boundary = unchecked((hash & (uint)profile.Mask) + (uint)profile.Offset);
        int split = (int)Math.Min((uint)data.Length, boundary);
        CxMappedProfile.Transform(data, 0, split, formula.Evaluate(hash), token);
        CxMappedProfile.Transform(data, split, data.Length, formula.Evaluate(hash ^ (hash >> 16)), token);
    }

    private static CxExpression CreateExpression(Xp3ModernParameters profile)
    {
        if (profile.Table.Length != 4096) throw new InvalidDataException("XP3 Cx 控制表长度异常");
        var words = new uint[1024];
        for (int i = 0; i < words.Length; i++)
            words[i] = BinaryPrimitives.ReadUInt32LittleEndian(profile.Table.AsSpan(i * 4));
        Func<uint, Func<uint>>? createRandom = profile.Kind switch
        {
            Xp3ModernKind.SenrenCxCrypt => null,
            Xp3ModernKind.CabbageCxCrypt or Xp3ModernKind.NanaCxCrypt or Xp3ModernKind.RiddleCxCrypt
                => seed => CreateNanaRandom(seed, profile.RandomSeed),
            _ => throw new InvalidDataException("不支持的 XP3 Cx 配置类型"),
        };
        return new(words, profile.Leaves, profile.Pairs, profile.Singles, createRandom);
    }

    private static Func<uint> CreateNanaRandom(uint seed, uint randomSeed)
    {
        return () =>
        {
            uint value = seed ^ (seed << 17);
            seed = ~(value ^ ((value << 18) | (value >> 15)));
            randomSeed ^= randomSeed << 13;
            randomSeed ^= randomSeed >> 17;
            randomSeed ^= randomSeed << 5;
            return seed ^ randomSeed;
        };
    }

    internal static List<(uint Hash, string Name)> ReadNames(Xp3ModernParameters profile, byte[] block,
        int expectedExpandedBytes, int maxExpandedBytes, CancellationToken token) =>
        ReadNames(profile, block, expectedExpandedBytes, maxExpandedBytes, token, out _);

    internal static List<(uint Hash, string Name)> ReadNames(Xp3ModernParameters profile, byte[] block,
        int expectedExpandedBytes, int maxExpandedBytes, CancellationToken token, out int expandedBytes)
    {
        token.ThrowIfCancellationRequested();
        if (block.Length < 6 || expectedExpandedBytes < 0 || expectedExpandedBytes > maxExpandedBytes)
            throw new InvalidDataException("XP3 名称表压缩长度或展开长度无效");

        byte[]? prefix = null;
        if (profile.Kind is Xp3ModernKind.NanaCxCrypt or Xp3ModernKind.RiddleCxCrypt)
        {
            prefix = block.AsSpan(0, Math.Min(block.Length, EncryptedNamePrefixLength)).ToArray();
            TransformNameListPrefix(profile, prefix);
        }
        else if (profile.Kind is not (Xp3ModernKind.SenrenCxCrypt or Xp3ModernKind.CabbageCxCrypt))
            throw new InvalidDataException("配置不支持 XP3 外置名称表");

        var header = prefix ?? block;
        int cmf = header[0], flags = header[1];
        if ((cmf & 15) != 8 || (cmf >> 4) > 7 || (flags & 32) != 0 || ((cmf << 8) | flags) % 31 != 0)
            throw new InvalidDataException("XP3 名称表 zlib 头不匹配");

        using Stream input = prefix == null ? new MemoryStream(block, writable: false) : new NameBlockStream(block, prefix);
        if (expectedExpandedBytes > 0)
        {
            var expanded = new byte[expectedExpandedBytes];
            Xp3Archive.Inflate(input, block.Length, expanded, token);
            expandedBytes = expanded.Length;
            return ParseNames(expanded, token);
        }

        input.Position = input.Length - 4;
        Span<byte> trailer = stackalloc byte[4];
        input.ReadExactly(trailer);
        input.Position = 0;
        using var zip = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[Math.Min(64 * 1024, maxExpandedBytes)];
        while (output.Length < maxExpandedBytes)
        {
            token.ThrowIfCancellationRequested();
            int available = (int)Math.Min(buffer.Length, maxExpandedBytes - output.Length);
            int length = zip.Read(buffer.AsSpan(0, available));
            if (length == 0) break;
            output.Write(buffer, 0, length);
        }
        if (zip.ReadByte() != -1) throw new InvalidDataException("XP3 名称表超过索引展开上限");
        expandedBytes = (int)output.Length;
        ReadOnlySpan<byte> contents = output.GetBuffer().AsSpan(0, expandedBytes);
        if (MappedPayload.Adler(contents) != BinaryPrimitives.ReadUInt32BigEndian(trailer))
            throw new InvalidDataException("XP3 名称表 zlib 尾部校验不符");
        return ParseNames(contents, token);
    }

    // The inflater seeks for the trailer as well as reading the complete zlib block.
    // Only the prefix differs from the stored bytes, and candidates share the source block.
    private sealed class NameBlockStream(byte[] source, byte[] prefix) : Stream
    {
        private int offset;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => source.Length;
        public override long Position
        {
            get => offset;
            set => offset = value >= 0 && value <= Length ? (int)value : throw new ArgumentOutOfRangeException(nameof(value));
        }

        public override int Read(Span<byte> buffer)
        {
            int count = Math.Min(buffer.Length, source.Length - offset);
            int prefixBytes = Math.Clamp(prefix.Length - offset, 0, count);
            if (prefixBytes > 0) prefix.AsSpan(offset, prefixBytes).CopyTo(buffer);
            source.AsSpan(offset + prefixBytes, count - prefixBytes).CopyTo(buffer[prefixBytes..]);
            offset += count;
            return count;
        }

        public override int Read(byte[] buffer, int start, int count) => Read(buffer.AsSpan(start, count));
        public override long Seek(long offset, SeekOrigin origin) => Position = checked(offset + (origin switch
        {
            SeekOrigin.Begin => 0,
            SeekOrigin.Current => Position,
            SeekOrigin.End => Length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        }));
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static List<(uint Hash, string Name)> ParseNames(ReadOnlySpan<byte> remaining, CancellationToken token)
    {
        var names = new List<(uint Hash, string Name)>();
        int records = 0;
        while (!remaining.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            if (++records > MaxNameRecords || remaining.Length < 18)
                throw new InvalidDataException("XP3 名称表记录数量过多或头部截断");
            long size = BinaryPrimitives.ReadInt64LittleEndian(remaining[4..]);
            if (size < 6 || size > remaining.Length - 12)
                throw new InvalidDataException("XP3 名称表记录越界");
            uint hash = BinaryPrimitives.ReadUInt32LittleEndian(remaining[12..]);
            int length = BinaryPrimitives.ReadInt16LittleEndian(remaining[16..]);
            if (length < 0 || length > 4096 || length * 2 > size - 6)
                throw new InvalidDataException("XP3 名称表记录字符串长度无效");
            if (length != 0)
            {
                string name = NameEncoding.GetString(remaining.Slice(18, length * 2));
                if (name.Contains('\0')) throw new InvalidDataException("XP3 名称表记录包含空字符");
                names.Add((hash, name));
            }
            remaining = remaining[(12 + (int)size)..];
        }
        return names;
    }

    internal static void TransformNameListPrefix(Xp3ModernParameters profile, Span<byte> bytes)
    {
        if (profile.Kind is Xp3ModernKind.SenrenCxCrypt or Xp3ModernKind.CabbageCxCrypt) return;
        if (profile.NameListKey is not { Length: >= 6 } key)
            throw new InvalidDataException("XP3 名称表缺少配置参数");

        Span<byte> prefix = bytes[..Math.Min(bytes.Length, EncryptedNamePrefixLength)];
        if (profile.Kind == Xp3ModernKind.NanaCxCrypt)
            TransformNana(prefix, key);
        else if (profile.Kind == Xp3ModernKind.RiddleCxCrypt)
            TransformRiddle(prefix, key, profile.Table);
        else
            throw new InvalidDataException("配置不支持 XP3 外置名称表");
    }

    // Speck64/128 in counter mode. Only the first 256 compressed bytes are protected.
    private static void TransformNana(Span<byte> data, uint[] key)
    {
        Span<uint> lanes = stackalloc uint[3] { key[1], key[2], key[3] };
        Span<uint> roundKeys = stackalloc uint[27];
        roundKeys[0] = key[0];
        for (int round = 0; round < roundKeys.Length - 1; round++)
        {
            int lane = round % lanes.Length;
            uint next = unchecked(BitOperations.RotateRight(lanes[lane], 8) + roundKeys[round]) ^ (uint)round;
            roundKeys[round + 1] = next ^ BitOperations.RotateLeft(roundKeys[round], 3);
            lanes[lane] = next;
        }

        ulong nonce = ((ulong)key[5] << 32) | key[4];
        ulong counter = 1;
        for (int start = 0; start < data.Length; start += 8)
        {
            ulong input = counter++ ^ nonce;
            uint low = (uint)input;
            uint high = (uint)(input >> 32);
            foreach (uint roundKey in roundKeys)
            {
                high = unchecked(BitOperations.RotateRight(high, 8) + low) ^ roundKey;
                low = BitOperations.RotateLeft(low, 3) ^ high;
            }
            XorLittleEndian(data.Slice(start, Math.Min(8, data.Length - start)), ((ulong)high << 32) | low);
        }
    }

    // ChaCha8 with the archive's complemented constants and control-table key words.
    private static void TransformRiddle(Span<byte> data, uint[] key, byte[] table)
    {
        if (table.Length < 32) throw new InvalidDataException("XP3 Riddle 控制表长度异常");
        Span<uint> seed = stackalloc uint[16];
        for (int i = 0; i < 4; i++) seed[i] = ~key[i];
        for (int i = 0; i < 8; i++) seed[4 + i] = ~BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(i * 4));
        seed[13] = 0;
        seed[14] = key[4];
        seed[15] = key[5];
        Span<uint> state = stackalloc uint[16];
        Span<byte> keyStream = stackalloc byte[64];
        for (int start = 0; start < data.Length; start += keyStream.Length)
        {
            seed[12] = (uint)(start / keyStream.Length);
            seed.CopyTo(state);
            for (int round = 0; round < 4; round++)
            {
                QuarterRound(ref state[0], ref state[4], ref state[8], ref state[12]);
                QuarterRound(ref state[1], ref state[5], ref state[9], ref state[13]);
                QuarterRound(ref state[2], ref state[6], ref state[10], ref state[14]);
                QuarterRound(ref state[3], ref state[7], ref state[11], ref state[15]);
                QuarterRound(ref state[0], ref state[5], ref state[10], ref state[15]);
                QuarterRound(ref state[1], ref state[6], ref state[11], ref state[12]);
                QuarterRound(ref state[2], ref state[7], ref state[8], ref state[13]);
                QuarterRound(ref state[3], ref state[4], ref state[9], ref state[14]);
            }
            for (int i = 0; i < state.Length; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(keyStream[(i * 4)..], unchecked(state[i] + seed[i]));
            var chunk = data.Slice(start, Math.Min(keyStream.Length, data.Length - start));
            for (int i = 0; i < chunk.Length; i++) chunk[i] ^= keyStream[i];
        }
    }

    private static void QuarterRound(ref uint a, ref uint b, ref uint c, ref uint d)
    {
        unchecked
        {
            a += b;
            d = BitOperations.RotateLeft(d ^ a, 16);
            c += d;
            b = BitOperations.RotateLeft(b ^ c, 12);
            a += b;
            d = BitOperations.RotateLeft(d ^ a, 8);
            c += d;
            b = BitOperations.RotateLeft(b ^ c, 7);
        }
    }

    private static void XorLittleEndian(Span<byte> data, ulong key)
    {
        for (int i = 0; i < data.Length; i++, key >>= 8) data[i] ^= (byte)key;
    }
}

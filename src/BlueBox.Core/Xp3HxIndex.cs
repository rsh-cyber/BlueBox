// Hx index layout and ChaCha20 adapted from GARbro's ArcFormats/KiriKiri/HxCrypt.cs.
// https://github.com/kyororay/GARbro/blob/master/ArcFormats/KiriKiri/HxCrypt.cs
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
using System.IO.Compression;
using System.Numerics;
using System.Text;

namespace BlueBox.Core;

internal static class Xp3HxIndex
{
    private const int EncryptedOffset = 16;
    private const int SizePrefixLength = 4;
    private const int MaxNamesBytes = 16 * 1024 * 1024;
    private const byte ArrayTag = 0x81;
    private const byte HashTag = 0x03;

    internal sealed record Member(string? Name, ulong Id, ulong Key);

    internal static Dictionary<string, Member> Read(Xp3ModernParameters profile, string archivePath,
        string archiveName, ReadOnlySpan<byte> block, int maxExpandedBytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (block.Length < EncryptedOffset + SizePrefixLength + 6 || maxExpandedBytes < 5)
            throw new InvalidDataException("Hxv4 索引长度或预算异常。");

        string name = Path.GetFileName(archiveName);
        var specific = profile.IndexKeys?.GetValueOrDefault(name)
            ?? profile.IndexKeys?.GetValueOrDefault(Path.GetFileNameWithoutExtension(name));
        byte[]? key = specific?.Key1 ?? profile.IndexKey1;
        byte[]? nonce = specific?.Key2 ?? profile.IndexKey2;
        if (key is not { Length: 32 } || nonce is not { Length: 16 })
            throw new InvalidDataException("缺少该封包的 Hxv4 索引参数。");

        // Check the first block before allocating an index buffer for a candidate profile.
        Span<byte> probe = stackalloc byte[SizePrefixLength + 2];
        block.Slice(EncryptedOffset, probe.Length).CopyTo(probe);
        Xp3HxChaCha.Apply(key, nonce, 1, probe, token);
        uint declaredSize = BinaryPrimitives.ReadUInt32LittleEndian(probe);
        int header = BinaryPrimitives.ReadUInt16BigEndian(probe[SizePrefixLength..]);
        if (declaredSize < 5 || declaredSize > maxExpandedBytes || (probe[4] & 0x0F) != 8 ||
            (probe[4] >> 4) > 7 || (probe[5] & 0x20) != 0 || header % 31 != 0)
            throw new InvalidDataException("Hxv4 索引密钥、zlib 头或展开长度不符。");

        byte[] encrypted = block[EncryptedOffset..].ToArray();
        Xp3HxChaCha.Apply(key, nonce, 1, encrypted, token);
        byte[] plain = Inflate(encrypted, (int)declaredSize, token);
        var reader = new IndexReader(plain, token);
        int directoryCount = reader.ReadPairCount();
        string root = Path.GetDirectoryName(Path.GetFullPath(archivePath))!;
        string namesFile = string.IsNullOrEmpty(profile.NamesFile) ? "HxNames.lst" : profile.NamesFile;
        var names = ReadNames(root, namesFile, Math.Min(MaxNamesBytes, maxExpandedBytes), token);
        var result = new Dictionary<string, Member>(StringComparer.Ordinal);
        int nameCharsRemaining = maxExpandedBytes / sizeof(char);
        for (int i = 0; i < directoryCount; i++)
        {
            ReadOnlySpan<byte> pathHash = reader.ReadHash(8);
            string? directory = names?.GetValueOrDefault(Convert.ToHexString(pathHash));
            int entryCount = reader.ReadPairCount();
            for (int j = 0; j < entryCount; j++)
            {
                ReadOnlySpan<byte> nameHash = reader.ReadHash(32);
                int fields = reader.ReadArrayCount();
                if (fields < 2) throw new InvalidDataException("Hxv4 索引条目缺少编号或键值。");
                ulong id = reader.ReadInteger();
                ulong entryKey = reader.ReadInteger();
                for (int k = 2; k < fields; k++) reader.SkipObject();

                string? fileName = directory == null ? null : names?.GetValueOrDefault(Convert.ToHexString(nameHash));
                if (fileName != null && !string.IsNullOrEmpty(directory))
                {
                    int length = directory.Length + 1 + fileName.Length;
                    if (length > nameCharsRemaining) fileName = null;
                    else
                    {
                        nameCharsRemaining -= length;
                        fileName = directory + "/" + fileName;
                    }
                }
                if (!result.TryAdd(UnicodeName(unchecked((uint)id)), new(fileName, id, entryKey)))
                    throw new InvalidDataException("Hxv4 索引条目编号重复。");
            }
        }
        if (!reader.AtEnd) throw new InvalidDataException("Hxv4 索引对象之后有多余数据。");
        return result;
    }

    private static byte[] Inflate(byte[] decrypted, int length, CancellationToken token)
    {
        using var source = new MemoryStream(decrypted, SizePrefixLength, decrypted.Length - SizePrefixLength, writable: false);
        using var zip = new ZLibStream(source, CompressionMode.Decompress);
        byte[] output = GC.AllocateUninitializedArray<byte>(length);
        uint a = 1, b = 0;
        Span<byte> left = output;
        while (!left.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            // Bound each batch so the Adler-32 accumulators fit in 32 bits.
            int count = zip.Read(left[..Math.Min(left.Length, 5552)]);
            if (count == 0) throw new InvalidDataException("Hxv4 索引实际展开长度不足。");
            foreach (byte value in left[..count])
            {
                a += value;
                b += a;
            }
            a %= 65521;
            b %= 65521;
            left = left[count..];
        }
        uint expected = BinaryPrimitives.ReadUInt32BigEndian(decrypted.AsSpan(decrypted.Length - 4));
        if (zip.ReadByte() != -1 || (b << 16 | a) != expected)
            throw new InvalidDataException("Hxv4 索引展开长度或尾部校验不符。");
        return output;
    }

    private static string UnicodeName(uint id)
    {
        Span<char> chars = stackalloc char[3];
        int length = 0;
        do
        {
            chars[length++] = (char)(0x5000 + (id & 0x3FFF));
            id >>= 14;
        } while (id != 0);
        return new string(chars[..length]);
    }

    internal static Dictionary<string, string?>? ReadTaskNames(string root, CancellationToken token) =>
        ReadNames(Path.GetFullPath(root), "HxNames.lst", MaxNamesBytes, token, strict: true);

    private static Dictionary<string, string?>? ReadNames(string root, string relative, int maxBytes,
        CancellationToken token, bool strict = false)
    {
        try
        {
            string sidecar = SafeFiles.Child(root, relative);
            string driveRoot = Path.GetPathRoot(root)!;
            SafeFiles.CheckProjectPath(driveRoot, sidecar);
            using var file = File.Open(sidecar, FileMode.Open, FileAccess.Read, FileShare.Read);
            SafeFiles.CheckProjectPath(driveRoot, sidecar);
            long length = file.Length;
            if (length <= 0 || length > maxBytes) return null;

            byte[] data = GC.AllocateUninitializedArray<byte>((int)length);
            for (int offset = 0; offset < data.Length;)
            {
                token.ThrowIfCancellationRequested();
                int count = Math.Min(data.Length - offset, 64 * 1024);
                file.ReadExactly(data.AsSpan(offset, count));
                offset += count;
            }

            using var text = new StreamReader(new MemoryStream(data, writable: false), new UTF8Encoding(false, true));
            var names = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            while (text.ReadLine() is { } line)
            {
                token.ThrowIfCancellationRequested();
                int colon = line.IndexOf(':');
                if (colon is not (16 or 64)) continue;
                string hash = line[..colon];
                if (!hash.All(char.IsAsciiHexDigit)) continue;
                if (strict && names.Count >= 400000) return null;
                if (line.Length - colon - 1 > 4096)
                {
                    if (strict) names[hash] = null;
                    continue;
                }

                string name = line[(colon + 1)..].Replace('\\', '/');
                if (colon != 16 || name.Length != 0)
                {
                    if (colon == 16) name = name.TrimEnd('/');
                    if (strict)
                    {
                        // An unsafe row must not be masked by a later valid spelling of the same hash.
                        if (!Xp3HxNameResolver.IsSafePath(name)) { names[hash] = null; continue; }
                    }
                    else
                    {
                        try { SafeFiles.Child(root, name); }
                        catch (InvalidDataException) { continue; }
                        if (name.Split('/').Any(part => part.Length > 255)) continue;
                    }
                }
                // Keep the conflict marker if a later row repeats an earlier value.
                if (!names.TryAdd(hash, name) && names[hash] != name) names[hash] = null;
            }
            return names;
        }
        // The filename list is optional. The index still carries each entry's ID and key.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    internal ref struct IndexReader(ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        private ReadOnlySpan<byte> remaining = bytes;
        internal bool AtEnd => remaining.IsEmpty;

        internal int ReadArrayCount()
        {
            if (Take(1)[0] != ArrayTag) throw new InvalidDataException("Hxv4 索引应包含数组。");
            return ReadCount(1);
        }

        internal int ReadPairCount()
        {
            int count = ReadArrayCount();
            if ((count & 1) != 0) throw new InvalidDataException("Hxv4 索引的成对数组长度不符。");
            return count / 2;
        }

        internal ReadOnlySpan<byte> ReadHash(int width)
        {
            if (Take(1)[0] != HashTag || ReadCount(1) != width)
                throw new InvalidDataException("Hxv4 索引哈希类型或长度异常。");
            return Take(width);
        }

        internal ulong ReadInteger()
        {
            if (Take(1)[0] is not (0x04 or 0x05)) throw new InvalidDataException("Hxv4 索引应包含 64 位整数。");
            return BinaryPrimitives.ReadUInt64BigEndian(Take(8));
        }

        internal void SkipObject(int depth = 0)
        {
            if (depth >= 32) throw new InvalidDataException("Hxv4 索引对象嵌套过深。");
            switch (Take(1)[0])
            {
                case 0:
                case 1:
                    break;
                case 0x02:
                    Take(ReadCount(2) * 2);
                    break;
                case 0x03:
                    Take(ReadCount(1));
                    break;
                case 0x04:
                case 0x05:
                    Take(8);
                    break;
                case ArrayTag:
                    int arrayCount = ReadCount(1);
                    for (int i = 0; i < arrayCount; i++) SkipObject(depth + 1);
                    break;
                case 0xC1:
                    int dictionaryCount = ReadCount(5);
                    for (int i = 0; i < dictionaryCount; i++)
                    {
                        Take(ReadCount(2) * 2);
                        SkipObject(depth + 1);
                    }
                    break;
                default:
                    throw new InvalidDataException("Hxv4 索引对象类型未知。");
            }
        }

        private int ReadCount(int minBytesPerItem)
        {
            int count = BinaryPrimitives.ReadInt32BigEndian(Take(4));
            if (count < 0 || count > remaining.Length / minBytesPerItem)
                throw new InvalidDataException("Hxv4 索引对象数量或长度越界。");
            return count;
        }

        private ReadOnlySpan<byte> Take(int length)
        {
            token.ThrowIfCancellationRequested();
            if (length > remaining.Length) throw new InvalidDataException("Hxv4 索引对象被截断。");
            ReadOnlySpan<byte> part = remaining[..length];
            remaining = remaining[length..];
            return part;
        }
    }
}

internal static class Xp3HxChaCha
{
    internal static void Apply(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ulong counter, Span<byte> data,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (key.Length != 32 || nonce.Length is not (8 or 16))
            throw new InvalidDataException("Hx ChaCha20 参数长度错误。");

        Span<uint> state = stackalloc uint[16];
        state[0] = 0x61707865;
        state[1] = 0x3320646E;
        state[2] = 0x79622D32;
        state[3] = 0x6B206574;
        for (int i = 0; i < 8; i++) state[i + 4] = BinaryPrimitives.ReadUInt32LittleEndian(key[(i * 4)..]);
        // Hx uses the original 64-bit ChaCha20 counter and the first eight nonce bytes.
        state[14] = BinaryPrimitives.ReadUInt32LittleEndian(nonce);
        state[15] = BinaryPrimitives.ReadUInt32LittleEndian(nonce[4..]);

        Span<uint> words = stackalloc uint[16];
        Span<byte> mask = stackalloc byte[64];
        while (!data.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            state[12] = unchecked((uint)counter);
            state[13] = (uint)(counter >> 32);
            state.CopyTo(words);
            for (int i = 0; i < 10; i++)
            {
                Quarter(ref words[0], ref words[4], ref words[8], ref words[12]);
                Quarter(ref words[1], ref words[5], ref words[9], ref words[13]);
                Quarter(ref words[2], ref words[6], ref words[10], ref words[14]);
                Quarter(ref words[3], ref words[7], ref words[11], ref words[15]);
                Quarter(ref words[0], ref words[5], ref words[10], ref words[15]);
                Quarter(ref words[1], ref words[6], ref words[11], ref words[12]);
                Quarter(ref words[2], ref words[7], ref words[8], ref words[13]);
                Quarter(ref words[3], ref words[4], ref words[9], ref words[14]);
            }
            for (int i = 0; i < words.Length; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(mask[(i * 4)..], unchecked(words[i] + state[i]));
            int count = Math.Min(data.Length, mask.Length);
            for (int i = 0; i < count; i++) data[i] ^= mask[i];
            data = data[count..];
            counter = unchecked(counter + 1);
        }
    }

    internal static void Quarter(ref uint a, ref uint b, ref uint c, ref uint d)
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
}

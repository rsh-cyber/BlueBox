// cZLIB entry filter derived from GARbro's CzCrypt.cs.
// Copyright (C) 2017 by morkt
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
using System.Security.Cryptography;

namespace BlueBox.Core;

internal static class Xp3ClassicEntryFilters
{
    private const uint CzMagic = 0xa590d7fd;
    private const int HeaderLength = 15;
    private const int TrailerLength = 5;
    private const int BlockLength = 16;
    private static readonly byte[] CzKey = Convert.FromHexString("9110FC75458FB5E6FEACBA447658C21A");

    internal static byte[]? TryDecodeCz(byte[] bytes, string entryName, int maxOutputBytes, CancellationToken token)
    {
        if (bytes.Length < HeaderLength + BlockLength + TrailerLength ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes) != CzMagic ||
            Path.GetExtension(entryName).ToLowerInvariant() is ".ogg" or ".opus" or ".wav" or ".mp3" or ".flac" or ".wma" or ".m4a")
            return null;

        byte type = (byte)(bytes[4] ^ 0x11);
        uint mask = 0xf29a1d9d ^ (type * 0x01010101u);
        uint unpacked = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(7)) ^ mask;
        uint packed = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(11)) ^ mask;
        if (maxOutputBytes < 0 || unpacked > (uint)maxOutputBytes || packed != bytes.Length - HeaderLength)
            return null;

        int paddedLength = (int)packed - TrailerLength;
        int padding = bytes[^5] ^ bytes[^4];
        if (paddedLength % BlockLength != 0 || padding >= BlockLength)
            return null;

        bool compressed = type == 'C';
        int bodyLength = paddedLength - padding;
        if (compressed ? bodyLength < 6 : bodyLength != unpacked)
            return null;

        token.ThrowIfCancellationRequested();
        Span<byte> iv = stackalloc byte[BlockLength];
        uint seed = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(bytes.Length - 4)) ^ 0xbfbfbfbf;
        BuildIv(seed, iv);
        try
        {
            using var cipher = Aes.Create();
            cipher.Key = CzKey;
            byte[] body = cipher.DecryptCbc(bytes.AsSpan(HeaderLength, paddedLength), iv, PaddingMode.None);
            if (body.AsSpan(bodyLength).IndexOfAnyExcept((byte)0) >= 0)
                return null;
            token.ThrowIfCancellationRequested();
            if (!compressed)
                return padding == 0 ? body : body.AsSpan(0, bodyLength).ToArray();

            using var input = new MemoryStream(body, 0, bodyLength, writable: false);
            var output = new byte[(int)unpacked];
            Xp3Archive.Inflate(input, bodyLength, output, token);
            return output;
        }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException or EndOfStreamException)
        {
            return null;
        }
    }

    private static void BuildIv(uint seed, Span<byte> iv)
    {
        uint first = 123456789, second = 972436830, third = 524018621, last = seed;
        for (int i = 0; i < iv.Length; i++)
        {
            uint mixed = first ^ (first << 11);
            first = second;
            second = third;
            third = last;
            last ^= mixed ^ ((mixed ^ (last >> 11)) >> 8);
            iv[i] = (byte)last;
        }
    }
}

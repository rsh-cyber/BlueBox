using System.Buffers.Binary;
using System.IO.Compression;

namespace BlueBox.Core;

internal static partial class SevenZipFormats
{
    private enum Method { Unknown, Copy, Deflate, Lzma1, Lzma2, Bcj, Bcj2, Aes }

    private static Method Codec(Coder coder) => (coder.MethodLength, coder.Method) switch
    {
        (1, 0) => Method.Copy,
        (3, 0x040108) => Method.Deflate,
        (3, 0x030101) => Method.Lzma1,
        (1, 0x21) => Method.Lzma2,
        (1, 4) or (4, 0x03030103) => Method.Bcj,
        (4, 0x0303011B) => Method.Bcj2,
        (4, 0x06F10701) => Method.Aes,
        _ => Method.Unknown
    };

    private static string MethodName(Coder coder) => Codec(coder) switch
    {
        Method.Lzma1 => "LZMA1",
        Method.Lzma2 => "LZMA2",
        Method.Bcj => "BCJ",
        Method.Bcj2 => "BCJ2",
        Method.Aes => "7zAES",
        Method.Unknown => MethodId(coder),
        var codec => codec.ToString()
    };

    private static string MethodId(Coder coder)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, coder.Method);
        return string.Join(':', bytes[^coder.MethodLength..].ToArray().Select(value => value.ToString("X2")));
    }

    private static string? FolderIssue(Folder folder, int limit, bool directory)
    {
        if (folder.Coders.Any(coder => Codec(coder) == Method.Aes))
            return directory ? "7z 加密目录需要密码。" : "7z 加密成员需要密码。";
        foreach (var coder in folder.Coders)
        {
            var codec = Codec(coder);
            if (codec == Method.Unknown) return "7z 未支持的 coder " + MethodId(coder) + "。";
            int properties = coder.Properties.Length;
            bool valid = codec switch
            {
                Method.Lzma1 => properties == 5 && coder.Properties.Span[0] < 225,
                Method.Lzma2 => properties == 1 && coder.Properties.Span[0] <= 40,
                Method.Bcj => properties is 0 or 4,
                _ => properties == 0
            };
            if (!valid) return "7z " + MethodName(coder) + " 属性无效。";
        }
        if (folder.Sizes.Any(size => size > limit) || folder.Packed.Any(pack => pack?.Length > limit * 2L) ||
            folder.Sizes.Sum() > limit * 2L || folder.Packed.Sum(pack => pack?.Length ?? 0) > limit * 2L)
            return "7z Folder 或打包流超出展开预算。";

        var last = folder.Coders[folder.Owners[folder.Final]];
        bool IsDirectLzma(int input)
        {
            int source = folder.Links[input];
            if (source < 0) return false;
            var coder = folder.Coders[folder.Owners[source]];
            return Codec(coder) is Method.Lzma1 or Method.Lzma2 && coder is { Inputs: 1, Outputs: 1 } &&
                folder.Packed[coder.Input] != null;
        }

        bool supported = Codec(last) switch
        {
            Method.Copy or Method.Deflate or Method.Lzma1 or Method.Lzma2 =>
                last is { Inputs: 1, Outputs: 1 } && folder.Coders.Length == 1,
            Method.Bcj => last is { Inputs: 1, Outputs: 1 } && IsDirectLzma(last.Input),
            Method.Bcj2 => last is { Inputs: 4, Outputs: 1 } && folder.Packed[last.Input + 3] != null &&
                Enumerable.Range(last.Input, 3).All(input => folder.Packed[input] != null || IsDirectLzma(input)),
            _ => false
        };
        return supported ? null : "7z 未支持的 coder 链：" + string.Join(" + ", folder.Coders.Select(MethodName)) + "。";
    }

    private static long FolderCost(Folder folder) =>
        Math.Max(folder.Sizes.Sum(), folder.Packed.Sum(pack => pack?.Length ?? 0));

    private static byte[] Expand(Stream source, Folder folder, CancellationToken token)
    {
        foreach (var packed in folder.Packed)
        {
            if (packed is not { Crc: uint expected } pack) continue;
            using var input = new ArchiveWindow(source, pack.Offset, pack.Length);
            var bytes = new byte[(int)Math.Min(pack.Length, 65536)];
            long remaining = pack.Length;
            uint digest = 0;
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(remaining, bytes.Length);
                input.ReadExactly(bytes.AsSpan(0, count));
                digest = Crc(bytes.AsSpan(0, count), digest);
                remaining -= count;
            }
            Require(digest == expected, "Pack CRC 校验失败。");
        }

        var result = DecodeCoder(source, folder, folder.Final, token);
        Require(folder.Crc is not uint crc || MatchesCrc(result, crc, token), "Folder CRC 校验失败。");
        return result;
    }

    private static byte[] DecodeCoder(Stream source, Folder folder, int output, CancellationToken token)
    {
        var coder = folder.Coders[folder.Owners[output]];
        var size = (int)folder.Sizes[output];
        var method = Codec(coder);
        if (method == Method.Bcj)
        {
            byte[] bytes = DecodeCoder(source, folder, folder.Links[coder.Input], token);
            Require(bytes.Length == size, "BCJ 流长度无效。");
            uint start = coder.Properties.IsEmpty ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(coder.Properties.Span);
            UndoBcj(bytes, start, token);
            return bytes;
        }
        if (method == Method.Bcj2)
        {
            var inputs = new byte[4][];
            long total = 0;
            for (int i = 0; i < inputs.Length; i++)
            {
                int input = coder.Input + i;
                int link = folder.Links[input];
                long length = link >= 0 ? folder.Sizes[link] : folder.Packed[input]!.Value.Length;
                total += length;
                Require(total <= ((long)size * 2) + 65536, "BCJ2 分支超出展开预算。");
                if (link >= 0)
                    inputs[i] = DecodeCoder(source, folder, link, token);
                else
                {
                    var pack = folder.Packed[input]!.Value;
                    using var data = new ArchiveWindow(source, pack.Offset, pack.Length);
                    inputs[i] = new byte[(int)length];
                    ReadExactly(data, inputs[i], token);
                }
            }
            return UndoBcj2(inputs, size, token);
        }

        var packed = folder.Packed[coder.Input]!.Value;
        using var window = new ArchiveWindow(source, packed.Offset, packed.Length);
        var outputBytes = new byte[size];
        switch (method)
        {
            case Method.Copy:
                Require(packed.Length == size, "Copy 长度与声明的展开长度不符。");
                ReadExactly(window, outputBytes, token);
                break;
            case Method.Deflate:
                using (var strict = new DeflateInput(window))
                using (var deflate = new DeflateStream(strict, CompressionMode.Decompress))
                {
                    ReadExactly(deflate, outputBytes, token);
                    Require(deflate.ReadByte() < 0 && window.Position == window.Length,
                        "Deflate 长度与声明的展开或打包长度不符。");
                }
                break;
            case Method.Lzma1:
            case Method.Lzma2:
                using (var input = new BufferedStream(window, 65536))
                using (var destination = new MemoryStream(outputBytes, writable: true))
                {
                    if (method == Method.Lzma1)
                        UnityFsLzma.DecodePackedTo(input, packed.Length, coder.Properties.Span, size, destination, token);
                    else
                        UnityFsLzma.DecodeLzma2To(input, packed.Length, coder.Properties.Span[0], size, destination, token);
                }
                break;
            default:
                throw Invalid("未支持的 coder " + MethodName(coder) + "。");
        }
        return outputBytes;
    }

    private static void ReadExactly(Stream source, Span<byte> bytes, CancellationToken token)
    {
        while (!bytes.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(bytes.Length, 65536);
            int read = source.Read(bytes[..count]);
            Require(read != 0, "载荷被截断或展开长度不足。");
            bytes = bytes[read..];
        }
    }

    // The branch mask tracks overlapping E8/E9 candidates. This follows the public-domain 7-Zip Bra86 filter.
    private static void UndoBcj(Span<byte> data, uint start, CancellationToken token)
    {
        int last = -4;
        int skipped = 0;
        int nextCancellation = 0;
        for (int i = 0; i + 4 < data.Length; i++)
        {
            if (i >= nextCancellation)
            {
                token.ThrowIfCancellationRequested();
                nextCancellation = i + 65536;
            }
            if ((data[i] & 0xFE) != 0xE8) continue;
            int gap = i - last;
            last = i;
            skipped = gap > 3 ? 0 : skipped >> gap;
            if (!IsSignByte(data[i + 4]) || (skipped != 0 &&
                (skipped > 4 || skipped == 3 || IsSignByte(data[i + 1 + (skipped >> 1)]))))
            {
                skipped |= 8;
                continue;
            }

            var operand = data.Slice(i + 1, 4);
            uint pc = unchecked(start + (uint)i + 5);
            uint address = unchecked(BinaryPrimitives.ReadUInt32LittleEndian(operand) - pc);
            int protectedBits = (skipped & 6) * 4;
            if (skipped != 0 && IsSignByte((byte)(address >> protectedBits)))
                address = unchecked((address ^ ((0x100u << protectedBits) - 1)) - pc);
            address = unchecked((address & 0xFFFFFF) | (0u - (address & 0x1000000)));
            BinaryPrimitives.WriteUInt32LittleEndian(operand, address);
            i += 4;
        }
    }

    private static bool IsSignByte(byte value) => value is 0 or 0xFF;

    // BCJ2's four streams and probability contexts are defined by the public-domain 7-Zip Bcj2 decoder.
    private static byte[] UndoBcj2(byte[][] inputs, int length, CancellationToken token)
    {
        byte[] body = inputs[0], calls = inputs[1], jumps = inputs[2];
        Require(calls.Length % 4 == 0 && jumps.Length % 4 == 0 &&
            (long)body.Length + calls.Length + jumps.Length == length, "BCJ2 分支对齐或长度无效。");
        var range = new UnityFsLzma.RangeDecoder(inputs[3]);
        var probabilities = new ushort[258];
        Array.Fill(probabilities, (ushort)1024);
        var result = new byte[length];
        int output = 0, call = 0, jump = 0;
        byte previous = 0;
        for (int i = 0; i < body.Length; i++)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            byte value = body[i];
            Require(output < result.Length, "BCJ2 超出声明的展开长度。");
            result[output++] = value;
            int model = value switch
            {
                0xE8 => 2 + previous,
                0xE9 => 1,
                _ when previous == 0x0F && (value & 0xF0) == 0x80 => 0,
                _ => -1
            };
            previous = value;
            if (model < 0 || range.Bit(probabilities, model) == 0) continue;
            Require(output <= result.Length - 4, "BCJ2 地址超出声明的展开长度。");
            uint address;
            if (value == 0xE8)
            {
                Require(call < calls.Length, "BCJ2 CALL 流被截断。");
                address = BinaryPrimitives.ReadUInt32BigEndian(calls.AsSpan(call, 4));
                call += 4;
            }
            else
            {
                Require(jump < jumps.Length, "BCJ2 JMP 流被截断。");
                address = BinaryPrimitives.ReadUInt32BigEndian(jumps.AsSpan(jump, 4));
                jump += 4;
            }
            output += 4;
            uint displacement = unchecked(address - (uint)output);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(output - 4, 4), displacement);
            previous = (byte)(displacement >> 24);
        }
        Require(output == result.Length && call == calls.Length && jump == jumps.Length && range.Finished,
            "BCJ2 分支未按声明长度结束。");
        return result;
    }

    // Keep the last byte separate so DeflateStream cannot buffer past a valid final block and hide trailing data.
    private sealed class DeflateInput(ArchiveWindow source) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => source.Length;
        public override long Position { get => source.Position; set => throw new NotSupportedException(); }
        public override int Read(byte[] bytes, int offset, int count) => Read(bytes.AsSpan(offset, count));
        public override int Read(Span<byte> bytes)
        {
            if (bytes.IsEmpty) return 0;
            long remaining = source.Length - source.Position;
            if (remaining == 0) throw Invalid("Deflate 流被截断。");
            int available = (int)Math.Min(bytes.Length, Math.Max(1, remaining - 1));
            int count = source.Read(bytes[..available]);
            if (count == 0) throw Invalid("Deflate 流被截断。");
            return count;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

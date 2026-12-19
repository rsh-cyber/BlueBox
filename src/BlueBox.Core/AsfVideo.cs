using System.Buffers.Binary;

namespace BlueBox.Core;

// File-backed ASF only. Validate stream descriptors and packet bounds without running a codec.
internal static class AsfVideo
{
    private static readonly byte[] Header = Convert.FromHexString("3026B2758E66CF11A6D900AA0062CE6C");
    private static readonly byte[] Properties = Convert.FromHexString("A1DCAB8C47A9CF118EE400C00C205365");
    private static readonly byte[] StreamProperties = Convert.FromHexString("9107DCB7B7A9CF118EE600C00C205365");
    private static readonly byte[] Video = Convert.FromHexString("C0EF19BC4D5BCF11A8FD00805F5C442B");
    private static readonly byte[] Data = Convert.FromHexString("3626B2758E66CF11A6D900AA0062CE6C");

    internal static bool HasHeader(ReadOnlySpan<byte> head) => head.StartsWith(Header);

    internal static ExternalMediaProbe.Media Inspect(Stream input, CancellationToken token)
    {
        input.Position = 0;
        Span<byte> buffer = stackalloc byte[129]; // Stream properties + video descriptor + BITMAPINFOHEADER
        Require(input.Length >= 80 && AudioProof.TryReadExactly(input, buffer[..30]) && HasHeader(buffer));
        ulong header = U64(buffer[16..]);
        uint count = U32(buffer[24..]);
        Require(header <= (ulong)(input.Length - 50) && count is > 0 and <= 4096 && buffer[28] == 1 && buffer[29] == 2);
        Span<byte> fileId = stackalloc byte[16];
        ulong packets = 0, at = 30;
        uint minimum = 0, maximum = 0;
        ExternalMediaProbe.Media? video = null;
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            input.Position = (long)at;
            Require(at + 24 <= header && AudioProof.TryReadExactly(input, buffer[..24]));
            ulong size = U64(buffer[16..]);
            Require(size >= 24 && size <= header - at);
            if (buffer.StartsWith(Properties))
            {
                Require(packets == 0 && size == 104 && AudioProof.TryReadExactly(input, buffer[24..104]));
                buffer[24..40].CopyTo(fileId);
                packets = U64(buffer[56..]);
                minimum = U32(buffer[92..]);
                maximum = U32(buffer[96..]);
                Require(U64(buffer[40..]) == (ulong)input.Length && packets > 0 && minimum > 0 && maximum >= minimum);
            }
            else if (buffer.StartsWith(StreamProperties))
            {
                Require(size >= 78 && AudioProof.TryReadExactly(input, buffer[24..78]));
                uint typeLength = U32(buffer[64..]);
                Require(78UL + typeLength + U32(buffer[68..]) == size && (buffer[72] & 127) != 0);
                if (buffer[24..].StartsWith(Video))
                {
                    Require(typeLength >= 51 && (buffer[73] & 128) == 0 && AudioProof.TryReadExactly(input, buffer[78..129]));
                    uint width = U32(buffer[78..]), height = U32(buffer[82..]);
                    ushort formatLength = BinaryPrimitives.ReadUInt16LittleEndian(buffer[87..]);
                    Require(width is > 0 and <= 32768 && height is > 0 and <= 32768 &&
                        formatLength + 11 <= typeLength && U32(buffer[89..]) >= 40 && U32(buffer[89..]) <= formatLength &&
                        U32(buffer[93..]) == width && Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(buffer[97..])) == height &&
                        BinaryPrimitives.ReadUInt16LittleEndian(buffer[101..]) == 1);
                    var codec = buffer[105..109];
                    bool wmv = codec.SequenceEqual("WMV1"u8) || codec.SequenceEqual("WMV2"u8) ||
                        codec.SequenceEqual("WMV3"u8) || codec.SequenceEqual("WVC1"u8);
                    video ??= new(wmv ? "wmv" : "asf", "video", "视频", wmv ? ".wmv" : ".asf", (int)width, (int)height);
                }
            }
            at += size;
        }
        input.Position = (long)at;
        Require(at == header && packets > 0 && AudioProof.TryReadExactly(input, buffer[..50]) && buffer.StartsWith(Data));
        ulong dataSize = U64(buffer[16..]);
        Require(dataSize > 50 && dataSize <= (ulong)input.Length - at && buffer[24..40].SequenceEqual(fileId) &&
            U64(buffer[40..]) == packets && buffer[48] == 1 && buffer[49] == 1);
        ulong bytes = dataSize - 50;
        Require(packets <= bytes / minimum && packets >= (bytes - 1) / maximum + 1);
        return video ?? throw new InvalidDataException("ASF 容器未找到有效视频流。");
    }

    private static uint U32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    private static ulong U64(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt64LittleEndian(bytes);

    private static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException("ASF/WMV 视频流头、数据包数量或文件长度不符。");
    }
}

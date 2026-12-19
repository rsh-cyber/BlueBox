using System.Buffers.Binary;
using System.Text.Json;

namespace BlueBox.Core;

// Layout follows GARbro2 ScxFormat (MIT). See Licenses/garbro2.txt.
internal static partial class ScriptPayloads
{
    private static ReadOnlySpan<byte> ScxMask => [0xa9, 0xb3, 0xf2, 0x87, 0xdc, 0xaf, 0x13, 0x67, 0xd5, 0x91, 0xec];

    private static Output ReadElfScx(byte[] source, CancellationToken token)
    {
        const int offsetTable = 40;
        const int rowSize = 216;
        var mask = ScxMask;
        for (int i = 8; i < source.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            source[i] ^= unchecked((byte)(mask[(i - 8) % mask.Length] + i - 8));
        }
        uint hash = Word(source, 4);
        uint rows = Word(source, 8), names = Word(source, 12), variables = Word(source, 16);
        uint backgrounds = Word(source, 20), characters = Word(source, 24);
        uint soundEffects = Word(source, 28), music = Word(source, 32), version = Word(source, 36);
        Check(rows <= 50000 && names <= 50000 && variables <= 50000 && backgrounds <= 50000 &&
            characters <= 50000 && soundEffects <= 50000 && music <= 50000);
        long recordsAt = offsetTable + rows * 4L + 28;
        long textStart = recordsAt + rows * rowSize + variables * 12L;
        Check(textStart <= source.Length);

        var output = new List<object>((int)rows);
        var strings = new Dictionary<uint, (string Text, int Length)>();
        long totalText = 0;
        for (int i = 0; i < rows; i++)
        {
            token.ThrowIfCancellationRequested();
            uint offset = Word(source, offsetTable + 4 * i);
            string text = "";
            if (offset != 0)
            {
                Check(offset >= textStart && offset < source.Length);
                if (!strings.TryGetValue(offset, out var entry))
                {
                    var encoded = source.AsSpan((int)offset);
                    int length = encoded.IndexOf((byte)0);
                    Check(length >= 0);
                    entry = (Japanese.GetString(encoded[..length]), length);
                    strings.Add(offset, entry);
                }
                totalText += entry.Length;
                Check(totalText <= Limit);
                text = entry.Text;
            }
            int at = (int)recordsAt + i * rowSize;
            output.Add(new
            {
                slot = i,
                offset,
                type = BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(at)),
                id = BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(at + 2)),
                flags = BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(at + 4)),
                previous = BinaryPrimitives.ReadInt16LittleEndian(source.AsSpan(at + 8)),
                next = BinaryPrimitives.ReadInt16LittleEndian(source.AsSpan(at + 10)),
                text
            });
        }
        return new(JsonSerializer.SerializeToUtf8Bytes(new
        {
            hash, version, names, variables, backgrounds, characters, soundEffects, music, rows = output
        }, DataJson.LineOptions), ".json");
    }

    private static uint Word(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
}

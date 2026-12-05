using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record Giga273Entry(string Name, int Offset, int Size, int Expanded);

    private static readonly Lazy<Dictionary<string,Giga273Entry[]>> Giga273Layouts = new(() =>
    {
        using var source = typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.Giga273Layouts")
            ?? throw new InvalidDataException("缺少 Giga 273 固定目录。");
        using var zipped = new GZipStream(source, CompressionMode.Decompress);
        var parsed = JsonSerializer.Deserialize<Dictionary<string,Giga273Entry[]>>(zipped)
            ?? throw new InvalidDataException("Giga 273 固定目录无法读取。");
        return new(parsed, StringComparer.OrdinalIgnoreCase);
    });

    private static void ReadGiga273(DirectoryReader reader)
    {
        if (!Giga273Layouts.Value.TryGetValue(reader.FileName, out var entries))
            throw new InvalidDataException("该 273 封包名称没有已登记的固定目录。");
        foreach (var entry in entries)
        {
            Check(entry.Expanded >= 0 && entry.Expanded <= LegacyCompression.MaxOutput);
            reader.Add(entry.Name, entry.Offset, entry.Size, entry.Expanded > 0 ? Storage.Giga273 : Storage.Plain, entry.Expanded);
        }
    }

    private static byte[] UnpackGiga273(ReadOnlySpan<byte> input, int size, CancellationToken token)
    {
        Check(input.Length >= 4 && size > 0 && size <= LegacyCompression.MaxOutput);
        int commands = BinaryPrimitives.ReadInt32LittleEndian(input);
        if (commands == 0)
        {
            Check(size <= input.Length - 4);
            return input.Slice(4, size).ToArray();
        }
        Check(commands > 0 && commands <= size);
        var output = new byte[size];
        int src = 4, dst = 0;
        for (int group = 0; group < commands; group += 8)
        {
            token.ThrowIfCancellationRequested();
            Check(src < input.Length);
            int flags = input[src++];
            for (int i = 0; i < Math.Min(8, commands - group); i++, flags >>= 1)
            {
                if ((flags & 1) != 0)
                {
                    Check(src < input.Length && dst < size);
                    output[dst++] = input[src++];
                    continue;
                }
                Check(src <= input.Length - 2);
                int value = BinaryPrimitives.ReadUInt16LittleEndian(input[src..]);
                src += 2;
                int distance = (value & 0xfff) + 1, length = (value >> 12) + 2;
                if (length == 2)
                {
                    Check(src < input.Length);
                    length = input[src++] + 18;
                }
                Check(distance <= dst && length <= size - dst);
                for (int j = 0; j < length; j++) output[dst + j] = output[dst + j - distance];
                dst += length;
            }
        }
        Check(dst == size);
        return output;
    }
}

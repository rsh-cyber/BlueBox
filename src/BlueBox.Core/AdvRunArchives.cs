using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static readonly Encoding AdvRunEncoding = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    private static void ReadAdvRun(DirectoryReader reader)
    {
        var header = reader.Read(0, 12);
        Check(header.AsSpan(4).StartsWith("ARD0"u8));
        int count = Count(U32(header.AsSpan(8)));
        string infPath = Path.Combine(reader.Root, "Game.Inf");
        Check(File.Exists(infPath));
        var attributes = File.GetAttributes(infPath);
        Check((attributes & FileAttributes.ReparsePoint) == 0);
        byte[] inf = File.ReadAllBytes(infPath);
        Check(inf.Length > 4);
        Xor(inf, "1#jk@oih%6"u8);
        string configuration = InflateAdvRun(inf[4..], reader.Cancellation);
        var match = Regex.Match(configuration, "^@gcode\\(\\\"(.*).\\\"\\)", RegexOptions.Multiline);
        Check(match.Success && match.Groups[1].Length > 0);
        byte[] key = AdvRunEncoding.GetBytes(match.Groups[1].Value);
        const int recordSize = 0x2d;
        long index = 0x100;
        for (int i = 0; i < count; i++, index += recordSize)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            string name = reader.CString(index + 12, index + recordSize, 0x21);
            long offset = reader.Dword(index);
            long firstSize = reader.Dword(index + 4);
            long secondSize = reader.Dword(index + 8);
            long size = Math.Min(firstSize, secondSize);
            if (name.EndsWith(".snf", StringComparison.OrdinalIgnoreCase))
                reader.Add(name, offset, size, Storage.AdvRunSnf, mask: key);
            else
                reader.Add(name, offset, size);
        }
    }

    private static string InflateAdvRun(byte[] compressed, CancellationToken token)
    {
        using var input = new MemoryStream(compressed, writable: false);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read = zlib.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            Check(output.Length + read <= 32 * 1024 * 1024);
            output.Write(buffer, 0, read);
        }
        return AdvRunEncoding.GetString(output.ToArray());
    }

    private static byte[] RestoreAdvRunSnf(byte[] data, byte[] key, CancellationToken token)
    {
        Check(data.Length > 4 && key.Length > 0);
        Xor(data, key, token);
        return InflateAdvRunBytes(data[4..], token);
    }

    private static byte[] InflateAdvRunBytes(byte[] compressed, CancellationToken token)
    {
        using var input = new MemoryStream(compressed, writable: false);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read = zlib.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            Check(output.Length + read <= 32 * 1024 * 1024);
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static void Xor(byte[] data, ReadOnlySpan<byte> key, CancellationToken token = default)
    {
        Check(key.Length > 0);
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            data[i] ^= key[i % key.Length];
        }
    }
}

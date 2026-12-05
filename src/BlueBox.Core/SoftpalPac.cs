using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

public sealed record PacEntry(string Name, long Offset, int Size);

public sealed class SoftpalPac
{
    public string Path { get; }
    public List<PacEntry> Entries { get; } = [];
    public long Length { get; }
    public bool HasKnownFooter { get; }
    public SoftpalPac(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
        using var input = File.OpenRead(Path);
        Length = input.Length;
        if (Length < 0x804 + 40) throw new InvalidDataException("PAC 文件太短。");
        Span<byte> header = stackalloc byte[12]; input.ReadExactly(header);
        if (!header[..4].SequenceEqual("PAC "u8)) throw new InvalidDataException("不是受支持的 Softpal PAC。");
        var count = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
        if (count < 1 || count > 1_000_000 || 0x804L + count * 40L > Length)
            throw new InvalidDataException("PAC 索引数量无效。");
        var tableEnd = 0x804L + count * 40L;
        input.Position = 0x804;
        var record = new byte[40]; var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long previousEnd = tableEnd;
        for (var i = 0; i < count; i++)
        {
            input.ReadExactly(record);
            var end = Array.IndexOf(record, (byte)0, 0, 32);
            if (end < 0) end = 32;
            var name = DataJson.Japanese.GetString(record, 0, end);
            _ = SafeFiles.Child(System.IO.Path.GetTempPath(), name);
            if (name.Contains('/') || name.Contains('\\') || !names.Add(name))
                throw new InvalidDataException("PAC 中存在嵌套名称或重复名称。");
            var size = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(32));
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(36));
            if (size > int.MaxValue || offset < tableEnd || offset > Length || size > Length - offset || offset < previousEnd)
                throw new InvalidDataException("PAC 条目边界或顺序无效：" + name);
            if (i == 0 && offset != tableEnd) throw new InvalidDataException("PAC 索引布局与当前配置不符。");
            Entries.Add(new PacEntry(name, offset, (int)size));
            previousEnd = offset + size;
        }
        if (Length >= 8 && previousEnd == Length - 8)
        {
            input.Position = Length - 4;
            Span<byte> tail = stackalloc byte[4]; input.ReadExactly(tail);
            HasKnownFooter = tail.SequenceEqual("EOF "u8);
        }
    }

    public bool VerifyChecksum(CancellationToken token)
    {
        if (!HasKnownFooter) return false;
        using var stream = File.OpenRead(Path);
        var buffer = new byte[1024 * 1024]; long left = Length - 8; uint sum = 0;
        unchecked
        {
            while (left > 0)
            {
                token.ThrowIfCancellationRequested();
                var read = stream.Read(buffer, 0, (int)Math.Min(left, buffer.Length));
                if (read == 0) throw new EndOfStreamException();
                for (var i = 0; i < read; i++) sum += buffer[i];
                left -= read;
            }
        }
        Span<byte> expected = stackalloc byte[4]; stream.ReadExactly(expected);
        return sum == BinaryPrimitives.ReadUInt32LittleEndian(expected);
    }
}

using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static class NscripterArchive
{
    private const int IndexLimit = 32 * 1024 * 1024;
    private const int DecodeLimit = LegacyCompression.MaxOutput;
    private const int MaxNameBytes = 255;
    private const int BmpHeaderSize = 54;

    private enum Layout { Sar, Nsa, Ns2 }
    private enum Compression : byte { None = 0, Spb = 1, Lzss = 2, Nbz = 4 }
    private sealed record Entry(string Member, string Name, long Offset, long Stored, long? Original, Compression Method);

    public static (int Count, string Warning, PackageCoverage? Coverage) Probe(string path, CancellationToken token)
    {
        try
        {
            using var input = File.OpenRead(path);
            var directory = ReadDirectory(input, path, token);
            int count = 0;
            var warnings = new List<string>(3);
            foreach (var row in directory)
            {
                token.ThrowIfCancellationRequested();
                var issue = DeclarationIssue(row);
                if (issue == null) count++;
                else if (warnings.Count < 3) warnings.Add(EntryWarning(path, row, issue));
            }
            string summary = string.Join("；", warnings);
            return (count, count == 0 ? "已验证 NScripter 目录；" + summary : summary, new PackageCoverage
            {
                DirectoryReadable = true,
                DirectoryEntries = directory.Count,
                ContentEntries = directory.Count,
                RejectedEntries = directory.Count - count,
                DirectoryIsPartial = directory.Count != count
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            return (0, ex.Message, null);
        }
    }

    public static IEnumerable<ResourceSlice> Read(string path, List<string> warnings, CancellationToken token,
        Action<string, string, string>? rejectedEntry = null)
    {
        using var input = File.OpenRead(path);
        foreach (var entry in ReadDirectory(input, path, token))
        {
            token.ThrowIfCancellationRequested();
            byte[]? decoded = null;
            string? issue = DeclarationIssue(entry);
            if (issue == null && entry.Method != Compression.None)
            {
                try
                {
                    input.Position = entry.Offset;
                    var stored = new byte[(int)entry.Stored];
                    input.ReadExactly(stored);
                    decoded = Decode(entry, stored, token);
                }
                catch (InvalidDataException ex) { issue = ex.Message; }
                catch (EndOfStreamException) { issue = "压缩条目截断。"; }
            }
            if (issue != null)
            {
                warnings.Add(EntryWarning(path, entry, issue));
                rejectedEntry?.Invoke(path, entry.Member, issue);
                continue;
            }
            string decoder = entry.Method switch
            {
                Compression.Spb => "NScripter-SPB",
                Compression.Lzss => "NScripter-LZSS",
                Compression.Nbz => "NScripter-NBZ",
                _ => ""
            };
            yield return new(path, entry.Name, entry.Offset, entry.Stored, decoded, decoder)
            {
                ArchiveMember = entry.Name == entry.Member ? null : entry.Member
            };
        }
    }

    private static string EntryWarning(string path, Entry entry, string issue) => $"{Path.GetFileName(path)}/{entry.Name}：{issue}";

    internal static bool HasDirectory(Stream input, string path, int indexLimit, Action onLimit, CancellationToken token) =>
        ReadDirectory(input, path, token, indexLimit, onLimit).Count > 0;

    private static List<Entry> ReadDirectory(Stream input, string path, CancellationToken token,
        int indexLimit = IndexLimit, Action? onLimit = null)
    {
        token.ThrowIfCancellationRequested();
        var layout = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".sar" => Layout.Sar,
            ".nsa" => Layout.Nsa,
            ".ns2" => Layout.Ns2,
            _ => throw new InvalidDataException("未知 NScripter 容器扩展名。")
        };
        const int maxPrefix = 2;
        Span<byte> start = stackalloc byte[6 + maxPrefix];
        int length = input.ReadAtLeast(start, start.Length, false);
        string root = Path.GetDirectoryName(Path.GetFullPath(path))!;
        long fileLength = input.Length;
        bool ns2 = layout == Layout.Ns2;
        int headerSize = ns2 ? 4 : 6;
        int fields = layout switch { Layout.Sar => 8, Layout.Nsa => 13, _ => 4 };
        List<Entry>? selected = null;
        string? failedIndex = null;

        // ONScripter's ns2/ns3 commands skip one/two prefix bytes. The archive writers emit
        // zeros and store the data start relative to the header after the prefix.
        int lastPrefix = layout == Layout.Sar ? 0 : maxPrefix;
        for (int prefix = 0; prefix <= lastPrefix && length >= prefix + headerSize; prefix++)
        {
            if (prefix > 0 && start[prefix - 1] != 0) break;
            var header = start.Slice(prefix, headerSize);
            int count = ns2 ? 0 : BinaryPrimitives.ReadUInt16BigEndian(header);
            long relative = ns2 ? BinaryPrimitives.ReadUInt32LittleEndian(header) : BinaryPrimitives.ReadUInt32BigEndian(header[2..]);
            long dataStart = prefix + relative;
            long indexLength = relative - headerSize;
            long minimum = ns2 ? fields + 3 : count * (fields + 2L);
            if ((!ns2 && count == 0) || indexLength < minimum || indexLength > IndexLimit || dataStart > fileLength)
                continue;
            if (indexLength > indexLimit)
            {
                onLimit?.Invoke();
                continue;
            }

            input.Position = prefix + headerSize;
            var table = new byte[(int)indexLength];
            input.ReadExactly(table);
            List<Entry> candidate;
            try
            {
                candidate = ReadIndex(table, layout, fields, count, root, dataStart, fileLength, token);
            }
            catch (InvalidDataException ex) { failedIndex ??= ex.Message; continue; }
            catch (DecoderFallbackException) { failedIndex ??= "NScripter 条目名的 CP932 编码无效。"; continue; }

            if (selected != null) throw new InvalidDataException("NScripter 有多个可解释的明文目录基准，待核。");
            selected = candidate;
        }
        return selected ?? throw new InvalidDataException(failedIndex ?? "NScripter 标准明文目录范围无效，变体待核。");
    }

    private static List<Entry> ReadIndex(ReadOnlySpan<byte> table, Layout layout, int fields, int count, string root,
        long dataStart, long fileLength, CancellationToken token)
    {
        bool ns2 = layout == Layout.Ns2;
        bool nsa = layout == Layout.Nsa;
        const byte quote = (byte)'"';
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<Entry>(count);
        long nextData = dataStart;
        int at = 0;
        while (ns2 ? at < table.Length && table[at] == quote : entries.Count < count)
        {
            token.ThrowIfCancellationRequested();
            if (entries.Count >= 100000) throw new InvalidDataException("NScripter 目录条目过多。");
            if (ns2) at++;
            int nameLength = table.Slice(at, Math.Min(MaxNameBytes + 1, table.Length - at)).IndexOf(ns2 ? quote : (byte)0);
            if (nameLength <= 0) throw new InvalidDataException("NScripter 条目名缺失或截断。");
            string member = DataJson.Japanese.GetString(table.Slice(at, nameLength)).Replace('\\', '/');
            at += nameLength + 1;
            if (table.Length - at < fields) throw new InvalidDataException("NScripter 条目字段截断。");
            var row = table.Slice(at, fields);
            at += fields;

            var method = nsa ? (Compression)row[0] : Compression.None;
            if (nsa) row = row[1..];
            long offset = ns2 ? nextData : dataStart + BinaryPrimitives.ReadUInt32BigEndian(row);
            long stored = ns2 ? BinaryPrimitives.ReadUInt32LittleEndian(row) : BinaryPrimitives.ReadUInt32BigEndian(row[4..]);
            long? original = nsa ? BinaryPrimitives.ReadUInt32BigEndian(row[8..]) : null;
            if (offset > fileLength || stored > fileLength - offset)
                throw new InvalidDataException("NScripter 条目范围越界。");
            if (ns2) nextData = offset + stored;

            if (method == Compression.None)
                method = Path.GetExtension(member).ToLowerInvariant() switch
                {
                    ".spb" => Compression.Spb,
                    ".nbz" => Compression.Nbz,
                    _ => Compression.None
                };
            string name = method == Compression.Spb && !member.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase)
                ? member + ".bmp" : member;
            RegisterPath(root, member, paths, directories);
            if (name != member) RegisterPath(root, name, paths, directories);
            entries.Add(new(member, name, offset, stored, original, method));
        }
        // NS2 has contiguous payloads and may have a final, non-quote directory terminator.
        if (entries.Count == 0 || (ns2 ? table.Length - at > 1 || nextData != fileLength : at != table.Length))
            throw new InvalidDataException("NScripter 目录长度与内容不符。");
        return entries;
    }

    private static void RegisterPath(string root, string path, HashSet<string> names, HashSet<string> directories)
    {
        SafeFiles.Child(root, path);
        if (directories.Contains(path) || !names.Add(path))
            throw new InvalidDataException("NScripter 条目名或输出名冲突：" + path);
        for (int slash = path.LastIndexOf('/'); slash >= 0; slash = path.LastIndexOf('/', slash - 1))
        {
            string parent = path[..slash];
            if (names.Contains(parent)) throw new InvalidDataException("NScripter 文件路径与目录冲突：" + parent);
            if (!directories.Add(parent)) break;
        }
    }

    private static string? DeclarationIssue(Entry row) => row.Method switch
    {
        Compression.None when row.Original is long original && original != row.Stored => "明文条目长度不一致。",
        Compression.None => null,
        not (Compression.Spb or Compression.Lzss or Compression.Nbz) => $"未知压缩方法 {(byte)row.Method}。",
        _ when row.Stored > DecodeLimit => "压缩条目超出读取上限。",
        Compression.Spb when row.Stored < 7 => "SPB 图像头或初始样本截断。",
        Compression.Nbz when row.Stored < 18 => "NBZ 长度头或 BZip2 流截断。",
        Compression.Lzss when row.Original > DecodeLimit => "LZSS 展开长度超出上限。",
        _ => null
    };

    private static byte[] Decode(Entry entry, byte[] stored, CancellationToken token)
    {
        if (entry.Method == Compression.Lzss)
            return DecodeLzss(stored, (int)entry.Original!.Value, token);

        // ONScripter uses the payload headers to derive the NBZ length and SPB dimensions.
        if (entry.Method == Compression.Nbz)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(stored);
            if (size > DecodeLimit) throw new InvalidDataException("NBZ 展开长度超出上限。");
            return Bzip2Payload.Decode(stored.AsSpan(4), token, (int)size, requireExactStream: true);
        }
        return DecodeSpb(stored, token);
    }

    private static byte[] DecodeLzss(ReadOnlySpan<byte> input, int size, CancellationToken token)
    {
        var bits = new BurikoBits(input);
        // A 13-bit reference emits up to 17 bytes. Leftover bits can emit at most one literal.
        long maximum = 17 * (bits.Remaining / 13) + (bits.Remaining % 13 >= 9 ? 1 : 0);
        if (size > maximum) throw new InvalidDataException("LZSS 位流截断。");
        var output = new byte[size];
        Span<byte> window = stackalloc byte[256];
        window.Clear();
        int at = 0, write = 239;
        while (at < size)
        {
            token.ThrowIfCancellationRequested();
            bool literal = bits.Take(1) != 0;
            int index = bits.Take(8);
            int length = literal ? 1 : bits.Take(4) + 2;
            if (length > size - at) throw new InvalidDataException("LZSS 复制超出声明长度。");
            for (int i = 0; i < length; i++)
            {
                byte value = literal ? (byte)index : window[(index + i) & 255];
                output[at++] = value;
                window[write] = value;
                write = (write + 1) & 255;
            }
        }
        CheckPadding(ref bits, "LZSS");
        return output;
    }

    private static byte[] DecodeSpb(ReadOnlySpan<byte> input, CancellationToken token)
    {
        int width = BinaryPrimitives.ReadUInt16BigEndian(input);
        int height = BinaryPrimitives.ReadUInt16BigEndian(input[2..]);
        int stride = (3 * width + 3) & ~3;
        long size = BmpHeaderSize + (long)height * stride;
        if (width == 0 || height == 0) throw new InvalidDataException("SPB 图像尺寸无效。");
        if (size > DecodeLimit) throw new InvalidDataException("SPB 图像尺寸超出上限。");
        int pixels = width * height;
        var bits = new BurikoBits(input[4..]);
        long minimum = 3L * (8 + 3 * ((pixels + 2) / 4));
        if (bits.Remaining < minimum) throw new InvalidDataException("SPB 图像位流截断。");
        var bmp = new byte[(int)size];
        "BM"u8.CopyTo(bmp);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        bmp[10] = BmpHeaderSize;
        bmp[14] = 40;
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), height);
        bmp[26] = 1;
        bmp[28] = 24;
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34), bmp.Length - BmpHeaderSize);
        for (int plane = 0; plane < 3; plane++)
        {
            int pixel = 0;
            int last = bits.Take(8);
            Paint(last);
            while (pixel < pixels)
            {
                if ((pixel & 0x3fff) == 1) token.ThrowIfCancellationRequested();
                int code = bits.Take(3);
                int precision = code switch { 0 => 0, 7 => bits.Take(1) + 1, _ => code + 2 };
                for (int i = 0; i < 4; i++)
                {
                    int value = bits.Take(precision);
                    last = precision == 8 ? value : (last + ((value & 1) == 1 ? (value + 1) / 2 : -(value / 2))) & 255;
                    if (pixel < pixels) Paint(last);
                }
            }
            void Paint(int value)
            {
                int y = pixel / width, x = pixel % width;
                if ((y & 1) != 0) x = width - 1 - x;
                bmp[BmpHeaderSize + (height - 1 - y) * stride + 3 * x + plane] = (byte)value;
                pixel++;
            }
        }
        CheckPadding(ref bits, "SPB");
        return bmp;
    }

    private static void CheckPadding(ref BurikoBits bits, string codec)
    {
        if (bits.Remaining > 7 || bits.Take((int)bits.Remaining) != 0)
            throw new InvalidDataException($"{codec} 位流尾部存在多余数据。");
    }
}

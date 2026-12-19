using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static partial class SevenZipFormats
{
    internal const string Tag = "7Z";
    internal const string Owner = "ArcExtra|GameRes.Formats.SevenZip.SevenZipOpener";
    private const int SignatureSize = 32;
    private const int MaxDirectory = 16 * 1024 * 1024;
    private const int MaxEntries = 200_000;
    private const int MaxCoders = 16;
    private const int MaxCoderStreams = 32;
    private const int MaxFolderStreams = 4 * MaxEntries;
    private const long ArchiveBudget = 2L * 1024 * 1024 * 1024;
    private static ReadOnlySpan<byte> Signature => [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];
    private static readonly UnicodeEncoding Names = new(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);

    private enum Id : byte
    {
        End, Header, ArchiveProperties, AdditionalStreams, MainStreams, Files,
        Pack, Unpack, Substreams, Size, Crc, Folder, OutputSizes, StreamCounts,
        EmptyStreams, EmptyFiles, Anti, Name, EncodedHeader = 0x17
    }

    internal static string? Candidate(ScanInventory scan, ScanFile file, byte[] head)
    {
        if (head.AsSpan().StartsWith(Signature)) return Tag;
        if (!IsVolume(file.Name, out string? firstName) || file.Name.Equals(firstName, StringComparison.OrdinalIgnoreCase))
            return null;
        var first = scan.DirectFiles(file.Directory).Find(item => item.Name.Equals(firstName, StringComparison.OrdinalIgnoreCase));
        return first != null && scan.Read(first, 0, Signature.Length).AsSpan().StartsWith(Signature) ? Tag : null;
    }

    internal static (int Count, string? Detail) Inspect(Stream input, string path, string tag, CancellationToken token)
    {
        var directory = Directory(input, path, token);
        var folderIssues = directory.Folders.ToDictionary(folder => folder,
            folder => FolderIssue(folder, LegacyCompression.MaxOutput, directory: false));
        var issues = new HashSet<string>(StringComparer.Ordinal);
        int count = 0;
        foreach (var member in directory.Members)
        {
            token.ThrowIfCancellationRequested();
            string? issue = member.Issue ?? (member.Folder == null ? null : folderIssues[member.Folder]);
            if (issue == null) count++;
            else if (issues.Count < 8) issues.Add(issue);
        }
        string limits = string.Join("；", issues);
        if (count == 0 && issues.Count != 0) throw new NotSupportedException(limits);
        var methods = directory.Folders.SelectMany(folder => folder.Coders.Select(MethodName)).Distinct();
        string detail = directory.Encoded ? "7z 编码目录" : "7z 明文目录";
        if (directory.Folders.Any(folder => folder.Streams.Length > 1)) detail += "，固实";
        string methodText = string.Join("、", methods.Take(8));
        if (methodText.Length != 0) detail += "，" + methodText;
        if (issues.Count != 0) detail += $"，{count:N0}/{directory.Members.Length:N0} 个文件可读。受限：" + limits;
        return (directory.Members.Length, detail);
    }

    internal static IEnumerable<ResourceSlice> Read(string path, string tag, CancellationToken token,
        Action<string, string, string>? reject)
    {
        using var source = File.OpenRead(path);
        var directory = Directory(source, path, token);
        long budget = ArchiveBudget;
        Folder? current = null;
        byte[]? expanded = null;
        string? folderIssue = null;
        foreach (var member in directory.Members)
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(current, member.Folder) && member.Folder is { } folder)
            {
                current = folder;
                expanded = null;
                folderIssue = FolderIssue(folder, LegacyCompression.MaxOutput, directory: false);
                long cost = folderIssue == null ? FolderCost(folder) : 0;
                if (folderIssue == null && cost > budget) folderIssue = "7z 累计展开超出预算。";
                if (folderIssue == null)
                {
                    budget -= cost;
                    try { expanded = Expand(source, folder, token); }
                    catch (Exception failure) when (failure is IOException or InvalidDataException)
                    { folderIssue = failure.Message; }
                }
            }

            string? issue = member.Issue ?? (member.Folder == null ? null : folderIssue);
            if (issue != null)
            {
                reject?.Invoke(path, member.Original, issue);
                continue;
            }

            byte[] bytes = [];
            if (member.Folder != null)
            {
                bytes = member.Stream.Length == expanded!.Length ? expanded : expanded.AsSpan((int)member.Stream.Offset, (int)member.Stream.Length).ToArray();
                if (member.Stream.Crc is uint crc && !MatchesCrc(bytes, crc, token))
                {
                    reject?.Invoke(path, member.Original, "7z 成员 CRC 校验失败。");
                    continue;
                }
            }
            yield return new ResourceSlice(path, member.Name, 0, bytes.Length, bytes, tag)
            {
                ArchiveIndex = member.Index,
                OriginalName = member.Original
            };
        }
    }

    private static SevenZipDirectory Directory(Stream input, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (IsVolume(Path.GetFileName(path), out _))
            throw new NotSupportedException("7z 分卷需要完整的独立 7z 文件。");
        Span<byte> start = stackalloc byte[SignatureSize];
        Require(input.Length >= start.Length, "Start Header 被截断。");
        input.Position = 0;
        input.ReadExactly(start);
        Require(start[..6].SequenceEqual(Signature), "签名无效。");
        Require(start[6] == 0, "归档主版本未支持。");
        Require(Crc(start[12..]) == BinaryPrimitives.ReadUInt32LittleEndian(start[8..]), "Start Header CRC 校验失败。");

        ulong nextOffset = BinaryPrimitives.ReadUInt64LittleEndian(start[12..]);
        ulong nextLength = BinaryPrimitives.ReadUInt64LittleEndian(start[20..]);
        uint nextCrc = BinaryPrimitives.ReadUInt32LittleEndian(start[28..]);
        long dataLength = input.Length - SignatureSize;
        Require(nextOffset <= (ulong)dataLength && nextLength <= (ulong)dataLength - nextOffset, "Next Header 被截断或超出归档范围。");
        Require(nextLength <= MaxDirectory, "Next Header 超出目录预算。");
        if (nextLength == 0)
        {
            Require(nextCrc == 0, "Next Header CRC 校验失败。");
            return new([], [], false);
        }

        long nextPosition = SignatureSize + (long)nextOffset;
        var opening = new byte[(int)nextLength];
        input.Position = nextPosition;
        input.ReadExactly(opening);
        Require(MatchesCrc(opening, nextCrc, token), "Next Header CRC 校验失败。");
        var ranges = new PackRanges(nextPosition);
        var reader = new HeaderReader(opening);
        long directoryBudget = MaxDirectory;
        bool encoded = reader.Is(Id.EncodedHeader);
        if (encoded)
        {
            reader.Expect(Id.EncodedHeader);
            Folder[] folders = ReadStreams(reader, ranges, [], token);
            reader.ExpectFinished();
            Require(folders is [{ Streams.Length: 1 }], "编码目录必须有一个输出流。");
            reader = new(ExpandDirectory(input, folders[0], ref directoryBudget, token));
        }

        reader.Expect(Id.Header);
        if (reader.Eat(Id.ArchiveProperties))
        {
            while (reader.ReadId() != Id.End)
            {
                token.ThrowIfCancellationRequested();
                reader.Skip(reader.Count(MaxDirectory));
            }
        }

        var additional = new List<ReadOnlyMemory<byte>>();
        if (reader.Eat(Id.AdditionalStreams))
        {
            foreach (var folder in ReadStreams(reader, ranges, [], token))
            {
                byte[] data = ExpandDirectory(input, folder, ref directoryBudget, token);
                foreach (var stream in folder.Streams)
                    additional.Add(data.AsMemory((int)stream.Offset, (int)stream.Length));
            }
        }

        Folder[] main = reader.Eat(Id.MainStreams) ? ReadStreams(reader, ranges, additional, token) : [];
        Member[] members = reader.Eat(Id.Files) ? ReadFiles(reader, main, additional, token) : [];
        Require(members.Length != 0 || main.All(folder => folder.Streams.Length == 0), "主流缺少文件目录映射。");
        reader.Expect(Id.End);
        reader.ExpectFinished();
        return new(main, members, encoded);
    }

    private static byte[] ExpandDirectory(Stream input, Folder folder, ref long budget, CancellationToken token)
    {
        string? issue = FolderIssue(folder, MaxDirectory, directory: true);
        if (issue != null) throw new NotSupportedException(issue);
        long cost = FolderCost(folder);
        Require(cost <= budget, "累计编码目录超出预算。");
        budget -= cost;
        var data = Expand(input, folder, token);
        foreach (var stream in folder.Streams)
            Require(stream.Crc is not uint crc || MatchesCrc(data.AsSpan((int)stream.Offset, (int)stream.Length), crc, token),
                "编码目录成员 CRC 校验失败。");
        return data;
    }

    private static Folder[] ReadStreams(HeaderReader reader, PackRanges ranges,
        IReadOnlyList<ReadOnlyMemory<byte>> additional, CancellationToken token)
    {
        Packed[] packed = reader.Eat(Id.Pack) ? ReadPack(reader, ranges, token) : [];
        Folder[] folders = reader.Eat(Id.Unpack) ? ReadFolders(reader, packed, additional, token) : [];
        Require(packed.Length == 0 || folders.Length != 0, "打包流缺少 Folder。");
        if (reader.Eat(Id.Substreams)) ReadSubstreams(reader, folders, token);
        else
            foreach (var folder in folders) folder.Streams = [new(0, folder.Length, folder.Crc)];
        reader.Expect(Id.End);
        return folders;
    }

    private static Packed[] ReadPack(HeaderReader reader, PackRanges ranges, CancellationToken token)
    {
        long position = reader.Size();
        int count = reader.Count(MaxEntries);
        reader.Expect(Id.Size);
        var lengths = new long[count];
        for (int i = 0; i < count; i++) lengths[i] = reader.Size();
        uint?[]? digests = reader.Eat(Id.Crc) ? reader.Digests(count) : null;
        reader.Expect(Id.End);

        Require(position <= ranges.End - SignatureSize, "打包流偏移超出归档范围。");
        position += SignatureSize;
        long begin = position;
        var packed = new Packed[count];
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            Require(lengths[i] <= ranges.End - position, "打包流被截断或超出归档范围。");
            packed[i] = new(position, lengths[i], digests?[i]);
            position += lengths[i];
        }
        ranges.Add(begin, position);
        return packed;
    }

    private static Folder[] ReadFolders(HeaderReader reader, Packed[] packed,
        IReadOnlyList<ReadOnlyMemory<byte>> additional, CancellationToken token)
    {
        reader.Expect(Id.Folder);
        int count = reader.Count(MaxEntries);
        HeaderReader descriptions = reader.External(additional);
        var folders = new Folder[count];
        int packIndex = 0;
        int streamCount = 0;
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var folder = ReadFolder(descriptions, packed, ref packIndex);
            streamCount += folder.Links.Length + folder.Sizes.Length;
            Require(streamCount <= MaxFolderStreams, "Folder 总流数量超出目录预算。");
            folders[i] = folder;
        }
        if (descriptions != reader) descriptions.ExpectFinished();
        Require(packIndex == packed.Length, "打包流与 Folder 映射不一致。");
        reader.Expect(Id.OutputSizes);
        foreach (var folder in folders)
            for (int i = 0; i < folder.Sizes.Length; i++) folder.Sizes[i] = reader.Size();
        if (reader.Eat(Id.Crc))
        {
            var digests = reader.Digests(count);
            for (int i = 0; i < count; i++) folders[i].Crc = digests[i];
        }
        reader.Expect(Id.End);
        return folders;
    }

    private static Folder ReadFolder(HeaderReader reader, Packed[] packed, ref int packIndex)
    {
        int count = reader.Count(MaxCoders);
        Require(count > 0, "Folder 缺少 coder。");
        var coders = new Coder[count];
        var owners = new List<int>();
        int inputs = 0;
        for (int i = 0; i < count; i++)
        {
            byte flags = reader.Byte();
            int idLength = flags & 15;
            Require(idLength is > 0 and <= 8, "coder ID 长度无效。");
            Require((flags & 0xC0) == 0, "未支持带候选方法或保留位的 coder。");
            ulong method = 0;
            foreach (byte value in reader.Take(idLength).Span) method = (method << 8) | value;
            int ins = (flags & 0x10) != 0 ? reader.Count(MaxCoderStreams) : 1;
            int outs = (flags & 0x10) != 0 ? reader.Count(MaxCoderStreams) : 1;
            Require(ins > 0 && outs > 0 && inputs + ins <= MaxCoderStreams && owners.Count + outs <= MaxCoderStreams,
                "Folder 流数量超出预算。");
            var properties = (flags & 0x20) != 0 ? reader.Take(reader.Count(1024)) : ReadOnlyMemory<byte>.Empty;
            coders[i] = new(method, idLength, inputs, ins, outs, properties);
            inputs += ins;
            for (int j = 0; j < outs; j++) owners.Add(i);
        }

        int outputs = owners.Count;
        Require(outputs - 1 < inputs, "Folder 无可用输入流。");
        var links = new int[inputs];
        Array.Fill(links, -1);
        var bound = new bool[outputs];
        for (int i = 0; i < outputs - 1; i++)
        {
            int input = reader.Count(inputs - 1);
            int output = reader.Count(outputs - 1);
            Require(links[input] < 0 && !bound[output], "Folder 绑定重复。");
            links[input] = output;
            bound[output] = true;
        }

        int packCount = inputs - (outputs - 1);
        Require(packCount <= packed.Length - packIndex, "Folder 的打包流映射越界。");
        var inputPacks = new Packed?[inputs];
        for (int i = 0; i < packCount; i++)
        {
            int index = packCount == 1 ? Array.IndexOf(links, -1) : reader.Count(inputs - 1);
            Require(links[index] < 0 && inputPacks[index] == null, "Folder 打包流索引重复或已绑定。");
            inputPacks[index] = packed[packIndex++];
        }

        int final = Array.IndexOf(bound, false);
        var visited = new byte[count];
        void Visit(int output)
        {
            int index = owners[output];
            Require(visited[index] != 1, "Folder coder 存在循环绑定。");
            if (visited[index] == 2) return;
            visited[index] = 1;
            var coder = coders[index];
            for (int j = coder.Input; j < coder.Input + coder.Inputs; j++)
                if (links[j] >= 0) Visit(links[j]);
            visited[index] = 2;
        }
        Visit(final);
        Require(visited.All(state => state == 2), "Folder 存在未连接的 coder。");
        return new(coders, links, inputPacks, owners.ToArray(), final);
    }

    private static void ReadSubstreams(HeaderReader reader, Folder[] folders, CancellationToken token)
    {
        var counts = new int[folders.Length];
        Array.Fill(counts, 1);
        if (reader.Eat(Id.StreamCounts))
            for (int i = 0; i < counts.Length; i++) counts[i] = reader.Count(MaxEntries);
        int total = 0;
        int numDigests = 0;
        bool readSizes = reader.Eat(Id.Size);
        for (int i = 0; i < folders.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            Folder folder = folders[i];
            int count = counts[i];
            Require(count <= MaxEntries - total, "子流数量超出目录预算。");
            total += count;
            folder.Streams = new Substream[count];
            Require(readSizes || count <= 1, "固实子流缺少长度表。");
            if (count == 1 && folder.Crc is uint crc)
            {
                folder.Streams[0] = new(0, folder.Length, crc);
                continue;
            }
            numDigests += count;
            long offset = 0;
            for (int j = 0; j < count; j++)
            {
                long length = j == count - 1 ? folder.Length - offset : reader.Size();
                Require(length <= folder.Length - offset, "子流超出 Folder 范围。");
                folder.Streams[j] = new(offset, length, null);
                offset += length;
            }
        }
        if (reader.Eat(Id.Crc))
        {
            var digests = reader.Digests(numDigests);
            int index = 0;
            foreach (var folder in folders)
            {
                if (folder.Streams.Length == 1 && folder.Crc != null) continue;
                for (int j = 0; j < folder.Streams.Length; j++)
                    folder.Streams[j] = folder.Streams[j] with { Crc = digests[index++] };
            }
        }
        reader.Expect(Id.End);
    }

    private static Member[] ReadFiles(HeaderReader reader, Folder[] folders,
        IReadOnlyList<ReadOnlyMemory<byte>> additional, CancellationToken token)
    {
        int count = reader.Count(MaxEntries);
        bool[]? emptyStreams = null;
        bool[]? emptyFiles = null;
        bool[]? anti = null;
        string[]? names = null;
        int emptyCount = 0;
        Id id;
        while ((id = reader.ReadId()) != Id.End)
        {
            token.ThrowIfCancellationRequested();
            var property = new HeaderReader(reader.Take(reader.Count(MaxDirectory)));
            switch (id)
            {
                case Id.EmptyStreams:
                    Require(emptyStreams == null, "空流属性重复。");
                    emptyStreams = property.Bits(count);
                    emptyCount = emptyStreams.Count(value => value);
                    break;
                case Id.EmptyFiles:
                    Require(emptyStreams != null && emptyFiles == null, "空文件属性顺序或数量无效。");
                    emptyFiles = property.Bits(emptyCount);
                    break;
                case Id.Anti:
                    Require(emptyStreams != null && anti == null, "删除标记属性顺序或数量无效。");
                    anti = property.Bits(emptyCount);
                    break;
                case Id.Name:
                    Require(names == null, "文件名称属性重复。");
                    HeaderReader strings = property.External(additional);
                    names = new string[count];
                    for (int i = 0; i < count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        names[i] = strings.Name();
                    }
                    strings.ExpectFinished();
                    break;
                default:
                    continue; // Times and attributes are not used when materializing raw resources.
            }
            property.ExpectFinished();
        }

        Require(names != null || count == 0, "文件目录缺少名称。");
        var members = new List<Member>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var streams = folders.SelectMany(folder => folder.Streams.Select(stream => (folder, stream))).GetEnumerator();
        int emptyIndex = 0;
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            Folder? folder = null;
            Substream stream = default;
            if (emptyStreams?[i] == true)
            {
                int index = emptyIndex++;
                if (emptyFiles?[index] != true || anti?[index] == true) continue;
            }
            else
            {
                Require(streams.MoveNext(), "目录文件缺少 Folder 子流。");
                (folder, stream) = streams.Current;
            }

            string original = names![i];
            string name = original;
            string? issue = null;
            try
            {
                int prefix = 0;
                while (prefix + 1 < name.Length && name[prefix] == '.' && name[prefix + 1] is '/' or '\\') prefix += 2;
                name = CatalogArchives.SafeName(name[prefix..]);
                if (!seen.Add(name)) issue = "7z 成员路径重复。";
            }
            catch (InvalidDataException failure) { issue = failure.Message; }
            members.Add(new(i, name, original, folder, stream, issue));
        }

        Require(!streams.MoveNext(), "存在未映射到文件的 Folder 子流。");
        return members.ToArray();
    }

    private sealed class HeaderReader(ReadOnlyMemory<byte> memory)
    {
        private int position;
        internal byte Byte() => Take(1).Span[0];
        internal Id ReadId() => (Id)Byte();
        internal bool Is(Id id) => position < memory.Length && memory.Span[position] == (byte)id;
        internal bool Eat(Id id)
        {
            if (!Is(id)) return false;
            position++;
            return true;
        }
        internal void Expect(Id id) => Require(Eat(id), "目录字段顺序无效，应为 " + id + "。");
        internal void ExpectFinished() => Require(position == memory.Length, "目录字段长度不符。");

        internal ReadOnlyMemory<byte> Take(int length)
        {
            Require(length <= memory.Length - position, "目录数据被截断。");
            var result = memory.Slice(position, length);
            position += length;
            return result;
        }

        internal void Skip(int length) => Take(length);

        internal ulong Number()
        {
            byte first = Byte();
            uint mask = 0x80;
            ulong result = 0;
            for (int i = 0; i < 8; i++, mask >>= 1)
            {
                if ((first & mask) == 0) return result | ((ulong)(first & (mask - 1)) << (i * 8));
                result |= (ulong)Byte() << (i * 8);
            }
            return result;
        }

        internal long Size()
        {
            ulong value = Number();
            Require(value <= long.MaxValue, "长度超出范围。");
            return (long)value;
        }

        internal int Count(int maximum)
        {
            ulong value = Number();
            Require(value <= (ulong)maximum, "目录数量或索引超出预算。");
            return (int)value;
        }

        internal HeaderReader External(IReadOnlyList<ReadOnlyMemory<byte>> additional)
        {
            byte external = Byte();
            if (external == 0) return this;
            Require(external == 1 && additional.Count > 0, "外置目录流缺失。");
            return new(additional[Count(additional.Count - 1)]);
        }

        internal bool[] Bits(int count)
        {
            var bytes = Take((count + 7) / 8).Span;
            var bits = new bool[count];
            for (int i = 0; i < count; i++) bits[i] = (bytes[i / 8] & (0x80 >> (i % 8))) != 0;
            return bits;
        }

        internal uint?[] Digests(int count)
        {
            byte all = Byte();
            Require(all <= 1, "CRC 定义标记无效。");
            bool[]? defined = all == 0 ? Bits(count) : null;
            var result = new uint?[count];
            for (int i = 0; i < count; i++)
                if (defined == null || defined[i]) result[i] = BinaryPrimitives.ReadUInt32LittleEndian(Take(4).Span);
            return result;
        }

        internal string Name()
        {
            ReadOnlySpan<byte> bytes = memory.Span[position..];
            for (int i = 0; i + 1 < bytes.Length; i += 2)
                if (bytes[i] == 0 && bytes[i + 1] == 0)
                {
                    position += i + 2;
                    try { return Names.GetString(bytes[..i]); }
                    catch (DecoderFallbackException) { throw Invalid("文件名 UTF-16 无效。"); }
                }
            throw Invalid("文件名称被截断。");
        }
    }

    private sealed class PackRanges(long end)
    {
        private readonly List<(long Begin, long End)> ranges = [];
        internal long End { get; } = end;
        internal void Add(long begin, long finish)
        {
            if (begin == finish) return;
            Require(!ranges.Any(range => begin < range.End && range.Begin < finish), "归档打包流范围重叠。");
            ranges.Add((begin, finish));
        }
    }

    private static bool IsVolume(string name, out string? firstName)
    {
        firstName = null;
        int separator = name.LastIndexOf('.');
        if (separator < 3 || !name.AsSpan(0, separator).EndsWith(".7z", StringComparison.OrdinalIgnoreCase))
            return false;
        var number = name.AsSpan(separator + 1);
        if (number.Length is < 3 or > 6 || number.ContainsAnyExceptInRange('0', '9') ||
            !int.TryParse(number, out int volume) || volume < 1)
            return false;
        firstName = name[..(separator + 1)] + "001";
        return true;
    }

    private static uint Crc(ReadOnlySpan<byte> bytes, uint seed = 0) => CatalogArchives.Crc32(bytes, seed);

    private static bool MatchesCrc(ReadOnlySpan<byte> bytes, uint expected, CancellationToken token)
    {
        uint digest = 0;
        while (!bytes.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int length = Math.Min(bytes.Length, 65536);
            digest = Crc(bytes[..length], digest);
            bytes = bytes[length..];
        }
        return digest == expected;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw Invalid(message);
    }

    private static InvalidDataException Invalid(string message) => new("7z " + message);

    private sealed record SevenZipDirectory(Folder[] Folders, Member[] Members, bool Encoded);
    private sealed record Member(int Index, string Name, string Original, Folder? Folder, Substream Stream, string? Issue);
    private readonly record struct Substream(long Offset, long Length, uint? Crc);
    private readonly record struct Packed(long Offset, long Length, uint? Crc);
    private sealed record Coder(ulong Method, int MethodLength, int Input, int Inputs, int Outputs,
        ReadOnlyMemory<byte> Properties);

    private sealed class Folder(Coder[] coders, int[] links, Packed?[] packed, int[] owners, int final)
    {
        internal Coder[] Coders { get; } = coders;
        internal int[] Links { get; } = links;
        internal Packed?[] Packed { get; } = packed;
        internal int[] Owners { get; } = owners;
        internal int Final { get; } = final;
        internal long[] Sizes { get; } = new long[owners.Length];
        internal uint? Crc { get; set; }
        internal long Length => Sizes[Final];
        internal Substream[] Streams { get; set; } = [];
    }
}

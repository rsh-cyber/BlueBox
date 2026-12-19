using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Text;

namespace BlueBox.Core;

internal static class AgentPeInspector
{
    private const int ImportDescriptorBytes = 20;
    private const int MaxImportDescriptors = 1024;
    private const int MaxImports = 128;
    private const int MaxImportNameBytes = 128;
    private const int MaxResourceTableBytes = 1024 * 1024;
    private const int MaxVersionBytes = ushort.MaxValue;
    private const int MaxVersionCandidates = 32;
    private const uint ResourceDirectoryFlag = 0x80000000;

    internal static object? Inspect(FileStream input, List<string> warnings, CancellationToken token)
    {
        try
        {
            long length = input.Length;
            var layout = PeImageLayout.Inspect(input);
            if (!layout.HasValidHeader)
            {
                if (layout.HasSignature) warnings.Add("PE 文件头不完整或无效。");
                return null;
            }

            input.Position = 0;
            using var reader = new PEReader(input, PEStreamOptions.LeaveOpen, (int)Math.Min(length, int.MaxValue));
            var headers = reader.PEHeaders;
            var optional = headers.PEHeader!;
            var coff = headers.CoffHeader;
            return new
            {
                machine = coff.Machine switch
                {
                    Machine.I386 => "x86",
                    Machine.Amd64 => "x64",
                    Machine.Arm64 => "arm64",
                    _ => $"0x{(ushort)coff.Machine:X4}",
                },
                isDll = (coff.Characteristics & Characteristics.Dll) != 0,
                sectionCount = coff.NumberOfSections,
                sections = ReadSections(input, headers, length, warnings, token),
                overlay = ReadOverlay(input, length, layout.RawSectionEnd),
                imports = ReadImports(input, headers, length, optional.ImportTableDirectory, warnings, token),
                versionInfo = ReadVersionInfo(input, headers, length, optional.ResourceTableDirectory, warnings, token),
            };
        }
        catch (Exception error) when (error is BadImageFormatException or IOException or ArgumentOutOfRangeException or OverflowException)
        {
            warnings.Add("PE 静态画像未能完成读取。");
            return null;
        }
    }

    private static List<object> ReadSections(FileStream input, PEHeaders headers, long length, List<string> warnings, CancellationToken token)
    {
        // PeImageLayout validates the section count (at most 96) before PEReader runs.
        var sections = new List<object>(headers.SectionHeaders.Length);
        byte[] sample = new byte[AgentInspector.EntropyBlock];
        bool invalidRange = false;
        foreach (var section in headers.SectionHeaders)
        {
            token.ThrowIfCancellationRequested();
            long rawOffset = (uint)section.PointerToRawData;
            long rawSize = (uint)section.SizeOfRawData;
            double? entropy = 0;
            if (rawSize > 0 && RawRangeIsValid(headers, length, rawOffset, rawSize))
            {
                var bytes = sample.AsSpan(0, (int)Math.Min(rawSize, sample.Length));
                ReadAt(input, rawOffset, bytes);
                entropy = AgentInspector.MeasureEntropy(bytes);
            }
            else if (rawSize > 0)
            {
                invalidRange = true;
                entropy = null;
            }
            sections.Add(new { section.Name, rawOffset, rawSize, virtualSize = (uint)section.VirtualSize, entropy });
        }
        if (invalidRange) warnings.Add("PE 节表含无效的原始数据范围。");
        return sections;
    }

    private static object? ReadOverlay(FileStream input, long length, long offset)
    {
        if (offset <= 0 || offset >= length) return null;
        long bytes = length - offset;
        Span<byte> sample = stackalloc byte[(int)Math.Min(bytes, AgentInspector.PreviewBytes)];
        ReadAt(input, offset, sample);
        return new { offset, bytes, headHex = Convert.ToHexString(sample), headAscii = AgentInspector.PreviewAscii(sample) };
    }

    private static List<string> ReadImports(FileStream input, PEHeaders headers, long length, DirectoryEntry directory,
        List<string> warnings, CancellationToken token)
    {
        var imports = new List<string>();
        if (directory.RelativeVirtualAddress == 0 && directory.Size == 0) return imports;
        if (directory.Size < ImportDescriptorBytes ||
            !TryMapRva(headers, length, (uint)directory.RelativeVirtualAddress, out long offset, out long available) ||
            available < ImportDescriptorBytes)
        {
            warnings.Add("PE 导入目录的位置或长度无效。");
            return imports;
        }

        var descriptors = new byte[(int)Math.Min(Math.Min(directory.Size, available), MaxImportDescriptors * ImportDescriptorBytes)];
        ReadAt(input, offset, descriptors);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool terminated = false, invalidName = false;
        for (int at = 0; at <= descriptors.Length - ImportDescriptorBytes && imports.Count < MaxImports; at += ImportDescriptorBytes)
        {
            token.ThrowIfCancellationRequested();
            var descriptor = descriptors.AsSpan(at, ImportDescriptorBytes);
            if (descriptor.IndexOfAnyExcept((byte)0) < 0)
            {
                terminated = true;
                break;
            }
            string? name = ReadImportName(input, headers, length, U32(descriptor[12..]));
            if (name == null) invalidName = true;
            else if (seen.Add(name)) imports.Add(name);
        }
        if (invalidName) warnings.Add("PE 导入目录含无效的 DLL 名称。");
        if (!terminated && imports.Count < MaxImports) warnings.Add("PE 导入目录不完整或超出检查上限。");
        return imports;
    }

    private static string? ReadImportName(FileStream input, PEHeaders headers, long length, uint address)
    {
        if (!TryMapRva(headers, length, address, out long offset, out long available)) return null;
        Span<byte> name = stackalloc byte[(int)Math.Min(available, MaxImportNameBytes + 1)];
        ReadAt(input, offset, name);
        int end = name.IndexOf((byte)0);
        if (end <= 0 || name[..end].IndexOfAnyExceptInRange((byte)32, (byte)126) >= 0) return null;
        return Encoding.ASCII.GetString(name[..end]);
    }

    internal static Dictionary<string, string>? ReadVersionInfo(FileStream input, PEHeaders headers, long length, DirectoryEntry directory,
        List<string> warnings, CancellationToken token)
    {
        if (directory.RelativeVirtualAddress == 0 && directory.Size == 0) return null;
        try
        {
            if (directory.Size < 16 ||
                !TryMapRva(headers, length, (uint)directory.RelativeVirtualAddress, out long offset, out long available) ||
                directory.Size > available)
                throw new InvalidDataException();

            // Read the bounded directory prefix. A version payload can be anywhere in the mapped raw sections.
            byte[] table = new byte[Math.Min(directory.Size, MaxResourceTableBytes)];
            ReadAt(input, offset, table);
            var types = ResourceRows(table, 0);
            for (int at = 0; at < types.Length; at += 8)
            {
                token.ThrowIfCancellationRequested();
                if (U32(types[at..]) != 16) continue; // RT_VERSION
                return ReadVersionResources(input, headers, length, table, U32(types[(at + 4)..]), token);
            }
            return null;
        }
        catch (InvalidDataException)
        {
            warnings.Add("PE 版本资源不完整或超出检查上限。");
            return null;
        }
    }

    private static Dictionary<string, string>? ReadVersionResources(FileStream input, PEHeaders headers, long length, byte[] table,
        uint typeEntry, CancellationToken token)
    {
        var names = ResourceSubdirectory(table, typeEntry);
        int candidates = 0;
        bool invalid = false;
        for (int at = 0; at < Math.Min(names.Length, 8 * MaxVersionCandidates); at += 8)
        {
            var languages = ResourceSubdirectory(table, U32(names[(at + 4)..]));
            for (int language = 0; language < languages.Length; language += 8)
            {
                token.ThrowIfCancellationRequested();
                if (++candidates > MaxVersionCandidates) throw new InvalidDataException();
                try
                {
                    uint entry = U32(languages[(language + 4)..]);
                    if (entry > table.Length - 16 || (entry & ResourceDirectoryFlag) != 0) throw new InvalidDataException();
                    uint address = U32(table.AsSpan((int)entry));
                    uint size = U32(table.AsSpan((int)entry + 4));
                    if (size is 0 or > MaxVersionBytes || !TryMapRva(headers, length, address, out long offset, out long available) || size > available)
                        throw new InvalidDataException();
                    byte[] bytes = new byte[(int)size];
                    ReadAt(input, offset, bytes);
                    if (DecodeVersion(bytes) is { } version) return version;
                }
                catch (InvalidDataException) { invalid = true; }
            }
        }
        if (invalid || names.Length > 8 * MaxVersionCandidates) throw new InvalidDataException();
        return null;
    }

    private static ReadOnlySpan<byte> ResourceSubdirectory(ReadOnlySpan<byte> table, uint entry)
    {
        if ((entry & ResourceDirectoryFlag) == 0) throw new InvalidDataException();
        return ResourceRows(table, (int)(entry & ~ResourceDirectoryFlag));
    }

    private static ReadOnlySpan<byte> ResourceRows(ReadOnlySpan<byte> table, int offset)
    {
        if (offset > table.Length - 16) throw new InvalidDataException();
        ReadOnlySpan<byte> rows = table[(offset + 16)..];
        int count = U16(table[(offset + 12)..]) + U16(table[(offset + 14)..]);
        if (count > rows.Length / 8) throw new InvalidDataException();
        return rows[..(count * 8)];
    }

    private static Dictionary<string, string>? DecodeVersion(ReadOnlySpan<byte> bytes)
    {
        var root = ReadVersionBlock(bytes);
        if (root.Key != "VS_VERSION_INFO") throw new InvalidDataException();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var children = root.Children; children.Length >= 6;)
        {
            var child = ReadVersionBlock(children);
            if (child.Key == "StringFileInfo") ReadVersionStrings(child.Children, result);
            children = children[Math.Min(children.Length, Align4(child.Length))..];
        }
        if (root.Value.Length >= 52 && U32(root.Value) == 0xfeef04bd)
        {
            uint high = U32(root.Value[8..]), low = U32(root.Value[12..]);
            result.TryAdd("fileVersion", FormattableString.Invariant($"{high >> 16}.{high & 0xffff}.{low >> 16}.{low & 0xffff}"));
            high = U32(root.Value[16..]);
            low = U32(root.Value[20..]);
            result.TryAdd("productVersion", FormattableString.Invariant($"{high >> 16}.{high & 0xffff}.{low >> 16}.{low & 0xffff}"));
        }
        return result.Count == 0 ? null : result;
    }

    private static void ReadVersionStrings(ReadOnlySpan<byte> tables, Dictionary<string, string> result)
    {
        while (tables.Length >= 6)
        {
            var table = ReadVersionBlock(tables);
            for (var strings = table.Children; strings.Length >= 6;)
            {
                var field = ReadVersionBlock(strings);
                string? key = field.Key switch
                {
                    "ProductName" => "productName",
                    "FileDescription" => "fileDescription",
                    "OriginalFilename" => "originalFilename",
                    "CompanyName" => "companyName",
                    "FileVersion" => "fileVersion",
                    "ProductVersion" => "productVersion",
                    _ => null,
                };
                if (key != null && field.IsText && !field.Value.IsEmpty && !result.ContainsKey(key))
                {
                    string raw = Encoding.Unicode.GetString(field.Value);
                    string clean = new string(raw.TakeWhile(c => c != '\0').Where(c => !char.IsControl(c)).ToArray()).Trim();
                    if (clean.Length > 0) result.Add(key, clean);
                }
                strings = strings[Math.Min(strings.Length, Align4(field.Length))..];
            }
            tables = tables[Math.Min(tables.Length, Align4(table.Length))..];
        }
    }

    private static VersionBlock ReadVersionBlock(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 8) throw new InvalidDataException();
        int length = U16(bytes);
        if (length < 8 || length > bytes.Length) throw new InvalidDataException();
        var block = bytes[..length];
        int keyEnd = 6;
        while (keyEnd <= block.Length - 2 && U16(block[keyEnd..]) != 0) keyEnd += 2;
        if (keyEnd > block.Length - 2) throw new InvalidDataException();
        string key = Encoding.Unicode.GetString(block[6..keyEnd]);
        bool isText = U16(block[4..]) == 1;
        int valueLength = U16(block[2..]) * (isText ? 2 : 1);
        int valueStart = Math.Min(block.Length, Align4(keyEnd + 2));
        if (valueLength > block.Length - valueStart) throw new InvalidDataException();
        return new(length, key, isText, block.Slice(valueStart, valueLength), block[Math.Min(block.Length, Align4(valueStart + valueLength))..]);
    }

    private readonly ref struct VersionBlock(int length, string key, bool isText, ReadOnlySpan<byte> value, ReadOnlySpan<byte> children)
    {
        internal int Length { get; } = length;
        internal string Key { get; } = key;
        internal bool IsText { get; } = isText;
        internal ReadOnlySpan<byte> Value { get; } = value;
        internal ReadOnlySpan<byte> Children { get; } = children;
    }

    private static bool TryMapRva(PEHeaders headers, long length, uint address, out long offset, out long available)
    {
        offset = available = 0;
        // GetSectionData can materialize a whole section. Use PEReader's section mapping and read only the requested bytes.
        if (address is 0 or > int.MaxValue) return false;
        int index = headers.GetContainingSectionIndex((int)address);
        if (index < 0) return false;
        var section = headers.SectionHeaders[index];
        long rawOffset = (uint)section.PointerToRawData, rawSize = (uint)section.SizeOfRawData;
        long within = (long)address - (uint)section.VirtualAddress;
        if (within < 0 || within >= rawSize || !RawRangeIsValid(headers, length, rawOffset, rawSize)) return false;
        offset = rawOffset + within;
        available = rawSize - within;
        return true;
    }

    private static bool RawRangeIsValid(PEHeaders headers, long length, long offset, long size)
    {
        long tableEnd = (long)headers.PEHeaderStartOffset + (ushort)headers.CoffHeader.SizeOfOptionalHeader + 40L * headers.SectionHeaders.Length;
        return offset >= Math.Max(tableEnd, (uint)headers.PEHeader!.SizeOfHeaders) && offset <= length - size;
    }

    private static int Align4(int value) => (value + 3) & ~3;
    private static ushort U16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16LittleEndian(bytes);
    private static uint U32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);

    private static void ReadAt(FileStream input, long offset, Span<byte> bytes)
    {
        input.Position = offset;
        input.ReadExactly(bytes);
    }
}

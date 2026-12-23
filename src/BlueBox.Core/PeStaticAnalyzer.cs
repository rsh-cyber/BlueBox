using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Text;
using System.Text.RegularExpressions;
using Iced.Intel;

namespace BlueBox.Core;

public sealed partial class AgentCommands
{
    public AgentResult Pe(string path, string mode, string? sourceRoot = null, string? rva = null,
        int? count = null, int? length = null, bool structHint = false, CancellationToken token = default) =>
        PeStaticAnalyzer.Analyze(path, mode, sourceRoot, rva, count, length, structHint, token);
}

/// <summary>Bounded static inspection of a local PE file. No image loading or execution.</summary>
public static class PeStaticAnalyzer
{
    private const int MaxInstructions = 256, MaxSlice = 16384, MaxImports = 2048, MaxExports = 1024;
    private const long MaxFileBytes = 128L << 20;
    private const string ParameterError = "PE 分析参数或输入路径无效，请核对模式、RVA 和授权范围。";
    private const string AnalysisError = "PE 静态分析失败：文件不可读、结构异常或超出安全范围。";

    public static bool TryParseRva(string? text, out uint rva)
    {
        rva = 0;
        if (text == null) return false;
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            var digits = text.AsSpan(2);
            if (digits.Length is < 1 or > 8) return false;
            foreach (char c in digits) if (!char.IsAsciiHexDigit(c)) return false;
            return uint.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out rva);
        }
        return text.Length is >= 1 and <= 10 && text.All(char.IsAsciiDigit) &&
            uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out rva);
    }

    private static bool LocalAbsolute(string path) =>
        Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal) &&
        !path.StartsWith("//", StringComparison.Ordinal) &&
        (!OperatingSystem.IsWindows() || (path.Length >= 3 && char.IsAsciiLetter(path[0]) &&
            path[1] == ':' && !path.AsSpan(2).Contains(':')));

    public static void ValidatePathShape(string path, string? sourceRoot)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl)) throw new ArgumentException(ParameterError);
        if (sourceRoot == null)
        {
            if (!LocalAbsolute(path)) throw new ArgumentException(ParameterError);
            return;
        }

        if (string.IsNullOrWhiteSpace(sourceRoot) || sourceRoot.Any(char.IsControl) ||
            sourceRoot.StartsWith(@"\\", StringComparison.Ordinal) || sourceRoot.StartsWith("//", StringComparison.Ordinal) ||
            Path.IsPathRooted(sourceRoot) && !LocalAbsolute(sourceRoot) || Path.IsPathRooted(path) ||
            path.Contains(':') || path.Replace('\\', '/').Split('/').Any(part =>
                part is "" or "." or ".." || part.EndsWith(' ') || part.EndsWith('.')))
            throw new ArgumentException(ParameterError);
    }

    private static (string File, string? Relative) Resolve(string path, string? sourceRoot)
    {
        ValidatePathShape(path, sourceRoot);
        var round = BlindRoundPaths.Current;
        if (sourceRoot != null)
        {
            string root = AgentPaths.Input(sourceRoot, directory: true);
            if (!LocalAbsolute(root)) throw new ArgumentException(ParameterError);
            round?.CheckInput(root);
            string relative = path.Replace('\\', '/');
            string file = AgentPaths.Input(SafeFiles.Child(root, relative), directory: false);
            if (!LocalAbsolute(file) || !SafeFiles.Within(file, root)) throw new ArgumentException(ParameterError);
            round?.CheckInput(file);
            return (file, relative);
        }

        string absolute = AgentPaths.Input(path, directory: false);
        if (!LocalAbsolute(absolute)) throw new ArgumentException(ParameterError);
        round?.CheckInput(absolute);
        return (absolute, null);
    }

    // Used by the CLI for round and receipt-directory checks before dispatch. Only
    // Analyze opens a data handle. Keep path-validation failures private here too.
    public static string ResolveInputPath(string path, string? sourceRoot)
    {
        try { return Resolve(path, sourceRoot).File; }
        catch (Exception e) when (e is ArgumentException or InvalidDataException or IOException or
            UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            throw new ArgumentException(ParameterError);
        }
    }

    public static AgentResult Analyze(string path, string mode, string? sourceRoot = null, string? rva = null,
        int? count = null, int? length = null, bool structHint = false, CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            uint address = 0;
            switch (mode)
            {
                case "info" when rva == null && count == null && length == null && !structHint: break;
                case "disasm" when TryParseRva(rva, out address) && (count ?? 80) is >= 1 and <= MaxInstructions &&
                    length == null && !structHint: break;
                case "slice" when TryParseRva(rva, out address) && (length ?? 256) is >= 1 and <= MaxSlice &&
                    count == null: break;
                default: throw new ArgumentException(ParameterError);
            }

            var (file, relative) = Resolve(path, sourceRoot);
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (OperatingSystem.IsWindows())
            {
                if (ProbeSource.WindowsLinkCount(stream.SafeFileHandle) != 1)
                    throw new ArgumentException(ParameterError);
                RequireOpenedPath(stream.SafeFileHandle, file);
            }
            if (stream.Length is < 64 or > MaxFileBytes) throw new InvalidDataException(AnalysisError);

            var image = new PeImage(stream, token);
            string fileName = SafeText(Path.GetFileName(file));
            string? relativePath = relative == null ? null : SafeText(relative);
            object result = mode switch
            {
                "info" => image.Info(fileName, relativePath),
                "disasm" => image.Disassemble(fileName, relativePath, address, count ?? 80),
                _ => image.Slice(fileName, relativePath, address, length ?? 256, structHint)
            };
            return new AgentResult(result, Warnings: image.Warnings.ToArray());
        }
        catch (OperationCanceledException) { throw new OperationCanceledException("操作已取消。", token); }
        catch (ArgumentException) { throw new ArgumentException(ParameterError); }
        catch (UnauthorizedAccessException) { throw new UnauthorizedAccessException(AnalysisError); }
        catch (Exception) { throw new InvalidDataException(AnalysisError); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint capacity, uint flags);

    private static void RequireOpenedPath(SafeFileHandle handle, string expected)
    {
        // Check the canonical target on the very handle used for every read.
        // This also rejects a junction/symlink substitution after path validation.
        var path = new StringBuilder(32768);
        uint length = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, 0);
        if (length == 0 || length >= path.Capacity) throw new IOException(AnalysisError);
        string final = path.ToString();
        if (final.StartsWith(@"\\?\", StringComparison.Ordinal)) final = final[4..];
        if (!LocalAbsolute(final) || !Path.GetFullPath(final).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(ParameterError);
    }

    private static string SafeText(string value)
    {
        string user = Environment.UserName;
        if (value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format) ||
            (!string.IsNullOrEmpty(user) && value.Contains(user, StringComparison.OrdinalIgnoreCase)) ||
            Regex.IsMatch(value, @"[A-Za-z]:[\\/]|\\\\|//|(?:^|[\s""'=(:,;])[\\/]", RegexOptions.CultureInvariant))
            return "[redacted]";
        return value;
    }

    private static ushort U16(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]);
    private static uint U32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
    private static ulong U64(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(bytes[offset..]);
    private static string Hex(ulong value) => $"0x{value:X}";

    private readonly record struct PeDirectory(uint Rva, uint Size);

    private sealed record PeSection(string Name, uint VirtualAddress, uint VirtualSize, uint RawOffset,
        uint RawSize, uint MappedSize, uint ReadableRawSize, uint Characteristics)
    {
        public bool Readable => (Characteristics & 0x40000000u) != 0;
        public bool Writable => (Characteristics & 0x80000000u) != 0;
        public bool Executable => (Characteristics & 0x20000000u) != 0;
        public string Flags => (Readable || Writable || Executable)
            ? $"{(Readable ? "R" : "")}{(Writable ? "W" : "")}{(Executable ? "X" : "")}" : "-";
        public bool HasBssTail => VirtualSize > RawSize;
        public ulong End => (ulong)VirtualAddress + MappedSize;
    }

    private sealed record PeImportSymbol(string? Name, ushort? Ordinal, string Symbol, uint? IatRva);
    private sealed record PeImport(string Dll, bool Bound, PeImportSymbol[] Symbols);
    private sealed record PeExport(string? Name, uint Ordinal, string Rva, bool Forwarded);

    private sealed class PeImage
    {
        private readonly FileStream source;
        private readonly CancellationToken token;
        private readonly PeSection[] sections;
        private readonly PeDirectory importDirectory, exportDirectory;
        private readonly int bitness;
        private readonly bool isDll;
        private readonly ulong imageBase;
        private readonly uint sizeOfImage, entryPoint;
        private readonly long fileBytes;
        private string Arch => bitness == 32 ? "x86" : "x64";
        internal List<string> Warnings { get; } = [];

        internal PeImage(FileStream source, CancellationToken token)
        {
            this.source = source;
            this.token = token;
            fileBytes = source.Length;
            byte[] dos = ReadAt(0, 64);
            if (!dos.AsSpan().StartsWith("MZ"u8)) throw new InvalidDataException();
            long peOffset = U32(dos, 60);
            if (peOffset < 64 || peOffset > fileBytes - 24) throw new InvalidDataException();
            byte[] coff = ReadAt(peOffset, 24);
            if (!coff.AsSpan().StartsWith("PE\0\0"u8)) throw new InvalidDataException();
            ushort machine = U16(coff, 4), sectionCount = U16(coff, 6), optionalSize = U16(coff, 20);
            isDll = (U16(coff, 22) & 0x2000) != 0;
            long tableStart = peOffset + 24L + optionalSize;
            long tableEnd = tableStart + 40L * sectionCount;
            if (sectionCount is < 1 or > 96 || optionalSize is < 96 or > 4096 || tableEnd > fileBytes)
                throw new InvalidDataException();
            byte[] opt = ReadAt(peOffset + 24, optionalSize);
            bitness = (machine, U16(opt, 0)) switch
            {
                (0x14c, 0x10b) => 32,
                (0x8664, 0x20b) => 64,
                _ => throw new InvalidDataException()
            };
            int directoryStart = bitness == 32 ? 96 : 112;
            if (optionalSize < directoryStart) throw new InvalidDataException();
            imageBase = bitness == 32 ? U32(opt, 28) : U64(opt, 24);
            entryPoint = U32(opt, 16);
            sizeOfImage = U32(opt, 56);
            uint sizeOfHeaders = U32(opt, 60), directoryCount = U32(opt, directoryStart - 4);
            if (sizeOfImage == 0 || sizeOfHeaders == 0 || sizeOfHeaders < tableEnd || sizeOfHeaders > fileBytes ||
                directoryCount > (optionalSize - directoryStart) / 8)
                throw new InvalidDataException();
            PeDirectory Directory(int index) => index < directoryCount
                ? new(U32(opt, directoryStart + index * 8), U32(opt, directoryStart + index * 8 + 4)) : default;
            exportDirectory = Directory(0);
            importDirectory = Directory(1);

            long headerEnd = Math.Max(tableEnd, sizeOfHeaders);
            sections = new PeSection[sectionCount];
            for (int i = 0; i < sectionCount; i++)
            {
                byte[] row = ReadAt(tableStart + i * 40L, 40);
                int end = Array.IndexOf(row, (byte)0, 0, 8);
                if (end < 0) end = 8;
                string name = SafeText(Encoding.ASCII.GetString(row, 0, end));
                uint virtualSize = U32(row, 8), va = U32(row, 12), rawSize = U32(row, 16), rawOffset = U32(row, 20);
                uint mapped = virtualSize > 0 ? virtualSize : rawSize;
                ulong mapEnd = (ulong)va + mapped;
                if (mapEnd > (1UL << 32)) throw new InvalidDataException();
                uint readable = rawSize != 0 && rawOffset >= headerEnd && (ulong)rawOffset + rawSize <= (ulong)fileBytes
                    ? Math.Min(rawSize, mapped) : 0;
                if (rawSize != 0 && readable == 0 && mapped != 0) Warn("部分节原始范围无效，未读取该范围。");
                sections[i] = new(name, va, virtualSize, rawOffset, rawSize, mapped, readable, U32(row, 36));
            }
            ulong previousEnd = 0;
            foreach (var section in sections.Where(s => s.MappedSize != 0).OrderBy(s => s.VirtualAddress))
            {
                if (section.VirtualAddress < previousEnd) throw new InvalidDataException();
                previousEnd = section.End;
            }
        }

        private void Warn(string message)
        {
            if (Warnings.Count < 32 && !Warnings.Contains(message, StringComparer.Ordinal)) Warnings.Add(message);
        }

        private byte[] ReadAt(long offset, int length)
        {
            token.ThrowIfCancellationRequested();
            if (offset < 0 || length < 0 || offset > fileBytes - length) throw new InvalidDataException();
            var bytes = new byte[length];
            source.Position = offset;
            source.ReadExactly(bytes);
            return bytes;
        }

        private bool TryFindMappedSection(uint rva, out PeSection section, out uint offset)
        {
            foreach (var item in sections)
                if (rva >= item.VirtualAddress && (ulong)rva < item.End)
                {
                    section = item;
                    offset = rva - item.VirtualAddress;
                    return true;
                }
            section = null!;
            offset = 0;
            return false;
        }

        private bool TryMapRaw(uint rva, out long fileOffset, out long availableInSection)
        {
            fileOffset = availableInSection = 0;
            if (!TryFindMappedSection(rva, out var section, out uint offset) || offset >= section.ReadableRawSize) return false;
            fileOffset = (long)section.RawOffset + offset;
            availableInSection = section.ReadableRawSize - (long)offset;
            return true;
        }

        private static bool TryAdd(uint start, ulong delta, out uint rva)
        {
            ulong value = (ulong)start + delta;
            rva = value <= uint.MaxValue ? (uint)value : 0;
            return value <= uint.MaxValue;
        }

        private bool TryRead(uint rva, int length, out byte[] bytes)
        {
            bytes = [];
            if (!TryMapRaw(rva, out long offset, out long available) || available < length) return false;
            bytes = ReadAt(offset, length);
            return true;
        }

        private string? ReadAscii(uint rva, int max = 128)
        {
            if (!TryMapRaw(rva, out long offset, out long available)) return null;
            byte[] bytes = ReadAt(offset, (int)Math.Min(available, max + 1L));
            int end = Array.IndexOf(bytes, (byte)0);
            if (end < 1 || end > max) return null;
            for (int i = 0; i < end; i++) if (bytes[i] is < 32 or > 126) return null;
            return SafeText(Encoding.ASCII.GetString(bytes, 0, end));
        }

        private string? ReadImportName(uint rva)
        {
            // The hint and the complete NUL-terminated name must be in the same raw section.
            if (!TryMapRaw(rva, out long offset, out long available) || available < 4) return null;
            byte[] bytes = ReadAt(offset, (int)Math.Min(available, 131));
            int end = Array.IndexOf(bytes, (byte)0, 2);
            if (end < 3 || end > 130) return null;
            for (int i = 2; i < end; i++) if (bytes[i] is < 32 or > 126) return null;
            return SafeText(Encoding.ASCII.GetString(bytes, 2, end - 2));
        }

        private (PeImport[] Imports, bool Truncated) ReadImports()
        {
            var result = new List<PeImport>();
            if (importDirectory.Rva == 0 && importDirectory.Size == 0) return ([], false);
            bool truncated = false, terminated = false;
            int symbolsRemaining = MaxImports;
            int thunkSize = bitness / 8;
            ulong ordinalMask = bitness == 32 ? 0x80000000UL : 0x8000000000000000UL;
            for (int i = 0; i < 256; i++)
            {
                ulong delta = (ulong)i * 20;
                if (delta + 20 > importDirectory.Size || !TryAdd(importDirectory.Rva, delta, out uint descriptor) ||
                    !TryRead(descriptor, 20, out var bytes)) { truncated = true; break; }
                uint oft = U32(bytes, 0), stamp = U32(bytes, 4), nameRva = U32(bytes, 12), ft = U32(bytes, 16);
                if (oft == 0 && stamp == 0 && U32(bytes, 8) == 0 && nameRva == 0 && ft == 0)
                { terminated = true; break; }
                if (result.Count >= 128 || symbolsRemaining == 0) { truncated = true; break; }
                string? dll = ReadAscii(nameRva);
                if (dll == null) { truncated = true; continue; }
                bool bound = stamp != 0;
                var symbols = new List<PeImportSymbol>();
                uint table = oft != 0 ? oft : bound ? 0 : ft;
                if (bound && oft == 0)
                {
                    Warn("绑定导入缺少原始名称表，只记录 DLL，不跟随绑定地址。");
                    truncated = true;
                }
                else if (table == 0) truncated = true;
                else
                {
                    for (int j = 0; ; j++)
                    {
                        ulong thunkDelta = (ulong)j * (uint)thunkSize;
                        if (!TryAdd(table, thunkDelta, out uint thunk) || !TryRead(thunk, thunkSize, out var raw))
                        { truncated = true; break; }
                        ulong value = thunkSize == 4 ? U32(raw, 0) : U64(raw, 0);
                        if (value == 0) break;
                        if (symbolsRemaining == 0) { truncated = true; break; }
                        uint? iat = ft != 0 && TryAdd(ft, thunkDelta, out uint iatRva) ? iatRva : null;
                        if (ft != 0 && iat == null) { truncated = true; break; }
                        if ((value & ordinalMask) != 0)
                        {
                            ushort ordinal = (ushort)(value & 0xffff);
                            symbols.Add(new(null, ordinal, "#" + ordinal.ToString(CultureInfo.InvariantCulture), iat));
                        }
                        else if (value <= uint.MaxValue && ReadImportName((uint)value) is { } name)
                            symbols.Add(new(name, null, name, iat));
                        else { truncated = true; break; }
                        symbolsRemaining--;
                    }
                }
                result.Add(new(dll, bound, symbols.ToArray()));
            }
            if (!terminated) truncated = true;
            if (truncated) Warn("导入表未完整解析，存在边界、无效项或数量上限。");
            return (result.ToArray(), truncated);
        }

        private (PeExport[] Exports, bool Truncated) ReadExports()
        {
            if (exportDirectory.Rva == 0 && exportDirectory.Size == 0) return ([], false);
            if (exportDirectory.Size < 40 || !TryRead(exportDirectory.Rva, 40, out var header))
            {
                Warn("导出目录范围无效。");
                return ([], true);
            }
            uint ordinalBase = U32(header, 16), functions = U32(header, 20), names = U32(header, 24);
            uint functionTable = U32(header, 28), nameTable = U32(header, 32), ordinalTable = U32(header, 36);
            bool truncated = functions > MaxExports || names > MaxExports;
            var byIndex = new Dictionary<uint, List<string>>();
            for (uint i = 0; i < Math.Min(names, MaxExports); i++)
            {
                if (!TryAdd(nameTable, (ulong)i * 4, out uint nameRow) || !TryRead(nameRow, 4, out var rawName) ||
                    !TryAdd(ordinalTable, (ulong)i * 2, out uint ordRow) || !TryRead(ordRow, 2, out var rawOrdinal))
                { truncated = true; break; }
                uint index = U16(rawOrdinal, 0);
                if (index >= functions || index >= MaxExports || ReadAscii(U32(rawName, 0)) is not { } name)
                { truncated = true; continue; }
                if (!byIndex.TryGetValue(index, out var aliases)) byIndex[index] = aliases = [];
                aliases.Add(name);
            }
            var result = new List<PeExport>();
            for (uint i = 0; i < Math.Min(functions, MaxExports); i++)
            {
                if (!TryAdd(functionTable, (ulong)i * 4, out uint row) || !TryRead(row, 4, out var raw) ||
                    !TryAdd(ordinalBase, i, out uint ordinal))
                { truncated = true; break; }
                uint target = U32(raw, 0);
                if (target == 0) continue;
                bool forwarded = target >= exportDirectory.Rva && (ulong)target < (ulong)exportDirectory.Rva + exportDirectory.Size;
                IEnumerable<string?> aliases = byIndex.TryGetValue(i, out var found) ? found : new string?[] { null };
                foreach (string? name in aliases)
                {
                    if (result.Count >= MaxExports) { truncated = true; break; }
                    result.Add(new(name, ordinal, Hex(target), forwarded));
                }
                if (result.Count >= MaxExports && i + 1 < functions) { truncated = true; break; }
            }
            if (truncated) Warn("导出表未完整解析，存在边界、无效项或数量上限。");
            return (result.ToArray(), truncated);
        }

        internal object Info(string fileName, string? relativePath)
        {
            var (imports, importsTruncated) = ReadImports();
            var (exports, exportsTruncated) = ReadExports();
            source.Position = 0;
            string sha256 = SafeFiles.HashStream(source, token).ToLowerInvariant();
            return new
            {
                mode = "info", fileName, relativePath, fileBytes, sha256, sha256Prefix = sha256[..12],
                arch = Arch, isDll, imageBase = Hex(imageBase), sizeOfImage = Hex(sizeOfImage), entryPointRva = Hex(entryPoint),
                sections = sections.Select(s => new
                {
                    s.Name, s.VirtualAddress, s.VirtualSize, s.RawOffset, s.RawSize, s.MappedSize,
                    s.ReadableRawSize, s.Flags, s.HasBssTail
                }).ToArray(), imports, importsTruncated, exports, exportsTruncated
            };
        }

        private bool TryToRva(ulong va, out uint rva)
        {
            rva = 0;
            if (va < imageBase || va - imageBase > uint.MaxValue) return false;
            rva = (uint)(va - imageBase);
            return true;
        }

        private string? DataString(uint rva)
        {
            if (!TryMapRaw(rva, out long offset, out long available)) return null;
            byte[] bytes = ReadAt(offset, (int)Math.Min(available, 66));
            int asciiEnd = Array.IndexOf(bytes, (byte)0);
            if (asciiEnd is >= 4 and <= 48 && bytes.Take(asciiEnd).All(b => b is >= 32 and <= 126))
                return SafeText(Encoding.ASCII.GetString(bytes, 0, asciiEnd));

            var chars = new StringBuilder();
            for (int i = 0; i + 1 < bytes.Length && chars.Length <= 32; i += 2)
            {
                char c = (char)U16(bytes, i);
                if (c == '\0') return chars.Length is >= 4 and <= 32 ? SafeText(chars.ToString()) : null;
                if (char.IsControl(c) || char.IsSurrogate(c) || char.IsWhiteSpace(c) && c != ' ' ||
                    !char.IsLetterOrDigit(c) && !char.IsPunctuation(c) && !char.IsSymbol(c) && c != ' ')
                    return null;
                chars.Append(c);
            }
            return null;
        }

        private string? Annotate(in Instruction instruction, IReadOnlyDictionary<uint, string> iat)
        {
            for (int i = 0; i < instruction.OpCount; i++)
            {
                if (instruction.GetOpKind(i) != OpKind.Memory || instruction.MemoryIndex != Register.None ||
                    instruction.SegmentPrefix is Register.FS or Register.GS) continue;
                ulong targetVa;
                if (instruction.MemoryBase == Register.None) targetVa = instruction.MemoryDisplacement64;
                else if (bitness == 64 && instruction.MemoryBase == Register.RIP)
                {
                    // Iced 1.22 resolves signed RIP displacements to NextIP + disp
                    // at decode time. Its MemoryDisplacement64 is already the VA.
                    targetVa = instruction.IPRelativeMemoryAddress;
                }
                else continue;
                if (!TryToRva(targetVa, out uint target)) continue;
                bool addressOnly = instruction.Mnemonic == Mnemonic.Lea;
                if (!addressOnly && iat.TryGetValue(target, out string? import)) return "import: " + import;
                if (!TryFindMappedSection(target, out var section, out uint offset) || !section.Readable ||
                    section.Executable || offset >= section.ReadableRawSize) continue;
                string? text = DataString(target);
                if (text != null) return (addressOnly ? "addr-str: \"" : "str: \"") + text + "\"";
                if (addressOnly) return "addr: " + Hex(target);
                if (!section.Writable && TryRead(target, 4, out var constant)) return "const32: " + Hex(U32(constant, 0));
            }
            return null;
        }

        internal object Disassemble(string fileName, string? relativePath, uint rva, int count)
        {
            if (!TryFindMappedSection(rva, out var section, out _) || !section.Executable ||
                !TryMapRaw(rva, out long offset, out long remaining)) throw new ArgumentException(ParameterError);
            ulong ip = checked(imageBase + rva);
            int windowBytes = (int)Math.Min(remaining, count * 15L);
            _ = checked(ip + (ulong)windowBytes);
            byte[] window = ReadAt(offset, windowBytes);
            var (imports, _) = ReadImports();
            var iat = imports.SelectMany(d => d.Symbols.Where(s => s.IatRva.HasValue)
                .Select(s => (Rva: s.IatRva!.Value, Name: d.Dll + "!" + s.Symbol)))
                .GroupBy(s => s.Rva).Where(g => g.Select(s => s.Name).Distinct(StringComparer.Ordinal).Count() == 1)
                .ToDictionary(g => g.Key, g => g.First().Name);
            var reader = new ByteArrayCodeReader(window);
            var decoder = Iced.Intel.Decoder.Create(bitness, reader, ip);
            var formatter = new IntelFormatter();
            var formatted = new StringOutput();
            var instructions = new List<object>(count);
            while (instructions.Count < count && reader.Position < window.Length)
            {
                token.ThrowIfCancellationRequested();
                int start = reader.Position;
                decoder.Decode(out var instruction);
                bool invalid = instruction.IsInvalid || instruction.Length <= 0;
                int consumed = reader.Position - start;
                if (consumed <= 0)
                {
                    reader.Position = start + 1;
                    decoder.IP = checked(ip + (ulong)reader.Position);
                    consumed = 1;
                    invalid = true;
                }
                string? branchTargetRva = null;
                string? annotation = null;
                string mnemonic = invalid ? "invalid" : instruction.Mnemonic.ToString().ToLowerInvariant();
                string text = "invalid";
                if (!invalid)
                {
                    formatter.Format(in instruction, formatted);
                    text = SafeText(formatted.ToStringAndReset());
                    for (int i = 0; i < instruction.OpCount; i++)
                        if (instruction.GetOpKind(i) is OpKind.NearBranch16 or OpKind.NearBranch32 or OpKind.NearBranch64 &&
                            TryToRva(instruction.NearBranchTarget, out uint target))
                        { branchTargetRva = Hex(target); break; }
                    annotation = Annotate(in instruction, iat);
                }
                instructions.Add(new
                {
                    rva = Hex((ulong)rva + (uint)start), length = consumed,
                    bytes = Convert.ToHexString(window.AsSpan(start, consumed)),
                    mnemonic, text, invalid, branchTargetRva, annotation
                });
            }
            bool endOfSection = reader.Position >= remaining;
            return new
            {
                mode = "disasm", fileName, relativePath, fileBytes, arch = Arch, imageBase = Hex(imageBase),
                sectionName = section.Name, flags = section.Flags, rva = Hex(rva),
                requestedCount = count, instructionCount = instructions.Count, instructions,
                endOfSection, nextRva = endOfSection ? null : Hex((ulong)rva + (uint)reader.Position)
            };
        }

        private static object StructureHints(ReadOnlySpan<byte> prefix)
        {
            var u32Le = new uint[prefix.Length / 4];
            var u32Be = new uint[u32Le.Length];
            var u64Le = new ulong[prefix.Length / 8];
            for (int i = 0; i < u32Le.Length; i++)
            {
                u32Le[i] = U32(prefix, i * 4);
                u32Be[i] = BinaryPrimitives.ReadUInt32BigEndian(prefix[(i * 4)..]);
            }
            for (int i = 0; i < u64Le.Length; i++) u64Le[i] = U64(prefix, i * 8);
            return new { u32Le, u32Be, u64Le };
        }

        internal object Slice(string fileName, string? relativePath, uint rva, int length, bool structHint)
        {
            if (!TryFindMappedSection(rva, out var section, out uint offset)) throw new ArgumentException(ParameterError);
            int returnedLength = (int)Math.Min(length, (long)section.MappedSize - offset);
            // Malformed declared raw bytes are not valid virtual zero-fill. Refuse
            // to manufacture bytes for them; only the real virtual tail is zero.
            if (section.RawSize != 0 && section.ReadableRawSize == 0 && offset < Math.Min(section.MappedSize, section.RawSize))
                throw new InvalidDataException();
            int rawBytesRead = offset < section.ReadableRawSize
                ? (int)Math.Min(returnedLength, (long)section.ReadableRawSize - offset) : 0;
            var bytes = new byte[returnedLength];
            if (rawBytesRead > 0) ReadAt((long)section.RawOffset + offset, rawBytesRead).CopyTo(bytes, 0);
            return new
            {
                mode = "slice", fileName, relativePath, fileBytes, arch = Arch, sectionName = section.Name,
                flags = section.Flags, rva = Hex(rva), requestedLength = length, returnedLength, rawBytesRead,
                zeroFilledBytes = returnedLength - rawBytesRead, truncated = returnedLength < length,
                endOfSection = (ulong)offset + (uint)returnedLength >= section.MappedSize,
                hex = Convert.ToHexString(bytes),
                asciiPreview = SafeText(new string(bytes.Select(b => b is >= 32 and <= 126 ? (char)b : '.').ToArray())),
                structHint = structHint ? StructureHints(bytes.AsSpan(0, Math.Min(64, bytes.Length))) : null
            };
        }
    }
}

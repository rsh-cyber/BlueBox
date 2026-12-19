using System.Buffers.Binary;
using System.Buffers.Text;
using System.Text;

namespace BlueBox.Core;

public sealed record DiscArchiveHint(int Session, int Track, string Path, string EngineId, string Engine, string Format);

public sealed record DiscScanSummary(string Source, string Format, int AudioTracks,
    IReadOnlyList<DiscArchiveHint> Archives, string? Installer, bool Limited)
{
    public int PackageCount => Archives.Count;

    public string Description
    {
        get
        {
            string packages = PackageCount == 0 ? "发现 0 个游戏封包" :
                $"发现 {PackageCount} 个游戏封包（{string.Join("、", Archives.GroupBy(archive => archive.Engine)
                    .Select(group => $"{group.Key} {group.Count()} 个"))}）";
            string summary = $"盘内{packages}，{AudioTracks} 条 CD-DA 音轨。";
            if (Installer != null)
                summary += $"检测到安装盘（{Installer}）。可先提取盘内可见文件和 CD-DA 音轨。游戏安装完成后，可扫描安装目录。";
            if (Limited) summary += "部分盘内文件未能在本次扫描中确认。";
            return summary;
        }
    }
}

internal static class DiscContentProbe
{
    private const int MaxFiles = 512;
    private const int MaxBytes = 2 * 1024 * 1024;
    private const int MaxFileBytes = 256 * 1024;
    private const int MaxReads = 4096;
    private const int MaxFileReads = 512;
    private const int HeaderBytes = 265;
    private const int MaxEntries = 200_000;
    private const string Catalog = "catalog-archives";
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private static readonly IReadOnlyDictionary<string, string> EngineNames = EngineProfiles.RegisteredNames
        .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

    // These extensions choose which files to open. The header and directory checks determine their format.
    private static bool Preferred(string extension) => extension is ".xp3" or ".ypf" or ".nsa" or ".sar" or ".ns2" or
        ".rpa" or ".rgssad" or ".rgss2a" or ".rgss3a" or ".int" or ".kif" or ".pkd" or ".pck" or ".pacl" or
        ".afs" or ".ykc" or ".pfs" or ".mpk" or ".cpk" or ".fpk";
    private static bool Common(string extension) => extension is ".arc" or ".pak" or ".dat" or ".bin" or ".pac" or ".pack" or ".data";

    internal static DiscScanSummary Inspect(string source, DiscVolume volume, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        source = Path.GetFullPath(source);
        string root = Path.GetDirectoryName(source)!;
        _ = DataJson.Japanese;
        var preferred = new List<(DiscDataTrack Track, DiscFile File, string Extension)>();
        var common = new List<(DiscDataTrack Track, DiscFile File, string Extension)>();
        var budget = new ProbeBudget();
        bool shield = false, legacy = false;
        foreach (var track in volume.DataTracks)
        {
            var installers = FindInstallers(track.Directory.Files, token);
            foreach (var files in installers.Values)
            {
                shield |= IsShieldInstaller(files);
                legacy |= IsLegacyInstaller(files);
            }
            foreach (var file in track.Directory.Files)
            {
                token.ThrowIfCancellationRequested();
                if (file.Length < 6) continue;
                string extension = Path.GetExtension(file.Name).ToLowerInvariant();
                var candidates = Preferred(extension) ? preferred : Common(extension) ? common : null;
                if (candidates == null || IsInstallerPayload(file.Name, installers)) continue;
                if (candidates.Count == MaxFiles) budget.Limited = true;
                else candidates.Add((track, file, extension));
            }
        }

        var archives = new List<DiscArchiveHint>();
        int opened = 0;
        foreach (var (track, file, extension) in preferred.Concat(common))
        {
            token.ThrowIfCancellationRequested();
            if (++opened > MaxFiles || budget.RemainingBytes == 0 || budget.RemainingReads == 0)
            {
                budget.Limited = true;
                break;
            }
            try
            {
                using var input = new ProbeStream(track.OpenFile(file, token), budget, token);
                string relative = file.Name.Replace('\\', '/');
                if (Identify(input, relative, extension, root, token) is { } archive)
                    archives.Add(new(track.Track.Session, track.Track.Number, relative, archive.Engine,
                        EngineNames[archive.Engine], archive.Format));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                budget.Limited = true;
            }
            catch (Exception error) when (error is InvalidDataException or ArgumentException or OverflowException)
            {
                // An invalid member must not hide the other archives or make its track unreadable.
            }
        }
        string? installer = archives.Count > 0 ? null : shield ? "InstallShield" : legacy ? "传统安装程序" : null;
        return new(source, volume.Info.Format, volume.AudioTracks.Count, archives.AsReadOnly(), installer, budget.Limited);
    }

    [Flags]
    private enum InstallerFiles { None = 0, Setup = 1, Cabinets = 2, Install = 4, Payload = 8, ShieldScript = 16 }

    private static Dictionary<string, InstallerFiles> FindInstallers(IReadOnlyList<DiscFile> files, CancellationToken token)
    {
        var result = new Dictionary<string, InstallerFiles>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            string name = file.Name;
            int slash = name.LastIndexOf('/');
            var kind = name[(slash + 1)..].ToLowerInvariant() switch
            {
                "setup.exe" => InstallerFiles.Setup,
                "data1.cab" or "data2.cab" or "data1.hdr" => InstallerFiles.Cabinets,
                "install.exe" => InstallerFiles.Install,
                "pack.dat" or "setup.dat" => InstallerFiles.Payload,
                "setup.ins" or "_inst32i.ex_" => InstallerFiles.ShieldScript,
                _ => InstallerFiles.None
            };
            if (kind == InstallerFiles.None) continue;
            string directory = slash < 0 ? "" : name[..slash];
            result[directory] = result.GetValueOrDefault(directory) | kind;
        }
        return result;
    }

    private static bool IsShieldInstaller(InstallerFiles files) =>
        (files & (InstallerFiles.Setup | InstallerFiles.Cabinets)) == (InstallerFiles.Setup | InstallerFiles.Cabinets);

    private static bool IsLegacyInstaller(InstallerFiles files) =>
        (files & (InstallerFiles.Install | InstallerFiles.Payload)) == (InstallerFiles.Install | InstallerFiles.Payload);

    private static bool IsInstallerPayload(string name, Dictionary<string, InstallerFiles> installers)
    {
        int slash = name.LastIndexOf('/');
        return name[(slash + 1)..].ToLowerInvariant() is "pack.dat" or "setup.dat" &&
            IsLegacyInstaller(installers.GetValueOrDefault(slash < 0 ? "" : name[..slash]));
    }

    internal static HashSet<string> InstallerShellFiles(IReadOnlyList<DiscFile> files, CancellationToken token)
    {
        var installers = FindInstallers(files, token);
        var drivers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            string directory = DirectoryOf(file.Name);
            string leaf = Path.GetFileName(file.Name).ToLowerInvariant();
            if (Path.GetFileName(directory).Equals("DirectX", StringComparison.OrdinalIgnoreCase) &&
                leaf is "dxsetup.exe" or "directx.inf") drivers.Add(directory);
        }

        var omitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            string directory = DirectoryOf(file.Name);
            string leaf = Path.GetFileName(file.Name).ToLowerInvariant();
            var installer = installers.GetValueOrDefault(directory);
            if (IsInstallerShell(file, leaf, installer) || IsShieldInstaller(installer) &&
                drivers.Contains(directory.Length == 0 ? "DIRECTX" : directory + "/DIRECTX") &&
                leaf is "dsetup.dll" or "dsetup16.dll" or "dsetup32.dll" or "dx.bat")
            {
                omitted.Add(file.Name);
                continue;
            }
            for (string parent = directory; parent.Length > 0; parent = DirectoryOf(parent))
            {
                if (!drivers.Contains(parent)) continue;
                omitted.Add(file.Name);
                break;
            }
        }
        return omitted;
    }

    private static bool IsInstallerShell(DiscFile file, string leaf, InstallerFiles files)
    {
        bool shield = IsShieldInstaller(files);
        if (!shield && !IsLegacyInstaller(files)) return false;
        if (leaf is "setup.exe" or "uninst.exe" or "_isdel.exe" or "autorun.exe" or "autorun.inf") return true;
        if (!shield || file.Length > 4 * 1024 * 1024) return false;
        if (leaf == "data1.cab") return true;
        // These names also occur in games. Require the InstallShield loader or script beside the cabinet.
        return (files & InstallerFiles.ShieldScript) != 0 && leaf is "setup.ins" or "setup.ini" or "setup.lid" or
            "_inst32i.ex_" or "_setup.dll" or "_sys1.cab" or "_user1.cab" or "layout.bin" or "lang.dat" or "os.dat" or "data.tag";
    }

    private static string DirectoryOf(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash < 0 ? "" : path[..slash];
    }

    private static (string Engine, string Format)? Identify(ProbeStream input, string path, string extension,
        string root, CancellationToken token)
    {
        Span<byte> header = stackalloc byte[HeaderBytes];
        header = header[..(int)Math.Min(HeaderBytes, input.Length)];
        input.ReadExactly(header);
        long length = input.Length;

        ReadOnlySpan<byte> xp3 = [0x58, 0x50, 0x33, 0x0d, 0x0a, 0x20, 0x0a, 0x1a, 0x8b, 0x67, 0x01];
        if (header.StartsWith(xp3))
            return IsXp3(input, header) ? ("kirikiri", "XP3") : null;
        if (header.StartsWith("YPF\0"u8))
            return IsYpf(header, length) ? ("yuris", "YPF") : null;
        if (RpaArchive.HasSignature(header))
            return IsRpa(input, header) ? ("renpy", "RPA") : null;
        if (header.StartsWith("RGSSAD\0"u8))
            return IsRgss(header, length) ? ("rgss", "RGSSAD") : null;

        // These three formats lack a distinctive signature. Confirm the real directory before offering extraction.
        if (extension is ".nsa" or ".sar" or ".ns2")
        {
            input.Position = 0;
            string archivePath = SafeFiles.Child(root, path);
            return NscripterArchive.HasDirectory(input, archivePath, input.RemainingBytes - 8, input.MarkLimited, token)
                ? ("nscripter", extension[1..].ToUpperInvariant()) : null;
        }

        if (header.Length >= 16 && header.StartsWith("BURIKO ARC20"u8) &&
            SampleRows(input, 16, Word(header, 12), 128, (row, end) => NamedRange(row, root, 96, 96, 100, end, length, end)))
            return ("bgi", BurikoArchive.Format);
        if (header.Length >= 16 && header.StartsWith("PackFile    "u8) &&
            SampleRows(input, 16, Word(header, 12), 32, (row, end) => NamedRange(row, root, 16, 16, 20, end, length, end)))
            return ("bgi", BurikoArchive.LegacyFormat);
        if (header.Length >= 8 && header.StartsWith("KIF\0"u8) && IsKif(input, Word(header, 4), root))
            return ("catsystem2", "KIF");
        if (header.Length >= 32 && header.StartsWith("PACL"u8) &&
            SampleRows(input, 32, Word(header, 16), 32, (row, end) => NamedRange(row, root, 16, 16, 20, 0, length + 2, end)))
            return ("avg32", "PACL");
        if (header.Length >= 12 && header.StartsWith("PAC "u8) &&
            SampleRows(input, 0x804, Word(header, 8), 40, (row, end) => NamedRange(row, root, 32, 36, 32, 0, length, end)))
            return ("softpal", "PAC");

        if (extension == ".arc" && LegacyArchives.HasAi5DiscDirectory(header, length, input.ReadRange, token))
            return (Catalog, "ARC/AI5WIN");
        if (CatalogFormat(input, header, extension, root) is { } catalog) return (Catalog, catalog);
        if (header.Length >= 8 && header.StartsWith("PACK"u8) && IsAdvDx(input, Word(header, 4), root))
            return ("advdx", "PKD/AdvDX");
        if (KineticArchive.LooksLike(header.ToArray(), length))
        {
            int size = (int)Word(header, 0) - 4;
            input.CheckBudget(size);
            byte[] directory = new byte[size];
            if (input.ReadAt(4, directory) && KineticArchive.Directory(directory, length).Count > 0)
                return ("kinetic", "Kinetic PAK v10");
        }
        if (path[(path.LastIndexOf('/') + 1)..].Equals("Scene.pck", StringComparison.OrdinalIgnoreCase) &&
            SiglusArchive.TrySceneHeader(header, length))
            return (SiglusGame.Id, SiglusGame.SceneFormat);
        return null;
    }

    private static bool IsXp3(ProbeStream input, ReadOnlySpan<byte> header)
    {
        if (header.Length < 19) return false;
        long index = BinaryPrimitives.ReadInt64LittleEndian(header[11..]);
        Span<byte> fields = stackalloc byte[9];
        if (index < 19 || !input.ReadAt(index, fields) || (fields[0] & ~0x81) != 0) return false;
        long stored = BinaryPrimitives.ReadInt64LittleEndian(fields[1..]);
        int indexHeader = (fields[0] & 1) == 0 ? 9 : 17;
        int nextPointer = (fields[0] & 0x80) == 0 ? 0 : 8;
        return stored >= 0 && stored <= input.Length - index - indexHeader - nextPointer;
    }

    private static bool IsYpf(ReadOnlySpan<byte> header, long length)
    {
        if (header.Length < 32 || Word(header, 4) is < 200 or >= 1000) return false;
        long count = Word(header, 8), bytes = Word(header, 12);
        return count is > 0 and <= MaxEntries &&
            (FitsIndex(bytes) || FitsIndex(bytes - 32));

        bool FitsIndex(long size) => size >= count * 24 && size <= 32 * 1024 * 1024 && size <= length - 32;
    }

    private static bool IsRpa(ProbeStream input, ReadOnlySpan<byte> header)
    {
        int end = header.IndexOf((byte)'\n');
        if (end < 24 || !Utf8Parser.TryParse(header.Slice(8, 16), out ulong index, out int used, 'X') ||
            used != 16 || index <= (ulong)end || index > (ulong)(input.Length - 6)) return false;
        if (header.StartsWith("RPA-2.0 "u8))
        {
            if (end != 24) return false;
        }
        else
        {
            if (end < 33 || header[24] != ' ') return false;
            bool v32 = header.StartsWith("RPA-3.2 "u8);
            ReadOnlySpan<byte> key = header[25..end];
            int separator = key.IndexOf((byte)' ');
            if (!v32 && separator >= 0) return false;
            if (v32 && separator >= 0)
            {
                if (separator is < 1 or > 8 || !IsHex(key[..separator])) return false;
                key = key[(separator + 1)..];
            }
            if (key.Length < 8) return false;
            foreach (Range fragment in key.Split((byte)' '))
                if (key[fragment].Length != 8 || !IsHex(key[fragment])) return false;
        }
        Span<byte> zlib = stackalloc byte[2];
        return input.ReadAt((long)index, zlib) && (zlib[0] & 15) == 8 && zlib[0] <= 0x78 &&
            (zlib[1] & 0x20) == 0 && (zlib[0] * 256 + zlib[1]) % 31 == 0;
    }

    private static bool IsHex(ReadOnlySpan<byte> data)
    {
        foreach (byte value in data)
            if (!char.IsAsciiHexDigit((char)value)) return false;
        return true;
    }

    private static bool IsRgss(ReadOnlySpan<byte> header, long length)
    {
        if (header.Length < 12) return false;
        if (header[7] == 1)
        {
            uint nameLength = Word(header, 8) ^ 0xDEADCAFE;
            return nameLength is > 0 and <= 4096 && 16 + nameLength <= length;
        }
        if (header[7] != 3 || header.Length < 28) return false;
        uint key = unchecked(Word(header, 8) * 9 + 3);
        uint nameBytes = Word(header, 24) ^ key;
        long offset = Word(header, 12) ^ key, size = Word(header, 16) ^ key;
        return nameBytes is > 0 and <= 4096 && offset >= 32 + nameBytes && FitsRange(offset, size, 0, length);
    }

    private static bool IsKif(ProbeStream input, long count, string root)
    {
        Span<byte> first = stackalloc byte[72];
        if (count is < 1 or > MaxEntries || 8 + count * first.Length > input.Length || !input.ReadAt(8, first))
            return false;
        return CatSystemArchive.IsEncrypted(first) ? count > 1 :
            SampleRows(input, 8, count, 72, (row, end) => NamedRange(row, root, 64, 64, 68, 0, input.Length, end));
    }

    private static bool IsAdvDx(ProbeStream input, uint count, string root)
    {
        byte? mask = null;
        return SampleRows(input, 8, count, 136, (row, end) =>
        {
            mask ??= row[127];
            Xor(row, mask.Value);
            return NamedRange(row, root, 128, 132, 128, 0, input.Length, end);
        });
    }

    private static string? CatalogFormat(ProbeStream input, ReadOnlySpan<byte> header, string extension, string root)
    {
        long length = input.Length;
        if (header.Length < 8) return null;
        if (header.StartsWith("AFS\0"u8) &&
            SampleRows(input, 8, Word(header, 4), 8, (row, end) => FitsRange(Word(row, 0), Word(row, 4), end, length)))
            return "AFS";
        if (header.Length >= 24 && header.StartsWith("YKC0"u8) && Word(header, 4) is 0x3130 or 0x3230)
        {
            long directory = Word(header, 16), size = Word(header, 20);
            if (directory >= 24 && size % 20 == 0 && SampleRows(input, directory, size / 20, 20, (row, _) =>
                Word(row, 4) is > 0 and <= 1024 && FitsRange(Word(row, 0), Word(row, 4), 24, directory) &&
                FitsRange(Word(row, 8), Word(row, 12), 24, directory))) return "YKC";
        }
        if (header.StartsWith("ALK0"u8) &&
            SampleRows(input, 8, Word(header, 4), 8, (row, end) => FitsRange(Word(row, 0), Word(row, 4), end, length)))
            return "ALK";
        if (header.Length >= 48 && header.StartsWith("CPK "u8) && IsCpk(header, length)) return "CPK";
        if (header.Length >= 15 && (header.StartsWith("pf2"u8) || header.StartsWith("pf6"u8) || header.StartsWith("pf8"u8)) &&
            IsPfs(input, header, root)) return "PFS";

        if (FixedDirectoryFormats.Lookup(header, extension) is { Magic.Length: >= 8 } layout &&
            TryFixedRows(input, header, layout, root)) return layout.Tag;
        if (header.StartsWith("PACK"u8) && Word(header, 4) % 24 == 0 &&
            SampleRows(input, 8, Word(header, 4) / 24, 24, (row, end) => row[8] is > 0 and <= 15 &&
                SafeName(row.Slice(9, row[8]), root) && FitsRange(Word(row, 0), Word(row, 4), end, length)))
            return "PAK/ACE";
        return null;
    }

    private static bool IsCpk(ReadOnlySpan<byte> header, long length)
    {
        long table = BinaryPrimitives.ReadInt64LittleEndian(header[8..]);
        if (table is < 32 or > 32 * 1024 * 1024 || table > length - 16) return false;
        Span<byte> utf = stackalloc byte[32];
        header.Slice(16, utf.Length).CopyTo(utf);
        if (!utf.StartsWith("@UTF"u8))
        {
            int key = 0x655f;
            for (int i = 0; i < utf.Length; i++)
            {
                utf[i] ^= (byte)key;
                key = unchecked(key * 0x4115);
            }
        }
        if (!utf.StartsWith("@UTF"u8)) return false;
        long end = BinaryPrimitives.ReadUInt32BigEndian(utf[4..]) + 8L;
        long rows = BinaryPrimitives.ReadUInt32BigEndian(utf[8..]) + 8L;
        long strings = BinaryPrimitives.ReadUInt32BigEndian(utf[12..]) + 8L;
        long data = BinaryPrimitives.ReadUInt32BigEndian(utf[16..]) + 8L;
        int fields = BinaryPrimitives.ReadUInt16BigEndian(utf[24..]);
        int width = BinaryPrimitives.ReadUInt16BigEndian(utf[26..]);
        return end <= table && rows >= 32 && rows + width <= strings && strings <= data && data <= end &&
            fields is > 0 and <= 1024 && BinaryPrimitives.ReadUInt32BigEndian(utf[28..]) == 1;
    }

    private static bool IsPfs(ProbeStream input, ReadOnlySpan<byte> header, string root)
    {
        bool old = header[2] == '2';
        int countAt = old ? 11 : 7, fields = old ? 20 : 12;
        long count = Word(header, countAt), tableEnd = 7L + Word(header, 3);
        int record = countAt + 4;
        if (count is < 1 or > MaxEntries || tableEnd > input.Length || tableEnd < record + count * (fields + 5))
            return false;
        Span<byte> nameSize = stackalloc byte[4];
        if (!input.ReadAt(record, nameSize)) return false;
        int bytes = (int)Word(nameSize, 0);
        if (bytes is <= 0 or > 1024 || record + 4L + bytes + fields > tableEnd) return false;
        Span<byte> row = stackalloc byte[bytes + fields];
        return input.ReadAt(record + 4, row) &&
            (SafeName(row[..bytes], root) || (!old && SafeName(row[..bytes], root, StrictUtf8))) &&
            FitsRange(Word(row, row.Length - 8), Word(row, row.Length - 4), tableEnd, input.Length);
    }

    private static bool TryFixedRows(ProbeStream input, ReadOnlySpan<byte> header, FixedDirectoryFormats.Layout layout, string root)
    {
        // Sample formats with directly addressable rows. Companion and variable directory layouts need the full scan.
        if (layout.SizeAt < 0 || layout.OffsetAt < 0 || layout.RollingOffset || layout.EndRecord || layout.Contiguous ||
            layout.SkipVacant || layout.SlashMarker || layout.ExtensionAt >= 0 || layout.DirectoryChars > 0 ||
            layout.NameBytes == 0 || layout.CountAt + layout.CountBytes > header.Length ||
            layout.TablePointer > header.Length - 4 || layout.PayloadBasePointer > header.Length - 4 ||
            layout.MinPayloadPointer > header.Length - 4 || layout.FileSizeAt > header.Length - 4) return false;
        long length = input.Length;
        if (layout.FileSizeAt >= 0 && Word(header, layout.FileSizeAt) != length) return false;
        long table = layout.TablePointer < 0 ? layout.TableStart : Word(header, layout.TablePointer);
        long count = layout.CountBytes == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(header[layout.CountAt..]) : Word(header, layout.CountAt);
        if (table < layout.TableStart) return false;
        long origin = layout.PayloadBasePointer < 0 ? 0 : Word(header, layout.PayloadBasePointer);
        long minimum = layout.MinPayloadPointer < 0 ? 0 : Word(header, layout.MinPayloadPointer);
        return SampleRows(input, table, count, layout.Width, (row, end) =>
        {
            var name = row.Slice(layout.NameAt, layout.NameBytes);
            Xor(name, layout.NameMask);
            long baseOffset = layout.RelativeToTableEnd ? end : origin;
            long offset = layout.WideOffset ? BinaryPrimitives.ReadInt64LittleEndian(row[layout.OffsetAt..]) : Word(row, layout.OffsetAt);
            if (offset < 0 || offset > length - baseOffset || (baseOffset != 0 && baseOffset < end) || (minimum != 0 && minimum < end))
                return false;
            offset += baseOffset;
            long size = Word(row, layout.SizeAt);
            return (layout.PlainLengthAt < 0 || Word(row, layout.PlainLengthAt) == size) && SafeName(name, root) &&
                FitsRange(offset, size, Math.Max(minimum, layout.TableStart), length) &&
                (offset >= end || size <= table - offset);
        });
    }

    private delegate bool CheckRow(Span<byte> row, long end);

    private static bool SampleRows(ProbeStream input, long table, long count, int width, CheckRow validate)
    {
        if (count is < 1 or > MaxEntries || table < 0 || !FitsRange(table, count * width, 0, input.Length)) return false;
        long end = table + count * width;
        Span<byte> row = stackalloc byte[width];
        return input.ReadAt(table, row) && validate(row, end) &&
            (count == 1 || input.ReadAt(end - width, row) && validate(row, end));
    }

    private static bool NamedRange(ReadOnlySpan<byte> row, string root, int nameBytes, int offsetAt, int sizeAt,
        long origin, long length, long minimum) => SafeName(row[..nameBytes], root) &&
        FitsRange(origin + Word(row, offsetAt), Word(row, sizeAt), minimum, length);

    private static bool SafeName(ReadOnlySpan<byte> field, string root, Encoding? encoding = null)
    {
        int zero = field.IndexOf((byte)0);
        try
        {
            SafeFiles.Child(root, (encoding ?? DataJson.Japanese).GetString(zero < 0 ? field : field[..zero]));
            return true;
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException) { return false; }
    }

    private static bool FitsRange(long offset, long size, long minimum, long length) =>
        offset >= minimum && offset <= length && size <= length - offset;

    private static uint Word(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);

    private static void Xor(Span<byte> bytes, byte mask)
    {
        if (mask == 0) return;
        for (int i = 0; i < bytes.Length; i++) bytes[i] ^= mask;
    }

    private sealed class ProbeBudget
    {
        internal int RemainingBytes = MaxBytes;
        internal int RemainingReads = MaxReads;
        internal bool Limited;
    }

    private sealed class ProbeStream(Stream source, ProbeBudget budget, CancellationToken token) : Stream
    {
        private int remainingBytes = MaxFileBytes;
        private int remainingReads = MaxFileReads;

        internal int RemainingBytes => Math.Min(remainingBytes, budget.RemainingBytes);
        internal void MarkLimited() => budget.Limited = true;

        internal void CheckBudget(int count)
        {
            if (count <= RemainingBytes && remainingReads > 0 && budget.RemainingReads > 0) return;
            MarkLimited();
            throw new IOException("盘内包头探测达到读取上限。");
        }

        internal bool ReadAt(long offset, Span<byte> destination)
        {
            if (!FitsRange(offset, destination.Length, 0, Length)) return false;
            Position = offset;
            ReadExactly(destination);
            return true;
        }

        internal byte[] ReadRange(long offset, int count)
        {
            if (!FitsRange(offset, count, 0, Length)) throw new InvalidDataException("盘内目录范围超出封包。");
            CheckBudget(count);
            var data = new byte[count];
            Position = offset;
            ReadExactly(data);
            return data;
        }

        public override int Read(Span<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            int count = (int)Math.Min(buffer.Length, Length - Position);
            if (count <= 0) return 0;
            CheckBudget(count);
            remainingReads--;
            budget.RemainingReads--;
            remainingBytes -= count;
            budget.RemainingBytes -= count;
            return source.Read(buffer[..count]);
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override long Length => source.Length;
        public override long Position { get => source.Position; set => source.Position = value; }
        public override long Seek(long offset, SeekOrigin origin) => source.Seek(offset, origin);
        public override bool CanRead => source.CanRead;
        public override bool CanSeek => source.CanSeek;
        public override bool CanWrite => false;
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) source.Dispose();
            base.Dispose(disposing);
        }
    }
}

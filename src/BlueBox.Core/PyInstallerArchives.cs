using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Text;

namespace BlueBox.Core;

internal static class PyInstallerArchives
{
    internal const string Tag = "PYINSTALLER";
    internal const string Owner = "ArcFormats|GameRes.Formats.PyInstaller.PyInstOpener";
    private const int OldCookieSize = 24;
    private const int NewCookieSize = 88;
    private const int MaxNameBytes = 4096;
    private const int MaxEntries = 200_000;
    private const int MaxDirectoryBytes = 32 * 1024 * 1024;
    private static ReadOnlySpan<byte> Magic => [0x4d, 0x45, 0x49, 0x0c, 0x0b, 0x0a, 0x0b, 0x0e];
    private static ReadOnlySpan<byte> SignedDataOid => [0x06, 0x09, 0x2a, 0x86, 0x48, 0x86, 0xf7, 0x0d, 0x01, 0x07, 0x02];
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static string? Candidate(ScanInventory scan, ScanFile file, byte[] head)
    {
        bool standalone = file.Extension == ".pkg";
        if (file.Length < Magic.Length) return null;
        if (file.PyInstallerCookieFound is bool cached) return cached ? Tag : null;
        if (!standalone)
        {
            if (file.Extension is not (".exe" or ".dll")) return null;
            if (scan.Executables.LastOrDefault() is { } executable && ScanInventory.Same(executable.Path, file.Path))
            {
                if (executable.OverlayBytes < OldCookieSize) return null;
            }
            else if (!head.AsSpan().StartsWith("MZ"u8)) return null;
        }
        scan.Token.ThrowIfCancellationRequested();
        file.PyInstallerCookieFound = false;
        try
        {
            using var fileStream = File.OpenRead(file.Path);
            using var source = new ModernIndieCatalog.ProbeStream(fileStream, scan);
            if (FindCookie(source, standalone, scan.Token) is not null)
            {
                file.PyInstallerCookieFound = true;
                return Tag;
            }
            // Retain diagnostics for a truncated or invalid standalone PKG with a terminal signature.
            if (standalone)
            {
                Span<byte> footer = stackalloc byte[(int)Math.Min(source.Length, NewCookieSize)];
                source.Position = source.Length - footer.Length;
                source.ReadExactly(footer);
                if (footer.IndexOf(Magic) >= 0)
                {
                    file.PyInstallerCookieFound = true;
                    return Tag;
                }
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static (int Count, string? Detail) Inspect(Stream source, string path, string tag, CancellationToken token)
    {
        var archive = Directory(source, path, token);
        int count = archive.Members.Count(member => member.Name is not null && member.Issue is null);
        if (count == 0) throw new InvalidDataException("PyInstaller CArchive 没有可导出的本地条目。");
        string layout = archive.Cookie.Size == OldCookieSize ? "旧版 cookie" : "扩展 cookie";
        return (count, $"PyInstaller CArchive {layout}，Python {Version(archive.Cookie.PythonVersion)}，可导出 {count:N0} 项");
    }

    internal static IEnumerable<ResourceSlice> Read(string path, string tag, CancellationToken token,
        Action<string,string,string>? reject)
    {
        using var source = File.OpenRead(path);
        var archive = Directory(source, path, token);
        foreach (var member in archive.Members)
        {
            token.ThrowIfCancellationRequested();
            if (member.Issue is { } issue)
            {
                reject?.Invoke(path, member.OriginalName, issue);
                continue;
            }
            if (member.Name is not { } name) continue;
            byte[]? decoded = null;
            if (member.Compressed)
            {
                try { decoded = Inflate(source, member, token); }
                catch (Exception error) when (error is IOException or InvalidDataException)
                {
                    reject?.Invoke(path, member.OriginalName, error.Message);
                    continue;
                }
            }
            string type = member.Type switch
            {
                's' or 'm' or 'M' => "Python bytecode",
                'z' => "PYZ",
                'Z' => "ZIP",
                'b' => "binary",
                'x' => "data",
                'l' => "splash",
                _ => "opaque"
            };
            yield return new(path, name, member.Position, member.Packed, decoded, Tag)
            {
                ArchiveIndex = member.Index,
                ArchiveLayout = $"CArchive {type} ({member.Type}), Python {Version(archive.Cookie.PythonVersion)}",
                OriginalName = member.OriginalName
            };
        }
    }

    private static Package Directory(Stream source, string path, CancellationToken token)
    {
        var location = FindCookie(source, Path.GetExtension(path).Equals(".pkg", StringComparison.OrdinalIgnoreCase), token)
            ?? throw new InvalidDataException("PyInstaller CArchive cookie 截断或与包范围不符。");
        long position = location.Start + location.TocOffset, end = position + location.TocLength;
        long expanded = 0;
        var members = new List<Member>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        byte[] row = new byte[18 + MaxNameBytes];
        while (position < end)
        {
            token.ThrowIfCancellationRequested();
            if (position > end - 19 || members.Count == MaxEntries)
                throw new InvalidDataException("PyInstaller TOC 截断或条目数超过上限。");
            source.Position = position;
            source.ReadExactly(row.AsSpan(0, 18));
            long length = Dword(row), offset = Dword(row.AsSpan(4)), packed = Dword(row.AsSpan(8)), size = Dword(row.AsSpan(12));
            byte compression = row[16];
            char type = (char)row[17];
            if (length < 19 || length > row.Length || length > end - position ||
                location.Size == NewCookieSize && (length & 15) != 0)
                throw new InvalidDataException("PyInstaller TOC 记录大小无效。");
            if (offset > location.TocOffset || packed > location.TocOffset - offset || compression > 1 ||
                compression == 0 && packed != size || compression == 1 && packed < 6 ||
                packed > LegacyCompression.MaxOutput || size > LegacyCompression.MaxOutput)
                throw new InvalidDataException("PyInstaller 条目位置、压缩标记或大小越界。");
            if (type is < '!' or > '~')
                throw new InvalidDataException("PyInstaller TOC 类型无效。");
            if (size > LegacyCompression.MaxOutput - expanded)
                throw new InvalidDataException("PyInstaller 条目累计展开长度超过上限。");
            expanded += size;
            int nameBytes = (int)length - 18;
            source.ReadExactly(row.AsSpan(18, nameBytes));
            var raw = row.AsSpan(18, nameBytes);
            int nul = raw.IndexOf((byte)0);
            if (nul <= 0 || raw[(nul + 1)..].ContainsAnyExcept((byte)0))
                throw new InvalidDataException("PyInstaller TOC 名称缺少结束符或含无效填充。");
            string originalName = Utf8.GetString(raw[..nul]);
            string? name = null, issue = null;
            if (type is 'd' or 'n')
                issue = type == 'd' ? "PyInstaller 条目依赖包外路径。" : "PyInstaller 条目是符号链接。";
            else if (type == 'o')
            {
                if (packed != 0) throw new InvalidDataException("PyInstaller 运行参数条目含意外数据。");
            }
            else
            {
                try
                {
                    string exportName = originalName;
                    if (type is 's' or 'm' or 'M' && !exportName.EndsWith(".pyc", StringComparison.OrdinalIgnoreCase))
                        exportName += ".pyc";
                    if (type == 'z' && !exportName.EndsWith(".pyz", StringComparison.OrdinalIgnoreCase)) exportName += ".pyz";
                    exportName = CatalogArchives.SafeName(exportName);
                    if (!seen.Add(exportName)) throw new InvalidDataException("PyInstaller 成员同名。");
                    name = exportName;
                }
                catch (InvalidDataException error) { issue = error.Message; }
            }
            members.Add(new(members.Count, originalName, name, type, location.Start + offset, (int)packed, (int)size, compression == 1, issue));
            position += length;
        }
        return new(location, members);
    }

    private static Cookie? FindCookie(Stream source, bool standalone, CancellationToken token)
    {
        long end = source.Length, overlay = 0;
        int padLimit = 0;
        if (!standalone)
        {
            var layout = PeImageLayout.Inspect(source);
            if (!layout.HasValidHeader || layout.RawSectionEnd <= 0 || layout.RawSectionEnd > end - OldCookieSize) return null;
            overlay = layout.RawSectionEnd;
            source.Position = 0;
            using var pe = new PEReader(source, PEStreamOptions.LeaveOpen, (int)Math.Min(source.Length, int.MaxValue));
            if (pe.PEHeaders.PEHeader is not { } header) return null;
            var certificates = header.CertificateTableDirectory;
            if (certificates.RelativeVirtualAddress != 0 || certificates.Size != 0)
            {
                end = certificates.RelativeVirtualAddress;
                if (end < overlay + OldCookieSize || (end & 7) != 0 ||
                    certificates.Size is < 8 or > 16 * 1024 * 1024 || end + certificates.Size != source.Length ||
                    !ValidCertificateTable(source, end, certificates.Size, token)) return null;
                padLimit = 7;
            }
        }
        Span<byte> footer = stackalloc byte[(int)Math.Min(end - overlay, NewCookieSize + padLimit)];
        if (footer.Length < OldCookieSize) return null;
        source.Position = end - footer.Length;
        source.ReadExactly(footer);
        for (int padding = 0; padding <= padLimit; padding++)
        {
            int localEnd = footer.Length - padding;
            if (padding != 0 && footer[localEnd] != 0) break;
            var beforePadding = footer[..localEnd];
            var extended = MatchCookie(beforePadding, NewCookieSize, end - padding, overlay, standalone);
            if (extended is not null) return extended;
            var old = MatchCookie(beforePadding, OldCookieSize, end - padding, overlay, standalone);
            if (old is not null) return old;
        }
        return null;
    }

    private static Cookie? MatchCookie(ReadOnlySpan<byte> bytes, int size, long end, long overlay, bool standalone)
    {
        if (bytes.Length < size) return null;
        var cookie = bytes[^size..];
        if (!cookie.StartsWith(Magic)) return null;
        long length = Dword(cookie[8..]), toc = Dword(cookie[12..]), tocLength = Dword(cookie[16..]);
        uint version = Dword(cookie[20..]);
        long start = end - length;
        if (start < overlay || standalone && start != 0 || tocLength is < 19 or > MaxDirectoryBytes ||
            toc + tocLength + size != length || version is not (>= 20 and <= 49 or >= 200 and <= 499)) return null;
        if (size == NewCookieSize)
        {
            var library = cookie[OldCookieSize..];
            int nul = library.IndexOf((byte)0);
            if (nul <= 0 || library[(nul + 1)..].ContainsAnyExcept((byte)0)) return null;
            foreach (byte value in library[..nul])
                if (value is < 32 or > 126) return null;
        }
        return new(start, size, toc, (int)tocLength, version);
    }

    private static bool ValidCertificateTable(Stream source, long start, int length, CancellationToken token)
    {
        long end = start + length, position = start;
        Span<byte> header = stackalloc byte[8];
        Span<byte> der = stackalloc byte[32];
        int entries = 0;
        while (position < end)
        {
            token.ThrowIfCancellationRequested();
            if (++entries > 128 || position > end - header.Length) return false;
            source.Position = position;
            source.ReadExactly(header);
            long recordLength = BinaryPrimitives.ReadUInt32LittleEndian(header);
            int revision = BinaryPrimitives.ReadUInt16LittleEndian(header[4..]);
            int type = BinaryPrimitives.ReadUInt16LittleEndian(header[6..]);
            long padded = (recordLength + 7) & ~7L;
            if (recordLength < 23 || padded > end - position || revision != 0x0200 || type != 2)
                return false;
            var prefix = der[..(int)Math.Min(der.Length, recordLength - header.Length)];
            source.ReadExactly(prefix);
            if (!ValidSignedDataEnvelope(prefix, recordLength - header.Length))
                return false;
            position += padded;
        }
        return position == end;
    }

    private static bool ValidSignedDataEnvelope(ReadOnlySpan<byte> prefix, long recordSize)
    {
        if (prefix[0] != 0x30) return false;
        int headerLength = 2;
        long contentLength = prefix[1];
        if (contentLength >= 0x80)
        {
            int lengthBytes = (int)contentLength & 0x7f;
            if (lengthBytes is < 1 or > 4 || prefix[2] == 0) return false;
            contentLength = 0;
            for (int i = 0; i < lengthBytes; i++) contentLength = (contentLength << 8) | prefix[headerLength++];
            if (contentLength < 0x80) return false;
        }
        long padding = recordSize - headerLength - contentLength;
        if (padding is < 0 or > 7 || contentLength < SignedDataOid.Length + 2 ||
            prefix.Length < headerLength + SignedDataOid.Length + 2) return false;
        return prefix[headerLength..].StartsWith(SignedDataOid) &&
            prefix[headerLength + SignedDataOid.Length] == 0xa0;
    }

    private static byte[] Inflate(Stream source, Member member, CancellationToken token)
    {
        byte[] packed = new byte[member.Packed], output = new byte[member.Size];
        source.Position = member.Position;
        source.ReadExactly(packed);
        token.ThrowIfCancellationRequested();
        using var input = new MemoryStream(packed, writable: false);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        int position = 0;
        while (position < output.Length)
        {
            token.ThrowIfCancellationRequested();
            int count = zlib.Read(output.AsSpan(position, Math.Min(65536, output.Length - position)));
            if (count == 0) throw new InvalidDataException("PyInstaller zlib 条目提前结束。");
            position += count;
        }
        if (zlib.ReadByte() >= 0) throw new InvalidDataException("PyInstaller zlib 条目超出声明长度。");
        if (Adler32(output, token) != Dword(packed.AsSpan(packed.Length - 4)))
            throw new InvalidDataException("PyInstaller zlib 条目的 Adler-32 校验不符。");
        return output;
    }

    private static uint Adler32(ReadOnlySpan<byte> body, CancellationToken token)
    {
        uint a = 1, b = 0;
        while (!body.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int chunk = Math.Min(5552, body.Length);
            foreach (byte value in body[..chunk]) { a += value; b += a; }
            a %= 65521;
            b %= 65521;
            body = body[chunk..];
        }
        return b << 16 | a;
    }

    private static string Version(uint version) => version >= 100 ? $"{version / 100}.{version % 100}" : $"{version / 10}.{version % 10}";
    private static uint Dword(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32BigEndian(bytes);
    private sealed record Cookie(long Start, int Size, long TocOffset, int TocLength, uint PythonVersion);
    private sealed record Member(int Index, string OriginalName, string? Name, char Type, long Position, int Packed, int Size, bool Compressed, string? Issue);
    private sealed record Package(Cookie Cookie, List<Member> Members);
}

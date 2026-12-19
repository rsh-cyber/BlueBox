using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Text;
using BlueBox.Core;

internal static class Task074PyInstallerTests
{
    private static ReadOnlySpan<byte> Magic => [0x4d, 0x45, 0x49, 0x0c, 0x0b, 0x0a, 0x0b, 0x0e];

    internal static void Run(string work, Action<string,Action> test)
    {
        test("TASK-074 PyInstaller old and new standalone PKG retain compiled and PYZ bytes", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(work, "pyinstaller-layout")).FullName;
            byte[] module = [0xA7, 0x0D, 0x0D, 0x0A, 0x01, 0x00, 0x00, 0x00];
            byte[] pyz = "PYZ\0static bytes"u8.ToArray();
            byte[] text = "compressed payload"u8.ToArray();
            foreach (bool modern in new[] { false, true })
            {
                byte[] package = Package(modern, new("main.pyc", module, 'm'), new("PYZ-00.pyz", pyz, 'z'),
                    new("资源.txt", text, 'x', true));
                string path = Write(root, modern ? "modern.pkg" : "old.pkg", package);
                Demand(Finding(path) is { NativeReadable: true, Entries: 3 }, "The PKG cookie and TOC were not accepted.");
                var rows = Read(path).ToDictionary(row => row.Name);
                Demand(Bytes(rows["main.pyc"]).SequenceEqual(module) && rows["main.pyc"].ArchiveLayout!.Contains("python", StringComparison.OrdinalIgnoreCase),
                    "The compiled member's bytes or type changed.");
                Demand(Bytes(rows["PYZ-00.pyz"]).SequenceEqual(pyz) && rows["PYZ-00.pyz"].ArchiveLayout!.Contains("PYZ", StringComparison.Ordinal),
                    "The PYZ member's bytes or type changed.");
                Demand(Bytes(rows["资源.txt"]).SequenceEqual(text), "The Unicode name or zlib member changed.");
            }
        });
        test("TASK-074 PyInstaller validates a PE overlay against the PE certificate table", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(work, "pyinstaller-exes")).FullName;
            byte[] image = Image();
            byte[] package = Package(true, new Member("asset.bin", [1, 2, 3], 'x'));
            Demand(Finding(Write(root, "bare.exe", image)) is null, "A bare EXE was promoted to a CArchive.");
            Demand(Finding(Write(root, "overlay.exe", [..image, ..package])) is { NativeReadable: true },
                "Valid PE overlay didn't reach the CArchive reader.");
            byte[] weakXp3 = [0x58, 0x50, 0x33, 0x0d, 0x0a, 0x20, 0x0a, 0x1a, 0x8b, 0x67, 0x01, 0];
            byte[] overlayCollision = Package(true, new Member("member.bin", weakXp3, 'x'));
            Demand(Finding(Write(root, "overlay-signature.exe", [..image, ..overlayCollision])) is { NativeReadable: true },
                "A lower-priority embedded member signature masked the archive.");
            BinaryPrimitives.WriteUInt32BigEndian(overlayCollision.AsSpan(weakXp3.Length + 4), 0xffff);
            var fallback = Findings(Write(root, "invalid-overlay-signature.exe", [..image, ..overlayCollision]));
            Demand(fallback.Any(finding => finding.Format == "XP3 (PE 附带)") &&
                fallback.All(finding => finding.ReaderKey != "PYINSTALLER" || !finding.NativeReadable),
                "An invalid CArchive masked the existing PE overlay probe.");
            byte[] signedLayout = WithCertificateTable(image, package);
            string path = Write(root, "signed-layout.exe", signedLayout);
            Demand(Finding(path) is { NativeReadable: true } && Bytes(Read(path).Single()).SequenceEqual(new byte[] { 1, 2, 3 }),
                "PE certificate placement prevented reading the valid preceding archive.");
            // Same bytes without the directory entry may not be treated as a signature tail.
            int securityEntry = CertificateEntry(image);
            signedLayout.AsSpan(securityEntry, 8).Clear();
            Demand(Finding(Write(root, "unverified-tail.exe", signedLayout)) is null, "An arbitrary suffix was accepted as a certificate.");
            // Place the cookie and TOC inside the last mapped section.
            var mapped = image.ToArray();
            package.CopyTo(mapped, mapped.Length - package.Length);
            Demand(Finding(Write(root, "section-only.exe", mapped)) is null, "A cookie inside mapped PE sections was accepted.");
            string barePath = Path.Combine(root, "bare.exe");
            var budgeted = new ScanInventory(root, default);
            budgeted.Report.HeaderBytesRead = 32 * 1024 * 1024;
            var bareFile = new ScanFile { Path = barePath, Length = image.Length };
            Demand(PyInstallerArchives.Candidate(budgeted, bareFile, image[..64]) is null && budgeted.Report.ProbeLimited,
                "A direct PE candidate probe exceeded the shared scan budget.");
        });
        test("TASK-074 PyInstaller filters duplicates, traversal, dependency and symlink targets", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(work, "pyinstaller-paths")).FullName;
            string path = Write(root, "paths.pkg", Package(true, new("data/file.txt", [7], 'x'), new("data\\FILE.txt", [9], 'x'),
                new("../escaped.txt", [8], 'x'), new("external.exe:secret.bin", [], 'd'), new("link", "../external"u8.ToArray(), 'n'),
                new("verbose", [], 'o')));
            var rejected = new List<string>();
            var rows = Read(path, (_, name, _) => rejected.Add(name));
            Demand(rows.Length == 1 && rows[0].Name == "data/file.txt" && Bytes(rows[0]).SequenceEqual(new byte[] { 7 }),
                "The archive allowed an unsafe entry or lost the first safe duplicate.");
            Demand(rejected.Count == 4 && rejected.Contains("external.exe:secret.bin") && rejected.Contains("link"),
                "An external reference or unsafe member lacked a per-entry diagnostic.");
        });
        test("TASK-074 PyInstaller rejects non-local member bounds and truncated cookies", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(work, "pyinstaller-truncated")).FullName;
            byte[] bad = Package(true, new Member("overshoot.txt", [1, 2], 'x'));
            // The two data bytes precede the TOC. Point the first member into that TOC.
            BinaryPrimitives.WriteUInt32BigEndian(bad.AsSpan(6), 3);
            Demand(Finding(Write(root, "range.pkg", bad)) is not { NativeReadable: true }, "A member reading the TOC was accepted.");
            byte[] truncated = Package(true, new Member("short.txt", [1, 2], 'x'))[..^9];
            Demand(Finding(Write(root, "truncated.pkg", truncated)) is not { NativeReadable: true }, "A truncated cookie was accepted.");
            Demand(Finding(Write(root, "ordinary.pkg", "ordinary .pkg contents"u8.ToArray())) is null,
                "An ordinary .pkg extension fabricated a CArchive finding.");
        });
        test("TASK-074 PyInstaller rejects a wrong zlib checksum or expanded length per member", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(work, "pyinstaller-zlib")).FullName;
            foreach (bool badLength in new[] { false, true })
            {
                byte[] data = Package(true, new("broken.bin", "compressed bytes"u8.ToArray(), 'x', true), new("ok.txt", [3], 'x'));
                int toc = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(data.Length - 76));
                if (badLength) BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(toc + 12), 1);
                else
                {
                    int packed = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(toc + 8));
                    data[packed - 1] ^= 1;
                }
                string path = Write(root, "broken-" + badLength + ".pkg", data);
                var rejected = new List<string>();
                var rows = Read(path, (_, name, _) => rejected.Add(name));
                Demand(rows.Length == 1 && rows[0].Name == "ok.txt" && rejected.SequenceEqual(["broken.bin"]),
                    "A broken compressed member escaped validation or blocked valid siblings.");
            }
        });
    }

    private sealed record Member(string Name, byte[] Data, char Type, bool Compress = false);

    private static byte[] Package(bool modern, params Member[] members)
    {
        using var package = new MemoryStream();
        using var toc = new MemoryStream();
        foreach (var member in members)
        {
            int offset = (int)package.Length;
            if (member.Compress)
            {
                using var compressed = new ZLibStream(package, CompressionLevel.SmallestSize, true);
                compressed.Write(member.Data);
            }
            else package.Write(member.Data);
            byte[] name = Encoding.UTF8.GetBytes(member.Name);
            int length = (18 + name.Length + 1 + 15) & ~15;
            var row = new byte[length];
            BinaryPrimitives.WriteUInt32BigEndian(row, (uint)length);
            BinaryPrimitives.WriteUInt32BigEndian(row.AsSpan(4), (uint)offset);
            BinaryPrimitives.WriteUInt32BigEndian(row.AsSpan(8), (uint)(package.Length - offset));
            BinaryPrimitives.WriteUInt32BigEndian(row.AsSpan(12), (uint)member.Data.Length);
            row[16] = member.Compress ? (byte)1 : (byte)0;
            row[17] = (byte)member.Type;
            name.CopyTo(row, 18);
            toc.Write(row);
        }
        byte[] cookie = new byte[modern ? 88 : 24];
        Magic.CopyTo(cookie);
        BinaryPrimitives.WriteUInt32BigEndian(cookie.AsSpan(8), (uint)(package.Length + toc.Length + cookie.Length));
        BinaryPrimitives.WriteUInt32BigEndian(cookie.AsSpan(12), (uint)package.Length);
        BinaryPrimitives.WriteUInt32BigEndian(cookie.AsSpan(16), (uint)toc.Length);
        BinaryPrimitives.WriteUInt32BigEndian(cookie.AsSpan(20), modern ? 311u : 27u);
        if (modern) "python311.dll"u8.CopyTo(cookie.AsSpan(24));
        toc.WriteTo(package);
        package.Write(cookie);
        return package.ToArray();
    }

    private static byte[] Image()
    {
        using var input = File.OpenRead(typeof(object).Assembly.Location);
        using var pe = new PEReader(input);
        int end = pe.PEHeaders.SectionHeaders.Where(section => section.SizeOfRawData > 0)
            .Max(section => section.PointerToRawData + section.SizeOfRawData);
        byte[] image = new byte[end];
        input.Position = 0;
        input.ReadExactly(image);
        image.AsSpan(CertificateEntry(image), 8).Clear();
        return image;
    }

    private static int CertificateEntry(byte[] image)
    {
        int optional = BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(60)) + 24;
        bool pe32Plus = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(optional)) == 0x20b;
        return optional + (pe32Plus ? 112 : 96) + 8 * 4;
    }

    private static byte[] WithCertificateTable(byte[] image, byte[] package)
    {
        int certificateOffset = (image.Length + package.Length + 7) & ~7;
        byte[] envelope = [0x30, 0x0f, 0x06, 0x09, 0x2a, 0x86, 0x48, 0x86, 0xf7, 0x0d, 0x01, 0x07, 0x02, 0xa0, 0x02, 0x30, 0x00];
        byte[] result = new byte[certificateOffset + 32];
        image.CopyTo(result, 0);
        package.CopyTo(result, image.Length);
        int entry = CertificateEntry(image);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(entry), certificateOffset);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(entry + 4), 32);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(certificateOffset), 8 + envelope.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(certificateOffset + 4), 0x0200);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(certificateOffset + 6), 2);
        envelope.CopyTo(result, certificateOffset + 8);
        return result;
    }

    private static FormatFinding? Finding(string path) => Findings(path)
        .SingleOrDefault(finding => finding.File.Path == path && finding.ReaderKey == "PYINSTALLER");

    private static IReadOnlyList<FormatFinding> Findings(string path)
    {
        var scan = new ScanInventory(Path.GetDirectoryName(path)!, default);
        scan.Files.Add(new() { Path = path, Length = new FileInfo(path).Length });
        scan.Inspect(null);
        return scan.Findings;
    }

    private static ResourceSlice[] Read(string path, Action<string,string,string>? reject = null) =>
        CatalogArchives.Read(path, "PYINSTALLER", default, reject, Path.GetDirectoryName(path)!).ToArray();

    private static byte[] Bytes(ResourceSlice row)
    {
        if (row.Decoded is { } decoded) return decoded;
        using var source = File.OpenRead(row.Source);
        source.Position = row.Offset;
        byte[] result = new byte[checked((int)row.Length)];
        source.ReadExactly(result);
        return result;
    }

    private static string Write(string root, string name, byte[] bytes)
    {
        string path = Path.Combine(root, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void Demand(bool condition, string error)
    {
        if (!condition) throw new InvalidOperationException(error);
    }
}

using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class Task074CabinetTests
{
    // libmspack's independent mszip_lzx_qtm.cab regression vector.
    // https://github.com/kyz/libmspack/blob/master/libmspack/test/test_files/cabd/mszip_lzx_qtm.cab
    private const string MixedCabinet = "TVNDRgAAAAB7AQAAAAAAADwAAAAAAAAAAwEDAAMAAAAAAAAAhgAAAAEAAQDJAAAAAQADEkMBAAABACISOQAAAAAAAAAAAGwiulkgAG1zemlwLnR4dAC7AAAAAAAAAAEAbCK6WSAAbHp4LnR4dAA7AAAAAAAAAAIAbCK6WSAAcXRtLnR4dAA2eZKJOwA5AENL80xTqMwvVUhOzFMoSk1MUSjJyCzWAZKpCr7BUZ4BCimpyfm5BUWpxcX5RQqZxQrl+UXZmXnpilwA6QYIInIAuwBbgICNABCyCwAAAAAiAABVDkPAUvI+jItzQfAIXpERppe8R6h/fyAsAAAAADACAwB4IDGNjWBfE36/QBAAAAAAAACGCIohL+Nz0b7vl52XmtEBOdgUs7wmWVc/JhkEYabj5I/fIdp20PU5U9oKjpe5ALb9LexLMAA7ANYGaQvLR/AsKjqPLKu7PLkzAYvYWEt7AbpvbVFuOsNnQkvrAjZD1mZWyp5yzDAAAA==";
    // libmspack's reserve_HFD.cab, with a first-block checksum independently checked by Windows expand.exe.
    private const string ReservedCabinet = "TVNDRgAAAADiAAAAAAAAAGQAAAAAAAAAAwEBAAIABAABAAAAGgAaGHJlc2VydmVkIGhlYWRlciB0ZXN0IDEyMzQ1mAAAAAIAAAByZXNlcnZlZCBmb2xkZXIgdGVzdCAxMjM0NQUAAAAAAAAAAABsIrpZIAB0ZXN0MS50eHQABQAAAAUAAAAAAGwiulkgAHRlc3QyLnR4dABbVUFABQAFAHJlc2VydmVkIGRhdGEgdGVzdCAxMjM0NVRFU1QKAAAAAAUABQByZXNlcnZlZCBkYXRhIHRlc3QgMTIzNDV0ZXN0Cg==";

    internal static void Run(string work, Action<string,Action> test)
    {
        test("TASK-074 CAB Copy and native MSZIP, LZX, Quantum extract reference bytes", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(work, "cabinet-codecs")).FullName;
            string copy = Write(root, "copy.cab", Cabinet("readme.txt", "Copy bytes"u8));
            string mixed = Write(root, "mixed.cab", Convert.FromBase64String(MixedCabinet));
            Demand(Scan(copy).NativeReadable && Scan(mixed).NativeReadable, "Both cabinets should scan through CAB.");
            Demand(Read(copy, "CAB").Single().Decoded!.AsSpan().SequenceEqual("Copy bytes"u8), "Copy bytes changed.");
            var hashes = Read(mixed, "CAB").ToDictionary(row => row.Name, row => Hash(row.Decoded!));
            Demand(hashes.Count == 3 &&
                hashes["mszip.txt"] == "6A2D9536B995C42A9B9DAA2C2EAABF9A1E13E594669A420F8D3E66150AF33CFF" &&
                hashes["lzx.txt"] == "E978598104671296857E0543F4280F4D4E0506DD3CAD5162E9F2A4F604FAFC78" &&
                hashes["qtm.txt"] == "BDCFDAF09E54D61F950B165B201D4AD5F5ACFDECFF1FC5641E382AA382C74B45",
                "Native cabinet method bytes disagree with the independently extracted reference.");
        });
        test("TASK-074 MSU emits nested CAB and update XML unchanged", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(work, "msu-members")).FullName;
            byte[] nested = Cabinet("payload.txt", "news"u8);
            byte[] xml = "<unattend />"u8.ToArray();
            string path = Write(root, "example.msu", Cabinet(("update.cab", nested), ("update.xml", xml)));
            var finding = Scan(path);
            Demand(finding.ReaderKey == "MSU" && finding.NativeReadable, "An MSCF-backed MSU must have its own reader.");
            var rows = Read(path, "MSU").ToDictionary(row => row.Name);
            Demand(rows["update.cab"].Decoded!.SequenceEqual(nested) && rows["update.xml"].Decoded!.SequenceEqual(xml),
                "MSU extraction altered the nested cabinet or update manifest.");
            Demand(rows["update.cab"].ArchiveLayout!.Contains("CAB", StringComparison.Ordinal), "Validated nested CAB was not identified.");
        });
        test("TASK-074 MSU keeps a malformed nested cabinet with its own issue", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(work, "msu-invalid-nested")).FullName;
            byte[] nested = "MSCFtruncated"u8.ToArray();
            string path = Write(root, "example.msu", Cabinet("update.cab", nested));
            var rejections = new List<string>();
            var row = Read(path, "MSU", (_, name, _) => rejections.Add(name)).Single();
            Demand(row.Decoded!.SequenceEqual(nested) && row.Issue.Length > 0 && rejections.Count == 0,
                "The unverified nested CAB needs to keep its raw bytes and a non-fatal issue.");
        });
        test("TASK-074 CAB rejects corrupt CFDATA checksum, ranges and member spans before native decode", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(work, "cabinet-invalid")).FullName;
            byte[] checksum = Convert.FromBase64String(MixedCabinet);
            int dataOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(checksum.AsSpan(36));
            checksum[dataOffset + 9] ^= 0x20;
            byte[] blockSize = Cabinet("ok.txt", "content"u8);
            int offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(blockSize.AsSpan(36));
            BinaryPrimitives.WriteUInt16LittleEndian(blockSize.AsSpan(offset + 4), 0xffff);
            byte[] span = Cabinet("ok.txt", "content"u8);
            BinaryPrimitives.WriteUInt32LittleEndian(span.AsSpan(48), 100);
            foreach (var (name, data) in new[] { ("checksum.cab", checksum), ("block.cab", blockSize), ("member.cab", span) })
            {
                var found = Scan(Write(root, name, data));
                Demand(found.ReaderKey == "CAB" && !found.NativeReadable && found.Warning.Length > 0,
                    name + " should be reported as a rejected CAB.");
            }
        });
        test("TASK-074 CAB includes per-block reserve bytes in its checksum", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(work, "cabinet-reserve")).FullName;
            byte[] data = Convert.FromBase64String(ReservedCabinet);
            string path = Write(root, "reserved.cab", data);
            var rows = Read(path, "CAB");
            Demand(rows.Length == 2 && rows[0].Decoded!.AsSpan().SequenceEqual("TEST\n"u8) &&
                rows[1].Decoded!.AsSpan().SequenceEqual("test\n"u8), "CFDATA reserve layout changed the payloads.");
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(152), 0x5456455b);
            var finding = Scan(Write(root, "without-reserve.cab", data));
            Demand(!finding.NativeReadable && finding.Warning.Contains("校验和", StringComparison.Ordinal),
                "CFDATA checksum omitted the reserved block bytes.");
        });
        test("TASK-074 CAB reports multivolume and filters unsafe and duplicate names", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(work, "cabinet-paths")).FullName;
            byte[] split = Cabinet("ok.txt", "one"u8);
            split[30] = 2;
            byte[] continued = Cabinet("ok.txt", "one"u8);
            BinaryPrimitives.WriteUInt16LittleEndian(continued.AsSpan(52), 0xfffe);
            foreach (var data in new[] { split, continued })
            {
                var volume = Scan(Write(root, "split.cab", data));
                Demand(!volume.NativeReadable && volume.Warning.Contains("分卷", StringComparison.Ordinal),
                    "The CAB volume dependency needs a diagnostic.");
            }
            var rejected = new List<string>();
            string path = Write(root, "paths.cab", Cabinet(("content.txt", [8]), ("../external.txt", [9]), ("CONTENT.TXT", [10])));
            var member = Read(path, "CAB", (_, name, _) => rejected.Add(name)).Single();
            Demand(member.Name == "content.txt" && member.Decoded!.SequenceEqual(new byte[] { 8 }) && rejected.Count == 2,
                "An unsafe or duplicate CAB name escaped the member filter.");
        });
        test("TASK-074 MS Delta requires a selected hash-pinned baseline and validates output", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(work, "delta-forward")).FullName;
            byte[] before = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("document before update\n", 60)));
            byte[] after = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("document before update\n", 60)) + "new paragraph\n");
            byte[] delta = CreateDeltaFixture(before, after);
            string path = Write(root, "change.delta", delta);
            var missing = Scan(path);
            Demand(missing.ReaderKey == "MSDELTA" && !missing.NativeReadable && missing.Warning.Contains("基", StringComparison.Ordinal),
                "A bare delta must disclose its required baseline.");
            string baseline = Write(root, "baseline.bin", before);
            WriteHandoff(path, "baseline.bin", Hash(before), Hash(after));
            Demand(Scan(path).NativeReadable && Read(path, "MSDELTA").Single().Decoded!.SequenceEqual(after),
                "System MS Delta restoration disagrees with the known target.");
            Demand(File.ReadAllBytes(path).SequenceEqual(delta) && File.ReadAllBytes(baseline).SequenceEqual(before),
                "Applying a delta changed the input or baseline.");
            File.WriteAllBytes(baseline, new byte[before.Length]);
            Demand(!Scan(path).NativeReadable && Rejected(path, "MSDELTA", "SHA-256"), "Wrong baseline hash was not rejected.");
            File.WriteAllBytes(baseline, before);
            WriteHandoff(path, "baseline.bin", Hash(before), Hash(before));
            Demand(Rejected(path, "MSDELTA", "SHA-256"), "A wrong expected target hash returned output.");
            WriteHandoff(path, "../baseline.bin", Hash(before), Hash(after));
            Demand(!Scan(path).NativeReadable, "An out-of-directory baseline was accepted.");
        });
        test("TASK-074 MS Delta identifies unknown variants and requires reverse direction explicitly", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(work, "delta-variants")).FullName;
            var unknown = Scan(Write(root, "unknown.delta", "PA99unknown"u8.ToArray()));
            Demand(unknown.ReaderKey == "MSDELTA" && !unknown.NativeReadable && unknown.Warning.Contains("PA99", StringComparison.Ordinal),
                "An unknown MS Delta variant should be reported only.");
            byte[] before = "first line\nsecond line\n"u8.ToArray(), after = "first line\nsecond changed line\n"u8.ToArray();
            byte[] forward = CreateDeltaFixture(before, after);
            byte[] reverse = ReverseDeltaFixture(before, forward);
            string path = Write(root, "reverse.delta", reverse);
            Write(root, "current.bin", after);
            var bare = Scan(path);
            Demand(!bare.NativeReadable && bare.Warning.Contains("反向", StringComparison.Ordinal), "Reverse delta was not identified.");
            WriteHandoff(path, "current.bin", Hash(after), Hash(before));
            Demand(!Scan(path).NativeReadable, "A reverse delta must select reverse direction explicitly.");
            WriteHandoff(path, "current.bin", Hash(after), Hash(before), "reverse");
            Demand(Read(path, "MSDELTA").Single().Decoded!.SequenceEqual(before), "Reverse delta restored the wrong version.");
        });
        test("TASK-074 MS Delta rejects a native-declared target larger than its output budget", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(work, "delta-budget")).FullName;
            byte[] target = new byte[32 * 1024 * 1024 + 1];
            byte[] delta = CreateDeltaFixture([], target, 0x00020000);
            var finding = Scan(Write(root, "large.delta", delta));
            Demand(!finding.NativeReadable && finding.Warning.Contains("上限", StringComparison.Ordinal), "Oversize target missed the output budget.");
        });
        test("TASK-074 MS Delta validates the update container CRC prefix", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(work, "delta-crc-prefix")).FullName;
            byte[] before = "small fixture input"u8.ToArray(), after = "small fixture output"u8.ToArray();
            byte[] delta = CreateDeltaFixture(before, after);
            uint crc = uint.MaxValue;
            foreach (byte value in delta)
            {
                crc ^= value;
                for (int bit = 0; bit < 8; bit++) crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xedb88320;
            }
            byte[] wrapped = [0, 0, 0, 0, ..delta];
            BinaryPrimitives.WriteUInt32LittleEndian(wrapped, ~crc);
            Write(root, "baseline.bin", before);
            string path = Write(root, "wrapped.delta", wrapped);
            WriteHandoff(path, "baseline.bin", Hash(before), Hash(after));
            Demand(Read(path, "MSDELTA").Single().Decoded!.SequenceEqual(after), "A valid CRC wrapper altered MS Delta output.");
            wrapped[0] ^= 1;
            File.WriteAllBytes(path, wrapped);
            Demand(!Scan(path).NativeReadable && Rejected(path, "MSDELTA", "CRC-32"), "A corrupt update container prefix was ignored.");
        });
    }

    private static byte[] Cabinet(string name, ReadOnlySpan<byte> data) => Cabinet((name, data.ToArray()));

    private static byte[] Cabinet(params (string Name, byte[] Data)[] entries)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        int packed = entries.Sum(row => row.Data.Length);
        int table = 44;
        int blocks = table + entries.Sum(row => 17 + Encoding.UTF8.GetByteCount(row.Name));
        writer.Write("MSCF"u8); writer.Write(0u); writer.Write(blocks + 8 + packed); writer.Write(0u);
        writer.Write(table); writer.Write(0u); writer.Write((byte)3); writer.Write((byte)1);
        writer.Write((ushort)1); writer.Write((ushort)entries.Length); writer.Write((ushort)0);
        writer.Write((ushort)0); writer.Write((ushort)0);
        writer.Write(blocks); writer.Write((ushort)1); writer.Write((ushort)0);
        int offset = 0;
        foreach (var (name, data) in entries)
        {
            writer.Write(data.Length); writer.Write(offset); writer.Write((ushort)0); writer.Write(0u);
            writer.Write((ushort)0xa0); writer.Write(Encoding.UTF8.GetBytes(name)); writer.Write((byte)0);
            offset += data.Length;
        }
        writer.Write(0u); writer.Write((ushort)packed); writer.Write((ushort)packed);
        foreach (var (_, data) in entries) writer.Write(data);
        return stream.ToArray();
    }

    private static FormatFinding Scan(string path)
    {
        var scan = new ScanInventory(Path.GetDirectoryName(path)!, default);
        scan.Files.Add(new() { Path = path, Length = new FileInfo(path).Length });
        scan.Inspect(null);
        return scan.Findings.Single(finding => finding.File.Path == path && finding.ReaderKey is "CAB" or "MSU" or "MSDELTA");
    }

    private static ResourceSlice[] Read(string path, string key, Action<string,string,string>? reject = null) =>
        CatalogArchives.Read(path, key, default, reject, Path.GetDirectoryName(path)!).ToArray();

    private static bool Rejected(string path, string key, string reason)
    {
        try { return Read(path, key, (_, _, _) => { }).Length == 0 && Scan(path).Warning.Contains(reason, StringComparison.Ordinal); }
        catch (InvalidDataException error) { return error.Message.Contains(reason, StringComparison.Ordinal); }
    }

    private static string Write(string root, string name, byte[] bytes)
    {
        string path = Path.Combine(root, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void WriteHandoff(string path, string source, string sourceSha256, string targetSha256, string direction = "forward") =>
        File.WriteAllText(path + ".bluebox-delta.json",
            JsonSerializer.Serialize(new { schema = "bluebox-msdelta-v1", source, sourceSha256, targetSha256, direction }));

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static void Demand(bool condition, string error)
    {
        if (!condition) throw new InvalidOperationException(error);
    }

    private static byte[] CreateDeltaFixture(byte[] source, byte[] target, long flags = 0)
    {
        var sourcePin = GCHandle.Alloc(source, GCHandleType.Pinned);
        var targetPin = GCHandle.Alloc(target, GCHandleType.Pinned);
        try
        {
            if (!CreateDeltaB(1, flags, 0, new(sourcePin, source), new(targetPin, target), default, default, default,
                IntPtr.Zero, 0x8004, out var output)) throw new Win32Exception();
            return UnmanagedBytes(output);
        }
        finally { targetPin.Free(); sourcePin.Free(); }
    }

    private static byte[] ReverseDeltaFixture(byte[] source, byte[] delta)
    {
        var sourcePin = GCHandle.Alloc(source, GCHandleType.Pinned);
        var deltaPin = GCHandle.Alloc(delta, GCHandleType.Pinned);
        try
        {
            if (!ApplyDeltaGetReverseB(0, new(sourcePin, source), new(deltaPin, delta), IntPtr.Zero,
                out var target, out var reverse)) throw new Win32Exception();
            DeltaFree(target.Address);
            return UnmanagedBytes(reverse);
        }
        finally { deltaPin.Free(); sourcePin.Free(); }
    }

    private static byte[] UnmanagedBytes(DeltaOutput output)
    {
        try
        {
            byte[] result = new byte[checked((int)output.Size)];
            Marshal.Copy(output.Address, result, 0, result.Length);
            return result;
        }
        finally { DeltaFree(output.Address); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct DeltaInput(IntPtr Address, nuint Size, int Editable)
    {
        internal DeltaInput(GCHandle pin, byte[] bytes) : this(pin.AddrOfPinnedObject(), (nuint)bytes.Length, 0) { }
    }
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct DeltaOutput(IntPtr Address, nuint Size);

    [DllImport("msdelta.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDeltaB(long fileType, long setFlags, long resetFlags, DeltaInput source, DeltaInput target,
        DeltaInput sourceOptions, DeltaInput targetOptions, DeltaInput globalOptions, IntPtr fileTime, uint hash, out DeltaOutput delta);

    [DllImport("msdelta.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ApplyDeltaGetReverseB(long flags, DeltaInput source, DeltaInput delta, IntPtr fileTime,
        out DeltaOutput target, out DeltaOutput reverse);

    [DllImport("msdelta.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeltaFree(IntPtr buffer);
}

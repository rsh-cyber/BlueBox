using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static class MsDeltaArchives
{
    internal const string Tag = "MSDELTA";
    internal const string Owner = "Microsoft|MSDelta";
    private const string HandoffSuffix = ".bluebox-delta.json";
    private const int MaxFileSize = 32 * 1024 * 1024;
    private const long ReverseFileType = 0x100;
    private const long AllowPa19 = 1;

    internal static string? Candidate(ScanInventory scan, ScanFile file, byte[] head)
    {
        if (KnownVersion(head) || head.Length >= 8 && KnownVersion(head.AsSpan(4))) return Tag;
        return file.Extension is ".delta" or ".dlt" or ".patch" && IsVersion(head) ? Tag : null;
    }

    internal static (int Count, string? Detail) Inspect(Stream stream, string path, string tag, CancellationToken token)
    {
        var delta = Describe(stream, token);
        VerifyHandoff(path, delta.Reverse, token, stream as ModernIndieCatalog.ProbeStream);
        string direction = delta.Reverse ? "反向" : "正向";
        return (1, $"MS Delta {delta.Version} {direction}差分，基文件 SHA-256 已核对，声明输出 {delta.TargetBytes:N0} 字节");
    }

    internal static IEnumerable<ResourceSlice> Read(string path, string tag, CancellationToken token,
        Action<string,string,string>? reject)
    {
        using var stream = File.OpenRead(path);
        var delta = Describe(stream, token);
        var (baseline, targetHash) = VerifyHandoff(path, delta.Reverse, token);
        byte[] restored = Apply(baseline, delta, token);
        CheckHash(restored, targetHash, "还原结果", token);
        string outputName = CatalogArchives.SafeName(Path.GetFileNameWithoutExtension(path) + ".reconstructed.bin");
        yield return new(path, outputName, 0, stream.Length, restored, Tag)
        {
            ArchiveIndex = 0,
            ArchiveLayout = $"{delta.Version} {(delta.Reverse ? "reverse" : "forward")}",
            OriginalName = Path.GetFileName(path)
        };
    }

    private static Delta Describe(Stream stream, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new InvalidDataException("MS Delta 需要 Windows 系统解码器。");
        byte[] bytes = ReadBounded(stream, MaxFileSize, "MS Delta 输入", token);
        int offset = KnownVersion(bytes) ? 0 : bytes.Length >= 8 && KnownVersion(bytes.AsSpan(4)) ? 4 : 0;
        var data = bytes.AsSpan(offset);
        if (!IsVersion(data)) throw new InvalidDataException("MS Delta 签名无效或已截断。");
        string version = Encoding.ASCII.GetString(data[..4]);
        if (!KnownVersion(data)) throw new InvalidDataException($"MS Delta {version} 版本不受支持。");
        if (offset != 0)
        {
            uint crc = 0;
            for (int start = 0; start < data.Length; start += 65536)
            {
                token.ThrowIfCancellationRequested();
                crc = CatalogArchives.Crc32(data.Slice(start, Math.Min(65536, data.Length - start)), crc);
            }
            if (crc != BinaryPrimitives.ReadUInt32LittleEndian(bytes))
                throw new InvalidDataException("MS Delta 前置 CRC-32 错误。");
        }

        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            if (!GetDeltaInfoB(new(handle, bytes.Length, offset), out var info))
                throw new InvalidDataException($"系统解码器不能验证 MS Delta {version} 头或版本（{Marshal.GetLastPInvokeError()}）。");
            token.ThrowIfCancellationRequested();
            if (info.TargetSize > MaxFileSize) throw new InvalidDataException("MS Delta 声明的输出长度超过 32 MiB 上限。");
            if (info.HashSize > 32) throw new InvalidDataException("MS Delta 头的目标校验范围无效。");
            return new(bytes, offset, version, (info.FileTypeSet & ReverseFileType) != 0, (int)info.TargetSize);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        { throw new InvalidDataException("此 Windows 版本缺少所需的 MS Delta API。", error); }
        finally { handle.Free(); }
    }

    private static (byte[] Source, byte[] TargetHash) VerifyHandoff(string path, bool reverse, CancellationToken token,
        ModernIndieCatalog.ProbeStream? probe = null)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string handoff = SafeFiles.CheckProjectPath(directory, path + HandoffSuffix);
        if (!File.Exists(handoff))
        {
            string direction = reverse ? "反向" : "正向";
            throw new InvalidDataException($"MS Delta {direction}差分需要显式的基文件及源、目标 SHA-256（同目录 {Path.GetFileName(handoff)}）。");
        }
        using var stream = File.OpenRead(handoff);
        using var meteredHandoff = probe?.Meter(stream);
        byte[] data = ReadBounded(meteredHandoff ?? stream, 4096, "MS Delta 基文件说明", token);
        Dictionary<string, string> values = new(StringComparer.Ordinal);
        try
        {
            using var json = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 2 });
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("MS Delta 基文件说明必须为 JSON 对象。");
            foreach (var item in json.RootElement.EnumerateObject())
                if (item.Name is not ("schema" or "source" or "sourceSha256" or "targetSha256" or "direction") ||
                    item.Value.ValueKind != JsonValueKind.String || !values.TryAdd(item.Name, item.Value.GetString()!))
                    throw new InvalidDataException("MS Delta 基文件说明含未知、无效或重复字段。");
        }
        catch (JsonException error) { throw new InvalidDataException("MS Delta 基文件说明的 JSON 无效。", error); }
        if (values.GetValueOrDefault("schema") != "bluebox-msdelta-v1" || values.GetValueOrDefault("source") is not { } relative)
            throw new InvalidDataException("MS Delta 基文件说明缺少受支持的 schema 或 source。");
        if (values.GetValueOrDefault("direction") != (reverse ? "reverse" : "forward"))
            throw new InvalidDataException("MS Delta 基文件说明的 direction 与差分方向不符。");
        byte[] sourceHash = ReadHash(values, "sourceSha256"), targetHash = ReadHash(values, "targetSha256");
        string target = SafeFiles.CheckProjectPath(directory, SafeFiles.Child(directory, CatalogArchives.SafeName(relative)));
        if (target.Equals(path, StringComparison.OrdinalIgnoreCase) || target.Equals(handoff, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(target))
            throw new InvalidDataException("MS Delta 指定的基文件缺失或指向输入差分/说明。");
        using var source = File.OpenRead(target);
        using var meteredBaseline = probe?.Meter(source);
        byte[] baseline = ReadBounded(meteredBaseline ?? source, MaxFileSize, "MS Delta 基文件", token);
        CheckHash(baseline, sourceHash, "基文件", token);
        return (baseline, targetHash);
    }

    private static byte[] ReadHash(Dictionary<string,string> values, string key)
    {
        if (values.GetValueOrDefault(key) is { Length: 64 } value)
        {
            try { return Convert.FromHexString(value); }
            catch (FormatException) { }
        }
        throw new InvalidDataException($"MS Delta 基文件说明的 {key} 必须是 64 位十六进制 SHA-256。");
    }

    private static void CheckHash(byte[] bytes, byte[] expected, string label, CancellationToken token)
    {
        using var input = new MemoryStream(bytes, writable: false);
        if (!Convert.ToHexString(expected).Equals(SafeFiles.HashStream(input, token), StringComparison.Ordinal))
            throw new InvalidDataException($"MS Delta {label} SHA-256 不符。");
    }

    private static byte[] Apply(byte[] source, Delta delta, CancellationToken token)
    {
        var sourcePin = GCHandle.Alloc(source, GCHandleType.Pinned);
        var deltaPin = GCHandle.Alloc(delta.Bytes, GCHandleType.Pinned);
        DeltaOutput output = default;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!ApplyDeltaB(delta.Version == "PA19" ? AllowPa19 : 0, new(sourcePin, source.Length),
                new(deltaPin, delta.Bytes.Length, delta.Offset), out output))
                throw new InvalidDataException($"MS Delta {delta.Version} 应用失败，基文件内容或差分体不匹配（{Marshal.GetLastPInvokeError()}）。");
            token.ThrowIfCancellationRequested();
            if (output.Size != (nuint)delta.TargetBytes || output.Size > 0 && output.Address == IntPtr.Zero)
                throw new InvalidDataException("MS Delta 原生输出与已核对的长度不符。");
            byte[] result = new byte[delta.TargetBytes];
            if (result.Length > 0) Marshal.Copy(output.Address, result, 0, result.Length);
            return result;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        { throw new InvalidDataException("此 Windows 版本缺少所需的 MS Delta API。", error); }
        finally
        {
            if (output.Address != IntPtr.Zero) DeltaFree(output.Address);
            deltaPin.Free();
            sourcePin.Free();
        }
    }

    private static byte[] ReadBounded(Stream source, int limit, string label, CancellationToken token)
    {
        if (source.Length > limit) throw new InvalidDataException($"{label}超过读取上限。");
        source.Position = 0;
        var bytes = new byte[(int)source.Length];
        for (int start = 0; start < bytes.Length; start += 65536)
        {
            token.ThrowIfCancellationRequested();
            source.ReadExactly(bytes.AsSpan(start, Math.Min(65536, bytes.Length - start)));
        }
        return bytes;
    }

    private static bool IsVersion(ReadOnlySpan<byte> data) => data.Length >= 4 && data.StartsWith("PA"u8) &&
        data[2] is >= (byte)'0' and <= (byte)'9' && data[3] is >= (byte)'0' and <= (byte)'9';
    private static bool KnownVersion(ReadOnlySpan<byte> data) =>
        data.StartsWith("PA30"u8) || data.StartsWith("PA31"u8) || data.StartsWith("PA19"u8);
    private sealed record Delta(byte[] Bytes, int Offset, string Version, bool Reverse, int TargetBytes);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct DeltaInput(IntPtr Address, nuint Size, int Editable)
    {
        internal DeltaInput(GCHandle handle, int size, int offset = 0) :
            this(IntPtr.Add(handle.AddrOfPinnedObject(), offset), (nuint)(size - offset), 0) { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct DeltaOutput(IntPtr Address, nuint Size);

    [StructLayout(LayoutKind.Sequential)]
    private struct HeaderInfo
    {
        public long FileTypeSet, FileType, Flags;
        public nuint TargetSize;
        public uint TimeLow, TimeHigh, HashAlgorithm, HashSize;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] Hash;
    }

    [DllImport("msdelta.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDeltaInfoB(DeltaInput delta, out HeaderInfo info);

    [DllImport("msdelta.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ApplyDeltaB(long flags, DeltaInput source, DeltaInput delta, out DeltaOutput restored);

    [DllImport("msdelta.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeltaFree(IntPtr buffer);
}

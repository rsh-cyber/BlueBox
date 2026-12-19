using System.Buffers.Binary;
using System.Security.Cryptography;

namespace BlueBox.Core;

internal static class AgentInspector
{
    private const int MaxHashWithoutRequest = 64 * 1024 * 1024;
    internal const int EntropyBlock = 32 * 1024;
    internal const int PreviewBytes = 64;

    internal static AgentResult Inspect(string path, string portableRoot, int maximumFiles, int depth, bool hash,
        IProgress<WorkProgress>? progress, CancellationToken token)
    {
        if (maximumFiles is < 1 or > 200_000) throw new ArgumentException("--max-files 必须为 1–200000。");
        if (depth is < 0 or > 10) throw new ArgumentException("--depth 必须为 0–10。");
        if (!Directory.Exists(path)) return FileReport(path, hash, token);
        if (hash) throw new ArgumentException("--hash 只适用于单个文件。");
        var scanner = new GameScanner(null, null, portableRoot).ScanDetails(path, progress, token, maximumFiles, depth,
            maximumEntries: Math.Min(400_000, Math.Max(4_096, maximumFiles * 4)));
        var scan = scanner.Report;
        var entrances = AgentCommands.Entrances(scan);
        var warnings = AgentCommands.ScanWarnings(scan);
        return new(new
        {
            kind = "directory", path, scan.FilesVisited, scan.Truncated, scan.DepthLimited, scan.ProbeLimited,
            scan.SkippedDirectories, scan.HeadersChecked, scan.HeaderBytesRead, scan.FolderKind, scan.Guidance, scan.Notes,
            budgets = new { maximumFiles, depth },
            extensionCounts = scan.ExtensionCounts.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .ToDictionary(pair => pair.Key, pair => pair.Value),
            executables = Names(".exe"), plugins = Names(".dll", ".tpm", ".asi"),
            entrances = AgentCommands.EntranceSummaries(entrances),
            recommendedNext = new { command = "scan", arguments = new[] { path } },
        }, warnings.Count > 0 ? 2 : 0, warnings);

        string[] Names(params string[] extensions) => scanner.Files.Where(file => extensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase))
            .Select(file => Path.GetRelativePath(path, file.Path).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();
    }

    private static AgentResult FileReport(string path, bool forceHash, CancellationToken token)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = input.Length;
        byte[] header = new byte[(int)Math.Min(length, 393_233)];
        input.ReadExactly(header);
        var matches = AgentFormatDb.MatchPublicSignatures(header).ToHashSet(StringComparer.Ordinal);
        if (AgentDecoder.DetectFormat(header, length) is {} detected) matches.Add(detected);
        var head = header.AsSpan(0, Math.Min(PreviewBytes, header.Length));
        Span<byte> tail = stackalloc byte[head.Length];
        if (length == header.Length)
            header.AsSpan(header.Length - tail.Length).CopyTo(tail);
        else
        {
            input.Position = length - tail.Length;
            input.ReadExactly(tail);
        }
        var (entropy, segmentEntropy) = MeasureEntropy(input, header, length, token);
        string? sha256 = forceHash || length <= MaxHashWithoutRequest ? Hash(input, token) : null;
        var warnings = new List<string>();
        var pe = header.AsSpan().StartsWith("MZ"u8) ? AgentPeInspector.Inspect(input, warnings, token) : null;
        object? protection = null;
        if (header.AsSpan().StartsWith("PSB\0"u8) && header.Length >= 8)
        {
            int version = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4));
            int flags = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6));
            protection = new { kind = "psb", version, flags };
        }
        else if (header.AsSpan().StartsWith(new byte[] { 0x58, 0x50, 0x33, 0x0d, 0x0a, 0x20, 0x0a, 0x1a, 0x8b, 0x67, 0x01 }))
        {
            // Index inspection only. No resolution of a payload configuration is needed here.
            try
            {
                var report = Xp3Archive.InspectDirectory(path, token);
                protection = new
                {
                    kind = "xp3", directoryReadable = true, protectedEntries = report.ProtectedByExtension.Values.Sum(),
                    report.ProtectedByExtension, directoryNote = report.Note,
                };
            }
            catch (Exception error) when (error is InvalidDataException or EndOfStreamException or NotSupportedException)
            {
                warnings.Add("XP3 目录字段未能完成核验：" + error.Message);
                protection = new { kind = "xp3", directoryReadable = false };
            }
        }
        return new(new
        {
            kind = "file", path, bytes = length, extension = Path.GetExtension(path).ToLowerInvariant(), sha256,
            hashStatus = sha256 == null ? "over-auto-hash-limit" : "verified",
            headHex = Convert.ToHexString(head), headAscii = PreviewAscii(head),
            tailHex = Convert.ToHexString(tail), tailAscii = PreviewAscii(tail), entropy, segmentEntropy, pe,
            matches = matches.Order(StringComparer.Ordinal).ToArray(), protection,
        }, warnings.Count > 0 ? 2 : 0, warnings);
    }

    internal static string PreviewAscii(ReadOnlySpan<byte> bytes)
    {
        var chars = new char[bytes.Length];
        for (int i = 0; i < bytes.Length; i++)
            chars[i] = bytes[i] is >= 32 and <= 126 ? (char)bytes[i] : '.';
        return new string(chars);
    }

    private static (object Aggregate, object Segments) MeasureEntropy(FileStream input, byte[] header, long length, CancellationToken token)
    {
        int sampleBytes = (int)Math.Min(length, EntropyBlock);
        long tailOffset = length - sampleBytes;
        byte[] buffer = length > header.Length ? new byte[sampleBytes] : [];
        var aggregate = new int[256];
        bool wholeFile = length <= 3L * EntropyBlock;
        // The existing aggregate counts every byte once for small files, even when the segment windows overlap.
        if (wholeFile) CountBytes(header, aggregate);
        var segments = new { head = Sample(0), middle = Sample(tailOffset / 2), tail = Sample(tailOffset) };
        int sampled = wholeFile ? (int)length : 3 * sampleBytes;
        return (new { sampleBytes = sampled, bitsPerByte = EntropyBitsPerByte(aggregate, sampled) }, segments);

        object Sample(long offset)
        {
            token.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> bytes;
            if (offset <= header.Length - sampleBytes)
                bytes = header.AsSpan((int)offset, sampleBytes);
            else
            {
                input.Position = offset;
                input.ReadExactly(buffer);
                bytes = buffer;
            }
            Span<int> frequencies = stackalloc int[256];
            frequencies.Clear();
            CountBytes(bytes, frequencies);
            if (!wholeFile)
                for (int i = 0; i < frequencies.Length; i++) aggregate[i] += frequencies[i];
            return new { offset, sampleBytes, bitsPerByte = EntropyBitsPerByte(frequencies, sampleBytes) };
        }
    }

    internal static double MeasureEntropy(ReadOnlySpan<byte> bytes)
    {
        Span<int> frequencies = stackalloc int[256];
        frequencies.Clear();
        CountBytes(bytes, frequencies);
        return EntropyBitsPerByte(frequencies, bytes.Length);
    }

    private static void CountBytes(ReadOnlySpan<byte> bytes, Span<int> frequencies)
    {
        foreach (byte value in bytes) frequencies[value]++;
    }

    private static double EntropyBitsPerByte(ReadOnlySpan<int> frequencies, int sampleBytes)
    {
        double bits = 0;
        foreach (int count in frequencies)
        {
            if (count == 0) continue;
            double proportion = (double)count / sampleBytes;
            bits -= proportion * Math.Log2(proportion);
        }
        return Math.Round(bits, 4);
    }

    private static string Hash(FileStream input, CancellationToken token)
    {
        input.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] bytes = new byte[128 * 1024];
        int read;
        while ((read = input.Read(bytes, 0, bytes.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(bytes, 0, read);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}

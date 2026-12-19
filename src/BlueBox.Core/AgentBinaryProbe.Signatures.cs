using System.Diagnostics;
using System.Text;

namespace BlueBox.Core;

/// <summary>Bounded, read-only extensions to the original probe operation.</summary>
public sealed record ProbeOptions(string? Types = null, int? TotalBytes = null, string? LiteralHex = null,
    int? StringsMin = null, string? SourceId = null, long DetailSkip = 0, string? SourceRoot = null,
    string? Manifest = null, string? Select = null, bool EmbeddedAudio = false);

internal static partial class AgentBinaryProbe
{
    private static readonly HashSet<string> SupportedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "PNG","OGG","WAV","WebP","ZIP","CRILAYLA","TLG","PSB","ZSTD","Gale","JPEG","BMP",
        "FSB5","AVI","LZ4","ZLIB","MP4","LITERAL","ASCII"
    };

    private sealed record SignatureHit(long Offset, string Signature, long? GapFromPrevious, string Status,
        long? Length, string? Sample);

    private sealed record Literal(byte[] Bytes, string Name);

    private static Literal[] ReadLiterals(string? hex)
    {
        if (hex == null) return [];
        if (hex.Length > 32 * 129) throw new ArgumentException("literal-hex 超出 32 组 × 64 字节的预算。");
        var parts = hex.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length > 32 || parts.Any(s => s.Length is < 2 or > 128 || s.Length % 2 != 0 || !s.All(char.IsAsciiHexDigit))
            || parts.Distinct(StringComparer.OrdinalIgnoreCase).Count() != parts.Length)
            throw new ArgumentException("literal-hex 需要 1–32 个不同的 1–64 字节十六进制标记，用逗号分隔。");
        return parts.Select(s => new Literal(Convert.FromHexString(s), "HEX:" + s.ToUpperInvariant())).ToArray();
    }

    // The caller requests a byte interval. Counts describe only that interval and the selected types.
    // Pagination uses the count of matching records, so markers sharing an offset cannot hide each other.
    private static AgentResult ScanSignatures(FileStream input, string path, long fileBytes, string anchor, long offset,
        long scanStart, int requested, int windowBytes, bool scanLimited, int maxHits, ProbeOptions options,
        CancellationToken token, IProgress<WorkProgress>? progress)
    {
        var timer = Stopwatch.StartNew();
        if (options.Types is { Length: > 512 }) throw new ArgumentException("types 列表过长。");
        var selected = options.Types?.Split(',', StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (selected != null && !selected.IsSubsetOf(SupportedTypes))
            throw new ArgumentException("types 含未知类型，请使用英文逗号分隔签名名称，例如 OGG,WAV。");
        if (options.StringsMin is < 1 or > 64) throw new ArgumentException("strings-min 必须为 1–64。");
        if (options.DetailSkip < 0 || (options.DetailSkip != 0 && options.SourceId == null))
            throw new ArgumentException("detail-skip 需为非负数，续取明细必须附带原 source-id。");
        var literals = ReadLiterals(options.LiteralHex);
        if (selected != null && (selected.Contains("LITERAL") != (literals.Length > 0) ||
            selected.Contains("ASCII") != options.StringsMin.HasValue))
            throw new ArgumentException("指定 types 时，LITERAL 应与 literal-hex 同用，ASCII 应与 strings-min 同用。");
        string sourceId = ProbeSource.Id(input);
        if (options.SourceId != null && !sourceId.Equals(options.SourceId, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("source-id 与本次文件不一致。来源、大小或文件时间可能已改变，请重新检查。");

        var prefixes = new List<Literal>?[256];
        foreach (var item in literals) (prefixes[item.Bytes[0]] ??= []).Add(item);
        int reserve = options.StringsMin.HasValue ? 63 : Math.Max(SignatureOverlapBytes,
            literals.Length == 0 ? 0 : literals.Max(x=>x.Bytes.Length) - 1);
        var counts = new Dictionary<string,long>(StringComparer.Ordinal);
        var returned = new Dictionary<string,int>(StringComparer.Ordinal);
        var omitted = new Dictionary<string,long>(StringComparer.Ordinal);
        var hits = new List<SignatureHit>(maxHits);
        long totalHits = 0;
        long? previous = null;
        long? firstOmitted = null;
        void Record(long position, string signature, string status, long? length = null, string? sample = null)
        {
            totalHits++;
            counts[signature] = counts.GetValueOrDefault(signature) + 1;
            if (totalHits <= options.DetailSkip)
            {
                previous = position;
                return;
            }
            if (hits.Count < maxHits)
            {
                hits.Add(new(position, signature, position - previous, status, length, sample));
                returned[signature] = returned.GetValueOrDefault(signature) + 1;
                previous = position;
            }
            else
            {
                firstOmitted ??= position;
                omitted[signature] = omitted.GetValueOrDefault(signature) + 1;
            }
        }

        var buffer = new byte[ScanBlockBytes + reserve];
        bool previousPrintable = false;
        int read = 0, overlap = 0, scannedBytes = 0;
        // Process windows as one continuous stream. Deferring the final reserve bytes of each block
        // covers both sub-window and 64 KiB read boundaries without re-reading any source bytes.
        int windows = 0;
        long nextReport = 500;
        int windowEnd = 0;
        while (read < requested)
        {
            token.ThrowIfCancellationRequested();
            if (timer.ElapsedMilliseconds >= 15_000) break;
            if (read == windowEnd)
            {
                windows++;
                windowEnd = Math.Min(requested, read + windowBytes);
            }
            int blockSize = Math.Min(ScanBlockBytes, windowEnd - read);
            input.ReadExactly(buffer.AsSpan(overlap, blockSize));
            var block = buffer.AsSpan(0, overlap + blockSize);
            long blockStart = scanStart + read - overlap;
            read += blockSize;
            int candidates = read == requested ? block.Length : Math.Max(0, block.Length - reserve);
            for (int i = 0; i < candidates; i++)
            {
                long position = blockStart + i;
                var remaining = block[i..];
                if (MatchSignature(remaining, fileBytes - position) is { } signature &&
                    (selected == null || selected.Contains(signature)))
                    Record(position, signature, "signature-candidate");
                if (prefixes[block[i]] is { } list)
                {
                    foreach (var literal in list)
                        if (remaining.StartsWith(literal.Bytes))
                            Record(position, literal.Name, "literal-match", literal.Bytes.Length);
                }
                if (options.StringsMin is not int minimum) continue;
                bool printable = block[i] is >= 32 and <= 126;
                if (printable && !previousPrintable)
                {
                    int size = 1;
                    while (size < Math.Min(64, remaining.Length) && remaining[size] is >= 32 and <= 126) size++;
                    if (size >= minimum)
                    {
                        string? sample = hits.Count < maxHits && totalHits >= options.DetailSkip ?
                            Encoding.ASCII.GetString(remaining[..size]) : null;
                        Record(position, "ASCII", "printable-sample", size, sample);
                    }
                }
                previousPrintable = printable;
            }
            overlap = block.Length - candidates;
            block[candidates..].CopyTo(buffer);
            scannedBytes += candidates;
            if (progress != null && timer.ElapsedMilliseconds >= nextReport)
            {
                progress.Report(new() { Stage = "签名核对", Message = $"候选 {totalHits} 项", Current = scannedBytes, Total = requested });
                nextReport = timer.ElapsedMilliseconds + 500;
            }
        }
        token.ThrowIfCancellationRequested();
        if (ProbeSource.Id(input) != sourceId)
            throw new IOException("扫描期间源文件发生变化，请重新检查。");
        bool timeLimited = read < requested;
        if (options.DetailSkip > totalHits && !timeLimited)
            throw new ArgumentException("detail-skip 超出所选范围的命中数，请检查来源、类型及窗口参数。");
        bool scanComplete = !timeLimited && !scanLimited;
        bool detailsComplete = firstOmitted == null && options.DetailSkip <= totalHits;
        long? nextDetailSkip = firstOmitted.HasValue ? options.DetailSkip + hits.Count : null;
        string? nextAnchor = null;
        long? nextOffset = null;
        int? nextTotalBytes = null;
        int overlapBytes = 0;
        // A fresh, manually selected interval may have stopped in the middle of a header.
        // Give an overlapping restart position and explicitly expose the shared byte count.
        if (timeLimited || scanLimited)
        {
            nextAnchor = anchor;
            if (timeLimited)
            {
                // We process a tail window in ascending order. Resume the unread suffix from its absolute start.
                if (anchor == "tail") nextAnchor = "head";
                nextOffset = (anchor == "tail" ? scanStart : offset) + scannedBytes;
                nextTotalBytes = requested - scannedBytes;
            }
            else
            {
                overlapBytes = Math.Min(reserve, Math.Max(0, scannedBytes-1));
                nextOffset = offset + scannedBytes - overlapBytes;
                nextTotalBytes = Math.Max(reserve + 1, options.TotalBytes ?? windowBytes);
            }
        }
        return new(new
        {
            mode = "signatures", path, sourceId, fileBytes, anchor, requestedOffset = offset, scanStart,
            scanEndExclusive = scanStart + scannedBytes, requestedBytes = requested, scannedBytes, readBytes = read,
            windows, windowBytes, timeLimited, scanComplete, requestedRangeComplete = !timeLimited,
            detailsComplete, nextAnchor, nextOffset, nextTotalBytes, overlapBytes, nextDetailOffset = firstOmitted, nextDetailSkip,
            truncated = timeLimited || scanLimited || !detailsComplete, totalHits, countsByType = counts,
            returnedByType = returned, omittedByType = omitted, hits,
            scope = "只统计所选范围和类型。签名是候选起点，长度未知。scanComplete 表示该锚点方向已扫到尽头。续扫按绝对偏移和类型去重，续取明细保持范围和筛选不变。"
        });
    }
}

using System.Diagnostics;

namespace BlueBox.Core;

internal static partial class ExternalIngest
{
    private const int RangeMaxEntries = 2048;
    private const long RangeMaxBytes = 512L * 1024 * 1024;
    private sealed record RangeItem(string File, string? SourcePackage, long? Offset, long? Length, string Status,
        long? FirstMismatch = null, string? SourceId = null);

    // Read only the explicit declarations. Do not enumerate the game, follow the manifest's root,
    // parse game-supplied text or use a derived asset as proof of the member it came from.
    internal static AgentResult ProbeRanges(string stagedPath, ProbeOptions options, CancellationToken token,
        IProgress<WorkProgress>? progress)
    {
        token.ThrowIfCancellationRequested();
        var timer = Stopwatch.StartNew();
        string staged = AgentPaths.Input(stagedPath, directory: true);
        string root = AgentPaths.Input(options.SourceRoot ??
            throw new ArgumentException("ranges 需要 --source-root 绑定原游戏目录。"), directory: true);
        if (Names.Equals(staged,root) || SafeFiles.Within(staged,root) || SafeFiles.Within(root,staged))
            throw new ArgumentException("暂存根和 --source-root 必须是互相独立的目录。");
        string file = AgentPaths.SourceMember(staged, options.Manifest ?? ManifestName, allowAbsolute: true);
        var manifest = ReadJson<Manifest>(AgentPaths.Input(file, directory: false), 16 * 1024 * 1024);
        if (manifest.SchemaVersion != 1 || manifest.AssetHints == null || manifest.AssetHints.Count > MaxEntries)
            throw new InvalidDataException("ranges 需要入库清单 schemaVersion 1 和有效的 assetHints。");
        if (!string.IsNullOrWhiteSpace(manifest.SourceRoot) &&
            (!Path.IsPathFullyQualified(manifest.SourceRoot) ||
             !Names.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(manifest.SourceRoot)),root)))
            throw new ArgumentException("清单 sourceRoot 与本次 --source-root 不一致。");
        string? select = options.Select?.Replace('\\','/');
        if (select != null)
        {
            if (string.IsNullOrWhiteSpace(select) || select.EndsWith("//",StringComparison.Ordinal))
                throw new ArgumentException("select 需要相对文件名，或以 / 结尾的相对目录。");
            _ = AgentPaths.SourceMember(staged,select.TrimEnd('/'),allowAbsolute:false);
        }
        var items = new List<RangeItem>();
        var seen = new HashSet<string>(Names);
        var sourceIds = new Dictionary<string,string>(Names);
        long comparedBytes = 0;
        long nextReport = 500;
        bool timedOut = false, byteLimited = false;
        var sampleBuffer = new byte[65536];
        var sourceBuffer = new byte[65536];
        foreach (var (name,hint) in manifest.AssetHints)
        {
            token.ThrowIfCancellationRequested();
            string relative = name.Replace('\\','/');
            if (select != null && !(select.EndsWith('/') ? relative.StartsWith(select, StringComparison.OrdinalIgnoreCase) :
                Names.Equals(relative,select))) continue;
            if (hint == null) throw new InvalidDataException("空资产声明。");
            if (items.Count >= RangeMaxEntries)
                throw new ArgumentException("单批最多核对 2048 项，请拆分清单或使用 --select 选定子目录。");
            string exported = AgentPaths.SourceMember(staged,relative,allowAbsolute:false);
            if (Names.Equals(exported,file) || !seen.Add(exported))
                throw new InvalidDataException("清单文件本身或重复资产路径不能作为核验对象。");
            var item = new RangeItem(relative,hint.SourcePackage,hint.SourceOffset,hint.SourceLength,"missing-binding");
            if (hint.ByteExact == false) { items.Add(item with { Status = "not-applicable" }); continue; }
            if (hint.ByteExact != true && select == null) { items.Add(item with { Status = "undeclared" }); continue; }
            if (string.IsNullOrWhiteSpace(hint.SourcePackage) || hint.SourceKind is not ("member" or "derived") ||
                hint.SourceOffset is not long offset || offset < 0 || hint.SourceLength is not long length || length <= 0)
            {
                items.Add(item);
                continue;
            }
            string input = AgentPaths.SourceMember(root,hint.SourcePackage,allowAbsolute:false);
            if (timer.ElapsedMilliseconds >= 15_000) timedOut = true;
            if (timedOut || length > RangeMaxBytes - comparedBytes)
            {
                if (!timedOut) byteLimited = true;
                items.Add(item with { Status = "budget-exhausted" });
                continue;
            }
            try
            {
                using var source = File.OpenRead(input);
                using var sample = File.OpenRead(exported);
                ProbeSource.RequireDistinct(source,sample);
                string id = ProbeSource.Id(source);
                if (sourceIds.TryGetValue(input,out string? previous) && id != previous)
                    throw new InvalidDataException("批量核验期间原包发生变化，需要重新核验。");
                sourceIds[input] = id;
                item = item with { SourceId = id };
                if (offset > source.Length - length)
                {
                    items.Add(item with { Status = "out-of-bounds" });
                    continue;
                }
                if (sample.Length != length)
                {
                    items.Add(item with { Status = "length-mismatch" });
                    continue;
                }
                source.Position = offset;
                long? firstMismatch = AgentMediaVerification.CompareBytes(source,sample,sampleBuffer,sourceBuffer,
                    token,ref comparedBytes,timer);
                if (ProbeSource.Id(source) != id) throw new InvalidDataException("核验期间原包发生变化。");
                items.Add(item with { Status = firstMismatch == null ? "match" : "mismatch", FirstMismatch = firstMismatch });
            }
            catch (TimeoutException)
            {
                timedOut = true;
                items.Add(item with { Status = "budget-exhausted" });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                items.Add(item with { Status = "read-error" });
            }
            if (progress != null && timer.ElapsedMilliseconds >= nextReport)
            {
                progress.Report(new() { Stage = "区段核验", Message = $"已比较 {comparedBytes} 字节", Current = items.Count,
                    Total = manifest.AssetHints.Count });
                nextReport = timer.ElapsedMilliseconds + 500;
            }
        }
        token.ThrowIfCancellationRequested();
        if (items.Count == 0) throw new ArgumentException("未选中任何清单资产，请检查 --select 与 assetHints。");
        int matched = items.Count(x=>x.Status == "match");
        int different = items.Count(x=>x.Status is "mismatch" or "length-mismatch");
        int notApplicable = items.Count(x=>x.Status == "not-applicable");
        int unknown = items.Count - matched - different - notApplicable;
        return new(new
        {
            mode = "ranges", path = staged, sourceRoot = root, select, selected = items.Count, comparedBytes,
            matched, different, notApplicable, unknown, timedOut, byteLimited,
            complete = unknown == 0, matches = matched == items.Count, items,
            scope = "仅核对清单中 byteExact 为真或显式选定的旧条目。按绝对偏移逐字节比较，不证明成员身份、转码质量或语音关联。"
        });
    }
}

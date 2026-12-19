using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

// Locate candidate records and offer contrast samples. This deliberately never creates dialogue or runs a parser.
internal static partial class ScriptProbe
{
    private const int MaxFiles = 20_000, MaxPage = 128;
    private const int MaxIndexRows = 250_000, MaxLineChars = 1024 * 1024;
    private const long MaxIndexBytes = 512L * 1024 * 1024;
    private sealed record InputFile(string File, string Path, long Length, long Written, string? ExpectedHash);
    private sealed record Evidence(string File, long FileBytes, long Offset, int ReadBytes, long? NextOffset,
        string SampleSha256, string Integrity, PreviewInfo Preview, Marker[] Markers, Frame[] Frames, Run[] TextSamples);

    internal static AgentResult Probe(string inputPath, long offset, int sampleBytes, ProbeOptions options,
        CancellationToken token, IProgress<WorkProgress>? progress)
    {
        token.ThrowIfCancellationRequested();
        var elapsed = Stopwatch.StartNew();
        string path = AgentPaths.Input(inputPath);
        bool directory = Directory.Exists(path);
        int budget = options.TotalBytes ?? ExplorationBudget.SampleBytes;
        if (sampleBytes is < 16 or > 65536 || budget is < 1 or > ExplorationBudget.SampleBytes)
            throw new ArgumentException("剧本初探的 sample-bytes 需在 16–65536，总读取量需在 1–1048576 字节。");
        if (offset < 0 || directory && offset != 0 || !directory && options.Select != null)
            throw new ArgumentException("offset 仅用于单文件的绝对字节位置，select 仅用于目录内文件。");
        if (options.DetailSkip < 0 || options.DetailSkip > 0 && options.SourceId == null)
            throw new ArgumentException("续查时需提供原 source-id 和非负的 detail-skip。");

        var (files, scannedAssets, indexGuard) = Inventory(path,directory,options.Select,elapsed,token,progress);
        if (options.DetailSkip > files.Count) throw new ArgumentException("续查位置超过清单范围。");
        string sourceId = Cursor(path,files,indexGuard);
        if (options.SourceId != null && !StringComparer.OrdinalIgnoreCase.Equals(options.SourceId,sourceId))
            throw new ArgumentException("样本清单或文件已改变，请重新探测。");
        int read = 0, index = (int)options.DetailSkip;
        var sampled = new List<Evidence>();
        int remaining = files.Count - index;
        while (index < files.Count && sampled.Count < MaxPage && read < budget &&
               elapsed.ElapsedMilliseconds < ExplorationBudget.TrialSeconds * 1000L)
        {
            token.ThrowIfCancellationRequested();
            var file = files[index];
            if (offset > file.Length) throw new ArgumentException("offset 超出文件长度。");
            int wanted = (int)Math.Min(Math.Min(budget-read,sampleBytes),file.Length-offset);
            using var stream = File.OpenRead(AgentPaths.Input(file.Path, directory:false));
            if (stream.Length != file.Length || File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks != file.Written)
                throw new IOException("探测期间样本已改变，请重新探测。");
            stream.Position = offset;
            var buffer = new byte[wanted];
            stream.ReadExactly(buffer);
            string sampleSha256 = Convert.ToHexString(SHA256.HashData(buffer));
            bool whole = offset == 0 && buffer.Length == file.Length;
            if (whole && file.ExpectedHash != null && !StringComparer.OrdinalIgnoreCase.Equals(file.ExpectedHash,sampleSha256))
                throw new InvalidDataException("登记原件指纹与实际内容不一致，无法使用该样本：" + file.File);
            var markers = new List<Marker>();
            var frames = new List<Frame>();
            var runs = new List<Run>();
            var preview = Analyze(buffer,offset,markers,frames,runs);
            sampled.Add(new Evidence(file.File,file.Length,offset,wanted,stream.Position < file.Length ? stream.Position : null,
                sampleSha256, !whole ? "window-only" : file.ExpectedHash == null ? "file-hash" : "matches-project",
                preview,markers.ToArray(),frames.ToArray(),runs.ToArray()));
            index++;
            read += wanted;
            progress?.Report(new() { Stage="探测剧本候选", Current=sampled.Count, Total=remaining, Message=file.File });
        }
        // A shared prefix is just a grouping hint. Different names and suffixes may still share one layout.
        var groups = sampled.GroupBy(row=>row.Preview.HeaderHex)
            .OrderByDescending(group=>group.Any(x=>x.Markers.Length>0))
            .ThenByDescending(group=>group.Count()).ThenBy(group=>group.Key,StringComparer.Ordinal)
            .Select(SelectSamples).ToArray();
        bool pageDone = index == files.Count;
        bool timeLimited = !pageDone && elapsed.ElapsedMilliseconds >= ExplorationBudget.TrialSeconds * 1000L;
        bool windowsOnly = sampled.Any(x=>x.NextOffset.HasValue || x.Offset>0);
        return new(new
        {
            mode="script", path, sourceId, select=options.Select, sampleBytes, totalBytes=budget, readBytes=read,
            scannedAssets, matchedAssets=files.Count, selectedFiles=files.Count, sampledFiles=sampled.Count,
            detailSkip=options.DetailSkip,
            nextDetailSkip=pageDone ? (int?)null : index, timeLimited, byteLimited=!pageDone && read==budget,
            nextOffset=directory ? null : sampled.FirstOrDefault()?.NextOffset,
            truncated=!pageDone || windowsOnly, inventoryComplete=pageDone,
            complete=pageDone && options.DetailSkip==0 && !windowsOnly, verifiedDialogue=false,
            groups, items=sampled.Select(x=>new {x.File,x.FileBytes,x.Offset,x.ReadBytes,x.NextOffset,x.SampleSha256,x.Integrity,
                x.Preview.HeaderHex,x.Preview.FramedRecords,x.Preview.TextRuns,x.Preview.Controls,x.Preview.Encodings,
                markerCount=x.Markers.Length}),
            scope="本页按窗口首 4 字节分组。标记、长度前缀、文字编码和控制字节均为结构线索，未证实显示文字。sourceId 仅保护清单元数据，窗口哈希不代表完整文件。",
            next="对照标记丰富、小型和无相同标记的样本，复核长度、指令及显示边界。无专用工具且在授权内可试读一段，跨文件复验后再扩大。目录续查用 nextDetailSkip 和 sourceId，单文件续查用 nextOffset。"
        });
    }

    private static object SelectSamples(IGrouping<string,Evidence> group)
    {
        var marker=group.SelectMany(row=>row.Preview.Markers.Distinct(StringComparer.Ordinal))
            .GroupBy(value=>value,StringComparer.Ordinal).OrderByDescending(g=>g.Count())
            .ThenByDescending(g=>g.Key.Length).ThenBy(g=>g.Key,StringComparer.Ordinal).FirstOrDefault();
        bool Matches(Evidence row) => marker?.Count()>=2 ? row.Preview.Markers.Contains(marker.Key) : row.Markers.Length>0;
        var sorted=group.OrderByDescending(Matches).ThenByDescending(row=>row.FileBytes)
            .ThenBy(row=>row.File,StringComparer.Ordinal).ToArray();
        var selected = new List<Evidence>{sorted[0]};
        void Add(Evidence? candidate)
        {
            if(candidate!=null && !selected.Contains(candidate) && selected.Count<3) selected.Add(candidate);
        }
        Add(sorted.LastOrDefault(Matches));
        string suffix = Path.GetExtension(sorted[0].File);
        Add(sorted.FirstOrDefault(row=>!Matches(row) &&
            Path.GetExtension(row.File).Equals(suffix,StringComparison.OrdinalIgnoreCase)) ??
            sorted.FirstOrDefault(row=>!Matches(row)));
        Add(sorted[^1]);
        Add(sorted.FirstOrDefault(row=>!selected.Contains(row)));
        return new
        {
            headerHex=group.Key, count=sorted.Length, markerFiles=sorted.Count(row=>row.Markers.Length>0),
            commonMarker=marker?.Key, commonMarkerFiles=marker?.Count() ?? 0, representatives=selected
        };
    }

    private static string Cursor(string root, IEnumerable<InputFile> files, string? indexGuard)
    {
        using var h=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        h.AppendData(Encoding.UTF8.GetBytes(root));
        if (indexGuard != null) h.AppendData(Encoding.UTF8.GetBytes("\nindex:" + indexGuard));
        foreach(var f in files)
            h.AppendData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"\n{f.File}|{f.Path}|{f.Length}|{f.Written}|{f.ExpectedHash}")));
        return Convert.ToHexString(h.GetHashAndReset());
    }

    private static (List<InputFile> Files, int Scanned, string? IndexGuard) Inventory(string path, bool directory,
        string? selector, Stopwatch elapsed, CancellationToken token, IProgress<WorkProgress>? progress)
    {
        var inputs = new List<InputFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? select=selector?.Replace('\\','/');
        bool bySuffix=select?.StartsWith("*.",StringComparison.Ordinal)==true;
        if (select != null)
        {
            if (bySuffix)
            {
                if(select.Length is <3 or >66 || !select[2..].All(c=>char.IsLetterOrDigit(c) || c is '_' or '-'))
                    throw new ArgumentException("后缀筛选仅支持 *.ext 形式的单一扩展名。");
            }
            else
            {
                if(string.IsNullOrWhiteSpace(select) || select.EndsWith("//",StringComparison.Ordinal))
                    throw new ArgumentException("select 需要相对文件路径或以 / 结尾的目录。");
                _=AgentPaths.SourceMember(path,select.TrimEnd('/'),allowAbsolute:false);
            }
        }
        int visited=0, scanned=0;
        string? indexGuard = null;
        void Visit()
        {
            token.ThrowIfCancellationRequested();
            if(++visited>MaxFiles || elapsed.ElapsedMilliseconds>=ExplorationBudget.TrialSeconds*1000L)
                throw new ArgumentException("样本清单过大或枚举超时，请指定更小的目录或代表原件。");
        }
        bool Matches(string file) => select == null || (bySuffix
            ? Path.GetExtension(file).Equals(select[1..],StringComparison.OrdinalIgnoreCase)
            : select.EndsWith('/') ? file.StartsWith(select,StringComparison.OrdinalIgnoreCase)
            : file.Equals(select,StringComparison.OrdinalIgnoreCase));

        void Add(string file, string full, string? hash)
        {
            if (inputs.Count >= MaxFiles)
                throw new ArgumentException("命中原件超过 20,000 项，请用 --select 缩小筛选范围。");
            var info=new FileInfo(AgentPaths.Input(full,directory:false));
            if (!seen.Add(file)) throw new InvalidDataException("样本名称重复。");
            inputs.Add(new(file,info.FullName,info.Length,info.LastWriteTimeUtc.Ticks,hash));
        }
        if(!directory)
        {
            scanned = 1;
            Add(Path.GetFileName(path),path,null);
        }
        else if (File.Exists(Path.Combine(path,CoExtractionPatchSnapshots.ProjectIndex)))
        {
            // Do not open a repository for write, re-import a directory, or follow project-supplied external paths.
            string index=AgentPaths.SourceMember(path,"assets.jsonl",false);
            using var stream = File.OpenRead(index);
            if (stream.Length > MaxIndexBytes)
                throw new ArgumentException("项目清单超过 512 MiB，请指定单份原件探测。");
            indexGuard = ProbeSource.Id(stream);
            ReadIndex(stream, elapsed, token, asset =>
            {
                if (++scanned > MaxIndexRows)
                    throw new ArgumentException("项目清单超过 250,000 条资产声明，请指定单份原件探测。");
                if (scanned % 4096 == 0)
                    progress?.Report(new() { Stage="筛选项目剧本", Current=scanned, Message="正在读取资产清单" });
                if (asset.Kind is not ("script" or "other") || asset.ExternalReview?.IsMetadata==true ||
                    asset.SourceBinding?.Kind=="derived" || asset.ExternalParentAssetId!=null ||
                    string.IsNullOrWhiteSpace(asset.RawPath)) return;
                // A project ID can be opaque. A suffix selector may also match the registered original.
                string id = (asset.Id ?? "").Replace('\\','/');
                if (!Matches(id) && !(bySuffix && (Matches(asset.Name ?? "") || Matches(asset.RawPath)))) return;
                if(asset.Sha256 is not {Length:64} || !asset.Sha256.All(Uri.IsHexDigit) || string.IsNullOrWhiteSpace(id))
                    throw new InvalidDataException("项目原件缺少有效指纹或编号。");
                Add(id,AgentPaths.SourceMember(path,asset.RawPath,true),asset.Sha256);
            });
            if (ProbeSource.Id(stream) != indexGuard)
                throw new IOException("探测期间项目清单已改变，请重新探测。");
        }
        else
        {
            var stack=new Stack<(string Path,int Depth)>();
            stack.Push((path,0));
            while(stack.TryPop(out var sub))
            {
                if(sub.Depth>10 || File.Exists(Path.Combine(sub.Path,CoExtractionPatchSnapshots.ProjectIndex)))
                    throw new ArgumentException("请选定单独项目或不包含嵌套项目的较小暂存目录。");
                foreach(var f in new DirectoryInfo(sub.Path).EnumerateFileSystemInfos())
                {
                    Visit();
                    if((f.Attributes&FileAttributes.ReparsePoint)!=0) throw new ArgumentException("样本目录不能包含链接。");
                    if(f is DirectoryInfo dir) stack.Push((dir.FullName,sub.Depth+1));
                    else if(!f.Name.Equals("ingest-manifest.json",StringComparison.OrdinalIgnoreCase))
                    {
                        scanned++;
                        string name = Path.GetRelativePath(path,f.FullName).Replace('\\','/');
                        if (Matches(name)) Add(name,f.FullName,null);
                    }
                }
            }
        }
        if (select!=null && inputs.Count==0) throw new ArgumentException("未选择到可探测原件。");
        inputs.Sort((a,b)=>StringComparer.OrdinalIgnoreCase.Compare(a.File,b.File));
        return (inputs, scanned, indexGuard);
    }

    // One extra character lets an exactly full row end with a newline or EOF.
    // ReadLine() would allocate the entire record before the size check.
    private static void ReadIndex(FileStream stream, Stopwatch elapsed, CancellationToken token, Action<AssetRecord> accept)
    {
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), true, 64 * 1024, leaveOpen:true);
        var buffer = new char[MaxLineChars + 1];
        int used = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (elapsed.ElapsedMilliseconds >= ExplorationBudget.TrialSeconds * 1000L)
                throw new ArgumentException("项目清单扫描超时，请指定单份原件探测。");
            int count = reader.Read(buffer, used, Math.Min(buffer.Length - used, 64 * 1024));
            var chunk = buffer.AsSpan(0, used + count);
            int end;
            while ((end = chunk.IndexOfAny('\r', '\n')) >= 0)
            {
                ReadRow(chunk[..end]);
                chunk = chunk[(end + 1)..];
            }
            if (chunk.Length > MaxLineChars) throw new InvalidDataException("单条资产声明超出限制。");
            if (count == 0)
            {
                ReadRow(chunk);
                return;
            }
            chunk.CopyTo(buffer);
            used = chunk.Length;
        }

        void ReadRow(ReadOnlySpan<char> line)
        {
            token.ThrowIfCancellationRequested();
            if (line.IsWhiteSpace()) return;
            if (elapsed.ElapsedMilliseconds >= ExplorationBudget.TrialSeconds * 1000L)
                throw new ArgumentException("项目清单扫描超时，请指定单份原件探测。");
            accept(JsonSerializer.Deserialize<AssetRecord>(line, DataJson.Options)
                ?? throw new InvalidDataException("资产声明为空。"));
        }
    }
}

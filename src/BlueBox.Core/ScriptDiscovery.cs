namespace BlueBox.Core;

// Observation is separate from parser acceptance and organization. No content or inferred lines are saved.
public sealed record ScriptRecoveryReport(string State, int Candidates, int Unresolved, int Conflicts, int Inspected,
    long SampledBytes, bool Truncated, IReadOnlyList<ScriptRecoveryGroup> Groups)
{
    public int MappedFiles { get; init; }
    public int StaticFragments { get; init; }
    public int UnmappedFiles { get; init; }
    public int HostVerifiedScripts { get; init; }
    public string Scope => "按已抽查原件统计。静态片段仅计可按区段还原的消息与选项，单条映射不确认整份剧本。未取样不代表没有文案。";
}

public sealed record ScriptRecoveryGroup(string Source, string Header, int Originals, int WithMarkers,
    string Evidence, IReadOnlyList<ScriptOriginal> Samples);
public sealed record ScriptOriginal(string AssetId, string Sha256, long Size, string Role, int MarkerCount, int RecordHints);

internal static class ScriptDiscovery
{
    private const int MaxFiles = 2048;
    private const long HashBudget = 64L * 1024 * 1024;
    private sealed record Input(string Id, string Path, string? Digest, string Source, string? Category, string? Group,
        string? Origin, bool Compiled);
    private sealed record Observation(Input File, string Path, long Size, string Hash, ScriptProbe.PreviewInfo Sample, bool Declared)
    {
        public ScriptOriginal Describe(string role) => new(File.Id, Hash, Size, role, Sample.Markers.Length, Sample.FramedRecords);
    }
    private static bool HasPurpose(string? value) => value != null && new[] {"剧本","脚本","文案","scenario","dialog","script","シナリオ"}
        .Any(term => value.Contains(term,StringComparison.OrdinalIgnoreCase));

    internal static ScriptRecoveryReport Staged(string root, IEnumerable<ExternalAssetInput> files,CancellationToken token) =>
        Inspect(root, files.Where(a => a.ImageEvidence == null && a.TextRole == null && a.SourceKind != "derived")
            .Select(a => new Input(a.Path, a.Path,null,a.SourcePackage ?? "",a.Category,a.Group,
                a.SourceOffset is long n && a.SourceLength is long l ? $"{a.SourcePackage}|{n}|{l}" : null,false)), false,token);

    internal static ScriptRecoveryReport Project(ProjectSession project,CancellationToken token,ScriptMappingReview? review = null,
        HostScriptReview? host = null)
    {
        if(project.Document.CoExtraction == null) return new("native",0,0,0,0,0,false,[]);
        var maps = project.Document.CoExtraction.ScriptMaps ?? [];
        var mapped = maps.Select(m => m.SourceScript).ToHashSet(StringComparer.OrdinalIgnoreCase);
        host ??= HostScriptAudit.Review(project, token);
        var result = Inspect(project.Root, project.Assets.Where(a => mapped.Contains(a.Id) || host?.Sources.Contains(a.Id) != true &&
            a.ExternalReview?.IsMetadata != true &&
            a.SourceBinding?.Kind != "derived" && a.ExternalParentAssetId == null &&
            (a.Kind=="other" && a.ExternalMediaFormat == "unverified" || a.ExternalMediaFormat=="script-binary"))
            .Select(a=>new Input(a.Id,a.RawPath,a.Sha256,a.SourceBinding?.Source ?? a.Package,
                a.ExternalClassification?.Category ?? a.BrowseCategory,a.ExternalClassification?.Group,
                a.SourceBinding is {SourceOffset:long n,SourceLength:long l} binding ? $"{binding.Source}|{n}|{l}" : null,
                mapped.Contains(a.Id) || a.ExternalMediaFormat=="script-binary")),true,token);
        if (host != null) result = result with { HostVerifiedScripts = host.Verified };
        if (review is null) return result;
        if (review.State != "mapped")
            return result with { State="conflict", Conflicts=Math.Max(1,result.Conflicts) };
        int fragments=maps.Where(m=>m.Encoding!="external").Sum(m=>m.Entries.Count(e=>e.Kind is "message" or "choice"));
        return result with
        {
            State=result.Conflicts>0 ? "conflict" : fragments>0 ? "partial" : "needs-review",
            MappedFiles=review.Sources, StaticFragments=fragments,
            UnmappedFiles=Math.Max(0,result.Candidates-review.Sources),
            Groups=result.Groups.OrderByDescending(g=>g.Samples.Any(s=>!mapped.Contains(s.AssetId))).ToArray()
        };
    }

    private static ScriptRecoveryReport Inspect(string root,IEnumerable<Input> files,bool project,CancellationToken token)
    {
        var samples=new List<Observation>();
        var unique=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int checkedFiles=0, conflicts=0;
        long sampled=0, hashed=0;
        bool truncated=false;
        foreach(var item in files)
        {
            token.ThrowIfCancellationRequested();
            if(checkedFiles>=MaxFiles){truncated=true; break;}
            try
            {
                string path=AgentPaths.SourceMember(root,item.Path,project);
                if(project) ProjectOrganizer.CheckPath(root,path);
                using var input=File.OpenRead(path);
                checkedFiles++;
                if(input.Length<8 && !item.Compiled) continue;
                var bytes=new byte[(int)Math.Min(input.Length,4096)];
                input.ReadExactly(bytes);sampled+=bytes.Length;
                bool declared=HasPurpose(item.Id) || HasPurpose(item.Category) || HasPurpose(item.Group);
                uint version=bytes.Length < 4 ? 0 : System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes);
                bool versioned=version is >0 and <=65535;
                if(!item.Compiled && !versioned && !declared) continue;
                var sample=ScriptProbe.Preview(bytes);
                if(!item.Compiled && (sample.Controls==0 || sample.HeaderHex=="00000000" ||
                    (!versioned && sample.FramedRecords==0 && sample.Markers.Length==0))) continue;
                if(input.Length>HashBudget-hashed){truncated=true;continue;}
                input.Position=0;
                string digest=ScriptAudioProof.Hash(input,token);hashed+=input.Length;
                if(project && !digest.Equals(item.Digest,StringComparison.OrdinalIgnoreCase)){conflicts++;continue;}
                if(!unique.Add(item.Origin==null ? "id:"+item.Id : "span:"+item.Origin+"|"+digest)) continue;
                samples.Add(new(item,path,input.Length,digest,sample,declared));
            }
            catch(Exception e) when(e is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
            {conflicts++;}
        }
        var groups=new List<ScriptRecoveryGroup>();
        int count=0;
        foreach(var group in samples.GroupBy(o=>(o.File.Source,o.Sample.HeaderHex,Ext:Path.GetExtension(o.File.Id).ToLowerInvariant())))
        {
            var members=group.OrderByDescending(o=>o.Size).ThenBy(o=>o.File.Id,StringComparer.Ordinal).ToArray();
            var marker=members.SelectMany(o=>o.Sample.Markers.Distinct()).GroupBy(x=>x)
                .OrderByDescending(g=>g.Count()).ThenByDescending(g=>g.Key.Length).ThenBy(g=>g.Key,StringComparer.Ordinal).FirstOrDefault();
            bool recurring=marker?.Count()>=2;
            var marked=members.Where(o=>recurring ? o.Sample.Markers.Contains(marker!.Key) : o.Sample.Markers.Length!=0).ToArray();
            bool known=members.Any(o=>o.File.Compiled);
            bool stated=members.Any(o=>o.Declared && (o.Sample.FramedRecords>0 || o.Sample.Markers.Length>0));
            if(!known && !stated && !(recurring && marked.Any(o=>o.Sample.FramedRecords>0)))continue;
            count+=members.Length;
            var first=marked.FirstOrDefault()??members.OrderByDescending(o=>o.Sample.FramedRecords).First();
            var picks=new List<ScriptOriginal>{first.Describe("primary")};
            if(marked.Length>1)picks.Add(marked[^1].Describe("contrast"));
            var control=members.FirstOrDefault(o=>o!=first && o.Sample.Markers.Length==0);
            if(control!=null)picks.Add(control.Describe("control"));
            groups.Add(new(group.Key.Source,group.Key.HeaderHex,members.Length,marked.Length,
                known?"已识别的编译原件":recurring?"同组文件有共同头部、重复标记和记录边界候选":"用途线索与二进制结构同时存在",picks));
        }
        return new(conflicts>0?"conflict":count>0?"pending":truncated?"incomplete":"unknown",count,count,conflicts,
            checkedFiles,sampled,truncated||groups.Count>32,groups.OrderByDescending(g=>g.WithMarkers).ThenByDescending(g=>g.Originals).Take(32).ToArray()) { UnmappedFiles=count };
    }
}

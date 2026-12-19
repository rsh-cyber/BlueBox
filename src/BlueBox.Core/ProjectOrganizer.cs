using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

public sealed class OrganizationReport
{
    public EvidenceReviewReport? EvidenceReview { get; set; }
    public int Assets { get; set; }
    public int HzcFrames {get;set;}
    public int Hg3Frames { get; set; }
    public int VideoMp4 { get; set; }
    public int VideoFailed { get; set; }
    public int Dialogue { get; set; }
    public int Composites { get; set; }
    public int ConfirmedVoice { get; set; }
    public int CandidateVoice { get; set; }
    public List<string> Issues { get; set; } = [];
    public Dictionary<string,int> Categories {get;set;} = new();
}

public static class ProjectOrganizer
{
    public const string Folder="整理结果";
    public const int Revision=23;
    internal const string LocalizedFolder="翻译文本", ExternalPatchFolder="汉化版文本";
    internal const string ComparisonViewName="逐句对照.txt", PendingViewName="待核对文本.txt";
    internal static string LanguageComparisonViewName(string language) =>
        $"逐句对照_{EmbeddedMultilingualText.LanguageDisplayName(language)}.txt";
    internal static bool UsesNativeLocalization(ProjectDocument document) => document.Engine is StaticScenarioFiles.Renpy or UnityGame.Engine;
    public static string TranslationFolder(ProjectDocument document) =>
        TranslationFolder(document, document.HasEmbeddedTranslations, document.HasExternalPatchTranslations);
    private static string TranslationFolder(ProjectDocument document, bool embedded, bool external) =>
        UsesNativeLocalization(document) || embedded && !external ? LocalizedFolder : ExternalPatchFolder;
    private static string LocaleLabel(string label,string? language) =>
        string.IsNullOrEmpty(language)?label:$"{label} [{language}]";
    private static string FriendlyLocaleLabel(string label,string? language) =>
        LocaleLabel(label, EmbeddedMultilingualText.CanonicalLanguageBucket(language) == null ? null :
            EmbeddedMultilingualText.LanguageDisplayName(language));
    private const string Marker=".bluebox-organizer";
    private const string CopyStatePrefix="asset:";
    private const string ScriptSourcePrefix="script:";
    private const string AnonymousScript="静态台词";
    private static readonly StringComparer Comparer=StringComparer.OrdinalIgnoreCase;
    private sealed record PriorCopy(string Output,string Sha256);
    private sealed record PriorAsset(string Id,string? Output,string? DynamicPortraitModel,string? Sha256,PriorCopy? RetainedGenerated);

    internal static bool VerifiedPair(ProjectDocument document, DialogueLine line, PatchReading reading)
    {
        if(line.PatchOnly || string.IsNullOrWhiteSpace(reading.Text) || string.IsNullOrWhiteSpace(line.SourceScript) ||
            string.IsNullOrWhiteSpace(reading.Script) || string.IsNullOrWhiteSpace(reading.Evidence))return false;
        if(EmbeddedMultilingualText.IsEmbeddedReading(reading))
            return EmbeddedMultilingualText.CanonicalLanguageBucket(line.OriginalLanguage) is {} original &&
                EmbeddedMultilingualText.CanonicalLanguageBucket(reading.Language) is {} translation && original!=translation;
        return document.Engine==UnityGame.Engine
            ? reading.Evidence.Contains(UnityScenario.ExactPairEvidence,StringComparison.Ordinal) &&
                line.OriginalLanguage is {Length:>0} locale && reading.Language is {Length:>0} other && !Comparer.Equals(locale,other)
            : !Comparer.Equals(line.SourceScript,reading.Script);
    }

    public static OrganizationReport Run(ProjectSession project, IProgress<WorkProgress>? progress, CancellationToken token,
        IReadOnlyDictionary<string,string>? reviewChecks) => Run(project, progress, token, reviewChecks, rules: null);

    public static OrganizationReport Run(ProjectSession project,IProgress<WorkProgress>? progress=null,CancellationToken token=default,
        IReadOnlyDictionary<string,string>? reviewChecks=null, OrganizeRules? rules=null, bool allowExternalMediaTools=true,
        bool preserveCanonicalIndexes=false) =>
        RunCore(project, progress, token, reviewChecks, rules, allowExternalMediaTools, preserveCanonicalIndexes);

    internal static OrganizationReport RunCore(ProjectSession project, IProgress<WorkProgress>? progress, CancellationToken token,
        IReadOnlyDictionary<string, string>? reviewChecks = null, OrganizeRules? rules = null, bool allowExternalMediaTools = true,
        bool preserveCanonicalIndexes = false, Dictionary<string, string>? published = null, ProjectAssetAliases? aliases = null)
    {
        if(project.Document.Imported)throw new InvalidOperationException("此项目为只读导入。");
        // A compensating patch rollback must not re-enter the failed commit phase.
        var io = aliases == null ? null : CoCommitIo.Current;
        io?.Phase("organize", 1);
        int rowsWritten = 0, copyCount = 0;
        void CheckRow()
        {
            if (++rowsWritten % 1024 == 0) io?.Check();
        }
        static bool Recoverable(Exception error) =>
            (error is IOException or UnauthorizedAccessException or InvalidDataException) && !SafeFiles.FatalIntakeIo(error);
        using var mutation = ProjectMutationGate.Enter(project.Root, token);
        if (project.HasDeferredVoiceVerification)
        {
            if (!File.Exists(project.ProjectFile)) throw new InvalidDataException("项目清单已删除，请重新打开项目。");
            var verified = ProjectRepository.OpenForOutput(project.Root, token);
            if (verified.Document.Imported || !Comparer.Equals(verified.Document.ProjectId, project.Document.ProjectId))
                throw new InvalidDataException("项目清单已改变，请重新打开项目。");
            project = verified;
        }
        ProjectMutationGate.VerifyCurrent(project);

        rules ??= OrganizeRules.Load(BlindRoundPaths.DefaultState, project.Root);
        var textViews = rules.TextViews;
        bool nativeUpgrades = allowExternalMediaTools && !preserveCanonicalIndexes && !CoExtractionProject.HasInstalledCoExtraction(project.Document);

        string root=Path.Combine(project.Root,Folder);
        CheckPath(project.Root,root);
        Directory.CreateDirectory(root);
        string marker=Path.Combine(root,Marker);CheckPath(root,marker);
        if(!File.Exists(marker)){
            if(Directory.EnumerateFileSystemEntries(root).Any())throw new IOException("整理结果目录已有其他内容，请先为该目录改名。");
            using var claim=new FileStream(marker,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            claim.Write(Encoding.UTF8.GetBytes(project.Document.ProjectId));
        }
        using var guard=new FileStream(marker,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
        using(var reader=new StreamReader(guard,Encoding.UTF8,leaveOpen:true))
            if(reader.ReadToEnd()!=project.Document.ProjectId)throw new IOException("整理目录属于其他项目。");

        if(project.Document.Engine=="Kirikiri / XP3" && project.Document.KagLayout==null)
            project.Document.KagLayout=KagScript.ExistingLayout(project,token);
        bool assetIndexChanged = nativeUpgrades && project.Document.MetaRevision < MetaAssets.Revision && MetaAssets.Discover(project, [], token);
        assetIndexChanged |= DynamicPortraitModels.Discover(project, token);
        if (nativeUpgrades && assetIndexChanged)
            ProjectRepository.WriteAssetIndex(project);
        var review=ResourceGroups.Apply(project,token,reviewChecks,rules);
        DialogueOrder.Apply(project);
        if(project.Lines.Count>0)review.DialogueChecks=["逐句对应","剧情导航"];
        var report=new OrganizationReport{EvidenceReview=review};
        report.Issues.AddRange(rules.Warnings);
        if (nativeUpgrades)
        {
            var video=VideoConversionService.Run(project,progress,token);
            report.VideoMp4=video.Converted+video.Reused;
            report.VideoFailed=video.Failed;
            report.Issues.AddRange(video.Issues);
            KirikiriMedia.Upgrade(project,report,token);
            Hg3Conversion.Upgrade(project,report,progress,token);
            if(project.Document.Engine=="Valkyria / ODN")ValkyriaImage.Restore(project,report,token);
            if(project.Document.Engine==FvpArchive.Engine)HzcImage.Restore(project,report,token);
        }
        else report.VideoMp4=project.Assets.Count(asset=>asset.Kind=="video" && asset.VideoMp4.Length>0 && asset.CanPreview);
        var used=new HashSet<string>(Comparer);
        var audio=new Dictionary<string,string>(Comparer);
        var externalVoiceIds=project.Document.CoExtraction==null ? new HashSet<string>(Comparer) :
            project.Lines.Select(line=>line.ExternalVoiceAssetId).OfType<string>().ToHashSet(Comparer);
        if(project.Document.CoExtraction!=null)
            foreach(var line in project.Lines)
                if(line.AdditionalVoiceTracks is {Count:>0} tracks)
                    foreach(var track in tracks) if(track?.AssetId is {Length:>0} id) externalVoiceIds.Add(id);
        var externalAudio=new Dictionary<string,(string Source,string Output)>(Comparer);
        var associatedAudio=project.Lines.SelectMany(line=>line.VoicePaths).ToHashSet(Comparer);
        associatedAudio.UnionWith(project.Lines.Select(line=>line.VoiceCandidatePath).Where(path=>path.Length>0));
        var entries=new List<object>();
        var metadata=new Dictionary<string,string>(Comparer);
        string state=Path.Combine(root,".generated.json");CheckPath(root,state);
        var previous=File.Exists(state)?DataJson.Load<Dictionary<string,string>>(state):new();
        var previousCopies=new Dictionary<string,string>(Comparer);
        void PreviousCopy(string? relative,string? hash){
            if(string.IsNullOrEmpty(relative) || hash is not {Length:64} || !hash.All(Uri.IsHexDigit))return;
            string path=relative.Replace(Path.AltDirectorySeparatorChar,Path.DirectorySeparatorChar);
            if(Path.GetDirectoryName(path) is {Length:>0})previousCopies[path]=hash;
        }
        foreach(var item in previous.Where(item=>item.Key.StartsWith(CopyStatePrefix,StringComparison.Ordinal)).ToArray()){
            PreviousCopy(item.Key[CopyStatePrefix.Length..],item.Value);
            previous.Remove(item.Key);
        }
        string pendingPath=SafeFiles.Child(root,".generated.pending.json");CheckPath(root,pendingPath);
        var pending=new Dictionary<string,string>(Comparer);
        if(File.Exists(pendingPath)){
            var interrupted=DataJson.Load<Dictionary<string,string>>(pendingPath);
            foreach(var item in interrupted){
                if(item.Key.StartsWith(ScriptSourcePrefix,StringComparison.Ordinal))continue;
                string file=SafeFiles.Child(root,item.Key);CheckPath(root,file);
                if(File.Exists(file) && Comparer.Equals(SafeFiles.HashFile(file),item.Value)){
                    string scriptKey=ScriptSourcePrefix+item.Key;
                    // A legacy journal has no source identity. Reuse a state entry only for the same published bytes.
                    string? source=interrupted.GetValueOrDefault(scriptKey);
                    if(source==null && previous.TryGetValue(item.Key,out var priorHash) && Comparer.Equals(priorHash,item.Value))
                        source=previous.GetValueOrDefault(scriptKey);
                    RecordGenerated(previous,item.Key,item.Value,source);
                }
            }
            CheckPath(root,state+".tmp");DataJson.Save(state,previous);
            File.Delete(pendingPath);
        }
        string copyPendingPath=SafeFiles.Child(root,".generated.assets.pending.jsonl");CheckPath(root,copyPendingPath);
        bool hasCopyJournal=File.Exists(copyPendingPath);
        if(hasCopyJournal){
            foreach(string line in File.ReadLines(copyPendingPath)){
                token.ThrowIfCancellationRequested();
                if(string.IsNullOrWhiteSpace(line))continue;
                try{
                    if(JsonSerializer.Deserialize<PriorCopy>(line,DataJson.LineOptions) is {} copy)PreviousCopy(copy.Output,copy.Sha256);
                }catch(JsonException){/* An interrupted append can leave an incomplete line. */}
            }
        }
        bool trackCopies=!nativeUpgrades || rules.HasAssetRouting || previousCopies.Count>0 || hasCopyJournal;
        using var copyJournal=trackCopies?OpenCopyJournal(copyPendingPath,hasCopyJournal?previousCopies:null):null;

        void PendingCopy(string relative,string hash) =>
            copyJournal!.WriteLine(JsonSerializer.Serialize(new PriorCopy(relative,hash),DataJson.LineOptions));
        void RecordCopy(string relative,string hash) => metadata[CopyStatePrefix+relative]=hash;
        var previousPaths=new Dictionary<string,string>(Comparer);
        var previousOwners=new Dictionary<string,string>(Comparer);
        var previousPortraitCopies = new Dictionary<string, string>(Comparer);
        const string manifest="资源清单.jsonl";
        string manifestPath=SafeFiles.Child(root,manifest);CheckPath(root,manifestPath);
        if(previous.TryGetValue(manifest,out var manifestHash) && File.Exists(manifestPath) &&
           Comparer.Equals(SafeFiles.HashFile(manifestPath),manifestHash)){
            foreach(var record in DataJson.ReadLines<PriorAsset>(manifestPath)){
                token.ThrowIfCancellationRequested();
                string? priorOutput=record.Output??record.RetainedGenerated?.Output;
                if(string.IsNullOrEmpty(record.Id) || string.IsNullOrEmpty(priorOutput))continue;
                string old=SafeFiles.Child(root,priorOutput);CheckPath(root,old);
                previousPaths[record.Id]=priorOutput;previousOwners[priorOutput]=record.Id;
                string? priorDigest=record.Output!=null?record.Sha256:record.RetainedGenerated?.Sha256;
                if (record.DynamicPortraitModel != null && priorDigest is { Length: 64 } hash && hash.All(Uri.IsHexDigit) &&
                    SafeFiles.Within(old, Path.Combine(root, DynamicPortraitModels.Category)))
                    previousPortraitCopies[priorOutput] = hash;
            }
        }
        HashSet<string>? scriptSources=null, indexedAssetIds=null, unparsedScriptNames=null;
        bool HasIndexedScript(string source){
            scriptSources??=CurrentScriptSources(project,token).Select(NormalizedScriptSource).ToHashSet(Comparer);
            return scriptSources.Contains(source) ||
                Comparer.Equals(source,AnonymousScript) && scriptSources.Count>0 ||
                (indexedAssetIds??=project.Assets.Select(asset=>NormalizedScriptSource(asset.Id)).ToHashSet(Comparer)).Contains(source);
        }
        bool MayClaimScriptView(string relative,string source){
            if(!previous.ContainsKey(relative))return true;
            if(previous.TryGetValue(ScriptSourcePrefix+relative,out var priorScript)){
                string prior=NormalizedScriptSource(priorScript);
                return Comparer.Equals(prior,NormalizedScriptSource(source)) || !HasIndexedScript(prior);
            }
            // Prior state may only have a digest. Reserve possible matches for sources that did not parse.
            unparsedScriptNames??=LegacyScriptViewNames(project,token,project.Lines.Where(line=>!line.PatchOnly)
                .Select(line=>NormalizedScriptSource(ScriptSource(line))).ToHashSet(Comparer));
            return !unparsedScriptNames.Contains(Path.GetFileName(relative));
        }
        string Reserve(string folder,string name,string id,bool assetOutput=false,bool scriptOutput=false){
            string relative=Path.Combine(folder,FileName(name));
            string alternate=Path.Combine(folder,DisambiguatedName(relative,id));
            bool reserved=assetOutput && trackCopies && OrganizeRules.IsGeneratedViewPath(relative);
            bool Claimable(string path)=>!scriptOutput || MayClaimScriptView(path,id);
            if(previousPaths.TryGetValue(id,out var old) && ((!reserved && Comparer.Equals(old,relative))||Comparer.Equals(old,alternate)) &&
               Claimable(old) && used.Add(old))
                return old;
            if(!reserved && (!previousOwners.TryGetValue(relative,out var owner) || Comparer.Equals(owner,id)) &&
               Claimable(relative) && used.Add(relative))return relative;
            if(!Claimable(alternate) || !used.Add(alternate))throw new InvalidDataException("重复的资源标识："+id);
            return alternate;
        }
        // The workflow consumes only the files we actually publish. Keep the
        // digest computed while copying; never inventory unrelated user files.
        void Published(string relative, string sha256)
        {
            if (published != null) published[Path.Combine(Folder, relative)] = sha256;
        }
        void Copy(string from,string relative,string? id=null,string expectedHash="",bool verifyDigest=false,
            string? derivedModelTag=null,bool trackCopy=false,bool binaryAlias=false){
            token.ThrowIfCancellationRequested();
            if (++copyCount % 128 == 0) io?.Check();
            CheckPath(project.Root,from);
            string to=SafeFiles.Child(root,relative);CheckPath(root,to);
            string? replaceHash=null;
            if(File.Exists(to)){
                bool modelUpgrade=IsGeneratedPortrait(derivedModelTag);
                if(!modelUpgrade && new FileInfo(from).Length!=new FileInfo(to).Length)
                    throw new InvalidDataException("整理副本已有不同内容，已保留");
                string hash=SafeFiles.HashFile(from);
                if(verifyDigest && !Comparer.Equals(hash,expectedHash))
                    throw new IOException("来源的 SHA-256 不符，未发布整理副本。");
                string existing=SafeFiles.HashFile(to);
                if(Comparer.Equals(hash,existing)){
                    if(trackCopy && previousCopies.TryGetValue(relative,out var owned) && Comparer.Equals(owned,existing))
                        RecordCopy(relative,existing);
                    Published(relative, existing);
                    return;
                }
                if(!modelUpgrade || !previousPortraitCopies.TryGetValue(relative,out var priorHash) ||
                    !Comparer.Equals(existing,priorHash) ||
                    derivedModelTag==PsbResources.ModelMetadataTag && !PsbResources.IsPriorModelMetadata(to,from))
                    throw new InvalidDataException("整理副本已有不同内容，已保留");
                replaceHash=priorHash;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            if(id!=null && expectedHash.Length==64 && previousPaths.TryGetValue(id,out var prior) && !Comparer.Equals(prior,relative)){
                string old=SafeFiles.Child(root,prior);CheckPath(root,old);
                if(File.Exists(old) && new FileInfo(old).Length==new FileInfo(from).Length &&
                   Comparer.Equals(SafeFiles.HashFile(old),expectedHash) && Comparer.Equals(SafeFiles.HashFile(from),expectedHash)){
                    if(trackCopy)PendingCopy(relative,expectedHash);
                    File.Move(old,to);
                    if(trackCopy)RecordCopy(relative,expectedHash);
                    Published(relative, expectedHash);
                    return;
                }
                if(File.Exists(old) && Comparer.Equals(Path.GetExtension(old),Path.GetExtension(to)))report.Issues.Add(prior+"：旧分类副本与已登记内容不同，保留在原处。");
            }
            if (binaryAlias && aliases != null && replaceHash == null && expectedHash.Length == 64 &&
                aliases.TryCreate(project.Root, from, to, expectedHash, token,
                    trackCopy ? () => PendingCopy(relative, expectedHash) : null))
            {
                if (trackCopy) RecordCopy(relative, expectedHash);
                Published(relative, expectedHash);
                return;
            }
            string temp=Path.Combine(Path.GetDirectoryName(to)!, ".bluebox-copy."+Guid.NewGuid().ToString("N")+".part");
            try{
                using var digest=verifyDigest || trackCopy || published != null ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
                using(var input=File.OpenRead(from))
                using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                    byte[] buffer=ArrayPool<byte>.Shared.Rent(128*1024);
                    try
                    {
                        int count;
                        while ((count=input.Read(buffer))>0)
                        {
                            token.ThrowIfCancellationRequested();
                            io?.Check(count);
                            output.Write(buffer,0,count);
                            digest?.AppendData(buffer,0,count);
                        }
                    }
                    finally { ArrayPool<byte>.Shared.Return(buffer); }
                }
                token.ThrowIfCancellationRequested();
                string hash=digest==null?"":Convert.ToHexString(digest.GetHashAndReset());
                if(verifyDigest && !Comparer.Equals(hash,expectedHash))
                    throw new IOException("来源的 SHA-256 不符，未发布整理副本。");
                if(trackCopy)PendingCopy(relative,hash);
                if(replaceHash==null)File.Move(temp,to);
                else
                {
                    token.ThrowIfCancellationRequested();
                    string priorCopy=to+".bluebox-prior-"+Guid.NewGuid().ToString("N");
                    File.Move(to,priorCopy);
                    bool installed=false;
                    try
                    {
                        if(!Comparer.Equals(SafeFiles.HashFile(priorCopy),replaceHash))
                            throw new IOException("整理副本在更新时发生变化，已保留。");
                        File.Move(temp,to);
                        installed=true;
                    }
                    finally
                    {
                        if(installed)File.Delete(priorCopy);
                        else
                        {
                            try{File.Move(priorCopy,to);}
                            catch(IOException ex){throw new IOException("整理副本已保留至 "+Path.GetFileName(priorCopy),ex);}
                        }
                    }
                }
                if(trackCopy)RecordCopy(relative,hash);
                Published(relative, hash);
            }finally{if(File.Exists(temp))File.Delete(temp);}
        }
        bool Generated(string relative,Action<StreamWriter> write,string? scriptSource=null){
            token.ThrowIfCancellationRequested();
            io?.Check();
            string to=SafeFiles.Child(root,relative);CheckPath(root,to);
            string parent=Path.GetDirectoryName(to)!;
            if(Directory.Exists(to) || File.Exists(parent)){
                report.Issues.Add(relative+"：与已有文件或目录冲突，已保留现有内容。");
                return false;
            }
            Directory.CreateDirectory(parent);
            string temp=to+"."+Guid.NewGuid().ToString("N")+".part";
            try{
                using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                using(var writer=new StreamWriter(output,new UTF8Encoding(false))) write(writer);
                var hash=SafeFiles.HashFile(temp);
                if(File.Exists(to)){
                    var existing=SafeFiles.HashFile(to);
                    if(existing==hash){RecordGenerated(metadata,relative,hash,scriptSource);Published(relative,hash);return true;}
                    if(!previous.TryGetValue(relative,out var old)||existing!=old){
                        report.Issues.Add(relative+"：已有编辑，已保留。");
                        if(old!=null)RecordGenerated(metadata,relative,old,previous.GetValueOrDefault(ScriptSourcePrefix+relative));
                        return false;
                    }
                }
                // Record the intended bytes before publication, so cancellation between
                // this file and the final state update cannot turn our output into a user edit.
                RecordGenerated(pending,relative,hash,scriptSource);CheckPath(root,pendingPath+".tmp");DataJson.Save(pendingPath,pending);
                File.Move(temp,to,true);RecordGenerated(metadata,relative,hash,scriptSource);Published(relative,hash);return true;
            }finally{if(File.Exists(temp))File.Delete(temp);}
        }
        int done=0;
        string? scenarioProfile=StaticScenarioFiles.Profile(project);
        bool verifyCatalogPreviews=scenarioProfile!=null && StaticScenarioFiles.RequiresCompleteArchiveCoverage(scenarioProfile);
        var failedPortraits = new HashSet<string>(StringComparer.Ordinal);
        var blockedPortraitUpgrades=new HashSet<string>(Comparer);
        var portraitPrimaries = new List<(AssetRecord Asset, DynamicPortraitMembership Membership, string Id)>();
        foreach(var asset in project.Assets)
        {
            if(!IsGeneratedPortrait(asset.State) || asset.DynamicPortraits is not {} memberships)continue;
            foreach(var member in memberships)
            {
                token.ThrowIfCancellationRequested();
                string relative=PortraitPath(member);
                if(!previousPortraitCopies.TryGetValue(relative,out var prior) || Comparer.Equals(prior,asset.Sha256))
                    continue;
                try
                {
                    string file=SafeFiles.Child(root,relative);CheckPath(root,file);
                    if(!File.Exists(file))continue;
                    string hash=SafeFiles.HashFile(file);
                    if(!Comparer.Equals(hash,prior) && !Comparer.Equals(hash,asset.Sha256))
                        blockedPortraitUpgrades.Add(member.ModelId);
                }
                catch(Exception ex) when(Recoverable(ex))
                {
                    blockedPortraitUpgrades.Add(member.ModelId);
                    report.Issues.Add(relative+"："+ex.Message);
                }
            }
        }
        void CopyPortrait(AssetRecord asset, DynamicPortraitMembership membership, string id)
        {
            const string category = DynamicPortraitModels.Category;
            string group = membership.Group;
            string relative = PortraitPath(membership);
            string? output = null, digest = null;
            PriorCopy? retainedGenerated=null;
            try
            {
                if (membership.Summary != null && failedPortraits.Contains(membership.ModelId))
                    throw new IOException("关联文件未完整整理，模型主文件待核对。");
                if (!used.Add(relative)) throw new IOException("模型引用路径发生冲突。");
                if(IsGeneratedPortrait(asset.State) && blockedPortraitUpgrades.Contains(membership.ModelId))
                    throw new IOException("模型的整理副本已有不同内容，已保留并暂停该模型预览升级。");
                CheckPath(project.Root, asset.RawPath);
                digest = asset.Sha256.Length == 64 ? asset.Sha256 : SafeFiles.HashFile(asset.RawPath);
                Copy(asset.RawPath,relative,id,digest,verifyDigest:true,derivedModelTag:asset.State,binaryAlias:asset.Kind!="script");
                output = relative;
                report.Assets++;
                report.Categories[category] = report.Categories.GetValueOrDefault(category) + 1;
                if (asset.Kind == "audio") audio.TryAdd(asset.RawPath, relative);
            }
            catch (Exception ex) when (Recoverable(ex))
            {
                report.Issues.Add(relative + "：" + ex.Message);
                failedPortraits.Add(membership.ModelId);
                if(IsGeneratedPortrait(asset.State) && previousPaths.TryGetValue(id,out var priorPath) &&
                    Comparer.Equals(priorPath,relative) && previousPortraitCopies.TryGetValue(relative,out var priorHash))
                    retainedGenerated=new(relative,priorHash);
            }
            entries.Add(new { id, asset.Package, asset.ArchiveIndex, asset.OriginalName, asset.Offset, category, group,
                CategoryEvidence = membership.Evidence, dynamicPortraitModel = membership.ModelId, dynamicPortraitRole = membership.Role,
                source = Path.GetRelativePath(project.Root, asset.RawPath), output, sha256 = digest, retainedGenerated });
        }

        // Discovery can add assets. Measure the actual classification set once it has stabilized.
        io?.AddItems(project.Assets.Count);
        io?.Advance();
        foreach(var a in project.Assets.OrderBy(a=>a.Id,Comparer)){
            token.ThrowIfCancellationRequested();
            if (a.DynamicPortraits is { Count: > 0 } portraits)
            {
                bool keepPrimaryCategory = a.BrowseCategory != DynamicPortraitModels.Category;
                for (int i = 0; i < portraits.Count; i++)
                {
                    var portrait = portraits[i];
                    string id = i == 0 && !keepPrimaryCategory ? a.Id : a.Id + "#动态立绘/" + portrait.ModelId;
                    if (portrait.Summary == null) CopyPortrait(a, portrait, id);
                    else portraitPrimaries.Add((a, portrait, id));
                }
                if (!keepPrimaryCategory)
                {
                    io?.Advance();
                    if (++done % 100 == 0 || done == project.Assets.Count)
                        progress?.Report(new() {Stage="整理分类文件夹", Message=DynamicPortraitModels.Category, Current=done, Total=project.Assets.Count});
                    continue;
                }
            }
            bool catalogFrames=CatalogScenarioFrames.IsFrameContainer(a.ImageVariant) && a.HgFrames is {Count:>0};
            bool unverifiedFrames=catalogFrames && !StaticScenarioEvidence.VerifyImage(project,a,token);
            if(unverifiedFrames)report.Issues.Add(a.Name+"：图像帧完整性未通过，仅整理可核验的容器原件。");
            string category=unverifiedFrames?"待解码资源":FileName(a.BrowseCategory);
            string folder=rules.CategoryFolder(category) is string mappedFolder?OrganizeRules.NativePath(mappedFolder):category;
            string group=unverifiedFrames?"":a.BrowseGroup;
            foreach(string component in group.Split(new[]{'/','\\'},StringSplitOptions.RemoveEmptyEntries))
                folder=Path.Combine(folder,FileName(component));
            if(!unverifiedFrames && a.HgFrames is {Count:>0} frames){
                string frameFolder=frames.Count==1?folder:Path.Combine(folder,FileName(Path.GetFileNameWithoutExtension(a.Name)));
                if(a.ImageVariant=="HZC")report.HzcFrames+=frames.Count;
                bool copied=true;
                var frameIds=new HashSet<int>();
                string frameKey=a.ImageVariant switch {
                    "HZC"=>"#HZC/",CatalogScenarioFrames.Abmp=>"#ABMP/",CatalogScenarioFrames.Eri=>"#ERI/",
                    SiglusImages.FrameFormat=>"#G00/",_=>"#HG3/",
                };
                foreach(var frame in frames){
                    bool unique=frameIds.Add(frame.Id);
                    string key=frame==frames[0]?a.Id:a.Id+frameKey+frame.Id+(unique?"":"/"+frame.Index);
                    string framePath=SafeFiles.Child(project.Root,frame.Path);
                    string dest=Reserve(frameFolder,Path.GetFileName(framePath),key);
                    string? publishedFrame=null;
                    try{
                        Copy(framePath,dest,key,frame.Sha256,verifyDigest:catalogFrames || !nativeUpgrades && frame.Sha256.Length==64,
                            trackCopy:trackCopies);publishedFrame=dest;report.Assets++;
                        report.Categories[category]=report.Categories.GetValueOrDefault(category)+1;
                    }catch(Exception ex) when(Recoverable(ex)){
                        report.Issues.Add(dest+"："+ex.Message);copied=false;
                    }
                    entries.Add(new{id=key,a.Package,a.ArchiveIndex,a.OriginalName,a.Offset,category,group=a.BrowseGroup,a.CategoryEvidence,frameId=frame.Id,frameIndex=frame.Index,frame.OffsetX,
                        frame.OffsetY,frame.Width,frame.Height,frame.CanvasWidth,frame.CanvasHeight,source=frame.Path,output=publishedFrame});
                }
                // Retire only the verified copy from a previous organizer run. The source HG stays in 资源.
                if(copied && previousPaths.TryGetValue(a.Id,out var prior) && Path.GetExtension(prior).Equals(".hg3",StringComparison.OrdinalIgnoreCase)){
                    string old=SafeFiles.Child(root,prior);CheckPath(root,old);
                    if(File.Exists(old)){
                        string history=SafeFiles.Child(project.Root,Path.Combine("诊断","整理历史","HG-3原格式",prior));CheckPath(project.Root,history);
                        try{
                            if(!File.Exists(history) && SafeFiles.HashFile(old)==a.Sha256){
                                Directory.CreateDirectory(Path.GetDirectoryName(history)!);File.Move(old,history);
                            }else report.Issues.Add(prior+"：保留旧分类副本。");
                        }catch(Exception ex) when(Recoverable(ex) && ex is not InvalidDataException){report.Issues.Add(prior+"："+ex.Message);}
                    }
                }
                io?.Advance();
                done++;continue;
            }
            if(a.Kind=="video" && a.VideoMp4.Length==0){
                entries.Add(new{a.Id,a.Package,a.ArchiveIndex,a.OriginalName,a.Offset,category,group=a.BrowseGroup,
                    source=Path.GetRelativePath(project.Root,a.RawPath),output=(string?)null,issue=a.VideoIssue,a.ExternalMediaFormat,a.State,
                    originalRelativePath=IntakeFormatSummary.IsOriginalVideo(a)?ExternalIntake.Relative(project.Root,a.RawPath):null,
                    conversionHint=IntakeFormatSummary.IsOriginalVideo(a)?IntakeFormatSummary.VideoHint:null});
                io?.Advance();
                done++;
                continue;
            }
            bool converted=!unverifiedFrames && a.PreviewPath.Length>0 && !Comparer.Equals(a.RawPath,a.PreviewPath) && File.Exists(a.PreviewPath);
            string source=converted?a.PreviewPath:a.RawPath;
            string outputName=a.Kind=="video"?Path.ChangeExtension(Path.GetFileName(a.Name),".mp4"):converted?Path.GetFileName(source):Path.GetFileName(a.Name);
            if(!converted && a.MediaExtension is ".opus" or ".m4a" or ".webp" or ".png")
                outputName=Path.ChangeExtension(Path.GetFileName(a.Name),a.MediaExtension);
            if(a.ArchiveIndex.HasValue && converted && a.MediaExtension.Length==0 && a.OriginalName is string original)
                outputName=Path.GetFileNameWithoutExtension(original)+Path.GetExtension(source);
            string relative=Reserve(folder,outputName,a.Id,assetOutput:true);
            string? output=null;
            FileStream? originalAudio = null;
            try{
                string expectedHash=a.Kind=="video"?a.VideoSha256:converted?a.PreviewSha256:a.Sha256;
                bool externalTrack=a.Kind=="audio" && externalVoiceIds.Contains(a.Id);
                bool checkAudio=a.Kind=="audio" && expectedHash.Length==64 &&
                    (associatedAudio.Contains(a.RawPath) || externalTrack && associatedAudio.Contains(source));
                if(checkAudio && converted && a.Sha256.Length==64){
                    CheckPath(project.Root,a.RawPath);
                    originalAudio=aliases == null ? File.OpenRead(a.RawPath) :
                        new FileStream(a.RawPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    if(!Comparer.Equals(ScriptAudioProof.Hash(originalAudio,token),a.Sha256))
                        throw new IOException("原始音轨的 SHA-256 不符，未发布整理副本。");
                }
                Copy(source,relative,a.Id,expectedHash,verifyDigest:checkAudio || unverifiedFrames || verifyCatalogPreviews && converted ||
                    !nativeUpgrades && expectedHash.Length==64,
                    trackCopy:trackCopies,binaryAlias:a.Kind!="script" || a.ExternalMediaFormat=="script-binary");
                output=relative;report.Assets++;
                if(converted && a.Name.EndsWith(".hzcframe",StringComparison.OrdinalIgnoreCase))report.HzcFrames++;
                report.Categories[category]=report.Categories.GetValueOrDefault(category)+1;
                if(a.Kind=="audio")audio[a.RawPath]=relative;
                if(externalTrack)externalAudio[a.Id]=(source,relative);
            }catch(Exception ex) when(Recoverable(ex)){
                report.Issues.Add(relative+"："+ex.Message);
            }finally{originalAudio?.Dispose();}
            entries.Add(new{a.Id,a.Package,a.ArchiveIndex,a.OriginalName,a.Offset,category,group,
                CategoryEvidence=unverifiedFrames?"":a.CategoryEvidence,source=Path.GetRelativePath(project.Root,source),output});
            io?.Advance();
            if(++done%100==0||done==project.Assets.Count)
                progress?.Report(new(){Stage="整理分类文件夹",Message=category,Current=done,Total=project.Assets.Count});
        }
        io?.AddItems(portraitPrimaries.Count + project.Document.CompositionOutputs.Count);
        foreach (var (asset, membership, id) in portraitPrimaries)
        {
            CopyPortrait(asset, membership, id);
            io?.Advance();
        }
        foreach (var (relative, hash) in previousPortraitCopies)
        {
            if (used.Contains(relative)) continue;
            token.ThrowIfCancellationRequested();
            try
            {
                string prior = SafeFiles.Child(root, relative);
                CheckPath(root, prior);
                if (!File.Exists(prior)) continue;
                if (!Comparer.Equals(hash, SafeFiles.HashFile(prior)))
                    throw new InvalidDataException("旧模型副本已被编辑，已保留。");
                string history = SafeFiles.Child(project.Root, Path.Combine("诊断", "整理历史", hash, relative));
                CheckPath(project.Root, history);
                Directory.CreateDirectory(Path.GetDirectoryName(history)!);
                if (File.Exists(history))
                {
                    if (!Comparer.Equals(hash, SafeFiles.HashFile(history))) throw new InvalidDataException("历史副本已被编辑，旧副本已保留。");
                    File.Delete(prior);
                }
                else File.Move(prior, history);
            }
            catch (Exception ex) when (Recoverable(ex))
            {
                report.Issues.Add(relative + "：" + ex.Message);
            }
        }
        foreach(var c in project.Document.CompositionOutputs){
            var relative=Reserve("立绘合成",Path.GetFileName(c.Path),c.RecipeId);
            try{Copy(c.Path,relative);report.Composites++;}catch(Exception ex) when(Recoverable(ex)){report.Issues.Add(relative+"："+ex.Message);}
            io?.Advance();
        }
        // Even a short batch of aliases may change the free space without reaching the
        // 128-copy / 4 MiB checks. Validate the reserve before leaving classification.
        io?.Check();
        io?.Phase("organize-text", project.Lines.Count);
        var textPaths=new HashSet<string>(Comparer);
        var readyScriptSources=new HashSet<string>(Comparer);
        // Keep only the existing row references. Render the text and JSON views one row at a time.
        IReadOnlyList<string> VoiceOutputs(DialogueLine line)
        {
            if(line.VoicePaths.Count==0)return [];
            if(line.ExternalVoiceAssetId is not {} id)
                return line.VoicePaths.Select(p=>audio.GetValueOrDefault(p)).OfType<string>().Distinct(Comparer).ToList();
            if(line.VoicePaths.Count!=1+(line.AdditionalVoiceTracks?.Count??0))return [];
            var ordered=new List<string>(line.VoicePaths.Count);
            for(int i=0;i<line.VoicePaths.Count;i++)
            {
                string? claim=i==0?id:line.AdditionalVoiceTracks![i-1]?.AssetId;
                if(claim==null || !externalAudio.TryGetValue(claim,out var track) ||
                    !Comparer.Equals(line.VoicePaths[i],track.Source))return [];
                ordered.Add(track.Output);
            }
            return ordered;
        }
        foreach(var line in project.Lines){
            token.ThrowIfCancellationRequested();
            if(VoiceOutputs(line).Count>0)report.ConfirmedVoice++;
            if(audio.ContainsKey(line.VoiceCandidatePath))report.CandidateVoice++;
            io?.Advance();
        }
        void WriteBlock(StreamWriter writer,DialogueLine line){
            token.ThrowIfCancellationRequested();
            CheckRow();
            var refs=VoiceOutputs(line);
            var candidate=audio.GetValueOrDefault(line.VoiceCandidatePath);
            var text=new StringBuilder();
            text.AppendLine($"[{line.ScriptSequence:D6}] {line.DisplaySpeaker}　[{line.Id}]").Append(line.Original);
            if(line.PsbReference is { } reference)text.AppendLine().Append(reference.Caption);
            if(line.ScriptVariants!=null)foreach(var v in line.ScriptVariants)
                if(!EmbeddedMultilingualText.IsCoveredVariant(line,v))
                    text.AppendLine().Append($"脚本版本 {v.Slot+1}　{v.Speaker}　{v.Text}");
            if(line.PatchReadings!=null)foreach(var reading in line.PatchReadings.Where(EmbeddedMultilingualText.IsEmbeddedReading)
                .OrderBy(reading=>EmbeddedMultilingualText.LanguagePriority(reading.Language)))
                text.AppendLine().Append(FriendlyLocaleLabel("译文",reading.Language)).Append('　')
                    .Append(line.TranslationSpeakerLabel(reading)).Append('　').Append(reading.Text);
            if(line.Translation.Length>0 && line.PatchReadings?.Any(p=>p.Text==line.Translation)!=true &&
                line.ScriptVariants?.Any(variant=>variant.Text==line.Translation)!=true)
                text.AppendLine().Append("译文　").Append(line.Translation);
            if(refs.Count>0)text.AppendLine().Append("原语音　").AppendJoin("、",refs);
            if(refs.Count==0 && line.IndexedVoiceEntries.Count>0)text.AppendLine().Append("配音所在封包（尚未导出）　").AppendJoin("、",line.IndexedVoiceEntries);
            if(candidate!=null)text.AppendLine().Append("候选配音　").Append(candidate);
            writer.WriteLine(text);
            writer.WriteLine();
            io?.Advance();
        }
        if(textViews.ByScript)foreach(var scene in project.Lines.Where(l=>!l.PatchOnly).GroupBy(l=>(Script:ScriptSource(l),l.TextFolder))){
            string relative=Reserve(scene.Key.TextFolder,ScriptTextName(scene.Key.Script),scene.Key.Script,scriptOutput:true);
            textPaths.Add(relative);
            if(Generated(relative,w=>WriteScenes(w,scene,false),scene.Key.Script))
                readyScriptSources.Add(NormalizedScriptSource(scene.Key.Script));
        }
        var story=project.Lines.Where(l=>l.IsMainStoryText).ToList();
        var translations=project.Lines.Where(l=>l.HasPatchText && !l.IsSeparateStoryLayer).ToList();
        bool localizedTranslations = UsesNativeLocalization(project.Document);
        var (hasEmbedded,hasExternal)=ProjectTextService.TranslationSources(project);
        string patchFolder = TranslationFolder(project.Document,hasEmbedded,hasExternal);
        bool IsVerified(DialogueLine line,PatchReading reading)=>VerifiedPair(project.Document,line,reading);
        var paired=translations.Where(line=>line.PatchReadings?.Any(p=>IsVerified(line,p))==true).ToList();
        var unconfirmed=translations.Where(line=>line.PatchOnly || line.PatchSuggestion!=null ||
            line.PatchReadings?.Any(p=>!IsVerified(line,p))==true ||
            line.PsbReference!=null && line.PatchReadings?.Any(p=>IsVerified(line,p))!=true).ToList();
        bool WritePatchView(string name,List<DialogueLine> view,bool verified,string? language=null){
            if(view.Count==0)return true;
            string relative=Path.Combine(patchFolder,name);textPaths.Add(relative);
            return Generated(relative,w=>{
                io?.AddItems(view.Count);
                string last="",previousSection="";
                foreach(var line in view){
                    token.ThrowIfCancellationRequested();
                    CheckRow();
                    if(last!=line.SourceScript){last=line.SourceScript;w.WriteLine("【"+last+"】");}
                    WriteSection(w,line,ref previousSection);
                    if(verified){
                        string originalLabel=line.PatchReadings?.Any(EmbeddedMultilingualText.IsEmbeddedReading)==true
                            ? FriendlyLocaleLabel("原文",line.OriginalLanguage) : LocaleLabel("原文",line.OriginalLanguage);
                        w.WriteLine($"[{line.ScriptSequence:D6}] "+originalLabel+"　"+line.OriginalSpeakerLabel+"　"+line.Original);
                    }
                    else if(line.PsbReference is { } reference){
                        w.WriteLine($"[{line.ScriptSequence:D6}] 中文显示正文　"+line.Speaker+"　"+line.Original);
                        w.WriteLine(reference.Caption);
                        w.WriteLine("日版显示原稿待核对　"+line.SourceScript+" · "+line.SourceScope+" · "+reference.Reader);
                    }else w.WriteLine($"[{line.ScriptSequence:D6}] 原句待核对");
                    var readings=(line.PatchReadings??[]).Where(p=>IsVerified(line,p)==verified &&
                        (language==null || EmbeddedMultilingualText.CanonicalLanguageBucket(p.Language)==language));
                    if(line.PatchReadings?.Any(EmbeddedMultilingualText.IsEmbeddedReading)==true)
                        readings=readings.OrderBy(p=>EmbeddedMultilingualText.LanguagePriority(p.Language));
                    foreach(var p in readings){
                        bool embedded=EmbeddedMultilingualText.IsEmbeddedReading(p);
                        string label=embedded ? FriendlyLocaleLabel("译文",p.Language) : LocaleLabel(localizedTranslations?"译文":"汉化",p.Language);
                        w.WriteLine(label+"　"+line.TranslationSpeakerLabel(p)+"　"+p.Text);
                        if(p.PsbReference is { } linked)w.WriteLine(linked.Caption);
                        w.WriteLine((localizedTranslations || embedded?"翻译来源　":"补丁来源　")+p.Script+" · "+(p.Location.Length>0?p.Location:"第 "+p.Line+" 行")+" · "+p.Evidence);
                    }
                    if(!verified && line.PatchSuggestion is { } suggestion){
                        w.WriteLine("E5 候选原句（待核对）　"+suggestion.Speaker+"　"+suggestion.Text);
                        w.WriteLine("候选来源　"+suggestion.Script+" · 第 "+suggestion.Line+" 行 · "+suggestion.Id);
                    }
                    if(line.VoiceName.Length>0)w.WriteLine("配音标识　"+line.VoiceName);
                    w.WriteLine();
                    io?.Advance();
                }
            });
        }
        bool pairedReady=textViews.TranslationViews && WritePatchView(ComparisonViewName,paired,true);
        bool pendingReady=textViews.TranslationViews && WritePatchView(PendingViewName,unconfirmed,false);
        bool translationViewsReady=pairedReady && pendingReady;
        if(textViews.TranslationViews){
            var byLanguage=paired.SelectMany(line=>(line.PatchReadings??[]).Where(p=>IsVerified(line,p))
                    .Select(p=>(Line:line,Language:EmbeddedMultilingualText.CanonicalLanguageBucket(p.Language))))
                .Where(pair=>pair.Language!=null).ToLookup(pair=>pair.Language!,pair=>pair.Line,StringComparer.Ordinal);
            if(byLanguage.Count>=2)foreach(var group in byLanguage.OrderBy(group=>EmbeddedMultilingualText.LanguagePriority(group.Key))){
                translationViewsReady &= WritePatchView(LanguageComparisonViewName(group.Key),group.Distinct().ToList(),true,group.Key);
            }
        }
        bool patchViewReady=(paired.Count+unconfirmed.Count>0) && pairedReady && pendingReady;
        var collapsed=new HashSet<string>(project.Document.CollapsedPatchScripts??[],Comparer);
        bool WasCollapsed(string file){
            if(!patchViewReady || collapsed.Count==0)return false;
            using var reader=File.OpenText(file);
            char[] prefix=new char[2048];string start=new(prefix,0,reader.ReadBlock(prefix,0,prefix.Length));
            int id=start.IndexOf("　[",StringComparison.Ordinal);
            if(id<0)return false;
            string head=start[(id+2)..].Split('\r','\n')[0];
            if(head.StartsWith("BRUNS:",StringComparison.OrdinalIgnoreCase)){
                int end=head.LastIndexOf(':');
                return end>6 && collapsed.Contains(head[6..end]);
            }
            foreach(char delimiter in new[]{'#','@'}){
                int end=head.LastIndexOf(delimiter);
                if(end>0 && collapsed.Contains(head[..end]))return true;
            }
            return false;
        }
        string storyFolder=Path.Combine("文案","按脚本顺序"),speakerFolder=Path.Combine("文案","按说话人");
        void WriteSection(StreamWriter w,DialogueLine line,ref string previous){
            string current=string.Join(" · ",new[]{line.StoryRoute,line.StorySection}.Where(t=>t.Length>0).Distinct());
            if(current!=previous && current.Length>0)w.WriteLine("【"+current+"】");
            previous=current;
        }
        void WriteScenes(StreamWriter w,IEnumerable<DialogueLine> lines,bool header=true){
            io?.AddItems(lines.Count());
            string? last=null;string previous="";
            foreach(var line in lines){
                token.ThrowIfCancellationRequested();
                if(header && last!=line.SourceScript){
                    w.WriteLine("【"+(line.SourceScript.Length>0?line.SourceScript:"静态台词")+"】");
                    last=line.SourceScript;
                }
                WriteSection(w,line,ref previous);
                WriteBlock(w,line);
            }
        }
        string kineticNavigation=Path.Combine("文案","按章节阅读.html"), sceneNavigation=Path.Combine("文案","剧情场景导航.html");
        if(textViews.StoryFullText && project.Document.Engine==KineticArchive.Engine && File.Exists(Path.Combine(project.Root,"诊断","Kinetic章节入口.json")))
            Generated(kineticNavigation,w=>KineticNavigation.Write(project,w));
        if(textViews.StoryFullText && (project.Document.Engine is RealLiveGame.Engine or KineticArchive.Engine) && File.Exists(Path.Combine(project.Root,"诊断","场景静态调用.json")))
            Generated(sceneNavigation,w=>RealLiveNavigation.Write(project,w));
        if(textViews.StoryFullText && story.Count>0){
            string all=Path.Combine(storyFolder,"全文.txt");
            textPaths.Add(all);
            Generated(all,w=>WriteScenes(w,story));
        }
        if(textViews.StoryFullText)
            foreach(var layer in project.Lines.Where(l=>l.IsSeparateStoryLayer).GroupBy(l=>l.SourceLayer)){
                string name=Path.Combine(storyFolder,layer.Key=="patch"?"更新补丁文案.txt":"外置语言文案.txt");
                textPaths.Add(name);
                Generated(name,w=>WriteScenes(w,layer));
            }
        if(textViews.BySpeaker)foreach(var speaker in story.GroupBy(l=>l.DisplaySpeaker,StringComparer.Ordinal).OrderBy(g=>g.Key,StringComparer.Ordinal)){
            string relative=Reserve(speakerFolder,speaker.Key+".txt","speaker/"+speaker.Key);
            textPaths.Add(relative);
            Generated(relative,w=>WriteScenes(w,speaker));
        }
        HashSet<string>? legacyScriptNames=null;
        bool HasUnpublishedScript(string relative,string? source){
            if(source!=null){
                source=NormalizedScriptSource(source);
                return !readyScriptSources.Contains(source) && HasIndexedScript(source);
            }

            // A hash-only state cannot tell which script owned a shared base name.
            // Keep it when any matching source could still need its prior view.
            legacyScriptNames??=LegacyScriptViewNames(project,token,readyScriptSources);
            return legacyScriptNames.Contains(Path.GetFileName(relative));
        }
        foreach(var item in previous){
            if(item.Key.StartsWith(ScriptSourcePrefix,StringComparison.Ordinal))continue;
            string? priorFolder=Path.GetDirectoryName(item.Key);
            bool navigation=Comparer.Equals(item.Key,kineticNavigation)||Comparer.Equals(item.Key,sceneNavigation);
            bool translationView=OrganizeRules.IsTranslationViewPath(item.Key);
            bool generatedView=Comparer.Equals(priorFolder,speakerFolder)||Comparer.Equals(priorFolder,storyFolder)||translationView;
            bool scriptView=priorFolder is "文案" or "界面文案" or "测试文案" or "脚本资料" or "制作名单";
            bool disabledNavigation=navigation && !textViews.StoryFullText;
            if(!disabledNavigation && ((!generatedView && !scriptView) ||
               !Path.GetExtension(item.Key).Equals(".txt",StringComparison.OrdinalIgnoreCase) || textPaths.Contains(item.Key)))continue;
            token.ThrowIfCancellationRequested();
            string? priorScript=previous.GetValueOrDefault(ScriptSourcePrefix+item.Key);
            try{
                string prior=SafeFiles.Child(root,item.Key);CheckPath(root,prior);
                if(!File.Exists(prior))continue;
                RecordGenerated(metadata,item.Key,item.Value,priorScript);
                if(translationView && textViews.TranslationViews && !translationViewsReady)continue;
                if(!disabledNavigation && scriptView && !generatedView && textViews.ByScript &&
                   HasUnpublishedScript(item.Key,priorScript) && !WasCollapsed(prior))continue;
                using var snapshot=new FileStream(prior,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
                string hash=Convert.ToHexString(SHA256.HashData(snapshot));
                if(!Comparer.Equals(item.Value,hash)){
                    report.Issues.Add(item.Key+"：旧分类文案已被编辑，保留在原位置。");continue;
                }
                string history=SafeFiles.Child(project.Root,Path.Combine("诊断",generatedView||disabledNavigation||!textViews.ByScript?"整理视图历史":"整理历史",hash,item.Key));
                CheckPath(project.Root,history);
                Directory.CreateDirectory(Path.GetDirectoryName(history)!);
                if(File.Exists(history)){
                    using var archived=File.OpenRead(history);
                    if(!Comparer.Equals(hash,Convert.ToHexString(SHA256.HashData(archived)))){
                        report.Issues.Add(item.Key+"：历史副本已被修改，保留原位置。");continue;
                    }
                    File.Delete(prior);
                }else File.Move(prior,history);
                metadata.Remove(item.Key);
                metadata.Remove(ScriptSourcePrefix+item.Key);
            }catch(Exception ex) when(Recoverable(ex)){
                report.Issues.Add(item.Key+"：旧分类文案保留在原位置。"+ex.Message);
                RecordGenerated(metadata,item.Key,item.Value,priorScript);
            }
        }
        foreach(var (relative, expectedHash) in previousCopies){
            if(used.Contains(relative)){
                // Keep the original ownership record when a known copy cannot be republished.
                metadata.TryAdd(CopyStatePrefix+relative,expectedHash);
                continue;
            }
            token.ThrowIfCancellationRequested();
            try{
                string prior=SafeFiles.Child(root,relative);CheckPath(root,prior);
                if(!File.Exists(prior))continue;
                using var snapshot=new FileStream(prior,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
                string hash=Convert.ToHexString(SHA256.HashData(snapshot));
                if(!Comparer.Equals(hash,expectedHash))throw new InvalidDataException("旧分类副本已被编辑，已保留。");
                string history=SafeFiles.Child(project.Root,Path.Combine("诊断","整理历史",hash,relative));
                CheckPath(project.Root,history);Directory.CreateDirectory(Path.GetDirectoryName(history)!);
                if(File.Exists(history)){
                    if(!Comparer.Equals(hash,SafeFiles.HashFile(history)))throw new InvalidDataException("历史副本已被编辑，旧副本已保留。");
                    File.Delete(prior);
                }else File.Move(prior,history);
            }catch(Exception error) when(error is ArgumentException || Recoverable(error)){
                report.Issues.Add(relative+"："+error.Message);
                metadata.TryAdd(CopyStatePrefix+relative,expectedHash);
            }
        }
        report.Dialogue=story.Count;
        io?.Phase("organize-manifest", 1);
        Generated("资源清单.jsonl",w=>{
            io?.AddItems(entries.Count);
            foreach(var e in entries){
                token.ThrowIfCancellationRequested();
                CheckRow();
                w.WriteLine(JsonSerializer.Serialize(e,DataJson.LineOptions));
                io?.Advance();
            }
        });
        if(project.Lines.Count>0)Generated(Path.Combine("文案","文案与配音.jsonl"),w=>{
            var rows = project.Lines.Where(l=>l.IsMainStoryText || l.IsSeparateStoryLayer);
            io?.AddItems(rows.Count());
            foreach(var line in rows){
                token.ThrowIfCancellationRequested();
                CheckRow();
                var refs=VoiceOutputs(line);
                var candidate=audio.GetValueOrDefault(line.VoiceCandidatePath);
                var row=new {
                    sequence=line.ScriptSequence,line.StoryRoute,line.StorySection,line.Id,line.Original,line.ScriptVariants,
                    line.PsbReference,line.Translation,line.PatchOnly,line.PatchReadings,line.PatchSuggestion,line.Speaker,
                    displaySpeaker=line.DisplaySpeaker,line.SourceScript,line.SourceLine,line.ScriptOffset,line.SourceScope,line.SourceLayer,line.VoiceStatus,
                    line.VoiceName,line.VoiceEvidence,line.VoiceCall,line.ScriptCall,line.DisplayPage,line.IndexedVoiceEntries,
                    line.ScriptVoiceCandidateId,voice=refs,candidate
                };
                w.WriteLine(JsonSerializer.Serialize(row,DataJson.LineOptions));
                io?.Advance();
            }
        });
        if(!preserveCanonicalIndexes && !ResourceGroups.WriteIndex(project))report.Issues.Add("分类索引.json 已有编辑，保留原文件。");
        Generated("整理报告.json",w=>w.Write(JsonSerializer.Serialize(report,DataJson.Options)));
        string stateTemp=state+"."+Guid.NewGuid().ToString("N")+".part";
        try{File.WriteAllText(stateTemp,JsonSerializer.Serialize(metadata,DataJson.Options));File.Move(stateTemp,state,true);}
        finally{if(File.Exists(stateTemp))File.Delete(stateTemp);}
        if(File.Exists(pendingPath))File.Delete(pendingPath);
        copyJournal?.Dispose();
        if(trackCopies)File.Delete(copyPendingPath);
        project.Document.OrganizationStatus=$"分类文件 {report.Assets:N0} 个，文案 {report.Dialogue:N0} 段" +
            (report.Issues.Count>0?$"，{report.Issues.Count} 项需核对整理报告":"");
        project.Document.OrganizerRevision=Revision;
        project.Document.AppVersion=new ProjectDocument().AppVersion;
        if (!preserveCanonicalIndexes)
        {
            ProjectTextService.RefreshStages(project);
            DataJson.Save(project.ProjectFile,project.Document);
        }
        io?.Advance();
        return report;
    }
    private static bool IsGeneratedPortrait(string? tag)=>tag is PsbResources.ModelMetadataTag or PsbResources.PreviewImageTag;

    // The caller holds the project mutation gate and has just committed the compositions.
    internal static void CopyCompositionOutputs(ProjectSession project, IReadOnlyList<CompositionOutput> outputs,
        CancellationToken token, List<string>? notes = null)
    {
        string root = Path.Combine(project.Root, Folder);
        string marker = Path.Combine(root, Marker);
        if (!File.Exists(marker) || !File.Exists(Path.Combine(root, "整理报告.json"))) return;
        try
        {
            CheckPath(project.Root, marker);
            if (File.ReadAllText(marker) != project.Document.ProjectId) throw new IOException("整理目录属于其他项目。");
            string copies = Path.Combine(root, "立绘合成");
            string sources = Path.Combine(project.Root, "合成立绘");
            var registered = ProjectExportDestination.RegisteredPaths(project.Root, project.Assets, token)
                .Where(path => SafeFiles.Within(path, copies)).ToHashSet(Comparer);
            foreach (var output in outputs)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    CheckPath(sources, output.Path);
                    string target = SafeFiles.Child(copies, FileName(Path.GetFileName(output.Path)));
                    CheckPath(project.Root, target);
                    if (registered.Contains(target)) throw new IOException("整理副本位置已登记为项目素材。");
                    using var source = File.OpenRead(output.Path);
                    if (!Comparer.Equals(ScriptAudioProof.Hash(source, token), output.Sha256))
                        throw new IOException("合成图内容已变化。");
                    SafeFiles.CopyRange(output.Path, 0, source.Length, target, token);
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
                {
                    notes?.Add(output.Name + "：整理副本未更新。" + error.Message);
                }
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            notes?.Add("立绘整理副本未更新。" + error.Message);
        }
    }

    private static string PortraitPath(DynamicPortraitMembership membership)=>Path.Combine(DynamicPortraitModels.Category,
        membership.Group,membership.RelativePath.Replace('/',Path.DirectorySeparatorChar));

    private static string ScriptSource(DialogueLine line)=>line.SourceScript.Length>0?line.SourceScript:AnonymousScript;

    private static string NormalizedScriptSource(string source)=>source.Replace('\\','/');

    private static string ScriptTextName(string source){
        if(source.EndsWith(".txt.pack",StringComparison.OrdinalIgnoreCase))source=Path.GetFileNameWithoutExtension(source);
        return Path.GetFileNameWithoutExtension(source)+".txt";
    }

    private static string DisambiguatedName(string name,string source){
        string suffix=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)))[..10];
        return Path.GetFileNameWithoutExtension(name)+"_"+suffix+Path.GetExtension(name);
    }

    private static void RecordGenerated(Dictionary<string,string> state,string relative,string hash,string? scriptSource){
        state[relative]=hash;
        string scriptKey=ScriptSourcePrefix+relative;
        if(scriptSource!=null)state[scriptKey]=scriptSource;
        else state.Remove(scriptKey);
    }

    private static HashSet<string> LegacyScriptViewNames(ProjectSession project,CancellationToken token,HashSet<string> activeSources){
        var fileNames=new HashSet<string>(Comparer);
        foreach(string script in CurrentScriptSources(project,token,activeSources)){
            token.ThrowIfCancellationRequested();
            string baseName=FileName(ScriptTextName(script));
            fileNames.Add(baseName);
            foreach(string alias in new[]{script,NormalizedScriptSource(script),script.Replace('/','\\')}.Distinct())
                fileNames.Add(DisambiguatedName(baseName,alias));
        }
        if(fileNames.Count>0)fileNames.Add(AnonymousScript+".txt");
        return fileNames;
    }

    private static HashSet<string> CurrentScriptSources(ProjectSession project,CancellationToken token,HashSet<string>? ready=null){
        bool IsReady(string source)=>ready?.Contains(NormalizedScriptSource(source))==true;
        var sources=project.Lines.Select(ScriptSource).Where(source=>!IsReady(source)).ToHashSet(Comparer);
        foreach(var asset in project.Assets){
            token.ThrowIfCancellationRequested();
            bool systemNnn=project.Document.Engine=="System-NNN" && asset.Name.EndsWith(".spt",StringComparison.OrdinalIgnoreCase);
            bool unknownNative=asset.ExternalMediaFormat==null && asset.Kind is "other" or "metadata";
            if(asset.Kind!="script" && !asset.IsLooseScenario && !systemNnn && !unknownNative)continue;
            string?[] aliases=[
                asset.Id,asset.Name,asset.OriginalName,asset.ArchiveMember,
                systemNnn?NormalizedScriptSource(asset.Package):null,
                project.Document.Engine==KineticArchive.Engine?NormalizedScriptSource(asset.Package+"/"+asset.Name):null
            ];
            var names=aliases.OfType<string>().Where(name=>name.Length>0);
            if(!names.Any(IsReady))sources.UnionWith(names);
        }
        return sources;
    }

    private static string FileName(string value){
        string name=SafeFiles.ReplaceInvalidFileNameChars(value).Trim().TrimEnd('.', ' ');
        if(name.Length==0)return "未命名";
        if(name.Length>130)name=SafeFiles.TruncateFileName(name,115)+SafeFiles.TruncateFileName(Path.GetExtension(name),12);
        return System.Text.RegularExpressions.Regex.IsMatch(name,@"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\.|$)",System.Text.RegularExpressions.RegexOptions.IgnoreCase)?"_"+name:name;
    }
    private static StreamWriter OpenCopyJournal(string path, IReadOnlyDictionary<string,string>? prior)
    {
        string staging=path+"."+Guid.NewGuid().ToString("N")+".part";
        var stream=new FileStream(staging,FileMode.CreateNew,FileAccess.Write,FileShare.Read|FileShare.Delete);
        var writer=new StreamWriter(stream,new UTF8Encoding(false));
        try
        {
            if(prior!=null)
                foreach(var (relative,sha) in prior)
                    writer.WriteLine(JsonSerializer.Serialize(new PriorCopy(relative,sha),DataJson.LineOptions));
            writer.AutoFlush=true;
            File.Move(staging,path,overwrite:true);
            return writer;
        }
        catch
        {
            try { writer.Dispose(); }
            finally { File.Delete(staging); }
            throw;
        }
    }

    internal static void CheckPath(string root,string path){
        if(!SafeFiles.Within(path,root))throw new InvalidDataException("路径超出项目范围。");
        for(string? p=Path.GetFullPath(path);p!=null;p=Path.GetDirectoryName(p)){
            try{if((File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("跳过重解析点："+p);}
            catch(FileNotFoundException){}catch(DirectoryNotFoundException){}
            if(Comparer.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),Path.TrimEndingDirectorySeparator(p)))break;
        }
    }
}

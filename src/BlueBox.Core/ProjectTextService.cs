using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

public sealed class TextParsingReport
{
    public PatchSemanticReport Semantic { get; init; } = new();
    internal IProgress<WorkProgress>? Progress {get;init;}
    internal bool EnableSemantic { get; init; } = true;
    public int PatchCandidateScripts { get; set; }
    public int SameRecordJapanese { get; set; }
    public int NamedLines { get; set; }
    public int ConfirmedNarrationLines { get; set; }
    public int UndeterminedSpeakerLines { get; set; }
    public int UnresolvedSpeakerLines { get; set; }
    public int DeclaredSpeakerLines { get; set; }
    public int VoiceCandidates { get; set; }
    public int UnresolvedReferences { get; set; }
    public List<object> Scripts { get; } = [];
    public string Mode { get; set; } = "";
    public int ScriptFiles { get; set; }
    public int ParsedScripts { get; set; }
    public int FailedScripts { get; set; }
    public int LiteralStrings { get; set; }
    public int DisplayFragments { get; set; }
    public int VoiceBindings { get; set; }
    public string State { get; set; } = "unavailable";
    public List<string> Pending { get; set; } = [];
    public List<string> Errors { get; set; } = [];
}

public static class ProjectTextService
{
    internal const string ParserUnavailableStatus = "文案解析未接入";
    public const int KagRevision=9;
    private const int NnnTextRevision=1;
    private static int? RequiredNativeScenarioRevision(string engine)=>engine switch
    {
        BurikoArchive.Engine=>2,
        "Valkyria / ODN"=>1,
        LiveMakerScripts.Engine=>1,
        UnityGame.Engine=>UnityScenario.Revision,
        StaticScenarioFiles.Renpy=>2,
        StaticScenarioFiles.Yuris=>4,
        StaticScenarioFiles.Artemis=>2,
        _ when StaticScenarioFiles.Supports(engine)=>1,
        _=>null
    };
    private static int? RequiredNativeScenarioRevision(ProjectSession project)
    {
        var engine=RequiredNativeScenarioRevision(project.Document.Engine);
        if(engine.HasValue)return engine;
        if(StaticScenarioFiles.Profile(project) is {} profile)return RequiredNativeScenarioRevision(profile);
        return LiveMakerScripts.HasCatalogScripts(project) ? 1 : null;
    }
    private static bool HasNativeScenario(string engine)=>RequiredNativeScenarioRevision(engine).HasValue;
    public static bool NeedsVoiceUpgrade(ProjectSession p)=>!p.Document.Imported && !CoExtractionProject.PreservesExternalText(p.Document) &&
        (RequiredNativeScenarioRevision(p) is int revision && p.Document.NativeScenarioRevision<revision ||
         p.Document.Engine=="System-NNN" && p.Document.NnnTextRevision<NnnTextRevision ||
         p.Document.Engine=="Kirikiri / XP3" && p.Document.KagTextRevision<KagRevision &&
         (p.Document.OrganizerRevision>0 && p.Lines.Count>0 ||
          p.Assets.Any(asset=>PsbScenario.IsScript(asset) || KirikiriSystemLanguageText.IsScript(asset))) ||
         p.Document.OrganizerRevision>0 &&
         p.Lines.Count>0 && (CanReparse(p) || p.Document.AdditionalEntrances.Count>0) &&
         p.Document.VoiceTraceRevision<CrossEntranceVoiceIndex.Revision);
    public static bool CanReparse(string engine)=>engine.StartsWith("Bruns",StringComparison.Ordinal) ||
        HasNativeScenario(engine) ||
        engine is FvpArchive.Engine or RealLiveGame.Engine or KineticArchive.Engine or "AVG32" or "CatSystem2" or "Kirikiri / XP3" or "System-NNN";
    public static bool CanReparse(ProjectSession project)=>!CoExtractionProject.PreservesExternalText(project.Document) &&
        (RequiredNativeScenarioRevision(project).HasValue || CanReparse(project.Document.Engine));

    public static TextParsingReport Run(ProjectSession project, IProgress<WorkProgress>? progress = null,
        CancellationToken token = default, bool buildVoiceIndex = true, bool enableSemantic = true)
    {
        if(project.Document.Imported)throw new InvalidOperationException("已有导入结果保持只读。");
        using var protectedWrites = SafeFiles.ProtectProjectWrites(project.Root);
        using var mutation = ProjectMutationGate.Enter(project.Root, token);
        ProjectMutationGate.VerifyCurrent(project);
        if (CoExtractionProject.PreservesExternalText(project.Document))
            throw new InvalidOperationException("项目含外部共解文案，已保留已有台词与补丁。");
        string diagnostics = SafeFiles.CheckWritePath(Path.Combine(project.Root, "诊断"));
        Directory.CreateDirectory(diagnostics);
        string lockPath = SafeFiles.CheckWritePath(Path.Combine(diagnostics, ".text.lock"));
        using var parsingLock=new FileStream(lockPath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None,1,FileOptions.DeleteOnClose);
        using var dialogue = new ScenarioText.DialogueUpdate(project, token);
        var report = new TextParsingReport
        {
            Progress = progress,
            EnableSemantic = enableSemantic && !(AppContext.TryGetSwitch("BlueBox.NoSemantic", out bool disabled) && disabled)
        };
        if (!report.EnableSemantic) report.Semantic.State = PatchSemanticReport.RulesOnlyState;
        bool nnn=project.Document.Engine=="System-NNN";
        bool liveMaker=project.Document.Engine==LiveMakerScripts.Engine || LiveMakerScripts.HasCatalogScripts(project);
        string? staticProfile=StaticScenarioFiles.Profile(project);
        bool hadNativeDialogue=(HasNativeScenario(project.Document.Engine) || nnn || liveMaker || staticProfile!=null) && project.Lines.Count>0;
        if(project.Document.Engine is RealLiveGame.Engine or KineticArchive.Engine)RealLiveScenario.Run(project,report,token);
        else if(project.Document.Engine==FvpArchive.Engine)FvpScenario.Run(project,report,token);
        else if(project.Document.Engine==BurikoArchive.Engine)
        {
            BurikoScenario.Run(project,report,token);
            if(!hadNativeDialogue || report.Errors.Count==0)
            {
                BurikoProgramImages.Collect(project,token);
                BurikoProgramAudio.Collect(project,token);
                project.Document.BurikoResourceInventorySha256=ScenarioResourceRoles.ArchiveInventoryHash(project,"bgi",token);
            }
        }
        else if(project.Document.Engine=="Valkyria / ODN")ValkyriaScenario.Run(project,report,token);
        else if(project.Document.Engine==UnityGame.Engine)UnityScenario.Run(project,report,token);
        else if(staticProfile!=null)StaticScenarioContext.Run(project,staticProfile,report,token);
        else if(project.Document.Engine.StartsWith("Bruns",StringComparison.Ordinal))
        {
            report.Mode="Bruns a3 显示命令静态片段";
            var scripts=project.Assets.Where(a=>a.Name.EndsWith(".bso",StringComparison.OrdinalIgnoreCase) || ScenarioText.HasHeader(a,project.Root,"(a3:"u8)).OrderBy(a=>a.Id,StringComparer.OrdinalIgnoreCase).ToList();
            report.ScriptFiles=scripts.Count;var fragments=new List<DialogueLine>();var literals=new List<ScriptLiteral>();
            var voiceAssets=project.Assets.Where(a=>a.Kind=="audio" && SafeFiles.Within(a.RawPath,project.Root))
                .GroupBy(a=>Path.GetFileNameWithoutExtension(a.Name),StringComparer.OrdinalIgnoreCase).Where(g=>g.Count()==1)
                .ToDictionary(g=>g.Key,g=>g.Single(),StringComparer.OrdinalIgnoreCase);
            var candidates=new List<VoiceCandidate>();
            foreach(var asset in scripts)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if(!SafeFiles.Within(asset.RawPath,project.Root)||new FileInfo(asset.RawPath).Length>4*1024*1024)
                        throw new InvalidDataException("BSO 路径或文件大小超出支持范围。");
                    if(SafeFiles.HashFile(asset.RawPath)!=asset.Sha256)throw new IOException("原始脚本已被修改，已保留。");
                    var raw=File.ReadAllBytes(asset.RawPath);
                    var parsed=BrunsScriptReader.Read(raw,asset.Id,token);
                    candidates.AddRange(BrunsVoiceCandidates.Match(raw,parsed,voiceAssets));
                    literals.AddRange(parsed.Literals);fragments.AddRange(parsed.Fragments);report.ParsedScripts++;
                }
                catch(Exception ex) when(ex is IOException or InvalidDataException or NotSupportedException or ArgumentException)
                {report.FailedScripts++;report.Errors.Add(asset.Id+"："+ex.Message);}
                progress?.Report(new(){Stage="提取脚本文案",Message=asset.Name,Current=report.ParsedScripts+report.FailedScripts,Total=scripts.Count});
            }
            report.LiteralStrings=literals.Count;report.DisplayFragments=fragments.Count;
            if(report.ParsedScripts>0)
            {
                var folder=SafeFiles.CheckWritePath(Path.Combine(project.Root,"文本"));Directory.CreateDirectory(folder);
                try
                {
                    var canonical=string.Join("\n",fragments.Select(l=>JsonSerializer.Serialize(l,DataJson.LineOptions)))+"\n";
                    var legacyReadable=string.Join("\n\n",fragments.Select(l=>"["+l.SourceScript+":"+l.SourceLine+"]\n"+l.Original));
                    ScenarioText.CleanBruns(fragments);
                    BrunsVoiceCandidates.Apply(project,candidates,fragments);
                    ScenarioText.SaveParsed(project,fragments,report,token,canonical);
                    report.DisplayFragments=fragments.Count;
                    SafeFiles.WriteNew(Path.Combine(folder,"Bruns_全部字符串.jsonl"),Encoding.UTF8.GetBytes(
                        string.Join("\n",literals.Select(l=>JsonSerializer.Serialize(l,DataJson.LineOptions)))+"\n"));
                    var readable=string.Join("\n\n",fragments.Select(l=>"["+l.SourceScript+":"+l.SourceLine+"] "+l.Speaker+"\n"+l.Original+
                        (l.VoiceName.Length>0?"\n"+l.VoiceLabel+"　"+l.VoiceName:"")));
                    var readablePath=SafeFiles.CheckWritePath(Path.Combine(folder,"Bruns_可读文案.txt"));
                    var encoding=new UTF8Encoding(true);
                    if(File.Exists(readablePath) && File.ReadAllText(readablePath)==legacyReadable){
                        SafeFiles.WriteReplacement(readablePath, stream =>
                        {
                            using var writer = new StreamWriter(stream, encoding, leaveOpen: true);
                            writer.Write(readable);
                        });
                    }else SafeFiles.WriteNew(readablePath,encoding.GetPreamble().Concat(encoding.GetBytes(readable)).ToArray());
                }
                catch(IOException ex){report.Errors.Add("文案导出已有不同内容，已保留用户文件："+ex.Message);}
                project.Document.StringCount=literals.Count;project.Document.DialogueCount=project.Lines.Count;
                project.Document.VoiceLinks=project.Lines.Count(l=>l.VoicePaths.Count>0);
                report.State="partial";
            }
            DataJson.Save(Path.Combine(project.Root,"诊断",BrunsVoiceCandidates.ReportName),candidates);
            BrunsVoiceCandidates.Apply(project,candidates);
            project.Document.VoiceCandidateCount=project.Lines.Count(l=>l.VoiceCandidatePath.Length>0);
            report.VoiceBindings=project.Lines.Count(l=>l.VoicePaths.Count>0);
            report.Scripts.AddRange(project.Lines.GroupBy(l=>l.SourceScript).Select(g=>(object)new{script=g.Key,lines=g.Count(),named=g.Count(l=>l.Speaker.Length>0),direct=g.Count(l=>l.VoicePaths.Count>0),candidates=g.Count(l=>l.VoiceCandidatePath.Length>0)}));
            report.Pending=["尚未恢复全部分支和字符串拼接顺序","角色取自显示串的姓名标记。编号调用保留为候选配音，直接文件引用单列。"];
            project.Document.TextSupport=report.State;project.Document.VoiceSupport=project.Document.VoiceCandidateCount+report.VoiceBindings>0?"partial":"unavailable";
            project.Document.TextStatus=report.ParsedScripts>0?project.Lines.Count.ToString("N0")+" 段脚本文案（静态片段）":"尚无已解析文案";
            project.Document.Notes.RemoveAll(n=>n.StartsWith("BSO 文件外层已还原",StringComparison.Ordinal)||n.StartsWith("Bruns 文案：",StringComparison.Ordinal));
            project.Document.Notes.Add("Bruns 文案："+project.Document.TextStatus+$"；{project.Document.VoiceCandidateCount} 条候选可试听。");
        }
        else if(nnn)NnnScenario.Run(project,report,token);
        else if(liveMaker)LiveMakerScripts.Run(project,report,token);
        else if(project.Document.Engine=="Kirikiri / XP3")KagScript.Run(project,report,progress,token);
        else if(project.Document.Engine=="AVG32")ScenarioText.Avg(project,report,progress,token);
        else if(project.Document.Engine.StartsWith("Softpal",StringComparison.Ordinal))
        {
            report.Mode="Softpal 局部静态脚本";report.LiteralStrings=project.Document.StringCount;
            report.DisplayFragments=project.Lines.Count;report.VoiceBindings=project.Lines.Count(l=>l.VoicePaths.Count>0);
            report.State=project.Lines.Count>0?"partial":"unavailable";
            report.Pending=["动态调用和完整剧情控制流按诊断报告核对"];
            project.Document.TextSupport=report.State;project.Document.VoiceSupport=report.VoiceBindings>0?"partial":"unavailable";
            project.Document.TextStatus=project.Lines.Count.ToString("N0")+" 条静态文案，"+report.VoiceBindings.ToString("N0")+" 条语音引用";
        }
        else if(project.Document.Engine=="CatSystem2")
        {
            report.Mode="CatScene 显示、姓名和 pcm 播放命令";var lines=new List<DialogueLine>();
            var oldLines=new List<DialogueLine>();bool upgrading=project.Document.DialogueHash.Length==0 && File.Exists(Path.Combine(project.Root,"文本","台词与原语音.jsonl"));
            var audio=project.Assets.Where(a=>a.Kind=="audio"&&SafeFiles.Within(a.RawPath,project.Root)).ToLookup(a=>Path.GetFileNameWithoutExtension(a.Name),StringComparer.OrdinalIgnoreCase);
            foreach(var asset in project.Assets.Where(a=>a.Name.EndsWith(".cst",StringComparison.OrdinalIgnoreCase)||ScenarioText.HasHeader(a,project.Root,"CatScene"u8))){
                token.ThrowIfCancellationRequested();report.ScriptFiles++;
                try{
                    if(!SafeFiles.Within(asset.RawPath,project.Root)||SafeFiles.HashFile(asset.RawPath)!=asset.Sha256)throw new IOException("脚本哈希不符");
                    lines.AddRange(NativeArchives.CatText(asset,audio));if(upgrading)oldLines.AddRange(NativeArchives.CatText(asset));report.ParsedScripts++;
                }
                catch(Exception e) when(e is IOException or InvalidDataException or ArgumentException){report.FailedScripts++;report.Errors.Add(asset.Id+" "+e.Message);}
            }
            if(lines.Count>0){
                try{ScenarioText.SaveParsed(project,lines,report,token,upgrading?ScenarioText.Serialize(oldLines):null);}catch(IOException ex){report.Errors.Add(ex.Message);}
            }
            report.VoiceBindings=project.Lines.Count(l=>l.VoicePaths.Count>0);
            report.UnresolvedReferences=lines.Count(l=>l.VoiceStatus is "missing-reference" or "ambiguous-reference");
            project.Document.VoiceSupport=report.VoiceBindings>0?"partial":"unavailable";
            report.Pending=["读取静态显示、姓名和相邻 pcm 文件引用；动态控制流未展开。"];
            report.DisplayFragments=lines.Count; report.State=lines.Count>0?"partial":"unavailable";
            project.Document.TextSupport=report.State;project.Document.TextStatus=$"{lines.Count:N0} 段 CatScene 静态文案";
        }
        else {report.Mode="未接入的脚本配置";project.Document.TextSupport="unavailable";project.Document.VoiceSupport="unavailable";project.Document.TextStatus=ParserUnavailableStatus;}
        if(!hadNativeDialogue || report.Errors.Count==0)GameEntrances.MergeText(project,report,token);
        var saveVoiceSummary = buildVoiceIndex && (report.Errors.Count == 0 ||
            (project.Document.Engine == BurikoArchive.Engine && report.ParsedScripts > 0 && !hadNativeDialogue))
            ? CrossEntranceVoiceIndex.Run(project, report, token) : null;
        AppendTranslationStatus(project);
        if(report.Semantic.Suggestions>0)project.Document.TextStatus+=$"，{report.Semantic.Suggestions:N0} 条汉化台词有待核原句建议";
        report.SameRecordJapanese=project.Lines.Count(l=>l.PsbReference!=null || l.PatchReadings?.Any(p=>p.PsbReference!=null)==true);
        if(report.SameRecordJapanese>0)project.Document.TextStatus+=$"，{report.SameRecordJapanese:N0} 句附同条日文检索或朗读稿";
        if(report.PatchCandidateScripts>0)project.Document.TextStatus+=$"，{report.PatchCandidateScripts:N0} 份脚本的汉化对应待核对";
        report.NamedLines=project.Lines.Count(l=>l.Speaker.Length>0);report.VoiceCandidates=project.Lines.Count(l=>l.VoiceCandidatePath.Length>0);
        if(project.Document.Engine is UnityGame.Engine or StaticScenarioFiles.Renpy or "Kirikiri / XP3" || staticProfile == StaticScenarioFiles.Musica)
        {
            var story = project.Lines.Where(line => line.IsStoryText && !line.PatchOnly).ToArray();
            report.NamedLines = story.Count(line => line.Speaker.Length > 0);
            report.UndeterminedSpeakerLines = story.Count(line => line.Kind != "choice" && string.IsNullOrWhiteSpace(line.Speaker)
                && line.SpeakerBindingStatus is not ("narrator" or "conflict" or "unresolved" or "missing"));
            report.ConfirmedNarrationLines = story.Count(line => line.SpeakerBindingStatus == "narrator");
            report.UnresolvedSpeakerLines = story.Count(line => line.SpeakerBindingStatus is "conflict" or "unresolved" or "missing");
            report.DeclaredSpeakerLines = story.Count(line => line.SpeakerBindingStatus == "unresolved" && line.DeclaredSpeaker is { Length: > 0 });
            int resolved = story.Count(line => line.SpeakerBindingStatus == "named" ||
                project.Document.Engine == "Kirikiri / XP3" && line.SpeakerBindingStatus == null && line.Speaker.Length > 0);
            if (report.UndeterminedSpeakerLines > 0)
                project.Document.TextStatus += $"，{report.UndeterminedSpeakerLines:N0} 条说话人暂无可判定证据";
            if(resolved + report.ConfirmedNarrationLines + report.UnresolvedSpeakerLines > 0)
                project.Document.TextStatus += $"，{resolved:N0} 条绑定说话人，{report.ConfirmedNarrationLines:N0} 条确认旁白，{report.UnresolvedSpeakerLines:N0} 条说话人待核";
            if (report.DeclaredSpeakerLines > 0)
                project.Document.TextStatus += $"（其中 {report.DeclaredSpeakerLines:N0} 条有声明名）";
        }
        bool finishedLooseMigration = staticProfile == null || !StaticScenarioFiles.NeedsOwnedSources(staticProfile) ||
            project.Document.StaticScenarioLooseCollected;
        if(RequiredNativeScenarioRevision(project) is int revision && report.Errors.Count==0 && finishedLooseMigration)
            project.Document.NativeScenarioRevision=revision;
        if(nnn && report.Errors.Count==0)project.Document.NnnTextRevision=NnnTextRevision;
        RefreshStages(project);
        token.ThrowIfCancellationRequested();
        saveVoiceSummary?.Invoke();
        if (project.Document.MountedDisc is { } disc)
        {
            report.Errors = report.Errors.Select(disc.Clean).ToList();
            report.Pending = report.Pending.Select(disc.Clean).ToList();
        }
        DataJson.Save(Path.Combine(diagnostics,"文案解析报告.json"),report);
        // Keep cancellation outside the dialogue and manifest commit.
        dialogue.Commit(() => DataJson.Save(project.ProjectFile,project.Document));
        return report;
    }

    private static void AppendTranslationStatus(ProjectSession project)
    {
        var document=project.Document;
        var verified=project.Lines.Where(line=>line.PatchReadings is {Count:>0})
            .SelectMany(line=>line.PatchReadings!.Where(reading=>ProjectOrganizer.VerifiedPair(document,line,reading))
                .Select(reading=>(Line:line,Reading:reading))).ToArray();
        int embeddedPairs=verified.Where(pair=>EmbeddedMultilingualText.IsEmbeddedReading(pair.Reading))
            .Select(pair=>pair.Line).Distinct().Count();
        int patchPairs=project.Lines.Count(line=>!line.PatchOnly && line.PatchReadings?.Any(ChinesePatchText.IsExternalReading)==true);
        if(embeddedPairs>0)document.TextStatus+=$"，{embeddedPairs:N0} 段附内嵌多语译文";
        if(document.Engine!=UnityGame.Engine && patchPairs>0 && !document.TextStatus.Contains("附补丁文本") &&
            !document.TextStatus.Contains("附汉化补丁对照"))
            document.TextStatus+=document.Engine==StaticScenarioFiles.Renpy
                ? $"，{patchPairs:N0} 段附译文" : $"，{patchPairs:N0} 段附汉化补丁对照";
        if(document.Engine=="Kirikiri / XP3")
        {
            int pending=project.Lines.Count(ChinesePatchText.IsExternalPatchOnly);
            if(pending>0)document.TextStatus+=$"，{pending:N0} 段补丁原句待核对";
        }
        var languages=verified.Select(pair=>EmbeddedMultilingualText.CanonicalLanguageBucket(pair.Reading.Language))
            .OfType<string>().Distinct(StringComparer.Ordinal).OrderBy(EmbeddedMultilingualText.LanguagePriority)
            .Select(EmbeddedMultilingualText.LanguageDisplayName).ToArray();
        if(languages.Length>0)document.TextStatus+="，已核验译文语种为"+string.Join("、",languages);
    }

    internal static (bool Embedded, bool External) TranslationSources(ProjectSession project)
    {
        bool embedded=false,external=project.Document.PatchDistributions is {Count:>0};
        bool nativeLocalization=ProjectOrganizer.UsesNativeLocalization(project.Document);
        foreach(var line in project.Lines)
        {
            external |= line.PsbReference!=null;
            foreach(var reading in line.PatchReadings??[])
            {
                external |= reading.PsbReference!=null;
                if(string.IsNullOrWhiteSpace(reading.Text))continue;
                if(EmbeddedMultilingualText.IsEmbeddedReading(reading))embedded=true;
                else if(!nativeLocalization || reading.Location=="外部共解")external=true;
            }
            if(embedded && external)break;
        }
        return (embedded,external);
    }

    public static void RefreshStages(ProjectSession project)
    {
        project.Document.AssetCount=project.Assets.Count;
        project.Document.DialogueCount=project.Lines.Count;
        (project.Document.HasEmbeddedTranslations,project.Document.HasExternalPatchTranslations)=TranslationSources(project);
        project.Document.VoiceLinks=project.Lines.Count(l=>l.VoicePaths.Count>0);
        project.Document.IndexedVoiceLinks=project.Lines.Count(l=>l.IndexedVoiceEntries.Count>0);
        if(project.Document.TextSupport=="unknown"&&project.Lines.Count>0)project.Document.TextSupport="partial";
        if(project.Document.VoiceSupport=="unknown"&&project.Document.VoiceLinks>0)project.Document.VoiceSupport="partial";
        bool pendingNwk=project.Document.VoiceLinks==0 && project.Assets.Any(a=>a.State=="NWK 音轨已转 WAV");
        if(pendingNwk)project.Document.VoiceSupport="pending-verification";
        else if(project.Document.VoiceSupport=="pending-verification")project.Document.VoiceSupport=project.Document.VoiceLinks>0?"partial":"unknown";
        var images=project.Assets.Count(a=>a.Kind=="image");var ready=project.Assets.Count(a=>a.Kind=="image"&&a.CanPreview);
        var audio=project.Assets.Count(a=>a.Kind=="audio");
        int videos=project.Assets.Count(a=>a.Kind=="video");
        int mp4=project.Assets.Count(a=>a.Kind=="video" && a.VideoMp4.Length>0 && a.CanPreview);
        var packageStage=PackageCoverage.ResourceStage(project);
        bool incomplete=project.Document.PackageCoverage.Any(p=>!p.Temporary && p.Incomplete);
        if(project.Document.MissingDependencies>0){
            packageStage.Description+=$"；另有 {project.Document.MissingDependencies} 个脚本引用缺少可用资源，见诊断/脚本资源依赖.json";
            if(packageStage.State=="available")packageStage.State="partial";
        }
        int indexOnly=project.Lines.Count(l=>l.IndexedVoiceEntries.Count>0 && l.VoicePaths.Count==0);
        project.Document.CompletionStages=[
            packageStage,
            new(){Name="图片",State=images==0?(incomplete?"unknown":"not-found"):ready==images&&!incomplete?"available":"partial",Description=ready.ToString("N0")+" / "+images.ToString("N0")+" 个可预览格式文件"},
            new(){Name="音频",State=audio>0?(incomplete?"partial":"available"):(incomplete?"unknown":"not-found"),Description=audio.ToString("N0")+" 个已导出音频文件"},
            new(){Name="视频",State=videos==0?(incomplete?"unknown":"not-found"):mp4==0?"unavailable":mp4<videos?"partial":"available",
                Description=$"{mp4:N0} / {videos:N0} 个视频已有可播放的 MP4"},
            new(){Name="文案",State=project.Document.TextSupport,Description=TextLabel(project.Document)},
            new(){Name="语音对应",State=project.Document.VoiceSupport,Description=indexOnly>0?$"{indexOnly:N0} 条目录对应待解码，{project.Document.VoiceLinks:N0} 条可播放":project.Document.VoiceLinks>0?
                project.Document.VoiceLinks.ToString("N0")+" 条可播放" :project.Document.VoiceCandidateCount>0?$"{project.Document.VoiceCandidateCount} 条推定候选待试听":project.Document.KagSayDisabled?"本版脚本配音开关关闭，未发现逐句调用。音效和背景音乐见诊断/场景音频索引.html。":pendingNwk?"逐句对应待验证，已导出的 NWK 语音可单独试听":"尚无已确认关联，不代表没有语音"}
        ];
    }
    public static string TextLabel(ProjectDocument document)=>document.TextStatus.Length>0?document.TextStatus:
        document.DialogueCount>0?document.DialogueCount.ToString("N0")+" 条已有文案（范围待核对）":"尚无已解析文案";
    public static string Summary(ProjectDocument document)=>(document.MissingDependencies>0?$"{document.MissingDependencies} 个脚本引用缺少可用资源 · ":"")+"文案："+TextLabel(document)+" · 语音对应："+(document.IndexedVoiceLinks>0?$"{document.IndexedVoiceLinks:N0} 条目录对应 · {document.VoiceLinks:N0} 条可播放":document.VoiceLinks>0?document.VoiceLinks.ToString("N0")+" 条引用":document.VoiceCandidateCount>0?$"{document.VoiceCandidateCount:N0} 条候选待试听" :document.KagSayDisabled?"本版脚本配音开关关闭":document.VoiceSupport=="pending-verification"?"待验证":"未解析");
}

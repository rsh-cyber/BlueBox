using System.IO;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCIntakeTests
{
    // Pinned acceptance fixture. Neither hashes nor paths are ever sent by the MCP client.
    private static readonly Dictionary<string, string> Archives = new()
    {
        ["data"] = "BD6CD740E508EF6B1310AFF303F85E4371E2B657C767E95A9758A33A867C5179",
        ["patch"] = "4A567E122CC14D8E6720D5FB02D7C0CB2BFC18C76A3E64679E4888D002EC2303",
        ["evimage"] = "9C6611EA99BDEE9925CCCB6782A9D9403CE30C9EAA3415CC3525E2AFC8E12C1F",
        ["scn"] = "9C0EC9E1360A284C0035102B7211E124EC4FF43D1A5A93D5F4C01AEAA5BAB8D0",
        ["unencrypted"] = "1BDF9CD12D46DA1A72E0B0C9396716A0582EE071F7DDE8A6C4D4FD9D7DCEACFE",
        ["voice"] = "A27F2CEDD730CAD55D4122F8CB2A76C4767B777F8B492C73502348A57E4F6255"
    };

    static partial void Controlled(string root, Action<string, Action> test)
    {
        string? source = Environment.GetEnvironmentVariable("BLUEBOX_TEST_C03_ANGELS_JP");
        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_C07_ALLOW_REAL") != "1" ||
            string.IsNullOrWhiteSpace(source) || !Directory.Exists(source))
        {
            Console.WriteLine("SKIP TASK-086 controlled samples (requires BLUEBOX_TEST_C07_ALLOW_REAL=1 and Angels JP)");
            return;
        }
        string? stella = Environment.GetEnvironmentVariable("BLUEBOX_TEST_TASK067_REAL");
        if (!string.IsNullOrWhiteSpace(stella) && Directory.Exists(stella))
            test("TASK-086 Stella keeps ordinary route without any worker", () =>
            {
                var report = KirikiriEditionInventory.Inspect(stella);
                string stage = Path.Combine(root, "stella-stage");
                using var host = new CoWorkerHost(Worker, stage);
                var binding = new CoTaskBinding("scan","control","","",report.ResolvedRoot,0,"control","",stage,
                    new(){["scn"]=Path.Combine(report.ResolvedRoot,"scn.xp3")},["mock-inspect"],new(TimeSpan.FromMinutes(1),1,1,1,1));
                var prepared = CoHxPlan.Prepare(binding, report, default, out var error);
                DataJson.Save(Path.Combine(root,"control.json"),new { report.EditionId,report.RecommendedRoute,
                    packages=report.Packages.Length,host.ActualProcessStartCount,host.ProfileRegistrationCount,host.ProfileInitializations });
                Require(error==null && prepared.HxPlan==null && report.RecommendedRoute=="normal-readonly" &&
                    report.Packages.Length==11 && report.Packages.All(p=>p.Stage=="official-profile-matched") &&
                    host.ActualProcessStartCount==0 && !Directory.Exists(stage),"Unexpected special route.");
            });
        else Console.WriteLine("SKIP TASK-086 Stella (sample unavailable)");
        test("TASK-086 one grant, protected script and voice sample, CG, create, append and rollback",
            () => Angels(root,source));
    }

    private static void Angels(string root,string source)
    {
        var before=TopicCIsolationTests.ReadProfiles();
        Require(before is {Packages:0,Mappings:0} && TopicCIsolationTests.WorkerIds().Length==0,"Isolation baseline.");
        var report=KirikiriEditionInventory.Inspect(source);
        var paths=Archives.Keys.ToDictionary(id=>id,id=>Path.Combine(report.ResolvedRoot,id+".xp3"));
        Require(report.EditionId=="DCDAC6A2D2D9AE91B16EEF842824622D" &&
            paths.All(kv=>SafeFiles.HashFile(kv.Value)==Archives[kv.Key]),"Unexpected sample.");
        string work=SafeFiles.Child(root,"angels-"+Guid.NewGuid().ToString("N"));
        AgentPaths.KeepDisjoint(report.ResolvedRoot,work);
        string stage=Path.Combine(work,"stage");
        string output=Path.Combine(work,"project");
        string portable=Path.Combine(work,"portable");
        int registered=0;
        var library=new UserSettingsStore(UserSettingsStore.GetDefaultPath(portable));
        var binding=CoHxPlan.Prepare(new("scan",Guid.NewGuid().ToString("N"),"",output,report.ResolvedRoot,0,
            "task086","",stage,paths,["mock-inspect"],new(TimeSpan.FromMinutes(45),32,4L<<30,2048,1))
        {
            CommitBridge=new(portable,p=>{ library.Register(p); registered++; })
        },report,default,out var diagnostic);
        Require(binding.HxPlan is {Packages.Length:6,
            BootstrapSha256:"236966CECBE545A115C6DBB60AE569104204ACE2433E0F507FA6091809CD8EE5",
            SourceSha256:"FF58C3677A7C7D586475032A9B4F248C6079D373C81F9BD4DFB0850FB75B2BF7"} &&
            !Directory.Exists(work),"Unknown acceptance plan: "+diagnostic);
        void Save(string name,object value)=>DataJson.Save(Path.Combine(root,name+".json"),value);
        try
        {
            Directory.CreateDirectory(portable);
            using var worker=new CoWorkerHost(Worker,stage);
            Require(worker.AvailabilityError==null && !File.Exists(Path.Combine(stage,"drip_program.json")),
                worker.AvailabilityError??"Unclean stage.");
            using var task=new CoTaskPolicy(binding,worker);
            Require(task.Decide(true,[..paths.Keys],Tools,CoWritePolicy.CreateProject,true,[CoHxPlan.Component]),
                "Card approval failed.");
            worker.SetProfileConsent(true);
            CoTaskReply Apply(CoTaskCommand cmd)
            {
                var response=Send(task,cmd);
                var frame=JsonSerializer.SerializeToUtf8Bytes(CoTaskWire.BoundHistory(response),CoTaskWire.Json);
                Save(cmd.CallId??"finish",new {response.Code,response.Step,response.Task?.Counters,response.Task?.HxCommit,
                    frameBytes=frame.Length,worker.ActualProcessStartCount,worker.ProfileInitializations,
                    worker.ProfileRegistrationCount,worker.IsolationMode,worker.LastDerivation});
                Require(frame.Length<CoTaskWire.ReplyBytes && response.Ok,
                    $"Controlled {cmd.CallId??cmd.Action} failed: {response.Code}.");
                return response;
            }
            // The pipeline is package scoped. Never submit edition-wide extraction for this sample.
            var pipeline=Apply(new("invoke",task.TaskId,"script-pipeline","scn",CoHxPlan.Pipeline,
                VoicePackageId:"voice",MaxVoices:16));
            var voices=pipeline.Step!.HxPipeline!.VoiceExtraction!.Packages.Single();
            Save("voice-lookup",new {voices.OuterEntryCount,voices.AuthenticatedRecords,voices.MappedCount,
                voices.VoiceMatchCount,voices.ExtractedCount,voices.NameSources,voices.MagicCounts,voices.VoiceMatches});
            var patch=Apply(new("invoke",task.TaskId,"translated","unencrypted",CoHxPlan.Extract,Scope:"package"));
            foreach (var (package,index) in new[]{("data",121),("data",134),("patch",8),("patch",273),("evimage",1)})
                Apply(new("invoke",task.TaskId,$"{package}-{index}",package,CoHxPlan.Extract,
                    Scope:"member",MemberIndex:index));
            worker.SetProfileConsent(false);
            var image=Apply(new("invoke",task.TaskId,"event",ToolId:CoHxPlan.Compose,Scope:"single",
                ContainerPath:"ev101a.pimg",DiffName:"ev101ae",ExportLayers:true,
                CgListPath:"cglist.csv",DiffMapPath:"imagediffmap.csv"));
            var auditStep=Apply(new("invoke",task.TaskId,"script-audit",ToolId:CoHxPlan.Audit));
            CoHxTarget[] targets=paths.Select(kv=>new CoHxTarget(kv.Key,kv.Value,Archives[kv.Key],kv.Key+".xp3")).ToArray();
            var batch=((ICoPipelineExecutor)worker).CommitBatch(task.TaskId,report.EditionId,targets,default);
            var audit=batch.Audit!;
            var summary=audit.Summary;
            var png=batch.Images.Single(i=>i.Kind=="composed");
            var proof=PsbPimgComposer.Reopen(SafeFiles.Child(stage,png.RelativePath),1920,1080);
            Save("image",new {png,proof,rawLayers=batch.Images.Count(i=>i.Kind=="layers")});
            // The host binds every proven track. VoiceLinks counts bound rows, not individual tracks.
            var multipleReferences=audit.Lines.Count(line=>line.VoicePaths.Count>1);
            var matched=audit.Lines.Where(line=>line.VoicePaths.Count>0).Select(line=>new
                {line.SourceScript,line.SourceScope,line.ScriptOffset,line.SourceLine,line.VoicePaths,line.VoiceStatus}).ToArray();
            var locations=audit.Lines.Count(line=>line.SourceLine>0 && line.SourceScope.Length>0 &&
                line.ScriptOffset>=0 && line.SourceScript.Length>0);
            Save("scripts",new {summary,locations,bySource=audit.Scripts.Where(s=>s.Format=="psb-scenario")});
            Save("voices",new {audit.Audio,matched,multipleReferences,summary.VoiceReferences,summary.VerifiedPlayable,
                summary.EffectCandidate,summary.DynamicCall,summary.AmbiguousReference,
                summary.MissingReference,summary.AudioDecodeFailed,summary.VerifiedAudioFiles});
            var first=Apply(new("finish",task.TaskId));
            var repeated=Send(task,new("finish",task.TaskId));
            var receipt=first.Task!.HxCommit!;
            var header=ProjectRepository.ReadLibraryHeader(output);
            bool indexed=library.Read().Recent is [var item] && item.ProjectId==header.ProjectId;
            Save("create",new {receipt,indexed,registered,first.Task.Counters,repeatSame=receipt==repeated.Task?.HxCommit});
            Require(receipt is { Status:"completed", Written:true,Registered:true,Diagnosed:true,PreflightPassed:true } &&
                receipt.Dialogue==locations && receipt.VoiceLinks==matched.Length && repeated.Ok &&
                first.Task.Counters==repeated.Task!.Counters && receipt==repeated.Task.HxCommit &&
                first.Task.Counters is {UserDecisionCount:1,ExtraConsentPromptCount:0,WriteCount:1,RegisterCount:1} &&
                registered==1 && indexed && header.ProjectId==receipt.ProjectId,"Create/diagnose or registration failed.");
            TopicCIntakeCommitTests.PatchAndRollback(binding,batch,portable,root);
            var after=TopicCIsolationTests.ReadProfiles();
            var remaining=TopicCIsolationTests.WorkerIds();
            int parts=Directory.GetFiles(work,"*.part",SearchOption.AllDirectories).Length;
            int unchanged=batch.Members.Count(m=>SafeFiles.HashFile(SafeFiles.Child(stage,"extract/"+m.RelativePath))==m.Sha256);
            Save("real",new {report.EditionId,before,after,remaining,parts,unchanged,members=batch.Members.Length,
                worker.ActualProcessStartCount,worker.WorkerSha256,worker.ProfileInitializations,worker.ProfileRegistrationCount,
                worker.IsolationMode,worker.LastDerivation,first.Task.Counters,first.Task.BytesLeft,first.Task.FilesLeft,
                receipt,registered,indexed,summary,locations,voiceSample=voices.VoiceMatchCount,rawLayers=batch.Images.Length-1,
                cg=proof,patchAndRollback=true});
            Require(before==after && remaining.Length==0 && parts==0 && unchanged==batch.Members.Length &&
                worker.IsolationMode=="appcontainer-zero-cap" && worker.ActualProcessStartCount==1 &&
                worker.ProfileInitializations==1 && worker.ProfileRegistrationCount==1,"Isolation or input drift.");
            Require(pipeline.Step.HxExtract is {ExtractedCount:118,FailedCount:0} &&
                patch.Step?.HxExtract is {ExtractedCount:252,FailedCount:0} && summary is
                    {MainDialogueCount:>0,ExternalDialogueCount:>0,ChoiceCount:>0,NamedLineCount:>0,SpeakerCount:>0} &&
                new[]{"scn.xp3","unencrypted.xp3"}.All(a=>summary.ScriptArchives.Any(s=>s.Archive==a &&
                    s.Scripts==118 && s.Body>0 && s.Named>0 && s.VoiceReferences>0)) &&
                locations==audit.Lines.Length && locations==auditStep.Step?.HxScriptVoice?.LocatedLines &&
                summary.ExternalComparison is { ChangedTextPairs: > 0 } && summary.SkippedRows==0,"Script coverage incomplete.");
            Require(voices is { ProtectedCount:51247, ExtractedCount:16, FailedCount:0,VoiceMatchCount:16 } &&
                voices.NameSources.GetValueOrDefault("candidate-hash")==16 && summary.VerifiedAudioFiles==16 &&
                summary.FailedAudioFiles==0 && matched.Length>0 && audit.Audio.All(a=>a.Samples>0) &&
                voices.VoiceMatches.All(hit=>hit.DomainHash==Xp3HxNameResolver.DomainHash(hit.Domain,hit.Salt) &&
                    hit.FileHash==Xp3HxNameResolver.FileHash(hit.Domain==""?hit.Name:Path.GetFileName(hit.Name),hit.Salt)),
                "Voice proof incomplete.");
            Require(image.Step?.HxCompose is {ComposedCount:1,ExportedLayerCount:16} && png.CatalogTag=="ev101ae" &&
                proof==png.Proof && proof.OpaquePixels==2073600 && png.StackLayerNames.SequenceEqual(["Aa","Ae"]),
                "CG proof incomplete.");
        }
        finally
        {
            if(Directory.Exists(work))
            {
                AgentPaths.CheckProjectTree(SafeFiles.CheckProjectPath(root,work),default);
                Directory.Delete(work,recursive:true);
            }
        }
        Require(!Directory.Exists(work),"Unexpected real output.");
    }
}

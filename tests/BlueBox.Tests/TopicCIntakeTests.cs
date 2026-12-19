using System.IO;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCIntakeTests
{
    private static string Worker => Environment.GetEnvironmentVariable("BLUEBOX_COWORKER_DIR")
        ?? Path.Combine(AppContext.BaseDirectory, "tools", "co-worker");
    private static readonly string[] Tools = [CoHxPlan.Extract, CoHxPlan.Compose, CoHxPlan.Audit, CoHxPlan.Pipeline];
    private static CoTaskReply Send(CoTaskPolicy task, CoTaskCommand command) =>
        task.HandleAsync(command).GetAwaiter().GetResult();

    internal static void Run(string root, Action<string, Action> test)
    {
        Directory.CreateDirectory(root);
        var before = TopicCCompatTests.LibraryState();
        TopicCIntakeAuditTests.Run(root, test);
        PartialPipelineTests(root, test);
        HostClockTests(root, test);
        VoicePageTests(root, test);
        TopicCIntakeCommitTests.Run(root, test);
        RecoveryTests(root, test);
        test("TASK-086 bounded voice lookup checks both hashes, whitelist, paths and ambiguity", Names);
        test("TASK-086 signed command and response frame stays strict and compact", Contract);
        test("TASK-086 pipeline composes, selects spoken audio and registers exactly once on retry",
            () => Pipeline(Path.Combine(root,"pipeline"), false));
        test("TASK-086 stage-only interrupted writer debits once, resumes with step actions and no prompt",
            () => Pipeline(Path.Combine(root,"resume"), true));
        Controlled(root, test);
        test("TASK-086 global settings and local library unchanged", () =>
            Require(before.SequenceEqual(TopicCCompatTests.LibraryState()), "Global library changed."));
    }

    static partial void Controlled(string root, Action<string, Action> test);

    private static void Names()
    {
        static CoHxMemberIdentity Entry(int i, string file, string domain, string salt) =>
            new("edition","sound.xp3","sha",i,"stored",0,0,Xp3HxNameResolver.DomainHash(domain,salt),
                Xp3HxNameResolver.FileHash(file,salt),"00000001");
        CoHxMemberIdentity[] entries =
        [
            Entry(1,"a.wav","","xp3hnp"), Entry(2,"b.opus","voice",""),
            Entry(3,"sound/c.ogg","","xp3hnp"), Entry(4,"d.flac","se/","xp3hnp"),
            Entry(5,"a.wav","private","xp3hnp"), Entry(6,"not_called.ogg","",""),
            Entry(7,"../unsafe.ogg","",""), Entry(8,"a.wav","voice","xp3hnp")
        ];
        var resolver = new Xp3HxNameResolver();
        var hits = resolver.MatchVoiceIndex(entries, ["a","b","c","d","../unsafe"], 16, default);
        Require(hits.Length == 5 && hits.All(h =>
            resolver.Resolve(entries[h.Index-1],true,"unknown").RelativePath == h.Name) &&
            hits.Select(h => h.Name).Order().SequenceEqual(new[]{"a.wav","voice/a.wav","voice/b.opus","sound/c.ogg","se/d.flac"}.Order()) &&
            resolver.MatchVoiceIndex(entries, ["a"], 1, default).Length == 0 &&
            resolver.Resolve(entries[4],true,"WAV").NameSource == "anonymous", "Voice matches not exact.");
    }

    private static void Contract()
    {
        var audit = new CoTaskCommand("invoke","task","audit", ToolId:CoHxPlan.Audit, VoicePackageId:"sound",MaxVoices:16);
        var pipe = audit with { ToolId=CoHxPlan.Pipeline, PackageId="scripts", MaxImages=1 };
        CoTaskCommand[] invalid = [audit with { PackageId="scripts" }, audit with { VoicePackageId="../sound" },
            audit with { MaxScripts=0 },audit with { MaxVoices=10001 },audit with { CandidateNames=["evil.ogg"] },
            audit with { Scope="edition" },pipe with { VoicePackageId="scripts" },pipe with { DiffMapPath="../table.csv" },
            pipe with { ContainerPath="outside" }, pipe with { Limit=1 },pipe with { Action="finish" },
            audit with { ToolId=CoHxPlan.Extract, Scope="package",PackageId="data" }];
        Require(audit.ValidExtractionOptions() && pipe.ValidExtractionOptions() && invalid.All(c=>!c.ValidExtractionOptions()),
            "Unexpected wire fields accepted.");
        try
        {
            JsonSerializer.Deserialize<CoTaskCommand>("""{"action":"invoke","toolId":"run-pipeline","command":"exec"}""", CoTaskWire.Json);
            throw new Exception("Unexpected wire property accepted.");
        }
        catch (JsonException) { }
    }

    private static void Pipeline(string root, bool interrupt, bool managed = false)
    {
        string source = Directory.CreateDirectory(Path.Combine(root,"source")).FullName;
        string portable = Directory.CreateDirectory(Path.Combine(root,"portable")).FullName;
        string stage = Directory.CreateDirectory(managed
            ? Path.Combine(portable, "Data", "co-tasks", Guid.NewGuid().ToString("N"))
            : Path.Combine(root, "stage")).FullName;
        string project = Path.Combine(root,"output");
        string component = Path.Combine(source,"holder.exe");
        File.WriteAllText(component,"offline placeholder");
        File.WriteAllBytes(Path.Combine(stage,"drip_program.json"), TopicCDripTests.CreateJson());
        var paths = new Dictionary<string,string>
        {
            ["story"] = Path.Combine(source,"scn.xp3"), ["audio"] = Path.Combine(source,"voice.xp3")
        };
        Task067Xp3ModernTests.WriteCoPackedPlain(paths["story"],
            ("story.ks","[speaker name=案内][voice storage=track]台詞[p]\n旁白[p]"u8.ToArray()),
            ("event.pimg",TopicCComposePlanTests.Fixture("csv-stack")),
            ("imagediffmap.csv","e,event,seton,detail:face:base\na,event,seton,off:base"u8.ToArray()),
            ("compiled.psb",PsbScenarioTests.ScenarioFixture(2)));
        Task067Xp3ModernTests.WriteCoHx(paths["audio"], Task030PatchTests.Wave(), 0, "valid-0",
            Xp3HxNameResolver.DomainHash("voice/","xp3hnp"),Xp3HxNameResolver.FileHash("track.wav","xp3hnp"));
        int registered=0;
        var binding = new CoTaskBinding("scan",Guid.NewGuid().ToString("N"),"", project,source,0,"task086","",
            stage,paths,Tools,new(TimeSpan.FromMinutes(4),32,64L<<20,64,2))
        {
            Components=new(){[CoHxPlan.Component]=component},
            CheckpointRoot=managed ? portable : null,
            HxPlan=new(new string('A',32),new string('B',64),SafeFiles.HashFile(component),[.. paths.Keys]),
            CommitBridge=new(portable, _ => { if (++registered==1) throw new IOException("Temporary registration error"); })
        };
        Action? cancel=null;
        int writes=0;
        using var worker = new CoWorkerHost(Worker,stage)
            { CompositionLimits=new(Writing:()=>{if(interrupt && ++writes==1)cancel!();}) };
        using var task = new CoTaskPolicy(binding,worker);
        cancel=()=>task.CancelStep("pipeline");
        var policy=interrupt?CoWritePolicy.StageOnly:CoWritePolicy.CreateProject;
        Require(!task.Decide(true,[..paths.Keys],Tools,CoWritePolicy.StageOnly,true,[CoHxPlan.Component]) &&
            !task.Decide(true,[..paths.Keys],[CoHxPlan.Pipeline],policy,false,[CoHxPlan.Component]) &&
            task.Decide(true,[..paths.Keys],Tools,policy,!interrupt,[CoHxPlan.Component]),"Card selection failure.");
        var command = new CoTaskCommand("invoke",task.TaskId,"pipeline","story",CoHxPlan.Pipeline,
            MaxImages:1,VoicePackageId:"audio",MaxVoices:1);
        Require(Send(task,command with {CallId="foreign",VoicePackageId="other"}).Code=="out-of-scope" &&
            Send(task,command with {CallId="denied"}).Code=="profile-consent-required" &&
            Send(task,new("invoke",task.TaskId,"native-denied","audio",CoHxPlan.Extract,Scope:"package")).Code==
                "profile-consent-required" && worker.ActualProcessStartCount==0,"Consent bypass.");
        worker.SetProfileConsent(true);
        var result=Send(task,command);
        CoTaskReply verified=result;
        if(interrupt)
        {
            Require(result.Step is {State:CoStepState.Cancelled,HxPipeline.FilesWritten:4} &&
                task.Snapshot().FilesLeft==60,"Interrupted debit failed: "+result.Code);
            var resumed=Send(task,new("invoke",task.TaskId,"extract","story",CoHxPlan.Extract,Scope:"package"));
            Require(resumed.Step?.HxExtract is { ExtractedCount:0,SkippedExistingCount:4 } &&
                Send(task,new("invoke",task.TaskId,"compose",ToolId:CoHxPlan.Compose,Scope:"staged",MaxImages:1)).Ok,
                "Cannot resume extraction or composition.");
            verified=Send(task,new("invoke",task.TaskId,"audit",ToolId:CoHxPlan.Audit,VoicePackageId:"audio",MaxVoices:1));
        }
        Require(verified.Ok && verified.Step?.HxScriptVoice is { MainDialogueCount:5,VerifiedAudioFiles:1,VerifiedPlayable:1 } &&
            task.Snapshot().FilesLeft==58,"Audit or quota failed: "+JsonSerializer.Serialize(verified.Step,CoTaskWire.Json));
        var condensed=CoTaskWire.BoundHistory(verified,2);
        var wire=JsonSerializer.SerializeToUtf8Bytes(condensed,CoTaskWire.Json);
        Require(condensed.Task!.HasCondensedHistory && condensed.Task.Steps.All(s=>s.HxPipeline==null && s.HxScriptVoice==null)
            && condensed.Step?.HxScriptVoice!=null && wire.Length<CoTaskWire.ReplyBytes &&
            !System.Text.Encoding.UTF8.GetString(wire).Contains("OutputRoot",StringComparison.OrdinalIgnoreCase) &&
            JsonSerializer.SerializeToUtf8Bytes(JsonSerializer.Deserialize<CoTaskReply>(wire,CoTaskWire.Json),CoTaskWire.Json)
                .SequenceEqual(wire),"Bad signed summary.");
        if (managed)
            Require(CoStageRecovery.Restore(portable, stage, project, false, _ => registered++, default) is
                { Written: false, Status: "verification-failed" } && !Directory.Exists(project) && registered == 0,
                "Recovery bypassed a still active writer.");
        var activeBatch = ((ICoPipelineExecutor)worker).HostStage;
        var first=Send(task,new("finish",task.TaskId));
        if (!interrupt)
            Require(ReferenceEquals(activeBatch, ((ICoPipelineExecutor)worker).HostStage),
                "Live registration retry lost its batch.");
        if (managed && !interrupt)
            Require(CoStageRecovery.Inspect(portable, stage) is { Published: true, Registered: false },
                "Published stage lost its pending registration receipt.");
        if(!interrupt)
            Require(!first.Ok && first.Code=="registration-pending" && first.Task is
                { Counters.WriteCount:1,HxCommit: {Written:true,Registered:false,Diagnosed:true} } &&
                Send(task,command with {CallId="after"}).Code=="registration-pending","First commit: "+first.Code);
        var done=Send(task,new("finish",task.TaskId));
        var repeated=Send(task,new("finish",task.TaskId));
        Require(activeBatch != null && !ReferenceEquals(activeBatch, ((ICoPipelineExecutor)worker).HostStage),
            "Terminal task retained its script, voice or image caches.");
        Require(done.Ok && repeated.Ok && done.Task!.Counters==repeated.Task!.Counters &&
            done.Task.HxCommit==repeated.Task.HxCommit && worker.ActualProcessStartCount==0 &&
            done.Task.Counters is {UserDecisionCount:1,ExtraConsentPromptCount:0} &&
            (interrupt ? !Directory.Exists(project) && registered==0 && done.Task.Counters.WriteCount==0 :
                registered==2 && done.Task.Counters is { WriteCount:1, RegisterCount:1 } &&
                done.Task.HxCommit is { Written:true,Registered:true,Dialogue:5,VoiceLinks:1 } &&
                done.Task.HxCommit.ProjectId==first.Task!.HxCommit!.ProjectId),"Duplicate commit or worker.");
        DataJson.Save(Path.Combine(root,"workflow.json"),new { result.Step,verified=verified.Step,
            first.Code, done.Task!.HxCommit,done.Task.Counters,worker.ActualProcessStartCount });
        if (managed && !interrupt)
            Require(CoStageRecovery.Inspect(portable, stage) is { Published: true, Protected: false, Registered: true },
                "Registration did not finalize the durable publication receipt.");
        if (!interrupt) PatchCard(binding, done.Task.HxCommit!, portable, root);
    }

    private static void PatchCard(CoTaskBinding created, CoHxCommitSummary previous, string portable, string root)
    {
        string package = Path.Combine(created.SourceRoot,"supplement.xp3");
        Task067Xp3ModernTests.WriteCoPackedPlain(package, ("more.ks", "追加台詞[p]"u8.ToArray()),
            ("readme.txt", "fixture"u8.ToArray()));
        var binding = created with
        {
            TargetKind = "project", ProjectId = previous.ProjectId, ProjectRoot = created.PlannedOutputRoot,
            CheckpointRoot = null,
            PlannedOutputRoot = "", Packages = new(){["more"]=package}, StagingRoot = Path.Combine(root,"patch"),
            CommitBridge = new(portable), HxPlan = created.HxPlan! with { Packages = ["more"] }
        };
        using var worker = new CoWorkerHost(Worker,binding.StagingRoot);
        using var task = new CoTaskPolicy(binding,worker);
        Require(task.Decide(true,["more"],Tools,CoWritePolicy.PatchProject,false,[CoHxPlan.Component]), "Patch card refused.");
        worker.SetProfileConsent(true);
        var prepare = Send(task,new("invoke",task.TaskId,"patch-step","more",CoHxPlan.Pipeline));
        var apply = Send(task,new("finish",task.TaskId));
        var retry = Send(task,new("finish",task.TaskId));
        Require(prepare.Ok && apply.Ok && retry.Ok && apply.Task?.HxCommit is
            {AddedDialogue:1,PreflightPassed:true,SnapshotId.Length:32,Written:true,Registered:false} &&
            retry.Task!.HxCommit==apply.Task.HxCommit && retry.Task.Counters.WriteCount==1 &&
            worker.ActualProcessStartCount==0, "Card patch failed: "+prepare.Code+"/"+apply.Code);
        var restored = CoExtractionPatchService.Rollback(binding.ProjectRoot,apply.Task!.HxCommit!.SnapshotId,portable);
        Require(restored.Project.Lines.Count==previous.Dialogue && restored.Project.Assets.Count==previous.Assets,
            "Policy patch rollback incomplete.");
    }
}

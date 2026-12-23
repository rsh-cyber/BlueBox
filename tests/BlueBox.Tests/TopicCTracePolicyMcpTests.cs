using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using BlueBox.Core;
using BlueBox.Desktop;
using Microsoft.Win32;

internal static class TopicCTracePolicyMcpTests
{
    private const string Trace = CoTraceContract.Action, Component = CoTraceContract.Component;
    private static readonly CoTraceLimits Caps = new(TimeoutMs:5000,MaxEvents:1024,MaxReportBytes:120000);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static T Done<T>(Task<T> task) => task.WaitAsync(Wait).GetAwaiter().GetResult();
    private static CoTaskCommand Invoke(CoTaskPolicy task, string id = "trace1", int? ms = null, int? events = null) =>
        new("invoke",task.TaskId,id,ToolId:Trace,TraceTimeoutMs:ms,TraceMaxEvents:events);
    private static bool Grant(CoTaskPolicy task, params string[] packages) =>
        task.Decide(true,packages,[Trace],CoWritePolicy.StageOnly,false,[Component]);
    private static CoTaskReply Send(CoTaskPolicy task, CoTaskCommand command) => Done(task.HandleAsync(command));
    private static CoTraceReport Report() => new("exited",10,new("sample.exe","0123456789ab","x64",0),
        [],[],[],new(null,0,0,0,0),[]);

    private sealed class Probe : ICoTaskExecutor, ICoTraceExecutor
    {
        internal int Starts, Active, Peak;
        internal CoTraceLimits? Last;
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<CoTaskOutput> ExecuteAsync(CoTaskCommand command,CancellationToken token) =>
            throw new InvalidOperationException("legacy dispatch");
        public async Task<CoTaskOutput> ExecuteTraceAsync(string id, CoTracePlan plan, CoTraceLimits limits, CancellationToken token)
        {
            Last = limits;
            Interlocked.Increment(ref Starts);
            Peak = Math.Max(Peak,Interlocked.Increment(ref Active));
            try
            {
                if (id == "hold")
                {
                    Started.TrySetResult();
                    await Release.Task.WaitAsync(Wait,token).ConfigureAwait(false);
                }
                return new CoTaskOutput(id != "fail",0,0,Trace,FailureCode:id == "fail" ? "trace-target-failed" : null)
                {
                    TraceReport = id == "absent" ? null : Report() with { StopReason = id == "fail" ? "exception" : "exited" }
                };
            }
            finally { Interlocked.Decrement(ref Active); }
        }
    }

    internal static void Run(string root, Action<string,Action> test)
    {
        string NewDir() => Directory.CreateDirectory(Path.Combine(root,Guid.NewGuid().ToString("N")[..10])).FullName;
        var ancestor = new DirectoryInfo(root);
        while (ancestor.Name != "artifacts") ancestor = ancestor.Parent ?? throw new InvalidDataException("artifacts required");
        string images = Environment.GetEnvironmentVariable("BLUEBOX_COTRACE_DIR") ?? Path.Combine(ancestor.FullName,"co-trace");
        string fixtures = Environment.GetEnvironmentVariable("BLUEBOX_COTRACE_FIXTURE_DIR") ?? Path.Combine(images,"fixtures");
        string missing = Path.Combine(root,"missing");
        var payload = Enumerable.Range(0,8192).Select(i => (byte)(42 + 7*i + i/256)).ToArray();
        CoTaskBinding Binding(bool packages = false, string mode = "normal")
        {
            string source = NewDir();
            const string name = "CoTraceFixture.x64.exe";
            string exe = Path.Combine(source,name);
            File.Copy(Path.Combine(fixtures,name),exe);
            File.Copy(Path.Combine(Environment.SystemDirectory,"version.dll"),Path.Combine(source,"fixture_module.x64.dll"));
            File.WriteAllText(Path.Combine(source,"mode.txt"),mode);
            string sample = Path.Combine(source,"sample.pak");
            File.WriteAllBytes(sample,payload);
            File.WriteAllBytes(Path.Combine(source,"mapped.pak"),payload);
            return new("scan","planned","",Path.Combine(root,"unpublished"),source,0,"test","",NewDir(),
                packages ? new() { ["pkg"] = sample } : new(), [Trace],new(TimeSpan.FromMinutes(2),8,1000,9,2))
            {
                TracePlan = CoTracePlanBuilder.Build(source), TraceLimits = Caps, Components = new() { [Component] = exe }
            };
        }

        var binding = Binding();
        CoTaskPolicy Approved(Probe? probe = null, CoTaskBinding? custom = null)
        {
            var task = new CoTaskPolicy(custom ?? binding,probe ?? new Probe());
            Require(Grant(task),"trace grant");
            return task;
        }
        test("Trace policy / wire rejects foreign options before action-specific returns", () =>
        {
            foreach (string action in new[]{"request","status","result","cancel","finish","invoke"})
            foreach (string? tool in new string?[]{null,"mock-inspect",CoHxPlan.Action,CoHxPlan.Extract,CoHxPlan.Compose,
                CoHxPlan.Audit,CoHxPlan.Pipeline,Trace,CoEmuContract.Action})
            {
                if (action == "invoke" && tool == Trace) continue;
                var cmd = new CoTaskCommand(action,ToolId:tool);
                Require(!(cmd with { TraceMaxEvents = 16 }).ValidExtractionOptions() &&
                    !(cmd with { TraceTimeoutMs = 500 }).ValidExtractionOptions(),"foreign trace fields");
            }
        });
        test("Trace policy / command ranges and entire Hx field set", () =>
        {
            var cmd = new CoTaskCommand("invoke",ToolId:Trace);
            Require(cmd.ValidExtractionOptions() &&
                (cmd with { TraceTimeoutMs=500, TraceMaxEvents=16 }).ValidExtractionOptions() &&
                (cmd with { TraceTimeoutMs=15000, TraceMaxEvents=8192 }).ValidExtractionOptions(),"bounds");
            foreach (var p in typeof(CoTaskCommand).GetProperties().Where(p => p.Name is not
                ("Action" or "TaskId" or "CallId" or "ToolId" or "TraceTimeoutMs" or "TraceMaxEvents")))
            {
                var invalid = cmd with { };
                p.SetValue(invalid,p.PropertyType == typeof(string) ? "x" : p.PropertyType == typeof(string[]) ?
                    new[]{"x"} : p.PropertyType == typeof(bool?) ? false : p.PropertyType == typeof(CoEmuRequestSpec) ?
                    new CoEmuRequestSpec("sample.exe", [new(1,"cdecl",[])]) : 1);
                Require(!invalid.ValidExtractionOptions(),"unexpected option " + p.Name);
            }
        });
        test("Trace policy / invalid plan, component, empty legacy scope and attempt ceilings", () =>
        {
            var plan = binding.TracePlan!;
            foreach (var invalid in new[]
            {
                binding with { TracePlan=null }, binding with { Tools=["mock-inspect"] },
                binding with { MaxTraceAttempts=0 }, binding with { MaxTraceAttempts=11 },
                binding with { TraceLimits=Caps with { MaxEvents=1 } },
                binding with { Components=new(){[Component]=binding.SourceRoot} },
                binding with { TracePlan=plan with { SourceRoot=NewDir() } },
                binding with { TracePlan=plan with { Files=[] } },
                binding with { TracePlan=plan with { ExecutableSha256=new string('f',64) } }
            })
            {
                try { using var unexpected = new CoTaskPolicy(invalid,new Probe()); }
                catch (ArgumentException) { continue; }
                throw new InvalidOperationException("bad binding accepted");
            }
        });
        test("Trace policy / no mixed grants, component substitution, writes, registration or tier", () =>
        {
            var mix = Binding(true) with { Tools=[Trace,CoHxPlan.Action,"mock-inspect"] };
            using var task = new CoTaskPolicy(mix,new Probe());
            using var wrong = new CoTaskPolicy(binding);
            Require(!Grant(wrong) && !Grant(task,"unknown") &&
                !task.Decide(true,[],[Trace,CoHxPlan.Action],CoWritePolicy.StageOnly,false,[Component]) &&
                !task.Decide(true,[],[Trace,"mock-inspect"],CoWritePolicy.StageOnly,false,[Component]) &&
                !task.Decide(true,["pkg"],["mock-inspect"],CoWritePolicy.StageOnly,false,[Component]) &&
                !task.Decide(true,[],["mock-inspect"],CoWritePolicy.StageOnly,false) &&
                !task.Decide(true,[],[Trace],CoWritePolicy.StageOnly,false) &&
                !task.Decide(true,[],[Trace],CoWritePolicy.CreateProject,false,[Component]) &&
                !task.Decide(true,[],[Trace],CoWritePolicy.StageOnly,true,[Component]) &&
                !task.Decide(true,[],[Trace],CoWritePolicy.StageOnly,false,[Component],1) &&
                !task.Decide(true,[],[Trace],CoWritePolicy.StageOnly,false,[Component],null,0) &&
                !Grant(task,"pkg") && Grant(task) && task.Snapshot() is { EffectiveMode:"trace-only", CanCommit:false,Packages:[] },"scope");
        });
        test("Trace policy / frozen plan, empty packages, private snapshot and digest", () =>
        {
            var original = Binding();
            using var task = new CoTaskPolicy(original,new Probe());
            original.TracePlan!.Files[0] = original.TracePlan.Files[1];
            Require(Grant(task) && task.BindingDigest?.Length == 64 && task.AuthorizedBinding?.TracePlan != null,"freeze");
            var copy = task.AuthorizedBinding!.TracePlan!;
            copy.Files[0] = copy.Files[1];
            Require(task.AuthorizedBinding!.TracePlan!.Files[0].Kind == "executable","snapshot alias");
            var snapshot = task.Snapshot();
            string json = JsonSerializer.Serialize(snapshot,CoTaskWire.Json);
            Require(snapshot is { EffectiveMode:"trace-only", CanCommit:false,Packages:[],MissingRequirements.Length:1 } &&
                !json.Contains("tracePlan") && !json.Contains("SourceRoot",StringComparison.OrdinalIgnoreCase) &&
                !json.Contains("CoTraceFixture"),"private plan");
        });
        test("Trace policy / trace-only history and no publication on finish", () =>
        {
            string state = NewDir();
            using var task = new CoTaskPolicy(binding,new Probe());
            task.TrackDesktop(state);
            Require(Grant(task),"history grant");
            string history = File.ReadAllText(Path.Combine(state,"Data",CoTaskHistory.FileName));
            Require(history.Contains("\"trace-only\"") && !history.Contains("simulation-only"),"mode");
            Require(Send(task,Invoke(task)).Ok,"invoke");
            var final = Send(task,new("finish",task.TaskId));
            Require(final is { Ok:true,EffectiveMode:"trace-only",CanCommit:false,MissingRequirements:[],
                Task.State:CoTaskState.Completed,Task.HxCommit:null,Task.PublicationState:"unpublished" } &&
                !Directory.Exists(binding.PlannedOutputRoot),"finish");
        });
        test("Trace policy / default limits allow complete native timeout range without expanding sample budget", () =>
        {
            var defaults = new CoTraceLimits();
            Require(defaults.TimeoutMs == 15000 && defaults.MaxSampleBytes == (2L << 30), "Default caps.");
            var probe = new Probe();
            using var task = Approved(probe, binding with { TraceLimits = defaults });
            Require(Send(task, Invoke(task, "minimum", 500)).Ok && probe.Last == (defaults with { TimeoutMs = 500 }),
                "Minimum valid timeout not accepted.");
            Require(Send(task, Invoke(task, "maximum", 15000)).Ok && probe.Last == defaults,
                "Maximum valid timeout not accepted.");
        });
        test("Trace policy / desktop caps and unauthorized grants skip without spending attempts", () =>
        {
            using var task = Approved();
            foreach (var cmd in new[]{Invoke(task,"ms",5001),Invoke(task,"events",events:1025)})
                Require(Send(task,cmd) is { Code:"out-of-scope",Step.State:CoStepState.Skipped,Task.AttemptsLeft:8 },"cap");
            for (int i = 0; i < 5; i++) Require(Send(task,Invoke(task,"ok"+i)).Ok,"skips charged");
            using var mock = new CoTaskPolicy(Binding(true) with { Tools=[Trace,"mock-inspect"] },new Probe());
            Require(mock.Decide(true,["pkg"],["mock-inspect"],CoWritePolicy.StageOnly,false) &&
                Send(mock,Invoke(mock)) is { Code:"out-of-scope",Task.AttemptsLeft:8 },"mock escalation");
        });
        test("Trace policy / narrowed limits, idempotence, conflicts and zero reservation", () =>
        {
            var probe = new Probe();
            using var task = Approved(probe);
            var cmd = Invoke(task,"step",1200,128);
            Require(Send(task,cmd).Ok && Send(task,cmd).Ok && probe.Starts == 1 &&
                probe.Last == (Caps with { TimeoutMs=1200, MaxEvents=128 }) &&
                Send(task,cmd with { TraceTimeoutMs=1300 }).Code == "call-id-conflict" &&
                Send(task,cmd with { TraceMaxEvents=64 }).Code == "call-id-conflict" &&
                task.Snapshot() is { AttemptsLeft:7,BytesLeft:1000,FilesLeft:9 },"digest or quota");
        });
        test("Trace policy / both trace and global attempt limits invalidate", () =>
        {
            foreach (int allowed in new[]{1,5})
            {
                var probe = new Probe();
                using var task = Approved(probe,binding with { Budget=binding.Budget with { MaxAttempts=allowed == 1 ? 1 : 8 } });
                for (int i=0; i<allowed; i++) Require(Send(task,Invoke(task,"call"+i)).Ok,"early rejection");
                Require(Send(task,Invoke(task,"last")) is { Code:"budget-exhausted",Task.State:CoTaskState.Invalidated } &&
                    probe.Starts == allowed,"excess attempts");
            }
        });
        test("Trace policy / concurrency two queues behind one trace slot", () =>
        {
            var probe = new Probe();
            using var task = Approved(probe);
            var first = task.HandleAsync(Invoke(task,"hold"));
            probe.Started.Task.WaitAsync(Wait).GetAwaiter().GetResult();
            var second = task.HandleAsync(Invoke(task,"second"));
            try
            {
                Require(!second.Wait(100) && task.Snapshot().Steps[1].State == CoStepState.Queued && probe.Starts == 1,"queue");
                Require(Send(task,new("finish",task.TaskId)).Code == "task-busy","early finish");
            }
            finally { probe.Release.TrySetResult(); }
            Require(Done(first).Ok && Done(second).Ok && probe.Peak == 1,"non-serial");
        });
        test("Trace policy / cancellation returns the slot without a legacy limit", () =>
        {
            var probe = new Probe();
            using var task = Approved(probe);
            var running = task.HandleAsync(Invoke(task,"hold"));
            probe.Started.Task.WaitAsync(Wait).GetAwaiter().GetResult();
            Require(task.CancelStep("hold") && Done(running).Step?.State == CoStepState.Cancelled &&
                Send(task,Invoke(task,"retry")).Ok && task.Snapshot() is { FilesLeft:9,BytesLeft:1000 },"cancel");
        });
        test("Trace policy / failure diagnostics survive result and missing report fails closed", () =>
        {
            using var task = Approved();
            Require(Send(task,Invoke(task,"fail")) is { Ok:false,Code:"trace-target-failed",Step.TraceReport.StopReason:"exception" } &&
                Send(task,new("result",task.TaskId,"fail")).Step?.TraceReport != null &&
                Send(task,Invoke(task,"absent")) is { Ok:false,Code:"execution-failed" },"lost failure or fabricated success");
        });
        test("Trace policy / grant validates every sample before accepting", () =>
        {
            var local = Binding();
            using var task = new CoTaskPolicy(local,new Probe());
            File.Delete(Path.Combine(local.SourceRoot,"mapped.pak"));
            Require(!Grant(task) && task.BindingDigest == null,"missing sample");
        });
        test("Trace policy / grant rejects same size and timestamp sample rewrite before approval", () =>
        {
            var local = Binding();
            using var task = new CoTaskPolicy(local,new Probe());
            string path = Path.Combine(local.SourceRoot,"sample.pak");
            var time = File.GetLastWriteTimeUtc(path);
            using (var stream = File.OpenWrite(path)) stream.WriteByte(23);
            File.SetLastWriteTimeUtc(path,time);
            Require(File.GetLastWriteTimeUtc(path) == time &&
                !Grant(task) && task.BindingDigest == null &&
                task.Snapshot().State == CoTaskState.PendingDecision,"rewritten sample must not be granted");
        });
        foreach (bool final in new[]{false,true})
            test("Trace policy / same size and timestamp rewrite at " + (final ? "finish" : "invoke"), () =>
            {
                var local = Binding();
                using var task = Approved(custom:local);
                string path = Path.Combine(local.SourceRoot,"sample.pak");
                var time = File.GetLastWriteTimeUtc(path);
                using (var stream = File.OpenWrite(path)) stream.WriteByte(17);
                File.SetLastWriteTimeUtc(path,time);
                Require(File.GetLastWriteTimeUtc(path) == time &&
                    Send(task,final ? new("finish",task.TaskId) : Invoke(task)) is
                    { Code:"input-changed",Task.State:CoTaskState.Invalidated },"changed input");
            });
        test("Trace wire / strict round trip, HMAC and unknown fields", () =>
        {
            using var task = Approved();
            var cmd = Invoke(task,"signed",1600,96);
            var result = Send(task,cmd);
            var request = new CoRequest(Environment.ProcessId,Guid.NewGuid().ToString("N"),cmd);
            Verify(request);
            Verify(result);
            var parsed = JsonSerializer.SerializeToNode(cmd,CoTaskWire.Json)!;
            parsed["sourceRoot"] = "ignored";
            try { parsed.Deserialize<CoTaskCommand>(CoTaskWire.Json); }
            catch (JsonException) { return; }
            throw new InvalidOperationException("unknown wire field accepted");

            static void Verify<T>(T body)
            {
                var key = RandomNumberGenerator.GetBytes(16);
                var challenge = RandomNumberGenerator.GetBytes(32);
                var endpoint = new CoEndpoint("fixture",Environment.ProcessId);
                var envelope = new CoEnvelope<T>(body,CoTaskWire.Sign(key,endpoint,challenge,body));
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(envelope,CoTaskWire.Json);
                var copy = JsonSerializer.Deserialize<CoEnvelope<T>>(bytes,CoTaskWire.Json)!;
                Require(CryptographicOperations.FixedTimeEquals(copy.Proof,CoTaskWire.Sign(key,endpoint,challenge,copy.Body)),"HMAC mismatch");
                challenge[0] ^= 1;
                Require(!CryptographicOperations.FixedTimeEquals(copy.Proof,CoTaskWire.Sign(key,endpoint,challenge,copy.Body)),"challenge mismatch");
            }
        });
        test("Trace wire / long status condensed without stripping requested step", () =>
        {
            using var task = Approved();
            var report = Report() with
            {
                ArchiveReads = Enumerable.Range(0,16).Select(i => new CoTraceArchiveRead($"p{i}",20000,24,1536,
                    Enumerable.Range(0,24).Select(j => new CoTraceReadCluster(j,512*j,512*j+64,1,64,"random-entries",
                        "file",new string('x',90),new string('A',32))).ToArray())).ToArray()
            };
            Require(report.ToUtf8().Length is > 85000 and <= 131072,"report fixture");
            var steps = Enumerable.Range(0,3).Select(i => new CoStepSnapshot("step"+i,"",Trace,CoStepState.Completed,null)
                { TraceReport=report }).ToArray();
            var status = new CoTaskReply(true,"active",task.Snapshot() with { Steps=steps });
            // Exercise the production frame algorithm with a smaller transport ceiling.
            const int cap = 180000;
            var brief = CoTaskWire.BoundHistory(status,cap);
            var detail = CoTaskWire.BoundHistory(status with { Step=steps[0] },cap);
            Require(brief.Task!.HasCondensedHistory && brief.Task.Steps[0].TraceReport == null &&
                brief.Task.Steps[^1].TraceReport != null && detail.Task!.HasCondensedHistory &&
                detail.Step!.TraceReport == report && status.Task!.Steps.All(s => s.TraceReport != null) &&
                JsonSerializer.SerializeToUtf8Bytes(detail,CoTaskWire.Json).Length < cap,"condensation");
        });

        test("Trace host / invalid and relaxed overrides rejected in all six dimensions", () =>
        {
            using var host = new CoTraceHost(images,NewDir(),Caps);
            host.SetProfileConsent(true);
            var plan = binding.TracePlan!;
            Require(Done(host.RunAsync(plan,Caps with { MaxEvents=1 })).Code == "invalid-request","invalid");
            foreach (var change in new[]{Caps with { TimeoutMs=5001 },Caps with { MemoryLimitMb=513 },
                Caps with { MaxEvents=1025 },Caps with { MaxSampleBytes=Caps.MaxSampleBytes+1 },
                Caps with { MaxReportBytes=Caps.MaxReportBytes+1 },Caps with { FreeDiskFloor=Caps.FreeDiskFloor-1 }})
                Require(Done(host.RunAsync(plan,change)).Code == "out-of-scope","override");
            Require(host.Limits == Caps && Done(host.RunAsync(plan,Caps with { MaxEvents=16 })).Report?.StopReason == "max-events"
                && Done(host.RunAsync(plan)).Report?.StopReason == "exited","shared limits");
        });
        test("Trace host / missing trace executable is independent of worker", () =>
        {
            string worker = Environment.GetEnvironmentVariable("BLUEBOX_COWORKER_DIR") ?? Path.Combine(ancestor.FullName,"co-worker");
            using var host = new CoWorkerHost(worker,NewDir(),traceDir:missing);
            Require(host.AvailabilityError == null && host.TraceAvailabilityError == "trace-unavailable","coupled availability");
            CoTaskOutput Run() => Done(host.ExecuteTraceAsync("one",binding.TracePlan!,Caps,default));
            Require(Run().FailureCode == "profile-consent-required","missing consent");
            host.SetProfileConsent(true);
            Require(Run().FailureCode == "trace-unavailable","missing binary");
            host.Dispose();
            Require(Run().FailureCode == "cancelled","disposed");
        });
        test("Trace host / missing worker, initial grant, revoke live target and queue", () =>
        {
            var local = Binding(mode:"hang");
            using var host = new CoWorkerHost(missing,local.StagingRoot,allowCoWorkerAppContainerProfile:true,traceDir:images);
            Require(host.AvailabilityError == "worker-missing" && host.TraceAvailabilityError == null,"worker-dependent");
            Task<CoTaskOutput> Run(string id) => host.ExecuteTraceAsync(id,local.TracePlan!,Caps,default);
            var running = Run("one");
            Require(SpinWait.SpinUntil(() => Running("CoTraceFixture.x64"),3000),"target absent");
            var queued = Run("two");
            var timer = Stopwatch.StartNew();
            host.SetProfileConsent(false);
            Require(Done(running).FailureCode == "cancelled" && Done(queued).FailureCode == "cancelled" &&
                timer.ElapsedMilliseconds < 3000 && Done(Run("three")).FailureCode == "profile-consent-required","revocation");
            Clean(local.StagingRoot);
        });
        McpCases(test,NewDir(),Binding(),images,missing,payload);
        test("Trace / no live target, tracer, profiles or leases", () => Clean(root));
    }
    private static (int Packages, int Registered) Profiles()
    {
        const string key = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppContainer\Mappings";
        using var mappings = Registry.CurrentUser.OpenSubKey(key);
        int count = 0;
        foreach (var id in mappings?.GetSubKeyNames() ?? [])
        {
            using var sub = mappings!.OpenSubKey(id);
            if (sub?.GetValue("Moniker") is string name && name.StartsWith(CoTraceStep.Prefix,StringComparison.OrdinalIgnoreCase)) count++;
        }
        string packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Packages");
        return (Directory.EnumerateDirectories(packages,CoTraceStep.Prefix + "*").Count(),count);
    }

    private static bool Running(string name)
    {
        var processes = Process.GetProcessesByName(name);
        try { return processes.Any(p => !p.HasExited); }
        finally { foreach (var p in processes) p.Dispose(); }
    }

    private static void Clean(string root)
    {
        Require(SpinWait.SpinUntil(() => !Running("CoTraceFixture.x64") && !Running("BlueBox.CoTrace.x64"),2000),"live process");
        Require(Profiles() == (0,0),"profile residue");
        Require(!Directory.EnumerateFileSystemEntries(root,".trace-*",SearchOption.AllDirectories).Any() &&
            !Directory.EnumerateDirectories(root,"*-sample",SearchOption.AllDirectories).Any(),"step residue");
    }

    private static void McpCases(Action<string,Action> test, string work, CoTaskBinding binding,
        string images, string missing, byte[] payload)
    {
        string portable = Path.Combine(work,"portable");
        var path = Task032WorkspaceTests.CopyCli(portable);
        using var worker = new CoWorkerHost(missing,binding.StagingRoot,allowCoWorkerAppContainerProfile:true,
            traceDir:images,traceLimits:Caps);
        using var task = new CoTaskPolicy(binding,worker);
        using var broker = new CoTaskBroker(portable,task);
        using var client = new Task031McpClient(work,executable:path,prefix:["--receipts",Path.Combine(work,"receipts")]);
        client.Initialize();
        var list = client.Request("tools/list").GetProperty("result").GetProperty("tools");
        const string invoke = "bluebox_co_invoke";
        JsonElement Tool(string name) => list.EnumerateArray().Single(x => x.GetProperty("name").GetString() == name);
        JsonElement Input() => Tool(invoke).GetProperty("inputSchema");
        string taskId = task.TaskId;
        test("Trace MCP / 39 tools, 6 co tools and no new co entry", () =>
        {
            var names = list.EnumerateArray().Select(i => i.GetProperty("name").GetString()!).ToArray();
            Require(names.Length == 39 && names.ToHashSet().SetEquals(Task031McpClient.ToolNames) &&
                names.Count(s => s.StartsWith("bluebox_co_",StringComparison.Ordinal)) == 6,"catalog drift");
        });
        test("Trace MCP / input enum, optional package exclusion, limit exclusion and caps", () =>
        {
            var input = Input();
            var properties = input.GetProperty("properties");
            static HashSet<string?> Choices(JsonElement node) =>
                node.GetProperty("properties").GetProperty("toolId").GetProperty("enum").EnumerateArray()
                    .Select(x => x.GetString()).ToHashSet();
            string[] noLimit = [CoHxPlan.Action,CoHxPlan.Extract,CoHxPlan.Compose,CoHxPlan.Audit,CoHxPlan.Pipeline,Trace,CoEmuContract.Action];
            Require(Choices(input).SetEquals(["mock-inspect","mock-verify","echo",..noLimit]) &&
                Choices(input.GetProperty("not")).SetEquals(noLimit),"tool choices");
            var rules = input.GetProperty("allOf").EnumerateArray().Select(x => x.GetRawText()).ToArray();
            Require(rules.Any(x => x.Contains("packageId") && x.Contains(Trace) && x.Contains("edition")) &&
                rules.Any(x => x.Contains(Trace) && x.Contains("traceTimeoutMs") && x.Contains("traceMaxEvents")),"conditional scope");
            foreach (var (name,min,max) in new[]{("traceTimeoutMs",500,15000),("traceMaxEvents",16,8192)})
            {
                var field = properties.GetProperty(name);
                Require(field.GetProperty("minimum").GetInt32() == min && field.GetProperty("maximum").GetInt32() == max,"caps");
            }
        });
        test("Trace MCP / trace-only and complete report schema on both step views", () =>
        {
            var data = Tool("bluebox_co_result").GetProperty("outputSchema").GetProperty("properties")
                .GetProperty("data").GetProperty("properties");
            Require(data.GetProperty("effectiveMode").GetProperty("enum").EnumerateArray()
                .Any(m => m.GetString() == "trace-only"),"mode");
            foreach (var step in new[]{data.GetProperty("step"),data.GetProperty("task").GetProperty("properties")
                .GetProperty("steps").GetProperty("items")})
            {
                var properties = step.GetProperty("properties").GetProperty("traceReport").GetProperty("properties");
                foreach (var name in new[]{"schemaVersion","mode","isolationMode","stopReason","elapsedMs","target",
                    "loadedModules","missingFiles","archiveReads","diagnostics","warnings"})
                    Require(properties.TryGetProperty(name,out _),"field "+name);
            }
        });
        test("Trace MCP / invalid parameters blocked by Bind before dispatch", () =>
        {
            void Reject(object arguments)
            {
                var reply = client.Request("tools/call",new { name=invoke,arguments });
                Require(reply.GetProperty("error").GetProperty("code").GetInt32() == -32602,"invalid field accepted");
            }
            foreach (var (key,value) in new (string,object)[]{("limit",1),("packageId","pkg"),("scope","edition"),
                ("voiceScope","full"),("maxMembers",1),("useHxNames",false),("maxScripts",1),("memberIndex",1),
                ("maxImages",1),("exportLayers",false),("traceTimeoutMs",499),("traceTimeoutMs",15001),
                ("traceMaxEvents",15),("traceMaxEvents",8193),("sourceRoot","path"),("targetExe","run")})
                Reject(new Dictionary<string,object>{{"taskId",taskId},{"callId","reject"},{"toolId",Trace},{key,value}});
            Reject(new {taskId,callId="reject",toolId="mock-inspect",packageId="pkg",traceTimeoutMs=500});
            Reject(new {taskId,callId="reject",toolId=CoHxPlan.Action,packageId="pkg",traceMaxEvents=16});
            Require(task.Snapshot().Steps.Length == 0 && !broker.IsPaired,"unexpected dispatch");
        });
        test("Trace MCP / stdio to named pipe to x64 fixture, replay, result and finish", () =>
        {
            string code = broker.PairingCode;
            var request = client.Call("bluebox_co_request",new { pairingCode=code }).GetProperty("data");
            Require(request.GetProperty("paired").GetBoolean() && !request.GetProperty("authorized").GetBoolean() &&
                !request.GetRawText().Contains(code,StringComparison.OrdinalIgnoreCase) &&
                request.GetProperty("task").GetProperty("taskId").GetString() == taskId && Grant(task),"pairing");
            var status = client.Call("bluebox_co_status",new {taskId}).GetProperty("data");
            Require(status.GetProperty("effectiveMode").GetString() == "trace-only" &&
                status.GetProperty("authorized").GetBoolean() && !status.GetProperty("canCommit").GetBoolean(),"poll");
            var args = new {taskId,callId="observe",toolId=Trace};
            JsonElement Receipt(string tool,object parameters) => client.Call(tool,parameters)
                .GetProperty("data").GetProperty("step").GetProperty("traceReport");
            var report = Receipt(invoke,args);
            Require(JsonElement.DeepEquals(report,Receipt(invoke,args)) &&
                JsonElement.DeepEquals(report,Receipt("bluebox_co_result",new { taskId,args.callId })),"replay");
            var actual = report.Deserialize<CoTraceReport>(CoTaskWire.Json)!;
            Require(actual is { StopReason:"exited",Target.Arch:"x64",Target.ExitCode:0,IsolationMode:"appcontainer-zero-cap" } &&
                actual.MissingFiles.Any(f => f.RelativePath == "missing_voice.pak"),"target");
            var clusters = actual.ArchiveReads.SelectMany(x => x.Clusters).ToArray();
            foreach (var pattern in new[]{"header-probe","sequential-tail","random-entries","mapped-view"})
                Require(clusters.Any(x => x.Pattern == pattern),"missing "+pattern);
            Require(clusters.All(x => x.FilePrefixHex == Convert.ToHexString(payload,(int)x.Offset,16)) &&
                !report.GetRawText().Contains("SourcePath",StringComparison.OrdinalIgnoreCase),"sample prefix");
            var capped = Receipt(invoke,new {taskId,callId="short",toolId=Trace,traceTimeoutMs=4000,traceMaxEvents=16});
            Require(capped.GetProperty("stopReason").GetString() == "max-events" &&
                capped.GetProperty("diagnostics").GetProperty("totalRawEvents").GetInt32() == 16,"per-call caps");
            var final = client.Call("bluebox_co_finish",new {taskId}).GetProperty("data");
            Require(final.GetProperty("code").GetString() == "completed" && !final.GetProperty("canCommit").GetBoolean() &&
                final.GetProperty("missingRequirements").GetArrayLength() == 0 &&
                task.Snapshot() is { AttemptsLeft:6,BytesLeft:1000,FilesLeft:9, HxCommit:null } &&
                !Directory.Exists(binding.PlannedOutputRoot),"read-only finish");
            Clean(binding.StagingRoot);
        });
    }
}

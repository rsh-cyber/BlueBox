using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Controls;
using BlueBox.Cli;
using BlueBox.Core;
using BlueBox.Desktop;
using Microsoft.Win32;

internal static class TopicCEmuTests
{
    internal const string StaticDll = "CoEmuFixture.x86.dll", CrtDll = "CoEmuFixtureCrt.x86.dll";
    internal static string NewDir(string root, string name) =>
        Directory.CreateDirectory(Path.Combine(root, name + "-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    internal static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
    private static T Done<T>(Task<T> task) => task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { return; }
        throw new InvalidOperationException("Expected rejection");
    }

    internal static string Artifacts(string root)
    {
        var dir = new DirectoryInfo(root);
        while (dir.Name != "artifacts") dir = dir.Parent ?? throw new InvalidDataException("artifacts required");
        return dir.FullName;
    }

    internal static uint Rva(string emuDir, string name, bool crt = false)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(emuDir, "fixtures", "fixtures-rvas.json")));
        return doc.RootElement.GetProperty(crt ? "crt" : "static").GetProperty(name).GetUInt32();
    }

    internal static CoEmuRequestSpec Bss(string emu) => new(StaticDll, [new(Rva(emu,"BssRead"), "cdecl", [])]);

    internal static string Game(string root, string emu, string trace, bool withExe = true)
    {
        string game = NewDir(root, "game");
        foreach (string dll in new[] { StaticDll, CrtDll }) File.Copy(Path.Combine(emu, "fixtures", dll), Path.Combine(game, dll));
        if (withExe)
        {
            File.Copy(Path.Combine(trace,"fixtures","CoTraceFixture.x64.exe"),Path.Combine(game,"CoTraceFixture.x64.exe"));
            File.Copy(Path.Combine(Environment.SystemDirectory,"version.dll"),Path.Combine(game,"fixture_module.x64.dll"));
        }
        File.WriteAllText(Path.Combine(game,"mode.txt"),"normal");
        byte[] payload = Enumerable.Range(0, 8192).Select(i => (byte)(42 + 7*i + i/256)).ToArray();
        File.WriteAllBytes(Path.Combine(game,"sample.pak"),payload);
        File.WriteAllBytes(Path.Combine(game,"mapped.pak"),payload);
        return game;
    }

    private static CoTaskBinding Binding(string root, string game, CoEmuPlan plan, CoTracePlan? trace = null, int attempts = 16)
    {
        var tools = trace == null ? new[] { CoEmuContract.Action } : new[] { CoTraceContract.Action, CoEmuContract.Action };
        var components = new Dictionary<string,string> { [CoEmuContract.Component] = plan.Files.First(f=>f.Kind=="pe-x86").SourcePath };
        if (trace != null) components[CoTraceContract.Component] = trace.Files[0].SourcePath;
        return new("scan","planned","",Path.Combine(root,"unpublished-"+Guid.NewGuid().ToString("N")),game,0,"test","",
            NewDir(root,"stage"),new(),tools,new(TimeSpan.FromMinutes(2),64,1000,9,2))
        {
            EmuPlan=plan, EmuLimits=new(), MaxEmuAttempts=attempts, TracePlan=trace,
            TraceLimits=trace == null ? null : new(), Components=components
        };
    }

    private sealed class Probe : ICoTaskExecutor, ICoEmuExecutor, ICoTraceExecutor
    {
        internal int Starts;
        public Task<CoTaskOutput> ExecuteAsync(CoTaskCommand command,CancellationToken token) => throw new InvalidOperationException();
        public Task<CoTaskOutput> ExecuteTraceAsync(string callId,CoTracePlan plan,CoTraceLimits limits,CancellationToken token) =>
            Task.FromResult(new CoTaskOutput(true,0,0,CoTraceContract.Action)
            {
                TraceReport=new("exited",1,new(plan.ExecutableRelativePath,plan.ExecutableSha256[..12],"x64",0),
                    [],[],[],new(null,0,0,0,0),[])
            });
        public Task<CoTaskOutput> ExecuteEmuAsync(string callId,CoEmuPlan plan,CoEmuLimits limits,CoEmuRequestSpec request,CancellationToken token)
        {
            Interlocked.Increment(ref Starts);
            var report = new CoEmuReport(true,"ok","returned","",0,1,1,false,new(request.TargetPe,"0123456789abcdef"),
                new(limits.MaxInstructions, limits.MaxMemOps,limits.TimeoutMs),
                [new(request.Calls[0].EntryRva,0,0,0,1,1,"returned")],[],[]);
            return Task.FromResult(new CoTaskOutput(true, 0, 0, CoEmuContract.Action) { EmuReport=report });
        }
    }

    internal static void Run(string root, Action<string,Action> test)
    {
        string artifacts = Artifacts(root);
        string emu = Environment.GetEnvironmentVariable("BLUEBOX_COEMU_DIR") ?? Path.Combine(artifacts,"co-emu");
        string trace = Environment.GetEnvironmentVariable("BLUEBOX_COTRACE_DIR") ?? Path.Combine(artifacts,"co-trace");
        string missing = Path.Combine(root,"missing-component");
        string game = Game(root,emu,trace);
        var plan = CoEmuPlanBuilder.Build(game);
        var request = Bss(emu);
        string New(string name) => NewDir(root,name);
        test("CoEmu Image / signed shape, nine licenses, pinned copy", () =>
        {
            var image = new CoEmuImage(emu);
            Require(image.OpenPinned().SequenceEqual(File.ReadAllBytes(Path.Combine(emu,CoEmuImage.Name))),"verified bytes");
        });
        test("CoEmu Image / missing component, licenses, receipt/PE mutations", () =>
        {
            string copy = New("component");
            Directory.CreateDirectory(Path.Combine(copy,"licenses"));
            foreach (string f in Directory.EnumerateFiles(Path.Combine(emu,"licenses")))
                File.Copy(f,Path.Combine(copy,"licenses",Path.GetFileName(f)));
            string exe = Path.Combine(copy,CoEmuImage.Name), source = Path.Combine(copy,"source.json");
            byte[] original = File.ReadAllBytes(Path.Combine(emu,CoEmuImage.Name));
            string receipt = File.ReadAllText(Path.Combine(emu,"source.json"));
            File.WriteAllBytes(exe,original);
            File.WriteAllText(source,receipt);
            var pinned = new CoEmuImage(copy);
            string license=Path.Combine(copy,"licenses","COPYING.LIB");
            File.Delete(license);
            Reject(()=>pinned.OpenPinned());
            File.Copy(Path.Combine(emu,"licenses","COPYING.LIB"),license);
            var dirty = (byte[])original.Clone();
            dirty[^1]^=1;
            File.WriteAllBytes(exe,dirty); Reject(()=>pinned.OpenPinned());
            void Rewrite(byte[] bytes)
            {
                File.WriteAllBytes(exe,bytes);
                var node=JsonNode.Parse(receipt)!.AsObject();
                node["binarySha256"]=Convert.ToHexString(SHA256.HashData(bytes));
                File.WriteAllText(source,node.ToJsonString());
                Reject(()=>new CoEmuImage(copy));
            }
            dirty=(byte[])original.Clone();
            int pe=BinaryPrimitives.ReadInt32LittleEndian(dirty.AsSpan(0x3c));
            int off=pe+24+70;
            BinaryPrimitives.WriteUInt16LittleEndian(dirty.AsSpan(off),
                (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(dirty.AsSpan(off))|0x4000));
            Rewrite(dirty);
            dirty=(byte[])original.Clone();
            int import=dirty.AsSpan().IndexOf("KERNEL32.dll"u8);
            if(import<0) import=dirty.AsSpan().IndexOf("kernel32.dll"u8);
            Require(import>=0,"fixture import name");
            "ADVAPI32.dll"u8.CopyTo(dirty.AsSpan(import));
            Rewrite(dirty);
            File.WriteAllBytes(exe,original);
            File.WriteAllText(source,receipt.TrimEnd().TrimEnd('}')+",\"machine\":\"x64\"}");
            Reject(()=>new CoEmuImage(copy));
            using var worker=new CoWorkerHost(missing,New("degrade"),traceDir:trace,emuDir:missing);
            Require(worker.EmuAvailabilityError=="component-unavailable" && worker.TraceAvailabilityError==null,"degradation");
        });
        test("CoEmu plan / independent architecture, DLL, frozen scope and x64 error", () =>
        {
            Require(plan.Files.Count(f=>f.Kind=="pe-x86")==2 && plan.Files.Any(f=>f.Kind=="pe-x64") &&
                plan.Files.Any(f=>f.Kind=="sample"),"plan classification");
            Require(request.ValidateAgainst(plan,new())==null &&
                (request with { TargetPe="CoTraceFixture.x64.exe" }).ValidateAgainst(plan,new())=="unsupported-arch" &&
                (request with { TargetPe="missing.dll" }).ValidateAgainst(plan,new())=="out-of-scope" &&
                (request with { TargetPe="../game.dll" }).ValidateAgainst(plan,new())=="invalid-request","scope");
            var sample=request with { Inputs=[new("p","file-slice",RelPath:"sample.pak",Offset:8191,Length:2)] };
            Require(sample.ValidateAgainst(plan,new())=="input-range" &&
                (sample with { Inputs=[new("p","file-slice",RelPath:"missing.pak",Offset:0,Length:1)] }).ValidateAgainst(plan,new())=="out-of-scope","slice bounds");
        });
        test("CoEmu request / type, total inline hex and wire budget", () =>
        {
            var valid=request with { Inputs=[new("a","hex",new string('a',2048))] };
            Require(valid.IsValid() && !(valid with { Scratch=new(1,"00") }).IsValid(),"aggregate hex");
            Require(!(valid with { Inputs=[new("a","hex","00"),new("A","hex","00")] }).IsValid(),"case collision");
            Require(!(request with { MemoryWrites=[new(0,"")] }).IsValid() &&
                !(request with { Calls=[new(0,"cdecl",[],new("const",Value:1))] }).IsValid(),"call shape");
            var oversized = valid with { TargetPe=new string('日',240)+"/"+new string('日',240)+".dll" };
            Require(oversized.IsValid() && !CoTaskWire.FitsRequest(new(1,new string('f',32),
                new("invoke","task","call",ToolId:CoEmuContract.Action,EmuRequest:oversized))),"serialized frame");
            foreach (string action in new[]{"request","status","result","cancel","finish"})
                Require(!new CoTaskCommand(action,EmuRequest:request).ValidExtractionOptions(),"wrong action");
            Require(!new CoTaskCommand("invoke",ToolId:CoTraceContract.Action,EmuRequest:request).ValidExtractionOptions() &&
                !new CoTaskCommand("invoke",ToolId:CoEmuContract.Action,PackageId:"pkg",EmuRequest:request).ValidExtractionOptions(),"mixed options");
        });
        test("CoEmu Host / real three-pipe 32 KiB readback, file-slice and memory writes", () =>
        {
            string local = Game(root,emu,trace);
            byte[] bytes=Enumerable.Range(0,2*1024*1024).Select(i=>(byte)(i%251)).ToArray();
            File.WriteAllBytes(Path.Combine(local,"big.pak"),bytes);
            var frozen=CoEmuPlanBuilder.Build(local);
            string stage=New("host");
            using var host=new CoEmuHost(emu,stage);
            host.SetProfileConsent(true);
            bool isolatedSlice=false;
            host.ProcessStarted += _ =>
            {
                string sample=Directory.EnumerateDirectories(Path.Combine(stage,"steps"),"*-emu-sample").Single();
                string bin=Directory.EnumerateDirectories(stage,".emu-bin-*").Single();
                var stagedFiles=Directory.EnumerateFiles(sample,"*",SearchOption.AllDirectories).ToArray();
                isolatedSlice=stagedFiles.Length==2 && !File.Exists(Path.Combine(sample,CoEmuImage.Name)) &&
                    !File.Exists(Path.Combine(sample,"big.pak")) && File.Exists(Path.Combine(bin,CoEmuImage.Name)) &&
                    new FileInfo(Path.Combine(sample,".slices","in_p.bin")).Length==32768;
            };
            var decode=new CoEmuRequestSpec(StaticDll,
                [new(Rva(emu,"InitSbox"),"thiscall",[new("const",Value:7)],new("image-rva",Rva:Rva(emu,"g_engine"))),
                 new(Rva(emu,"Decode"),"thiscall",[new("output-ptr"),new("output-len")],new("image-rva",Rva:Rva(emu,"g_engine")))],
                Inputs:[new("p","file-slice",RelPath:"big.pak",Offset:1024*1024,Length:32768)],Output:new(32768,InitFromInput:"p"),
                MemoryWrites:[new(Rva(emu,"g_engine"),"05000000")],Readbacks:[new("output",32768)]);
            var result=Done(host.RunAsync(frozen,decode));
            Require(result is { Ok:true,Report.Ok:true,Report.Calls.Length:2,Report.Readbacks.Length:1,IsolationMode:"appcontainer-zero-cap" },
                "step: "+result.Code);
            byte[] expected=bytes.Skip(1024*1024).Take(32768).Select((b,i)=>(byte)(b^((i+5&255)+12&255))).ToArray();
            Require(result.Report!.Readbacks[0].Hex.Equals(Convert.ToHexStringLower(expected),StringComparison.OrdinalIgnoreCase) &&
                result.Report.Readbacks[0].Sha256==Convert.ToHexStringLower(SHA256.HashData(expected)),"decode byte identity");
            Require(host.ActualProcessStartCount==1 && host.ProfileRegistrationCount==1 && host.ActiveProcesses==0 && isolatedSlice &&
                SHA256.HashData(File.ReadAllBytes(Path.Combine(local,"big.pak"))).SequenceEqual(SHA256.HashData(bytes)),"sandbox counts/slice");
            Clean(stage);
        });
        test("CoEmu Host / import exit 3, write protection, CRT toggle and x64 refusal", () =>
        {
            using var host=new CoEmuHost(emu,New("host-fail"));
            Require(Done(host.RunAsync(plan,request)).Code=="profile-consent-required","grant");
            host.SetProfileConsent(true);
            var tick=request with { Calls=[new(Rva(emu,"Tick"),"cdecl",[])] };
            var denied=Done(host.RunAsync(plan,tick));
            Require(denied is { Ok:false,Code:"import-hit",Report.Ok:false,Report.Calls.Length:1 } &&
                denied.Report!.StopDetail.Contains("GetTickCount"),"retained native failure: "+denied.Code);
            var wx=request with { MemoryWrites=[new(Rva(emu,"AddCdecl"),"90")] };
            Require(Done(host.RunAsync(plan,wx)) is { Ok:false,Code:"wx-violation",Report.Ok:false },"W^X");
            var crt=new CoEmuRequestSpec(CrtDll,[new(Rva(emu,"MemorySequence",true),"cdecl",[new("output-ptr"),new("input-ptr",Id:"a")])],
                Inputs:[new("a","hex","0102030405060708")],Output:new(16),Readbacks:[new("output",16)]);
            Require(Done(host.RunAsync(plan,crt)) is { Code:"import-hit",Report.Ok:false },"CRT default");
            Require(Done(host.RunAsync(plan,crt with { AllowMemoryCrt=true })) is { Ok:true,Report.AllowMemoryCrt:true },"CRT positive");
            int starts=host.ActualProcessStartCount;
            Require(Done(host.RunAsync(plan,request with { TargetPe="CoTraceFixture.x64.exe" })).Code=="unsupported-arch" &&
                host.ActualProcessStartCount==starts,"x64 spawned");
        });
        test("CoEmu Host / revoke running process and queued work, no profile residue", () =>
        {
            string stage=New("revoke");
            using var host=new CoEmuHost(emu,stage);
            host.SetProfileConsent(true);
            using var started=new ManualResetEventSlim();
            host.ProcessStarted += _ => started.Set();
            var spin=request with { Calls=[new(Rva(emu,"Spin"),"cdecl",[])] };
            var running=host.RunAsync(plan,spin);
            Require(started.Wait(5000),"emulator never started");
            var queued=host.RunAsync(plan,request);
            host.SetProfileConsent(false);
            Require(Done(running).Code=="cancelled" && Done(queued).Code=="cancelled" &&
                Done(host.RunAsync(plan,request)).Code=="profile-consent-required","revocation");
            Clean(stage);
        });
        test("CoEmu Host / host watchdog terminates stalled pipe and releases job", () =>
        {
            string stage=New("watchdog");
            using var host=new CoEmuHost(emu,stage);
            host.SetProfileConsent(true);
            // Break the host's handoff deliberately while the genuine child waits for stdin.
            host.ProcessStarted += _ => Thread.Sleep(3300);
            var result=Done(host.RunAsync(plan,request with { Limits=new(TimeoutMs:50) }));
            Require(result.Code=="emu-watchdog-timeout" && host.ActualProcessStartCount==1 && host.ActiveProcesses==0,
                "watchdog result "+result.Code);
            Clean(stage);
        });
        test("CoEmu Host / bounded stdout, singular line and separate stderr pump", () =>
        {
            foreach (var sample in new[]
            {
                (Output:"{}\n{}\n",Error:""), (Output:new string('x',CoEmuContract.MaxNativeResponseBytes)+"\n",Error:""),
                (Output:"{}\n",Error:"unexpected")
            })
            {
                using var child=new CoWorkerSandbox.Child();
                using var stdin=new MemoryStream();
                using var stdout=new MemoryStream(Encoding.UTF8.GetBytes(sample.Output));
                using var stderr=new MemoryStream(Encoding.UTF8.GetBytes(sample.Error));
                Reject(()=>Done(CoEmuHost.Exchange(child,stdin,stdout,stderr,"{}\n"u8.ToArray())));
            }
        });
        test("CoEmu Policy / dual exact grants, independent attempts, replay and zero writes", () =>
        {
            var probe=new Probe();
            var binding=Binding(root,game,plan,CoTracePlanBuilder.Build(game),1);
            using var task=new CoTaskPolicy(binding,probe);
            string historyRoot=New("history");
            task.TrackDesktop(historyRoot);
            string[] tools=[CoEmuContract.Action,CoTraceContract.Action], components=[CoTraceContract.Component,CoEmuContract.Component];
            Require(!task.Decide(true,["pkg"],tools,CoWritePolicy.StageOnly,false,components) &&
                !task.Decide(true,[],tools,CoWritePolicy.CreateProject,false,components) &&
                !task.Decide(true,[],tools,CoWritePolicy.StageOnly,true,components) &&
                !task.Decide(true,[],tools,CoWritePolicy.StageOnly,false,components,1) &&
                !task.Decide(true,[],tools,CoWritePolicy.StageOnly,false,[CoTraceContract.Component]),"grant guards");
            Require(task.Decide(true,[],tools,CoWritePolicy.StageOnly,false,components),"dual grant");
            string history=File.ReadAllText(Path.Combine(historyRoot,"Data",CoTaskHistory.FileName));
            Require(history.Contains("\"trace-only\"") && !history.Contains("simulation-only"),"read-only history");
            var cmd=new CoTaskCommand("invoke",task.TaskId,"em1",ToolId:CoEmuContract.Action,EmuRequest:request);
            var first=Done(task.HandleAsync(cmd));
            Require(first.Ok && first.Step?.EmuReport!=null && Done(task.HandleAsync(cmd)).Ok && probe.Starts==1,"replay");
            Require(Done(task.HandleAsync(cmd with { EmuRequest=request with { AllowMemoryCrt=true } })).Code=="call-id-conflict","conflict");
            Require(!Done(task.HandleAsync(cmd with { CallId="em2" })).Ok && probe.Starts==1,"emu budget");
            Require(Done(task.HandleAsync(new("invoke",task.TaskId,"trace1",ToolId:CoTraceContract.Action))).Ok,"trace independent");
            Require(Done(task.HandleAsync(new("finish",task.TaskId))).Ok && task.Snapshot() is
                { EffectiveMode:"trace-only",CanCommit:false,AllowedPackageCount:0,Counters.WriteCount:0,Counters.RegisterCount:0 } &&
                !Directory.Exists(binding.PlannedOutputRoot),"zero writes");
        });
        test("CoEmu Policy / emu-only frozen source change and same-length revalidation", () =>
        {
            string local=Game(root,emu,trace);
            var frozen=CoEmuPlanBuilder.Build(local);
            var probe=new Probe();
            using var task=new CoTaskPolicy(Binding(root,local,frozen),probe);
            Require(task.Decide(true,[],[CoEmuContract.Action],CoWritePolicy.StageOnly,false,[CoEmuContract.Component]),"emu grant");
            string file=Path.Combine(local,StaticDll);
            var time=File.GetLastWriteTimeUtc(file);
            byte[] altered=File.ReadAllBytes(file);altered[^1]^=1;File.WriteAllBytes(file,altered);File.SetLastWriteTimeUtc(file,time);
            var result=Done(task.HandleAsync(new("invoke",task.TaskId,"changed",ToolId:CoEmuContract.Action,EmuRequest:request)));
            Require(!result.Ok && probe.Starts==0,"source changed invoked");
        });
        test("M4 proof / NTFS fast path, lower-case digest and forced strong read", () =>
        {
            string local=Game(root,emu,trace);
            string samplePath=Path.Combine(local,"sample.pak");
            var frozen=CoEmuPlanBuilder.Build(local);
            var sample=frozen.Files.Single(f=>f.RelativePath=="sample.pak");
            var proof=frozen.InitialProofs!["sample.pak"].Fork();
            using(var pin=CoEmuPlanBuilder.OpenVerified(frozen,sample,proof,false))
                Require(pin.Position==0 && proof.StrongReads==1,"fast path read");
            using(var pin=CoEmuPlanBuilder.OpenVerified(frozen,sample,proof,true))
                Require(pin.Position==0 && proof.StrongReads==2,"lowercase forced read");
            using var stream=File.OpenRead(samplePath);
            var capture=CoPackageProof.HashAndCapture(stream,default);
            Require(capture.Proof!=null && capture.Length==stream.Length && capture.Proof.Verify(stream,capture.Hash.ToLowerInvariant(),default,true),
                "sandwich and digest case");
            using var otherCase=File.OpenRead(samplePath.ToUpperInvariant());
            Require(capture.Proof!.Verify(otherCase,capture.Hash.ToLowerInvariant(),default,true),"path case");
        });
        test("M4 proof / same-size saved mtime edit rejected at Decide and stage", () =>
        {
            string local=Game(root,emu,trace);
            var frozen=CoEmuPlanBuilder.Build(local);
            var binding=Binding(root,local,frozen);
            using var task=new CoTaskPolicy(binding,new Probe());
            string path=Path.Combine(local,"sample.pak");
            DateTime stamp=File.GetLastWriteTimeUtc(path);
            byte[] altered=File.ReadAllBytes(path);altered[0]^=1;File.WriteAllBytes(path,altered);
            File.SetLastWriteTimeUtc(path,stamp);
            Require(!task.Decide(true,[],[CoEmuContract.Action],CoWritePolicy.StageOnly,false,[CoEmuContract.Component]),"Decide accepted tamper");
            string stage=New("m4-stage-tamper");
            using(var step=new CoEmuStep(stage,new CoEmuLimits(),1<<20))
            {
                var target=frozen.Files.First(f=>f.RelativePath==StaticDll);
                var slice=request with { Inputs=[new("a","file-slice",RelPath:"sample.pak",Offset:0,Length:8)] };
                Reject(()=>step.StageSamples(frozen,target,slice,default));
            }
            Clean(stage);
        });
        test("M4 proof / policy-local fork and plan wire identity", () =>
        {
            string local=Game(root,emu,trace);
            var frozen=CoEmuPlanBuilder.Build(local);
            var tracePlan=CoTracePlanBuilder.Build(local);
            var probe=new Probe();
            using var first=new CoTaskPolicy(Binding(root,local,frozen,tracePlan),probe);
            using var second=new CoTaskPolicy(Binding(root,local,frozen,tracePlan),probe);
            bool Grant(CoTaskPolicy t)=>t.Decide(true,[],[CoEmuContract.Action,CoTraceContract.Action],CoWritePolicy.StageOnly,false,
                [CoEmuContract.Component,CoTraceContract.Component]);
            Require(Grant(first)&&Grant(second),"dual grant");
            Require(first.EmuStrongReads("sample.pak")==1 && second.EmuStrongReads("sample.pak")==1 &&
                first.TraceStrongReads("sample.pak")==1 && second.TraceStrongReads("sample.pak")==1,"decide read count");
            int? firstPe=first.EmuStrongReads(StaticDll), secondPe=second.EmuStrongReads(StaticDll);
            Require(firstPe>=1 && firstPe==secondPe,"initial PE proof");
            var invocation=request with { Inputs=[new("p","file-slice",RelPath:"sample.pak",Offset:0,Length:1)] };
            Require(Done(first.HandleAsync(new("invoke",first.TaskId,"one",ToolId:CoEmuContract.Action,EmuRequest:invocation))).Ok,"first invoke");
            Require(first.EmuStrongReads(StaticDll)>firstPe && first.EmuStrongReads("sample.pak")==1 &&
                second.EmuStrongReads(StaticDll)==secondPe && second.EmuStrongReads("sample.pak")==1,"proof ownership");
            var file=frozen.Files.First(f=>f.RelativePath==StaticDll);
            string json=JsonSerializer.Serialize(file,CoTaskWire.Json);
            var copied=JsonSerializer.Deserialize<CoEmuSampleFile>(json,CoTaskWire.Json)!;
            Require((copied with { SourcePath=file.SourcePath })==file && !json.Contains("proof",StringComparison.OrdinalIgnoreCase) &&
                !JsonSerializer.Serialize(frozen,CoTaskWire.Json).Contains("InitialProofs",StringComparison.OrdinalIgnoreCase),"wire equality");
        });
        test("M4 budget / emu-only exhausted invalidates, dual exhaustion keeps other tool", () =>
        {
            var local=Game(root,emu,trace);
            var frozen=CoEmuPlanBuilder.Build(local);
            using var task=new CoTaskPolicy(Binding(root,local,frozen,attempts:1),new Probe());
            Require(task.Decide(true,[],[CoEmuContract.Action],CoWritePolicy.StageOnly,false,[CoEmuContract.Component]),"emu grant");
            var cmd=new CoTaskCommand("invoke",task.TaskId,"one",ToolId:CoEmuContract.Action,EmuRequest:request);
            Require(Done(task.HandleAsync(cmd)).Ok,"first");
            var excess=Done(task.HandleAsync(cmd with { CallId="two" }));
            Require(excess.Code=="budget-exhausted" && task.Snapshot().State==CoTaskState.Invalidated,"emu only cap");
        });
        test("M4 budget / dual exhausted both tools invalidates on next invocation", () =>
        {
            string local=Game(root,emu,trace);
            var binding=Binding(root,local,CoEmuPlanBuilder.Build(local),CoTracePlanBuilder.Build(local),1) with { MaxTraceAttempts=1 };
            using var task=new CoTaskPolicy(binding,new Probe());
            Require(task.Decide(true,[],[CoEmuContract.Action,CoTraceContract.Action],CoWritePolicy.StageOnly,false,
                [CoTraceContract.Component,CoEmuContract.Component]),"dual grant");
            Require(Done(task.HandleAsync(new("invoke",task.TaskId,"e",ToolId:CoEmuContract.Action,EmuRequest:request))).Ok &&
                Done(task.HandleAsync(new("invoke",task.TaskId,"t",ToolId:CoTraceContract.Action))).Ok,"independent caps");
            var excess=Done(task.HandleAsync(new("invoke",task.TaskId,"again",ToolId:CoTraceContract.Action)));
            Require(excess.Code=="budget-exhausted" && task.Snapshot().State==CoTaskState.Invalidated,"both exhausted");
        });
        test("CoEmu Report / exact shapes, hash verification and bounded history", () =>
        {
            var target=plan.Files.First(f=>f.RelativePath==StaticDll);
            var req=request with { Readbacks=[new("image-rva",1,Rva:Rva(emu,"g_engine"))] };
            string sha=Convert.ToHexStringLower(SHA256.HashData(new byte[]{3}));
            string wire=JsonSerializer.Serialize(new { ok=true, code="ok",stopReason="returned",stopDetail="",elapsedMs=1,
                insnCount=1,memOps=1,calls=new[]{new{entryRva=req.Calls[0].EntryRva,eax=0,edx=0,esp=0,insnCount=1,memOps=1,stopReason="returned"}},
                readbacks=new[]{new {index=0,length=1,hex="03",sha256=sha}}})+"\n";
            CoEmuReport Parse(string json,int code=0)=>CoEmuReport.ParseNative(Encoding.UTF8.GetBytes(json),code,target,req,new());
            var report=Parse(wire);
            Reject(()=>Parse(wire.Replace(sha,new string('0',64))));
            Reject(()=>Parse(wire,3));
            Reject(()=>Parse(wire,2));
            Reject(()=>Parse(wire,4));
            Reject(()=>Parse(wire.Replace("\"ok\":true","\"ok\":true,\"ok\":true")));
            Reject(()=>Parse(wire.Replace("\"ok\":true","\"ok\":true,\"extra\":1")));
            Reject(()=>Parse(wire.Replace("\"index\":0","\"index\":1")));
            Reject(()=>Parse(wire.Replace("\"stopDetail\":\"\"","\"stopDetail\":\"C:/secret\"")));
            Reject(()=>Parse(wire+"\n"));
            var steps=Enumerable.Range(0,8).Select(i=>new CoStepSnapshot("s"+i,"",CoEmuContract.Action,CoStepState.Completed,null){EmuReport=report}).ToArray();
            var snapshot=new CoTaskSnapshot("task",CoTaskState.Active,steps,8,1,1,1,[],[CoEmuContract.Action],[CoEmuContract.Component],
                new(1,1,0,8,8,0,0),CoWritePolicy.StageOnly,false,null);
            var condensed=CoTaskWire.BoundHistory(new(true,"ok",snapshot,steps[^1]),4096);
            Require(condensed.Task!.HasCondensedHistory && condensed.Step?.EmuReport!=null &&
                condensed.Task.Steps.Any(s=>s.EmuReport==null),"history compression");
        });
        test("CoEmu MCP / schema, named-pipe execution, failure receipt and finish", () =>
        {
            string work=New("mcp"), portable=Path.Combine(work,"portable");
            string cli=Task032WorkspaceTests.CopyCli(portable);
            var binding=Binding(root,game,plan);
            using var worker=new CoWorkerHost(missing,binding.StagingRoot,allowCoWorkerAppContainerProfile:true,traceDir:trace,emuDir:emu);
            using var task=new CoTaskPolicy(binding,worker);
            using var broker=new CoTaskBroker(portable,task);
            using var client=new Task031McpClient(work,executable:cli);
            client.Initialize();
            var tools=client.Request("tools/list").GetProperty("result").GetProperty("tools");
            Require(tools.GetArrayLength()==39 &&
                tools.EnumerateArray().Count(t=>t.GetProperty("name").GetString()!.StartsWith("bluebox_co_"))==6,"tools count");
            foreach(string tool in new[]{"bluebox_co_status","bluebox_co_result"})
            {
                var description=tools.EnumerateArray().Single(t=>t.GetProperty("name").GetString()==tool).GetProperty("description").GetString()!;
                Require(description.Contains("step.emuReport") && (tool!="bluebox_co_status" || description.Contains("traceAttempts/emuAttempts")),
                    "read-only tool description");
            }
            var invoke=tools.EnumerateArray().Single(t=>t.GetProperty("name").GetString()=="bluebox_co_invoke");
            Require(invoke.GetProperty("inputSchema").GetProperty("properties").TryGetProperty("emuRequest",out _),"emu schema");
            string taskId=task.TaskId;
            var invalid=client.Request("tools/call",new{name="bluebox_co_invoke",arguments=new{taskId,callId="invalid",toolId=CoEmuContract.Action,emuRequest=new{targetPe=StaticDll}}});
            Require(invalid.GetProperty("error").GetProperty("code").GetInt32()==-32602,"invalid schema");
            var oversized=request with { TargetPe=new string('日',240)+"/"+new string('日',240)+".dll",Inputs=[new("a","hex",new string('a',2048))] };
            var large=client.Request("tools/call",new{name="bluebox_co_invoke",arguments=new{taskId,callId="oversize",toolId=CoEmuContract.Action,
                emuRequest=JsonSerializer.SerializeToElement(oversized,CoTaskWire.Json)}});
            Require(large.GetProperty("error").GetProperty("code").GetInt32()==-32602,"oversized envelope");
            Require(client.Call("bluebox_co_request",new{pairingCode=broker.PairingCode}).GetProperty("data").GetProperty("paired").GetBoolean() &&
                task.Decide(true,[],[CoEmuContract.Action],CoWritePolicy.StageOnly,false,[CoEmuContract.Component]),"pair");
            JsonElement Call(string name,string id,CoEmuRequestSpec req,int exitCode=0)=>client.Call(name,new{taskId,callId=id,toolId=CoEmuContract.Action,
                emuRequest=JsonSerializer.SerializeToElement(req,CoTaskWire.Json)},exitCode:exitCode).GetProperty("data");
            var good=Call("bluebox_co_invoke","good",request);
            Require(good.GetProperty("step").GetProperty("emuReport").GetProperty("ok").GetBoolean(),"MCP positive");
            var tick=request with { Calls=[new(Rva(emu,"Tick"),"cdecl",[])] };
            var failed=Call("bluebox_co_invoke","fail",tick,3);
            Require(failed.GetProperty("step").GetProperty("emuReport").GetProperty("code").GetString()=="import-hit","MCP negative");
            var result=client.Call("bluebox_co_result",new{taskId,callId="fail"},exitCode:3).GetProperty("data");
            Require(JsonElement.DeepEquals(result.GetProperty("step").GetProperty("emuReport"),failed.GetProperty("step").GetProperty("emuReport")) &&
                result.GetProperty("task").GetProperty("steps").EnumerateArray().Any(s=>s.TryGetProperty("emuReport",out _)),"dual receipt");
            Require(client.Call("bluebox_co_finish",new{taskId}).GetProperty("data").GetProperty("code").GetString()=="completed","finish");
        });
        test("AudioProof / strict IMA ADPCM WAV acceptance and tampering rejection",()=>
        {
            static byte[] MakeImaWav(int channels, int rate, int align, int blocks, uint? factSamples, int? overrideSpb = null,
                uint? overrideByteRate = null, byte stepIndex = 10, byte reserved = 0, int trimTail = 0)
            {
                int spb = 1 + (align - 4 * channels) * 2 / channels;
                uint byteRate = (uint)((long)rate * align / spb);
                byte[] data = new byte[blocks * align - trimTail];
                for (int b = 0; b < blocks; b++)
                {
                    int off = b * align;
                    if (off + 4 * channels > data.Length) break;
                    for (int c = 0; c < channels; c++)
                    {
                        data[off + c * 4 + 2] = stepIndex;
                        data[off + c * 4 + 3] = reserved;
                    }
                }
                using var body = new MemoryStream();
                using var bw = new BinaryWriter(body);
                bw.Write("WAVE"u8);
                bw.Write("fmt "u8); bw.Write(20u);
                bw.Write((ushort)0x11); bw.Write((ushort)channels); bw.Write((uint)rate);
                bw.Write(overrideByteRate ?? byteRate); bw.Write((ushort)align); bw.Write((ushort)4);
                bw.Write((ushort)2); bw.Write((ushort)(overrideSpb ?? spb));
                if (factSamples.HasValue) { bw.Write("fact"u8); bw.Write(4u); bw.Write(factSamples.Value); }
                bw.Write("data"u8); bw.Write((uint)data.Length); bw.Write(data);
                if ((data.Length & 1) == 1) bw.Write((byte)0);
                byte[] inner = body.ToArray();
                using var full = new MemoryStream();
                using var fw = new BinaryWriter(full);
                fw.Write("RIFF"u8); fw.Write((uint)inner.Length); fw.Write(inner);
                return full.ToArray();
            }

            // Valid mono & stereo IMA ADPCM accepted by MediaDigest, still rejected by CompletePcm.
            foreach (int ch in new[] { 1, 2 })
            {
                int align = ch == 1 ? 256 : 512;
                int spb = 1 + (align - 4 * ch) * 2 / ch;
                byte[] valid = MakeImaWav(ch, 22050, align, 2, (uint)(spb * 2 - 5));
                using var ms = new MemoryStream(valid, false);
                Require(AudioProof.MediaDigest(ms, default, out var reason) != null && reason == null, $"Valid {ch}ch IMA ADPCM rejected: {reason}");
                ms.Position = 0;
                Require(!AudioProof.CompletePcm(ms, default), $"CompletePcm must still reject {ch}ch IMA ADPCM.");
            }

            // Negative tampering matrix: missing fact, fact out of range, step index > 88, reserved != 0, bad samplesPerBlock, bad byteRate, truncated header.
            byte[][] tampered =
            [
                MakeImaWav(1, 22050, 256, 2, factSamples: null),
                MakeImaWav(1, 22050, 256, 2, factSamples: 100),
                MakeImaWav(1, 22050, 256, 2, factSamples: 99999),
                MakeImaWav(1, 22050, 256, 2, factSamples: 1000, stepIndex: 89),
                MakeImaWav(1, 22050, 256, 2, factSamples: 1000, reserved: 1),
                MakeImaWav(1, 22050, 256, 2, factSamples: 1000, overrideSpb: 500),
                MakeImaWav(1, 22050, 256, 2, factSamples: 1000, overrideByteRate: 1234),
                MakeImaWav(2, 22050, 512, 1, factSamples: 500, trimTail: 5)
            ];
            for (int i = 0; i < tampered.Length; i++)
            {
                using var ms = new MemoryStream(tampered[i], false);
                Require(AudioProof.MediaDigest(ms, default, out var reason) == null && !string.IsNullOrEmpty(reason),
                    $"Tampered IMA ADPCM case {i} was not rejected.");
            }
        });
        TopicCDesktopTests.RunEmuDesktop(root,emu,trace,test);
        test("CoEmu / zero sandbox profiles, executable processes, leases and sample dirs",()=>Clean(root));
    }

    private static void Clean(string root)
    {
        var processes=Process.GetProcessesByName("BlueBox.CoEmu");
        try {Require(processes.All(p=>p.HasExited),"live emulator");}
        finally {foreach(var process in processes)process.Dispose();}
        string packages=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Packages");
        Require(!Directory.EnumerateDirectories(packages,CoEmuStep.Prefix+"*").Any(),"profile directory");
        using var mappings=Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppContainer\Mappings");
        foreach (string id in mappings?.GetSubKeyNames()??[])
        {
            using var key=mappings!.OpenSubKey(id);
            Require((key?.GetValue("Moniker") as string)?.StartsWith(CoEmuStep.Prefix,StringComparison.OrdinalIgnoreCase)!=true,"profile mapping");
        }
        Require(!Directory.EnumerateFileSystemEntries(root,".emu-*",SearchOption.AllDirectories).Any() &&
            !Directory.EnumerateDirectories(root,"*-emu-sample",SearchOption.AllDirectories).Any(),"step residue");
    }
}

internal static partial class TopicCDesktopTests
{
    internal static void RunEmuDesktop(string root,string emu,string trace,Action<string,Action> test)
    {
        test("CoEmu Desktop / one readonly card, one decision, dual tools and rendered results",()=>
        {
            string work=TopicCEmuTests.NewDir(root,"dual"), game=TopicCEmuTests.Game(root,emu,trace);
            string settings=Path.Combine(work,"Data","settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
            DataJson.Save(settings,new{autoCompose=false,recent=Array.Empty<object>()});
            var window=new MainWindow(false,settings){CoTraceToolsDir=trace,CoEmuToolsDir=emu};
            try
            {
                window.Show();Pump(window.ScanFolderAsync(game));Pump(window.ShowCoExtractionAsync());Pump(window.PrepareCoTaskAsync());
                var choice=window.CoTaskComponents.Children.OfType<CheckBox>().Single(c=>c.Tag is CoTraceContract.Component);
                Toggle(choice,true);Toggle(window.CoTaskProfileOnce,true);Click(window.CoTaskApprove);
                var task=window.CoTaskController!;
                var snapshot=task.Snapshot();
                Check(snapshot.Tools.ToHashSet().SetEquals([CoTraceContract.Action,CoEmuContract.Action]) &&
                    snapshot.Components.ToHashSet().SetEquals([CoTraceContract.Component,CoEmuContract.Component]) &&
                    snapshot.Counters.UserDecisionCount==1 && window.CoTaskCardDisplayCount==1 && window.CoExtraConsentPromptCount==0 &&
                    snapshot.Packages.Length==0 && !snapshot.CanCommit && snapshot.Policy==CoWritePolicy.StageOnly &&
                    !window.CoTaskCreate.IsEnabled && !window.CoTaskPatch.IsEnabled,"dual single card");
                string prompt="";
                window.WriteCoTaskClipboard=value=>prompt=value;
                Click(window.CoTaskCopyPrompt);
                Check(prompt.Contains("step.traceReport") && prompt.Contains("step.emuReport") &&
                    prompt.Contains("bluebox_pe") && prompt.IndexOf("bluebox_co_finish",StringComparison.Ordinal)>
                    prompt.IndexOf("step.emuReport",StringComparison.Ordinal),"dual prompt order");
                var client=new CoTaskClient(work);
                var paired=client.SendAsync(new("request"),window.CurrentCoTaskBroker!.PairingCode).WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
                Check(paired.Ok,"pair");
                var result=client.SendAsync(new("invoke",task.TaskId,"emu",ToolId:CoEmuContract.Action,EmuRequest:TopicCEmuTests.Bss(emu)))
                    .WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                Check(result is {Ok:true,Step.EmuReport.Ok:true},"actual emu "+result.Code);
                var traced=client.SendAsync(new("invoke",task.TaskId,"trace",ToolId:CoTraceContract.Action,TraceTimeoutMs:5000,TraceMaxEvents:1024))
                    .WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                Check(traced is {Ok:true,Step.TraceReport:not null},"actual trace "+traced.Code);
                window.RenderCoTask();
                Check(window.CoTaskCounts.Text.Contains("剩余模拟次数 15/16") && window.CoTaskCounts.Text.Contains("剩余探测次数 4/5") &&
                    window.CoTaskTechnicalReceipt.Text.Contains("EmuReport"),"dual receipt");
                Check(client.SendAsync(new("finish",task.TaskId)).WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult().Ok,"finish");
                window.RenderCoTask();Pump(window.CoStageOperation);
                Check(task.Snapshot().Counters.WriteCount==0 && task.Snapshot().Counters.RegisterCount==0 &&
                    !window.CoStageClear.IsEnabled,"terminal");
            }
            finally {window.Close();}
        });
        test("CoEmu Desktop / emu-only, x64 trace-only and missing component",()=>
        {
            foreach(bool emuOnly in new[]{true,false})
            {
                string work=TopicCEmuTests.NewDir(root,"single");
                string game=TopicCEmuTests.Game(root,emu,trace,withExe:!emuOnly);
                if(!emuOnly)foreach(string dll in new[]{TopicCEmuTests.StaticDll,TopicCEmuTests.CrtDll})File.Delete(Path.Combine(game,dll));
                string settings=Path.Combine(work,"Data","settings.json");
                Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
                DataJson.Save(settings,new{autoCompose=false,recent=Array.Empty<object>()});
                var window=new MainWindow(false,settings){CoTraceToolsDir=trace,CoEmuToolsDir=emu};
                try
                {
                    window.Show();Pump(window.ScanFolderAsync(game));Pump(window.ShowCoExtractionAsync());Pump(window.PrepareCoTaskAsync());
                    var expected=emuOnly?CoEmuContract.Component:CoTraceContract.Component;
                    var choice=window.CoTaskComponents.Children.OfType<CheckBox>().Single(c=>Equals(c.Tag,expected));
                    Toggle(choice,true);Toggle(window.CoTaskProfileOnce,true);Click(window.CoTaskApprove);
                    var now=window.CoTaskController!.Snapshot();
                    Check(now.Components.SequenceEqual([expected]) && now.EffectiveMode=="trace-only" && !now.CanCommit,"single mode");
                    string prompt="";
                    window.WriteCoTaskClipboard=value=>prompt=value;
                    Click(window.CoTaskCopyPrompt);
                    Check(prompt.Contains(emuOnly?CoEmuContract.Action:CoTraceContract.Action) &&
                        !prompt.Contains(emuOnly?CoTraceContract.Action:CoEmuContract.Action),"single tool prompt");
                    Click(window.CoTaskStop);Pump(window.CoStageOperation);
                }
                finally{window.Close();}
            }
        });
    }
}

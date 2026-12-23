using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.AccessControl;
using System.Text;
using System.Text.RegularExpressions;
using BlueBox.Core;
using BlueBox.Desktop;
using Microsoft.Win32;

internal static class TopicCTraceRealSampleTests
{
    private static string Required(string suffix) =>
        Environment.GetEnvironmentVariable("BLUEBOX_TEST_C1_" + suffix) is { Length: > 0 } value
            ? value : throw new InvalidDataException("Required real trace environment variable is absent.");

    internal static string ValidateRoot(string value)
    {
        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_C1_TRACE_REAL") != "1")
            throw new InvalidDataException("Real trace requires explicit opt-in.");
        string root = Path.GetFullPath(value);
        Require(Path.IsPathFullyQualified(value) && Path.GetPathRoot(root)!.Equals(@"D:\",StringComparison.OrdinalIgnoreCase) &&
            !Directory.Exists(root) && !File.Exists(root),"New D-drive test directory required.");
        string parent = CoTracePlanBuilder.Root(Path.GetDirectoryName(root)!);
        string artifacts = parent;
        while (!Path.GetFileName(artifacts).Equals("artifacts",StringComparison.OrdinalIgnoreCase))
            artifacts = Path.GetDirectoryName(artifacts) ?? throw new InvalidDataException("artifact-root-required");
        string nine = CoTracePlanBuilder.Root(Required("SAMPLE_NINE"));
        string second = CoTracePlanBuilder.Root(Required("SAMPLE_MANGEKYOU"));
        foreach (string source in new[]{nine,second})
            AgentPaths.KeepDisjoint(source,root);
        AgentPaths.KeepDisjoint(nine,second);
        foreach (var pair in new[]{(nine,Required("EXE_NINE")),(second,Required("EXE_MANGEKYOU"))})
            _ = CoTracePlanBuilder.Source(pair.Item1,pair.Item2);
        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_C1_TRACE_REPORT_DIR") is { Length: > 0 } report)
        {
            string full = Path.GetFullPath(report);
            Require(Path.IsPathFullyQualified(report) && Path.GetPathRoot(full)!.Equals(@"D:\",StringComparison.OrdinalIgnoreCase),"D-drive report required.");
            _ = CoTracePlanBuilder.Root(Path.GetDirectoryName(full)!);
            foreach (string source in new[]{nine,second}) AgentPaths.KeepDisjoint(source,full);
            AgentPaths.KeepDisjoint(root,full);
            if (Directory.Exists(full)) _ = CoTracePlanBuilder.Root(full);
        }
        return root;
    }

    private static void Require(bool ok,string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    // Inspect the complete test type, including compiler-generated local functions,
    // closures and state machines. Resolve metadata tokens rather than scanning IL text.
    private static void AuditIl(MethodBase? entry = null)
    {
        static void Inspect(Type? t)
        {
            if (t == null) return;
            if (t.HasElementType) { Inspect(t.GetElementType()); return; }
            if (t.IsGenericType)
            {
                foreach (var x in t.GetGenericArguments()) Inspect(x);
                t = t.GetGenericTypeDefinition();
            }
            string name = t.FullName ?? t.Name;
            if (t == typeof(CoTraceArchiveRead)) return; // report DTO only
            Require(!Regex.IsMatch(name,@"GameScanner|ExtractionService|CatalogArchives|LegacyArchives|OfficialTools|Archive|Xp3|Qlie|Softpal|Yuris|Siglus|HxV4",RegexOptions.IgnoreCase),
                "Native extraction reference in real-trace IL.");
        }
        var codes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(OpCode)).Select(f => (OpCode)f.GetValue(null)!)
            .GroupBy(o => (ushort)o.Value).ToDictionary(g => g.Key,g => g.First());
        const BindingFlags flags = BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance|BindingFlags.DeclaredOnly;
        var visited = new HashSet<MethodBase>();
        var testAssembly = typeof(TopicCTraceRealSampleTests).Assembly;
        static void InspectReflection(MethodBase member)
        {
            Type? type = member.DeclaringType;
            bool forbidden = type == typeof(Assembly) && (member.Name.StartsWith("Load",StringComparison.Ordinal) ||
                member.Name is "UnsafeLoadFrom" or "GetType") ||
                type == typeof(Type) && member.Name is "GetType" or "InvokeMember" ||
                type != null && typeof(MethodBase).IsAssignableFrom(type) && member.Name == "Invoke" ||
                type == typeof(Delegate) && member.Name == "DynamicInvoke" ||
                type == typeof(Activator) && member.Name == "CreateInstance";
            Require(!forbidden,"Reflection invocation is forbidden in real-trace IL.");
        }
        static void InspectLiteral(string value)
        {
            // Archive labels and filenames are legitimate observations. Reject
            // qualified native reader type names and specific reflection targets.
            Require(!Regex.IsMatch(value,@"\A(?:GameScanner|ExtractionService|CatalogArchives|LegacyArchives|OfficialTools)\z",RegexOptions.IgnoreCase) &&
                !Regex.IsMatch(value,@"(?:BlueBox\.(?:Core|Desktop|Cli)\.)[A-Za-z0-9_.]*(?:Archive|Xp3|Qlie|Softpal|Yuris|Siglus|HxV4|GameScanner|ExtractionService|OfficialTools)[A-Za-z0-9_.]*",RegexOptions.IgnoreCase),
                "Native reflection target in real-trace IL.");
        }
        void Visit(MethodBase? method)
        {
            if (method == null || method.Module.Assembly != testAssembly || !visited.Add(method)) return;
            Type type = method.DeclaringType!;
            Inspect(type);
            Visit(type.TypeInitializer);
                if (method is MethodInfo info) Inspect(info.ReturnType);
                foreach (var param in method.GetParameters()) Inspect(param.ParameterType);
                var body = method.GetMethodBody();
                if (body == null) return;
                foreach (var local in body.LocalVariables) Inspect(local.LocalType);
                foreach (var clause in body.ExceptionHandlingClauses)
                    if (clause.Flags == ExceptionHandlingClauseOptions.Clause) Inspect(clause.CatchType);
                byte[] il = body.GetILAsByteArray()!;
                for (int i = 0; i < il.Length;)
                {
                    ushort op = il[i++];
                    if (op == 0xfe) op = (ushort)(0xfe00 | il[i++]);
                    switch (codes[op].OperandType)
                    {
                        case OperandType.InlineField:
                        case OperandType.InlineMethod:
                        case OperandType.InlineType:
                        case OperandType.InlineTok:
                            var member = method.Module.ResolveMember(BitConverter.ToInt32(il,i),
                                type.GetGenericArguments(),method.IsGenericMethod ? method.GetGenericArguments() : null);
                            Inspect(member as Type ?? member?.DeclaringType);
                            if (member is FieldInfo fi)
                            {
                                Inspect(fi.FieldType);
                                Visit(fi.DeclaringType?.TypeInitializer);
                            }
                            if (member is MethodInfo mi)
                            {
                                Inspect(mi.ReturnType);
                                foreach (Type arg in mi.GetGenericArguments()) Inspect(arg);
                            }
                            if (member is MethodBase mb)
                            {
                                InspectReflection(mb);
                                foreach (var param in mb.GetParameters()) Inspect(param.ParameterType);
                                // Includes calls, constructors, ldftn/ldvirtftn
                                // delegates and helpers outside the trace test type.
                                Visit(mb);
                            }
                            i += 4; break;
                        case OperandType.InlineNone: break;
                        case OperandType.ShortInlineBrTarget:
                        case OperandType.ShortInlineI:
                        case OperandType.ShortInlineVar: i++; break;
                        case OperandType.InlineVar: i += 2; break;
                        case OperandType.InlineI8:
                        case OperandType.InlineR: i += 8; break;
                        case OperandType.InlineSwitch: i += checked(4 + BitConverter.ToInt32(il,i)*4); break;
                        case OperandType.InlineSig: throw new InvalidDataException("Indirect IL invocation is forbidden.");
                        case OperandType.InlineBrTarget:
                        case OperandType.InlineI:
                        case OperandType.ShortInlineR: i += 4; break;
                        case OperandType.InlineString:
                            InspectLiteral(method.Module.ResolveString(BitConverter.ToInt32(il,i)));
                            i += 4;
                            break;
                        default: throw new InvalidDataException("Unknown IL operand.");
                    }
                    Require(i <= il.Length,"Truncated IL.");
                }
        }
        void Walk(Type type)
        {
            foreach (var field in type.GetFields(flags)) Inspect(field.FieldType);
            Visit(type.TypeInitializer);
            foreach (MethodBase method in type.GetMethods(flags).Cast<MethodBase>().Concat(type.GetConstructors(flags)))
                Visit(method);
            foreach (var nested in type.GetNestedTypes(flags)) Walk(nested);
        }
        if (entry == null) Walk(typeof(TopicCTraceRealSampleTests));
        else Visit(entry);
    }

    private static string Snapshot(string root)
    {
        IEnumerable<FileSystemInfo> Walk(DirectoryInfo dir)
        {
            yield return dir;
            foreach (var item in dir.EnumerateFileSystemInfos().OrderBy(x => x.Name,StringComparer.Ordinal))
            {
                if (item is DirectoryInfo sub && (item.Attributes & FileAttributes.ReparsePoint) == 0)
                    foreach (var nested in Walk(sub)) yield return nested;
                else yield return item;
            }
        }
        return string.Join('\n',Walk(new(root)).Select(item =>
        {
            bool link = (item.Attributes & FileAttributes.ReparsePoint) != 0;
            string acl = "";
            if (!link && (item is DirectoryInfo || Path.GetDirectoryName(item.FullName) == root))
            {
                var security = item is DirectoryInfo d ? (FileSystemSecurity)d.GetAccessControl() : ((FileInfo)item).GetAccessControl();
                acl = security.GetSecurityDescriptorSddlForm(AccessControlSections.Access|AccessControlSections.Owner|AccessControlSections.Group);
            }
            return $"{Path.GetRelativePath(root,item.FullName)}|{item.Attributes}|{(item is FileInfo f ? f.Length : 0)}|{item.LastWriteTimeUtc.Ticks}|{acl}";
        }));
    }

    private static (int Packages,int Registered) Profiles()
    {
        using var mappings = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppContainer\Mappings");
        int registered = 0;
        foreach (string id in mappings?.GetSubKeyNames() ?? [])
        {
            using var key = mappings!.OpenSubKey(id);
            if (key?.GetValue("Moniker") is string name && name.StartsWith(CoTraceStep.Prefix,StringComparison.OrdinalIgnoreCase))
                registered++;
        }
        string packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Packages");
        return (Directory.EnumerateDirectories(packages,CoTraceStep.Prefix+"*").Count(),registered);
    }

    private static void Clean(string stage,string[] exes)
    {
        bool NoProcess()
        {
            foreach (string name in exes.Concat(["BlueBox.CoTrace.x86","BlueBox.CoTrace.x64","BlueBox.CoWorker.x86"]))
            {
                var processes = Process.GetProcessesByName(name);
                try { if (processes.Any(p => !p.HasExited)) return false; }
                finally { foreach (var p in processes) p.Dispose(); }
            }
            return true;
        }
        Require(SpinWait.SpinUntil(NoProcess,3000) && Profiles() == (0,0),"Process or profile residue.");
        Require(!Directory.Exists(stage) || !Directory.EnumerateFileSystemEntries(stage).Any(path =>
            Path.GetFileName(path) != "steps" || !Directory.Exists(path) || Directory.EnumerateFileSystemEntries(path).Any()),"Stage or lease residue.");
    }

    private static void Privacy(CoTracePlan plan,CoTraceReport report)
    {
        byte[] json = report.ToUtf8();
        string user = Environment.UserName;
        string folder = Path.GetFileName(plan.SourceRoot);
        Require(json.Length <= 131072,"Report size check failed.");
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        void InspectStrings(System.Text.Json.JsonElement element)
        {
            switch (element.ValueKind)
            {
                case System.Text.Json.JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject()) InspectStrings(property.Value);
                    break;
                case System.Text.Json.JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray()) InspectStrings(item);
                    break;
                case System.Text.Json.JsonValueKind.String:
                    string value = element.GetString()!;
                    Require((user.Length == 0 || !Regex.IsMatch(value,@"(?<![\p{L}\p{N}_])"+Regex.Escape(user)+@"(?![\p{L}\p{N}_])",RegexOptions.IgnoreCase)) &&
                        !Regex.IsMatch(value,@"[a-z]:[\\/]|\.trace-|S-1-15-",RegexOptions.IgnoreCase) &&
                        !value.Contains(folder,StringComparison.OrdinalIgnoreCase),"Report privacy check failed.");
                    break;
            }
        }
        InspectStrings(doc.RootElement);
    }

    internal static void AssertPositiveArchiveReads(CoTracePlan plan,CoTraceReport report)
    {
        Privacy(plan,report);
        Require(report.StopReason != "error" && report.Diagnostics.UnhandledException == null &&
            report.Target.ExitCode is not >= 0xC0000000,"Target crashed or observation failed.");
        Require(report.Target.Arch == "x86" && report.LoadedModules.Any(m => !m.IsSystem),"No x86 target module evidence.");
        var files = plan.Files.Where(f => f.Kind == "archive").ToDictionary(f => f.RelativePath,StringComparer.OrdinalIgnoreCase);
        Require(report.ArchiveReads.Any(r => files.ContainsKey(r.RelativePath) &&
            r.TotalReadCalls >= 1 && r.TotalBytesRead > 0 && r.Clusters.Length >= 1),"No positive selected archive read.");
        int verified = 0;
        foreach (var read in report.ArchiveReads)
        foreach (var cluster in read.Clusters)
        {
            if (string.IsNullOrEmpty(cluster.FilePrefixHex)) continue;
            Require(files.TryGetValue(read.RelativePath,out var file),"Read report names an unselected file.");
            using var stream = File.OpenRead(file!.SourcePath);
            Require(cluster.Offset >= 0 && cluster.Offset < stream.Length,"Read offset outside source.");
            stream.Position = cluster.Offset;
            byte[] bytes = new byte[(int)Math.Min(16,stream.Length-cluster.Offset)];
            stream.ReadExactly(bytes);
            Require(Convert.ToHexString(bytes).Equals(cluster.FilePrefixHex,StringComparison.OrdinalIgnoreCase),"File prefix mismatch.");
            verified++;
        }
        Require(verified > 0,"No source prefix was available for comparison.");
    }

    internal static void Run(string root,Action<string,Action> test)
    {
        string nine = Required("SAMPLE_NINE");
        string second = Required("SAMPLE_MANGEKYOU");
        string exe1 = Required("EXE_NINE"), exe2 = Required("EXE_MANGEKYOU");
        string[] exes = [Path.GetFileNameWithoutExtension(exe1),Path.GetFileNameWithoutExtension(exe2)];
        string artifacts = Path.GetDirectoryName(root)!;
        while (Path.GetFileName(artifacts) != "artifacts")
            artifacts = Path.GetDirectoryName(artifacts)!;
        string images = Path.Combine(artifacts,"co-trace");
        string stage = Path.Combine(root,"stage");
        string? output = Environment.GetEnvironmentVariable("BLUEBOX_TEST_C1_TRACE_REPORT_DIR");
        if (output != null) Directory.CreateDirectory(output);
        Clean(stage,exes);
        string before = Snapshot(nine) + "\n" + Snapshot(second);
        var frozen = new List<CoTraceSampleFile>();
        bool audited = false;
        void Save(string name,byte[] json)
        {
            if (output == null) return;
            File.WriteAllBytes(Path.Combine(output,name+".json"),json);
        }
        void SaveFailure(string label,string phase,Exception error,string? code = null)
        {
            // Preserve the exception category and HRESULT, keeping arbitrary OS
            // message text (which may include a source path) out of evidence.
            string? reason = error is InvalidOperationException &&
                error.Message is "Report privacy check failed." or "Report size check failed." or
                    "No positive selected archive read." or "Target crashed or observation failed." or
                    "Process or profile residue." or "Stage or lease residue." or
                    "File prefix mismatch." or "No source prefix was available for comparison."
                ? error.Message : null;
            try
            {
                Save(label+"-"+phase+"-failure",System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
                {
                    label,phase,errorType=error.GetType().Name,hresult=$"0x{error.HResult:x8}",
                    reason,code=CoTraceHost.SafeStageCode(code)
                }));
            }
            catch (Exception saveError) when (saveError is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // An unavailable evidence volume cannot turn failure into success.
                Console.WriteLine($"Trace evidence write failed for {label}/{phase}: {saveError.GetType().Name}");
            }
        }
        CoTraceReport Observe(CoTracePlan plan,CoTraceLimits limits,string label)
        {
            Require(audited,"IL isolation audit did not pass.");
            frozen.AddRange(plan.Files);
            string phase = "preflight";
            string? nativeCode = null;
            var binding = new CoTaskBinding("scan","test","",Path.Combine(root,"unpublished"),plan.SourceRoot,0,"test","",stage,
                new(),[CoTraceContract.Action],new(TimeSpan.FromMinutes(2),8,1024,4,1))
            {
                TracePlan = plan,TraceLimits = limits,Components = new() { [CoTraceContract.Component] = plan.Files[0].SourcePath }
            };
            try
            {
                Clean(stage,exes);
                phase = "prepare";
                using var worker = new CoWorkerHost(Path.Combine(root,"absent-worker"),stage,
                    allowCoWorkerAppContainerProfile:true,traceDir:images,traceLimits:limits);
                using var task = new CoTaskPolicy(binding,worker);
                Require(worker.AvailabilityError == "worker-missing" && worker.TraceAvailabilityError == null &&
                    worker.ActualProcessStartCount == 0,"Isolation executors are not separated.");
                phase = "authorize";
                Require(task.Decide(true,[],[CoTraceContract.Action],CoWritePolicy.StageOnly,false,[CoTraceContract.Component]),"Read-only authorization rejected.");
                phase = "invoke";
                var reply = task.HandleAsync(new CoTaskCommand("invoke",task.TaskId,"observe",ToolId:CoTraceContract.Action))
                    .GetAwaiter().GetResult();
                nativeCode = reply.Code;
                var now = task.Snapshot();
                phase = "save-status";
                Save(label+"-status",System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
                {
                    reply.Ok,reply.Code,launchCode=CoTraceHost.SafeStageCode(reply.Code),now.EffectiveMode,now.CanCommit,worker.AvailabilityError,worker.TraceAvailabilityError,
                    worker.ActualProcessStartCount, plan.TotalBytes, samples=plan.Files.Select(f=>new {f.RelativePath,f.Bytes,f.Kind,f.Sha256}),
                    plan.Warnings
                }));
                if (reply.Step?.TraceReport is { } report)
                {
                    phase = "privacy";
                    Privacy(plan,report);
                    phase = "save-report";
                    Save(label,report.ToUtf8());
                }
                phase = "receipt";
                Require(now.EffectiveMode == "trace-only" && !now.CanCommit && now.Packages.Length == 0 &&
                    worker.ActualProcessStartCount == 0 && !Directory.Exists(binding.PlannedOutputRoot),"Isolation state diverged.");
                Require(reply.Ok && reply.Step?.TraceReport != null,"Trace invocation failed: "+reply.Code);
                return reply.Step!.TraceReport!;
            }
            catch (Exception error)
            {
                SaveFailure(label,phase,error,nativeCode);
                throw;
            }
            finally
            {
                try { Clean(stage,exes); }
                catch (Exception error)
                {
                    SaveFailure(label,"cleanup",error,nativeCode);
                    throw;
                }
            }
        }
        void Attempt(string label,List<string> failures,Action action)
        {
            try { action(); }
            catch (Exception error)
            {
                SaveFailure(label,"validation",error);
                string reason = error is InvalidOperationException && error.Message.StartsWith("Trace invocation failed:",StringComparison.Ordinal)
                    ? error.Message : error.GetType().Name;
                failures.Add(label+": "+reason);
            }
        }
        static void Ambiguous(string source)
        {
            try { CoTracePlanBuilder.Build(source); }
            catch (InvalidDataException e) when (e.Message == "ambiguous-executable") { return; }
            throw new InvalidOperationException("Ambiguous executable was accepted.");
        }
        test("C1 real / mechanical IL audit and empty-report rejection", () =>
        {
            AuditIl();
            bool indirectRejected = false;
            try { AuditIl(typeof(TopicCTraceIlNegativeFixture).GetMethod(nameof(TopicCTraceIlNegativeFixture.Indirect),
                BindingFlags.Static|BindingFlags.NonPublic)!); }
            catch (InvalidOperationException e) when (e.Message == "Native extraction reference in real-trace IL.") { indirectRejected = true; }
            Require(indirectRejected,"Indirect native extraction reference accepted.");
            bool reflectionRejected = false;
            try { AuditIl(typeof(TopicCTraceIlNegativeFixture).GetMethod(nameof(TopicCTraceIlNegativeFixture.Reflect),
                BindingFlags.Static|BindingFlags.NonPublic)!); }
            catch (InvalidOperationException e) when (e.Message is "Native reflection target in real-trace IL." or
                "Reflection invocation is forbidden in real-trace IL.") { reflectionRejected = true; }
            Require(reflectionRejected,"Native reflection target accepted.");
            var plan = new CoTracePlan(nine,exe1,new string('a',64),CoTraceArch.X86,[],0,[]);
            var empty = new CoTraceReport("exited",1,new(exe1,"0123456789ab","x86",0),
                [new("fixture.dll",1,false)],[],[],new(null,0,0,0,0),[]);
            bool rejected = false;
            try { AssertPositiveArchiveReads(plan,empty); }
            catch (InvalidOperationException e) when (e.Message == "No positive selected archive read.") { rejected = true; }
            Require(rejected,"Empty read report accepted.");
            string testFile = Path.Combine(root,"synthetic.pak");
            byte[] bytes = Enumerable.Range(0,16).Select(i=>(byte)i).ToArray();
            File.WriteAllBytes(testFile,bytes);
            var positivePlan = plan with { SourceRoot=root, Files=[new("synthetic.pak",testFile,bytes.Length,
                SafeFiles.HashFile(testFile),"archive")] };
            var positive = empty with { ArchiveReads=[new("synthetic.pak",bytes.Length,1,16,
                [new(0,0,16,1,16,"header-probe","file","fixture.exe",Convert.ToHexString(bytes))])] };
            AssertPositiveArchiveReads(positivePlan,positive);
            foreach (var bad in new[]{positive with { Target=positive.Target with { ExitCode=0xC0000142 } },
                positive with { Diagnostics=positive.Diagnostics with { UnhandledException="0xc0000005" } }})
            {
                bool crashRejected = false;
                try { AssertPositiveArchiveReads(positivePlan,bad); }
                catch (InvalidOperationException e) when (e.Message == "Target crashed or observation failed.") { crashRejected = true; }
                Require(crashRejected,"Read-then-crash report accepted.");
            }
            audited = true;
        });
        test("C1 real / sample one automatic and explicit read evidence", () =>
        {
            Require(audited,"IL audit failed.");
            var defaults = new CoTraceLimits();
            var failures = new List<string>();
            Attempt("nine-ambiguity",failures,() => Ambiguous(nine));
            Attempt("nine-auto",failures,() =>
            {
                var auto = CoTracePlanBuilder.Build(nine,exe1,limits:defaults);
                Require(auto.Files.Count(f => f.Kind == "archive") == 2 &&
                auto.Files.Any(f => f.RelativePath.StartsWith("plugin/",StringComparison.OrdinalIgnoreCase) && f.RelativePath.EndsWith(".dll",StringComparison.OrdinalIgnoreCase)) &&
                auto.Files.Any(f => f.RelativePath.EndsWith(".xp3.sig",StringComparison.OrdinalIgnoreCase)) &&
                auto.Warnings.Any(w => w.Contains("预算")),"Automatic sample one selection did not match.");
                Observe(auto,defaults,"nine-auto");
            });
            Attempt("nine-explicit",failures,() =>
            {
                var larger = defaults with { MaxSampleBytes = 1L << 30 };
                var explicitPlan = CoTracePlanBuilder.Build(nine,exe1,["data.xp3"],larger);
                AssertPositiveArchiveReads(explicitPlan,Observe(explicitPlan,larger,"nine-explicit"));
            });
            Require(failures.Count == 0,string.Join(" | ",failures));
        });
        test("C1 real / sample two nested package read evidence", () =>
        {
            Require(audited,"IL audit failed.");
            var failures = new List<string>();
            Attempt("mangekyou-ambiguity",failures,() => Ambiguous(second));
            Attempt("mangekyou-auto",failures,() =>
            {
                var limits = new CoTraceLimits();
                var plan = CoTracePlanBuilder.Build(second,exe2,limits:limits);
                Require(plan.Files.Where(f => f.Kind == "archive").Select(f => f.RelativePath)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(["GameData/data0.pack","GameData/data8.pack"]) &&
                    plan.Files.Any(f => f.RelativePath.Equals("DLL/key.fkey",StringComparison.OrdinalIgnoreCase)) &&
                    plan.Files.Any(f => f.RelativePath.StartsWith("DLL/",StringComparison.OrdinalIgnoreCase) && f.RelativePath.EndsWith(".dll",StringComparison.OrdinalIgnoreCase)) &&
                    plan.Warnings.Any(w => w.Contains("预算")),"Nested package selection did not match.");
                AssertPositiveArchiveReads(plan,Observe(plan,limits,"mangekyou-auto"));
            });
            Require(failures.Count == 0,string.Join(" | ",failures));
        });
        test("C1 real / source unchanged and zero residue", () =>
        {
            Require(before == Snapshot(nine)+"\n"+Snapshot(second),"Source metadata changed.");
            foreach (var file in frozen)
                Require(SafeFiles.HashFile(file.SourcePath).Equals(file.Sha256,StringComparison.OrdinalIgnoreCase),"Frozen source hash changed.");
            Clean(stage,exes);
            Require(!Directory.EnumerateFiles(root,"*.lease",SearchOption.AllDirectories).Any(),"Lease residue.");
            Save("source-audit",System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { frozenFiles=frozen.Count,
                metadataUnchanged=true,hashesUnchanged=true,profiles=0,processes=0,leases=0 }));
        });
    }
}

// Never runs extraction. The audit must discover the forbidden reference along
// the indirect helper path even though the production trace test never calls it.
internal static class TopicCTraceIlNegativeFixture
{
    internal static Type Indirect() => Hidden();
    internal static Type? Reflect() => Type.GetType("BlueBox.Core.GameScanner");
    private static Type Hidden() => typeof(GameScanner);
}


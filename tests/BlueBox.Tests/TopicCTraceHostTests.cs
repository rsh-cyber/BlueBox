using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BlueBox.Core;
using BlueBox.Desktop;
using Microsoft.Win32;

internal static class TopicCTraceHostTests
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateHardLinkW(string link, string existing, nint securityAttributes);

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException) { return; }
        throw new InvalidOperationException("invalid input accepted");
    }

    private static string Hash(string file) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));

    private static string Snapshot(string root)
    {
        var entries = new DirectoryInfo(root).EnumerateFileSystemInfos("*",SearchOption.AllDirectories)
            .Prepend(new DirectoryInfo(root)).OrderBy(f => f.FullName);
        return string.Join('\n', entries.Select(f =>
        {
            FileSystemSecurity security = f is FileInfo file ? file.GetAccessControl() : ((DirectoryInfo)f).GetAccessControl();
            return $"{f.FullName}:{security.GetSecurityDescriptorSddlForm(AccessControlSections.Access | AccessControlSections.Owner)}:" +
                (f is FileInfo ? Hash(f.FullName) : "");
        }));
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

    private static void Clean(string stage)
    {
        Check(SpinWait.SpinUntil(() => !new[] {"CoTraceFixture.x86","CoTraceFixture.x64","BlueBox.CoTrace.x86",
            "BlueBox.CoTrace.x64"}.Any(Running),2000),"live process");
        Check(Profiles() == (0,0),"profile residue");
        Check(!Directory.Exists(stage) || !Directory.EnumerateFileSystemEntries(stage).Any(p =>
            Path.GetFileName(p) != "steps" || Directory.EnumerateFileSystemEntries(p).Any()),"step residue");
    }

    internal static void Run(string root, Action<string,Action> test)
    {
        string artifacts = new DirectoryInfo(root).Parent!.FullName;
        while (Path.GetFileName(artifacts) != "artifacts")
            artifacts = Path.GetDirectoryName(artifacts) ?? throw new InvalidDataException("artifact-root-required");
        string images = Path.Combine(artifacts,"co-trace");
        string work = Directory.CreateDirectory(Path.Combine(root,Guid.NewGuid().ToString("N"))).FullName;
        string stage = Path.Combine(work,"stage");
        string Sample(string arch, string mode = "normal")
        {
            string dir = Directory.CreateDirectory(Path.Combine(work,Guid.NewGuid().ToString("N"))).FullName;
            string exe = $"CoTraceFixture.{arch}.exe";
            File.Copy(Path.Combine(images,"fixtures",exe),Path.Combine(dir,exe));
            File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                arch == "x86" ? "SysWOW64" : "System32","version.dll"),Path.Combine(dir,$"fixture_module.{arch}.dll"));
            File.WriteAllText(Path.Combine(dir,"mode.txt"),mode,Encoding.ASCII);
            var bytes = Enumerable.Range(0,8192).Select(i => (byte)((i * 7 + i / 256 + 42) % 256)).ToArray();
            File.WriteAllBytes(Path.Combine(dir,"sample.pak"),bytes);
            File.WriteAllBytes(Path.Combine(dir,"mapped.pak"),bytes);
            return dir;
        }
        string source86 = Sample("x86"), source64 = Sample("x64"), hanging = Sample("x64","hang");
        string State() => Snapshot(source86) + Snapshot(source64) + Snapshot(hanging);
        string baseline = State();
        var x86 = CoTracePlanBuilder.Build(source86);
        var x64 = CoTracePlanBuilder.Build(source64);
        var hang = CoTracePlanBuilder.Build(hanging);
        ClusterCases(test,x86);
        test("C1 trace / nested primary packages precede generic files, companion keys remain available", () =>
        {
            string dir = Sample("x86");
            File.Delete(Path.Combine(dir,"sample.pak"));
            File.Delete(Path.Combine(dir,"mapped.pak"));
            string data = Directory.CreateDirectory(Path.Combine(dir,"GameData")).FullName;
            string dll = Directory.CreateDirectory(Path.Combine(dir,"DLL")).FullName;
            File.WriteAllBytes(Path.Combine(dir,"same.pack"),new byte[1024]);
            File.WriteAllBytes(Path.Combine(data,"same.pack"),new byte[2048]);
            File.WriteAllBytes(Path.Combine(dir,"config.dat"),[1]);
            File.WriteAllBytes(Path.Combine(data,"version.bin"),[1]);
            File.WriteAllBytes(Path.Combine(dll,"key.fkey"),[1]);
            File.WriteAllBytes(Path.Combine(dll,"license.key"),[1]);
            File.WriteAllBytes(Path.Combine(dir,"same.pack.sig"),[1]);
            var auto = CoTracePlanBuilder.Build(dir);
            Check(auto.Files.Where(f => f.Kind == "archive").Select(f => f.RelativePath)
                .SequenceEqual(["same.pack","GameData/same.pack"]),"nested priority and path identity");
            var explicitPlan = CoTracePlanBuilder.Build(dir, archiveRelativePaths:["GameData/same.pack"]);
            foreach (var plan in new[]{ auto, explicitPlan })
                Check(new[]{"DLL/key.fkey","DLL/license.key","same.pack.sig"}.All(name =>
                    plan.Files.Any(f => f.Kind == "companion" && f.RelativePath == name)),"key companions");
        });
        test("C1 trace / boot archive priority and four primary package limit", () =>
        {
            string dir = Sample("x86");
            string data = Directory.CreateDirectory(Path.Combine(dir, "Data")).FullName;
            File.WriteAllBytes(Path.Combine(dir, "data.xp3"), new byte[128 << 10]);
            File.WriteAllBytes(Path.Combine(dir, "PATCH.xp3"), new byte[64 << 10]);
            File.WriteAllBytes(Path.Combine(dir, "system.arc"), new byte[4 << 10]);
            File.WriteAllBytes(Path.Combine(data, "data2.pack"), new byte[2 << 10]);
            File.WriteAllBytes(Path.Combine(dir, "uipsd.xp3"), [1]);
            File.WriteAllBytes(Path.Combine(dir, "config.dat"), [1]);
            File.WriteAllBytes(Path.Combine(data, "version.bin"), [1]);
            var plan = CoTracePlanBuilder.Build(dir);
            Check(plan.Files.Where(f => f.Kind == "archive").Select(f => f.RelativePath)
                .SequenceEqual(["data.xp3", "PATCH.xp3", "Data/data2.pack", "system.arc"]) &&
                plan.Files.Any(f => f.Kind == "companion" && f.RelativePath == "config.dat") &&
                plan.Files.All(f => f.RelativePath != "Data/version.bin"), "Boot priorities or primary cap drifted.");
        });
        test("C1 trace / reserve exact companion bytes before selecting fitting archives", () =>
        {
            string dir = Sample("x86");
            File.Delete(Path.Combine(dir, "sample.pak"));
            File.Delete(Path.Combine(dir, "mapped.pak"));
            long exeBytes = new FileInfo(Path.Combine(dir, "CoTraceFixture.x86.exe")).Length;
            long companionBytes = new FileInfo(Path.Combine(dir, "fixture_module.x86.dll")).Length +
                new FileInfo(Path.Combine(dir, "mode.txt")).Length;
            File.WriteAllBytes(Path.Combine(dir, "startup.ini"), new byte[32 << 10]);
            File.WriteAllBytes(Path.Combine(dir, "config.dat"), [1]);
            companionBytes += 32 << 10;
            var caps = new CoTraceLimits(MaxSampleBytes: 1L << 20);
            long archiveBudget = caps.MaxSampleBytes - exeBytes - companionBytes;
            Check(archiveBudget > 0 && archiveBudget <= int.MaxValue, "Fixture exceeds budget.");
            using (var f = File.Create(Path.Combine(dir, "data.xp3"))) f.SetLength(archiveBudget + 1);
            using (var f = File.Create(Path.Combine(dir, "patch.xp3"))) f.SetLength(archiveBudget);
            var plan = CoTracePlanBuilder.Build(dir, limits: caps);
            Check(plan.Files.Where(f => f.Kind == "archive").Select(f => f.RelativePath).SequenceEqual(["patch.xp3"]) &&
                plan.Files.Where(f => f.Kind == "companion").Sum(f => f.Bytes) == companionBytes &&
                plan.TotalBytes == caps.MaxSampleBytes &&
                plan.Files.All(f => f.RelativePath != "config.dat") &&
                plan.Warnings.Contains("存在超出剩余样本预算的封包，已跳过。"),
                "Archive selection displaced the reserved companions.");
            // Explicit archive selection remains prior to companion allocation.
            var explicitPlan = CoTracePlanBuilder.Build(dir, archiveRelativePaths: ["data.xp3"], limits: caps);
            Check(explicitPlan.Files[1] is { Kind: "archive", RelativePath: "data.xp3" } &&
                explicitPlan.TotalBytes <= caps.MaxSampleBytes, "Explicit choice lost precedence.");
        });
        test("C1 trace / generic fallback depends on actual primary selection and avoids duplicate dat", () =>
        {
            string dir = Sample("x86");
            File.Delete(Path.Combine(dir, "sample.pak"));
            File.Delete(Path.Combine(dir, "mapped.pak"));
            File.WriteAllBytes(Path.Combine(dir, "data.dat"), new byte[4096]);
            File.WriteAllBytes(Path.Combine(dir, "patch.bin"), new byte[2048]);
            File.WriteAllBytes(Path.Combine(dir, "config.dat"), [1]);
            var caps = new CoTraceLimits(MaxSampleBytes: 1L << 20);
            using (var f = File.Create(Path.Combine(dir, "data.xp3"))) f.SetLength(caps.MaxSampleBytes + 1);
            var fallback = CoTracePlanBuilder.Build(dir, limits: caps);
            Check(fallback.Files.Where(f => f.Kind == "archive").Select(f => f.RelativePath)
                .SequenceEqual(["data.dat", "patch.bin"]) &&
                fallback.Files.Count(f => f.RelativePath == "data.dat") == 1 &&
                fallback.Files.Any(f => f.Kind == "companion" && f.RelativePath == "config.dat"), "Generic fallback or duplicate dat.");
            File.WriteAllBytes(Path.Combine(dir, "one.pak"), [1,2,3]);
            var primary = CoTracePlanBuilder.Build(dir, limits: caps);
            Check(primary.Files.Where(f => f.Kind == "archive").Select(f => f.RelativePath).SequenceEqual(["one.pak"]) &&
                primary.Files.Any(f => f.Kind == "companion" && f.RelativePath == "data.dat") &&
                primary.Files.Any(f => f.Kind == "companion" && f.RelativePath == "config.dat") &&
                primary.Files.All(f => f.RelativePath != "patch.bin"), "Generic files supplemented a selected primary.");
        });
        test("C1 trace / companion file count and byte caps and widened validated defaults", () =>
        {
            var caps = new CoTraceLimits();
            Check(caps.TimeoutMs == 15000 && caps.MaxSampleBytes == (2L << 30), "Default trace limits.");
            (caps with { TimeoutMs = 500, MaxSampleBytes = 4L << 30 }).Validate();
            Reject(() => (caps with { TimeoutMs = 15001 }).Validate());
            Reject(() => (caps with { TimeoutMs = 499 }).Validate());
            Reject(() => (caps with { MaxSampleBytes = (4L << 30) + 1 }).Validate());
            Reject(() => (caps with { MaxSampleBytes = (1L << 20) - 1 }).Validate());
            string dir = Sample("x86");
            using (var f = File.Create(Path.Combine(dir, "huge.dll"))) f.SetLength((128L << 20) + 1);
            for (int i = 0; i < 130; i++) File.WriteAllBytes(Path.Combine(dir, $"config-{i:000}.ini"), [1]);
            var plan = CoTracePlanBuilder.Build(dir);
            Check(plan.Files.Count(f => f.Kind == "companion") == 128 &&
                plan.Files.Where(f => f.Kind == "companion").Sum(f => f.Bytes) <= (128L << 20) &&
                plan.Files.All(f => f.RelativePath != "huge.dll") &&
                plan.Files.Any(f => f.Kind == "companion" && f.RelativePath == "fixture_module.x86.dll") &&
                plan.Warnings.Any(w => w.Contains("伴随文件")), "Companion bounds drifted.");
        });
        test("C1 trace / bounded data directory and junction exclusion", () =>
        {
            string dir = Sample("x86");
            string data = Directory.CreateDirectory(Path.Combine(dir,"Data")).FullName;
            for (int i = 0; i < 4100; i++) File.WriteAllBytes(Path.Combine(data,$"{i:0000}.pack"),[1]);
            string link = Path.Combine(dir,"GameData");
            Task045EngineUpdateHardeningTests.CreateJunction(link, source64);
            try
            {
                var plan = CoTracePlanBuilder.Build(dir);
                Check(plan.Warnings.Any(w => w.Contains("扫描上限")) &&
                    plan.Files.All(f => !f.RelativePath.StartsWith("GameData/")) &&
                    plan.Files.Count(f => f.Kind == "archive") == 4,"bounded inventory");
            }
            finally { Directory.Delete(link); }
        });
        test("C1 trace / irrelevant files do not exhaust archive candidate cap", () =>
        {
            string dir = Sample("x86");
            File.Delete(Path.Combine(dir,"sample.pak"));
            File.Delete(Path.Combine(dir,"mapped.pak"));
            string data = Directory.CreateDirectory(Path.Combine(dir,"Data")).FullName;
            for (int i = 0; i < 4100; i++) File.WriteAllText(Path.Combine(data,$"{i:0000}.txt"),"");
            File.WriteAllBytes(Path.Combine(data,"zz-final.pack"),[1,2,3]);
            var plan = CoTracePlanBuilder.Build(dir);
            Check(plan.Files.Any(f => f.Kind == "archive" && f.RelativePath == "Data/zz-final.pack") &&
                !plan.Warnings.Any(w => w.Contains("扫描上限")),"unrelated files exhausted candidate cap");
        });
        PortableTraceCases(work, images, artifacts, test);
        test("C1 trace / PE selection, limits, frozen hashes and companions", () =>
        {
            Check(x86.Arch == CoTraceArch.X86 && x64.Arch == CoTraceArch.X64 &&
                JsonSerializer.Serialize(x86.Arch) == "\"x86\"" && JsonSerializer.Serialize(x64.Arch) == "\"x64\"","architecture");
            foreach (var plan in new[]{ x86,x64 })
                Check(plan.Files.Count(f => f.Kind == "archive") == 2 && plan.Files.Count(f => f.Kind == "companion") == 2 &&
                    plan.Files.All(f => f.Sha256 == Hash(f.SourcePath)) && plan.Files.Sum(f => f.Bytes) == plan.TotalBytes,"selection");
            string dir = Sample("x86");
            File.Copy(Path.Combine(dir,"fixture_module.x86.dll"),Path.Combine(dir,"bad.exe"));
            File.WriteAllText(Path.Combine(dir,"broken.exe"),"MZ");
            File.Copy(x86.Files[0].SourcePath,Path.Combine(dir,"setup.exe"));
            Directory.CreateDirectory(Path.Combine(dir,"plugins"));
            File.WriteAllText(Path.Combine(dir,"plugins","one.ini"),"[config]");
            using (var file = File.Create(Path.Combine(dir,"large.pak"))) file.SetLength(2 << 20);
            var budget = new CoTraceLimits(MaxSampleBytes: 1 << 20);
            var auto = CoTracePlanBuilder.Build(dir,limits:budget);
            Check(auto.Warnings.Length > 0 && auto.Files.Any(f => f.RelativePath == "plugins/one.ini") &&
                auto.Files.Count(f => f.Kind == "archive") == 2 && auto.TotalBytes <= budget.MaxSampleBytes,"auto budget");
            Reject(() => CoTracePlanBuilder.Build(dir,"bad.exe"));
            Reject(() => CoTracePlanBuilder.Build(dir,"broken.exe"));
            Reject(() => CoTracePlanBuilder.Build(dir,archiveRelativePaths:["../large.pak"]));
            Reject(() => CoTracePlanBuilder.Build(dir,archiveRelativePaths:["large.pak"],limits:budget));
            Reject(() => CoTracePlanBuilder.Build(@"\\server\share"));
            Reject(() => new CoTraceLimits(MaxEvents: 15).Validate());
            string link = Path.Combine(dir,"junction");
            Task045EngineUpdateHardeningTests.CreateJunction(link,source64);
            try
            {
                Reject(() => CoTracePlanBuilder.Build(link));
                Reject(() => CoTracePlanBuilder.Build(dir,archiveRelativePaths:["junction/sample.pak"]));
            }
            finally { Directory.Delete(link); }
        });
        test("C1 trace / NTFS hard link rejected at selection and after freezing identical content", () =>
        {
            string dir = Sample("x64");
            var frozen = CoTracePlanBuilder.Build(dir);
            string file = Path.Combine(dir,"sample.pak");
            string outside = Path.Combine(work,"outside.pak");
            File.Move(file,outside);
            Check(CreateHardLinkW(file,outside,0), $"CreateHardLinkW failed: {Marshal.GetLastWin32Error()}");
            try
            {
                using (var handle = File.OpenRead(file))
                    Check(ProbeSource.WindowsLinkCount(handle.SafeFileHandle) == 2, "hard link fixture");
                Check(Hash(file) == frozen.Files.Single(f => f.RelativePath == "sample.pak").Sha256,"hash changed");
                bool rejected = false;
                try { CoTracePlanBuilder.Build(dir,archiveRelativePaths:["sample.pak"]); }
                catch (InvalidDataException e) when (e.Message == "unsafe-sample-path") { rejected = true; }
                using var host = new CoTraceHost(images,stage);
                host.SetProfileConsent(true);
                var result = host.RunAsync(frozen).GetAwaiter().GetResult();
                Check(rejected && result is { Code:"input-changed", Ok:false, ProcessId:0, Report:null },
                    $"hard link selection rejected={rejected}, host={result.Code}");
            }
            finally
            {
                File.Delete(file);
                File.Move(outside,file);
            }
            Clean(stage);
        });
        test("C1 trace / image pinning, tampering, manifest and WS2_32 rejection", () =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(work,"images")).FullName;
            foreach (var f in Directory.GetFiles(images)) File.Copy(f,Path.Combine(dir,Path.GetFileName(f)));
            var image = new CoTraceImage(dir);
            foreach (var arch in Enum.GetValues<CoTraceArch>()) Check(image.OpenPinned(arch).Length > 4096,"image size");
            string exe = Path.Combine(dir,CoTraceImage.Name(CoTraceArch.X86));
            byte[] bytes = File.ReadAllBytes(exe);
            bytes[^1] ^= 1;
            File.WriteAllBytes(exe,bytes);
            Reject(() => image.OpenPinned(CoTraceArch.X86));
            string path = Path.Combine(dir,"source.json");
            var doc = JsonNode.Parse(File.ReadAllText(path))!;
            var entry = doc["x86"]!;
            entry["binarySha256"] = Hash(exe);
            File.WriteAllText(path,doc.ToJsonString());
            Reject(() => image.OpenPinned(CoTraceArch.X86));
            File.Delete(path);
            Reject(() => new CoTraceImage(dir));
            File.Copy(x86.Files[0].SourcePath,exe,true);
            entry["binarySha256"] = Hash(exe);
            entry["bytes"] = new FileInfo(exe).Length;
            Check(Encoding.ASCII.GetString(File.ReadAllBytes(exe)).Contains("WS2_32.dll",StringComparison.OrdinalIgnoreCase),"fixture import");
            File.WriteAllText(path,doc.ToJsonString());
            Reject(() => new CoTraceImage(dir));
        });
        test("C1 trace / prior consent required", () =>
        {
            using var host = new CoTraceHost(images,stage);
            Check(host.RunAsync(x86).GetAwaiter().GetResult() is { Ok:false, Code:"profile-consent-required", ProcessId:0 },"gate");
            Clean(stage);
        });
        test("C1 trace / changed sample and disk floor rejected before launch", () =>
        {
            string dir = Sample("x86");
            var changed = CoTracePlanBuilder.Build(dir);
            using (var file = File.OpenWrite(Path.Combine(dir,"sample.pak"))) file.WriteByte(255);
            using var host = new CoTraceHost(images,stage);
            host.SetProfileConsent(true);
            Check(host.RunAsync(changed).GetAwaiter().GetResult() is { Code:"input-changed", ProcessId:0 },"freeze");
            using var floor = new CoTraceHost(images,stage,new(FreeDiskFloor:long.MaxValue));
            floor.SetProfileConsent(true);
            Check(floor.RunAsync(x64).GetAwaiter().GetResult().Code == "disk-floor","low disk");
            Clean(stage);
        });
        foreach (var plan in new[]{ x86,x64 })
            test("C1 trace / " + plan.Arch + " live isolated file, mapping, caller and prefix", () =>
            {
                using var host = new CoTraceHost(images,stage);
                host.SetProfileConsent(true);
                var result = host.RunAsync(plan).GetAwaiter().GetResult();
                var report = result.Report;
                Check(result is { Ok:true, IsolationMode:"appcontainer-zero-cap",ProcessId:>0 } &&
                    report is { StopReason:"exited", Target.ExitCode:0 }, $"trace {result.Code} {result.Detail} {report?.StopReason} exit={report?.Target.ExitCode}");
                string json = Encoding.UTF8.GetString(report!.ToUtf8());
                string arch = plan.Arch.ToString().ToLowerInvariant();
                string userToken = @"(?<![\p{L}\p{Nd}])" + Regex.Escape(Environment.UserName) + @"(?![\p{L}\p{Nd}])";
                Check(report.Target.Arch == arch && report.Target.Sha256Prefix == plan.ExecutableSha256[..12] &&
                    !Regex.IsMatch(json,userToken,RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) && !json.Contains(":\\\\") &&
                    !json.Contains(":/") && !json.Contains(".trace-") && !json.Contains("S-1-15-"),"privacy");
                Check(report.LoadedModules[0].IsSystem == false &&
                    report.LoadedModules.Any(m => !m.IsSystem && m.Name.Equals($"fixture_module.{arch}.dll",StringComparison.OrdinalIgnoreCase)),
                    "missing local module");
                Check(report.MissingFiles.Any(m => m.RelativePath == "missing_voice.pak" && m.OpenAttempts > 0),"missing file");
                var pak = report.ArchiveReads.Single(x => x.RelativePath == "sample.pak");
                Check(pak is { TotalReadCalls:5, TotalBytesRead:640 } &&
                    pak.Clusters.Any(c => c is { Pattern:"header-probe", Offset:0, EndOffset:64 }) &&
                    pak.Clusters.Any(c => c is { Pattern:"sequential-tail",Offset:7936,EndOffset:8192,ReadCount:2 }) &&
                    pak.Clusters.Any(c => c is { Pattern:"random-entries", Offset:512,ReadCount:2 }) &&
                    pak.Clusters.Any(c => c.Caller.Contains("CoTraceFixture",StringComparison.OrdinalIgnoreCase)),
                    "file clusters " + JsonSerializer.Serialize(pak.Clusters));
                Check(report.ArchiveReads.Single(x => x.RelativePath == "mapped.pak").Clusters
                    .Any(x => x is { Mode:"map", Pattern:"mapped-view" }),"map");
                foreach (var file in report.ArchiveReads)
                {
                    var bytes = File.ReadAllBytes(Path.Combine(plan.SourceRoot,file.RelativePath));
                    foreach (var c in file.Clusters)
                        Check(c.FilePrefixHex == Convert.ToHexString(bytes,(int)c.Offset,16),"prefix");
                }
                Clean(stage);
            });

        foreach (string arch in new[]{"x86","x64"})
            test("C1 trace / "+arch+" isolated GUI window and archive read", () =>
            {
                var plan = CoTracePlanBuilder.Build(Sample(arch,"gui"));
                using var host = new CoTraceHost(images,stage);
                host.SetProfileConsent(true);
                var result = host.RunAsync(plan).GetAwaiter().GetResult();
                var report = result.Report;
                Check(result.Ok && report is { StopReason:"exited", Target.ExitCode:0 } &&
                    report.LoadedModules.Any(m => m.Name.Equals("user32.dll",StringComparison.OrdinalIgnoreCase)) &&
                    report.LoadedModules.Any(m => m.Name.Equals("gdi32.dll",StringComparison.OrdinalIgnoreCase)) &&
                    report.ArchiveReads.Any(a => a.RelativePath == "sample.pak" && a.TotalReadCalls == 5 &&
                        a.Clusters.Any(c => c.FilePrefixHex?.Length == 32)),
                    $"GUI fixture {arch}: {result.Code}/{result.Detail} exit={report?.Target.ExitCode}");
                Clean(stage);
            });
        test("C1 trace / stage code whitelist", () =>
        {
            Check(CoTraceHost.SafeStageCode("launch-failed-5") == "launch-failed-5" &&
                CoTraceHost.SafeStageCode("invalid-sid") == "invalid-sid" &&
                CoTraceHost.SafeStageCode(@"C:\secret") == null &&
                CoTraceHost.SafeStageCode("ok") == null &&
                CoTraceHost.SafeStageCode(new string('a',65)) == null,"unsafe stage code");
        });
        test("C1 trace / real event ceiling and truncated summary", () =>
        {
            using var host = new CoTraceHost(images,stage,new(MaxEvents:16));
            host.SetProfileConsent(true);
            var result = host.RunAsync(x64).GetAwaiter().GetResult();
            Check(result.Report is { StopReason:"max-events", Diagnostics.TotalRawEvents:16 } && result.Ok,
                $"event ceiling {result.Code} {result.Report?.StopReason}");
            Clean(stage);
        });
        test("C1 trace / 1200 ms native hard timeout", () =>
        {
            using var host = new CoTraceHost(images,stage,new(TimeoutMs:1200));
            host.SetProfileConsent(true);
            var clock = Stopwatch.StartNew();
            var r = host.RunAsync(hang).GetAwaiter().GetResult();
            Check(r.Report is { StopReason:"timeout", ElapsedMs:>=1000 } && clock.ElapsedMilliseconds < 4200,
                $"timeout {r.Code} {r.Report?.StopReason} {clock.ElapsedMilliseconds}");
            Clean(stage);
        });
        foreach (bool revoke in new[]{false,true})
            test("C1 trace / " + (revoke ? "revoke consent and queued work" : "cancel live job"), () =>
            {
                using var host = new CoTraceHost(images,stage);
                host.SetProfileConsent(true);
                using var cts = new CancellationTokenSource();
                var active = host.RunAsync(hang,cts.Token);
                Check(SpinWait.SpinUntil(() => Running("CoTraceFixture.x64"),3000),"target not running");
                Check(Profiles() == (1,1),"active profile");
                var clock = Stopwatch.StartNew();
                if (revoke)
                {
                    var queued = host.RunAsync(x86);
                    host.SetProfileConsent(false);
                    Check(queued.GetAwaiter().GetResult().Code == "cancelled" &&
                        host.RunAsync(x86).GetAwaiter().GetResult().Code == "profile-consent-required","queue");
                }
                else cts.Cancel();
                Check(active.GetAwaiter().GetResult().Code == "cancelled" && clock.ElapsedMilliseconds < 3000,"cancellation");
                Clean(stage);
            });
        test("C1 trace / staged prefix stays pinned and independent of source", () =>
        {
            string scratch = Sample("x64");
            var frozen = CoTracePlanBuilder.Build(scratch);
            using (var step = new CoTraceStep(stage,new()))
            {
                step.StageSamples(frozen,default);
                string source = Path.Combine(scratch,"sample.pak");
                string word = Convert.ToHexString(File.ReadAllBytes(source),8190,2);
                File.Delete(source);
                Check(step.ReadPrefix("sample.pak",8190) == word && step.ReadPrefix("sample.pak",8192) == null,"copy prefix");
                Reject(() => File.OpenWrite(Path.Combine(step.SampleRoot,"sample.pak")).Dispose());
                var binAcl = new DirectoryInfo(step.BinDir).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
                var inputAcl = new DirectoryInfo(step.SampleRoot).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
                var tempAcl = new DirectoryInfo(step.TempRoot).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
                Check(!binAcl.Contains(step.Sid.Value) && inputAcl.Contains(step.Sid.Value) && tempAcl.Contains(step.Sid.Value),"ACL split");
            }
            Clean(stage);
        });
        test("C1 trace / disposable writable temp stays isolated from read-only sample and outside", () =>
        {
            foreach (var arch in new[]{"x86","x64"})
            {
                var plan = CoTracePlanBuilder.Build(Sample(arch,"probe-write-temp"));
                using var host = new CoTraceHost(images,stage);
                host.SetProfileConsent(true);
                var result = host.RunAsync(plan).GetAwaiter().GetResult();
                Check(result is { Ok:true, Report:{ StopReason:"exited", Target.ExitCode:0 } },
                    $"temp probe {arch}: {result.Code} {result.Detail} exit={result.Report?.Target.ExitCode}");
                Clean(stage);
            }
        });
        test("C1 trace / readonly files in temp cleaned by Dispose and Recover, and MeasureTempBytes enforces cap", () =>
        {
            using (var step = new CoTraceStep(stage,new()))
            {
                string roDir = Directory.CreateDirectory(Path.Combine(step.TempRoot,"ro-sub")).FullName;
                string roFile = Path.Combine(roDir,"ro.bin");
                File.WriteAllBytes(roFile,new byte[2048]);
                File.SetAttributes(roFile,FileAttributes.ReadOnly);
                File.SetAttributes(roDir,FileAttributes.Directory | FileAttributes.ReadOnly);
                Check(step.MeasureTempBytes(4096) == 2048 && step.MeasureTempBytes(1024) > 1024,"measure temp");
                step.Dispose();
                Check(!step.CleanupFailed && !Directory.Exists(step.TempRoot),"readonly dispose");
            }
            Clean(stage);
            using (var orphan = new CoTraceStep(stage,new()))
            {
                orphan.RegisterProfile();
                string roFile = Path.Combine(orphan.TempRoot,"orphan-ro.bin");
                File.WriteAllBytes(roFile,[1,2,3]);
                File.SetAttributes(roFile,FileAttributes.ReadOnly);
                var lease = typeof(CoTraceStep).GetField("lease", BindingFlags.Instance | BindingFlags.NonPublic)!;
                ((FileStream)lease.GetValue(orphan)!).Dispose();
                CoTraceStep.Recover(stage);
                Check(!Directory.Exists(orphan.TempRoot),"readonly recover");
            }
            Clean(stage);
        });
        test("C1 trace / prefix lookup normalizes both directory separators", () =>
        {
            string dir = Sample("x86");
            string nested = Directory.CreateDirectory(Path.Combine(dir,"pack")).FullName;
            string file = Path.Combine(nested,"sample.pak");
            File.Move(Path.Combine(dir,"sample.pak"),file);
            var frozen = CoTracePlanBuilder.Build(dir,archiveRelativePaths:["pack/sample.pak"]);
            var files = frozen.Files.Select(x => x with { RelativePath = x.RelativePath.Replace('/','\\') }).ToArray();
            using (var step = new CoTraceStep(stage,new()))
            {
                step.StageSamples(frozen with { Files = files },default);
                string prefix = Convert.ToHexString(File.ReadAllBytes(file),512,16);
                Check(step.ReadPrefix(@"pack\sample.pak",512) == prefix &&
                    step.ReadPrefix("pack/sample.pak",512) == prefix,"mixed path");
                Reject(() => step.ReadPrefix(@"..\sample.pak",0));
            }
            Clean(stage);
        });
        test("C1 trace / locked sample cannot block other cleanup", () =>
        {
            using var step = new CoTraceStep(stage,new());
            step.RegisterProfile();
            string file = Path.Combine(step.SampleRoot,"locked.txt");
            try
            {
                using var held = new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                step.Dispose();
                Check(step.CleanupFailed && Profiles() == (0,0) && !Directory.Exists(step.BinDir) &&
                    !Directory.Exists(step.TempRoot) &&
                    !Directory.EnumerateFiles(stage,".trace-*.lease").Any(),"cleanup short-circuit");
            }
            finally
            {
                File.Delete(file);
                if (Directory.Exists(step.SampleRoot)) Directory.Delete(step.SampleRoot);
            }
            Clean(stage);
        });
        test("C1 trace / active lease protected, abandoned profile reclaimed", () =>
        {
            using var orphan = new CoTraceStep(stage,new());
            orphan.RegisterProfile();
            CoTraceStep.Recover(stage);
            Check(Profiles() == (1,1) && Directory.Exists(orphan.SampleRoot) && Directory.Exists(orphan.BinDir),"live claim");
            var lease = typeof(CoTraceStep).GetField("lease", BindingFlags.Instance | BindingFlags.NonPublic)!;
            ((FileStream)lease.GetValue(orphan)!).Dispose();
            CoTraceStep.Recover(stage);
            Clean(stage);
        });
        test("C1 trace / source hashes, ACLs and no remaining jobs or profiles", () =>
        {
            Check(baseline == State(),"source mutation");
            Clean(stage);
        });
    }

    private static void PortableTraceCases(string work, string images, string artifacts, Action<string,Action> test)
    {
        string script = Path.Combine(Directory.GetParent(artifacts)!.FullName,"scripts","Test-PortableIntegrity.ps1");
        string probe = Path.Combine(work,"test-trace-integrity.ps1");
        File.WriteAllText(probe, """
            param([string]$Script,[string]$Root,[string]$NameBoundary='')
            $ErrorActionPreference='Stop'
            Set-StrictMode -Version Latest
            $ast=[System.Management.Automation.Language.Parser]::ParseFile($Script,[ref]$null,[ref]$null)
            foreach($name in 'Read-CoTraceSnapshot','Read-StrictCoTraceReceipt','Read-CoTraceImportName','Test-CoTracePeImports','Test-CoTrace'){
                $definition=$ast.Find({param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name},$true)
                if (!$definition){throw "Missing verifier"}
                . ([scriptblock]::Create($definition.Extent.Text))
            }
            if ($NameBoundary) {
                $bytes=[Text.Encoding]::ASCII.GetBytes($NameBoundary+[char]0)
                $reader=[IO.BinaryReader]::new([IO.MemoryStream]::new($bytes,$false))
                try {
                    if ((Read-CoTraceImportName $reader $bytes.Length) -cne $NameBoundary) { throw 'Invalid parsed name' }
                } finally { $reader.Dispose() }
            } else { Test-CoTrace $Root }
            """,new UTF8Encoding(true));
        string root = Directory.CreateDirectory(Path.Combine(work,"portable-integrity")).FullName;
        string trace = Directory.CreateDirectory(Path.Combine(root,"tools","co-trace")).FullName;
        string receipt = Path.Combine(trace,"source.json");
        string image = Path.Combine(trace,"BlueBox.CoTrace.x86.exe");
        byte[] original = File.ReadAllBytes(Path.Combine(images,Path.GetFileName(image)));
        string originalJson = File.ReadAllText(Path.Combine(images,"source.json"));
        string x64Image = Path.Combine(trace,"BlueBox.CoTrace.x64.exe");
        byte[] original64 = File.ReadAllBytes(Path.Combine(images,"BlueBox.CoTrace.x64.exe"));
        void Restore()
        {
            File.WriteAllBytes(image,original);
            File.WriteAllBytes(x64Image,original64);
            File.WriteAllText(receipt,originalJson);
        }
        void Verify(bool expected, string? boundary = null)
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"WindowsPowerShell","v1.0","powershell.exe"))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (string arg in new[]{"-NoProfile","-ExecutionPolicy","Bypass","-File",probe,"-Script",script,"-Root",root})
                start.ArgumentList.Add(arg);
            if (boundary != null) { start.ArgumentList.Add("-NameBoundary"); start.ArgumentList.Add(boundary); }
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15000)) { process.Kill(true); throw new TimeoutException("Integrity verifier timeout."); }
            Check((process.ExitCode == 0) == expected, "Unexpected integrity result: " + error.GetAwaiter().GetResult() + output.GetAwaiter().GetResult());
        }
        Restore();
        test("C1 trace / portable verifier accepts production triplet", () => Verify(true));
        void Negative(string name, Action mutate)
        {
            test("C1 trace / portable verifier rejects " + name, () =>
            {
                Restore();
                try { mutate(); Verify(false); }
                finally { Restore(); }
            });
        }
        Negative("duplicate JSON property", () => File.WriteAllText(receipt, originalJson.Replace("\"x86\":", "\"x86\":{},\"x86\":")));
        Negative("incorrect receipt casing", () => File.WriteAllText(receipt, originalJson.Replace("\"x86\":", "\"X86\":")));
        Negative("invalid UTF-8", () => File.WriteAllBytes(receipt,[0x7b,0xff,0x7d]));
        Negative("oversized receipt", () => File.WriteAllText(receipt, originalJson + new string(' ',16384)));
        Negative("receipt dependency mismatch", () =>
        {
            var json = JsonNode.Parse(originalJson)!;
            json["x86"]!["dependencies"] = new JsonArray("kernel32.dll","kernel32.dll");
            File.WriteAllText(receipt,json.ToJsonString());
        });
        Negative("hash mismatch", () => { var bytes = original.ToArray(); bytes[^1] ^= 1; File.WriteAllBytes(image,bytes); });
        Negative("missing image", () => File.Delete(image));
        Negative("extra file", () =>
        {
            string extra = Path.Combine(trace,"fixture.exe");
            File.WriteAllText(extra,"fixture");
            try { Verify(false); }
            finally { File.Delete(extra); }
            // The scope test already checked rejection. Restore an independent invalid receipt for the outer check.
            File.WriteAllText(receipt,"{}");
        });
        int pe = BitConverter.ToInt32(original,60);
        int opt = pe+24;
        int dirs = opt+96;
        void Pe(string name,Action<byte[]> mutate) => Negative(name, () =>
        {
            var bytes = original.ToArray();
            mutate(bytes);
            File.WriteAllBytes(image,bytes);
            var json = JsonNode.Parse(originalJson)!;
            json["x86"]!["binarySha256"] = Hash(image);
            File.WriteAllText(receipt,json.ToJsonString());
        });
        void U32(byte[] bytes,int at,uint value) => BitConverter.GetBytes(value).CopyTo(bytes,at);
        Pe("bad DOS signature", b => b[0] = 0);
        Pe("out-of-bounds PE offset", b => U32(b,60,uint.MaxValue));
        Pe("wrong architecture", b => b[pe+4] = 0x64);
        Pe("short optional header", b => { b[pe+20] = 1; b[pe+21] = 0; });
        Pe("invalid directory count", b => U32(b,dirs-4,uint.MaxValue));
        Pe("delay import", b => U32(b,dirs+13*8,1));
        Pe("CLR directory", b => U32(b,dirs+14*8+4,1));
        Pe("truncated import table", b => U32(b,dirs+12,20));
        Pe("overflowed import RVA", b => U32(b,dirs+8,uint.MaxValue));
        int pe64 = BitConverter.ToInt32(original64,60), dirs64 = pe64+24+112;
        void Pe64(string name, bool expected, Action<byte[]> mutate)
        {
            test("C1 trace / x64 verifier "+name, () =>
            {
                Restore();
                try
                {
                    var bytes = original64.ToArray();
                    mutate(bytes);
                    File.WriteAllBytes(x64Image,bytes);
                    var json = JsonNode.Parse(originalJson)!;
                    json["x64"]!["binarySha256"] = Hash(x64Image);
                    File.WriteAllText(receipt,json.ToJsonString());
                    Verify(expected);
                }
                finally { Restore(); }
            });
        }
        Pe64("accepts 15 data directories",true,b => U32(b,dirs64-4,15));
        Pe64("rejects 14 data directories",false,b => U32(b,dirs64-4,14));
        Pe64("rejects out-of-bounds import RVA",false,b => U32(b,dirs64+8,uint.MaxValue));
        Pe64("rejects truncated optional header",false,b => { b[pe64+20] = 1; b[pe64+21] = 0; });
        test("C1 trace / import name syntax accepts 16 and rejects 17 bytes", () =>
        {
            Verify(true,new string('a',16));
            Verify(false,new string('a',17));
        });
    }

    private static void ClusterCases(Action<string,Action> test, CoTracePlan plan)
    {
        CoTraceSampleFile Package(string path,long length) => new(path,"",length,new string('a',64),"archive");
        CoTraceRawEvent Read(long offset, long length = 64, string mode = "file", string path = "a.pak", string caller = "fixture.exe")
            => new("read",RelPath:path,Caller:caller,Offset:offset,Length:length,Mode:mode);
        var input = plan with { Files = [Package("a.pak",100_000_000)] };
        CoTraceReport WithSummary(CoTracePlan selected, string stopReason, params CoTraceRawEvent[] events)
        {
            var clusterer = new CoTraceClusterer(selected);
            foreach (var e in events) clusterer.Add(e);
            clusterer.Add(new("summary", Ok: true, Code: "ok", StopReason: stopReason,
                Events: events.Length, ElapsedMs: 15000));
            return clusterer.BuildReport();
        }

        test("C1 trace / timeout with selected archive and zero raw reads recommends one comparison", () =>
        {
            var selected = input with { Warnings = ["existing warning"] };
            var report = WithSummary(selected, "timeout");
            Check(report.ArchiveReads.Length == 0 && report.Diagnostics.TotalRawReads == 0 &&
                report.Warnings.SequenceEqual([CoTraceClusterer.ZeroArchiveReadTimeoutWarning, "existing warning"]) &&
                report.Diagnostics.TruncatedEvents == 0, "Zero-read timeout warning or ordering.");
        });
        test("C1 trace / ordinary exit, observed reads, filtered reads and empty selection do not recommend retry", () =>
        {
            var selected = input with { Warnings = [] };
            foreach (var report in new[]
            {
                WithSummary(selected, "exited"),
                WithSummary(selected, "timeout", Read(0)),
                WithSummary(selected, "timeout", Read(0, path: "other.bin")),
                WithSummary(selected with { Files = [] }, "timeout")
            })
                Check(!report.Warnings.Contains(CoTraceClusterer.ZeroArchiveReadTimeoutWarning),
                    "False retry diagnostic.");
            var filtered = WithSummary(selected, "timeout", Read(0, path: "other.bin"));
            Check(filtered.ArchiveReads.Length == 0 && filtered.Diagnostics.TotalRawReads == 1 &&
                filtered.Diagnostics.FilteredOutEvents == 1, "Filtered raw read must remain visible.");
        });
        test("C1 trace / retry warning stays first at the sixteen-warning ceiling with precise truncation", () =>
        {
            string[] warnings = Enumerable.Range(0, 16).Select(i => $"warning {i}").ToArray();
            var selected = input with { Warnings = warnings };
            var report = WithSummary(selected, "timeout");
            Check(report.Warnings.Length == 16 && report.Warnings[0] == CoTraceClusterer.ZeroArchiveReadTimeoutWarning &&
                report.Warnings.Skip(1).SequenceEqual(warnings.Take(15)) &&
                report.Diagnostics.TruncatedEvents == 1, "Warning budget or dropped count.");
            var more = WithSummary(selected with { Warnings = [.. warnings, "overflow"] }, "timeout");
            Check(more.Warnings.SequenceEqual(report.Warnings) && more.Diagnostics.TruncatedEvents == 2,
                "Pre-existing omitted warning was not counted.");
            var existing = WithSummary(selected with { Warnings = [CoTraceClusterer.ZeroArchiveReadTimeoutWarning, .. warnings.Take(15)] }, "timeout");
            Check(existing.Warnings.Length == 16 && existing.Warnings.Count(w => w == CoTraceClusterer.ZeroArchiveReadTimeoutWarning) == 1 &&
                existing.Diagnostics.TruncatedEvents == 0, "Duplicated existing retry warning.");
        });

        test("C1 trace / 10k reads, four streams, reverse neighbours and header probes", () =>
        {
            var c = new CoTraceClusterer(input);
            for (int i = 0; i < 10000; i++) c.Add(Read(65536 + i * 64L));
            for (int i = 0; i < 100; i++)
                for (int j = 1; j <= 4; j++)
                {
                    c.Add(Read(0,32,caller:j <= 3 ? "main" : "worker"));
                    c.Add(Read(j * 2_000_000 + 64 * i));
                }
            for (int i = 0; i < 6; i++) c.Add(Read(20_000_000 - 200 * i));
            c.Add(Read(0,8192));
            c.Add(Read(0,8192,"map"));
            var archive = c.BuildReport().ArchiveReads.Single();
            var groups = archive.Clusters;
            Check(groups.Length <= 20 && archive.TotalReadCalls == 10808 &&
                groups.Count(x => x.Pattern == "sequential-mid" && x.ReadCount == 100) == 4 &&
                groups.Single(x => x.ReadCount == 10000).Pattern == "sequential-mid" &&
                groups.Single(x => x.Pattern == "header-probe") is { ReadCount:400, Caller:"main", TotalBytes:12800 } &&
                groups.Count(x => x.Offset >= 19_000_000 && x.Pattern == "random-entries") == 6 &&
                groups.Any(x => x.Pattern == "mapped-view"),"temporal grouping");
        });
        test("C1 trace / same module name preserves local and system identities", () =>
        {
            var c = new CoTraceClusterer(plan);
            c.Add(new("module", "version.dll", 100, false));
            c.Add(new("module", "VERSION.DLL", 200, true));
            c.Add(new("module", "VERSION.dll", 300, false));
            var report = c.BuildReport();
            Check(report.LoadedModules.Length == 2 &&
                report.LoadedModules[0] is { IsSystem: false, Size: 300 } &&
                report.LoadedModules[1] is { IsSystem: true, Size: 200 } &&
                report.LoadedModules.All(m => m.Name.Equals("version.dll", StringComparison.OrdinalIgnoreCase)) &&
                report.Diagnostics.TruncatedEvents == 0 && report.Diagnostics.TotalRawEvents == 3, "Module identity collapsed or duplicated.");
        });
        test("C1 trace / module truncation keeps local modules and deterministic name order", () =>
        {
            var c = new CoTraceClusterer(plan);
            for (int i = 139; i >= 0; i--) c.Add(new("module", $"sys{i:000}.dll", 100, true));
            c.Add(new("module", "z-local.dll", 100, false));
            c.Add(new("module", "A-local.dll", 100, false));
            c.Add(new("module", "a-LOCAL.dll", 200, false));
            var report = c.BuildReport();
            Check(report.LoadedModules.Length == 128 &&
                report.LoadedModules.Take(2).Select(m => m.Name).SequenceEqual(["a-LOCAL.dll", "z-local.dll"]) &&
                report.LoadedModules.Skip(2).All(m => m.IsSystem) &&
                report.LoadedModules.Skip(2).Select(m => m.Name).SequenceEqual(Enumerable.Range(0, 126).Select(i => $"sys{i:000}.dll")) &&
                report.Diagnostics.TruncatedEvents == 14 && report.Diagnostics.TotalRawEvents == 143,
                "Module truncation, ordering, or counters are inconsistent.");
        });
        test("C1 trace / unknown file size, sparse forward head and missing deduplication", () =>
        {
            var c = new CoTraceClusterer(input with { Files = [Package("a.pak",0)] });
            c.Add(Read(512)); c.Add(Read(1024)); c.Add(Read(30000));
            c.Add(new("missing",RelPath:"x\\bad",Status:0xc0000034,Caller:"a"));
            c.Add(new("missing",RelPath:"x/bad",Status:0xc000003a,Caller:"a"));
            var r = c.BuildReport();
            Check(r.ArchiveReads.Single().Clusters.Select(x => x.Pattern).SequenceEqual(["sequential-head","random-entries"]) &&
                r.MissingFiles.Single() is { OpenAttempts:2, NtStatus:"0xC000003A" },"file size or deduplication");
        });
        test("C1 trace / all dynamic fields normalized and redacted", () =>
        {
            foreach (string s in new[]{ "C:/a/b.pak","//srv/share",@"\\?\D:\x",@"\Device\Harddisk","/Device/X","x/Users/a",
                "%USERPROFILE%","%appdata%","%LocalAppData%",Environment.UserName.ToUpperInvariant(),plan.SourceRoot.Replace('\\','/') })
            {
                var dirty = new CoTraceReport(s,0,new(s,s,s,0),[new(s,1,false)],[new(s,1,s)],
                    [new(s,1,1,1,[new(0,0,1,1,1,s,s,s,s)])],new(s,0,0,0,0),[s]);
                var report = CoTraceClusterer.Sanitize(dirty,plan.SourceRoot);
                Check(report.Diagnostics.FilteredOutEvents == 14 &&
                    Encoding.UTF8.GetString(report.ToUtf8()).Split("[redacted]").Length == 15,"field not redacted");
            }
        });
        test("C1 trace / user boundaries preserve module and archive names", () =>
        {
            string user = Environment.UserName;
            var r = new CoTraceReport("exited",0,new("game.exe","abcdef012345","x64",0),
                [new("user32.dll",100,true),new(user+"32.dll",100,true)],[],[],new(null,0,0,0,0),
                ["userdata.pak",user+"data.pak",user,"bin\\"+user.ToUpperInvariant()+"\\x","Users/"+user+"/x"]);
            var clean = CoTraceClusterer.Sanitize(r,plan.SourceRoot);
            Check(clean.LoadedModules.SequenceEqual(r.LoadedModules) && clean.Diagnostics.FilteredOutEvents == 3 &&
                clean.Warnings.SequenceEqual(["userdata.pak",user+"data.pak","[redacted]","[redacted]","[redacted]"]),
                "user boundary");
        });
        test("C1 trace / budget drops system, random, warning tail, local, missing, then protected", () =>
        {
            var samples = input with
            {
                Files = Enumerable.Range(0,9).Select(i => Package($"{i}.pak",100000)).ToArray(),
                Warnings = ["first warning","last warning"]
            };
            CoTraceReport Build(int budget, bool separateRandom = false)
            {
                var planForRun = separateRandom
                    ? samples with { Files = [..samples.Files,Package("random.pak",100000)] }
                    : samples;
                var c = new CoTraceClusterer(planForRun,new(MaxReportBytes:budget));
                if (!separateRandom) c.Add(new("module","system.dll",200,true));
                c.Add(new("module","local.dll",100,false));
                c.Add(new("missing",RelPath:"missing.pak",Status:0xc0000034,Caller:"a"));
                foreach (var f in samples.Files)
                {
                    c.Add(Read(0,path:f.RelativePath));
                    c.Add(Read(512,path:f.RelativePath));
                    c.Add(Read(576,path:f.RelativePath));
                    c.Add(Read(99936,path:f.RelativePath));
                }
                c.Add(Read(25000,path:separateRandom ? "random.pak" : "0.pak"));
                var r = c.BuildReport((_,_) => "0123456789ABCDEF0123456789ABCDEF");
                Check(r.ToUtf8().Length <= budget,"overflow after trimming");
                return r;
            }

            var standalone = Build(131072,true);
            var random = standalone.ArchiveReads.Single(a => a.RelativePath == "random.pak").Clusters.Single();
            int clusterBytes = JsonSerializer.SerializeToUtf8Bytes(random,JsonSerializerOptions.Web).Length;
            var reduced = Build(standalone.ToUtf8().Length - clusterBytes - 1,true);
            Check(reduced.ArchiveReads.Length == samples.Files.Length && reduced.Warnings.SequenceEqual(samples.Warnings),
                "removing the last random cluster should also reclaim the archive envelope");
            var report = Build(131072);
            // Shrink the previous serialized result by just one byte at each step.
            for (int step = 1; step <= 7; step++)
            {
                report = Build(report.ToUtf8().Length - 1);
                var clusters = report.ArchiveReads.SelectMany(x => x.Clusters).ToArray();
                Check(!report.LoadedModules.Any(m => m.IsSystem) &&
                    report.LoadedModules.Length == (step < 5 ? 1 : 0) &&
                    clusters.Count(x => x.Pattern == "random-entries") == (step < 2 ? 1 : 0) &&
                    report.Warnings.SequenceEqual(samples.Warnings.Take(Math.Clamp(4-step,0,2))) &&
                    report.MissingFiles.Length == (step < 6 ? 1 : 0) &&
                    clusters.Count(x => x.Pattern is "header-probe" or "sequential-head" or "sequential-tail") ==
                        (step < 7 ? 27 : 26), $"priority at step {step}");
            }
        });
        test("C1 trace / capped collections and final UTF8 budget after 16-byte prefixes", () =>
        {
            const string hex = "11223344556677889900AABBCCDDEEFF";
            foreach (int budget in new[]{131072,4096})
            {
                var many = input with { Files = Enumerable.Range(0,34).Select(i => Package($"{i}.pak",10000000)).ToArray(),
                    Warnings = Enumerable.Repeat(new string('测',300),20).ToArray() };
                var c = new CoTraceClusterer(many,new(MaxReportBytes:budget));
                for (int i = 0; i < 150; i++)
                {
                    c.Add(new("module",i + new string('s',250),1000,i > 4));
                    c.Add(new("missing",RelPath:i + new string('x',250),Status:0xc0000034,Caller:"a"));
                }
                foreach (var a in many.Files)
                {
                    c.Add(Read(0,path:a.RelativePath));
                    c.Add(Read(9999970,30,path:a.RelativePath));
                    for (int i = 0; i < 42; i++) c.Add(Read(1000000 - i * 8000,path:a.RelativePath,caller:new string('z',300)));
                }
                int callbacks = 0;
                var r = c.BuildReport((_,_) => { callbacks++; return hex; });
                Check(callbacks == 1024 && r.ToUtf8().Length <= budget && r.LoadedModules.Length <= 128 &&
                    r.MissingFiles.Length <= 64 && r.Warnings.Length <= 16 && r.ArchiveReads.Length <= 32 &&
                    r.ArchiveReads.All(x => x.Clusters.Length <= 32 && x.Clusters.All(v => v.FilePrefixHex == hex)) &&
                    r.Diagnostics.TruncatedEvents > 0 && (budget < 131072 ||
                    r.ArchiveReads.Count(x => x.Clusters.Any(y => y.Pattern == "header-probe")) == 32),"JSON budget");
            }
        });
        test("C1 trace / NDJSON framing, duplicate fields, summary integrity and event count", () =>
        {
            const string last = "{\"type\":\"summary\",\"ok\":true,\"code\":\"ok\",\"stopReason\":\"exited\",\"elapsedMs\":1,\"exitCode\":0,\"events\":0,\"truncated\":false}\n";
            void Parse(string text)
            {
                var c = new CoTraceClusterer(input);
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
                CoTraceHost.Consume(stream,c);
                c.Complete(0);
            }
            Parse(last);
            Reject(() => Parse(""));
            Reject(() => Parse(last + last));
            Reject(() => Parse(last.TrimEnd()));
            Reject(() => Parse(last.Replace("\"events\":0","\"events\":1")));
            Reject(() => Parse(last.Replace("\"events\":0,","")));
            Reject(() => Parse(last.Replace("\"events\":0","\"events\":0,\"events\":0")));
            Reject(() => Parse(new string(' ',2048) + last));
        });
    }
}

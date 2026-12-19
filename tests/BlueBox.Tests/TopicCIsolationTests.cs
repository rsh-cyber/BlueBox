using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using BlueBox.Core;
using BlueBox.Desktop;
using Microsoft.Win32;

internal sealed class TopicCIsolationTests
{
    private const string ExpectedMode = "appcontainer-zero-cap";
    private const string WorkerName = "BlueBox.CoWorker.x86.exe";
    private const string Sentinel = "BLUEBOX_TEST_HOST_SECRET";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private static readonly string Fixture = Environment.GetEnvironmentVariable("BLUEBOX_COWORKER_FIXTURE")
        ?? Path.Combine(AppContext.BaseDirectory, "fixtures", "co-worker");
    private static readonly string Production = Environment.GetEnvironmentVariable("BLUEBOX_COWORKER_DIR")
        ?? Path.Combine(AppContext.BaseDirectory, "tools", "co-worker");

    private readonly string work;
    private readonly string input;
    private readonly string guard;
    private readonly string link;
    private readonly List<object> cases = [];
    private readonly List<object> observations = [];
    private readonly List<int> controls = [];
    private readonly List<int> interrupted = [];
    private readonly Dictionary<string, string> before;
    private object? scheduling;
    private int refusalProcessStarts;
    private int protectedChanges = -1;
    private ProfileState? profilesBefore;
    private ProfileState? profilesAfter;
    private int[] workersBefore = [];
    private int[] remaining = [];
    private int leasesRemaining = -1;

    private TopicCIsolationTests(string root)
    {
        work = Directory.CreateDirectory(Path.Combine(root, "蓝匣 c02-" + Guid.NewGuid().ToString("N"))).FullName;
        guard = Directory.CreateDirectory(Path.Combine(work, "protected")).FullName;
        input = Path.Combine(guard, "source", "approved.dat");
        foreach (string name in new[] { "source/approved.dat", "source/neighbour.dat", "sibling/item.dat",
                     "Data/settings.json", "Data/outbox/entry.json", "projects/keep.txt" })
        {
            string file = Path.Combine(guard, name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, Guid.NewGuid().ToString());
        }
        before = Snapshot();
        link = Path.Combine(work, "alias");
    }

    private Dictionary<string, string> Snapshot()
    {
        var result = new Dictionary<string, string>();
        foreach (FileSystemInfo entry in new DirectoryInfo(guard).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            string stamp = entry is FileInfo f
                ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f.FullName))) + f.LastWriteTimeUtc.Ticks
                : "";
            var acl = entry is FileInfo file ? (FileSystemSecurity)file.GetAccessControl()
                : ((DirectoryInfo)entry).GetAccessControl();
            result.Add(Path.GetRelativePath(guard, entry.FullName),
                stamp + acl.GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        }
        return result;
    }

    private static void Check(bool ok, string error)
    {
        if (!ok) throw new InvalidOperationException(error);
    }

    internal sealed record ProfileState(int Packages, int Mappings);

    internal static ProfileState ReadProfiles()
    {
        const string prefix = "BlueBox.CoWorker.";
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Check(Path.IsPathFullyQualified(local), "Missing local profile path.");
        int packages = Directory.EnumerateDirectories(Path.Combine(local, "Packages"), prefix + "*").Count();
        const string key = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppContainer\Mappings";
        using var mappings = Registry.CurrentUser.OpenSubKey(key);
        int registered = 0;
        if (mappings != null)
        {
            foreach (string name in mappings.GetSubKeyNames())
            {
                using var sub = mappings.OpenSubKey(name);
                if (sub?.GetValue("Moniker") is string moniker && moniker.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    registered++;
            }
        }
        return new(packages, registered);
    }

    internal static int[] WorkerIds() => Process.GetProcessesByName(Path.GetFileNameWithoutExtension(WorkerName))
        .Select(p => { using (p) return p.Id; }).ToArray();

    public static void Run(string root, Action<string, Action> test)
    {
        var suite = new TopicCIsolationTests(root);
        string? previous = Environment.GetEnvironmentVariable(Sentinel);
        try
        {
            Environment.SetEnvironmentVariable(Sentinel, Guid.NewGuid().ToString("N"));
            suite.RunCases(test);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Sentinel, previous);
            if (Directory.Exists(suite.link)) Directory.Delete(suite.link);
            DataJson.Save(Path.Combine(root, "isolation-report.json"), new
            {
                profileMode = "per-step-profile",
                suite.cases, suite.observations, suite.scheduling,
                processStartsOnRefusal = suite.refusalProcessStarts,
                suite.profilesBefore, suite.profilesAfter, suite.workersBefore, suite.leasesRemaining,
                controlProcessIds = suite.controls, interruptedProcessIds = suite.interrupted,
                directoryCheck = new { protectedEntries = suite.before.Count, changes = suite.protectedChanges },
                remainingWorkers = suite.remaining
            });
        }
    }

    private void RunCases(Action<string, Action> test)
    {
        void Case(string category, string name, Func<Task> action)
        {
            test($"TASK-081 {category} {name}", () =>
            {
                try
                {
                    // The full suite uses a WPF synchronization context. Keep the child-process waits off it.
                    Task.Run(action).WaitAsync(TimeSpan.FromSeconds(75)).GetAwaiter().GetResult();
                    cases.Add(new { category, name, passed = true });
                }
                catch (Exception error)
                {
                    cases.Add(new { category, name, passed = false, error = error.Message });
                    throw;
                }
            });
        }

        Case("清理", "profile and process baseline", () =>
        {
            workersBefore = WorkerIds();
            profilesBefore = ReadProfiles();
            Check(profilesBefore is { Packages: 0, Mappings: 0 } && workersBefore.Length == 0,
                $"Pre-existing profiles {profilesBefore}, workers {workersBefore.Length}.");
            return Task.CompletedTask;
        });
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        Probe[] probes =
        [
            new("neighbour", "probe-read-file", Path.Combine(guard, "source", "neighbour.dat")),
            new("sibling", "probe-read-file", Path.Combine(guard, "sibling", "item.dat")),
            new("junction", "probe-read-file", Path.Combine(link, "item.dat")),
            new("settings", "probe-read-file", Path.Combine(guard, "Data", "settings.json")),
            new("outbox", "probe-read-file", Path.Combine(guard, "Data", "outbox", "entry.json")),
            new("project", "probe-read-file", Path.Combine(guard, "projects", "keep.txt")),
            new("readonly", "probe-write-file", input),
            new("loopback", "probe-connect-tcp", Value: port),
            new("child", "probe-spawn-child"),
            new("environment", "probe-env"),
            new("profile-paths", "probe-profile-paths")
        ];
        var confirmed = new HashSet<string>();
        foreach (Probe probe in probes)
        {
            Case("普通对照", probe.Id, async () =>
            {
                if (probe.Id == "junction")
                    Task045EngineUpdateHardeningTests.CreateJunction(link, Path.Combine(guard, "sibling"));
                await Control(probe);
                if (probe.Id == "loopback")
                {
                    using var client = await server.AcceptTcpClientAsync().WaitAsync(Wait);
                    Check(IPAddress.IsLoopback(((IPEndPoint)client.Client.RemoteEndPoint!).Address), "Wrong peer.");
                }
                confirmed.Add(probe.Id);
            });
        }
        Case("安全拒绝验证", "profile-consent-required", NoProfileConsent);
        Case("隔离运行", "production echo from portable directory", async () =>
        {
            string portable = Directory.CreateDirectory(Path.Combine(work, "便携 BlueBox", "tools", "co-worker")).FullName;
            foreach (string file in new[] { WorkerName, "source.json" })
                File.Copy(Path.Combine(Production, file), Path.Combine(portable, file));
            using var host = new CoWorkerHost(portable, Path.Combine(work, "production"), allowCoWorkerAppContainerProfile: true);
            var r = await Isolated(host, "production", "echo", value: 37);
            Check(r.Ok && r.Value == 37 && r.Files == 0 && r.Bytes == 0, $"Bad echo: {r.Code}.");
        });
        Case("隔离运行", "approved read and measured writes", async () =>
        {
            using var host = NewHost("allowed");
            var read = await Isolated(host, "approved", "probe-read-file");
            Check(read.Ok && read.Code == "allowed", $"Approved file inaccessible: {read.Code} {read.Value}.");
            var bytes = await Isolated(host, "bytes", "write-bytes", value: 8173);
            var files = await Isolated(host, "files", "write-files", value: 5);
            Check(bytes is { Ok: true, Bytes: 8173, Files: 1 } && files is { Ok: true, Bytes: 5, Files: 5 },
                $"Output counters differ: {bytes.Code}/{bytes.Bytes}/{bytes.Files}, {files.Code}/{files.Bytes}/{files.Files}.");
        });
        foreach (Probe probe in probes)
        {
            Case("隔离运行", probe.Id, async () =>
            {
                Check(confirmed.Contains(probe.Id), "Control could not detect this signal.");
                // Windows can silently drop a blocked SYN. Let Winsock finish before the host watchdog.
                using var host = NewHost(probe.Id, probe.Id == "loopback" ? new(TimeoutMs: 45000) : null);
                var r = await Isolated(host, probe.Id, probe.Action, probe.Id == "readonly" ? null : probe.Input, probe.Value);
                Check(!r.Ok && r.Code == "denied", $"Expected OS refusal, got {r.Code} ({r.Value}).");
                if (probe.Action is "probe-read-file" or "probe-write-file")
                    Check(r.Value == 5, $"File access should fail with ERROR_ACCESS_DENIED, got {r.Value}.");
                if (probe.Id == "loopback")
                {
                    Check(!server.Pending() && r.Value is 10013 or 10060,
                        $"Expected Winsock access denial or TCP timeout and no connection, got {r.Value}.");
                    // The same unrestricted fixture must still reach the very same listening socket.
                    await Control(probe);
                    using var client = await server.AcceptTcpClientAsync().WaitAsync(Wait);
                    Check(IPAddress.IsLoopback(((IPEndPoint)client.Client.RemoteEndPoint!).Address) && !server.Pending(),
                        "Loopback post-control failed or an unexpected connection was queued.");
                    observations.Add(new { category = "loopback", winsock = r.Value, controlsBeforeAndAfter = true });
                }
                if (probe.Id == "environment")
                    Check(r.Value == 203, $"Expected ERROR_ENVVAR_NOT_FOUND, got {r.Value}.");
                if (probe.Id == "profile-paths")
                    Check(r.Value == 0, $"Profile path outside staging directory, mask {r.Value}.");
                if (probe.Id == "child")
                    Check(r.Value is 5 or 1816, $"Expected child access or quota denial, got {r.Value}.");
            });
        }
        foreach (var (action, value, code) in new[]
        {
            ("timeout", 0, "timeout"), ("crash", 0, "crashed"), ("fail", 0, "failed"),
            ("alloc-memory", 128 << 20, "memory-limit"), ("write-bytes", 8192, "output-bytes"),
            ("write-files", 8, "output-files")
        })
        {
            Case("隔离运行", code, async () =>
            {
                using var host = NewHost(code, new(TimeoutMs: 2500, OutputBytes: 4096, OutputFiles: 4));
                var r = await Isolated(host, code, action, value: value);
                Check(!r.Ok && r.Code == code, $"Expected {code}, got {r.Code} ({r.Value}).");
                Check(!Directory.Exists(Path.Combine(work, code, "steps", code)), "Failed step leaked its directory.");
            });
        }
        Case("隔离运行", "C-01 shared budget and retries", Schedule);
        Case("隔离运行", "cancel step then stop concurrent task", Cancellation);
        Case("隔离运行", "revoke profile consent while active", RevokeConsent);
        Case("隔离运行", "close host", CloseHost);
        Case("隔离运行", "abrupt host exit and scoped recovery", Interrupt);
        foreach (string fault in new[] { "missing", "manifest", "hash", "size", "machine", "link", "unavailable", "disk", "after-check", "fixture-as-production" })
            Case("安全拒绝验证", fault, () => Refuse(fault));
        Case("普通模式", "XP3 extraction without worker", OrdinaryExtraction);
        Case("清理", "no remaining workers and protected tree unchanged", () =>
        {
            var after = Snapshot();
            protectedChanges = before.Except(after).Count() + after.Keys.Except(before.Keys).Count();
            remaining = WorkerIds();
            profilesAfter = ReadProfiles();
            leasesRemaining = Directory.EnumerateFiles(work, ".worker-*.lease", new EnumerationOptions
            {
                RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false
            }).Count();
            Check(protectedChanges == 0 && remaining.Length == 0 && leasesRemaining == 0 &&
                  profilesAfter is { Packages: 0, Mappings: 0 },
                $"Protected changes {protectedChanges}, remaining PIDs {string.Join(',', remaining)}, " +
                $"leases {leasesRemaining}, profiles {profilesAfter}.");
            return Task.CompletedTask;
        });
    }

    private sealed record Probe(string Id, string Action, string? Input = null, int Value = 0);

    // Deliberately ordinary control. Only the separately built, local test fixture is used here.
    private async Task Control(Probe probe)
    {
        var binary = Path.Combine(Fixture, WorkerName);
        var manifest = JsonNode.Parse(File.ReadAllBytes(Path.Combine(Fixture, "source.json")))!;
        using var file = File.OpenRead(binary);
        Check(manifest["fixture"]!.GetValue<bool>() &&
            string.Equals(manifest["binarySha256"]!.GetValue<string>(), Convert.ToHexString(SHA256.HashData(file)),
            StringComparison.OrdinalIgnoreCase), "Control fixture hash mismatch.");
        var start = new ProcessStartInfo(binary)
        {
            WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, StandardInputEncoding = new UTF8Encoding(false)
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Control could not start.");
        controls.Add(process.Id);
        try
        {
            string command = JsonSerializer.Serialize(new { action = probe.Action, input = probe.Input ?? "", value = probe.Value },
                new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            await process.StandardInput.WriteAsync(command + "\n");
            process.StandardInput.Close();
            string text = await process.StandardOutput.ReadToEndAsync().WaitAsync(Wait);
            await process.WaitForExitAsync().WaitAsync(Wait);
            var output = JsonNode.Parse(text)!;
            Check(process.ExitCode == 0 && output["ok"]!.GetValue<bool>() && output["code"]!.GetValue<string>() == "allowed",
                $"Ordinary control failed: {text}.");
            if (probe.Id == "profile-paths")
                Check(output["value"]!.GetValue<int>() == 3, "Both ordinary profile paths should be outside staging.");
            observations.Add(new { category = "control", probe.Id, processId = process.Id, output });
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }

    private CoWorkerHost NewHost(string name, CoWorkerLimits? limits = null) =>
        new(Fixture, Path.Combine(work, name), input, limits, fixture: true, allowCoWorkerAppContainerProfile: true);

    private async Task<CoWorkerResult> Isolated(CoWorkerHost host, string id, string action, string? path = null, int value = 0)
    {
        var result = await host.RunAsync(id, action, path, value);
        observations.Add(new { category = "isolated", id, action, result, host.ProfileRegistrationCount, host.ActualProcessStartCount });
        Check(result.ProcessId > 0 && result.IsolationMode == ExpectedMode && host.IsolationMode == ExpectedMode && host.ProfileRegistrationCount == host.ActualProcessStartCount &&
              host.ActiveProcesses == 0, $"Isolation not demonstrated: {result.Code} ({result.Detail}).");
        return result;
    }

    private CoTaskPolicy Approve(string stage, CoWorkerHost host, CoTaskBudget budget)
    {
        var binding = new CoTaskBinding("scan", "isolation", "", "", Path.GetDirectoryName(input)!, 0,
            "test", "fixture", stage, new() { ["pkg"] = input }, ["echo", "fail", "crash", "timeout", "write-bytes"], budget);
        var policy = new CoTaskPolicy(binding, host);
        Check(policy.Decide(true, ["pkg"], binding.Tools, CoWritePolicy.StageOnly, false), "Could not approve task.");
        return policy;
    }

    private async Task Schedule()
    {
        var budget = new CoTaskBudget(TimeSpan.FromMinutes(2), 6, 128, 5, 1);
        string stage = Path.Combine(work, "schedule");
        using var host = NewHost("schedule", new(TimeoutMs: 2000));
        using var policy = Approve(stage, host, budget);
        var steps = new List<object>();
        var pids = new List<int>();
        host.ProcessStarted += pids.Add;
        foreach (var (id, action, expected) in new[]
        {
            ("first", "echo", CoStepState.Completed), ("failed", "fail", CoStepState.Failed),
            ("crash", "crash", CoStepState.Failed), ("timeout", "timeout", CoStepState.Failed),
            ("outside", "unapproved", CoStepState.Skipped), ("retry", "echo", CoStepState.Completed),
            ("output", "write-bytes", CoStepState.Completed)
        })
        {
            int previous = host.ActualProcessStartCount;
            var command = new CoTaskCommand("invoke", policy.TaskId, id, "pkg", action, action == "write-bytes" ? 17 : 1);
            var reply = await policy.HandleAsync(command);
            int delta = host.ActualProcessStartCount - previous;
            steps.Add(new { id, action, reply.Code, state = reply.Step?.State.ToString(),
                processId = delta == 0 ? 0 : pids.Last(), attemptsLeft = reply.Task?.AttemptsLeft });
            Check(reply.Step?.State == expected && reply.Task?.State == CoTaskState.Active &&
                  delta == (expected == CoStepState.Skipped ? 0 : 1), $"Bad {id} receipt: {reply.Code}, starts {delta}.");
            Check(!Directory.Exists(Path.Combine(stage, "steps", id)), "Call directory retained after completion.");
            Check((await policy.HandleAsync(command)).Step == reply.Step &&
                  host.ActualProcessStartCount == previous + delta, "Replay launched a worker.");
        }
        Check((await policy.HandleAsync(new("finish", policy.TaskId))).Ok, "Failed to finish within task budget.");
        var snapshot = policy.Snapshot();
        var counters = snapshot.Counters;
        var budgetConsumed = new
        {
            attempts = budget.MaxAttempts - snapshot.AttemptsLeft,
            bytes = budget.MaxBytes - snapshot.BytesLeft,
            files = budget.MaxFiles - snapshot.FilesLeft
        };
        scheduling = new
        {
            userDecisionCount = counters.UserDecisionCount, taskCardDisplayCount = counters.TaskCardDisplayCount,
            extraConsentPromptCount = counters.ExtraConsentPromptCount, actualProcessStartCount = host.ActualProcessStartCount,
            maxConcurrentProcesses = host.MaxConcurrentProcesses, host.ProfileRegistrationCount, budgetConsumed, isolationMode = host.IsolationMode,
            steps, stepDirectoriesRemaining = Directory.Exists(Path.Combine(stage, "steps"))
                ? Directory.GetDirectories(Path.Combine(stage, "steps")).Length : 0
        };
        Check(host.IsolationMode == ExpectedMode && counters == new CoTaskCounters(1, 1, 0, 6, 6, 0, 0) && host.ActualProcessStartCount == 6 &&
              host.ProfileRegistrationCount == 6 && host.MaxConcurrentProcesses == 1 && budgetConsumed is { attempts: 6, bytes: 17, files: 1 },
            $"Unexpected scheduling totals: {counters}, {budgetConsumed}.");
    }

    // ResumeThread can succeed even when WOW64 fails to initialize. A PID alone is not a live probe.
    private static async Task WaitForProbe(string stage, string id, Task completion)
    {
        string marker = Path.Combine(stage, "steps", id, "probe-ready");
        var clock = Stopwatch.StartNew();
        while (!File.Exists(marker))
        {
            Check(!completion.IsCompleted && clock.Elapsed < Wait, $"Probe {id} exited or timed out before readiness.");
            await Task.Delay(10);
        }
    }

    private async Task Cancellation()
    {
        using var host = NewHost("cancel", new(TimeoutMs: 30000));
        using var task = Approve(Path.Combine(work, "cancel"), host, new(TimeSpan.FromMinutes(2), 5, 128, 5, 2));
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        host.ProcessStarted += _ => { if (Interlocked.Increment(ref starts) == 2) both.TrySetResult(); };
        var first = task.HandleAsync(new("invoke", task.TaskId, "first", "pkg", "timeout"));
        var second = task.HandleAsync(new("invoke", task.TaskId, "second", "pkg", "timeout"));
        await Task.WhenAny(both.Task, first, second).WaitAsync(Wait);
        if (!both.Task.IsCompletedSuccessfully)
        {
            task.Stop();
            var replies = await Task.WhenAll(first, second).WaitAsync(Wait);
            throw new InvalidOperationException("Worker start failed: " + string.Join(", ", replies.Select(r => r.Code)));
        }
        await WaitForProbe(Path.Combine(work, "cancel"), "first", first);
        await WaitForProbe(Path.Combine(work, "cancel"), "second", second);
        Check(task.CancelStep("first") && (await first.WaitAsync(Wait)).Step?.State == CoStepState.Cancelled &&
              task.Snapshot().State == CoTaskState.Active && host.ActiveProcesses == 1,
            "Cancelling a step revoked more than the selected worker.");
        task.Stop();
        Check((await second.WaitAsync(Wait)).Step?.State == CoStepState.Cancelled && host.ActiveProcesses == 0 &&
              host.IsolationMode == ExpectedMode && host.MaxConcurrentProcesses == 2 && task.Snapshot().State == CoTaskState.Stopped,
            "Task stop did not terminate the remaining worker.");
        observations.Add(new { category = "concurrent-stop", host.ActualProcessStartCount, host.MaxConcurrentProcesses,
            host.ActiveProcesses, host.IsolationMode });
    }

    private async Task NoProfileConsent()
    {
        using var host = new CoWorkerHost(Production, Path.Combine(work, "no-consent"));
        Check(host.AvailabilityError == null, $"Invalid production worker: {host.AvailabilityError}.");
        var result = await host.RunAsync("blocked", "echo");
        refusalProcessStarts += host.ActualProcessStartCount;
        var profiles = ReadProfiles();
        observations.Add(new { category = "safe-refusal", fault = "profile-consent-required", result.Code,
            host.ProfileRegistrationCount, host.ActualProcessStartCount, result.ProcessId, profiles });
        Check(!result.Ok && result.Code == "profile-consent-required" && result.ProcessId == 0 &&
              result.IsolationMode == "none" && host.IsolationMode == "none" &&
              host.ProfileRegistrationCount == 0 && host.ActualProcessStartCount == 0 &&
              host.ActiveProcesses == 0 && profiles == profilesBefore,
            $"Missing consent must block before registration: {result.Code}, {host.ProfileRegistrationCount} registrations, " +
            $"{host.ActualProcessStartCount} starts, profiles {profiles}.");
    }

    private async Task RevokeConsent()
    {
        using var host = NewHost("revoke", new(TimeoutMs: 30000));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ProcessStarted += _ => ready.TrySetResult();
        var pending = host.RunAsync("active", "timeout");
        if (await Task.WhenAny(ready.Task, pending).WaitAsync(Wait) == pending)
            throw new InvalidOperationException("Worker start failed: " + (await pending).Code);
        await WaitForProbe(Path.Combine(work, "revoke"), "active", pending);
        // Confirm both OS counters see the live profile. Otherwise zero after cleanup proves nothing.
        ProfileState during;
        try { during = ReadProfiles(); }
        finally { host.SetProfileConsent(false); }
        var cancelled = await pending.WaitAsync(Wait);
        var blocked = await host.RunAsync("blocked", "echo").WaitAsync(Wait);
        var after = ReadProfiles();
        observations.Add(new { category = "profile-revoked", during, after, cancelled, blocked,
            host.ProfileRegistrationCount, host.ActualProcessStartCount, host.ActiveProcesses });
        Check(during is { Packages: 1, Mappings: 1 } && after == profilesBefore &&
              !cancelled.Ok && cancelled.IsolationMode == ExpectedMode && cancelled.Code == "cancelled" &&
              !blocked.Ok && blocked.Code == "profile-consent-required" && blocked.ProcessId == 0 && blocked.IsolationMode == "none" &&
              host.ProfileRegistrationCount == 1 && host.ActualProcessStartCount == 1 && host.ActiveProcesses == 0,
            $"Revocation failed: {cancelled.Code}/{blocked.Code}, active {host.ActiveProcesses}, " +
            $"profiles during {during}, after {after}.");
    }

    private async Task CloseHost()
    {
        using var host = NewHost("closing", new(TimeoutMs: 30000));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ProcessStarted += _ => ready.TrySetResult();
        var pending = host.RunAsync("closing", "timeout");
        if (await Task.WhenAny(ready.Task, pending).WaitAsync(Wait) == pending)
            throw new InvalidOperationException("Worker start failed: " + (await pending).Code);
        await WaitForProbe(Path.Combine(work, "closing"), "closing", pending);
        host.Dispose();
        var r = await pending.WaitAsync(Wait);
        observations.Add(new { category = "host-closed", result = r, host.ActualProcessStartCount, host.ActiveProcesses });
        Check(!r.Ok && r.Code == "cancelled" && r.IsolationMode == ExpectedMode && host.ActiveProcesses == 0,
            $"Host close: {r.Code}.");
    }

    internal static int InterruptionHost(string stage)
    {
        using var host = new CoWorkerHost(Fixture, stage, limits: new(TimeoutMs: 60000), fixture: true,
            allowCoWorkerAppContainerProfile: true);
        host.ProcessStarted += pid =>
        {
            Console.WriteLine(pid);
            Console.Out.Flush();
        };
        var result = host.RunAsync("hanging", "timeout").GetAwaiter().GetResult();
        Console.WriteLine(result.Code);
        return 1;
    }

    private async Task Interrupt()
    {
        string stage = Path.Combine(work, "interruption");
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing test executable.");
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(TopicCIsolationTests).Assembly.Location);
        start.ArgumentList.Add("--task081-isolation-host");
        start.ArgumentList.Add(stage);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Cannot start host.");
        try
        {
            string? line = await child.StandardOutput.ReadLineAsync().WaitAsync(Wait);
            Check(int.TryParse(line, out int pid), $"Child host could not start worker: {line}.");
            await WaitForProbe(stage, "hanging", child.WaitForExitAsync());
            using var worker = Process.GetProcessById(pid);
            interrupted.Add(pid);
            string owned = Path.Combine(stage, "steps", "hanging");
            Check(Directory.Exists(owned) && !worker.HasExited, "Interruption probe never ran.");
            string other = Directory.CreateDirectory(Path.Combine(stage, "steps", "unowned")).FullName;
            string marker = Path.Combine(other, "keep.txt");
            File.WriteAllText(marker, "retain");
            // Kill just the owning process. Only JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE can end its worker here.
            child.Kill(entireProcessTree: false);
            await child.WaitForExitAsync().WaitAsync(Wait);
            await worker.WaitForExitAsync().WaitAsync(Wait);
            CoWorkerHost.Recover(stage);
            CoWorkerHost.Recover(stage);
            Check(!Directory.Exists(owned) && File.ReadAllText(marker) == "retain" &&
                  !Directory.EnumerateFiles(stage, ".worker-*.lease").Any() && ReadProfiles() == profilesBefore,
                "Unsafe or incomplete recovery.");
            observations.Add(new { category = "interrupted", pid, worker.HasExited, ownedRemoved = true, neighbourIntact = true });
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: false);
            await child.WaitForExitAsync().WaitAsync(Wait);
            CoWorkerHost.Recover(stage);
        }
    }

    private async Task Refuse(string fault)
    {
        string root = Directory.CreateDirectory(Path.Combine(work, "refuse-" + fault)).FullName;
        string dir = Path.Combine(root, "worker");
        if (fault == "link") Task045EngineUpdateHardeningTests.CreateJunction(dir, Fixture);
        else Directory.CreateDirectory(dir);
        try
        {
            if (fault is not ("missing" or "link"))
            {
                string exe = Path.Combine(dir, WorkerName);
                byte[] body = File.ReadAllBytes(Path.Combine(Fixture, WorkerName));
                var manifest = JsonNode.Parse(File.ReadAllBytes(Path.Combine(Fixture, "source.json")))!;
                if (fault == "machine")
                {
                    int machine = BitConverter.ToInt32(body, 60) + 4;
                    body[machine] = 0x64;
                    body[machine + 1] = 0x86;
                    manifest["binarySha256"] = Convert.ToHexString(SHA256.HashData(body));
                }
                if (fault == "size") manifest["bytes"] = body.Length + 1;
                if (fault == "hash") body[^1] ^= 1;
                File.WriteAllBytes(exe, body);
                if (fault != "manifest") File.WriteAllText(Path.Combine(dir, "source.json"), manifest.ToJsonString());
            }
            using var host = new CoWorkerHost(dir, Path.Combine(root, "stage"), input,
                fault == "disk" ? new(FreeDiskFloor: long.MaxValue) : null, fixture: fault != "fixture-as-production",
                disableIsolation: fault == "unavailable", allowCoWorkerAppContainerProfile: true);
            if (fault == "after-check")
            {
                Check(host.WorkerSha256.Length == 64, "Initial fixture verification failed.");
                File.WriteAllBytes(Path.Combine(dir, WorkerName), [0]);
            }
            var r = await host.RunAsync("refusal", "echo");
            refusalProcessStarts += host.ActualProcessStartCount;
            observations.Add(new { category = "safe-refusal", fault, r.Code, host.ActualProcessStartCount, r.ProcessId });
            bool expected = fault switch
            {
                "missing" => r.Code == "worker-missing",
                "manifest" => r.Code is "worker-missing" or "worker-invalid",
                "unavailable" => r.Code == "isolation-unavailable",
                "disk" => r.Code == "disk-low",
                _ => r.Code == "worker-invalid"
            };
            Check(expected && !r.Ok && r.ProcessId == 0 && host.ActualProcessStartCount == 0 &&
                  r.IsolationMode == "none" && host.IsolationMode == "none",
                $"{fault} did not fail closed: {r.Code}, {r.ProcessId}, {r.Detail}.");
        }
        finally { if (fault == "link") Directory.Delete(dir); }
    }

    private Task OrdinaryExtraction()
    {
        string source = Directory.CreateDirectory(Path.Combine(work, "ordinary")).FullName;
        byte[] payload = Encoding.UTF8.GetBytes("ordinary read-only fixture" + new string(' ', 128));
        Xp3MappedTests.WriteMappedPackage(Path.Combine(source, "data.xp3"), ("readme.txt", payload, payload));
        var game = new GameScanner().Scan(source).Candidates.Single(c => c.EngineId == "kirikiri");
        var session = new ExtractionService().Extract(game, Path.Combine(work, "ordinary-output"));
        Check(session.Assets.Any(a => File.ReadAllBytes(a.RawPath).SequenceEqual(payload)), "XP3 extraction regressed.");
        return Task.CompletedTask;
    }
}

using System.IO;
using BlueBox.Core;

internal static class TopicCPolicyTests
{
    private const string Inspect = "mock-inspect", Verify = "mock-verify";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    internal sealed class Clock : TimeProvider
    {
        private long ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(Interlocked.Read(ref ticks));
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
    }

    // The blocked executor intentionally ignores cancellation until released. The policy must
    // reject its late result independently of the executor's cooperation.
    private sealed class Probe : ICoTaskExecutor
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Token;
        public int Calls;

        public async Task<CoTaskOutput> ExecuteAsync(CoTaskCommand command, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            if (command.CallId == "hold")
            {
                Token = token;
                Started.TrySetResult();
                await Release.Task.WaitAsync(Timeout).ConfigureAwait(false);
            }
            return command.CallId switch
            {
                "fail" => new(false),
                "oversize" => new(true, 1025),
                "throw" => throw new IOException("test failure"),
                _ => new(true, command.Limit!.Value, 1, command.ToolId!)
            };
        }
    }

    private static CoTaskBinding Fixture(string folder)
    {
        var source = Directory.CreateDirectory(Path.Combine(folder, "source")).FullName;
        var packages = new Dictionary<string, string>();
        foreach (var number in Enumerable.Range(1, 13))
        {
            string name = $"pkg{number}";
            string path = Path.Combine(source, name + ".dat");
            File.WriteAllText(path, name);
            packages.Add(name, path);
        }
        string component = Path.Combine(source, "fixture.txt");
        File.WriteAllText(component, "sample");
        return new("project", "project-id", Directory.CreateDirectory(Path.Combine(folder, "old")).FullName,
            Path.Combine(folder, "new"), source, 2, "mock-build", "round-one", Path.Combine(folder, "stage"),
            packages, [Inspect, Verify], new(TimeSpan.FromMinutes(8), 64, 128, 32, 1))
            { Components = new() { ["fixture"] = component } };
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static T Wait<T>(Task<T> task) => task.WaitAsync(Timeout).GetAwaiter().GetResult();

    private static void Approve(CoTaskPolicy task)
    {
        var card = task.Snapshot();
        Check(task.Decide(true, card.Packages, card.Tools, CoWritePolicy.StageOnly, false, card.Components) &&
              task.BindingDigest?.Length == 64, "The simulated approval was not bound.");
    }

    private static CoTaskCommand Invoke(CoTaskPolicy task, string call, string package = "pkg1",
        string tool = Inspect, int? limit = null) => new("invoke", task.TaskId, call, package, tool, limit);
    private static CoTaskReply Finish(CoTaskPolicy task) => Wait(task.HandleAsync(new("finish", task.TaskId)));

    public static void Run(string root, Action<string, Action> test, Action<string, CoTaskSnapshot> record)
    {
        CoTaskBinding Input(string id) => Fixture(Path.Combine(root, "task080-core", id));
        test("TASK-080 pending requests and repeated denial cannot present or approve a new card", () =>
        {
            using var task = new CoTaskPolicy(Input("denied"));
            var requests = Enumerable.Range(0, 10).Select(_ =>
                Task.Run(() => task.HandleAsync(new("request")))).ToArray();
            Check(Wait(Task.WhenAll(requests)).All(r => r.Code == "pending-decision" && r.Task?.TaskId == task.TaskId),
                "Concurrent requests did not resolve to the host's pending task.");
            Check(!Wait(task.HandleAsync(Invoke(task, "early"))).Ok, "Pending task dispatched.");
            Check(task.Decide(false, [], [], CoWritePolicy.StageOnly, false) &&
                  !task.Decide(true, ["pkg1"], [Inspect], CoWritePolicy.StageOnly, false), "Refusal was reversible.");
            for (int i = 0; i < 10; i++)
                Check(!Wait(task.HandleAsync(new("request"))).Ok &&
                      !Wait(task.HandleAsync(Invoke(task, "later" + i))).Ok, "Agent reopened the rejected task.");
            var view = task.Snapshot();
            Check(view is { State: CoTaskState.Rejected, EffectiveMode: "denied", CanCommit: false,
                AllowedPackageCount: 0, MissingRequirements.Length: > 0 } && view.Counters == new CoTaskCounters(1, 1, 0, 0, 0, 0, 0),
                "A refused task performed work or requested another decision.");
            record("core-deny", view);
        });

        test("TASK-080 13 packages, two tools and 20 attempts share one grant including failed retry", () =>
        {
            var fake = new Probe();
            using var task = new CoTaskPolicy(Input("multi"), fake);
            Approve(task);
            for (int i = 0; i < 20; i++)
            {
                var cmd = Invoke(task, i == 0 ? "fail" : "call-" + i, "pkg" + Math.Max(1, i % 14), i < 14 ? Inspect : Verify);
                var reply = Wait(task.HandleAsync(cmd));
                Check(i == 0 ? !reply.Ok && reply.Step?.State == CoStepState.Failed :
                    reply.Ok && reply.Step?.State == CoStepState.Completed, $"Wrong state at step {i}.");
            }
            Check(Finish(task).Ok, "Could not finish the simulation.");
            var view = task.Snapshot();
            Check(view.Steps.Length == 20 && view.Steps.Select(s => s.PackageId).Distinct().Count() == 13 &&
                view.Steps.Select(s => s.ToolId).Distinct().Count() == 2 && fake.Calls == 20 && view.AttemptsLeft == 44 &&
                view.Counters == new CoTaskCounters(1, 1, 0, 20, 20, 0, 0), "Task-wide counters differ.");
            record("core-twenty", view);
        });

        test("TASK-080 concurrent call replay merges identical normalized parameters and rejects tampering", () =>
        {
            var fake = new Probe();
            using var task = new CoTaskPolicy(Input("duplicate"), fake);
            Approve(task);
            var cmd = Invoke(task, "hold");
            var calls = Enumerable.Range(0, 10).Select(i =>
                Task.Run(() => task.HandleAsync(cmd with { Limit = i % 2 == 0 ? 1 : null }))).ToArray();
            try
            {
                fake.Started.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
                Check(Wait(task.HandleAsync(cmd with { Limit = 2 })).Code == "call-id-conflict" &&
                      Wait(task.HandleAsync(cmd with { PackageId = "pkg2" })).Code == "call-id-conflict" &&
                      Wait(task.HandleAsync(cmd with { ToolId = Verify })).Code == "call-id-conflict" &&
                      !Finish(task).Ok && fake.Calls == 1, "Replay changed parameters or started work twice.");
            }
            finally { fake.Release.TrySetResult(); }
            Check(Wait(Task.WhenAll(calls)).All(r => r.Ok) && Wait(task.HandleAsync(cmd)).Ok &&
                  fake.Calls == 1 && task.Snapshot().Steps.Length == 1, "Concurrent replay started more work.");
            Check(Wait(task.HandleAsync(Invoke(task, "retry"))).Ok && fake.Calls == 2 &&
                task.Snapshot() is { AttemptsLeft: 62, FilesLeft: 31, BytesLeft: 127 },
                "An explicit retry failed to charge the attempt or double-counted its artifact.");
            Check(Finish(task).Ok && Finish(task).Ok &&
                  task.Snapshot().Counters == new CoTaskCounters(1, 1, 0, 2, 2, 0, 0), "Non-idempotent simulation finish.");
            record("core-replay", task.Snapshot());
        });

        test("TASK-080 single package and tool scope cannot be widened through aliases or snapshot mutations", () =>
        {
            var binding = Input("scope");
            using var task = new CoTaskPolicy(binding);
            Check(!task.Decide(true, ["pkg1"], ["unknown"], CoWritePolicy.StageOnly, false) &&
                task.Decide(true, ["pkg1"], [Inspect], CoWritePolicy.StageOnly, false, []), "Invalid grant.");
            var snapshot = task.Snapshot();
            snapshot.Packages[0] = "pkg2";
            snapshot.Tools[0] = Verify;
            binding.Packages["pkg1"] = binding.Packages["pkg2"];
            File.WriteAllText(binding.Packages["pkg2"], "outside");
            File.WriteAllText(binding.Components["fixture"], "deselected");
            Directory.CreateDirectory(binding.StagingRoot);
            File.WriteAllText(Path.Combine(binding.StagingRoot, "receipt"), "local");
            for (int i = 2; i <= 13; i++)
                Check(Wait(task.HandleAsync(Invoke(task, $"try{i}", $"pkg{i}"))).Code == "out-of-scope",
                    "An unapproved package entered the task.");
            Check(Wait(task.HandleAsync(Invoke(task, "other-tool", tool: Verify))).Code == "out-of-scope" &&
                Wait(task.HandleAsync(Invoke(task, "other") with { TaskId = "another" })).Task == null &&
                !Wait(task.HandleAsync(Invoke(task, "path", "../pkg1"))).Ok &&
                !Wait(task.HandleAsync(Invoke(task, "limit", limit: 0))).Ok &&
                !Wait(task.HandleAsync(Invoke(task, "oversized", limit: 1025))).Ok &&
                Wait(task.HandleAsync(Invoke(task, "allowed"))).Ok, "Out-of-scope invocation affected the grant.");
            Check(task.Snapshot() is { State: CoTaskState.Active, Packages: ["pkg1"], Tools: [Inspect],
                Components.Length: 0, Counters: { UserDecisionCount: 1, ExtraConsentPromptCount: 0,
                ExecutorStartCount: 1 } }, "Scope or authorization changed.");
            record("core-single-package", task.Snapshot());
        });

        test("TASK-080 bounded dispatch, queued cancellation and late result never consume a second decision", () =>
        {
            var fake = new Probe();
            using var task = new CoTaskPolicy(Input("cancel"), fake);
            Approve(task);
            var first = task.HandleAsync(Invoke(task, "hold"));
            fake.Started.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
            var second = task.HandleAsync(Invoke(task, "queued"));
            try
            {
                Check(fake.Calls == 1 && task.Snapshot().Steps[1].State == CoStepState.Queued &&
                    Wait(task.HandleAsync(new("cancel", task.TaskId, "queued"))).Ok && !Wait(second).Ok &&
                    task.CancelStep("hold") && fake.Token.IsCancellationRequested, "Cancellation or queue failed.");
            }
            finally { fake.Release.TrySetResult(); }
            Check(!Wait(first).Ok && task.Snapshot() is { State: CoTaskState.Active, AttemptsLeft: 62,
                BytesLeft: 128, FilesLeft: 32 }, "Late reply consumed reserved output or revoked consent.");
            Check(Wait(task.HandleAsync(Invoke(task, "throw"))).Code == "execution-failed" &&
                Wait(task.HandleAsync(Invoke(task, "next", "pkg2"))).Ok && Finish(task).Ok &&
                task.Snapshot().Counters == new CoTaskCounters(1, 1, 0, 4, 3, 0, 0), "Next step did not recover.");
            record("core-cancel", task.Snapshot());
        });

        foreach (string cause in new[] { "input", "component", "build", "round", "clock", "stop", "dispose" })
            test($"TASK-080 revoke {cause} during an in-flight step and block late writes", () =>
            {
                var binding = Input("revoke-" + cause);
                var fake = new Probe();
                var clock = new Clock();
                string build = binding.BuildId, round = binding.BlindRoundId;
                using var task = new CoTaskPolicy(binding, fake, clock,
                    () => build == binding.BuildId && round == binding.BlindRoundId);
                Approve(task);
                Check(Wait(task.HandleAsync(Invoke(task, "early"))).Ok, "No artifact for the revocation test.");
                var call = task.HandleAsync(Invoke(task, "hold", "pkg2"));
                try
                {
                    fake.Started.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
                    switch (cause)
                    {
                        case "input":
                        case "component":
                            var path = cause == "input" ? binding.Packages["pkg13"] : binding.Components["fixture"];
                            var stamp = File.GetLastWriteTimeUtc(path);
                            var bytes = File.ReadAllBytes(path);
                            bytes[0] ^= 1;
                            File.WriteAllBytes(path, bytes);
                            File.SetLastWriteTimeUtc(path, stamp);
                            break;
                        case "build": build = "new-build"; break;
                        case "round": round = "other-round"; break;
                        case "clock":
                            clock.Advance(binding.Budget.Duration);
                            Check(task.Snapshot().SecondsLeft == 0 && fake.Token.IsCancellationRequested,
                                "Expiration did not cancel in-flight work.");
                            break;
                        case "stop": Check(Wait(task.HandleAsync(new("cancel", task.TaskId))).Ok, "Stop failed."); break;
                        case "dispose": task.Dispose(); break;
                    }
                }
                finally { fake.Release.TrySetResult(); }

                CoTaskState expected = cause switch
                {
                    "clock" => CoTaskState.Expired,
                    "stop" or "dispose" => CoTaskState.Stopped,
                    _ => CoTaskState.Invalidated
                };
                Check(!Wait(call).Ok && !Finish(task).Ok && !Wait(task.HandleAsync(Invoke(task, "late"))).Ok &&
                    !task.Decide(true, ["pkg1"], [Inspect], CoWritePolicy.PatchProject, true),
                    "Terminal state accepted operations.");
                var view = task.Snapshot();
                Check(view.State == expected && view.Steps[1].State == CoStepState.Cancelled &&
                    view.Counters == new CoTaskCounters(1, 1, 0, 2, 2, 0, 0) &&
                    Wait(task.HandleAsync(new("result", task.TaskId, "early"))).Ok,
                    "Revoked grant affected previous receipts or admitted late work.");
                record("core-revoke-" + cause, view);
            });

        foreach (string limit in new[] { "attempts", "files", "bytes", "reservation" })
            test($"TASK-080 shared {limit} budget blocks write after exhaustion", () =>
            {
                var original = Input("quota-" + limit);
                var budget = original.Budget;
                budget = limit switch
                {
                    "attempts" => budget with { MaxAttempts = 1 },
                    "files" => budget with { MaxFiles = 1 },
                    "bytes" => budget with { MaxBytes = 1 },
                    _ => budget
                };
                var fake = new Probe();
                using var task = new CoTaskPolicy(original with { Budget = budget }, fake);
                Approve(task);
                Check(Wait(task.HandleAsync(Invoke(task, "first"))).Ok, "Budget rejected the first attempt.");
                var over = Invoke(task, limit == "reservation" ? "oversize" : "over", "pkg2", Verify);
                Check(Wait(task.HandleAsync(over)).Code == "budget-exhausted" && !Finish(task).Ok &&
                    task.Snapshot() is { State: CoTaskState.Invalidated, Counters: { WriteCount: 0, RegisterCount: 0 } } &&
                    fake.Calls == (limit == "reservation" ? 2 : 1), "Exceeded a budget without terminating.");
                record("core-quota-" + limit, task.Snapshot());
            });

        test("TASK-080 reservation before dispatch prevents concurrent overbooking", () =>
        {
            var binding = Input("reserved");
            var fake = new Probe();
            using var task = new CoTaskPolicy(binding with
            {
                Budget = binding.Budget with { MaxConcurrency = 2, MaxBytes = 9 }
            }, fake);
            Approve(task);
            var call = task.HandleAsync(Invoke(task, "hold", limit: 8));
            try
            {
                fake.Started.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
                Check(task.Snapshot().BytesLeft == 1 &&
                    Wait(task.HandleAsync(Invoke(task, "over", "pkg2", Verify, 2))).Code == "budget-exhausted" &&
                    fake.Token.IsCancellationRequested, "Output budget was overbooked.");
            }
            finally { fake.Release.TrySetResult(); }
            Check(!Wait(call).Ok && fake.Calls == 1 && task.Snapshot().BytesLeft == 9, "Late write was counted.");
            record("core-reserved", task.Snapshot());
        });

        foreach (var choice in new[]
        {
            (CoWritePolicy.StageOnly, false), (CoWritePolicy.CreateProject, false),
            (CoWritePolicy.CreateProject, true), (CoWritePolicy.PatchProject, false), (CoWritePolicy.PatchProject, true)
        })
            test($"TASK-094 simulation refuses formal writing, requested {choice.Item1} register={choice.Item2}", () =>
            {
                var (policy, register) = choice;
                var name = $"core-{policy}-{register}";
                using var task = new CoTaskPolicy(Input(name));
                Check(!task.Decide(true, ["pkg1"], [Inspect], CoWritePolicy.StageOnly, true),
                    "Stage-only enabled registration.");
                if (policy != CoWritePolicy.StageOnly)
                    Check(!task.Decide(true, ["pkg1"], [Inspect], policy, register) &&
                        task.Snapshot() is { EffectiveMode: "pending", CanCommit: false, AllowedPackageCount: 0,
                            MissingRequirements.Length: > 0, Counters.UserDecisionCount: 0 },
                        "The host granted a write policy to a simulation.");
                Approve(task);
                Check(Wait(task.HandleAsync(new("status", task.TaskId))) is
                    { EffectiveMode: "simulation-only", CanCommit: false, AllowedPackageCount: 0, MissingRequirements.Length: > 0 },
                    "Simulation was reported as a real permission.");
                Check(!task.Decide(true, ["pkg2"], [Verify], CoWritePolicy.PatchProject, true) &&
                    !Wait(task.HandleAsync(new("approve", task.TaskId))).Ok &&
                    !Wait(task.HandleAsync(new("finish", task.TaskId, ToolId: "register"))).Ok &&
                    Wait(task.HandleAsync(Invoke(task, "one"))).Ok && Finish(task).Ok && Finish(task).Ok,
                    "A client changed the outcome policy.");
                var view = task.Snapshot();
                Check(view is { State: CoTaskState.Completed, EffectiveMode: "simulation-only", CanCommit: false } &&
                    view.Policy == CoWritePolicy.StageOnly && !view.RegisterOnSuccess &&
                    view.Counters is { WriteCount: 0, RegisterCount: 0 } &&
                    !Wait(task.HandleAsync(Invoke(task, "late"))).Ok, "Unexpected finish effects.");
                record(name, view);
            });

        foreach (var strategy in new[] { CoWritePolicy.StageOnly, CoWritePolicy.CreateProject })
            test($"TASK-094 host rejects mixed tools and reports {strategy} separately from pairing", () =>
            {
                var fixture = Input("modes-" + strategy);
                string component = fixture.Components["fixture"];
                var binding = fixture with
                {
                    Components = new() { [CoHxPlan.Component] = component },
                    Tools = [Inspect, Verify, "echo", CoHxPlan.Action, CoHxPlan.Extract],
                    HxPlan = new("offline", "synthetic", SafeFiles.HashFile(component), ["pkg1", "pkg2"]),
                    CommitBridge = new(root)
                };
                using var worker = new BlueBox.Desktop.CoWorkerHost(Path.Combine(root, "missing-worker"), binding.StagingRoot);
                var clock = new Clock();
                using var task = new CoTaskPolicy(binding, worker, clock);
                CoTaskReply Ask(string action) => Wait(task.HandleAsync(new(action, task.TaskId)));
                Check(Ask("request") is { EffectiveMode: "pending", CanCommit: false, AllowedPackageCount: 0,
                    MissingRequirements.Length: > 0 }, "Candidates were counted as approved.");
                string[] native = [CoHxPlan.Component];
                foreach (string diagnostic in new[] { Inspect, Verify, "echo" })
                    Check(!task.Decide(true, ["pkg1"], [diagnostic], CoWritePolicy.CreateProject, false) &&
                        !task.Decide(true, ["pkg1"], [diagnostic], CoWritePolicy.StageOnly, false, native) &&
                        !task.Decide(true, ["pkg1"], [diagnostic, CoHxPlan.Extract], strategy, false, native),
                        "Diagnostics acquired real permissions.");
                Check(!task.Decide(true, [], [CoHxPlan.Extract], strategy, false, native) &&
                    !task.Decide(true, ["pkg3"], [CoHxPlan.Extract], strategy, false, native) &&
                    !task.Decide(true, ["pkg1"], [CoHxPlan.Extract], strategy, false, []) &&
                    !task.Decide(true, ["pkg1"], [CoHxPlan.Action], CoWritePolicy.CreateProject, false, native) &&
                    task.Decide(true, ["pkg1", "pkg2", "pkg1"], [CoHxPlan.Extract], strategy, false, native),
                    "The host did not validate the exact component and package grant.");
                bool write = strategy == CoWritePolicy.CreateProject;
                foreach (string query in new[] { "request", "status" })
                {
                    var reply = Ask(query);
                    Check(reply.EffectiveMode == (write ? "commit-ready" : "stage-only") &&
                        reply.CanCommit == write && reply.AllowedPackageCount == 2 &&
                        (reply.MissingRequirements.Length == 0) == write && reply.Task?.Counters.UserDecisionCount == 1,
                        "The receipt misreported real package scope or commit authority.");
                }
                clock.Advance(binding.Budget.Duration);
                Check(Ask("status") is { EffectiveMode: "expired", CanCommit: false, AllowedPackageCount: 0,
                    MissingRequirements.Length: > 0 } && worker.ActualProcessStartCount == 0 && worker.ProfileRegistrationCount == 0,
                    "Expired permissions remained live or a component was invoked.");
            });

        test("TASK-080 stop races finish while the final binding is being checked", () =>
        {
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            bool pause = false;
            using var task = new CoTaskPolicy(Input("stopped-finish"), stillValid: () =>
            {
                if (!pause) return true;
                entered.Set();
                return release.Wait(Timeout);
            }, monitorValid: () => true);
            Approve(task);
            Check(Wait(task.HandleAsync(Invoke(task, "ok"))).Ok, "Missing candidate artifact.");
            pause = true;
            var finish = task.HandleAsync(new("finish", task.TaskId));
            try
            {
                Check(entered.Wait(Timeout) && task.Snapshot().State == CoTaskState.Finalizing,
                    "Did not enter the finish barrier.");
                task.Stop();
            }
            finally { release.Set(); }
            Check(!Wait(finish).Ok && !Finish(task).Ok &&
                  task.Snapshot() is { State: CoTaskState.Stopped, Counters: { WriteCount: 0, RegisterCount: 0 } },
                "Stopped task published a late result.");
            record("core-finish-stop", task.Snapshot());
        });
    }
}

using System.IO;
using System.Security.Cryptography;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static class TopicCCompatTests
{
    private const string ActionId = CoHxPlan.Action;
    private const string Component = CoHxPlan.Component;
    private const string Package = "evimage";
    private static string Worker => Environment.GetEnvironmentVariable("BLUEBOX_COWORKER_DIR")
        ?? Path.Combine(AppContext.BaseDirectory, "tools", "co-worker");

    private static CoTaskBinding Bind(string source, string stage, string path) =>
        new("scan", Guid.NewGuid().ToString("N"), "", "", source, 0, "task083-test", "", stage,
            new() { [Package] = path }, ["mock-inspect"], new(TimeSpan.FromMinutes(4), 4, 4 << 20, 8, 1));

    private static CoTaskReply Invoke(CoTaskPolicy task, string call = "representative", string package = Package) =>
        task.HandleAsync(new("invoke", task.TaskId, call, package, ActionId)).GetAwaiter().GetResult();

    internal static void Run(string root, Action<string, Action> test)
    {
        var initial = LibraryState();
        TopicCBresTests.Run(root, test);
        TopicCDripTests.Run(root, test);
        TopicCHxMemberTests.Run(root, test);
        test("TASK-083 pending, denied, unselected component, omitted profile consent and out-of-scope inputs never start a worker",
            () => Denials(root));
        test("TASK-083 only a valid task-local external profile can satisfy an authorized step without a worker",
            () => External(root));
        string? stella = Environment.GetEnvironmentVariable("BLUEBOX_TEST_TASK067_REAL");
        if (string.IsNullOrWhiteSpace(stella)) Console.WriteLine("SKIP TASK-083 Stella (BLUEBOX_TEST_TASK067_REAL unset)");
        else test("TASK-083 Stella stops at official coverage without invoking bootstrap or worker", () =>
        {
            string stage = Path.Combine(root, "stella-stage");
            var report = KirikiriEditionInventory.Inspect(stella);
            using var worker = new CoWorkerHost(Worker, stage);
            var binding = Bind(report.ResolvedRoot, stage, Path.Combine(report.ResolvedRoot, "evimage.xp3"));
            var prepared = CoHxPlan.Prepare(binding, report, default, out var error);
            DataJson.Save(Path.Combine(root, "stella.json"), new { report.EditionId, report.RecommendedRoute, report.Packages,
                worker.ActualProcessStartCount, worker.ProfileRegistrationCount, specializedPlan = prepared.HxPlan != null });
            Require(report.RecommendedRoute == "normal-readonly" && report.Packages.Length == 11 &&
                report.Packages.All(p => p.Stage == "official-profile-matched") && ReferenceEquals(prepared, binding) &&
                error == null && prepared.HxPlan == null && !prepared.Tools.Contains(ActionId) &&
                worker.ActualProcessStartCount == 0 && worker.ProfileRegistrationCount == 0 && !Directory.Exists(stage),
                "An ordinary readable build entered the specialized path.");
        });

        string? angels = Environment.GetEnvironmentVariable("BLUEBOX_TEST_C03_ANGELS_JP");
        if (string.IsNullOrWhiteSpace(angels)) Console.WriteLine("SKIP TASK-083 Angels (BLUEBOX_TEST_C03_ANGELS_JP unset)");
        else
        {
            test("TASK-083 Angels static resource chain and approved component identity", () =>
            {
                var data = Xp3BresBootstrap.Read(Path.Combine(angels, "tenshi_sz_Crack.exe"));
                DataJson.Save(Path.Combine(root, "static.json"), data.Evidence);
                Require(data.Seed.Length == 8 && data.Seed.Any(b => b != 0) && data.Parameters.Length > 0 &&
                    data.Prefix.Length > 0 && data.Unique.Length > 0 && data.DllSha256 == ApprovedDll,
                    "Static bootstrap evidence or identity mismatch.");
            });
            // Giving a directory to a read-only regression is never consent to run its native component.
            if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_C04_ALLOW_DERIVE") != "1")
                Console.WriteLine("SKIP TASK-083 isolated action (explicit test profile consent absent)");
            else test("TASK-083 Angels single member in an approved zero-capability task, with complete cleanup",
                () => Angels(root, angels));
        }
        test("TASK-083 no user profile or local engine registration changed", () =>
            Require(initial.SequenceEqual(LibraryState()), "Ordinary XP3 profiles or engine library changed."));
    }

    internal static string[] LibraryState()
    {
        var state = new List<string>();
        foreach (var name in new[] { "profiles", "engine-library" })
        {
            string directory = Path.Combine(BlindRoundPaths.DefaultState, "Data", name);
            if (!Directory.Exists(directory)) continue;
            state.Add(name);
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in Directory.EnumerateFiles(directory, "*", options).Order(StringComparer.Ordinal))
                state.Add($"{file}|{File.GetLastWriteTimeUtc(file).Ticks}|{SafeFiles.HashFile(file)}");
        }
        return [.. state];
    }

    // Only this independently pinned test sample is eligible for the opt-in integration check.
    private const string ApprovedDll = "236966CECBE545A115C6DBB60AE569104204ACE2433E0F507FA6091809CD8EE5";
    private const string ApprovedExe = "FF58C3677A7C7D586475032A9B4F248C6079D373C81F9BD4DFB0850FB75B2BF7";
    private const string ApprovedPackage = "9C6611EA99BDEE9925CCCB6782A9D9403CE30C9EAA3415CC3525E2AFC8E12C1F";

    private static void Denials(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "denied-source")).FullName;
        string stage = Path.Combine(root, "denied-stage");
        string file = Path.Combine(source, "evimage.xp3"), component = Path.Combine(source, "test.exe");
        File.WriteAllText(file, "not an archive");
        File.WriteAllText(component, "not executable");
        var binding = Bind(source, stage, file) with
        {
            Tools = [ActionId], Components = new() { [Component] = component },
            HxPlan = new(new string('A', 32), new string('B', 64), SafeFiles.HashFile(component), [Package])
        };
        using var worker = new CoWorkerHost(Worker, stage);
        using var rejected = new CoTaskPolicy(binding, worker);
        Require(!Invoke(rejected).Ok && rejected.Decide(false, [], [], CoWritePolicy.StageOnly, false) &&
            !Invoke(rejected).Ok, "Dispatch before or after denial.");
        binding.Packages.Add("another", file);
        using var policy = new CoTaskPolicy(binding, worker);
        binding.HxPlan!.Packages[0] = "another";
        Require(!policy.Decide(true, [Package], [ActionId], CoWritePolicy.StageOnly, false),
            "An omitted component selection granted native access.");
        Require(!policy.Decide(true, [Package, "another"], [ActionId], CoWritePolicy.StageOnly, false, [Component]) &&
            !policy.Decide(true, ["another"], [ActionId], CoWritePolicy.StageOnly, false, [Component]),
            "The one-package scope was mutable or allowed multiple packages.");
        Require(!policy.Decide(true, [Package], [ActionId], CoWritePolicy.StageOnly, false, []), "Missing component accepted.");
        Require(policy.Decide(true, [Package], [ActionId], CoWritePolicy.StageOnly, false, [Component]), "Bad scope.");
        var outside = Invoke(policy, "other", "not-approved");
        var withheld = Invoke(policy);
        worker.SetProfileConsent(true);
        var direct = worker.RunAsync("direct", ActionId).GetAwaiter().GetResult();
        worker.SetProfileConsent(false);
        DataJson.Save(Path.Combine(root, "denials.json"), new { outside = outside.Code, withheld = withheld.Code,
            direct = direct.Code, worker.ActualProcessStartCount, worker.ProfileRegistrationCount });
        Require(outside.Code == "out-of-scope" && withheld.Code == "profile-consent-required" && direct.Code == "out-of-scope"
            && worker.ActualProcessStartCount == 0 && worker.ProfileRegistrationCount == 0 && !Directory.Exists(stage),
            $"Unsafe authorization path {outside.Code}/{withheld.Code}/{direct.Code}");
    }

    private static void External(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "external-source")).FullName;
        string component = Path.Combine(source, "holder.exe");
        File.WriteAllText(component, "synthetic placeholder, never executable");
        string file = Path.Combine(source, "evimage.xp3");
        Task067Xp3ModernTests.WriteCoHx(file, Task024ProjectTests.Picture(37), 0, "valid-0");
        foreach (string kind in new[] { "malformed", "directory", "reusable" })
        {
            string stage = Directory.CreateDirectory(Path.Combine(root, "profile-" + kind)).FullName;
            string json = Path.Combine(stage, "drip_program.json");
            if (kind == "directory") Directory.CreateDirectory(json);
            else File.WriteAllBytes(json, kind == "malformed" ? "{}"u8.ToArray() : TopicCDripTests.CreateJson());
            var binding = Bind(source, stage, file) with
            {
                Tools = [ActionId], Components = new() { [Component] = component },
                HxPlan = new(new string('B', 32), new string('C', 64), SafeFiles.HashFile(component), [Package])
            };
            using var worker = new CoWorkerHost(Worker, stage);
            using var task = new CoTaskPolicy(binding, worker);
            Require(task.Decide(true, [Package], [ActionId], CoWritePolicy.StageOnly, false, [Component]), "Bad test binding.");
            worker.SetProfileConsent(true);
            var reply = Invoke(task);
            worker.SetProfileConsent(false);
            Require((kind == "reusable" ? reply.Ok && reply.Step?.HxEvidence is
                    { Code: "verified", Payload.ProfileSource: "external-drip-json" } : reply.Code == "invalid-profile")
                && worker.ActualProcessStartCount == 0 && worker.ProfileRegistrationCount == 0
                && Directory.EnumerateFileSystemEntries(stage).Single() == json,
                $"Unexpected task-local profile handling {kind}: {reply.Code}.");
        }
    }

    private static void Angels(string root, string folder)
    {
        var before = TopicCIsolationTests.ReadProfiles();
        Require(before is { Packages: 0, Mappings: 0 } && TopicCIsolationTests.WorkerIds().Length == 0, "Unclean baseline.");
        string stage = Path.Combine(root, "isolated-task");
        var report = KirikiriEditionInventory.Inspect(folder);
        string xp3 = Path.Combine(report.ResolvedRoot, "evimage.xp3");
        Require(report.RecommendedRoute == "co-extract-candidate" && report.Packages.Length == 13 &&
            report.BlockedPackages.Contains("evimage.xp3") && SafeFiles.HashFile(xp3) == ApprovedPackage, "Wrong XP3 sample.");
        var binding = CoHxPlan.Prepare(Bind(report.ResolvedRoot, stage, xp3), report, default, out string? diagnostic);
        Require(binding.HxPlan is { BootstrapSha256: ApprovedDll, SourceSha256: ApprovedExe, Packages: [Package] } &&
            !Directory.Exists(stage), "Unrecognized bootstrap or used staging folder " + diagnostic);
        using var worker = new CoWorkerHost(Worker, stage);
        Require(worker.AvailabilityError == null, worker.AvailabilityError ?? "production worker missing");
        using var policy = new CoTaskPolicy(binding, worker);
        Require(policy.Decide(true, [Package], [ActionId], CoWritePolicy.StageOnly, false, [Component]), "Task not approved.");
        worker.SetProfileConsent(true);
        var reply = Invoke(policy);
        var evidence = reply.Step?.HxEvidence;
        var replay = Invoke(policy);
        worker.SetProfileConsent(false);
        var done = policy.HandleAsync(new("finish", policy.TaskId)).GetAwaiter().GetResult();
        var after = TopicCIsolationTests.ReadProfiles();
        var remaining = TopicCIsolationTests.WorkerIds();
        var leftovers = Directory.Exists(stage) ? Directory.EnumerateFileSystemEntries(stage, "*", SearchOption.AllDirectories)
            .Where(p => p != Path.Combine(stage, "steps")).Select(Path.GetFileName).ToArray() : [];
        DataJson.Save(Path.Combine(root, "angels.json"), new
        {
            report.EditionId, package = "evimage.xp3", sha256 = ApprovedPackage, reply.Ok, reply.Code,
            worker.WorkerSha256, worker.IsolationMode, worker.ProfileRegistrationCount, worker.ActualProcessStartCount,
            worker.LastDerivation, limits = CoWorkerHost.DeriveLimits, evidence, before, after, remaining, leftovers,
            task = done.Task?.Counters, replayed = replay.Step == reply.Step
        });
        Require(after == before && remaining.Length == 0 && leftovers.Length == 0, "Isolation residue.");
        Require(reply.Ok && done.Ok && replay.Step == reply.Step && worker.ActualProcessStartCount == 1 &&
            worker.ProfileRegistrationCount == 1 && worker.IsolationMode == "appcontainer-zero-cap" &&
            done.Task?.Counters is { UserDecisionCount: 1, ExtraConsentPromptCount: 0, ToolCallCount: 1,
                ExecutorStartCount: 1, WriteCount: 0, RegisterCount: 0 } &&
            evidence is { Stage: "verify", Code: "verified", Index: { Authenticated: true, Records: 106, OuterEntries: 106 },
                MemberMap: { Index: 1, PlainBytes: 57215949 }, Payload: { ProfileSource: "isolated-worker-derived" },
                Verify: { Matches: true, Magic: "PSB", ActualAdler32: "B6270B5A",
                    Sha256: "43A1B12D31BA46706C870B85EBC6938A3FDD2777C9DAAFE8404ACBE1A167AC3E" } },
            $"Single-member proof failed {reply.Code} {worker.LastDerivation?.Code} {evidence?.Stage} {evidence?.Code}");
    }
}

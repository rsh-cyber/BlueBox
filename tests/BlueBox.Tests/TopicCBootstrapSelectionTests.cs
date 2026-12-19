using System.IO;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class TopicCBootstrapSelectionTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-105 identical bootstrap inputs select the signed original in either enumeration order", () =>
        {
            var game = Fixture(root, "same");
            var report = KirikiriEditionInventory.Inspect(game);
            var main = report.Programs.Single(p => p.Role == "main-executable");
            var loader = report.Programs.Single(p => p.Role == "crack-or-loader");
            Require(main.HasSignature && !loader.HasSignature && main.Sha256 != loader.Sha256,
                "The test must use two distinct x86 host images.");
            ExpectSource(report, main.RelativePath);
        });

        test("TASK-105 bootstrap ranking prefers role, then sidecar signature, then relative path", () =>
        {
            var game = Fixture(root, "ranking", signOriginal: false);
            File.WriteAllText(Path.Combine(game, "Game_crack.exe.sig"), "fixture");
            ExpectSource(KirikiriEditionInventory.Inspect(game), "Game.exe");
            foreach (string name in new[] { "Zulu.exe", "Victor.exe" })
            {
                File.Copy(Path.Combine(game, "Game.exe"), Path.Combine(game, name));
                File.WriteAllText(Path.Combine(game, name + ".sig"), "fixture");
                ExpectSource(KirikiriEditionInventory.Inspect(game), name);
            }
        });

        test("TASK-106 distinct bootstrap DLLs remain ranked options in either enumeration order", () =>
        {
            var game = Fixture(root, "conflict", other: TopicCBresTests.BuildPlanFixture(unique: "Another"));
            ExpectChoices(KirikiriEditionInventory.Inspect(game), sameDll: false);
        });

        test("TASK-106 different startup prefixes remain separate after two matching DLLs", () =>
        {
            var game = Fixture(root, "prefix", other: TopicCBresTests.BuildPlanFixture(prefix: "Other prefix"));
            File.Copy(Path.Combine(game, "Game.exe"), Path.Combine(game, "Other.exe"));
            ExpectChoices(KirikiriEditionInventory.Inspect(game), sameDll: true);
        });

        test("TASK-106 broken XP3 and unusable x86 EXE stay visible without poisoning a verified sibling", () =>
        {
            var game = Fixture(root, "damaged");
            CatSystemArchiveTests.WritePe(game, "Bad.exe", null, includeKey: false);
            var binding = Binding(game);
            string broken = binding.Packages["bad"] = Path.Combine(game, "broken.xp3");
            File.WriteAllBytes(broken, new byte[256]);
            var report = KirikiriEditionInventory.Inspect(game);
            Require(report.RecommendedRoute == "incomplete-or-ambiguous" &&
                report.Packages.Any(p => p is { RelativePath: "broken.xp3", Family: "malformed", Stage: "directory-unreadable" }) &&
                report.BlockedPackages.Contains("broken.xp3") && CoHxPlan.CanPreview(report, default, out var hint) &&
                !string.IsNullOrEmpty(hint), "Static damage was hidden or incorrectly denied the sandbox route.");
            var prepared = CoHxPlan.Prepare(binding, report, default, out _);
            Require(prepared.HxSkippedPackages is ["broken.xp3"] && prepared.HxPlan is { Packages: ["pkg1"] } &&
                prepared.HxPlanCandidates is [{ Plan.Packages: ["pkg1"] }] &&
                prepared.HxWarnings.Any(w => w.Contains("Bad.exe")) &&
                prepared.Components[CoHxPlan.Component] == Path.Combine(game, "Game.exe"),
                "An unreadable package or invalid program entered the grant or disappeared from diagnostics.");
            Require(CoHxPlan.Prepare(binding with { SourceRoot = root }, report, default, out _).HxPlan == null &&
                CoHxPlan.Prepare(binding with { Packages = new() { ["bad"] = broken } }, report, default, out _).HxPlan == null,
                "A mismatched root or damaged-only selection created a grant.");
            File.WriteAllBytes(binding.Packages["pkg1"],
                Xp3Tests.MakeOrdinary(("story.ks", "Plain script."u8.ToArray(), false)));
            var plain = KirikiriEditionInventory.Inspect(game);
            Require(!CoHxPlan.CanPreview(plain, default, out _) &&
                CoHxPlan.Prepare(binding, plain, default, out _).HxPlan == null,
                "A bootstrap alone enabled sandbox decryption without protected archives.");
        });

        test("TASK-106 an exclusively locked XP3 cannot block preparation or input capture for a valid archive", () =>
        {
            string game = Fixture(root, "locked");
            var binding = Binding(game);
            string locked = binding.Packages["busy"] = Path.Combine(game, "busy.xp3");
            File.Copy(binding.Packages["pkg1"], locked);
            using var held = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None);
            var launcher = binding.Packages["launcher"] = Path.Combine(game, "Game_crack.exe");
            using var heldProgram = new FileStream(launcher, FileMode.Open, FileAccess.Read, FileShare.None);
            var report = KirikiriEditionInventory.Inspect(game);
            Require(report.RecommendedRoute == "incomplete-or-ambiguous" &&
                report.Packages.Any(p => p is { RelativePath: "busy.xp3", Family: "malformed", Stage: "directory-unreadable" }) &&
                CoHxPlan.CanPreview(report, default, out _), "The unavailable input was hidden or denied the whole edition.");
            var prepared = CoHxPlan.Prepare(binding, report, default, out _);
            using var host = new CoWorkerHost(Path.Combine(AppContext.BaseDirectory, "tools", "co-worker"), binding.StagingRoot);
            using var policy = new CoTaskPolicy(prepared, host);
            Require(prepared.HxSkippedPackages is ["busy.xp3"] && prepared.HxPlan is { Packages: ["pkg1"] } &&
                prepared.HxWarnings.Any(w => w.Contains("Game_crack.exe")) &&
                policy.Snapshot().Packages is ["pkg1"] &&
                !policy.Decide(true, ["busy"], [CoHxPlan.Extract], CoWritePolicy.StageOnly, false, [CoHxPlan.Component]) &&
                policy.Decide(true, ["pkg1"], [CoHxPlan.Extract], CoWritePolicy.StageOnly, false, [CoHxPlan.Component]) &&
                host.ActualProcessStartCount == 0, "A locked file reached input capture or the approved package scope.");
        });

        test("TASK-106 authorization rejects stale or forged sources without mutating the pending task", () =>
        {
            string game = Fixture(root, "changed", other: TopicCBresTests.BuildPlanFixture(unique: "Another"));
            var binding = CoHxPlan.Prepare(Binding(game), KirikiriEditionInventory.Inspect(game), default, out _);
            var first = binding.HxPlanCandidates[0];
            var second = binding.HxPlanCandidates[1];
            using var host = new CoWorkerHost(Path.Combine(AppContext.BaseDirectory, "tools", "co-worker"), binding.StagingRoot);
            using var policy = new CoTaskPolicy(binding, host);
            bool Approve(int? index) => policy.Decide(true, ["pkg1"], [CoHxPlan.Extract], CoWritePolicy.StageOnly,
                false, [CoHxPlan.Component], null, index);
            Require(!Approve(null) && !Approve(-1) && !Approve(2) &&
                !policy.Decide(true, ["pkg1"], ["mock-inspect"], CoWritePolicy.StageOnly, false, [], null, 0) &&
                !policy.Decide(true, ["pkg1"], [CoHxPlan.Extract], CoWritePolicy.StageOnly, false, [second.Path], null, 1),
                "An implicit, out-of-range, simulation or forged source choice was authorized.");

            // Stale secondary source must not fall back to the original. Changing the caller's table
            // must not replace the verified source, the package list or the display order in the policy.
            binding.HxPlanCandidates[0] = second;
            binding.HxPlanCandidates[1] = first;
            first.Plan.Packages[0] = "forged";
            var modified = File.GetLastWriteTimeUtc(second.Path);
            var replacement = File.ReadAllBytes(second.Path);
            replacement[0x88] ^= 1; // Same length and timestamp, different source digest.
            File.WriteAllBytes(second.Path, replacement);
            File.SetLastWriteTimeUtc(second.Path, modified);
            Require(!Approve(1) && policy.Snapshot() is { State: CoTaskState.PendingDecision, Counters.UserDecisionCount: 0 } &&
                policy.AuthorizedBinding == null && policy.BindingDigest == null,
                "A changed executable was accepted, silently replaced or consumed the approval.");
            Require(Approve(0) && policy.AuthorizedBinding is { HxPlan.Packages: ["pkg1"] } approved &&
                approved.Components.Count == 1 && approved.Components[CoHxPlan.Component] == first.Path &&
                approved.HxPlan.SourceSha256 == first.Plan.SourceSha256 &&
                approved.HxPlan.BootstrapSha256 == first.Plan.BootstrapSha256 && !Approve(1) &&
                host.ActualProcessStartCount == 0, "The independent original source could not be frozen after rejection.");
        });

        test("TASK-106 wire requests cannot select a source or inject host-only plan fields", () =>
        {
            foreach (string name in new[] { "candidateIndex", "hxPlanCandidates", "sourcePath", "bootstrapRva", "sourceSha256" })
            {
                string json = JsonSerializer.Serialize(new Dictionary<string, object> { ["action"] = "request", [name] = 1 });
                try { _ = JsonSerializer.Deserialize<CoTaskCommand>(json, CoTaskWire.Json); }
                catch (JsonException) { continue; }
                throw new InvalidDataException("The broker accepted a host-only plan field.");
            }
        });
    }

    internal static string Fixture(string root, string name, bool signOriginal = true, byte[]? other = null)
    {
        string game = Directory.CreateDirectory(Path.Combine(root, "task105-selection", name)).FullName;
        Task067Xp3ModernTests.WriteInventoryHx(game);
        byte[] original = TopicCBresTests.BuildPlanFixture();
        File.WriteAllBytes(Path.Combine(game, "Game.exe"), original);
        if (signOriginal) File.WriteAllText(Path.Combine(game, "Game.exe.sig"), "fixture");
        other ??= (byte[])original.Clone();
        other[0x88] ^= 1; // Change only the host COFF timestamp, outside the embedded resources.
        File.WriteAllBytes(Path.Combine(game, "Game_crack.exe"), other);
        return game;
    }

    private static CoTaskBinding Binding(string game) =>
        new("scan", "fixture", "", "", game, 0, "fixture", "", game + "-stage",
            new() { ["pkg1"] = Path.Combine(game, "evimage.xp3") }, ["mock-inspect"],
            new(TimeSpan.FromMinutes(1), 1, 1024, 1, 1));

    private static void ExpectSource(KirikiriEditionReport report, string source)
    {
        foreach (var order in new[] { report.Programs, report.Programs.Reverse().ToArray() })
        {
            var input = report with { Programs = order };
            var binding = Binding(input.ResolvedRoot);
            Require(CoHxPlan.CanPreview(input, default, out var preview) && preview == null, "Preview: " + preview);
            var prepared = CoHxPlan.Prepare(binding, input, default, out var diagnostic);
            string expected = Path.Combine(binding.SourceRoot, source);
            Require(diagnostic == null && prepared.HxPlan is { Packages: ["pkg1"] } plan &&
                prepared.HxPlanCandidates is [var only] && only.Path == expected &&
                prepared.Components[CoHxPlan.Component] == expected && plan.SourceSha256 == SafeFiles.HashFile(expected) &&
                plan.BootstrapSha256 == Xp3BresBootstrap.Read(expected).DllSha256 &&
                !Directory.Exists(binding.StagingRoot), "Incorrect source or digest: " + diagnostic);
        }
    }

    private static void ExpectChoices(KirikiriEditionReport report, bool sameDll)
    {
        var binding = Binding(report.ResolvedRoot);
        foreach (var order in new[] { report.Programs, report.Programs.Reverse().ToArray() })
        {
            var input = report with { Programs = order };
            Require(CoHxPlan.CanPreview(input, default, out var hint) && !string.IsNullOrEmpty(hint),
                "Multiple sources were either hidden or treated as a veto.");
            var prepared = CoHxPlan.Prepare(binding, input, default, out _);
            Require(prepared.HxPlanCandidates is [var first, var second] && first.HasSignature && !second.HasSignature &&
                first.Path == Path.Combine(binding.SourceRoot, "Game.exe") &&
                second.Path == Path.Combine(binding.SourceRoot, "Game_crack.exe") &&
                prepared.Components[CoHxPlan.Component] == first.Path && prepared.HxPlan?.SourceSha256 == first.Plan.SourceSha256 &&
                (first.Plan.BootstrapSha256 == second.Plan.BootstrapSha256) == sameDll &&
                prepared.HxPlanCandidates.All(c => c.Plan.Packages is ["pkg1"] &&
                    c.Plan.SourceSha256 == SafeFiles.HashFile(c.Path) &&
                    c.Plan.BootstrapSha256 == Xp3BresBootstrap.Read(c.Path).DllSha256) &&
                !Directory.Exists(binding.StagingRoot), "Wrong default, ordering, deduplication or source evidence.");
        }
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidDataException(reason);
    }
}

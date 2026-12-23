using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class TopicCEditionInventoryTests
{
    private const string Title = "天使☆騒々 RE-BOOT！";
    private const string Tool = "bluebox_kirikiri_inspect";
    private const string Normal = "normal-readonly";
    private const string Candidate = "co-extract-candidate";
    private const string Incomplete = "incomplete-or-ambiguous";

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "c03-inventory")).FullName;
        string Folder(string name) => Directory.CreateDirectory(Path.Combine(work, name)).FullName;

        test("TASK-082 single wrapper resolves to the plain build with static PE, versions and opt-in file hashes", () =>
        {
            string outer = Folder("wrapper");
            string game = Directory.CreateDirectory(Path.Combine(outer, Title)).FullName;
            string main = CatSystemArchiveTests.WritePe(game, "Game.exe", null, includeKey: false);
            File.WriteAllText(main + ".sig", "companion");
            string plugin = Directory.CreateDirectory(Path.Combine(game, "plugin")).FullName;
            File.WriteAllBytes(Path.Combine(plugin, "sample.dll"), Task062InspectAndProbeTests.MakeInspectPeImage());
            string data = Plain(game, "data.xp3", Enumerable.Repeat((byte)'A', 180_000).ToArray());
            File.WriteAllText(data + ".sig", "companion");
            string patch = Plain(game, "patch2.xp3", "patch"u8.ToArray());
            File.WriteAllText(Path.Combine(game, "patch.txt"), "1.11");
            var before = Snapshot(outer);
            var quick = KirikiriEditionInventory.Inspect(outer);
            var full = KirikiriEditionInventory.Inspect(game, hash: true);
            Require(quick.SelectedRoot == outer && quick.ResolvedRoot == game && full.ResolvedRoot == game &&
                quick.EditionId == full.EditionId && !string.IsNullOrWhiteSpace(quick.EditionId),
                "Wrapper or --hash changed the identity of the same build.");
            Require(quick.MainArchitecture == "x86" && quick.Programs.Any(p => p is
                { Role: "main-executable", Architecture: "x86", HasSignature: true } && EqualHash(p.Sha256, Digest(main))) &&
                quick.Programs.Any(p => p is { Role: "plugin", Architecture: "x64", ProductName: "Sample Product",
                    CompanyName: "Example Studio", FileVersion: "1.2.3.4", ProductVersion: "0.0.0.0" }), "Static program/plugin metadata lost.");
            Require(quick.RecommendedRoute == Normal && quick.BlockedPackages.Length == 0 && quick.Packages.Length == 2 &&
                quick.Packages.All(p => p is { Family: "plain", DirectoryReadable: true, Entries: 1, ProtectedEntries: 0,
                    Stage: "plain-readable", Sha256: null }) &&
                quick.Packages.Any(p => p is { Role: "primary", HasSignature: true }) &&
                quick.Packages.Any(p => p is { Role: "patch", HasSignature: false }) && quick.Clues.Length > 0,
                "A clean XP3 or patch was misclassified.");
            foreach (string path in new[] { data, patch })
            {
                var first = quick.Packages.Single(p => p.RelativePath == Path.GetFileName(path));
                var second = full.Packages.Single(p => p.RelativePath == first.RelativePath);
                byte[] bytes = File.ReadAllBytes(path);
                int count = Math.Min(65536, bytes.Length);
                byte[] length = new byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(length, bytes.LongLength);
                byte[] input = [.. bytes[..count], .. bytes[^count..], .. length];
                Require(first.Bytes == bytes.Length && first.QuickFingerprint == second.QuickFingerprint &&
                    EqualHash(first.QuickFingerprint, SHA256.HashData(input)) && EqualHash(second.Sha256, Digest(path)),
                    "Incorrect head/tail/length fingerprint or full SHA-256 for " + path);
            }
            Require(before.SequenceEqual(Snapshot(outer)), "Read-only inventory modified the selected tree.");
        });

        test("TASK-082 same title and path separate equal-size PE, plugin, XP3 and patch changes", () =>
        {
            string game = Folder(Path.Combine("identity", Title));
            string main = CatSystemArchiveTests.WritePe(game, "Game.exe", null, includeKey: false);
            string plugins = Directory.CreateDirectory(Path.Combine(game, "plugin")).FullName;
            string plugin = Path.Combine(plugins, "sample.dll");
            File.WriteAllBytes(plugin, Task062InspectAndProbeTests.MakeInspectPeImage());
            Plain(game, "data.xp3", "original"u8.ToArray());
            string Id() => KirikiriEditionInventory.Inspect(game).EditionId;
            var ids = new HashSet<string> { Id() };
            foreach (string path in new[] { main, plugin })
            {
                byte[] image = File.ReadAllBytes(path);
                image[^1] ^= 1;
                File.WriteAllBytes(path, image);
                Require(ids.Add(Id()), "Equal-size PE replacement did not change editionId: " + path);
            }
            Plain(game, "data.xp3", "modified"u8.ToArray());
            Require(ids.Add(Id()), "XP3 bytes ignored by editionId.");
            Plain(game, "patch.xp3", "patch"u8.ToArray());
            Require(ids.Add(Id()), "Patch combination ignored by editionId.");
            string stable = Id();
            Plain(Directory.CreateDirectory(Path.Combine(game, "原版备份")).FullName, "data.xp3", [1]);
            File.WriteAllText(Path.Combine(game, "说明.txt"), "comment");
            Require(stable == Id(), "Peripheral files polluted editionId.");
            string languagePatch = Path.Combine(game, "chsgrp.pck");
            File.WriteAllBytes(languagePatch, [1, 2, 3]);
            string translated = Id();
            File.WriteAllBytes(languagePatch, [1, 3, 2]);
            Require(stable != translated && translated != Id(), "A runtime language patch was not part of editionId.");
        });

        test("TASK-082 absent, empty, peripheral-only and damaged directories cannot imply a supported game", () =>
        {
            string missing = Path.Combine(work, "absent");
            bool refused = false;
            try { KirikiriEditionInventory.Inspect(missing); }
            catch (Exception ex) when (ex is IOException or ArgumentException) { refused = true; }
            Require(refused && !Directory.Exists(missing), "Missing source created or accepted.");
            string game = Folder("incomplete");
            Require(KirikiriEditionInventory.Inspect(game).RecommendedRoute == Incomplete, "Empty game accepted.");
            foreach (string name in new[] { "savedata", "原版备份", "官方修正补丁备份", "汉化补丁单独备份分流", "全CG存档" })
            {
                string peripheral = Directory.CreateDirectory(Path.Combine(game, name)).FullName;
                Plain(peripheral, "data.xp3", [1]);
                CatSystemArchiveTests.WritePe(peripheral, "Game.exe", null, includeKey: false);
            }
            foreach (string name in new[] { "readme.txt", "index.html", "Game.exe.sig", "unins000.exe" })
                File.WriteAllText(Path.Combine(game, name), "peripheral");
            var report = KirikiriEditionInventory.Inspect(game);
            Require(report.RecommendedRoute == Incomplete && report.Packages.Length == 0 && report.Programs.Length == 0 &&
                new[] { "savedata", "原版备份", "官方修正补丁备份", "汉化补丁单独备份分流", "全CG存档",
                    "readme.txt", "index.html", "Game.exe.sig", "unins000.exe" }.All(name =>
                    report.Peripheral.Any(item => item.RelativePath.TrimEnd('/', '\\') == name)),
                "Peripheral-only data leaked into the primary build.");
            var backup = KirikiriEditionInventory.Inspect(Path.Combine(game, "原版备份"));
            Require(backup.RecommendedRoute == Incomplete && backup.Packages.Length == 0, "Backup promoted to a game.");
            string invalid = Path.Combine(game, "data.xp3");
            File.WriteAllBytes(invalid, []);
            var empty = KirikiriEditionInventory.Inspect(game);
            Require(empty.RecommendedRoute == Incomplete && empty.Packages.Single().Stage == "missing-or-empty",
                "Empty package did not identify its failure stage.");
            File.WriteAllBytes(invalid, new byte[256]);
            var damaged = KirikiriEditionInventory.Inspect(game);
            Require(damaged.RecommendedRoute == Incomplete && damaged.Packages.Single() is
                { Family: "malformed", DirectoryReadable: false, Stage: "directory-unreadable" },
                "Malformed directory promoted to readable or protected.");
        });

        test("TASK-082 sibling games are not merged and a patch in isolation is incomplete", () =>
        {
            string outer = Folder("siblings");
            Plain(Directory.CreateDirectory(Path.Combine(outer, "A")).FullName, "data.xp3", "first"u8.ToArray());
            Plain(Directory.CreateDirectory(Path.Combine(outer, "B")).FullName, "data.xp3", "second"u8.ToArray());
            var ambiguous = KirikiriEditionInventory.Inspect(outer);
            Require(ambiguous.RecommendedRoute == Incomplete && ambiguous.ResolvedRoot == outer &&
                ambiguous.Packages.Length == 0, "Sibling games were merged or one was chosen arbitrarily.");
            string patches = Folder("patches");
            Plain(patches, "patch.xp3", "patch"u8.ToArray());
            Plain(patches, "patch2.xp3", "more"u8.ToArray());
            var report = KirikiriEditionInventory.Inspect(patches);
            Require(report.RecommendedRoute == Incomplete && report.Packages.Length == 2 &&
                report.Packages.All(p => p.Role == "patch"), "Patches were treated as a complete installation.");
        });

        test("TASK-105 an XP3-named PE module contributes to edition identity but never to package coverage", () =>
        {
            string game = Folder("hx-with-companion");
            Task067Xp3ModernTests.WriteInventoryHx(game);
            var original = KirikiriEditionInventory.Inspect(game);
            const string name = "patch4.xp3";
            string path = WriteXp3Program(game, name);
            File.WriteAllText(path + ".sig", "companion");
            var before = Snapshot(game);
            var report = KirikiriEditionInventory.Inspect(game);
            RequireBlocked(report);
            Require(report.Packages.Single().Family == "Hxv4" && report.Programs.Single() is
                    { RelativePath: name, Role: "patch-companion", Architecture: "x86", HasSignature: true } module &&
                    module.Bytes == new FileInfo(path).Length && EqualHash(module.Sha256, Digest(path)) &&
                    report.Warnings.Any(w => w.Contains(name) && w.Contains("PE") && w.Contains("排除")) &&
                    report.EditionId != original.EditionId &&
                    report.EditionId == KirikiriEditionInventory.Inspect(game, hash: true).EditionId,
                "Companion program identity, signature, warning or static architecture was lost.");
            var entrance = new GameScanner().Scan(game).Candidates.Single(c => c.EngineId == "kirikiri");
            Require(new ScanSourceOverview(entrance).Rows.Single().Source == "evimage.xp3" &&
                !entrance.Packages.Contains(path) && !entrance.IndependentSources.ContainsKey(path) &&
                !entrance.ResourceFileExamples.Contains(name) && !entrance.Warnings.Any(w => w.Contains(name)),
                "A PE module resurfaced as an unclaimed or extractable archive.");
            Require(before.SequenceEqual(Snapshot(game)), "Scanning modified the PE companion or source archive.");
            var bytes = File.ReadAllBytes(path);
            bytes[^1] ^= 1;
            File.WriteAllBytes(path, bytes);
            Require(KirikiriEditionInventory.Inspect(game).EditionId != report.EditionId,
                "A same-size PE companion replacement did not change the edition identity.");
        });

        test("TASK-105 only byte-identical backup XP3s are omitted from the selected installation", () =>
        {
            string game = Folder("backup-copy");
            Task067Xp3ModernTests.WriteInventoryHx(game);
            string backup = Directory.CreateDirectory(Path.Combine(game, "原版备份")).FullName;
            string copy = Path.Combine(backup, "evimage.xp3");
            File.Copy(Path.Combine(game, "evimage.xp3"), copy);
            static int Archives(string path) => new GameScanner().Scan(path).Candidates
                .Where(c => c.EngineId == "kirikiri").SelectMany(c => new ScanSourceOverview(c).Rows)
                .Count(p => p.Source.EndsWith(".xp3", StringComparison.OrdinalIgnoreCase));
            Require(Archives(game) == 1 && Archives(backup) == 1, "Backup selection lost its only archive.");
            var changed = File.ReadAllBytes(copy);
            changed[^1] ^= 1;
            File.WriteAllBytes(copy, changed);
            Require(Archives(game) == 2, "A different same-size backup was silently suppressed.");
        });

        test("TASK-105 invalid XP3, MZ and truncated PE siblings still mark an Hxv4 inventory incomplete", () =>
        {
            string game = Folder("hx-with-damage");
            Task067Xp3ModernTests.WriteInventoryHx(game);
            const string name = "broken.xp3";
            string path = WriteXp3Program(game, name);
            byte[] image = File.ReadAllBytes(path);
            byte[] mz = new byte[256];
            "MZ"u8.CopyTo(mz);
            byte[] objectOnly = (byte[])image.Clone();
            objectOnly[0x96] &= 0xfd;
            foreach (byte[] damaged in new[] { new byte[256], mz, image[..160], image[..^1], objectOnly })
            {
                File.WriteAllBytes(path, damaged);
                var report = KirikiriEditionInventory.Inspect(game);
                Require(report.RecommendedRoute == Incomplete && report.Programs.Length == 0 &&
                    report.Packages.Any(p => p is { RelativePath: name, Family: "malformed", Stage: "directory-unreadable" }) &&
                    report.BlockedPackages.Contains(name),
                    "A damaged sibling was discarded as a valid PE program.");
                var entrance = new GameScanner().Scan(game).Candidates.Single(c => c.EngineId == "kirikiri");
                Require(new ScanSourceOverview(entrance).Rows.Any(row => row.Source == name && !row.DirectoryReadable),
                    "The ordinary scan concealed a damaged package.");
            }
            byte[] archive = Xp3Tests.MakeOrdinary(("story.ks", "script"u8.ToArray(), false));
            foreach (int padding in new[] { 0, 4096, 65536 })
            {
                File.WriteAllBytes(path, [.. image, .. new byte[padding], .. archive]);
                Require(!KirikiriEditionInventory.IsXp3Program(path) &&
                    KirikiriEditionInventory.Inspect(game).RecommendedRoute == Incomplete,
                    "A PE with an XP3 overlay was treated as a bare program.");
            }
        });

        test("TASK-082 title and compatibility leads cannot authenticate a tampered Hxv4 name index", () =>
        {
            string game = Folder(Path.Combine("hx", Title));
            Task067Xp3ModernTests.WriteInventoryHx(game);
            var before = Snapshot(game);
            var report = KirikiriEditionInventory.Inspect(game);
            Require(report.Packages.Single().Family == "Hxv4", "Lost Hxv4 structure.");
            RequireBlocked(report);
            RequireLeads(report);
            Require(before.SequenceEqual(Snapshot(game)), "Unverified index caused source writes.");
        });

        test("TASK-082 a valid official index cannot vouch for a damaged representative payload", () =>
        {
            string game = Folder(Path.Combine("payload", "RIDDLE JOKER"));
            Task067Xp3ModernTests.WriteInventoryPayload(game, damaged: false);
            var supported = KirikiriEditionInventory.Inspect(game);
            Require(supported.RecommendedRoute == Normal && supported.BlockedPackages.Length == 0 &&
                supported.Packages.Single() is { Stage: "official-profile-matched", OfficialProfile: not null },
                "Valid official profile rejected.");
            Task067Xp3ModernTests.WriteInventoryPayload(game, damaged: true);
            var damaged = KirikiriEditionInventory.Inspect(game);
            RequireBlocked(damaged);
            Require(damaged is { TrustedRoute: "review-required", DeferredPackages.Length: 0, ApprovableCount: 0 } &&
                supported is { TrustedRoute: "normal-readonly", StaticCandidateCount: 0, ApprovableCount: 0 },
                "TASK-113 actual payload failure confused with a deferred scan or a sandbox grant.");
            Require(damaged.Packages.Single().Stage == "profile-unverified", "Damaged payload not reported.");
        });

        test("TASK-082 only blocked Kirikiri scans include an edition and stage in the co-extraction brief", () =>
        {
            string blocked = Folder(Path.Combine("brief", Title));
            Task067Xp3ModernTests.WriteInventoryHx(blocked);
            var inventory = KirikiriEditionInventory.Inspect(blocked);
            string text = Brief(blocked);
            Require(text.Contains(inventory.EditionId, StringComparison.Ordinal) &&
                text.Contains("name-index", StringComparison.Ordinal) && text.Contains(Tool, StringComparison.Ordinal),
                "Blocked scan omitted the editionId, failed stage or read-only tool.");
            string clean = Folder(Path.Combine("brief", "plain"));
            Plain(clean, "data.xp3", "ordinary"u8.ToArray());
            string ordinary = Brief(clean);
            Require(!ordinary.Contains(Tool, StringComparison.Ordinal) &&
                !ordinary.Contains(KirikiriEditionInventory.Inspect(clean).EditionId, StringComparison.Ordinal),
                "Ordinary scan suggested an unnecessary extension.");

            string Brief(string game)
            {
                var scan = new GameScanner().Scan(game);
                var candidate = scan.Candidates.Single(c => c.EngineId == "kirikiri");
                return AgentWorkspaceBrief.FromScan(work, scan, candidate).Text;
            }
        });

        test("TASK-088 ordinary XP3 scan separates protected entries from readable siblings", () =>
        {
            string mixed = Folder(Path.Combine("protected-scan", Title));
            Plain(mixed, "unencrypted.xp3", "ordinary"u8.ToArray());
            Task067Xp3ModernTests.WriteInventoryHx(mixed);
            var game = new GameScanner().Scan(mixed).Candidates.Single(c => c.EngineId == "kirikiri");
            var scan = new ScanSourceOverview(game);
            var blocked = scan.Rows.Single(p => p.Source == "evimage.xp3");
            Require(blocked is { DirectoryReadable: true, ContentEntries: 0, VerifiedContent: 0, RejectedEntries: > 0 }
                && scan.Description.Contains("无直接可读内容") && scan.Description.Contains("AI 共解")
                && game.Evidence.Any(e => e.Path == blocked.Source && e.Description.Contains("受保护封包"))
                && game.Evidence.Any(e => e.Path == "unencrypted.xp3" && e.Description.StartsWith("XP3 目录与内容抽验已记录")),
                "Mixed XP3 scan confused directory evidence with content coverage.");
            Require(game.CanExtract && game.Packages.Any(p => Path.GetFileName(p) == "unencrypted.xp3")
                && game.ReaderTrials.Any(trial => trial.Source == blocked.Source && trial.NextCheck.Contains("AI 共解")),
                "Blocked XP3 must not disable supported siblings or advise ordinary extraction.");
        });

        test("TASK-088 XP3 scan separates notice-only, rejected, deferred and temporary rows", () =>
        {
            var row = new PackageCoverage { Source = "data.xp3", Format = "XP3", DirectoryReadable = true,
                DirectoryEntries = 1, PlaceholderEntries = 1, Verified = 1, Sampled = 1 };
            var candidate = new GameCandidate { PackageCoverage = [row] };
            bool Protected() => new ScanSourceOverview(candidate).Description.Contains("无直接可读内容");
            Require(Protected() && new ScanSourceOverview(candidate).Description.Contains("主体资源通过 0 项"),
                "A verified notice must not count as readable payload.");
            row.PlaceholderEntries = 0;
            row.RejectedEntries = 1949;
            Require(Protected() && row.DirectoryEntries == 1 && row.DirectoryReadable, "Rejected entries were not preserved.");
            row.ContentEntries = 1;
            Require(!Protected(), "Unverified content can be deferred, not necessarily protected.");
            row.ContentEntries = 0;
            row.VerifiedContent = 1;
            Require(!Protected(), "Payload evidence lost.");
            row.VerifiedContent = 0;
            row.Temporary = true;
            Require(!Protected(), "Temporary XP3 routed to AI.");
            row.Temporary = false;
            row.Format = "PAZ";
            Require(!Protected(), "Another format was routed as XP3.");
        });

        test("TASK-082 CLI and MCP agree on read-only inspection and reject invalid arguments", () => Contracts(Folder("contracts")));
        test("TASK-082 blind CLI and MCP omit leads and reject out-of-round inputs", () => Blind(Folder("blind")));

        string? angelsId = null;
        Real("BLUEBOX_TEST_C03_ANGELS_JP", "angels", report =>
        {
            Require(report.MainArchitecture == "x86" && report.Programs.Any(p => p.Role == "plugin") &&
                report.Programs.Any(p => p.Role == "crack-or-loader" && p.Architecture == "x86"),
                "Japanese program, architecture or plugin missing.");
            Require(report.Peripheral.Any(p => p.RelativePath.Contains("备份", StringComparison.Ordinal)) &&
                report.Peripheral.Any(p => p.RelativePath.Contains("汉化", StringComparison.Ordinal)) &&
                report.Peripheral.Any(p => p.RelativePath.Contains("savedata", StringComparison.OrdinalIgnoreCase)
                    || p.RelativePath.Contains("存档", StringComparison.Ordinal)), "Missing Japanese peripheral evidence.");
            var hx = report.Packages.Where(p => p.Family == "Hxv4").ToArray();
            Require(report.Packages.Length == 13 && hx.Length == 12 &&
                hx.Any(p => p is { RelativePath: "evimage.xp3", Bytes: 1_814_059_636 }) &&
                hx.All(p => p.ProtectedEntries > 0 && p.Stage is "name-index" or "profile-unverified" &&
                    p.OfficialProfile == null && !string.IsNullOrWhiteSpace(p.Evidence)) &&
                report.Packages.Any(p => p is { RelativePath: "unencrypted.xp3", DirectoryReadable: true, Stage: "plain-readable" }) &&
                report.RecommendedRoute == Candidate && report.BlockedPackages.Length == 12 &&
                hx.All(p => report.BlockedPackages.Contains(p.RelativePath)), "Japanese protected package evidence mismatch.");
            RequireLeads(report);
            Require(report is { StaticCandidateCount: 12, ApprovableCount: 13, TrustedRoute: "sandbox-eligible" } &&
                report.CompatibilityLeads.FirstOrDefault() is { Match: "manifest-match", Scope: "tested-sample" },
                "TASK-113 static candidates, approvable scope or protected sample evidence differ.");
            angelsId = report.EditionId;
        });

        Real("BLUEBOX_TEST_TASK067_REAL", "stella", report =>
        {
            Require(report.Packages.Length == 11 && report.Packages.All(p => p is
                { DirectoryReadable: true, Stage: "official-profile-matched", OfficialProfile: not null }) &&
                report.RecommendedRoute == Normal && report.BlockedPackages.Length == 0,
                "Stella failed official coverage or was routed to co-extraction.");
            Require(!string.IsNullOrWhiteSpace(report.EditionId) && report.EditionId != angelsId,
                "Distinct real releases share an editionId.");
        });

        void Real(string variable, string name, Action<KirikiriEditionReport> verify)
        {
            string? path = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(path))
            {
                Console.WriteLine($"SKIP TASK-082 {name} ({variable} not set)");
                return;
            }
            test($"TASK-082 {name} real XP3 inventory preserves the entire source tree", () =>
            {
                var before = Snapshot(path, hash: false);
                var report = KirikiriEditionInventory.Inspect(path);
                Require(before.SequenceEqual(Snapshot(path, hash: false)), "Real sample changed during inventory.");
                DataJson.Save(Path.Combine(root, name + ".json"), report);
                verify(report);
            });
        }
    }

    private static void Contracts(string work)
    {
        string wrapper = Directory.CreateDirectory(Path.Combine(work, "wrapper")).FullName;
        string game = Directory.CreateDirectory(Path.Combine(wrapper, "game")).FullName;
        string package = Plain(game, "data.xp3", "sample"u8.ToArray());
        var before = Snapshot(wrapper);
        var cli = Invoke("kirikiri", "inspect", game, "--hash", "--quiet", "--pretty");
        Expect(cli, 0, "kirikiri inspect");
        Require(cli.Data.GetProperty("recommendedRoute").GetString() == Normal &&
            EqualHash(cli.Data.GetProperty("packages")[0].GetProperty("sha256").GetString(), Digest(package)),
            "CLI full-file hash missing or wrong.");
        string forbidden = Path.Combine(work, "forbidden");
        Expect(Invoke("kirikiri", "inspect", game, "--output", forbidden), 1);
        Expect(Invoke("--receipts", forbidden, "kirikiri", "inspect", game), 1);
        Expect(Invoke("--receipts", forbidden, "kirikiri", "inspec", game), 1);
        Expect(Invoke("kirikiri", "inspect", game, "--output-json", Path.Combine(game, "report.json")), 1);
        Expect(Invoke("kirikiri", "inspect", wrapper, "--output-json", Path.Combine(wrapper, "report.json")), 1);
        string destination = Path.Combine(work, "report.json");
        Expect(Invoke("kirikiri", "inspect", wrapper, "--output-json", destination), 0);
        using var saved = JsonDocument.Parse(File.ReadAllBytes(destination));
        Require(saved.RootElement.GetProperty("data").GetProperty("resolvedRoot").GetString() == game,
            "Explicit external report is missing the resolved child.");
        Expect(Invoke("kirikiri", "inspect", Path.Combine(game, "..", "game")), 1);
        Expect(Invoke("kirikiri", "inspect"), 1);
        Require(!File.Exists(forbidden) && !Directory.Exists(forbidden), "Write option created output.");
        using var client = new Task031McpClient(work);
        client.Initialize();
        var capability = client.Call("bluebox_capabilities", new { summary = true }).GetProperty("data").GetProperty("kirikiri");
        Require(capability.GetProperty("mcp").GetString() == Tool && capability.GetProperty("readOnly").GetBoolean() &&
            !capability.GetProperty("executesGameCode").GetBoolean() && !capability.GetProperty("requestsConsent").GetBoolean(),
            "Capabilities omitted the static inventory boundary.");
        var tools = client.Request("tools/list").GetProperty("result").GetProperty("tools");
        var tool = tools.EnumerateArray().Single(t => t.GetProperty("name").GetString() == Tool);
        var hints = tool.GetProperty("annotations");
        var schema = tool.GetProperty("inputSchema");
        var properties = schema.GetProperty("properties");
        Require(tools.GetArrayLength() == 39 && hints.GetProperty("readOnlyHint").GetBoolean() &&
            hints.GetProperty("idempotentHint").GetBoolean() && !hints.GetProperty("openWorldHint").GetBoolean() &&
            !hints.GetProperty("destructiveHint").GetBoolean(), "Invalid MCP catalog or read-only annotations.");
        Require(!schema.GetProperty("additionalProperties").GetBoolean() &&
            schema.GetProperty("required").EnumerateArray().Single().GetString() == "sourceRoot" &&
            properties.EnumerateObject().Count() == 2 && properties.GetProperty("sourceRoot").GetProperty("type").GetString() == "string" &&
            properties.GetProperty("hash").GetProperty("type").GetString() == "boolean", "Inventory schema permits extra input.");
        var output = tool.GetProperty("outputSchema").GetProperty("properties").GetProperty("data").GetProperty("properties");
        foreach (string key in new[] { "selectedRoot", "resolvedRoot", "editionId", "mainArchitecture", "programs", "packages",
            "peripheral", "clues", "compatibilityLeads", "compatibilitySkipped", "recommendedRoute", "blockedPackages", "warnings",
            "sampleManifestSha256", "staticCandidateCount", "approvableCount", "deferredPackages", "trustedRoute", "guidance" })
            Require(output.TryGetProperty(key, out _), "Missing MCP output field " + key);
        var result = client.Call(Tool, new { sourceRoot = game, hash = true }).GetProperty("data");
        Require(JsonElement.DeepEquals(result, cli.Data), "MCP and CLI inventory disagree.");
        foreach (object bad in new object[] { new { }, new { sourceRoot = game, hash = "true" },
            new { sourceRoot = game, output = forbidden } })
        {
            var response = client.Request("tools/call", new { name = Tool, arguments = bad });
            Require(response.GetProperty("error").GetProperty("code").GetInt32() == -32602, "Invalid arguments accepted.");
        }
        client.End();
        using (var shared = new Task031McpClient(work, prefix: ["--receipts", forbidden]))
        {
            shared.Initialize();
            var isolated = shared.Call(Tool, new { sourceRoot = game, hash = true });
            Require(!isolated.TryGetProperty("receiptId", out _) && JsonElement.DeepEquals(isolated.GetProperty("data"), cli.Data),
                "Shared MCP receipt settings changed the inventory.");
            shared.End();
        }
        Require(before.SequenceEqual(Snapshot(wrapper)) && !Directory.Exists(forbidden) && !File.Exists(forbidden),
            "CLI/MCP modified a source or wrote to a rejected destination.");
    }

    private static void Blind(string work)
    {
        string game = Directory.CreateDirectory(Path.Combine(work, Title)).FullName;
        Plain(game, "evimage.xp3", "control"u8.ToArray());
        var before = Snapshot(game);
        var ordinary = KirikiriEditionInventory.Inspect(game);
        RequireLeads(ordinary);
        string kit = Path.Combine(work, "kit");
        string cli = Task032WorkspaceTests.CopyCli(kit);
        File.WriteAllText(Path.Combine(kit, BlindTestMode.MarkerFileName), BlindTestMode.MarkerValue);
        var blind = InvokeFrom(cli, "kirikiri", "inspect", game, "--quiet");
        Expect(blind, 0, "kirikiri inspect");
        Require(blind.Data.GetProperty("compatibilitySkipped").GetBoolean() &&
            blind.Data.GetProperty("compatibilityLeads").GetArrayLength() == 0 &&
            blind.Data.GetProperty("editionId").GetString() == ordinary.EditionId &&
            blind.Data.GetProperty("recommendedRoute").GetString() == Normal, "Blind CLI leaked evidence or changed identity.");
        string legacy = Directory.CreateDirectory(kit + "-运行").FullName;
        Expect(InvokeFrom(cli, "kirikiri", "inspect", legacy), 1);
        using var client = new Task031McpClient(work, executable: cli);
        client.Initialize();
        var data = client.Call(Tool, new { sourceRoot = game }).GetProperty("data");
        Require(JsonElement.DeepEquals(data, blind.Data), "Blind MCP disagrees with CLI.");
        client.Call(Tool, new { sourceRoot = legacy }, exitCode: 1);
        client.End();
        Require(before.SequenceEqual(Snapshot(game)), "Blind inventory modified the source.");
    }

    private static void RequireLeads(KirikiriEditionReport report) =>
        Require(!report.CompatibilitySkipped && report.CompatibilityLeads.Any(l => l.Edition == "日文 1.11") &&
            report.CompatibilityLeads.Any(l => l.Edition == "KRKR 移植版"), "Same-title editions merged or missing.");

    private static void RequireBlocked(KirikiriEditionReport report) =>
        Require(report.RecommendedRoute == Candidate && report.BlockedPackages.SequenceEqual(["evimage.xp3"]) &&
            report.Packages.Single() is { Stage: "name-index" or "profile-unverified", OfficialProfile: null, Entries: > 0 } package &&
            !string.IsNullOrWhiteSpace(package.Evidence), "Failed authentication was not classified as blocked.");

    internal static string WriteXp3Program(string game, string name)
    {
        // Resource-only PE32 fixture. Set IMAGE_FILE_DLL without adding code or an entry point.
        string path = CatSystemArchiveTests.WritePe(game, name, null, includeKey: false);
        byte[] image = File.ReadAllBytes(path);
        image[0x97] |= 0x20;
        File.WriteAllBytes(path, image);
        return path;
    }

    private static string Plain(string folder, string name, byte[] payload)
    {
        string path = Path.Combine(folder, name);
        byte[] script = [239, 187, 191, .. "*start\n[speaker name=A]\nSynthetic scenario text for a verified XP3 archive.\n[p]\n;"u8,
            .. payload];
        File.WriteAllBytes(path, Xp3Tests.MakeOrdinary(("story.ks", script, false)));
        return path;
    }

    private static byte[] Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return SHA256.HashData(stream);
    }

    private static bool EqualHash(string? hash, byte[] digest) =>
        string.Equals(hash, Convert.ToHexString(digest), StringComparison.OrdinalIgnoreCase);

    private static string[] Snapshot(string root, bool hash = true)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint
        };
        var directory = new DirectoryInfo(root);
        return directory.EnumerateFileSystemInfos("*", options).Prepend(directory)
            .OrderBy(item => item.FullName, StringComparer.Ordinal)
            .Select(item =>
            {
                // NTFS directory enumeration can expose the parent's stale copy of a child's last-write time.
                item.Refresh();
                return $"{item.FullName}|{item.LastWriteTimeUtc.Ticks}|{item.CreationTimeUtc.Ticks}|{item.Attributes}|" + (item is FileInfo file
                ? $"{file.Length}|{(hash ? Convert.ToHexString(Digest(file.FullName)) : "")}" : "directory");
            }).ToArray();
    }
}

// Reuse the byte-for-byte XP3 fixtures without introducing a test profile in the production catalogue.
internal static partial class Task067Xp3ModernTests
{
    internal static void WriteInventoryHx(string game)
    {
        var profile = FixtureProfile(Xp3ModernKind.HxCrypt);
        string path = WriteFixture(game, "evimage.xp3", profile, FixtureAssets(profile.Kind), writeNames: false);
        byte[] bytes = File.ReadAllBytes(path);
        // The auxiliary block ends immediately before the outer directory, whose offset is stored at byte 11.
        int index = checked((int)BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(11)));
        bytes[index - 1] ^= 0x55;
        File.WriteAllBytes(path, bytes);
    }

    internal static void WriteInventoryPayload(string game, bool damaged)
    {
        var profile = Xp3ModernProfile.Catalog.Value.First(p => p.Kind == Xp3ModernKind.RiddleCxCrypt);
        WriteFixture(game, "evimage.xp3", profile, FixtureAssets(profile.Kind), damage: damaged ? "assets/picture.png" : null);
    }
}

using System.IO;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class Task077Tests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task077");
        SourceCoverageTests.Run(work, test);
        test("TASK-077 transient read handle cannot drop a settings registration", () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            string home = Path.Combine(work, "register-transient");
            string path = Path.Combine(home, "data", "settings.json");
            var project = Native(home, "sample");
            DataJson.Save(path, new { autoCompose = false, futurePreference = 42 });
            var store = new UserSettingsStore(path);
            using var held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var reader = Task.Run(() => { Thread.Sleep(60); held.Dispose(); });
            try { store.RegisterExisting(project); }
            finally { reader.GetAwaiter().GetResult(); }
            Require(store.Read().Recent.Single().Root == project.Root &&
                File.ReadAllText(path).Contains("futurePreference",StringComparison.Ordinal), "Registration lost during brief read");
        });
        test("TASK-077 project register preserves settings and is idempotent across 23 concurrent registrations", () =>
        {
            string home = Path.Combine(work, "register");
            string settings = Path.Combine(home, "data", "settings.json");
            var projects = Enumerable.Range(0, 23).Select(i => Native(home, "game-" + i)).ToArray();
            DataJson.Save(settings, new { autoCompose = false, futurePreference = 42 });
            var first = Invoke("project", "register", projects[0].Root, "--settings-path", settings, "--quiet");
            Expect(first, 0, "project register");
            Require(!first.Data.GetProperty("registration").GetProperty("alreadyRegistered").GetBoolean(), "First registration was skipped.");
            var commands = new AgentCommands(home);
            Parallel.ForEach(projects, new ParallelOptions { MaxDegreeOfParallelism = 5 }, project =>
                commands.RegisterExistingProject(project.Root, settings));
            var store = new UserSettingsStore(settings);
            var loaded = store.Read();
            Require(loaded.Recent.Count == 23 && loaded.Recent.Select(item => item.ProjectId).ToHashSet()
                .SetEquals(projects.Select(item => item.Document.ProjectId)) && !loaded.AutoCompose &&
                loaded.ExtensionData!["futurePreference"].GetInt32() == 42, "Concurrent registration dropped a project or preference.");
            string hash = SafeFiles.HashFile(settings);
            foreach (var project in projects) commands.RegisterExistingProject(project.Root, settings);
            var again = Invoke("project", "register", projects[0].Root, "--settings-path", settings, "--quiet");
            Expect(again, 0, "project register");
            Require(again.Data.GetProperty("registration").GetProperty("alreadyRegistered").GetBoolean() &&
                SafeFiles.HashFile(settings) == hash, "Re-registering reordered or retimestamped the records.");
        });

        test("TASK-077 registration rejects loose files, malformed headers and incomplete native indexes", () =>
        {
            string home = Path.Combine(work, "bad");
            string settings = Path.Combine(home, "settings.json");
            var project = Native(home, "bad-index");
            var commands = new AgentCommands(home);
            string loose = Directory.CreateDirectory(Path.Combine(home, "loose")).FullName;
            File.WriteAllBytes(Path.Combine(loose, "voice.wav"), Task030PatchTests.Wave());
            Reject(() => commands.RegisterExistingProject(loose, settings));
            Require(ProjectRepository.OpenForBrowse(loose).Document.Imported, "Loose browsing was lost.");
            File.WriteAllText(Path.Combine(loose, "bluebox.project.json"), "{}");
            Reject(() => commands.RegisterExistingProject(loose, settings));
            File.WriteAllText(Path.Combine(project.Root, "assets.jsonl"), "");
            Reject(() => commands.RegisterExistingProject(project.Root, settings));
            Require(!File.Exists(settings), "Invalid registration modified settings.");
        });

        test("TASK-077 library distinguishes old loose results from incomplete and replaced native projects", () =>
        {
            string home = Path.Combine(work, "availability");
            var project = Native(home, "project");
            var settings = new UserSettings();
            settings.RememberProject(project);
            var record = settings.Recent.Single();
            record.RefreshAvailability();
            Require(record.LibraryStatus.StartsWith("就绪", StringComparison.Ordinal), "Available project was not marked ready.");
            string loose = Directory.CreateDirectory(Path.Combine(home, "loose")).FullName;
            File.WriteAllBytes(Path.Combine(loose, "preview.wav"), Task030PatchTests.Wave());
            var legacy = new RecentProject { Root = loose, SourceRoot = loose, Engine = "已有导出结果" };
            legacy.RefreshAvailability();
            Require(legacy.LibraryStatus.Contains("散装") && ProjectRepository.OpenLibraryRecord(legacy).Document.Imported,
                "A legacy loose result was treated as a broken native project.");
            File.Delete(Path.Combine(project.Root, "assets.jsonl"));
            record.RefreshAvailability();
            Require(record.LibraryStatus.Contains("缺失"), "Missing asset index appeared ready.");
            Reject(() => ProjectRepository.OpenLibraryRecord(record));
            project.Document.ProjectId = Guid.NewGuid().ToString("N");
            DataJson.Save(project.ProjectFile, project.Document);
            record.RefreshAvailability();
            Require(record.LibraryStatus.Contains("更换"), "A replacement project reused a stale library identity.");
            Reject(() => ProjectRepository.OpenLibraryRecord(record));
        });

        test("TASK-077 relocated records reopen raw files, previews and voice paths without rewriting the original indexes", () =>
        {
            string home = Path.Combine(work, "relocate");
            var project = Native(home, "old");
            string settings = Path.Combine(home, "settings.json");
            var store = new UserSettingsStore(settings);
            var record = store.Register(project).Recent.Single();
            string target = Path.Combine(home, "moved");
            var before = Hashes(project.Root);
            Directory.Move(project.Root, target);
            record.RefreshAvailability();
            var workspace = Invoke("workspace", "--settings-path", settings, "--quiet");
            Expect(workspace, 0, "workspace");
            var item = workspace.Data.GetProperty("projects")[0];
            Require(record.Offline && item.GetProperty("availability").GetString() == "offline" &&
                !item.GetProperty("existsOnDisk").GetBoolean(), "An offline project was silently dropped.");
            store.Relocate(record, target);
            var restored = new UserSettingsStore(settings).Read().Recent.Single();
            var session = ProjectRepository.OpenLibraryRecord(restored);
            var asset = session.Assets.Single();
            Require(restored.IndexRoot == project.Root && restored.ProjectId == project.Document.ProjectId &&
                session.Document.Imported && session.Document.SourceRoot == project.Document.SourceRoot &&
                SafeFiles.Within(asset.RawPath, target) && SafeFiles.Within(asset.PreviewPath, target) &&
                File.ReadAllBytes(asset.RawPath).SequenceEqual(Task030PatchTests.Wave()) &&
                File.ReadAllBytes(asset.PreviewPath).SequenceEqual(Task030PatchTests.Wave()) &&
                session.Lines.Single().VoicePaths.Single() == asset.RawPath && before.SequenceEqual(Hashes(target)),
                "Relocation did not preserve identities, paths and original files.");
            store.Register(session);
            var reopened = ProjectRepository.OpenLibraryRecord(store.Read().Recent.Single());
            Require(reopened.Assets.Single().RawPath == asset.RawPath, "Opening a moved record lost the mapping.");
        });

        test("TASK-077 relocation rejects wrong identities, cancellation, missing media and directory links atomically", () =>
        {
            string home = Path.Combine(work, "rejected");
            var project = Native(home, "old");
            var wrong = Native(home, "other");
            string settings = Path.Combine(home, "settings.json");
            var store = new UserSettingsStore(settings);
            var record = store.Register(project).Recent.Single();
            string original = SafeFiles.HashFile(settings);
            string target = Path.Combine(home, "moved");
            Directory.Move(project.Root, target);
            Reject(() => store.Relocate(record, wrong.Root));
            Reject(() => store.Relocate(record, target, token: new CancellationToken(true)));
            string link = Path.Combine(target, "escape");
            if (OperatingSystem.IsWindows()) Task045EngineUpdateHardeningTests.CreateJunction(link, wrong.Root);
            else Directory.CreateSymbolicLink(link, wrong.Root);
            try { Reject(() => store.Relocate(record, target)); }
            finally { Directory.Delete(link); }
            File.Delete(Path.Combine(target, "preview.wav"));
            Reject(() => store.Relocate(record, target));
            Require(SafeFiles.HashFile(settings) == original && Directory.Exists(wrong.Root), "Failed relocation changed user data.");
        });

        test("TASK-077 legacy records need identity confirmation and keep unknown fields", () =>
        {
            string home = Path.Combine(work, "legacy");
            var project = Native(home, "old");
            string settings = Path.Combine(home, "settings.json");
            DataJson.Save(settings, new { recent = new[] { new { root = project.Root, title = "Legacy", future = "retained" } } });
            var store = new UserSettingsStore(settings);
            var record = store.Read().Recent.Single();
            string target = Path.Combine(home, "new");
            Directory.Move(project.Root, target);
            Reject(() => store.Relocate(record, target));
            string id = ProjectRepository.ReadLibraryHeader(target).ProjectId;
            var restored = store.Relocate(record, target, id).Recent.Single();
            Require(restored.ProjectId == id && restored.ExtensionData!["future"].GetString() == "retained", "Legacy metadata was dropped.");
            store.Remove(target);
            Require(Directory.Exists(target) && store.Read().Recent.Count == 0, "Removing a record affected the project folder.");
        });

        test("TASK-077 root aliases retain explicit indices and separate different plans or incomplete scans", () =>
        {
            string parent = Path.GetFullPath(Path.Combine(work, "duplicates"));
            string child = Path.Combine(parent, "data");
            string package = Path.Combine(child, "game.bin");
            GameCandidate Candidate(string path) => new()
            {
                EngineId = "catalog-archives", Root = path, CanExtract = true, EstimatedEntries = 7,
                Packages = [package], PackageReaders = { [package] = "reader" }, PackageOrigins = { [package] = 10 },
                PackageCoverage = [new() { Source = Path.GetRelativePath(path, package), Format = "bin", DirectoryReadable = true, DirectoryEntries = 7 }]
            };
            var report = new ScanResult { Candidates = [Candidate(parent), Candidate(child)] };
            GameEntrances.MarkDuplicates(report);
            var list = AgentCommands.Entrances(report);
            Require(list.Length == 2 && list[1].DuplicateOf == 0 && list[1].Root == child &&
                GameScanner.SelectDefaultExtractionCandidate([list[1], list[0]], false) == list[0], "Equivalent sources were not marked.");
            foreach (Action<GameCandidate> alter in new Action<GameCandidate>[]
            {
                game => game.PackageReaders[package] = "other",
                game => game.PackageOrigins[package] = 44,
                game => game.Packages[0] = Path.Combine(child, "other.bin"),
                game => game.LooseScenarios.Add(Path.Combine(child, "patch.ks")),
                game => game.AuxiliarySources["extra.txt"] = "sidecar",
                game => game.PackageCoverage[0].DirectoryIsPartial = true
            })
            {
                var next = Candidate(child);
                alter(next);
                report.Candidates[1] = next;
                GameEntrances.MarkDuplicates(report);
                Require(next.DuplicateOf == null, "Distinct plans or resources were merged.");
            }
            report.Candidates[1] = Candidate(child);
            report.ProbeLimited = true;
            GameEntrances.MarkDuplicates(report);
            Require(report.Candidates[1].DuplicateOf == null, "Budget-limited candidates were merged.");
        });

        test("TASK-077 voice-align defaults only bare CLI calls to read-only inspect and advertises the version", () =>
        {
            string home = Path.Combine(work, "voice");
            var project = Native(home, "project");
            var before = Hashes(project.Root);
            var bare = Invoke("voice-align", project.Root, "--quiet");
            var explicitMode = Invoke("voice-align", project.Root, "--mode", "inspect", "--quiet");
            Expect(bare, 0, "voice-align");
            Expect(explicitMode, 0, "voice-align");
            Require(JsonElement.DeepEquals(bare.Data, explicitMode.Data) &&
                bare.Json.GetProperty("warnings").EnumerateArray().Any(item => item.GetString()!.Contains("--mode inspect")),
                "Bare CLI inspection differed or did not explain the default.");
            Expect(Invoke("voice-align", project.Root, "--apply", "--quiet"), 1, "voice-align");
            Expect(Invoke("voice-align", project.Root, "--rule", "unused", "--quiet"), 1, "voice-align");
            var capability = Invoke("capabilities", "--summary", "--quiet").Data.GetProperty("voiceAlignment");
            Require(capability.GetProperty("cliDefaultMode").GetString() == "inspect" &&
                capability.GetProperty("cliDefaultSince").GetString() == "1.1.3" && capability.GetProperty("mcpModeRequired").GetBoolean() &&
                before.SequenceEqual(Hashes(project.Root)), "Default mode was misreported or modified project files.");
        });

        test("TASK-077 CLI and MCP explain the missing evidence, and valid patch snapshots still verify", () =>
        {
            string home = Path.Combine(work, "proposal");
            var project = Native(home, "project");
            string source = Path.Combine(project.Document.SourceRoot, "test.bb077");
            File.WriteAllBytes(source, "BB77 witness"u8.ToArray());
            string portable = Path.Combine(home, "portable");
            string proposalFile = Path.Combine(home, "proposal.json");
            var proposal = new LocalEngineProposal
            {
                Name = "TASK-077", EngineId = "task077", ExecutionKind = "ai-recipe", Extensions = [".bb077"],
                MagicHex = "42423737", Summary = "Fixture archive", AlgorithmNotes = "Read the test archive."
            };
            Invocation Propose(string? id = null)
            {
                DataJson.Save(proposalFile, proposal with { BoundSnapshotId = id });
                return Invoke("local-engine", "propose", source, "--project", project.Root, "--proposal", proposalFile,
                    "--portable-root", portable, "--quiet");
            }
            var rejected = Propose();
            Expect(rejected, 3, "local-engine propose");
            Require(rejected.Data.GetProperty("reasonCode").GetString() == "evidence-missing" &&
                rejected.Data.GetProperty("guidance").GetString()!.Contains("问题反馈"), "Native extraction was mistaken for ingest.");
            using (var client = new Task031McpClient(home, executable: Task032WorkspaceTests.CopyCli(portable)))
            {
                client.Initialize();
                var failure = client.Call("bluebox_local_engine_propose", new { sourcePackage = source, project = project.Root,
                    proposal = new { name = proposal.Name, engineId = proposal.EngineId, executionKind = proposal.ExecutionKind,
                        extensions = proposal.Extensions, magicHex = proposal.MagicHex, summary = proposal.Summary, algorithmNotes = proposal.AlgorithmNotes } }, exitCode: 3);
                Require(failure.GetProperty("data").GetProperty("reasonCode").GetString() == "evidence-missing", "MCP dropped proposal guidance.");
                client.End();
            }
            string patch = Directory.CreateDirectory(Path.Combine(home, "patch")).FullName;
            File.WriteAllBytes(Path.Combine(patch, "new.png"), PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [1, 55, 90, 255] }));
            DataJson.Save(Path.Combine(patch, "patch-manifest.json"), new { schemaVersion = 1, addAssets = new[] { new { path = "new.png" } } });
            string snapshot = CoExtractionPatchService.Patch(project.Root, patch, portable).SnapshotId;
            var missing = Propose();
            Require(missing.Data.GetProperty("reasonCode").GetString() == "snapshot-required" &&
                missing.Data.GetProperty("guidance").GetString()!.Contains("patch.data.snapshotId"), "Omitted snapshot was not explained.");
            Require(Propose(Guid.NewGuid().ToString("N")).Data.GetProperty("reasonCode").GetString() == "snapshot-unknown",
                "An unrelated snapshot was accepted.");
            Expect(Propose(snapshot), 0, "local-engine propose");
        });
    }

    private static ProjectSession Native(string home, string name)
    {
        string folder = Directory.CreateDirectory(Path.Combine(home, name)).FullName;
        string game = Directory.CreateDirectory(Path.Combine(home, "source")).FullName;
        string audio = Path.Combine(folder, "voice.wav");
        string preview = Path.Combine(folder, "preview.wav");
        byte[] bytes = Task030PatchTests.Wave();
        File.WriteAllBytes(audio, bytes);
        File.WriteAllBytes(preview, bytes);
        var project = new ProjectSession
        {
            Root = folder,
            Document = new() { Title = name, Engine = "Synthetic", SourceRoot = game, AssetCount = 1, DialogueCount = 1, VoiceLinks = 1 },
            Assets = [new() { Id = "voice", Name = "voice.wav", RawPath = audio, PreviewPath = preview, Kind = "audio", Category = "角色语音",
                StoredSize = bytes.Length, DecodedSize = bytes.Length, Sha256 = SafeFiles.HashFile(audio) }],
            Lines = [new() { Id = "line", SourceScript = "test.ks", SourceLine = 1, Original = "台词", VoicePaths = [audio] }]
        };
        DataJson.Save(project.ProjectFile, project.Document);
        ProjectRepository.WriteAssetIndex(project);
        string text = Directory.CreateDirectory(Path.Combine(folder, "文本")).FullName;
        File.WriteAllText(Path.Combine(text, "台词与原语音.jsonl"), JsonSerializer.Serialize(project.Lines[0], DataJson.LineOptions));
        return project;
    }

    private static string[] Hashes(string folder) => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(path => Path.GetRelativePath(folder, path) + " " + SafeFiles.HashFile(path)).ToArray();

    private static void Reject(Action operation)
    {
        try { operation(); }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or IOException or OperationCanceledException) { return; }
        throw new InvalidOperationException("Expected the invalid operation to be rejected.");
    }
}

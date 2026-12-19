using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static class Task031WorkbenchTests
{
    private const string Banner = "gallery/banner.data";
    private const string Script = "script/witness.ks";
    private const string Model = "models/portrait.psb";
    private const string Line1 = "这句有可复核的音轨。";
    private const string Line2 = "这是补丁追加的见证原句。";
    private static readonly string[] IndexPaths =
        ["bluebox.project.json", "assets.jsonl", "文本/台词与原语音.jsonl", "分类索引.json", "organize-rules.json"];

    private sealed record FixtureAsset(string Source, string Staged, long Bytes, string Sha256);
    private sealed record PreviewExpected(int Version, int Width, int Height, string PreviewSha256);
    private sealed record FixtureManifest(FixtureAsset[] Inputs, PreviewExpected[] ExpectedPreviews);
    private sealed record PreviewProof(string Id, string Group, int Version, int Width, int Height, string PreviewSha256);

    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        test("TASK-031 WPF opens the workbench with old settings, no automatic rules and portable MCP configuration", () =>
        {
            string work = Path.Combine(root, "task031-empty-ui");
            string settings = Path.Combine(work, "isolated-settings.json");
            string rules = Path.Combine(work, "Data", "organize-rules.json");
            Directory.CreateDirectory(work);
            File.WriteAllText(settings, """{"autoCompose":false,"recent":[],"legacyPreference":{"present":true}}""");
            string baseline = SafeFiles.HashFile(settings);
            var window = new MainWindow(true, settings, rules);
            try
            {
                window.Show();
                Require(Find<ItemsControl>(window, "RecentItems").Items.Count == 0 &&
                    Find<Button>(window, "RefreshLibraryButton").IsEnabled, "Empty resource library or refresh is inaccessible.");
                Find<Button>(window, "NavCoExtract").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.UpdateLayout();
                Require(Find<FrameworkElement>(window, "CoExtractView").IsVisible &&
                    Find<TextBlock>(window, "CoExtractReadiness").Text.Contains("multilingual-e5-small-int8", StringComparison.Ordinal) &&
                    !Find<Button>(window, "CoExtractRollback").IsEnabled && !Find<Button>(window, "CoExtractCopyBrief").IsEnabled,
                    "Workbench starter state is incomplete.");
                bool missing = window.CoExtractReadiness.Text.Contains("文件缺失");
                Require(window.CoConnectionStatus.IsVisible &&
                    window.CoConnectionStatus.Text.Contains(missing ? "AI 组件缺失" : "AI 协作接口已就绪") &&
                    window.CoConnectionDetails.IsExpanded == missing && window.CoExtractReadiness.IsVisible == missing &&
                    window.CoExtractCopyBrief.IsVisible && !window.CoTaskBegin.IsVisible && !window.CoGoRegularExtract.IsVisible &&
                    !window.CoWorkbenchAdvanced.IsExpanded && !window.CoPatchBadge.IsVisible &&
                    !window.CoExtractRules.IsVisible && !window.CoExtractRefresh.IsVisible &&
                    !window.CoRecoverHistory.IsVisible, "Setup warnings or advanced sections have the wrong default visibility.");
                window.CoConnectionDetails.IsExpanded = true;
                window.CoWorkbenchAdvanced.IsExpanded = true;
                window.UpdateLayout();
                Require(window.CoExtractReadiness.IsVisible && window.CoExtractReadiness.Text.Contains("bluebox-cli.exe") &&
                    window.CoExtractReadiness.Text.Contains(@"skill\SKILL.md") && window.CoExtractRules.IsVisible &&
                    window.CoExtractRefresh.IsVisible,
                    "Workbench configuration or maintenance actions are unreachable.");
                var editor = Find<OrganizeRulesEditor>(window, "CoExtractRules");
                editor.LoadExample();
                Require(editor.ValidateDraft() && !File.Exists(rules) && SafeFiles.HashFile(settings) == baseline,
                    "The workbench wrote default rules or changed the old settings while browsing.");
                using var config = JsonDocument.Parse(AgentWorkspaceBrief.McpConfiguration(work));
                var bluebox = config.RootElement.GetProperty("mcpServers").GetProperty("bluebox");
                Require(bluebox.GetProperty("command").GetString() == Path.Combine(work, "bluebox-cli.exe") &&
                    bluebox.GetProperty("args").EnumerateArray().Single().GetString() == "--mcp", "MCP clipboard settings are not portable.");
            }
            finally { window.Close(); }
        });
        test("TASK-031 WPF opens an old resource library with a damaged recent-project manifest", () =>
        {
            string work = Path.Combine(root, "task031-legacy-record");
            string oldProject = Path.Combine(work, "invalid-legacy");
            string settings = Path.Combine(work, "legacy-settings.json");
            Directory.CreateDirectory(oldProject);
            File.WriteAllText(Path.Combine(oldProject, "bluebox.project.json"), "null");
            DataJson.Save(settings, new { recent = new[] { new { root = oldProject, title = "旧资源库记录" } } });
            string baseline = SafeFiles.HashFile(settings);
            var window = new MainWindow(true, settings, Path.Combine(work, "isolated-rules.json"));
            try
            {
                window.Show();
                Find<Button>(window, "RefreshLibraryButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var record = Find<ItemsControl>(window, "RecentItems").Items.Cast<RecentProject>().Single();
                Require(record.Root == oldProject && string.IsNullOrEmpty(record.CoExtractionBadge) &&
                    SafeFiles.HashFile(settings) == baseline, "Legacy records or settings bytes were dropped during recovery.");
            }
            finally { window.Close(); }
        });
        test("TASK-031 explicit rules save and delete preserve a concurrent editor's newer bytes", () =>
        {
            string work = Path.Combine(root, "task031-rule-editors");
            string path = Path.Combine(work, "Data", "organize-rules.json");
            const string json = """{"schemaVersion":1,"categoryFolders":{"其他图像":"图像/新规则"}}""";
            var first = new OrganizeRuleFile(path);
            var stale = new OrganizeRuleFile(path);
            Require(!first.Exists && !File.Exists(path), "Opening a rules editor created an override.");
            first.Save(json);
            string expected = SafeFiles.HashFile(path);
            ExpectConflict(() => stale.Save("""{"schemaVersion":1}"""));
            ExpectConflict(stale.Delete);
            Require(SafeFiles.HashFile(path) == expected, "A stale editor changed the newer file.");
            stale.Reload();
            stale.Delete();
            Require(!File.Exists(path) && OrganizeRules.Load(work).CategoryFolder("其他图像") == null,
                "An explicit deletion did not restore built-in routing.");

            static void ExpectConflict(Action action)
            {
                try { action(); }
                catch (IOException) { return; }
                throw new InvalidOperationException("Expected a portable rules edit conflict.");
            }
        });

        test("TASK-031 MCP Agent and open WPF exchange an ingest, patch, rules and lossless rollback", () =>
            Rehearse(Path.Combine(root, "task031-wpf", "共解演练 [031]"), pump));

        test("TASK-031 workbench prioritizes Extraction-scanned Gal over Library project and remembers Library selection", () =>
        {
            string work = Path.Combine(root, "task031-target-priority");
            string scannedGal = Path.Combine(work, "陌生Gal测试");
            string libProject = Path.Combine(work, "library-project");
            string settings = Path.Combine(work, "settings.json");
            string rules = Path.Combine(work, "Data", "organize-rules.json");
            Directory.CreateDirectory(scannedGal);
            File.WriteAllBytes(Path.Combine(scannedGal, "data.bin"), new byte[128]);
            Directory.CreateDirectory(libProject);
            DataJson.Save(Path.Combine(libProject, "bluebox.project.json"), new ProjectDocument
            {
                ProjectId = "lib-target-01",
                Title = "资源库作品甲",
                Engine = "AI 共解",
                Status = "已完成",
                SourceRoot = Path.Combine(work, "other-source")
            });
            File.WriteAllText(Path.Combine(libProject, "assets.jsonl"), "");
            DataJson.Save(settings, new { autoCompose = false, recent = Array.Empty<object>() });

            var window = new MainWindow(true, settings, rules);
            try
            {
                window.Show();
                // 1. Open Library project, return to Library, then enter CoExtract -> remembers clicked Library project.
                pump(window.OpenProjectAsync(libProject));
                Find<Button>(window, "NavLibrary").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Require(window.CurrentSession == null, "Returning to Library should release active browse session.");
                pump(window.ShowCoExtractionAsync());
                Require(Find<TextBlock>(window, "CoExtractSource").Text.Contains("资源库作品甲", StringComparison.Ordinal) &&
                    Find<Button>(window, "CoExtractCopyBrief").IsEnabled &&
                    window.CurrentProjectBrief.Contains("bluebox_diagnose", StringComparison.Ordinal),
                    "CoExtract did not retain recently opened Library project when no Extraction Gal is scanned.");

                // 2. Scan an unfamiliar Gal in Extraction -> CoExtract prioritizes the currently scanned Gal.
                pump(window.ScanFolderAsync(scannedGal));
                pump(window.ShowCoExtractionAsync());
                Require(Find<TextBlock>(window, "CoExtractSource").Text.Contains("陌生Gal测试", StringComparison.Ordinal) &&
                    !window.CoExtractSource.Text.Contains(scannedGal) && window.CoExtractDiagnosis.Text.Contains("游戏文件夹") &&
                    Find<Button>(window, "CoExtractCopyBrief").IsEnabled &&
                    Find<Button>(window, "CoExtractRefresh").IsEnabled &&
                    window.CurrentProjectBrief.Contains(scannedGal, StringComparison.Ordinal) &&
                    window.CurrentProjectBrief.Contains("bluebox_ingest", StringComparison.Ordinal),
                    "CoExtract did not select the Gal currently read in the Extraction screen.");
                Require(Find<FrameworkElement>(window, "CoExtractTargetRow").Visibility == Visibility.Visible &&
                    Find<ComboBox>(window, "CoExtractTargetPicker").Items.Count == 2,
                    "Target switcher was not shown when both Extraction Gal and Library project exist.");

                // 3. Entering from Results page prefers that Results project; sidebar returns to Extraction priority.
                pump(window.OpenProjectAsync(libProject));
                pump(window.ShowCoExtractionAsync(preferProject: true));
                Require(Find<TextBlock>(window, "CoExtractSource").Text.Contains("资源库作品甲", StringComparison.Ordinal) &&
                    window.CurrentProjectBrief.Contains("bluebox_diagnose", StringComparison.Ordinal),
                    "Entering CoExtract from Results did not focus the opened Library project.");
                pump(window.ShowCoExtractionAsync(preferProject: false));
                Require(Find<TextBlock>(window, "CoExtractSource").Text.Contains("陌生Gal测试", StringComparison.Ordinal) &&
                    window.CurrentProjectBrief.Contains(scannedGal, StringComparison.Ordinal),
                    "Sidebar CoExtract did not prioritize the currently loaded Extraction Gal.");

                // 4. Rescanning directly from CoExtract succeeds and keeps Scan target active.
                var rescan = window.RescanCoTargetAsync();
                pump(rescan);
                Require(rescan.Result && Find<TextBlock>(window, "CoExtractSource").Text.Contains("陌生Gal测试", StringComparison.Ordinal),
                    "Rescanning the Extraction Gal from CoExtract failed.");

                // Same game root, different input snapshots and different write targets.
                var same = ProjectRepository.Open(libProject);
                same.Document.SourceRoot = scannedGal;
                DataJson.Save(Path.Combine(libProject, "bluebox.project.json"), same.Document);
                pump(window.OpenProjectAsync(libProject));
                File.WriteAllBytes(Path.Combine(scannedGal, "patch.bin"), new byte[200]);
                pump(window.ScanFolderAsync(scannedGal));
                pump(window.ShowCoExtractionAsync());
                Require(window.CoExtractTargetPicker.Items.Count == 2 && window.CoExtractTargetPicker.SelectedIndex == 0 &&
                    window.CurrentProjectBrief.Contains(scannedGal) && window.CurrentProjectBrief.Contains("bluebox_ingest"),
                    "TASK-114 same-root scan hidden by library.");
                pump(window.ShowCoExtractionAsync(preferProject: true));
                Require(window.CoExtractTargetPicker.SelectedIndex == 1 && window.CurrentProjectBrief.Contains("bluebox_diagnose"),
                    "TASK-114 same-root project not independently selectable.");
            }
            finally { window.Close(); }
        });
    }

    private static void Rehearse(string work, Action<Task> pump)
    {
        Directory.CreateDirectory(work);
        string stage = Path.Combine(work, "staged");
        string patchFolder = Path.Combine(work, "patch");
        string project = Path.Combine(work, "project");
        string settingsPath = Path.Combine(work, "isolated-settings.json");
        string installedRulesPath = Path.Combine(work, "portable", "Data", "organize-rules.json");
        string projectRulesInput = Path.Combine(work, "explicit-rules.json");
        var fixture = LoadInputs(work);
        string voice = fixture == null ? "voice/witness.wav" : "voice/witness.ogg";
        Write(stage, Script, System.Text.Encoding.UTF8.GetBytes(Line1 + "\n" + Line2 + "\n"));
        DataJson.Save(settingsPath, new { autoCompose = false, outputBase = Path.Combine(work, "preserve-preference"),
            recent = Array.Empty<object>(), sentinel = new { retained = true } });
        DataJson.Save(projectRulesInput, new
        {
            schemaVersion = 1,
            categoryFolders = new Dictionary<string, string> { ["画廊见证"] = "项目规则/横幅" },
            classificationRules = new[] { new { id = "witness-banner", kinds = new[] { "image" },
                pathPrefixes = new[] { "gallery/" }, targetCategory = "画廊见证", targetGroup = "横幅", evidence = "来源体检" } }
        });
        DataJson.Save(Path.Combine(stage, "ingest-manifest.json"), new
        {
            schemaVersion = 1, title = "TASK-031 蓝匣共解演练", engine = "AI 共解",
            provenance = new { agent = "isolated-mcp-client", tool = "bluebox-cli--mcp", note = "台词为构造见证" },
            dialogue = new[] { new { sourceScript = Script, sourceLine = 1, speaker = "演练见证",
                original = Line1, translation = "A verifiable track.", voiceRelativePath = voice, evidence = "脚本原句与音轨指纹" } }
        });
        DataJson.Save(Path.Combine(patchFolder, "reviewed-project-rules.json"), new { schemaVersion = 1 });
        DataJson.Save(Path.Combine(patchFolder, "patch-manifest.json"), new
        {
            schemaVersion = 1, rulesFile = "reviewed-project-rules.json",
            provenance = new { agent = "isolated-mcp-client", tool = "bluebox-cli--mcp", note = "以另一模型验证同名分组" },
            addAssets = new[] { new { path = Model } },
            assetOverrides = new[] { new { assetId = Banner, browseCategory = "界面", browseGroup = "补丁复核",
                categoryEvidence = "隔离样本的外部分类证据" } },
            dialoguePatches = new[] { new { id = "ingest:1", speaker = "补全见证", translation = "Reviewed track.",
                voiceAssetId = voice, evidence = "补丁保留见证音轨" } },
            addDialogue = new[] { new { id = "new-witness", sourceScript = Script, sourceLine = 2,
                speaker = "补全见证", original = Line2, evidence = "见证脚本第 2 行" } }
        });
        var beforeInputs = HashTree(stage);
        var beforePatchInputs = HashTree(patchFolder);
        var operations = new List<object>();

        using var client = new Task031McpClient(work);
        var initialize = client.Initialize(contentLength: true);
        var window = new MainWindow(true, settingsPath, installedRulesPath);
        try
        {
            window.Show();
            var recent = Find<ItemsControl>(window, "RecentItems");
            Require(recent.Items.Count == 0, "Fixture starts with another project.");
            var capabilities = Call("bluebox_capabilities");
            Require(capabilities.GetProperty("mcp").GetProperty("transport").GetString() == "stdio" &&
                capabilities.GetProperty("embedding").GetProperty("filesPresent").GetBoolean(), "MCP or E5 was not packaged.");
            var query = Call("bluebox_db_query", new { ext = ".psb" });
            Require(query.GetProperty("formats").GetArrayLength() > 0, "Public database did not recognize PSB.");
            string modelSource = Path.Combine(stage, Model);
            var inspected = Call("bluebox_inspect", new { path = modelSource, hash = true });
            Require(inspected.GetProperty("sha256").GetString() == beforeInputs[Model], "MCP inspect read different source bytes.");
            var ingest = Call("bluebox_ingest", new { stagedDir = stage, output = project, rules = projectRulesInput,
                saveRules = true, register = true, settingsPath });
            Require(ingest.GetProperty("registration").GetProperty("registered").GetBoolean() &&
                ingest.GetProperty("dynamicPortraits").GetProperty("l2Previews").GetInt32() == 1 &&
                ingest.GetProperty("dialogue").GetProperty("voiceLinks").GetInt32() == 1 &&
                ingest.GetProperty("dialogue").GetProperty("namedLines").GetInt32() == 1, "Ingest did not verify the model and named voice.");
            var organizedRoot = Path.Combine(project, ProjectOrganizer.Folder);
            var diagnosis = Call("bluebox_diagnose", new { project, sampleLimit = 2 });
            Require(diagnosis.GetProperty("dialogue").GetProperty("namedLines").GetInt32() == 1 &&
                diagnosis.TryGetProperty("recommendedActions", out _), "MCP diagnostics did not reopen the native index.");
            var rules = Call("bluebox_rules_export", new { project });
            Require(rules.GetProperty("organizeRules").GetProperty("categoryFolders").GetProperty("画廊见证").GetString() == "项目规则/横幅",
                "The saved project layer is absent from MCP export.");

            Find<Button>(window, "RefreshLibraryButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            var ingestedRecord = SingleRecord(recent, project, 0);
            Require(VisualText(recent).Any(label => label == ingestedRecord.CoExtractionBadge), "The co-extraction badge was not rendered on the card.");
            pump(window.OpenProjectAsync(project));
            Require(window.CurrentSession?.Root == project && Find<Button>(window, "ResultsCoExtract").IsVisible &&
                Find<TextBlock>(window, "ResultsCoSource").Text.Contains("共解入库", StringComparison.Ordinal), "Result shortcut or project source badge is missing.");
            pump(window.ShowCoExtractionAsync());
            window.UpdateLayout();
            Require(!window.CoWorkbenchAdvanced.IsExpanded && window.CoExtractCopyBrief.IsVisible &&
                !window.CoTaskBegin.IsVisible && !window.CoGoRegularExtract.IsVisible,
                "The imported project brief depends on expanding maintenance tools.");
            window.CoWorkbenchAdvanced.IsExpanded = true;
            window.UpdateLayout();
            Require(!window.CoPatchBadge.IsVisible && window.CoExtractHistoryEmpty.IsVisible &&
                window.CoExtractRefresh.IsVisible, "An unpatched project reported a patch or hid maintenance actions.");
            var initialBrief = CheckedBrief(window, project);
            var initialModels = PreviewProofs(window.CurrentSession!, fixture);
            Require(initialModels.Length == 1, "Expected a single initial model.");
            var editorProof = EditRules(window, installedRulesPath);
            pump(window.ReorganizeCoExtractionAsync());
            string scriptOutput = Path.Combine(organizedRoot, "规则验收", "剧本");
            Require(Directory.Exists(scriptOutput) && HashTree(scriptOutput).Values.Contains(beforeInputs[Script]),
                "The portable rule did not route the original script.");
            var canonical = IndexDigests(project);
            var originalOrganized = HashTree(organizedRoot);
            var originalMedia = HashTree(Path.Combine(project, "资源"));

            var patch = Call("bluebox_patch", new { project, patch = patchFolder, register = true, settingsPath });
            string snapshot = patch.GetProperty("snapshotId").GetString()!;
            Require(patch.GetProperty("addedAssets").GetInt32() == 4 && patch.GetProperty("updatedAssets").GetInt32() == 1 &&
                patch.GetProperty("updatedDialogue").GetInt32() == 1 && patch.GetProperty("addedDialogue").GetInt32() == 1 &&
                patch.GetProperty("registration").GetProperty("registered").GetBoolean(), "Patch did not publish the complete revision.");
            Require(window.CurrentSession?.Lines.Count == 1 && recent.Items.Count == 1, "Desktop changed without a refresh.");
            var store = new UserSettingsStore(settingsPath);
            var protectedRecord = store.Register(window.CurrentSession!).Recent.Single();
            Require(protectedRecord.PatchCount == 1 && protectedRecord.DialogueCount == 2,
                "A late registration of the open view overwrote the externally registered revision.");
            window.RefreshLibraryFromStore();
            var patchedRecord = SingleRecord(recent, project, 1);
            Require(patchedRecord.CoExtractionBadge?.Contains("AI 补丁 ×1", StringComparison.Ordinal) == true, "Registered patch badge is absent.");
            pump(window.RefreshCurrentProjectAsync());
            Require(window.CurrentSession?.Lines.Count == 2, "Current project refresh missed the external patch.");
            var current = window.CurrentSession!;
            var modelProofs = PreviewProofs(current, fixture);
            Require(modelProofs.Length == 2 && modelProofs.Select(row => row.Group).Distinct().Count() == 2, "The same-named PSB models were merged.");
            var line = current.Lines.Single(row => row.Id == "ingest:1");
            Require(line.Speaker == "补全见证" && line.Translation == "Reviewed track." && line.ExternalVoiceAssetId == voice, "Patched speaker, translation or voice is missing.");
            using (var track = ProjectRepository.OpenAudioForPreview(current, line, line.VoicePaths.Single()))
            {
                Require(track.Length == new FileInfo(Path.Combine(stage, voice)).Length, "WPF audio proof rejected the recorded track.");
            }
            var history = Find<ListBox>(window, "CoExtractHistory");
            window.CoWorkbenchAdvanced.IsExpanded = false;
            window.UpdateLayout();
            Require(!history.IsVisible && window.CoPatchBadge.IsVisible &&
                window.CoPatchBadge.Text.Contains("含 1 条历史补丁"), "A real patch was missing from the collapsed heading.");
            window.CoWorkbenchAdvanced.IsExpanded = true;
            window.UpdateLayout();
            Require(history.IsVisible && window.CoExtractRollback.IsVisible, "Patch history and rollback were not revealed.");
            var entry = (CoExtractionPatchRecord)history.Items[0];
            string snapshotHash = SafeFiles.HashFile(Path.Combine(project, "诊断", "回滚快照", snapshot, "snapshot.json"));
            Require(history.Items.Count == 1 && entry.SnapshotId == snapshot && entry.SnapshotSha256 == snapshotHash &&
                entry.Provenance?.Agent == "isolated-mcp-client" && entry.UpdatedDialogue == 1,
                "The displayed history is not the validated patch receipt.");
            var patchedBrief = CheckedBrief(window, project);
            Require(initialBrief != patchedBrief, "The workbench diagnostics did not account for the patch.");

            pump(window.ReorganizeCoExtractionAsync());
            string newOutput = Path.Combine(organizedRoot, "规则验收", "界面");
            Require(Directory.Exists(newOutput) && HashTree(newOutput).Values.Contains(beforeInputs[Banner]),
                "The workbench did not route the patched image by the newly saved portable rule.");
            history.SelectedValue = snapshot;
            Require(Find<Button>(window, "CoExtractRollback").IsEnabled, "There is no valid one-click rollback target.");
            var rollback = window.RollbackCoExtractionAsync(snapshot);
            pump(rollback);
            Require(rollback.Result && history.Items.Count == 0 && window.CurrentSession?.Lines.Count == 1 &&
                !window.CoPatchBadge.IsVisible && window.CoPatchBadge.Text.Length == 0,
                "The workbench rollback operation failed to reload the restored project.");
            var finalIndexes = IndexDigests(project);
            var finalOrganized = HashTree(organizedRoot);
            Require(SameDigests(canonical, finalIndexes), "At least one native project index changed across rollback.");
            Require(SameDigests(originalOrganized, finalOrganized), "Organized outputs differ: " + Difference(originalOrganized, finalOrganized));
            var registeredAfterRollback = store.Register(current).Recent.Single();
            Require(registeredAfterRollback.PatchCount == 0 && registeredAfterRollback.DialogueCount == 1,
                "A late registration reinstalled a rolled-back badge.");
            Require(SameDigests(originalMedia, HashTree(Path.Combine(project, "资源"))) &&
                SameDigests(beforeInputs, HashTree(stage)) && SameDigests(beforePatchInputs, HashTree(patchFolder)),
                "Rollback or reorganization changed original project or staged data.");
            var restoredRecord = SingleRecord(recent, project, 0);
            var finalSettings = DataJson.Load<JsonElement>(settingsPath);
            bool settingsUnchanged = !finalSettings.GetProperty("autoCompose").GetBoolean() &&
                finalSettings.GetProperty("outputBase").GetString() == Path.Combine(work, "preserve-preference") &&
                finalSettings.GetProperty("sentinel").GetProperty("retained").GetBoolean();
            Require(settingsUnchanged && CheckedBrief(window, project) == initialBrief, "Rollback did not restore the brief or preserve library preferences.");
            if (fixture != null)
                foreach (var row in fixture.Inputs)
                    Require(SafeFiles.HashFile(row.Source) == row.Sha256, "Real source changed during the rehearsal.");

            client.End();
            DataJson.Save(Path.Combine(work, "rehearsal.json"), new
            {
                realMedia = fixture != null, inputs = fixture?.Inputs, dialogueWitness = "Synthetic text, speakers and translations",
                cli = SafeFiles.HashFile(Locate()), desktop = SafeFiles.HashFile(typeof(MainWindow).Assembly.Location),
                core = SafeFiles.HashFile(typeof(AgentCommands).Assembly.Location),
                protocol = initialize.GetProperty("protocolVersion").GetString(), framing = new[] { "Content-Length", "NDJSON" },
                operations, initialModels, modelProofs, snapshot, snapshotHash,
                workbench = new { initialBadge = ingestedRecord.CoExtractionBadge, patchBadge = patchedRecord.CoExtractionBadge,
                    restoreBadge = restoredRecord.CoExtractionBadge, initialBrief, patchedBrief, editorProof,
                    isolatedSettingsPreferencesPreserved = settingsUnchanged, configuredReorganization = true,
                    portableMappingSurvivedRollback = true, staleRegistrationPreservedDiskRevision = true, rollback = true },
                canonical, finalIndexes, organizedBefore = originalOrganized, organizedAfter = finalOrganized,
                originalInputsUnchanged = true, serverEofExitCode = 0,
            });
        }
        finally { window.Close(); }

        JsonElement Call(string name, object? args = null)
        {
            var timer = Stopwatch.StartNew();
            var result = client.Call(name, args);
            operations.Add(new { name, exitCode = result.GetProperty("exitCode").GetInt32(),
                warnings = result.GetProperty("warnings"), elapsedMs = timer.ElapsedMilliseconds });
            return result.GetProperty("data");
        }
    }

    private static object EditRules(MainWindow window, string rulesPath)
    {
        var editor = Find<OrganizeRulesEditor>(window, "CoExtractRules");
        var jsonBox = Find<TextBox>(editor, "RulesJson");
        var saveButton = Find<Button>(editor, "SaveRulesButton");
        Require(!File.Exists(rulesPath), "Rules were created without an explicit save.");
        jsonBox.Text = """
            {
              "schemaVersion": 1,
              "categoryFolders": { "界面": "规则验收/界面", "剧情脚本": "规则验收/剧本" },
              "classificationRules": [{
                "id": "visual-witness", "enabled": false, "priority": 100,
                "minWidth": 1, "targetCategory": "界面"
              }]
            }
            """;
        var priority = Find<TextBox>(editor, "RulePriority");
        priority.Text = "not-an-integer";
        Require(!saveButton.IsEnabled && !editor.SaveDraft() && !File.Exists(rulesPath),
            "An invalid form edit could be saved.");
        priority.Text = "12";
        Require(editor.ValidateDraft() && saveButton.IsEnabled, "The form did not synchronize its corrected input.");
        saveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        string validRulesHash = SafeFiles.HashFile(rulesPath);
        var edited = DataJson.Load<JsonElement>(rulesPath).GetProperty("classificationRules")[0];
        Require(edited.GetProperty("priority").GetInt32() == 12 && edited.GetProperty("minWidth").GetInt32() == 1 &&
            !edited.GetProperty("enabled").GetBoolean(), "Visual edits dropped existing schema fields.");
        jsonBox.Text = """{"schemaVersion":1,"categoryFolders":{"界面":"../escape"}}""";
        bool invalidRejected = !saveButton.IsEnabled && !editor.ValidateDraft() && !editor.SaveDraft() &&
            SafeFiles.HashFile(rulesPath) == validRulesHash;
        Require(invalidRejected, "Unsafe raw rule replaced the valid rules.");
        jsonBox.Text = File.ReadAllText(rulesPath);
        Require(Find<Button>(editor, "ReorganizeButton").IsEnabled, "Valid saved rules cannot be applied.");
        return new { validRulesHash, invalidRejected };
    }

    private static FixtureManifest? LoadInputs(string work)
    {
        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_TASK031_REAL") is not { Length: > 0 } path)
        {
            Write(Path.Combine(work, "staged"), Banner, PgdPng.Encode(new PgdRaster { Width = 1, Height = 1, Bgra = [31, 57, 89, 255] }));
            Write(Path.Combine(work, "staged"), "voice/witness.wav", DemoData.Tone());
            Write(Path.Combine(work, "staged"), Model, Task027PipelineTests.AffineFixture());
            Write(Path.Combine(work, "patch"), Model, Task027PipelineTests.AffineFixture());
            return null;
        }
        var manifest = DataJson.Load<FixtureManifest>(path);
        var expectedPaths = new[] { "staged/" + Banner, "staged/voice/witness.ogg", "staged/" + Model, "patch/" + Model };
        Require(manifest.Inputs.Length == expectedPaths.Length && manifest.Inputs.Select(input => input.Staged).ToHashSet().SetEquals(expectedPaths) &&
            manifest.ExpectedPreviews.Select(preview => preview.Version).ToHashSet().SetEquals(new[] { 3, 4 }), "Invalid real rehearsal fixture manifest.");
        foreach (var item in manifest.Inputs)
        {
            string source = AgentPaths.Input(item.Source, directory: false);
            Require(new FileInfo(source).Length == item.Bytes && SafeFiles.HashFile(source) == item.Sha256, "Source fingerprint disagrees with prior evidence.");
            string destination = SafeFiles.Child(work, item.Staged);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination);
            Require(SafeFiles.HashFile(destination) == item.Sha256, "Fixture copying changed bytes.");
        }
        return manifest;
    }

    private static PreviewProof[] PreviewProofs(ProjectSession project, FixtureManifest? fixture)
    {
        var proofs = new List<PreviewProof>();
        foreach (var asset in project.Assets)
        foreach (var model in asset.DynamicPortraits ?? [])
        {
            if (model.Summary is not { PreviewAssetId: { } id } summary) continue;
            var preview = project.Assets.Single(candidate => candidate.Id == id);
            string sha256 = SafeFiles.HashFile(preview.RawPath);
            Require(sha256 == preview.Sha256 && preview.Width > 0 && preview.Height > 0, "Model preview fingerprint is incomplete.");
            if (fixture != null)
            {
                var expected = fixture.ExpectedPreviews.Single(item => item.Version == summary.Version);
                Require(sha256 == expected.PreviewSha256 && preview.Width == expected.Width && preview.Height == expected.Height,
                    "A real model preview differs from the TASK-028 evidence.");
            }
            proofs.Add(new(asset.Id, model.Group, summary.Version, preview.Width, preview.Height, sha256));
        }
        return proofs.ToArray();
    }

    private static RecentProject SingleRecord(ItemsControl items, string project, int patchCount)
    {
        var record = items.Items.Cast<RecentProject>().Single();
        Require(record.Root == project && record.PatchCount == patchCount && record.CoExtractionBadge?.Contains("AI 共解", StringComparison.Ordinal) == true,
            "Library refresh did not show an AI co-extraction project with the expected patch count.");
        return record;
    }

    private static string CheckedBrief(MainWindow window, string project)
    {
        string brief = window.CurrentProjectBrief;
        Require(Find<Button>(window, "CoExtractCopyBrief").IsEnabled && brief.Contains(project, StringComparison.Ordinal) &&
            brief.Contains("recommendedActions", StringComparison.Ordinal) && brief.Contains("bluebox_diagnose", StringComparison.Ordinal) &&
            brief.Contains("已关联语音 1 条", StringComparison.Ordinal), "Current WPF brief is incomplete or stale.");
        return brief;
    }

    private static T Find<T>(FrameworkElement parent, string name) where T : FrameworkElement =>
        parent.FindName(name) as T ?? throw new InvalidOperationException($"Missing WPF automation control {name}.");

    private static IEnumerable<string> VisualText(DependencyObject parent)
    {
        if (parent is TextBlock text && text.IsVisible) yield return text.Text;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (string value in VisualText(VisualTreeHelper.GetChild(parent, i))) yield return value;
    }

    private static Dictionary<string, string> HashTree(string root) => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).ToDictionary(path => Path.GetRelativePath(root, path).Replace('\\', '/'), SafeFiles.HashFile);

    private static Dictionary<string, string> IndexDigests(string project) =>
        IndexPaths.ToDictionary(index => index, index => SafeFiles.HashFile(Path.Combine(project, index)));

    private static bool SameDigests(Dictionary<string, string> left, Dictionary<string, string> right) =>
        left.Count == right.Count && left.All(row => right.TryGetValue(row.Key, out var hash) && hash == row.Value);

    private static string Difference(Dictionary<string, string> left, Dictionary<string, string> right) =>
        string.Join(", ", left.Keys.Union(right.Keys).Where(key => left.GetValueOrDefault(key) != right.GetValueOrDefault(key)));

    private static void Write(string root, string relative, byte[] bytes)
    {
        string path = SafeFiles.Child(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }
}

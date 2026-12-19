using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;

internal static partial class Task054PostFieldTestFixTests
{
    private const string CoverageOriginal = "ここから始まる。";
    private static readonly byte[] CoverageImage = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [34, 55, 76, 255] });

    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            RunLineage(root, test);
            RunCoverage(root, test);
            RunEvidence(root, test);
            RunTextCleanup(root, test);
        }
        finally { SynchronizationContext.SetSynchronizationContext(context); }

        test("TASK-054 AI 共解副标题在两个页签上保持可见", () =>
        {
            var fixture = new Task051LocalEngineUiTests.Fixture(root, "task054-subtitle");
            Task051LocalEngineUiTests.UseWindow(fixture, window =>
            {
                pump(window.ShowCoExtractionAsync());
                var view = Task051LocalEngineUiTests.Find<Grid>(window, "CoExtractView");
                var header = view.Children.OfType<StackPanel>().Single(panel => Grid.GetRow(panel) == 0);
                var title = header.Children.OfType<TextBlock>().Single(label => label.Text == "AI 共解");
                var subtitle = header.Children.OfType<TextBlock>().SingleOrDefault(label => label.Text == "这年头ai都变成解包主力了............");
                CoverageCheck(subtitle is { IsVisible: true, FontSize: 12 } &&
                    header.Children.IndexOf(subtitle) == header.Children.IndexOf(title) + 1,
                    "缺少位于标题和页签之间的 AI 共解副标题。");
                Task051LocalEngineUiTests.OpenPanel(window, pump, 0);
                CoverageCheck(subtitle!.IsVisible && Task051LocalEngineUiTests.Panel(window).IsVisible,
                    "切换本机引擎页签后副标题消失。");
                pump(window.ShowCoExtractionAsync());
                CoverageCheck(subtitle.IsVisible, "返回共解工作台后副标题消失。");
            });
        });
    }

    private static void RunCoverage(string root, Action<string, Action> test)
    {
        test("TASK-054 外部项目补丁和回滚同步清单、流程阶段与登记卡片", () =>
        {
            var fixture = new CoverageFixture(root, "registered");
            fixture.Ingest();
            fixture.CheckRegistered(lines: 0, voices: 0);
            fixture.ApplyDialogue();
            fixture.CheckRegistered(lines: 1, voices: 1);
            fixture.Commands.Rollback(fixture.Project, options: fixture.Registration);
            fixture.CheckRegistered(lines: 0, voices: 0);
        });

        test("TASK-054 部分回滚重算旧快照中落后的外部共解状态", () =>
        {
            var fixture = new CoverageFixture(root, "old-snapshot");
            fixture.Ingest();
            fixture.ApplyDialogue();
            fixture.MarkSummaryStale();
            fixture.ApplyPicture();
            fixture.Commands.Rollback(fixture.Project, options: fixture.Registration);
            fixture.CheckRegistered(lines: 1, voices: 1);
        });

        test("TASK-054 回滚整理中断后恢复不会将蓝匣派生状态误归为用户编辑", () =>
        {
            var fixture = new CoverageFixture(root, "interrupted-coverage");
            fixture.Ingest();
            fixture.ApplyDialogue();
            fixture.MarkSummaryStale();
            fixture.ApplyPicture();
            var snapshots = new CoExtractionPatchSnapshots(fixture.Project);
            string generated = Path.Combine(fixture.Project, ProjectOrganizer.Folder, ".generated.json");
            bool interrupted = false;
            using (var held = new FileStream(generated, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                try { fixture.Commands.Rollback(fixture.Project, options: fixture.Registration); }
                catch (IOException) { interrupted = true; }
            }
            CoverageCheck(interrupted && snapshots.HasPending(), "夹具未在整理时留下回滚恢复事务。");
            var result = fixture.Commands.Rollback(fixture.Project, options: fixture.Registration);
            CoverageCheck(result.Warnings?.Any(warning => warning.Contains("中断后编辑的项目文件已另存", StringComparison.Ordinal)) != true,
                "恢复误将蓝匣自己计算的覆盖状态当成了用户手动编辑。");
            fixture.CheckRegistered(lines: 1, voices: 1);
            CoverageCheck(!snapshots.HasPending(), "恢复后回滚事务标记未清理。");
        });

        test("TASK-054 回滚发布中断时区分已登记的派生清单与后续用户编辑", () =>
        {
            foreach (bool userEdited in new[] { false, true })
            {
                var fixture = new CoverageFixture(root, userEdited ? "published-with-edit" : "published-without-edit");
                fixture.Ingest();
                fixture.ApplyDialogue();
                fixture.MarkSummaryStale();
                fixture.ApplyPicture();
                var store = new CoExtractionPatchSnapshots(fixture.Project);
                string manifest = Path.Combine(fixture.Project, CoExtractionPatchSnapshots.ProjectIndex);
                string operationId = Guid.NewGuid().ToString("N");
                string? editedHash = null;
                using (ProjectMutationGate.EnterTransaction(fixture.Project, CancellationToken.None))
                {
                    var current = DataJson.Load<ProjectDocument>(manifest);
                    var entry = current.CoExtraction!.Patches[^1];
                    var reference = new PatchSnapshotReference(entry.SnapshotId, entry.SnapshotSha256);
                    var snapshot = store.ReadSnapshot(reference, current.ProjectId, CancellationToken.None);
                    string before = Path.Combine(store.CreateWork(operationId), "before");
                    var backups = store.BackUpIndexes(before, CancellationToken.None);
                    string digest = store.PublishRollbackArchive(before, new(1, current.ProjectId, operationId, backups), CancellationToken.None);
                    var journal = new PatchJournal(1, current.ProjectId, operationId, "rollback", [reference], digest);
                    store.Start(journal);
                    store.RestoreIndexes(snapshot, CancellationToken.None);
                    var restored = ProjectRepository.OpenForOutput(fixture.Project);
                    CoverageCheck(CoExtractionProject.RefreshExternalCoverage(restored), "夹具未产生需要持久化的覆盖状态。");
                    ProjectTextService.RefreshStages(restored);
                    store.PublishRestoredProject(journal, JsonSerializer.SerializeToUtf8Bytes(restored.Document, DataJson.Options), CancellationToken.None);
                    CoverageCheck(store.ReadJournal(CancellationToken.None)?.RestoredProjectSha256 == SafeFiles.HashFile(manifest),
                        "日志未记录本次写入的派生清单指纹。");
                    if (userEdited)
                    {
                        restored.Document.Title = "中断后编辑的名称";
                        DataJson.Save(manifest, restored.Document);
                        editedHash = SafeFiles.HashFile(manifest);
                    }
                }

                var result = fixture.Commands.Rollback(fixture.Project, options: fixture.Registration);
                bool reported = result.Warnings?.Any(warning => warning.Contains("中断后编辑的项目文件已另存", StringComparison.Ordinal)) == true;
                var copies = Directory.EnumerateFiles(store.ArchivePath(operationId), CoExtractionPatchSnapshots.ProjectIndex, SearchOption.AllDirectories)
                    .Where(path => path.Contains("中断后编辑", StringComparison.Ordinal)).ToArray();
                CoverageCheck(reported == userEdited && (userEdited ? copies.Length == 1 && SafeFiles.HashFile(copies[0]) == editedHash : copies.Length == 0),
                    "中断恢复未按精确指纹区分派生清单，或用户实际编辑没有原样另存。");
                fixture.CheckRegistered(lines: 1, voices: 1);
            }
        });

        test("TASK-054 原生已解析文案的专属状态不被外部补丁覆盖", () =>
        {
            var fixture = new CoverageFixture(root, "native-summary");
            var project = fixture.CreateNative();
            project.Document.TextStatus = "1 条 KAG 静态文案（原生验真）";
            project.Document.TextSupport = "available";
            project.Document.VoiceSupport = "unavailable";
            project.Document.KagTextRevision = 1;
            project.Lines.Add(new() { Id = "native-line", Original = "原台詞", Speaker = "綾", SourceScript = "src.ks", SourceLine = 1 });
            CoExtractionProject.Save(project, CancellationToken.None);
            byte[] originalManifest = File.ReadAllBytes(project.ProjectFile);
            fixture.ApplyDialogue();
            var current = ProjectRepository.OpenForOutput(project.Root);
            CoverageCheck(current.Lines.Count == 2 && current.Document.TextStatus == project.Document.TextStatus &&
                current.Document.TextSupport == "available", "原生文案状态被换成外部共解摘要，或补丁未新增行。");
            fixture.Commands.Rollback(project.Root, options: fixture.Registration);
            CoverageCheck(File.ReadAllBytes(project.ProjectFile).SequenceEqual(originalManifest),
                "回滚改写了原生项目快照清单。");
        });

        test("TASK-054 无原生解析状态的项目将外部补丁作为文案证据", () =>
        {
            var fixture = new CoverageFixture(root, "patch-only");
            var project = fixture.CreateNative();
            CoExtractionProject.Save(project, CancellationToken.None);
            fixture.ApplyDialogue();
            fixture.CheckRegistered(lines: 1, voices: 1);
            fixture.Commands.Rollback(project.Root, options: fixture.Registration);
            fixture.CheckRegistered(lines: 0, voices: 0);
        });

        test("TASK-054 原生文案解析未接入的项目仍显示后来验真的外部文案", () =>
        {
            var fixture = new CoverageFixture(root, "parser-unavailable");
            var project = fixture.CreateNative();
            project.Document.TextStatus = "文案解析未接入";
            project.Document.TextSupport = project.Document.VoiceSupport = "unavailable";
            CoExtractionProject.Save(project, CancellationToken.None);
            fixture.ApplyDialogue();
            fixture.CheckRegistered(lines: 1, voices: 1);
            fixture.Commands.Rollback(project.Root, options: fixture.Registration);
            fixture.CheckRegistered(lines: 0, voices: 0);
        });
    }

    private sealed class CoverageFixture
    {
        internal string Work { get; }
        internal string Project { get; }
        internal AgentCommands Commands { get; }
        internal ProjectCommandOptions Registration { get; }
        private string Game { get; }
        private string Settings { get; }

        internal CoverageFixture(string root, string label)
        {
            Work = Directory.CreateDirectory(Path.Combine(root, "task054-coverage", label)).FullName;
            string portable = Directory.CreateDirectory(Path.Combine(Work, "portable")).FullName;
            Game = Directory.CreateDirectory(Path.Combine(Work, "source")).FullName;
            Project = Path.Combine(Work, "project");
            Settings = UserSettingsStore.GetDefaultPath(portable);
            Commands = new AgentCommands(portable);
            Registration = new(Register: true, SettingsPath: Settings);
        }

        internal void Ingest()
        {
            string input = Directory.CreateDirectory(Path.Combine(Work, "ingest")).FullName;
            File.WriteAllBytes(Path.Combine(input, "base.png"), CoverageImage);
            Commands.Ingest(input, Project, sourceRoot: Game, options: Registration);
        }

        internal ProjectSession CreateNative() => new()
        {
            Root = Directory.CreateDirectory(Project).FullName,
            Document = new() { Title = "原生覆盖夹具", Engine = "KiriKiri", SourceRoot = Game }
        };

        internal void ApplyDialogue()
        {
            string patch = Directory.CreateDirectory(Path.Combine(Work, "patch")).FullName;
            File.WriteAllText(Path.Combine(patch, "scene.ks"), "[name text=葵]\n" + CoverageOriginal + "\n");
            File.WriteAllBytes(Path.Combine(patch, "line.wav"), Task030PatchTests.Wave());
            DataJson.Save(Path.Combine(patch, "patch-manifest.json"), new
            {
                schemaVersion = 1,
                addAssets = new[] { new { path = "scene.ks" }, new { path = "line.wav" } },
                addDialogue = new[] { new { sourceScript = "scene.ks", sourceLine = 2, speaker = "葵", original = CoverageOriginal, voiceRelativePath = "line.wav" } }
            });
            var result = Commands.Patch(Project, patch, options: Registration);
            var report = JsonSerializer.SerializeToElement(result.Data, DataJson.LineOptions);
            CoverageCheck(report.GetProperty("addedDialogue").GetInt32() == 1, "补丁夹具未实际新增台词。");
        }

        internal void MarkSummaryStale()
        {
            string manifest = Path.Combine(Project, "bluebox.project.json");
            var before = DataJson.Load<ProjectDocument>(manifest);
            before.TextStatus = "0 条外部共解文案";
            before.TextSupport = before.VoiceSupport = "unavailable";
            foreach (var stage in before.CompletionStages.Where(stage => stage.Name is "文案" or "语音对应"))
            {
                stage.State = "unavailable";
                stage.Description = "旧显示状态";
            }
            DataJson.Save(manifest, before);
        }

        internal void ApplyPicture()
        {
            string patch = Directory.CreateDirectory(Path.Combine(Work, "more")).FullName;
            File.WriteAllBytes(Path.Combine(patch, "more.png"), CoverageImage);
            DataJson.Save(Path.Combine(patch, "patch-manifest.json"), new { schemaVersion = 1, addAssets = new[] { new { path = "more.png" } } });
            Commands.Patch(Project, patch, options: Registration);
        }

        internal void CheckRegistered(int lines, int voices)
        {
            var stored = DataJson.Load<ProjectDocument>(Path.Combine(Project, "bluebox.project.json"));
            var opened = ProjectRepository.OpenForOutput(Project);
            string label = $"{lines:N0} 条外部共解文案";
            string textState = lines > 0 ? "partial" : "unavailable";
            string voiceState = voices > 0 ? "partial" : "unavailable";
            CoverageCheck(opened.Lines.Count == lines && opened.Lines.Count(line => line.VoicePaths.Count > 0) == voices &&
                (lines == 0 || opened.Lines.Any(line => line.Speaker == "葵" && line.Original == CoverageOriginal)),
                "磁盘清单中的实际台词、说话人与已验语音状态不符。");
            CoverageCheck(stored.TextStatus == label && stored.TextSupport == textState && stored.VoiceSupport == voiceState &&
                stored.CompletionStages.Single(stage => stage.Name == "文案") is { } text &&
                text.State == textState && text.Description == label &&
                stored.CompletionStages.Single(stage => stage.Name == "语音对应").State == voiceState,
                $"清单或完工阶段状态落后。当前文案「{stored.TextStatus}」，支持度 {stored.TextSupport}/{stored.VoiceSupport}。");
            using var settings = JsonDocument.Parse(File.ReadAllBytes(Settings));
            var card = settings.RootElement.GetProperty("recent").EnumerateArray().Single();
            CoverageCheck(card.GetProperty("dialogueCount").GetInt32() == lines &&
                card.GetProperty("coverage").GetString() == ProjectTextService.Summary(stored),
                "登记卡片未同步更新文案或语音摘要。");
        }
    }

    private static void CoverageCheck(bool condition, string detail)
    {
        if (!condition) throw new InvalidDataException(detail);
    }
}

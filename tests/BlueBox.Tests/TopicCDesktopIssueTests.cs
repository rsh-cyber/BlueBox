using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BlueBox.Core;
using BlueBox.Desktop;

internal static partial class TopicCDesktopTests
{
    internal static void RunIssueChecks(string root, Action<string, Action> test)
    {
        foreach (string scenario in new[] { "protected", "uncertain", "project", "library", "stopped" })
            test($"TASK-107 WPF {scenario} feedback creates a private editable draft without sending",
                () => CheckIssue(root, scenario));
        test("WPF generic normal-route project feedback blocks untouched boilerplate and records sanitized mode and resources",
            () => CheckGenericProjectFeedbackGuard(root));
    }

    private static void CheckGenericProjectFeedbackGuard(string root)
    {
        string home = Path.Combine(root, "task107-issues", "generic-unrecorded");
        string settings = Path.Combine(Directory.CreateDirectory(Path.Combine(home, "Data")).FullName, "settings.json");
        DataJson.Save(settings, new { autoCompose = false, recent = Array.Empty<object>() });
        var folder = Directory.CreateDirectory(Path.Combine(home, "imported-project")).FullName;
        var source = Directory.CreateDirectory(Path.Combine(home, "PrivateSource")).FullName;
        DataJson.Save(Path.Combine(folder, "bluebox.project.json"), new ProjectDocument
        {
            Title = "PrivateGame", ProjectId = "proj-unrecorded", Engine = "UnknownCustomEngine",
            SourceRoot = source, Status = "已完成", AssetCount = 3, DialogueCount = 0,
            CoExtraction = new CoExtractionInfo { Origin = "ingest" }
        });
        var rawDir = Directory.CreateDirectory(Path.Combine(folder, "raw")).FullName;
        string p1 = Path.Combine(rawDir, "001.png"), p2 = Path.Combine(rawDir, "002.png"), p3 = Path.Combine(rawDir, "raw.bin");
        File.WriteAllBytes(p1, [0x89, 0x50, 0x4E, 0x47]);
        File.WriteAllBytes(p2, [0x89, 0x50, 0x4E, 0x47]);
        File.WriteAllBytes(p3, [1, 2, 3, 4]);
        File.WriteAllLines(Path.Combine(folder, "assets.jsonl"), new[]
        {
            new AssetRecord { Id = "a1", Name = "001.png", Kind = "image", Category = "背景", RawPath = p1 },
            new AssetRecord { Id = "a2", Name = "002.png", Kind = "image", Category = "CG", RawPath = p2 },
            new AssetRecord { Id = "a3", Name = "raw.bin", Kind = "other", Category = "待解码资源", RawPath = p3 }
        }.Select(a => JsonSerializer.Serialize(a, DataJson.LineOptions)));
        var store = new IssueProposalStore(home);
        var window = new MainWindow(false, settings);
        try
        {
            window.Show();
            Pump(window.ShowCoExtractionAsync());
            Pump(window.OpenProjectAsync(folder));
            Pump(window.ShowCoExtractionAsync(preferProject: true));
            bool blockedEmpty = false, savedAfterEdit = false;
            window.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
            {
                var editor = window.OwnedWindows.OfType<IssueProposalWindow>().SingleOrDefault();
                if (editor == null) return;
                Click(editor.SaveButton);
                blockedEmpty = editor.SavedProposalId == null;
                var map = (Dictionary<string, TextBox>)typeof(IssueProposalWindow)
                    .GetField("fields", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(editor)!;
                map["Title"].Text = "导入项目缺少脚本识别";
                map["Actual"].Text = "仅导入 3 个文件，未识别剧本正文。";
                map["Expected"].Text = "希望识别同目录下的脚本文案。";
                map["ProposedChange"].Text = "核对外部入库后的项目诊断提示。";
                Click(editor.SaveButton);
                savedAfterEdit = editor.SavedProposalId != null;
                if (!savedAfterEdit) editor.Close();
            }));
            Click(window.CoReportIssue);
            var proposals = store.List();
            Check(blockedEmpty && savedAfterEdit && proposals.Count == 1,
                "Generic normal-route feedback must block empty boilerplate and save after user input.");
            var facts = proposals[0].Evidence.Facts.ToDictionary(f => f.Name, f => f.Value);
            Check(facts.GetValueOrDefault("mode") == "ingest" &&
                facts.GetValueOrDefault("resources.images") == "2" &&
                facts.GetValueOrDefault("resources.pendingDecode") == "1" &&
                facts.GetValueOrDefault("coverage.state") == "unrecorded" &&
                !facts.Values.Any(v => v.Contains("Private", StringComparison.OrdinalIgnoreCase)),
                "Project feedback missing sanitized mode/resource breakdown or leaked private text.");
        }
        finally { window.Close(); }
    }

    private static void CheckIssue(string root, string scenario)
    {
        bool project = scenario is "project" or "library";
        string home = Path.Combine(root, "task107-issues", scenario);
        string settings = Path.Combine(Directory.CreateDirectory(Path.Combine(home, "Data")).FullName, "settings.json");
        DataJson.Save(settings, new { autoCompose = false, recent = Array.Empty<object>() });
        string source = Directory.CreateDirectory(Path.Combine(home, "PrivateOwner")).FullName;
        var store = new IssueProposalStore(home);
        var window = new MainWindow(false, settings);
        try
        {
            window.Show();
            Pump(window.ShowCoExtractionAsync());
            Check(!window.CoReportIssue.IsVisible, "Feedback action was visible without a target.");
            if (scenario == "uncertain")
            {
                File.WriteAllBytes(Path.Combine(source, "private.xp3"),
                    Xp3Tests.MakeOrdinary(("story.ks", "private-dialogue"u8.ToArray(), false)));
                File.WriteAllBytes(Path.Combine(source, "broken.xp3"), new byte[256]);
            }
            else Task067Xp3ModernTests.WriteInventoryHx(source);
            if (scenario == "stopped")
            {
                File.WriteAllBytes(Path.Combine(source, "Game.exe"), TopicCBresTests.BuildPlanFixture());
                File.WriteAllBytes(Path.Combine(source, "broken.xp3"), new byte[256]);
            }
            if (project)
            {
                var folder = Directory.CreateDirectory(Path.Combine(home, "private-project")).FullName;
                var coverage = new PackageCoverage
                {
                    Source = "private.xp3", Format = "XP3", ReaderKey = "kirikiri", DirectoryEntries = 4,
                    DirectoryReadable = true, Attempted = true, RejectedEntries = 4,
                    Warning = "PrivateOwner private-dialogue " + source, FileSize = 1234,
                    Xp3Protection = new(4, new Dictionary<string,int>(), "profile-unverified",
                        null, 2, 0, 0, null, ["private-dialogue"])
                };
                var second = coverage.WithSource("another.xp3");
                second.ReaderKey = new string('A', 32);
                var rogue = coverage.WithSource("other.xp3");
                rogue.Format = "secret.xp3";
                rogue.ReaderKey = "PrivateOwner";
                DataJson.Save(Path.Combine(folder, "bluebox.project.json"), new ProjectDocument
                {
                    Title = "PrivateOwner", ProjectId = "project107", Engine = "Kirikiri",
                    SourceRoot = source, Status = "已完成", PackageCoverage = [coverage, second, rogue],
                    ExtractionSource = new("extract", [new("private.exe", "1.2.0-a", null, "private.dll",
                        "1.2.0-a", null, new string('b', 64), false)])
                });
                File.WriteAllText(Path.Combine(folder, "assets.jsonl"), "");
                if (scenario == "library")
                    typeof(MainWindow).GetField("_lastLibraryProjectRoot", BindingFlags.NonPublic | BindingFlags.Instance)!
                        .SetValue(window, folder);
                else Pump(window.OpenProjectAsync(folder));
            }
            else Pump(window.ScanFolderAsync(source));
            Pump(window.ShowCoExtractionAsync(preferProject: project));
            if (scenario == "stopped")
            {
                var binding = new CoTaskBinding("scan", "test107", "", "", source, 0, "test", "", Path.Combine(home, "stage"),
                    new() { ["hx"] = Path.Combine(source, "evimage.xp3") }, ["mock-inspect"],
                    new(TimeSpan.FromMinutes(1), 1, 1 << 20, 1, 1));
                var worker = new CoWorkerHost(Path.Combine(home, "mock-worker"), binding.StagingRoot);
                var policy = new CoTaskPolicy(binding, worker);
                window.AttachCoTaskCard("PrivateOwner", ["evimage.xp3"], false, binding, policy, worker);
                policy.Stop();
                window.RenderCoTask();
                Check(worker.ActualProcessStartCount == 0, "A feedback fixture launched the worker.");
            }
            Check(window.CoReportIssue.IsVisible && window.CoReportIssue.IsEnabled &&
                !ReferenceEquals(window.CoReportIssue.Style, window.FindResource("Primary")), "Feedback is hidden or primary.");

            // Save the untouched generated fields through the modal editor, including a package switch.
            bool opened = false, saved = false;
            window.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
            {
                var editor = window.OwnedWindows.OfType<IssueProposalWindow>().SingleOrDefault();
                if (editor == null) return;
                opened = window.CoIssueLibrary.IsVisible && !window.CoExtractWorkbench.IsVisible;
                if (scenario == "project" && editor.TargetPackage.Items.Count > 1)
                    editor.TargetPackage.SelectedIndex = 1;
                Click(editor.SaveButton);
                saved = editor.SavedProposalId != null;
                if (!saved) editor.Close();
            }));
            Click(window.CoReportIssue);
            var proposals = store.List();
            Check(opened && saved && proposals.Count == 1 && proposals[0].Status == "pending-review" &&
                window.CoIssueLibrary.PendingIssueList.Items.Count == 1 && window.CoIssueLibrary.IssueOutboxList.Items.Count == 0,
                "The workbench did not create exactly one pending proposal.");
            var proposal = proposals[0];
            var evidence = proposal.Evidence;
            var actual = proposal.Draft.Actual;
            Check(evidence.Command == (project ? "extract" : "scan") && evidence.Origin == "observed" &&
                actual.Contains("AI 共解工作台") && actual.Contains(scenario switch
                {
                    "uncertain" => "尚未完全核实", "stopped" => "本次任务已停止", _ => "未匹配到内置沙箱"
                }),
                "The route and target in the draft disagree.");
            if (scenario == "stopped")
                Check(actual.Contains("x86") && actual.Contains("跳过 1 个异常封包"), "Missing static sandbox context.");
            var facts = evidence.Facts.ToDictionary(f => f.Name, f => f.Value);
            if (scenario == "uncertain")
                Check(IssueProposalRouting.TargetId(evidence) == IssueProposalRouting.PackageId("broken.xp3") &&
                    actual.Contains("目录不可读"), "The damaged sibling disappeared from the package picker.");
            if (project)
                Check(facts.ContainsKey("coverage.primary") && facts["source1.xp3.status"] == "profile-unverified" &&
                    facts.Values.Contains("extractor") && facts.Values.Contains("standard") &&
                    (scenario != "project" || facts.Values.Contains("user-selected")), "Missing project or package evidence.");
            else Check(facts.ContainsKey("filesVisited") && facts.Keys.Any(k => k.StartsWith("package1.")),
                "Missing scan evidence.");
            using var delivery = new IssueProposalDelivery(home);
            string json = delivery.PreviewApproval(proposal.ProposalId, proposal.Revision,
                "https://bluebox.example.invalid/v1/events").Json;
            using var message = JsonDocument.Parse(json);
            var payload = message.RootElement.GetProperty("payload");
            // The envelope has a required 32-hex proposalId. It is not a draft or a fact.
            var submitted = payload.GetProperty("evidence");
            Check(submitted.GetProperty("command").GetString() == evidence.Command &&
                submitted.GetProperty("facts").GetArrayLength() == facts.Count &&
                (scenario != "protected" || facts.ContainsKey("package1.xp3.protectedEntries")),
                "The delivery projection changed the command or dropped package facts.");
            // Names such as package1.xp3.status belong to the schema. Check decoded values,
            // not the serialized JSON keys, for filenames and private content.
            string visible = string.Join('\n', payload.GetProperty("draft").EnumerateObject().Select(p => p.Value.ToString())
                .Concat(submitted.GetProperty("facts").EnumerateArray().Select(f => f.GetProperty("value").GetString())));
            Check(!Regex.IsMatch(visible, @"(?i)PrivateOwner|private-dialogue|[\w-]+\.(xp3|exe|dll|ks)\b|[A-Z]:[\\/]|(?<![a-f0-9])[a-f0-9]{32}(?![a-f0-9])") &&
                store.List().Single().Status == "pending-review", "Private values leaked or preview authorized a send.");
            File.WriteAllText(Path.Combine(home, "approval-preview.json"), json);
        }
        finally { window.Close(); }
    }
}

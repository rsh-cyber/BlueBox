using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static class Task078DesktopTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-078 problem review shares the embedded two-column engine layout", () =>
        {
            var home = Directory.CreateDirectory(Path.Combine(root, "issue-tabs")).FullName;
            var inbox = new IssueProposalStore(home);
            var evidence = inbox.Prepare(JsonSerializer.SerializeToElement(new { command = "extract", appVersion = "1.1.2",
                ok = true, exitCode = 2, data = new { assets = 0, registration = new { registered = true } } }));
            inbox.Submit(new IssueDraft { EvidenceId = evidence.EvidenceId, Category = "bug",
                Title = "【投递测试，请忽略】零资源项目被登记", Reproduction = "使用合成报告模拟一次零资源提取。",
                Actual = "未导出资源，但测试报告显示项目已登记。", Expected = "只保留诊断，不向资源库添加空项目。",
                Impact = "仅验证测试版的问题反馈流程。", ProposedChange = "无需处理。", Acceptance = "确认后可在发件箱核对内容。",
                EvidenceRefs = evidence.Facts.Select(f => f.Id).ToArray() });
            var window = new MainWindow(true, Path.Combine(home,"Data","settings.json"));
            try
            {
                window.Show();
                var tab = window.FindName("CoExtractIssuesTab") as Button;
                Require(tab?.Content as string == "问题反馈", "The issue tab should initially read 问题反馈.");
                tab!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.UpdateLayout();
                var panel = window.FindName("CoIssueLibrary") as UserControl;
                Require(panel?.IsVisible == true && window.OwnedWindows.Count == 0 &&
                    panel.FindName("IssueLists") is Grid lists && lists.ColumnDefinitions.Count == 3 &&
                    lists.ColumnDefinitions[1].Width.Value == 14 &&
                    panel.FindName("PendingIssueList") is ListBox && panel.FindName("IssueOutboxList") is ListBox &&
                    window.CoExtractWorkbench.Visibility == Visibility.Collapsed &&
                    window.CoLocalEngineLibrary.Visibility == Visibility.Collapsed, "Issue tab still overlays the workbench.");
                Require(window.CoIssueLibrary.PendingIssueList.Items.Count == 1 && (string)tab.Content == "问题反馈 (1)" &&
                    window.CoIssueLibrary.IssueFeedbackHeading.Text == "问题反馈",
                    "The pending proposal or count is missing.");
                var visual = window.CoExtractView;
                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)visual.ActualWidth, (int)visual.ActualHeight,
                    96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                bitmap.Render(visual);
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                using (var file = File.Create(Path.Combine(home, "issue-review.png"))) encoder.Save(file);
                window.CoExtractLocalEngineTab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Require(panel!.Visibility == Visibility.Collapsed && window.CoLocalEngineLibrary.Visibility == Visibility.Visible,
                    "Switching back to local engines left the issue panel visible.");
            }
            finally { window.Close(); }
        });
        test("TASK-078 scan actions distinguish an official reader, a new engine and incomplete scans", () =>
        {
            var home = Directory.CreateDirectory(Path.Combine(root, "issue-routes")).FullName;
            var window = new MainWindow(true, Path.Combine(home, "Data", "settings.json"));
            try
            {
                window.Show();
                var local = window.FindName("ScanLocalEngineButton") as Button;
                var issue = window.FindName("ScanIssueButton") as Button;
                Require(local != null && issue != null, "Scan routes are missing.");
                void Scan(ScanResult report)
                {
                    report.SelectedFolder = home;
                    var show = typeof(MainWindow).GetMethod("DisplayScanResult",
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
                    show.Invoke(window, [report]);
                    window.UpdateLayout();
                }
                var official = new GameCandidate { Root = home, EngineId = "kirikiri", CanExtract = true,
                    Confidence = "confirmed", PackageCoverage = [new PackageCoverage { Format = "XP3", DirectoryReadable = true }] };
                var unknown = new GameCandidate { Root = home, EngineId = "unknown", ResolutionTier = LocalEngineResolution.Independent };
                Scan(new ScanResult { FilesVisited = 3, Candidates = [official, unknown] });
                Require(local!.Visibility == Visibility.Collapsed && issue!.Content.ToString()!.Contains("问题反馈"),
                    "An official match should retain issue reporting.");
                window.CandidateBox.SelectedIndex = 1;
                Require(local.Visibility == Visibility.Visible && issue!.Content.ToString()!.Contains("软件"),
                    "Changing the selected target did not expose the local engine action.");
                window.CandidateBox.SelectedIndex = 0;
                Require(local.Visibility == Visibility.Collapsed, "A previous unknown selection leaked into the next target.");
                Scan(new ScanResult { FilesVisited = 3, TrialFolder = unknown });
                Require(local.Visibility == Visibility.Visible, "Missed trial folder.");
                Scan(new ScanResult { FilesVisited = 2, ExtensionCounts = { [".txt"] = 2 } });
                Require(local.Visibility == Visibility.Collapsed, "Documentation alone is not a new engine.");
                Scan(new ScanResult { FilesVisited = 3, TrialFolder = new GameCandidate { Root = home,
                    EngineId = "unknown", PackageCoverage = [new PackageCoverage { Format = "EVB", DirectoryReadable = false }] } });
                Require(local.Visibility == Visibility.Collapsed && issue!.Content.ToString()!.Contains("问题反馈"),
                    "A failed official directory read was mistaken for a new engine.");
                Scan(new ScanResult { FilesVisited = 0 });
                Require(local.Visibility == Visibility.Collapsed, "Empty folder treated as a new engine.");
                Scan(new ScanResult { FilesVisited = 7, AccessFailures = 1 });
                Require(local.Visibility == Visibility.Collapsed, "Incomplete scan treated as a new engine.");
                Scan(new ScanResult { FilesVisited = 8, FolderKind = "installer" });
                Require(local.Visibility == Visibility.Collapsed, "Installer treated as a new engine.");
                Scan(new ScanResult { FilesVisited = 5, Candidates = [new GameCandidate { Root = home,
                    EngineId = "custom", ResolutionTier = LocalEngineResolution.Mechanical, CanExtract = true }] });
                Require(local.Visibility == Visibility.Visible, "A local reader was mistaken for an official match.");
            }
            finally { window.Close(); }
        });
        test("TASK-078 official zero-output and mixed projects keep issue reporting", () =>
        {
            var home = Directory.CreateDirectory(Path.Combine(root, "issue-result-routes")).FullName;
            var window = new MainWindow(true, Path.Combine(home, "Data", "settings.json"));
            try
            {
                var project = new ProjectDocument { ResolutionTier = LocalEngineResolution.Independent,
                    PackageCoverage = [new PackageCoverage { Format = "EVB", DirectoryReadable = true,
                        DirectoryEntries = 6, Attempted = true, Exported = 0 }] };
                void Check(bool local, bool official)
                {
                    window.UpdateResultProposalActions(project);
                    Require((window.ResultsLocalEngineButton.Visibility == Visibility.Visible) == local &&
                        window.ResultsIssueButton.Content.ToString()!.Contains("问题反馈") == official,
                        $"Wrong result actions for {project.ResolutionTier}, {project.PackageCoverage.Count} sources.");
                }
                Check(false, true);
                project.PackageCoverage.Add(new PackageCoverage { Format = "待识别封包" });
                Check(true, true);
                project.ResolutionTier = LocalEngineResolution.Mechanical;
                project.PackageCoverage[1].Format = "本机引擎库";
                Check(true, true);
                project.PackageCoverage.RemoveAt(0);
                Check(true, false);
                project.ResolutionTier = LocalEngineResolution.Independent;
                project.PackageCoverage[0].Format = "待识别封包";
                Check(true, false);
            }
            finally { window.Close(); }
        });
        test("TASK-078 WPF current scan, review, preview cancellation, manual send and receipt", () =>
        {
            var home = Directory.CreateDirectory(Path.Combine(root, "issue-ui")).FullName;
            var relay = new Relay();
            var report = JsonSerializer.SerializeToElement(new { command = "scan", data = new { filesVisited = 0, reasonCode = "empty-source" } });
            var panel = new IssueProposalPanel { Background = System.Windows.Media.Brushes.WhiteSmoke };
            panel.Configure(home, () => "https://bluebox.example.invalid/v1/events", relay);
            var dialog = new Window { Content = panel, Width = 1030, Height = 690, ShowInTaskbar = false };
            var store = new IssueProposalStore(home);
            static IEnumerable<DependencyObject> Children(DependencyObject parent)
            {
                for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
                {
                    var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
                    yield return child;
                    foreach (var inner in Children(child)) yield return inner;
                }
            }
            Button Find(ListBox list, string name)
            {
                dialog.UpdateLayout();
                return Children(list).OfType<Button>().FirstOrDefault(b => b.Name == name && b.IsVisible) ??
                    throw new Exception($"Missing {name}, {list.Items.Count} rows, {panel.Notice.Text}");
            }
            void Click(Button button)
            {
                Require(button.IsVisible && button.IsEnabled, "Action unavailable: " + button.Name + " " + panel.Notice.Text);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                dialog.UpdateLayout();
            }
            void Delete(bool accept)
            {
                var delete = Find(panel.IssueOutboxList, "DeleteIssueButton");
                string message = "";
                bool cancelDefault = false;
                dialog.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
                {
                    if (dialog.OwnedWindows.OfType<Window>().SingleOrDefault() is not { } prompt) return;
                    message = string.Join(" ", Children(prompt).OfType<TextBlock>().Select(b => b.Text));
                    var buttons = Children(prompt).OfType<Button>().ToArray();
                    cancelDefault = buttons.Any(b => b.IsDefault && b.IsCancel);
                    var selected = buttons.FirstOrDefault(b => accept ? b.Content is "删除记录" : b.IsCancel);
                    if (selected != null) selected.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    else prompt.DialogResult = false;
                }));
                Click(delete);
                Require(cancelDefault && message.Contains("本机") && message.Contains("扫描结束后核对文件数量") &&
                    message.Contains("已导出"), "Delete must identify the record and explain local scope, defaulting to cancel.");
            }
            string Confirm(Button action, bool yes)
            {
                string json = "";
                dialog.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
                {
                    if (dialog.OwnedWindows.OfType<Window>().SingleOrDefault() is not { } prompt) return;
                    if (prompt.Content is DockPanel dock) json = dock.Children.OfType<TextBox>().Single().Text;
                    prompt.DialogResult = yes;
                }));
                Click(action);
                Require(json.Length > 0, "No disclosure preview shown. " + panel.Notice.Text);
                return json;
            }
            try
            {
                dialog.Show();
                dialog.UpdateLayout();
                bool evidenceVisible = false;
                dialog.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
                {
                    var editor = dialog.OwnedWindows.OfType<IssueProposalWindow>().SingleOrDefault();
                    if (editor == null) return;
                    evidenceVisible = editor.Facts.Text.Contains("empty-source") &&
                        editor.Editor.Children.OfType<TextBox>().All(box => box.MaxLength == (box.Name switch
                        {
                            "TitleField" => 120, "ImpactField" or "InferenceField" or "MissingEvidenceField" => 800,
                            "AcceptanceField" => 1600, "ReproductionField" or "EvidenceRefsField" => 2000, _ => 1200
                        }));
                    foreach (var box in editor.Editor.Children.OfType<TextBox>())
                        if (box.Name != "EvidenceRefsField") box.Text = box.Name switch
                        {
                            "ActualField" => "选择空目录后，界面仍显示上一次扫描的文件数量。",
                            "ExpectedField" => "文件数应清零，并提示重新选择目录。",
                            "ReproductionField" => "先扫描有文件的目录，再选择空目录。",
                            "ImpactField" => "无法确认当前目录是否为空。",
                            "ProposedChangeField" => "空目录也刷新扫描结果。",
                            "AcceptanceField" => "切换到空目录后显示 0 个文件。",
                            "TitleField" => "扫描结束后核对文件数量",
                            _ => ""
                        };
                    Click(editor.SaveButton);
                }));
                panel.ShowProposals(report);
                Require(evidenceVisible, "Scan facts missing. " + panel.Notice.Text);
                var left = panel.PendingIssueList;
                var right = panel.IssueOutboxList;
                Click(Find(left, "DeferIssueButton"));
                Click(Find(right, "ReopenIssueButton"));
                Confirm(Find(left, "ConfirmIssueButton"), false);
                Require(store.List().Single().Status == "pending-review" && relay.Calls == 0 && right.Items.Count == 0,
                    "Cancelling the review must keep the draft pending.");
                Confirm(Find(left, "ConfirmIssueButton"), true);
                Require(left.Items.Count == 0 && right.Items.Count == 1 && store.List().Single().Status == "queued" &&
                    relay.Calls == 0, "A single confirmation did not queue the draft offline. " + panel.Notice.Text);
                Delete(false);
                Require(store.List().Single().Status == "queued" && right.Items.Count == 1 && relay.Calls == 0,
                    "Cancel removed or transmitted a queued record.");
                Click(Find(right, "RecallIssueButton"));
                Require(left.Items.Count == 1 && right.Items.Count == 0, "Recall did not return the proposal to the left.");
                string approved = Confirm(Find(left, "ConfirmIssueButton"), true);
                panel.Search.Text = "不存在的标题";
                Require(right.Items.Count == 0, "Search did not filter history.");
                panel.Search.Text = "待发送";
                Require(Confirm(Find(right, "SendIssueButton"), false) == approved && relay.Calls == 0, "Cancelled send was transmitted.");
                Require(Confirm(Find(right, "SendIssueButton"), true) == approved, "Wrong bytes on retry.");
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (!panel.IssueLists.IsEnabled && DateTime.UtcNow < deadline)
                    dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                Require(relay.Calls == 2 && relay.Body == approved && store.List().Single().IssueNumber == 78 &&
                    panel.Notice.Text.Contains("#78"), "Receipt missing: " + panel.Notice.Text);
                panel.Search.Text = "78";
                var export = Find(right, "ExportIssueButton");
                var delete = Find(right, "DeleteIssueButton");
                Require(export.Parent == delete.Parent && export.Parent is Panel buttons &&
                    buttons.Children.IndexOf(export) + 1 == buttons.Children.IndexOf(delete), "Delete must follow offline export.");
                var shot = new System.Windows.Media.Imaging.RenderTargetBitmap((int)panel.ActualWidth, (int)panel.ActualHeight,
                    96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                shot.Render(panel);
                var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
                png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(shot));
                using (var file = File.Create(Path.Combine(home, "outbox.png"))) png.Save(file);
                Delete(false);
                Require(store.List().Single().IssueNumber == 78 && relay.Calls == 2, "Cancelled deletion lost receipt.");
                Delete(true);
                Require(right.Items.Count == 0 && panel.Search.Text == "78" && panel.OutboxEmpty.IsVisible &&
                    store.List().Count == 0 && relay.Calls == 2 && panel.Notice.Text.Contains("已删除"), "Delete did not refresh the outbox.");
                panel.ShowProposals();
                Require(right.Items.Count == 0 && left.Items.Count == 0, "Deleted history returned on reopen.");
            }
            finally
            {
                dialog.Close();
                panel.Dispose();
            }
        });
    }

    private sealed class Relay : HttpMessageHandler
    {
        internal string? Body;
        internal int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (request.Method == HttpMethod.Post) Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new(HttpStatusCode.OK) { Content = new StringContent(request.Method == HttpMethod.Get ?
                """{"ok":true,"githubConfigured":true,"supportedKinds":["issue-proposal"]}""" :
                """{"ok":true,"status":"created","issueNumber":78}""") };
        }
    }
}

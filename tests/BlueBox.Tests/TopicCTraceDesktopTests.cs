using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Cli;
using BlueBox.Core;
using BlueBox.Desktop;
using Microsoft.Win32;

internal static partial class TopicCDesktopTests
{
    internal static void RunTraceDesktop(string root, Action<string, Action> test)
    {
        string NewDir(string tag) => Directory.CreateDirectory(Path.Combine(root, tag + "-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var ancestor = new DirectoryInfo(root);
        while (ancestor.Name != "artifacts") ancestor = ancestor.Parent ?? throw new InvalidDataException("artifacts root required");
        string traceDir = Environment.GetEnvironmentVariable("BLUEBOX_COTRACE_DIR") ?? Path.Combine(ancestor.FullName, "co-trace");
        string fixtureDir = Environment.GetEnvironmentVariable("BLUEBOX_COTRACE_FIXTURE_DIR") ?? Path.Combine(traceDir, "fixtures");
        string fixtureExe = Path.Combine(fixtureDir, "CoTraceFixture.x64.exe");
        Check(File.Exists(fixtureExe), "Missing CoTraceFixture.x64.exe at " + fixtureExe);
        byte[] payload = Enumerable.Range(0, 8192).Select(i => (byte)(42 + 7 * i + i / 256)).ToArray();

        string MakeSettings(string work)
        {
            string settings = Path.Combine(work, "Data", "settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
            DataJson.Save(settings, new { autoCompose = false, recent = Array.Empty<object>() });
            return settings;
        }

        string MakeUnknownGame(string tag, bool includePaks = false, bool exeOnly = false, string mode = "normal")
        {
            string dir = NewDir(tag);
            File.Copy(fixtureExe, Path.Combine(dir, "CoTraceFixture.x64.exe"));
            File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), Path.Combine(dir, "fixture_module.x64.dll"));
            File.WriteAllText(Path.Combine(dir, "mode.txt"), mode);
            if (includePaks)
            {
                File.WriteAllBytes(Path.Combine(dir, "sample.pak"), payload);
                File.WriteAllBytes(Path.Combine(dir, "mapped.pak"), payload);
            }
            else if (!exeOnly)
            {
                File.WriteAllBytes(Path.Combine(dir, "mystery.custom"), payload);
            }
            return dir;
        }

        CheckBox TraceCheckBox(MainWindow window) =>
            window.CoTaskComponents.Children.OfType<CheckBox>()
                .Single(c => c.Tag is CoTraceContract.Component);

        test("Trace desktop / sample budget respects volume headroom and host upper cap", () =>
        {
            var defaults = new CoTraceLimits();
            long reserve = defaults.FreeDiskFloor + (256L << 20);
            Check(MainWindow.LimitTraceSamples(defaults, reserve + (1L << 20) - 1) == null &&
                MainWindow.LimitTraceSamples(defaults, reserve - 1) == null,
                "Insufficient space must disable trace preparation.");
            Check(MainWindow.LimitTraceSamples(defaults, reserve + (1L << 20)) ==
                (defaults with { MaxSampleBytes = 1L << 20 }), "Minimum valid sample cap.");
            Check(MainWindow.LimitTraceSamples(defaults, reserve + (768L << 20)) ==
                (defaults with { MaxSampleBytes = 768L << 20 }) &&
                MainWindow.LimitTraceSamples(defaults, reserve + (4L << 30)) == defaults,
                "Disk cap was not tightened or exceeded the host limit.");
        });

        test("Trace desktop / unrecognized folder with zero packages and helper-only folder with no scan candidate both open trace card cleanly", () =>
        {
            string work = NewDir("unknown");
            string settings = MakeSettings(work);
            string game = MakeUnknownGame("exeonly", exeOnly: true);
            var window = new MainWindow(false, settings) { CoTraceToolsDir = traceDir };
            try
            {
                window.Show();
                var scanJob = window.ScanFolderAsync(game);
                Pump(scanJob);
                var scan = scanJob.Result ?? throw new InvalidOperationException("Scan failed.");
                Check(scan.Candidates.Count == 1 && scan.Candidates[0].EngineId == "unknown" &&
                    scan.Candidates[0].Packages.Count == 0,
                    $"Unexpected scan result: count={scan.Candidates.Count} engine={scan.Candidates.FirstOrDefault()?.EngineId} pkgs={scan.Candidates.FirstOrDefault()?.Packages.Count} ex={scan.Candidates.FirstOrDefault()?.ResourceFileExamples.Count}");
                Pump(window.ShowCoExtractionAsync());
                CheckSimpleView(window);
                Check(window.CoTaskBegin.IsVisible && window.CoTaskBegin.IsEnabled &&
                    Equals(window.CoTaskBegin.Content, "加密沙箱共解"),
                    "Unfamiliar game folder did not expose sandbox entry.");
                Pump(window.PrepareCoTaskAsync());
                var task = window.CoTaskController ?? throw new InvalidOperationException(window.CoTaskNotice.Text);
                Check(window.CoTaskCard.IsVisible && task.Snapshot().State == CoTaskState.PendingDecision &&
                    !window.CoTaskApprove.IsEnabled,
                    "Trace card was not pending or enabled approval before opt-in.");
                var traceBox = TraceCheckBox(window);
                Check(traceBox.IsChecked == false &&
                    (traceBox.Content as TextBlock)?.Text.Contains("只读") == true &&
                    window.CoTaskNativeNotice.Text.Contains("只观察") &&
                    window.CoTaskNativeNotice.Text.Contains("推荐探测样本"),
                    "Trace opt-in checkbox or plain-language sample summary missing.");
                CheckSimpleView(window);
                Check(!window.CoTaskDiagnostics.IsExpanded && window.CoTaskApproveHint.Text.Contains("只读沙箱探测"),
                    "Pending hint did not guide user to trace opt-in.");
                Click(window.CoTaskDismiss);
                Check(task.Snapshot().State == CoTaskState.Rejected, "Dismiss did not reject pending trace task.");

                // Also verify the _candidate == null fallback when only a helper-named executable exists.
                string helperOnly = NewDir("helper-only");
                File.Copy(fixtureExe, Path.Combine(helperOnly, "config.exe"));
                File.WriteAllText(Path.Combine(helperOnly, "mode.txt"), "normal");
                var helperScan = window.ScanFolderAsync(helperOnly);
                Pump(helperScan);
                Check(helperScan.Result != null && helperScan.Result.Candidates.Count == 0 &&
                    helperScan.Result.TrialFolder == null,
                    "Expected zero candidates and null TrialFolder for helper-only directory.");
                Pump(window.ShowCoExtractionAsync());
                Check(window.CoTaskBegin.IsVisible && window.CoTaskBegin.IsEnabled,
                    "Null-candidate folder did not expose sandbox entry.");
                Pump(window.PrepareCoTaskAsync());
                var helperTask = window.CoTaskController ?? throw new InvalidOperationException(window.CoTaskNotice.Text);
                Check(window.CoTaskCard.IsVisible && TraceCheckBox(window).IsChecked == false &&
                    helperTask.Snapshot().Packages.Length == 0 &&
                    helperTask.Snapshot().State == CoTaskState.PendingDecision,
                    "Null-candidate folder failed to open zero-package trace card.");
                CheckSimpleView(window);
                Click(window.CoTaskDismiss);
            }
            finally { window.Close(); }
        });

        test("Trace desktop / installer folder and render-demo never expose sandbox entry", () =>
        {
            string work = NewDir("installer");
            string settings = MakeSettings(work);
            string setup = NewDir("setup");
            File.Copy(fixtureExe, Path.Combine(setup, "install.exe"));
            File.WriteAllBytes(Path.Combine(setup, "pack.dat"), payload);
            File.WriteAllBytes(Path.Combine(setup, "setup.dat"), payload);
            var window = new MainWindow(false, settings) { CoTraceToolsDir = traceDir };
            try
            {
                window.Show();
                var scan = window.ScanFolderAsync(setup);
                Pump(scan);
                Check(scan.Result?.FolderKind == "installer", "Fixture was not classified as installer.");
                Pump(window.ShowCoExtractionAsync());
                Check(!window.CoTaskBegin.IsVisible, "Installer folder exposed sandbox entry.");
            }
            finally { window.Close(); }

            var demo = new MainWindow(true, settings) { CoTraceToolsDir = traceDir };
            try
            {
                demo.Show();
                Pump(demo.ScanFolderAsync(MakeUnknownGame("demo-game")));
                Pump(demo.ShowCoExtractionAsync());
                Pump(demo.PrepareCoTaskAsync());
                Check(!demo.CoTaskBegin.IsVisible && !demo.CoTaskCard.IsVisible && demo.CurrentCoTaskBroker == null,
                    "Render-demo exposed sandbox entry or opened a broker.");
            }
            finally { demo.Close(); }
        });

        test("Trace desktop / toggle locks write modes, clears diagnostics, and fully restores on uncheck", () =>
        {
            string work = NewDir("toggle");
            string settings = MakeSettings(work);
            string game = MakeUnknownGame("toggle-game", includePaks: true);
            string project = NewDir("existing-project");
            DataJson.Save(Path.Combine(project, "bluebox.project.json"), new ProjectDocument
            {
                ProjectId = "trace-proj-1", Title = "陌生项目", Status = "已完成", SourceRoot = game,
                PackageCoverage = [new() { Source = "sample.pak", Format = "unknown" }]
            });
            File.WriteAllText(Path.Combine(project, "assets.jsonl"), "");

            var window = new MainWindow(false, settings) { CoTraceToolsDir = traceDir };
            try
            {
                window.Show();
                Pump(window.OpenProjectAsync(project));
                Pump(window.ShowCoExtractionAsync(preferProject: true));
                Pump(window.PrepareCoTaskAsync());
                Check(window.CoTaskCard.IsVisible && window.CoTaskPatch.IsEnabled && window.CoTaskStage.IsChecked == true,
                    "Project card did not initialize write controls.");

                // First opt into diagnostics + patch selection, then switch to trace and verify isolation.
                OpenDiagnostics(window);
                Toggle(window.CoTaskInspect, true);
                Check(window.CoTaskInspect.IsChecked == true && window.CoTaskApprove.IsEnabled, "Diagnostic selection failed.");
                window.CoTaskPatch.IsChecked = true;
                Check(!window.CoTaskInspect.IsEnabled && window.CoTaskInspect.IsChecked == false, "Patch did not clear diagnostics.");

                var traceBox = TraceCheckBox(window);
                Toggle(traceBox, true);
                Check(window.CoTaskStage.IsChecked == true && !window.CoTaskCreate.IsEnabled &&
                    !window.CoTaskPatch.IsEnabled && !window.CoTaskRegister.IsEnabled &&
                    !window.CoTaskDiagnostics.IsEnabled && !window.CoTaskInspect.IsEnabled &&
                    !window.CoTaskWriteResetNotice.IsVisible &&
                    window.CoTaskProfileNotice.IsVisible && window.CoTaskProfileOnce.IsVisible &&
                    !window.CoTaskApprove.IsEnabled && !window.CoTaskSelectAll.IsEnabled &&
                    window.CoTaskPackageCount.Text.Contains("已自动锁定") &&
                    window.CoTaskWriteHint.Text.Contains("不会创建或修改项目"),
                    "Enabling trace did not lock write modes, disable diagnostics, or require profile consent.");

                // Check profile consent -> approve becomes ready.
                Toggle(window.CoTaskProfileOnce, true);
                Check(window.CoTaskApprove.IsEnabled && window.CoTaskApproveHint.Text.Contains("只读沙箱探测") &&
                    window.CoTaskApproveHint.Text.Contains("最多 5 次") &&
                    window.CoTaskApproveHint.Text.Contains("限时 60 分钟"),
                    "Trace ready hint missing sample summary, default 60m duration, or 5 max attempts.");
                // Verify custom duration bounds (reject 0 and 301, accept custom 180)
                window.CoTaskDurationMinutes.Text = "301";
                Check(!window.CoTaskApprove.IsEnabled && window.CoTaskDurationHint.IsVisible,
                    "Duration > 300 minutes was not rejected.");
                window.CoTaskDurationMinutes.Text = "0";
                Check(!window.CoTaskApprove.IsEnabled && window.CoTaskDurationHint.IsVisible,
                    "Duration < 1 minute was not rejected.");
                window.CoTaskDurationMinutes.Text = "180";
                Check(window.CoTaskApprove.IsEnabled && !window.CoTaskDurationHint.IsVisible &&
                    window.CoTaskApproveHint.Text.Contains("限时 180 分钟"),
                    "Valid custom duration (180 minutes) was not accepted.");

                // Uncheck trace -> restores write mode (Patch), package list, diagnostics, and clears profile once.
                Toggle(traceBox, false);
                Check(window.CoTaskPatch.IsEnabled && window.CoTaskPatch.IsChecked == true &&
                    window.CoTaskSelectAll.IsEnabled && window.CoTaskDiagnostics.IsEnabled &&
                    !window.CoTaskWriteResetNotice.IsVisible && window.CoTaskProfileOnce.IsChecked == false &&
                    !window.CoTaskApprove.IsEnabled,
                    "Unchecking trace did not restore prior write policy and controls.");

                // Re-enable diagnostics then switch to trace -> diagnostics cleared so no mixed-tool submission,
                // and unchecking trace restores the saved diagnostic selection and expanded state.
                window.CoTaskStage.IsChecked = true;
                OpenDiagnostics(window);
                Toggle(window.CoTaskVerify, true);
                Toggle(traceBox, true);
                Check(window.CoTaskVerify.IsChecked == false && !window.CoTaskVerify.IsEnabled,
                    "Trace opt-in left diagnostic tool checked.");
                Toggle(traceBox, false);
                Check(window.CoTaskDiagnostics.IsExpanded && window.CoTaskVerify.IsChecked == true && window.CoTaskApprove.IsEnabled,
                    "Unchecking trace did not restore diagnostic selection and expanded state.");
                Toggle(traceBox, true);
                Check(window.CoTaskVerify.IsChecked == false && !window.CoTaskVerify.IsEnabled,
                    "Re-enabling trace left diagnostic tool checked.");
                Toggle(window.CoTaskProfileOnce, true);
                Click(window.CoTaskApprove);
                var snap = window.CoTaskController!.Snapshot();
                Check(snap is { State: CoTaskState.Active, EffectiveMode: "trace-only", CanCommit: false,
                    Policy: CoWritePolicy.StageOnly, RegisterOnSuccess: false, Tools: [CoTraceContract.Action],
                    Components: [CoTraceContract.Component], Packages: [] } &&
                    snap.SecondsLeft is > 10700 and <= 10800 &&
                    window.CoTaskCounts.Text.Contains("剩余探测次数 5/5") &&
                    !window.CoTaskCounts.Text.Contains("完成 0 步") && window.CoProfileGranted,
                    "Approved trace task had wrong mode, custom 180m duration, counts, tools, packages or consent.");
                Click(window.CoTaskStop);
                Pump(window.CoStageOperation);
                Check(window.CoTaskTechnicalReceipt.Text.Contains("TracePlan") &&
                    window.CoTaskTechnicalReceipt.Text.Contains("剩余探测次数 5/5") &&
                    !window.CoTaskTechnicalReceipt.Text.Contains("64 次") &&
                    window.CoStageUsage.Text == "只读探测临时环境已自动清理。",
                    "Stopped trace task lost TracePlan technical receipt or terminal cleanup text.");

                // On a trace-capable card, approving mock-only must NOT show trace cleanup text.
                Pump(window.PrepareCoTaskAsync());
                OpenDiagnostics(window);
                Toggle(window.CoTaskInspect, true);
                Click(window.CoTaskApprove);
                Click(window.CoTaskStop);
                Pump(window.CoStageOperation);
                Check(window.CoStageUsage.Text != "只读探测临时环境已自动清理。",
                    "Mock-only task on trace-capable card was misclassified as trace terminal stage.");
            }
            finally { window.Close(); }
        });

        test("Trace desktop / pre-approval sample tamper fails closed and revokes profile consent", () =>
        {
            string work = NewDir("tamper");
            string settings = MakeSettings(work);
            string game = MakeUnknownGame("tamper-game", includePaks: true);
            var window = new MainWindow(false, settings) { CoTraceToolsDir = traceDir };
            try
            {
                window.Show();
                Pump(window.ScanFolderAsync(game));
                Pump(window.ShowCoExtractionAsync());
                Pump(window.PrepareCoTaskAsync());
                Toggle(TraceCheckBox(window), true);
                Toggle(window.CoTaskProfileOnce, true);
                Check(window.CoTaskApprove.IsEnabled, "Trace task should be ready before tamper.");

                string sample = Path.Combine(game, "sample.pak");
                var mtime = File.GetLastWriteTimeUtc(sample);
                using (var s = File.OpenWrite(sample)) s.WriteByte(99);
                File.SetLastWriteTimeUtc(sample, mtime);
                Check(File.GetLastWriteTimeUtc(sample) == mtime, "Test setup failed to preserve mtime.");

                Click(window.CoTaskApprove);
                Check(window.CoTaskController!.Snapshot().State == CoTaskState.PendingDecision &&
                    !window.CoProfileGranted && window.CoTaskApproveHint.Text.Contains("未能确认只读沙箱探测授权"),
                    "Tampered sample was granted or leaked profile consent.");
                Click(window.CoTaskDismiss);
            }
            finally { window.Close(); }
        });

        test("Trace desktop / pairing prompt covers pending, authorized trace-only and revoked states", () =>
        {
            string work = NewDir("prompt");
            string settings = MakeSettings(work);
            string game = MakeUnknownGame("prompt-game", includePaks: true);
            var window = new MainWindow(false, settings) { CoTraceToolsDir = traceDir };
            string copied = "";
            window.WriteCoTaskClipboard = text => copied = text;
            try
            {
                window.Show();
                Pump(window.ScanFolderAsync(game));
                Pump(window.ShowCoExtractionAsync());
                Pump(window.PrepareCoTaskAsync());
                string code = window.CurrentCoTaskBroker!.PairingCode;

                // 1. Pending state: MUST NOT leak extract/ingest/register=true before user approval (P1-7).
                Click(window.CoTaskCopyPrompt);
                Check(copied.Contains(code) && copied.Contains("只读沙箱探测") &&
                    copied.Contains("bluebox_co_request") && copied.Contains("授权并开始共解") &&
                    !copied.Contains("bluebox_extract") && !copied.Contains("bluebox_ingest") &&
                    !copied.Contains("register=true"),
                    "Pending trace prompt mismatch or leaked premature write guidance.");

                // 2. Authorized trace-only state with follow-up full extraction enabled (default checked).
                Toggle(TraceCheckBox(window), true);
                Check(window.CoTaskTraceFollowUpPanel.Visibility == Visibility.Visible &&
                    window.CoTaskTraceFollowUpExtract.IsChecked == true,
                    "Trace follow-up checkbox should be visible and default-checked.");
                Toggle(window.CoTaskProfileOnce, true);
                Click(window.CoTaskApprove);
                var snap1 = window.CoTaskController!.Snapshot();
                Check(!snap1.CanCommit && snap1.Policy == CoWritePolicy.StageOnly && !snap1.RegisterOnSuccess &&
                    snap1.Packages.Length == 0 && snap1.AllowedPackageCount == 0 && snap1.EffectiveMode == "trace-only",
                    "Trace policy invariant violated when follow-up extraction checkbox is checked.");
                CheckSimpleView(window);
                Click(window.CoTaskCopyPrompt);
                Check(copied.Contains(code) && copied.Contains("只读沙箱探测") &&
                    copied.Contains("sandbox-io-trace") && copied.Contains("bluebox_co_result") &&
                    copied.Contains("canCommit=false") && copied.Contains("bluebox_co_finish") &&
                    copied.Contains("bluebox_local_engine_verify_oracle") &&
                    copied.Contains("bluebox_ingest") && copied.Contains("bluebox_extract") &&
                    copied.Contains("register=true") && copied.Contains(game) && !copied.Contains("混合分包"),
                    "Authorized trace-only prompt missing read-only guidance, verify_oracle, or follow-up extraction.");

                // 3. Revoked state
                Click(window.CoTaskRevokeProfile);
                Check(!window.CoProfileGranted && window.CoTaskNotice.Text.Contains("已撤销") &&
                    window.CoTaskPairingHint.Text.Contains("已停用"),
                    "Revoke did not update trace UI state.");
                Click(window.CoTaskCopyPrompt);
                Check(copied.Contains(code) && copied.Contains("已撤销") &&
                    copied.Contains("不得调用沙箱探测") && !copied.Contains("bluebox_co_invoke"),
                    "Revoked trace prompt still instructed AI to invoke trace.");
                CheckSimpleView(window);
                Click(window.CoTaskStop);

                // 4. Uncheck follow-up extraction -> prompt omits extract/ingest/register=true while keeping trace invariants.
                Pump(window.PrepareCoTaskAsync());
                Toggle(TraceCheckBox(window), true);
                Toggle(window.CoTaskTraceFollowUpExtract, false);
                Toggle(window.CoTaskProfileOnce, true);
                Click(window.CoTaskApprove);
                var snap2 = window.CoTaskController!.Snapshot();
                Check(!snap2.CanCommit && snap2.Policy == CoWritePolicy.StageOnly && !snap2.RegisterOnSuccess &&
                    snap2.AllowedPackageCount == 0 && snap2.EffectiveMode == "trace-only",
                    "Trace policy invariant violated when follow-up extraction is unchecked.");
                Click(window.CoTaskCopyPrompt);
                Check(copied.Contains("canCommit=false") && copied.Contains("bluebox_co_finish") &&
                    !copied.Contains("bluebox_extract") && !copied.Contains("bluebox_ingest") &&
                    !copied.Contains("register=true"),
                    "Unchecked follow-up trace prompt should not instruct AI to extract or register.");
                Click(window.CoTaskStop);
            }
            finally { window.Close(); }
        });

        test("Trace desktop / live x64 trace via NamedPipe renders plain Chinese summary, missing files, budget 4/5 and clean terminal stage", () =>
        {
            string work = NewDir("live");
            string settings = MakeSettings(work);
            string game = MakeUnknownGame("live-game", includePaks: true);
            var window = new MainWindow(false, settings) { CoTraceToolsDir = traceDir };
            try
            {
                window.Show();
                Pump(window.ScanFolderAsync(game));
                Pump(window.ShowCoExtractionAsync());
                Pump(window.PrepareCoTaskAsync());
                Toggle(TraceCheckBox(window), true);
                Toggle(window.CoTaskProfileOnce, true);
                Click(window.CoTaskApprove);

                string code = window.CurrentCoTaskBroker!.PairingCode;
                var client = new CoTaskClient(work);
                var paired = client.SendAsync(new("request"), code).WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
                Check(paired is { Ok: true, EffectiveMode: "trace-only", CanCommit: false } && paired.Task != null,
                    "CoTaskClient failed to pair with live trace desktop task.");
                string taskId = paired.Task!.TaskId;

                var invoked = client.SendAsync(new("invoke", taskId, "step1", ToolId: CoTraceContract.Action,
                    TraceTimeoutMs: 5000, TraceMaxEvents: 1024)).WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                Check(invoked is { Ok: true, Step.TraceReport: not null } &&
                    invoked.Step!.TraceReport!.MissingFiles.Any(m => m.RelativePath.Contains("missing_voice.pak", StringComparison.OrdinalIgnoreCase)) &&
                    invoked.Step.TraceReport.ArchiveReads.Any(a => a.Clusters.Length > 0),
                    "Live x64 trace did not return expected missing file and archive read clusters.");

                window.RenderCoTask();
                CheckSimpleView(window);
                Check(window.CoTaskCounts.Text.Contains("剩余探测次数 4/5") &&
                    !window.CoTaskCounts.Text.Contains("完成 ") &&
                    !window.CoTaskCounts.Text.Contains("63") && !window.CoTaskCounts.Text.Contains("缓存剩余"),
                    "Trace budget display showed wrong remaining count or leaked step/byte counters: " + window.CoTaskCounts.Text);

                window.CoTaskEventsExpander.IsExpanded = true;
                window.UpdateLayout();
                var rows = window.CoTaskEvents.ItemsSource as string[];
                Check(rows is { Length: 1 } &&
                    rows[0].Contains("沙箱只读探测") && rows[0].Contains("已完成") &&
                    rows[0].Contains("观测") && rows[0].Contains("提示缺少") &&
                    rows[0].Contains("missing_voice.pak") && !HasInternalLabels(rows[0]),
                    "Foreground trace step summary leaked jargon or missed missing-file hint: " + (rows?.FirstOrDefault() ?? "<null>"));

                // Verify dirty missing-file name sanitization directly.
                var dirty = new CoTraceReport("timeout", 1200, new("game.exe", "0123456789ab", "x64", null),
                    [], [new("sub/pkg99.dat", 2, "0xC0000034"), new("dir/sandbox-io-trace.bin", 1, "0xC0000034")],
                    [], new("0xC0000005", 10, 0, 0, 0), []);
                string sanitized = MainWindow.DescribeTraceReport(dirty);
                Check(!HasInternalLabels(sanitized) && sanitized.Contains("未知文件") &&
                    sanitized.Contains("异常退出") && sanitized.Contains("达到观察时限自动停止"),
                    "Dirty trace report leaked internal label or missed plain-Chinese status: " + sanitized);

                // Verify technical details hold full TracePlan & TraceReport metrics.
                string receipt = window.CoTaskTechnicalReceipt.Text;
                Check(receipt.Contains("TracePlan") && receipt.Contains("TraceReport") &&
                    receipt.Contains("stopReason=") && receipt.Contains("剩余探测次数 4/5"),
                    "Technical receipt missing TracePlan/TraceReport metrics.");

                // Finish cleanly and verify terminal stage message + disabled clear button.
                var finished = client.SendAsync(new("finish", taskId)).WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
                Check(finished is { Ok: true, Task.State: CoTaskState.Completed, EffectiveMode: "trace-only", CanCommit: false },
                    "Trace task did not finish cleanly.");
                window.RenderCoTask();
                Pump(window.CoStageOperation);
                Check(window.CoTaskNotice.Text.Contains("只读沙箱探测已结束") &&
                    window.CoStageUsage.Text == "只读探测临时环境已自动清理。" &&
                    !window.CoStageClear.IsEnabled && !window.CoRecoverCurrent.IsVisible &&
                    !window.CoProfileGranted,
                    "Terminal trace stage UI mismatch: " + window.CoStageUsage.Text);
                window.CoTaskEventsExpander.IsExpanded = false;
                CheckSimpleView(window);
            }
            finally { window.Close(); }
        });

        test("Trace desktop / protected HxV4 without built-in bootstrap prioritizes sandbox trace primary action", () =>
        {
            string work = NewDir("protected-priority");
            string settings = MakeSettings(work);
            string game = Directory.CreateDirectory(Path.Combine(work, "protected-game")).FullName;
            Task067Xp3ModernTests.WriteInventoryHx(game);
            File.Copy(fixtureExe, Path.Combine(game, "Game.exe"));
            var window = new MainWindow(false, settings) { CoTraceToolsDir = traceDir };
            try
            {
                window.Show();
                Pump(window.ScanFolderAsync(game));
                Pump(window.ShowCoExtractionAsync());
                CheckSimpleView(window);
                var primary = window.FindResource("Primary");
                Check(window.CoTaskBegin.IsVisible && window.CoTaskBegin.IsEnabled &&
                    Equals(window.CoTaskBegin.Content, "启动只读沙箱探测") &&
                    ReferenceEquals(window.CoTaskBegin.Style, primary) &&
                    !ReferenceEquals(window.CoExtractCopyBrief.Style, primary) &&
                    ReferenceEquals(window.CoLaunchActions.Children[0], window.CoTaskBegin) &&
                    window.CoRouteHint.Text.Contains("优先启动只读沙箱探测") &&
                    window.CoExtractTechnicalTarget.Text.Contains("trace-probe-available"),
                    "Protected HxV4 with co-trace available did not prioritize sandbox trace.");
                Pump(window.PrepareCoTaskAsync());
                Check(window.CoTaskCard.IsVisible && TraceCheckBox(window) != null,
                    "Preparing sandbox trace task on protected HxV4 failed.");
                Click(window.CoTaskDismiss);
            }
            finally { window.Close(); }
        });

        test("Trace desktop / missing co-trace directory degrades gracefully without breaking rehearsal", () =>
        {
            string work = NewDir("missing-tools");
            string settings = MakeSettings(work);
            string game = MakeUnknownGame("fallback-game", includePaks: true);
            var window = new MainWindow(false, settings) { CoTraceToolsDir = Path.Combine(work, "no-such-co-trace") };
            try
            {
                window.Show();
                Pump(window.ScanFolderAsync(game));
                Pump(window.ShowCoExtractionAsync());
                Pump(window.PrepareCoTaskAsync());
                Check(window.CoTaskCard.IsVisible && window.CoTaskComponents.Children.Count == 0 &&
                    window.CoTaskTechnicalText.Text.Contains("探测程序不可用"),
                    "Missing co-trace should hide trace checkbox and record diagnostic in technical details.");
                CheckSimpleView(window);
                OpenDiagnostics(window);
                Toggle(window.CoTaskInspect, true);
                Check(window.CoTaskApprove.IsEnabled, "Missing co-trace broke mock diagnostics.");
                Click(window.CoTaskApprove);
                Check(window.CoTaskController!.Snapshot().EffectiveMode == "simulation-only", "Fallback mock task failed.");
                Click(window.CoTaskStop);
            }
            finally { window.Close(); }
        });

        test("Trace desktop / zero leftover processes, AppContainer profiles or leases", () =>
        {
            string[] names = ["BlueBox.CoTrace.x86", "BlueBox.CoTrace.x64", "CoTraceFixture.x86", "CoTraceFixture.x64"];
            int live = names.Sum(n => Process.GetProcessesByName(n).Length);
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppContainer\Mappings");
            int mappings = key == null ? 0 : key.GetSubKeyNames().Count(sub =>
            {
                using var child = key.OpenSubKey(sub);
                string? moniker = child?.GetValue("Moniker") as string;
                return moniker != null && moniker.StartsWith("BlueBox.CoTrace.", StringComparison.OrdinalIgnoreCase);
            });
            string packagesRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
            int packages = Directory.Exists(packagesRoot)
                ? Directory.GetDirectories(packagesRoot, "BlueBox.CoTrace.*").Length : 0;
            int leases = Directory.GetFiles(root, "*.lease", SearchOption.AllDirectories).Length;
            Check(live == 0 && mappings == 0 && packages == 0 && leases == 0,
                $"Trace desktop leftovers: live={live}, mappings={mappings}, packages={packages}, leases={leases}");
        });
    }
}

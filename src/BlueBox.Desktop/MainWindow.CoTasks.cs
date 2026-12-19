using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BlueBox.Core;

namespace BlueBox.Desktop;

public partial class MainWindow
{
    // This target is frozen by the user's gesture, independently of workbench navigation
    // and the cancellable diagnostic refresh. Never rebind a live grant to a new selection.
    private sealed record CoTaskTargetInfo(string Title, string Source, string[] Candidates, int Entrance,
        string ProjectId, string ProjectRoot, string Output, string OutputBase, bool CanPatch, bool CheckHx = false);

    private sealed class CoPackageChoice(string id, string label, bool hxEligible, long sourceBytes)
    {
        public string Id { get; } = id;
        public string Label { get; } = label;
        public bool HxEligible { get; } = hxEligible;
        public long SourceBytes { get; } = sourceBytes;
        public bool CanSelect { get; set; } = true;
        public bool Selected { get; set; } = true;
    }

    private static readonly CoTaskBudget DesktopCoBudget = new(TimeSpan.FromMinutes(30), 64, 64 * 1024 * 1024, 256, 2);
    private string? _coLockedScan;
    // For display only. The immutable binding and package hashes govern authorization.
    private string? CoScanIdentity()
    {
        if (_lastScan == null) return null;
        var game = _candidate;
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            _lastScan.FilesVisited, engine = game?.EngineId, local = game?.LocalEngineId, kind = game?.EntryKind, exe = game?.RecommendedExe,
            entrance = game == null ? -1 : _lastScan.Candidates.IndexOf(game),
            sources = game?.Packages.Order(StringComparer.OrdinalIgnoreCase),
            coverage = game?.PackageCoverage.OrderBy(p => p.Source, StringComparer.OrdinalIgnoreCase)
                .Select(p => new { p.Source, p.ReaderKey, p.Format, p.DirectoryReadable, p.DirectoryEntries, p.ContentEntries })
        });
    }

    private readonly DispatcherTimer _coTaskTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private CancellationTokenSource? _coTaskPreparation;
    private CoTaskBinding? _coBinding;
    private CoWorkerHost? _coWorker;
    private int _coSelectedHxIndex = -1;
    private bool _coProfileSetting;
    private bool _coProfileSaveFailed;
    internal bool CoProfileGranted => _coWorker?.ProfileConsentGranted == true;
    private CoPackageChoice[] _coPackageChoices = [];
    private string? _currentCoCall;
    private string? _lastCoCard;
    private bool _coRegistrationRefreshed;
    private bool _coRegistrationDeclined;
    private bool _coHostClosed;
    internal CoTaskBroker? CurrentCoTaskBroker { get; private set; }
    internal CoTaskPolicy? CoTaskController { get; private set; }
    internal int CoTaskCardDisplayCount { get; private set; }
    internal int CoUserDecisionCount { get; private set; }
    internal int CoExtraConsentPromptCount { get; private set; }

    private CoTaskTargetInfo SelectedCoTaskTarget()
    {
        if (_activeCoTargetKind == CoTargetKind.Project &&
            _activeCoProjectDocument is { } project && _activeCoProjectRoot is { } projectRoot)
        {
            var files = project.PackageCoverage.Where(p => !p.Temporary && p.SourceRole != "peripheral")
                .Select(p => p.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (project.CoExtraction?.NativeBaseline is { } baseline)
                files.UnionWith(baseline.Packages.Where(p => p.Role != "peripheral").Select(p => p.Source));
            if (_session is { } open && RecentProject.SameRoot(open.Root, projectRoot) &&
                open.Document.ProjectId == project.ProjectId)
                foreach (var asset in open.Assets)
                    if (asset.SourceBinding?.Source is { } relative && relative.EndsWith(".xp3", StringComparison.OrdinalIgnoreCase))
                        files.Add(relative);
            files.RemoveWhere(string.IsNullOrWhiteSpace);
            bool checkHx = !project.Imported && (string.Equals(project.Engine, "Kirikiri", StringComparison.OrdinalIgnoreCase) ||
                files.Any(f => f.EndsWith(".xp3", StringComparison.OrdinalIgnoreCase)));
            return new(project.Title, project.SourceRoot, [.. files], 0, project.ProjectId, projectRoot, "",
                _settings.OutputBase, !project.Imported, checkHx);
        }
        if (_activeCoTargetKind != CoTargetKind.Scan || _lastScan == null || _candidate is not { } game)
            throw new InvalidOperationException("请先选择游戏文件夹或打开有封包来源的项目。");
        if (_localEngineScanStale)
            throw new InvalidOperationException("本机引擎已变化，请重新扫描后再准备任务。");

        var candidates = new ScanSourceOverview(game).Rows.Where(p => !p.Temporary && p.SourceRole != "peripheral")
            .Select(p => p.Source).ToList();
        if (candidates.Count == 0)
            candidates.AddRange(game.Packages.Select(path => Path.GetRelativePath(game.Root, path)));
        if (candidates.Count == 0)
            candidates.AddRange(game.ResourceFileExamples);
        return new(game.Title, game.Root, candidates.ToArray(), Math.Max(0, _lastScan.Candidates.IndexOf(game)),
            Guid.NewGuid().ToString("N"), "", _plannedOutput, _settings.OutputBase, false, AgentWorkspaceBrief.NeedsKirikiriEdition(game));
    }

    private static (CoTaskBinding Binding, CoTaskPolicy Policy, CoWorkerHost Worker) PrepareCoPolicy(
        CoTaskTargetInfo target, string stateRoot, string settingsPath, CancellationToken token)
    {
        var round = BlindRoundPaths.Current;
        round?.VerifyBinding();
        if (!Path.IsPathFullyQualified(target.Source) || target.Source.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidOperationException("缺少本机游戏来源，请从原游戏文件夹重新扫描。");
        string source = Path.GetFullPath(target.Source);
        round?.CheckInput(source);
        string taskFolder = Path.Combine(round?.Staging ?? Path.Combine(stateRoot, "Data"), "co-tasks");
        string stage = Path.Combine(taskFolder, Guid.NewGuid().ToString("N"));
        round?.CheckOutput(stage, round.Staging);
        CoWorkerStep.RecoverTasks(taskFolder);
        bool existing = target.ProjectRoot.Length > 0;
        if (existing) round?.CheckOutput(target.ProjectRoot, round.Projects);
        string output = target.Output;
        if (output.Length == 0 && Path.IsPathFullyQualified(target.OutputBase) &&
            !target.OutputBase.StartsWith(@"\\", StringComparison.Ordinal) && !RecentProject.SameRoot(target.OutputBase, source) &&
            !SafeFiles.Within(target.OutputBase, source))
            output = ProjectOutput.Plan(new GameCandidate { Root = source, Title = target.Title }, target.OutputBase);
        if (output.Length != 0)
        {
            round?.CheckOutput(output, round.Projects);
            if (File.Exists(output) || Directory.Exists(output) || SafeFiles.Within(output, source) ||
                existing && (SafeFiles.Within(output, target.ProjectRoot) || SafeFiles.Within(target.ProjectRoot, output)))
                output = "";
        }

        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string relative in target.Candidates)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)) continue;
            string file = SafeFiles.Child(source, relative);
            round?.CheckInput(file);
            if (!File.Exists(file)) continue;
            // Older projects can retain a PE companion as an XP3 in their frozen coverage.
            // Recheck it before preparing any task, even when native tools are unavailable.
            if (existing && file.EndsWith(".xp3", StringComparison.OrdinalIgnoreCase) &&
                KirikiriEditionInventory.IsXp3Program(AgentPaths.Input(file, directory: false))) continue;
            unique.Add(file);
        }
        // An ingested project may know only the packages from its first batch. List same-edition
        // supplements separately on the card. They must be selected by the user before dispatch.
        KirikiriEditionReport? edition = null;
        if (existing && target.CheckHx)
        {
            edition = KirikiriEditionInventory.Inspect(source, token: token);
            if (edition.RecommendedRoute is "co-extract-candidate" or "incomplete-or-ambiguous" &&
                ScanInventory.Same(edition.ResolvedRoot, source))
                foreach (var package in edition.Packages)
                {
                    if (CoHxPlan.Unreadable(package)) continue;
                    string file = AgentPaths.SourceMember(source, package.RelativePath, false);
                    round?.CheckInput(file);
                    unique.Add(file);
                }
        }
        if (unique.Count == 0)
            throw new InvalidOperationException("没有可核对的本机封包。请检查游戏目录，或使用常规工具。");
        var packages = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in unique.Order(StringComparer.OrdinalIgnoreCase))
            packages.Add("pkg" + (packages.Count + 1), path);

        var runtime = ExtractionSource.CurrentRuntime;
        if (runtime.CoreSha256 == null || runtime.EntrySha256 == null)
            throw new InvalidOperationException("当前程序的版本无法核实，请重新启动蓝匣。");
        string build = $"{runtime.CoreVersion}/{runtime.CoreSha256}/{runtime.EntrySha256}";
        var worker = new CoWorkerHost(Path.Combine(AppContext.BaseDirectory, "tools", "co-worker"), stage);
        if (worker.AvailabilityError == null) build += "/" + worker.WorkerSha256;
        string[] tools = worker.AvailabilityError == null
            ? ["mock-inspect", "mock-verify", "echo"] : ["mock-inspect", "mock-verify"];
        var binding = new CoTaskBinding(existing ? "project" : "scan", target.ProjectId, target.ProjectRoot,
            output, source, target.Entrance, build, round?.RoundId ?? "", stage, packages,
            tools, DesktopCoBudget);
        if (target.CheckHx && worker.AvailabilityError == null)
        {
            var report = edition ?? KirikiriEditionInventory.Inspect(source, token: token);
            binding = CoHxPlan.Prepare(binding, report, token, out string? failure);
            if (binding.HxPlan != null)
            {
                void Register(ProjectSession session)
                {
                    string path = AgentPaths.Output(settingsPath, false);
                    round?.CheckOutput(path, round.State);
                    AgentPaths.KeepDisjoint(source, path);
                    AgentPaths.KeepDisjoint(stage, path);
                    AgentPaths.KeepDisjoint(session.Root, path);
                    new UserSettingsStore(path).Register(session);
                }
                binding = binding with
                {
                    Budget = DesktopCoBudget with { MaxBytes = CoTaskPolicy.DefaultNativeBytes, MaxFiles = 100_000 },
                    CheckpointRoot = round == null ? stateRoot : null,
                    CommitBridge = new CoTaskCommitBridge(stateRoot, Register)
                };
            }
            worker.HxPreparationFailure = binding.HxPlan == null ? failure : null;
        }
        bool ValidContext()
        {
            if (BlindRoundPaths.Current != round) return false;
            round?.VerifyBinding();
            return !existing || DataJson.Load<ProjectDocument>(Path.Combine(target.ProjectRoot, "bluebox.project.json"))
                .ProjectId == target.ProjectId;
        }
        static (long Bytes, DateTime WriteTime) Stamp(string path)
        {
            var info = new FileInfo(path);
            return (info.Length, info.LastWriteTimeUtc);
        }
        var core = Stamp(runtime.CorePath);
        var entry = Stamp(runtime.EntryPath);
        bool ValidHost() => ValidContext() && SafeFiles.HashFile(runtime.CorePath) == runtime.CoreSha256 &&
                            SafeFiles.HashFile(runtime.EntryPath) == runtime.EntrySha256;
        // Full content checks guard every invocation. Poll metadata while the task is idle.
        bool MonitorHost() => ValidContext() &&
            ((Stamp(runtime.CorePath) == core && Stamp(runtime.EntryPath) == entry) || ValidHost());
        if (!ValidHost()) throw new InvalidOperationException("项目或程序版本已变化，请重新打开。");
        return (binding, new CoTaskPolicy(binding, worker, stillValid: ValidHost, preparationToken: token, monitorValid: MonitorHost), worker);
    }

    private async void BeginCoTask(object sender, RoutedEventArgs e) => await PrepareCoTaskAsync();
    private void AbortCoTaskPreparation(object sender, RoutedEventArgs e) => _coTaskPreparation?.Cancel();

    internal async Task PrepareCoTaskAsync()
    {
        if (_renderMode || _coHostClosed || !CanStartAction || _coTaskPreparation != null || _clearingCoStage ||
            CurrentPage != WorkspacePage.CoExtract || CoExtractWorkbench.Visibility != Visibility.Visible ||
            CoTaskController is { HasActiveWriter: true } || CoTaskController?.Snapshot().State is CoTaskState.PendingDecision or CoTaskState.Active or CoTaskState.Finalizing)
            return;

        using var preparation = new CancellationTokenSource();
        _coTaskPreparation = preparation;
        UpdateCoLaunchOptions();
        CoTaskAbortPreparation.Visibility = Visibility.Visible;
        CoTaskNotice.Text = "正在检查游戏文件和可用的处理方式…";
        try
        {
            var target = SelectedCoTaskTarget();
            ReleaseCoTask();
            var (binding, policy, worker) = await Task.Run(
                () => PrepareCoPolicy(target, _stateRoot, _settingsPath, preparation.Token), preparation.Token);
            if (preparation.IsCancellationRequested || _coHostClosed)
            {
                worker.Dispose();
                policy.Dispose();
                CoTaskNotice.Text = "已取消准备。";
                return;
            }
            AttachCoTaskCard(target.Title, target.Candidates, target.CanPatch, binding, policy, worker);
        }
        catch (OperationCanceledException) when (preparation.IsCancellationRequested)
        {
            CoTaskNotice.Text = "已取消准备。";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or System.Text.Json.JsonException or NotSupportedException
                or System.ComponentModel.Win32Exception or System.Security.Cryptography.CryptographicException)
        {
            ReleaseCoTask();
            CoTaskNotice.Text = error switch
            {
                InvalidOperationException when _activeCoTargetKind == CoTargetKind.None => "请先选择游戏文件夹，或打开资源库里的项目。",
                UnauthorizedAccessException => "无法读取游戏文件，请检查文件夹权限后重试。",
                _ => "暂时无法准备共解。请确认游戏文件可读，重新扫描后再试，或展开技术详情查看原因。"
            };
            CoTaskTechnicalPanel.Visibility = Visibility.Visible;
            CoTaskTechnicalText.Text = $"准备失败 · {error.GetType().Name} · {error.Message}";
        }
        finally
        {
            _coTaskPreparation = null;
            CoTaskAbortPreparation.Visibility = Visibility.Collapsed;
            UpdateCoLaunchOptions();
        }
    }

    internal void AttachCoTaskCard(string title, string[] candidates, bool canPatch,
        CoTaskBinding binding, CoTaskPolicy policy, CoWorkerHost preparedWorker)
    {
        if (_renderMode || _coHostClosed || CoTaskController != null || policy.Snapshot().State != CoTaskState.PendingDecision)
            throw new InvalidOperationException("当前无法接入新的共解任务。");
        _coWorker = preparedWorker;
        CoTaskController = policy;
        _coBinding = binding;
        bool sameScan = binding.TargetKind == "scan" && RecentProject.SameRoot(binding.SourceRoot, ActiveScanRoot());
        _coLockedScan = sameScan ? CoScanIdentity() : null;
        CurrentCoTaskBroker = new CoTaskBroker(_stateRoot, policy);
        policy.TrackDesktop(_stateRoot);
        _coRegistrationDeclined = false;
        CoTaskTechDetails.IsExpanded = CoTaskPackagesExpander.IsExpanded = CoTaskEventsExpander.IsExpanded = false;
        CoTaskTechnicalPanel.Visibility = CoTaskDiagnostics.Visibility = Visibility.Visible;
        CoTaskDiagnostics.IsEnabled = true;
        CoTaskTechnicalReceipt.Text = "";
        string name = CoDisplayName(title);
        string folder = CoDisplayName(binding.SourceRoot, "游戏文件夹");
        string origin = binding.TargetKind == "project" ? "已打开的项目" : "游戏文件夹";
        CoTaskTarget.Text = $"当前任务仍锁定为：{origin} · {name}{(folder == name ? "" : " · " + folder)}（与上方浏览目标不同）";
        CoTaskLocation.Text = $"已锁定目标　{title}（{binding.TargetKind}）\n游戏目录（只读）　{binding.SourceRoot}" +
            $"\n任务专属临时缓存　{binding.StagingRoot}" +
            (binding.ProjectRoot.Length == 0 ? "" : $"\n当前项目　{binding.ProjectRoot}") +
            (binding.PlannedOutputRoot.Length == 0 ? "" : $"\n新建项目位置　{binding.PlannedOutputRoot}") +
            (binding.BlindRoundId.Length == 0 ? "" : $"\n盲测轮次　{binding.BlindRoundId}");
        _coBudgetUserOverride = false;
        SetCoBudgetIndex(0);
        var known = candidates.Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var applicable = binding.HxPlan?.Packages.ToHashSet(StringComparer.Ordinal);
        // A single edition may contain both encrypted and ordinary readable packages.
        // Keep unique filenames short, but disambiguate identical names before the user grants access.
        var names = binding.Packages.ToDictionary(p => p.Key, p => CoDisplayName(Path.GetFileName(p.Value), "游戏封包"));
        var duplicates = names.Values.GroupBy(n => n, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _coPackageChoices = binding.Packages.Select((p, index) =>
        {
            string relative = Path.GetRelativePath(binding.SourceRoot, p.Value);
            bool extra = binding.TargetKind == "project" && !known.Contains(relative.Replace('\\', '/'));
            string label = names[p.Key];
            if (duplicates.Contains(label))
            {
                string parent = Path.GetDirectoryName(relative) ?? "";
                label += " · " + (parent.Length == 0 ? "游戏根目录" : CoDisplayName(parent, $"列表第 {index + 1} 项"));
            }
            bool eligible = applicable?.Contains(p.Key) == true;
            if (extra) label += " · 同版补充";
            if (applicable != null && !eligible)
                label += Path.GetExtension(relative).Equals(".exe", StringComparison.OrdinalIgnoreCase) ? " · 无需解密" : " · 不适用";
            return new CoPackageChoice(p.Key, label, eligible, CoPackageBytes(policy, p.Key)) { Selected = !extra };
        }).ToArray();
        _coRegistrationRefreshed = false;
        CoTaskPackages.ItemsSource = _coPackageChoices;
        CoTaskDiagnostics.IsExpanded = false;
        CoTaskInspect.IsChecked = CoTaskVerify.IsChecked = false;
        CoTaskEcho.IsChecked = CoTaskProfileOnce.IsChecked = false;
        RefreshCoProfileSetting();
        if (_coWorker is { AvailabilityError: null } worker)
        {
            CoTaskEcho.ToolTip = $"仅回显数字，不加载游戏组件。\n隔离模式　{CoWorkerSandbox.IsolationMode}（x86 AppContainer + Job Object）\n辅助程序 SHA-256 {worker.WorkerSha256}";
        }
        else CoTaskEcho.ToolTip = $"辅助程序不可用（{_coWorker?.AvailabilityError}）。可继续使用模拟工具。";
        CoTaskNative.IsExpanded = true;
        CoTaskNativeNotice.Text = _coWorker?.HxPreparationFailure != null
            ? "未找到适用于本次任务的沙箱解密组件。请复制常规共解指令让 AI 排查，或展开技术详情查看原因。"
            : "当前目标没有可用的沙箱解密方式。可复制常规共解指令，或展开技术详情测试连接。";
        var sources = binding.HxPlanCandidates;
        bool multiple = binding.HxPlan != null && sources.Length > 1;
        CoTaskHxSourcePanel.Visibility = multiple ? Visibility.Visible : Visibility.Collapsed;
        CoTaskHxSource.IsEnabled = multiple;
        CoTaskHxSource.ItemsSource = sources.Select((source, index) =>
        {
            // A sidecar is a selection hint, not a verified publisher signature.
            string file = CoDisplayName(Path.GetFileName(source.Path), $"主程序 {index + 1}");
            return file + (source.HasSignature ? " · 带签名文件" : " · 无签名文件");
        }).ToArray();
        _coSelectedHxIndex = sources.Length > 0 ? 0 : -1;
        CoTaskHxSource.SelectedIndex = _coSelectedHxIndex;
        CoTaskTechnicalText.Text = DescribeCoBinding(binding, preparedWorker);
        if (binding.HxPlan != null)
        {
            CoTaskNativeNotice.Text = "仅在受限隔离环境中读取，不能联网，不会修改原游戏文件夹。";
            if (binding.HxSkippedPackages.Length > 0)
                CoTaskNativeNotice.Text += $"\n已自动跳过 {binding.HxSkippedPackages.Length} 个损坏或非标准封包，不影响其余封包授权。";
            var option = new CheckBox
            {
                Tag = CoHxPlan.Component, IsChecked = false,
                Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "允许在隔离沙箱中解密并提取该游戏的加密封包" }
            };
            option.Checked += ChangeCoNativeSelection;
            option.Unchecked += ChangeCoNativeSelection;
            CoTaskComponents.Children.Add(option);
        }
        CoTaskCreate.IsEnabled = binding.PlannedOutputRoot.Length > 0;
        CoTaskPatch.IsEnabled = canPatch;
        CoTaskStage.IsChecked = true;
        CoTaskRegister.IsChecked = false;
        CoTaskWriteResetNotice.Visibility = Visibility.Collapsed;
        UpdateCoSelection();
        CoTaskCardDisplayCount++;
        if (_lastCoCard == CoTaskController!.TaskId) CoExtraConsentPromptCount++;
        _lastCoCard = CoTaskController.TaskId;
        CoTaskIdentity.Visibility = CoTaskCard.Visibility = Visibility.Visible;
        CoExtractWorkbench.ScrollToTop();
        _coTaskTimer.Tick += RefreshCoTask;
        _coTaskTimer.Start();
        UpdateCoLaunchOptions();
        RenderCoTask();
    }

    private void CoHxSourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_coBinding is not { } binding || _coWorker is not { } worker) return;
        int index = CoTaskHxSource.SelectedIndex;
        if (index == _coSelectedHxIndex) return;
        if (CoTaskController?.Snapshot().State != CoTaskState.PendingDecision)
        {
            CoTaskHxSource.SelectedIndex = _coSelectedHxIndex;
            return;
        }
        _coSelectedHxIndex = index >= 0 && index < binding.HxPlanCandidates.Length ? index : -1;
        CoTaskTechnicalText.Text = _coSelectedHxIndex < 0 ? "请先选择解密主程序来源。" :
            DescribeCoBinding(binding, worker, binding.HxPlanCandidates[_coSelectedHxIndex]);
        UpdateCoSelection();
    }

    private static string DescribeCoBinding(CoTaskBinding binding, CoWorkerHost worker, CoHxCandidate? source = null)
    {
        var text = new System.Text.StringBuilder()
            .AppendLine("可用工具（须经本次授权）　" + string.Join(" · ", binding.Tools))
            .AppendLine("隔离模式　" + CoWorkerSandbox.IsolationMode + " · x86 AppContainer + Job Object")
            .AppendLine("每步仅临时注册独立容器，结束后删除。辅助进程不能联网、启动子进程或修改游戏目录。")
            .AppendLine(worker.AvailabilityError == null ? $"辅助程序 SHA-256　{worker.WorkerSha256}" :
                $"辅助程序不可用　{worker.AvailabilityError}");
        if (worker.HxPreparationFailure is { } failure) text.AppendLine($"静态核对未通过　{failure}");
        foreach (string warning in binding.HxWarnings) text.AppendLine($"静态核对提示　{warning}");
        foreach (string file in binding.HxSkippedPackages) text.AppendLine($"跳过异常封包　{file}");
        if ((source?.Plan ?? binding.HxPlan) is { } plan)
        {
            var limit = CoWorkerHost.DeriveLimits;
            text.AppendLine("Hxv4 · 在隔离进程中按需加载内嵌 bootstrap.dll，优先复用本任务配置。")
                .AppendLine($"{CoHxPlan.Component}　{source?.Path ?? binding.Components[CoHxPlan.Component]}")
                .AppendLine($"程序 SHA-256　{plan.SourceSha256}")
                .AppendLine($"内嵌组件 SHA-256　{plan.BootstrapSha256}")
                .AppendLine($"适用封包　{string.Join("、", plan.Packages)}")
                .AppendLine($"派生上限　{limit.TimeoutMs / 1000} 秒 · 内存 {limit.MemoryBytes >> 20} MiB · " +
                    $"输出 {limit.OutputBytes >> 20} MiB / {limit.OutputFiles} 个文件 · 磁盘保留 {limit.FreeDiskFloor >> 20} MiB")
                .AppendLine("正式写入时宿主收尾独立计时，开始后不再接受新工具调用。");
        }
        int order = 0;
        foreach (var (id, file) in binding.Packages) text.AppendLine($"第 {++order} 项　{id}　{file}");
        return text.ToString().TrimEnd();
    }

    private void ChangeCoNativeSelection(object sender, RoutedEventArgs e)
    {
        // Narrow only. A previous exclusion must survive both directions of the switch.
        bool native = CoHxSelected;
        foreach (var item in _coPackageChoices)
        {
            item.CanSelect = !native || item.HxEligible;
            if (!item.CanSelect) item.Selected = false;
        }
        CoTaskPackages.Items.Refresh();
        // A one-off profile choice for the echo diagnostic must not authorize a native component.
        CoTaskProfileOnce.IsChecked = false;
        if (!native)
        {
            CoTaskStage.IsChecked = true;
            CoTaskRegister.IsChecked = false;
        }
        else if (_coBinding?.CommitBridge != null && CoTaskStage.IsChecked == true)
        {
            if (CoTaskCreate.IsEnabled) CoTaskCreate.IsChecked = true;
            else if (CoTaskPatch.IsEnabled) CoTaskPatch.IsChecked = true;
        }
        CoTaskWriteResetNotice.Visibility = native ? Visibility.Collapsed : Visibility.Visible;
        UpdateCoSelection(chooseBudget: true);
    }

    private void SelectAllCoPackages(object sender, RoutedEventArgs e)
    {
        foreach (var item in _coPackageChoices) item.Selected = item.CanSelect && CoTaskSelectAll.IsChecked == true;
        CoTaskPackages.Items.Refresh();
        UpdateCoSelection(chooseBudget: true);
    }

    private void ShowCoPermissions(object sender, RoutedEventArgs e)
    {
        if (CanStartAction) Navigate(WorkspacePage.CoPermissions);
    }

    private void RefreshCoProfileSetting()
    {
        AllowCoWorkerProfiles.IsEnabled = !_renderMode;
        if (_coProfileSaveFailed) return;
        bool saved = false;
        try
        {
            saved = !_renderMode && _settingsStore.Read().AllowCoWorkerAppContainerProfile;
            CoProfileSettingsStatus.Text = saved ? "已记住授权。仍需逐个任务选择隔离动作并批准。" : "未记住授权。";
        }
        catch (Exception error) when (IsSettingsError(error))
        {
            CoProfileSettingsStatus.Text = "无法读取设置，已停用记住的授权。";
        }
        AllowCoWorkerProfiles.IsChecked = saved;
        if (_coProfileSetting && !saved) RevokeActiveCoProfile();
        if (_coProfileSetting != saved) CoTaskProfileOnce.IsChecked = false;
        _coProfileSetting = saved;
        if (CoTaskController?.Snapshot().State == CoTaskState.PendingDecision) UpdateCoSelection();
    }

    private void ChangeCoProfileSetting(object sender, RoutedEventArgs e)
    {
        if (_renderMode || _coHostClosed) return;
        bool allow = AllowCoWorkerProfiles.IsChecked == true;
        // Withdraw the live grant even if the settings file is temporarily unwritable.
        if (!allow) RevokeActiveCoProfile();
        _coProfileSaveFailed = !TryUpdateSettings(() => _settingsStore.SetCoWorkerAppContainerProfile(allow));
        _coProfileSetting = !_coProfileSaveFailed && allow;
        if (_coProfileSaveFailed)
        {
            AllowCoWorkerProfiles.IsChecked = !allow;
            CoProfileSettingsStatus.Text = allow ? "无法保存授权，可改用本次任务授权。"
                : "本次隔离权限已撤销，但未能保存关闭设置。请重试，否则重启后仍可能生效。";
        }
        else CoProfileSettingsStatus.Text = allow ? "已记住授权。不会为运行中的任务增加权限。" : "已关闭，当前任务的隔离权限已撤销。";
        CoTaskProfileOnce.IsChecked = false;
        if (CoTaskController?.Snapshot().State == CoTaskState.PendingDecision) UpdateCoSelection();
    }

    private void RevokeCoProfile(object sender, RoutedEventArgs e) => RevokeActiveCoProfile();

    private void RevokeActiveCoProfile()
    {
        if (!CoProfileGranted) return;
        _coWorker!.SetProfileConsent(false);
        RenderCoTask();
    }

    private bool CoEchoSelected => CoTaskEcho.IsEnabled && CoTaskEcho.IsChecked == true;
    private bool CoHxSelected => _coBinding?.HxPlan != null &&
        CoTaskComponents.Children.OfType<CheckBox>().Any(c => c.Tag is CoHxPlan.Component && c.IsChecked == true);
    private bool CoProfileApproved => _coProfileSetting || CoTaskProfileOnce.IsChecked == true;

    private void CoPackageClicked(object sender, RoutedEventArgs e) =>
        UpdateCoSelection(chooseBudget: sender is CheckBox { DataContext: CoPackageChoice });

    private long _nextCoVolumeCheck;
    private bool _coBudgetUserOverride;
    private bool _coBudgetAutoChanging;
    internal Func<CoTaskPolicy, string, long> CoPackageBytes { get; set; } = (policy, id) => policy.PackageBytes(id);
    internal Func<string, long> CoVolumeFreeBytes { get; set; } = volume => new DriveInfo(volume).AvailableFreeSpace;

    private long? SelectedCoBudget => CoHxSelected && _coBinding?.Budget.MaxBytes == CoTaskPolicy.DefaultNativeBytes
        ? CoTaskByteBudget.SelectedIndex switch
        {
            0 => CoTaskPolicy.DefaultNativeBytes,
            1 => CoTaskPolicy.MediumNativeBytes,
            2 => CoTaskPolicy.LargeNativeBytes,
            _ => null
        } : null;

    private void SetCoBudgetIndex(int index)
    {
        if (CoTaskByteBudget.SelectedIndex == index) return;
        _coBudgetAutoChanging = true;
        try { CoTaskByteBudget.SelectedIndex = index; }
        finally { _coBudgetAutoChanging = false; }
    }

    private void CoBudgetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_coBudgetAutoChanging || CoTaskController?.Snapshot().State != CoTaskState.PendingDecision) return;
        _coBudgetUserOverride = CoTaskByteBudget.IsEnabled;
        UpdateCoSelection();
    }

    private void UpdateCoBudget(bool chooseBudget)
    {
        if (_coBinding == null) return;
        var budget = _coBinding.Budget;
        bool tiers = _coBinding.HxPlan != null && budget.MaxBytes == CoTaskPolicy.DefaultNativeBytes;
        CoTaskBudgetPanel.Visibility = tiers ? Visibility.Visible : Visibility.Collapsed;
        CoTaskByteBudget.IsEnabled = tiers && CoHxSelected;
        CoTaskBudgetHint.Visibility = CoTaskByteBudget.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        if (!CoTaskByteBudget.IsEnabled)
        {
            _coBudgetUserOverride = false;
            SetCoBudgetIndex(0);
        }
        if (tiers) RefreshCoVolumes(chooseBudget);
        long bytes = SelectedCoBudget ?? budget.MaxBytes;
        CoTaskLimits.Text = $"工具授权 {CoDuration((int)budget.Duration.TotalSeconds)} · {budget.MaxAttempts} 次尝试 · " +
            $"{StageSize(bytes)} · {budget.MaxFiles:N0} 个文件 · 并发 {budget.MaxConcurrency}";
        if (_coWorker is { AvailabilityError: null } worker)
        {
            var limit = worker.Limits;
            CoTaskLimits.Text += $"\n回显单步上限　{limit.TimeoutMs / 1000} 秒 · 内存 {limit.MemoryBytes >> 20} MiB · " +
                $"输出 {limit.OutputBytes >> 20} MiB / {limit.OutputFiles} 个文件 · 磁盘保留 {limit.FreeDiskFloor >> 20} MiB";
        }
    }

    private void RefreshCoVolumes(bool chooseBudget = false)
    {
        if (_coBinding == null) return;
        _nextCoVolumeCheck = Environment.TickCount64 + 5000;
        string stage = Path.GetPathRoot(_coBinding.StagingRoot) ?? "";
        string output = CoTaskCreate.IsChecked == true ? _coBinding.PlannedOutputRoot
            : CoTaskPatch.IsChecked == true ? _coBinding.ProjectRoot : "";
        string target = Path.GetPathRoot(output) ?? "";
        bool shared = string.Equals(stage, target, StringComparison.OrdinalIgnoreCase);
        long? Free(string volume)
        {
            try { return CoVolumeFreeBytes(volume); }
            catch (Exception error) when (CoStageStorage.Expected(error)) { return null; }
        }

        long? free = Free(stage);
        long selectedBytes = _coPackageChoices.Where(p => p.Selected).Sum(p => p.SourceBytes);
        long recommended = selectedBytes <= (4L << 30) ? CoTaskPolicy.DefaultNativeBytes
            : selectedBytes <= (10L << 30) ? CoTaskPolicy.MediumNativeBytes : CoTaskPolicy.LargeNativeBytes;
        // Allow headroom for the saved project on a shared drive, estimated from source sizes.
        bool Fits(long tier) => free - tier - (4L << 30) >= (shared ? selectedBytes : 0);
        if (CoTaskByteBudget.IsEnabled)
        {
            // Only changes to scope or destination may preselect a new limit. Timer ticks and
            // the final approval refresh must never increase the limit the user just saw.
            if (chooseBudget && !_coBudgetUserOverride)
            {
                SetCoBudgetIndex(!Fits(recommended) ? 0 : recommended switch
                {
                    CoTaskPolicy.LargeNativeBytes => 2,
                    CoTaskPolicy.MediumNativeBytes => 1,
                    _ => 0
                });
            }
            CoTaskBudgetHint.Text = $"所选封包共 {StageSize(selectedBytes)}，建议选 {recommended >> 30} GiB" +
                (recommended == CoTaskPolicy.DefaultNativeBytes
                    ? "，可按磁盘余量调整。"
                    : "，减少中途暂停。选 16 GiB 时可先提取剧本、语音和原件，剩余差分 CG 可在建库后离线续合。");
        }
        long bytes = SelectedCoBudget ?? _coBinding.Budget.MaxBytes;
        bool warning = false;
        string Describe(string label, string volume, long? available)
        {
            if (available == null)
            {
                warning = true;
                return $"无法确定{label}的可用空间，请检查磁盘";
            }
            bool low = available < bytes;
            warning |= low;
            return $"{label} {volume.TrimEnd('\\')} 可用 {StageSize(available.Value)}" +
                (low ? "，低于所选上限，请先腾出空间" : "");
        }
        string note = Describe(shared ? "缓存与项目所在盘" : "缓存盘", stage, free);
        if (!warning && CoTaskByteBudget.IsEnabled && !Fits(Math.Max(bytes, recommended)))
        {
            note += !Fits(bytes) ? "，按所选上限可能不足以预留 4 GiB" : "，预留 4 GiB 后不足以使用推荐档位";
            warning = true;
        }
        CoTaskVolumeHint.Text = note +
            (!shared && target.Length > 0 ? " · " + Describe("项目所在盘", target, Free(target)) : "") +
            (output.Length > 0 && shared ? "。保存项目还需额外空间。" : "");
        if (warning) CoTaskVolumeHint.Foreground = Brushes.Firebrick;
        else CoTaskVolumeHint.ClearValue(TextBlock.ForegroundProperty);
        CoTaskVolumeHint.FontWeight = warning ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void UpdateCoSelection(bool chooseBudget = false)
    {
        UpdateCoWriteMode();
        UpdateCoBudget(chooseBudget);
        int selected = _coPackageChoices.Count(c => c.Selected);
        bool native = CoHxSelected;
        int selectable = _coPackageChoices.Count(c => c.CanSelect);
        CoTaskSelectAll.Content = native ? "全选可处理的封包" : "全选";
        CoTaskSelectAll.IsChecked = selectable > 0 && selected == selectable;
        int excluded = _coPackageChoices.Length - selectable;
        CoTaskPackageCount.Text = $"已选 {selected}/{selectable} 个{(native ? "可处理的封包" : "封包")}" +
            (excluded > 0 ? $"（已自动跳过 {excluded} 个不适用的文件）" : "");
        bool sandbox = CoEchoSelected || native;
        if (!sandbox || _coProfileSetting) CoTaskProfileOnce.IsChecked = false;
        CoTaskProfileNotice.Visibility = sandbox ? Visibility.Visible : Visibility.Collapsed;
        CoTaskProfileOnce.Visibility = !_coProfileSetting ? Visibility.Visible : Visibility.Collapsed;
        CoTaskProfileMissingHint.Visibility = sandbox && !CoProfileApproved && !_coProfileSetting ? Visibility.Visible : Visibility.Collapsed;
        CoTaskProfileSaved.Visibility = _coProfileSetting ? Visibility.Visible : Visibility.Collapsed;
        var missing = new List<string>();
        if (native && _coBinding is { HxPlanCandidates.Length: > 0 } binding &&
            (_coSelectedHxIndex < 0 || _coSelectedHxIndex >= binding.HxPlanCandidates.Length))
            missing.Add("选择解密主程序来源");
        if (CoTaskByteBudget.IsEnabled && SelectedCoBudget == null) missing.Add("选择临时空间上限");
        int invalid = native ? _coPackageChoices.Count(p => p.Selected && !p.HxEligible) : 0;
        if (selected == invalid) missing.Add("在处理范围内勾选至少一个可处理的封包");
        if (invalid > 0) missing.Add($"取消勾选 {invalid} 个不适用的文件");
        if (CoTaskStage.IsChecked != true && !native)
            missing.Add(_coBinding?.HxPlan == null
                ? "切回「仅暂存测试」进行连接测试，常规共解可直接复制指令"
                : "先勾选解密授权，或切回「仅暂存测试」");
        else if (CoTaskStage.IsChecked != true && (_coBinding?.CommitBridge == null ||
            !(CoTaskCreate.IsChecked == true && CoTaskCreate.IsEnabled || CoTaskPatch.IsChecked == true && CoTaskPatch.IsEnabled)))
            missing.Add("切回「仅暂存测试」，当前任务无法按所选方式保存");
        else if (!native && !CoEchoSelected && CoTaskInspect.IsChecked != true && CoTaskVerify.IsChecked != true)
            missing.Add(_coBinding?.HxPlan != null
                ? "勾选解密授权，或在技术详情里选择连接测试"
                : "在技术详情里选择连接测试，常规共解可直接复制指令");
        if (sandbox && !CoProfileApproved) missing.Add("勾选「仅本次任务允许开启隔离沙箱」");
        CoTaskApprove.IsEnabled = missing.Count == 0;
        if (missing.Count > 0)
        {
            CoTaskApproveHint.Text = "请" + string.Join("，并", missing) + "。";
            return;
        }
        string output = native ? "仅暂存测试，不建库" : "仅测试连接，不提取或写入项目";
        if (CoTaskStage.IsChecked != true)
        {
            string action = CoTaskCreate.IsChecked == true ? "自动新建项目" : "补充到当前项目";
            output = action + (CoTaskRegister.IsChecked == true ? "并加入资源库" : "（不加入资源库）");
        }
        CoTaskApproveHint.Text = $"已就绪 · 已选 {selected} 个{(native ? "可处理的封包" : "封包")} · {output}" +
            (SelectedCoBudget is long approved ? $" · 缓存上限 {approved >> 30} GiB" : "");
    }

    private void ChangeCoWriteMode(object sender, RoutedEventArgs e)
    {
        if (_coBinding == null) return;
        // Only an explicit click changes the preference. Clearing a disabled checkbox is not an opt-out.
        if (sender == CoTaskRegister && CoTaskRegister.IsEnabled)
            _coRegistrationDeclined = CoTaskRegister.IsChecked != true;
        CoTaskWriteResetNotice.Visibility = Visibility.Collapsed;
        UpdateCoSelection(chooseBudget: sender != CoTaskRegister);
    }

    private void UpdateCoWriteMode()
    {
        if (_coBinding == null) return;
        bool stageOnly = CoTaskStage.IsChecked == true;
        bool native = CoHxSelected;
        bool diagnostics = stageOnly && !native;
        if (!diagnostics)
        {
            CoTaskInspect.IsChecked = CoTaskVerify.IsChecked = CoTaskEcho.IsChecked = false;
            CoTaskDiagnostics.IsExpanded = false;
        }
        CoTaskInspect.IsEnabled = diagnostics && _coBinding.Tools.Contains("mock-inspect");
        CoTaskVerify.IsEnabled = diagnostics && _coBinding.Tools.Contains("mock-verify");
        CoTaskEcho.IsEnabled = diagnostics && _coBinding.Tools.Contains("echo") && _coWorker is { AvailabilityError: null };
        bool real = native && _coBinding.CommitBridge != null;
        bool canRegister = !stageOnly && real && _canRegisterCoProject;
        if (!canRegister) CoTaskRegister.IsChecked = false;
        else if (!CoTaskRegister.IsEnabled) CoTaskRegister.IsChecked = !_coRegistrationDeclined;
        CoTaskRegister.IsEnabled = canRegister;
        string action = CoTaskCreate.IsChecked == true ? "完成后新建项目" : "补充到当前项目，保留原件和编辑，写入前备份";
        CoTaskWriteHint.Text = stageOnly ? "只保留临时文件，不创建或修改项目，也不加入资源库。"
            : real ? action + (CoTaskRegister.IsChecked == true ? "，并加入资源库。" : "，不加入资源库。")
            : native || _coBinding.HxPlan == null ? "本次无法保存项目，请切回仅暂存测试。"
            : action + "。需要先勾选解密授权。";
    }

    private void DecideCoTask(object sender, RoutedEventArgs e)
    {
        if (CoTaskController is not { } task || task.Snapshot().State != CoTaskState.PendingDecision) return;
        bool approve = sender == CoTaskApprove;
        if (approve)
        {
            UpdateCoSelection();
            if (!CoTaskApprove.IsEnabled) return;
        }
        var tools = new List<string>();
        if (CoTaskInspect.IsChecked == true) tools.Add("mock-inspect");
        if (CoTaskVerify.IsChecked == true) tools.Add("mock-verify");
        bool echo = CoEchoSelected || CoHxSelected;
        if (approve && echo)
        {
            if (_coProfileSetting) RefreshCoProfileSetting();
            if (!CoProfileApproved || _coWorker == null) return;
            if (CoEchoSelected) tools.Add("echo");
            if (CoHxSelected) tools.AddRange([CoHxPlan.Action, CoHxPlan.Extract, CoHxPlan.Compose, CoHxPlan.Audit, CoHxPlan.Pipeline]);
        }
        string[] packages = _coPackageChoices.Where(p => p.Selected).Select(p => p.Id).ToArray();
        string[] components = CoTaskComponents.Children.OfType<CheckBox>()
            .Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToArray();
        CoWritePolicy strategy = CoTaskCreate.IsEnabled && CoTaskCreate.IsChecked == true ? CoWritePolicy.CreateProject :
            CoTaskPatch.IsEnabled && CoTaskPatch.IsChecked == true ? CoWritePolicy.PatchProject : CoWritePolicy.StageOnly;
        if (approve && echo) _coWorker!.SetProfileConsent(true);
        int? candidateIndex = approve && CoHxSelected && _coBinding is { HxPlanCandidates.Length: > 0 }
            ? _coSelectedHxIndex : null;
        if (!task.Decide(approve, packages, tools.ToArray(), strategy,
                CoTaskRegister.IsEnabled && CoTaskRegister.IsChecked == true, components, SelectedCoBudget, candidateIndex))
        {
            RevokeActiveCoProfile();
            // The periodic status refresh replaces CoTaskNotice. Keep the reason next to
            // the approve button until the user edits the selection or retries.
            CoTaskApproveHint.Text = CoTaskNotice.Text = candidateIndex != null
                ? "未能确认授权。请检查所选主程序和封包范围。若文件已变化，请重新扫描后再授权。"
                : "请重新检查安全授权、保存方式和封包范围。";
            return;
        }
        CoTaskProfileOnce.IsChecked = false;
        CoUserDecisionCount++;
        RenderCoTask();
    }

    private void StopCoTask(object sender, RoutedEventArgs e)
    {
        CoTaskController?.Stop();
        RenderCoTask();
    }

    private void CancelCoTaskStep(object sender, RoutedEventArgs e)
    {
        if (_currentCoCall != null) CoTaskController?.CancelStep(_currentCoCall);
        RenderCoTask();
    }

    internal Action<string> WriteCoTaskClipboard { get; set; } = Clipboard.SetText;

    private static bool CoClipboardUnavailable(Exception error) =>
        error is System.Runtime.InteropServices.ExternalException or InvalidOperationException
            or System.Security.SecurityException or UnauthorizedAccessException or ThreadStateException or ArgumentException;

    private string CoPairingPrompt(string code, CoTaskSnapshot now)
    {
        bool pending = now.State == CoTaskState.PendingDecision;
        const string pair = "请先调用 bluebox_co_request(pairingCode=...) 配对。";
        string instruction;
        if (pending)
            instruction = pair + "待我在蓝匣桌面端点击「授权并开始共解」后再继续执行。";
        else if (now.EffectiveMode == "simulation-only")
            instruction = "已完成授权。" + pair + "本次仅测试连接，不得提取或保存项目。";
        else if (!CoProfileGranted)
            instruction = pair + "本次隔离权限已撤销。请核对任务状态，不得调用沙箱解密或提取，也不得改用其他工具绕过限制。仅可继续其余仍获授权的操作。";
        else
            instruction = "我已在蓝匣桌面端完成授权。" + pair +
                (now.Policy == CoWritePolicy.StageOnly ? "仅暂存，不写入项目。" : "请按授权的保存方式整理成果。") +
                "\n- 已获得本次隔离沙箱授权。请先核对授权范围，只在已授权的封包、预算和保存方式内，自主判断并自由尝试最合适的方案。" +
                "可结合蓝匣常规 MCP / CLI 工具，按包选择常规直解、沙箱解密或混合分包处理。遇到个别异常包不要中断整作，请继续处理其余已授权封包，如实汇总成功、跳过和失败的结果。";
        return $"请使用蓝匣（BlueBox）为我{(pending ? "连接" : "继续")}这次加密沙箱共解任务。\n" +
            $"- 配对码：{code}（敏感凭据，请勿在回复、日志或文档中复述）\n" +
            $"- 如尚未了解蓝匣流程，请先阅读：{SkillFile}\n- {instruction}";
    }

    private void CopyCoTaskCode(object sender, RoutedEventArgs e)
    {
        // Pairing or expiry may precede the next UI timer tick. Never build a prompt for hidden credentials.
        RenderCoTask();
        if (CoTaskPairing.Visibility != Visibility.Visible || CoTaskController?.Snapshot() is not { } now ||
            now.State is not (CoTaskState.Active or CoTaskState.PendingDecision) ||
            CurrentCoTaskBroker is not { IsPaired: false } broker ||
            CoTaskCode.Text is not { Length: 32 } code || code != broker.PairingCode) return;
        try
        {
            bool prompt = sender == CoTaskCopyPrompt;
            WriteCoTaskClipboard(prompt ? CoPairingPrompt(code, now) : code);
            CoTaskCopyStatus.Text = prompt ? "已复制发给 AI 的启动指令" : "已复制";
        }
        catch (Exception error) when (CoClipboardUnavailable(error))
        {
            CoTaskCode.Focus();
            CoTaskCode.SelectAll();
            CoTaskCopyStatus.Text = "剪贴板不可用，请手动复制配对码。";
        }
    }

    private void SetCoTaskCode(string code)
    {
        if (CoTaskCode.Text != code)
        {
            CoTaskCode.Text = code;
            CoTaskCopyStatus.Text = "";
        }
        CoTaskCopyPrompt.IsEnabled = CoTaskCopyCode.IsEnabled = code.Length == 32;
    }

    private void RefreshCoTask(object? sender, EventArgs e) => RenderCoTask();

    private static string CoDuration(int seconds) => $"{seconds / 60} 分 {seconds % 60:00} 秒";

    internal static string DescribeCoTaskBudget(CoTaskSnapshot now)
    {
        string summary = "";
        if (now.State is CoTaskState.Active or CoTaskState.Finalizing)
            summary = now.HostSecondsLeft is { } seconds
                ? $" · 保存剩余时间 {CoDuration(seconds)}"
                : $" · 剩余时间 {CoDuration(now.SecondsLeft)} · 缓存剩余 {StageSize(now.BytesLeft)}";
        if (now.Policy != CoWritePolicy.StageOnly && now.Tools.Contains(CoHxPlan.Extract))
        {
            summary += now.PublicationState switch
            {
                "registered" => "\n项目已保存并加入资源库",
                "published-pending-registration" => "\n项目已保存，待加入资源库",
                "published" => "\n项目已保存",
                "unpublished" => "\n项目尚未保存",
                _ => "\n项目是否已保存还需确认"
            };
            if (now.HxCommit is { } receipt)
                summary += $" · 已安全过滤可执行文件 {receipt.SkippedExecutableAssets:N0} 项";
        }
        return summary;
    }

    private static bool PartialStep(CoStepSnapshot step) => step.State == CoStepState.Completed &&
        (step.Reason == "partial" || step.HxPipeline?.Status == "partial" || step.HxCompose?.Status == "partial" ||
            step.HxExtract?.Status == "partial");

    internal static string CoStepLabel(CoStepSnapshot step) => step.State switch
    {
        CoStepState.Queued => "排队",
        CoStepState.Running => "运行中",
        CoStepState.Verifying => "验收中",
        CoStepState.Completed when PartialStep(step) => "局部待核",
        CoStepState.Completed => "已完成",
        CoStepState.Skipped => "已跳过",
        CoStepState.Cancelled => "已取消",
        _ => "失败"
    };

    private static string CoCommitStage(string stage) => stage switch
    {
        "preflight" => "检查保存条件",
        CoHxPlan.Audit => "核对剧本与语音",
        "audio-verify" => "核验音轨",
        "disk-check" => "检查磁盘空间",
        "bundle-prepare" => "准备清单",
        "ingest-copy" => "写入资源",
        "media-probe" => "媒体探测",
        "cg-catalog" => "检查待合成的 CG",
        "dialogue-bind" => "绑定台词与语音",
        "tlg-preview" => "生成图片预览",
        "stand-recipes" => "核对立绘表与图层",
        "intake-verify" => "核对入库内容",
        "witness-verify" => "核对剧本来源",
        "dialogue-write" => "写入台词",
        "index-save" => "保存项目索引",
        "organize" => "整理项目",
        "organize-text" => "生成文本视图",
        "organize-manifest" => "写入整理清单",
        "intake-report" => "写入入库报告",
        "path-relocate" => "更新项目路径",
        "final-dialogue-write" => "保存最终台词",
        "final-index-save" => "保存最终索引",
        "atomic-publish" => "保存项目",
        "reopen-verify" => "检查项目能否打开",
        "register" => "加入资源库",
        _ => "核对暂存成果"
    };

    private static string CoLastProgress(CoStepProgress progress) => progress.LastProgressAtUtc is { } timestamp
        ? progress.LastEffectiveProgressAtUtc is { } effective
            ? $" · 进展更新于 {effective.ToLocalTime():HH:mm:ss} · 心跳 {timestamp.ToLocalTime():HH:mm:ss}"
            : $" · 更新于 {timestamp.ToLocalTime():HH:mm:ss}" : "";

    internal static string DescribeFinalizingProgress(CoStepProgress progress)
    {
        string state = $"正在整理并保存项目 · {CoCommitStage(progress.Stage)}";
        if (progress.Stage is CoHxPlan.Audit or "audio-verify")
            return state + $" · {progress.CompletedItems:N0}/{progress.TotalItems:N0}" + CoLastProgress(progress);
        if (progress.StageTotalItems is int total)
            return state + (total > 0 ? $" · 已处理 {progress.StageCompletedItems:N0}/{total:N0} 项" : "") +
                $" · 已写入 {progress.NewlyProduced:N0} 项资源 · {StageSize(progress.WrittenBytes)}" + CoLastProgress(progress);
        return state + (progress.TotalItems > 0 ? $" · 已写入 {progress.CompletedItems:N0}/{progress.TotalItems:N0} 项" : "") +
            $" · {StageSize(progress.WrittenBytes)}" + CoLastProgress(progress);
    }

    internal static string DescribeCoFailure(CoTaskSnapshot now)
    {
        if (now.State == CoTaskState.Finalizing || now.HxCommit is not { FailedStage: not "none" } receipt)
            return "";
        string cause = receipt.ErrorCategory switch
        {
            "disk-space-low" => "磁盘空间不足。请先腾出空间。" +
                string.Join("", receipt.Volumes.Where(v => v.ShortfallBytes > 0).Select(v =>
                {
                    string location = v.Role switch { "project" => "项目盘", "prepare" => "缓存盘", _ => "缓存和项目所在盘" };
                    return $"{location}还差 {StageSize(v.ShortfallBytes)}。";
                })),
            "registration-busy" => "资源库正忙，请稍后重试加入。",
            "path-locked" => "文件被占用，请关闭使用它的程序后重试。",
            "access-denied" => "没有写入权限，请检查文件夹权限。",
            "verification-failed" => "内容核对未通过，请检查来源和文件是否完整。",
            "timeout" => "操作超时，请核对已保存的内容。",
            "cancelled" => "操作已取消，请检查已保留的成果。",
            "io-error" => "文件读写失败，请检查磁盘连接和可用空间。",
            _ => "请展开技术详情查看原因。"
        };
        return $"{CoCommitStage(receipt.FailedStage)}未完成。{cause}\n" +
            $"已核对原件 {receipt.VerifiedMembers:N0} 个 · 成图 {receipt.VerifiedImages:N0} 张 · 剧本 {receipt.VerifiedScripts:N0} 份\n" +
            (receipt.Written ? "项目已保存，请勿重复建库。" : "项目尚未保存，请勿清理临时缓存。");
    }

    private static string DescribeCoFailureDetails(CoTaskSnapshot now)
    {
        if (now.HxCommit is not { FailedStage: not "none" } receipt) return "";
        string counts = $"已验原件 {receipt.VerifiedMembers:N0} 个 · 成图 {receipt.VerifiedImages:N0} 张 · 剧本 {receipt.VerifiedScripts:N0} 份";
        string space = receipt.Volumes.Length == 0 ? "尚无磁盘预检数据。" :
            string.Join("\n", receipt.Volumes.Select(v =>
            {
                string volume = v.Role switch { "prepare" => "暂存卷", "project" => "项目卷", _ => "暂存与项目卷" };
                string gap = v.ShortfallBytes > 0 ? StageSize(v.ShortfallBytes) : "0";
                return $"{volume}可用 {StageSize(v.VolumeFreeBytes)} · 预估峰值 {StageSize(v.EstimatedPeakBytes)} · 缺口 {gap}";
            }));
        return $"{CoCommitStage(receipt.FailedStage)}失败（{receipt.FailedStage} / {receipt.ErrorCategory} / {receipt.RetryClass}）\n{counts}\n{space}" +
            (receipt.Written ? "\n项目已保存，请勿重复建库。" : "\n唯一未建库成果请勿按缓存清理。");
    }

    internal static string DescribeLiveProgress(CoStepSnapshot step, string? action = null)
    {
        if (step.Progress is not { } progress) return "";
        if (step.State == CoStepState.Queued)
            return progress.QueuePosition is > 0 ? $" · 队列第 {progress.QueuePosition} 位" : "";
        if (step.State is not (CoStepState.Running or CoStepState.Verifying)) return "";
        string stage = progress.Stage switch
        {
            CoHxPlan.Extract => "提取封包",
            "voice-lookup" => "定向查找语音",
            "script-lookup" => "查找剧本",
            "audio-verify" => "核验音轨",
            CoHxPlan.Compose => "差分合成",
            CoHxPlan.Audit => "核对剧本与语音",
            _ => ""
        };
        string items = progress.TotalItems > 0
            ? $" {progress.CompletedItems:N0}/{progress.TotalItems:N0}" : "";
        if (progress.Stage == CoHxPlan.Compose && progress.TotalItems > 0)
            items += $" · 新增 {progress.NewlyProduced:N0} 张 · 复用 {progress.ReusedItems:N0} 张 · 已写入 {StageSize(progress.WrittenBytes)}";
        return (stage.Length > 0 && stage != action ? $" · {stage}" : "") + items +
            (progress.PackageIndex > 0 && progress.PackageCount > 0 ? $" · 第 {progress.PackageIndex}/{progress.PackageCount} 包" : "") +
            (progress.ProcessedMembers > 0 ? $" · 本包已处理 {progress.ProcessedMembers:N0} 项" : "") + CoLastProgress(progress);
    }

    internal Task CoTaskOpenOperation { get; private set; } = Task.CompletedTask;
    internal Func<bool>? ConfirmCoDraftDiscard { get; set; }

    private void OpenCoTaskProject(object sender, RoutedEventArgs e)
    {
        if (!CanChangeProject || !CoTaskOpenOperation.IsCompleted || _coTaskPreparation != null ||
            CoTaskController is not { } task || _coBinding is not { } binding) return;
        var now = task.Snapshot();
        if (now.State is CoTaskState.PendingDecision or CoTaskState.Active or CoTaskState.Finalizing ||
            task.HasActiveWriter || now.HxCommit is not { Written: true, ProjectId.Length: > 0 } receipt) return;

        // The receipt is host-issued. Never resolve this action from the selected game, a title or a recent list entry.
        string root = now.Policy == CoWritePolicy.PatchProject ? binding.ProjectRoot : binding.PlannedOutputRoot;
        if (!Directory.Exists(root) || !File.Exists(Path.Combine(root, "bluebox.project.json")))
        {
            CoTaskNotice.Text = "找不到本次共解的项目目录或索引。请检查磁盘位置，或在资源库中重新定位。";
            return;
        }
        try
        {
            var round = BlindRoundPaths.Current;
            if ((round?.RoundId ?? "") != binding.BlindRoundId) throw new InvalidDataException("盲测轮次已变更。");
            round?.VerifyBinding();
            round?.CheckOutput(root, round.Projects);
        }
        catch (Exception error) when (CoStageStorage.Expected(error))
        {
            CoTaskNotice.Text = "无法确认项目所属的盲测轮次，请在原轮次中打开。";
            return;
        }
        bool hasDraft = _portraitNameEdited || _portraitStack.Count > 0 || _auxCheckedLines.Count > 0 ||
            _session != null && (ComposeNameBox.Text != "立绘组合_1" || OffsetXBox.Text != "0" || OffsetYBox.Text != "0" ||
                BaseLayerBox.SelectedIndex > 0 || OverlayLayerBox.SelectedIndex is 0 or > 1);
        if (hasDraft && !(ConfirmCoDraftDiscard?.Invoke() ??
            (MessageBox.Show(this, "打开项目将清除当前立绘编辑或批量翻译勾选。要放弃这些修改并继续吗？",
                "打开此项目", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)))
            return;
        CoTaskOpenOperation = OpenProjectAsync(root, new RecentProject { Root = root, ProjectId = receipt.ProjectId },
            fromCoTask: true);
    }

    internal void RenderCoTask()
    {
        if (CoTaskController is not { } task || CurrentCoTaskBroker is not { } broker || _coBinding == null) return;
        CoTaskSnapshot now = task.Snapshot();
        bool settling = task.HasActiveWriter;
        bool pending = now.State == CoTaskState.PendingDecision;
        bool active = now.State is CoTaskState.Active or CoTaskState.Finalizing;
        bool retryRegistration = now.HxCommit?.Status == "registration-pending";
        bool real = now.Tools.Contains(CoHxPlan.Extract) && _coBinding.CommitBridge != null;
        bool paired = broker.IsPaired;
        bool showCode = !paired && now.State is CoTaskState.PendingDecision or CoTaskState.Active;
        if (showCode && !pending && CoTaskCard.Visibility == Visibility.Visible) CoExtractWorkbench.ScrollToTop();
        CoTaskPairing.Visibility = showCode ? Visibility.Visible : Visibility.Collapsed;
        CoTaskPairingStep.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        CoTaskPairingHint.Text = pending
            ? "请先点击下方「授权并开始共解」，再复制发给 AI（也可先发给 AI 连接，等授权后自动继续）。"
            : now.EffectiveMode == "simulation-only"
                ? "已授权连接测试！复制下方启动指令发给 AI 即可开始。"
                : "已授权！复制下方启动指令发给 AI 即可开始。";
        CoTaskCopyPrompt.Content = pending ? "复制启动指令（待授权）" : "复制发给 AI（含启动引导）";
        if (pending) CoTaskCopyPrompt.ClearValue(StyleProperty);
        else CoTaskCopyPrompt.Style = (Style)FindResource("Primary");
        SetCoTaskCode(showCode ? broker.PairingCode : "");
        CoTaskNotice.Text = now.State switch
        {
            CoTaskState.PendingDecision when paired => "已配对，请核对游戏和保存方式，点击「授权并开始共解」后 AI 才会开始。",
            CoTaskState.PendingDecision => "请核对下方授权与保存方式，点击「授权并开始共解」后把配对指令发给 AI。",
            CoTaskState.Active when showCode => "已授权！现在复制下方启动指令发给 AI 即可开始。" +
                (now.EffectiveMode == "simulation-only" ? "本次仅测试连接，不提取或写入项目。" : ""),
            CoTaskState.Active when retryRegistration => "项目已经保存。请让当前 AI 重试加入资源库，无需再建项目。",
            CoTaskState.Active when now.HxCommit?.Status == "reopen-failed" =>
                "项目已经保存。请让当前 AI 重新检查能否打开项目，无需再建项目。",
            CoTaskState.Active when now.HostSecondsLeft != null => "请先检查下面的保存进度和提示，再让当前 AI 继续。",
            CoTaskState.Active when now.EffectiveMode == "simulation-only" =>
                "已配对。本次仅测试连接，不提取或写入项目。",
            CoTaskState.Active => "已配对，切换页面不影响共解。",
            CoTaskState.Finalizing => retryRegistration ? "正在重试加入资源库。" : "正在核对成果，完成后可以在这里查看结果。",
            CoTaskState.Completed when now.HxCommit is { Written: true } =>
                now.Policy == CoWritePolicy.PatchProject ? "项目已补充，请重新打开查看最新内容。" : "可以打开项目查看结果了。",
            CoTaskState.Completed when now.EffectiveMode == "simulation-only" => "连接测试已结束，未提取或写入项目。",
            CoTaskState.Completed => "共解已结束。请检查临时成果，项目和资源库未改动。",
            CoTaskState.Rejected => "本次共解已取消，未授权。",
            CoTaskState.Stopped => "任务已停止，请核对已完成的内容。",
            CoTaskState.Expired when now.HostSecondsLeft != null => "保存已超时，请检查项目是否已保存并加入资源库。",
            CoTaskState.Expired => "本次授权已到期。",
            _ => "任务已失效，请核对游戏文件和已保存的内容。"
        };
        ShowCgSelectionNotice(now);
        if (pending)
        {
            if (CoTaskBudgetPanel.IsVisible && Environment.TickCount64 >= _nextCoVolumeCheck)
                RefreshCoVolumes();
            return;
        }
        bool published = !active && !settling && now.HxCommit is { Written: true, ProjectId.Length: > 0 };
        CoTaskOpenProject.Visibility = published ? Visibility.Visible : Visibility.Collapsed;
        if (published && !_coRegistrationRefreshed && now.HxCommit is { Registered: true })
        {
            _coRegistrationRefreshed = true;
            RefreshLibraryFromStore();
        }

        CoTaskCard.Visibility = CoTaskDiagnostics.Visibility = Visibility.Collapsed;
        CoTaskHxSource.IsEnabled = false;
        CoTaskDiagnostics.IsEnabled = CoTaskApprove.IsEnabled = false;
        CoTaskProgress.Visibility = Visibility.Visible;
        CoTaskFailure.Text = DescribeCoFailure(now);
        CoTaskFailure.Visibility = CoTaskFailure.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!active && !settling && task.TerminalStage != null && _previewTask != task)
        {
            _previewTask = task;
            CoStageOperation = ShowStageUsageAsync(task);
        }
        CoTaskActions.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (settling && !active) CoTaskNotice.Text = "正在确认最后保存的内容，请稍候再准备下一次共解。";
        if (!active)
        {
            // A stopped stream can return a final receipt for checkpoints already renamed.
            if (!settling)
            {
                _coTaskTimer.Stop();
                UpdateCoLaunchOptions();
            }
            if (CoProfileGranted) _coWorker!.SetProfileConsent(false);
        }
        CoTaskRevokeProfile.Visibility = active && CoProfileGranted ? Visibility.Visible : Visibility.Collapsed;
        if (active && now.HostSecondsLeft == null && !retryRegistration && (now.Tools.Contains("echo") || now.Tools.Contains(CoHxPlan.Action) ||
            now.Tools.Contains(CoHxPlan.Extract)) && !CoProfileGranted)
            CoTaskNotice.Text += " 本次隔离权限已撤销，其他已授权工具可继续使用。";

        var binding = _coBinding;
        // A rejected request can contain arbitrary identifiers. Only show names from the prepared binding.
        string DescribeStep(CoStepSnapshot step)
        {
            string action = step.ToolId switch
            {
                CoHxPlan.Action => "验真",
                CoHxPlan.Extract => "提取封包",
                CoHxPlan.Compose => "合成 CG",
                CoHxPlan.Audit => "核对剧本与语音",
                CoHxPlan.Pipeline => "一键共解",
                "mock-inspect" => "测试读取",
                "mock-verify" => "测试核对",
                "echo" => "测试连接",
                _ => "未授权操作"
            };
            string package = binding.Packages.TryGetValue(step.Progress?.CurrentPackageId ?? step.PackageId, out var path)
                ? " · " + CoDisplayName(Path.GetFileName(path), "游戏封包") : "";
            string detail = step switch
            {
                { HxCompose: { } cg } => $" · 成图 {cg.ComposedCount:N0} 张 · 复用 {cg.SkippedExistingCount:N0} 张" +
                    (cg.QuotaBlocked ? " · 缓存额度不足，请保留已有成果" : ""),
                { HxScriptVoice: { } text } => $" · 正文 {text.TotalBodyLines:N0} 条 · 已关联语音 {text.BoundLines:N0} 行" +
                    (text.SampleLimited ? " · 仅抽样" : "") + (text.BindingWarning is { } warning ? " · " + warning : "") +
                    (text.NarrativeEvidence switch
                    {
                        "no-body-confirmed" => " · 尚未确认正文",
                        "speaker-unresolved" => " · 说话人待核",
                        "not-applicable" => " · 已验输入未发现剧本候选",
                        _ => ""
                    }),
                { HxExtract: { } result } => $" · 新提取 {result.ExtractedCount:N0} 项 · 复用 {result.SkippedExistingCount:N0} 项" +
                    (result.FailedCount > 0 ? $" · 失败 {result.FailedCount:N0} 项" : ""),
                { State: CoStepState.Failed } => " · 请展开技术详情核对原因",
                _ => ""
            };
            return $"{action}{package} · {CoStepLabel(step)}" + DescribeLiveProgress(step, action) + detail;
        }

        string DescribeTechnical(CoStepSnapshot step)
        {
            string tool = binding.Tools.Contains(step.ToolId) ? step.ToolId : "未知工具";
            string package = step.Progress?.CurrentPackageId ?? step.PackageId;
            string label = binding.Packages.ContainsKey(package) ? $" · {package}" : "";
            var selection = step.HxPipeline?.VoiceExtraction ?? step.HxExtract;
            string scope = selection?.EffectiveScope switch
            {
                "targeted-voices" => $" · 按剧本定向（引用词干 {selection.ReferencedStemCount:N0}，包内目标 {selection.PackageTargetCount:N0}，范围外 {selection.UnselectedMemberCount:N0}）" +
                    (selection.FastReturn ? " · 已提齐，本次未写入" : ""),
                "full-package" => $" · 整包目标 {selection.PackageTargetCount:N0}" +
                    (selection.HasMoreMembers ? $" · 待提 {selection.RemainingMembers:N0}" : ""),
                _ => ""
            };
            return $"{tool}{label} · {step.State}" + DescribeLiveProgress(step) +
                scope +
                (step.HxPipeline is { } pipeline ? $" · {pipeline.Stage} / {pipeline.Status}" : "") +
                (step.HxEvidence is { } hx ? $" · {hx.Stage} / {hx.Code} {hx.Verify?.Magic}" : "") +
                (step.HxExtract is { } result ? $" · 暂存 {result.ExtractedCount:N0} · 复用 {result.SkippedExistingCount:N0}" +
                    $" · 失败 {result.FailedCount:N0} · 未映射 {result.UnresolvedCount:N0}" : "") +
                (step.HxCompose is { } cg ? $" · 成图 {cg.ComposedCount:N0} · 复用 {cg.SkippedExistingCount:N0}" +
                    $" · 导出图层 {cg.ExportedLayerCount:N0}/{cg.LayerCount:N0} · 剩余计划 {cg.RemainingPlans:N0}" +
                    (cg.QuotaBlocked ? " · 本次授权字节不足，请停止翻页并保留已有成果" : "") +
                    $" · 不可合成 {cg.UncomposableCount:N0} · 非图层容器 {cg.NonPimgContainerCount:N0} · 解码失败 {cg.DecodeFailed:N0}" : "") +
                (step.HxScriptVoice is { } text ? $" · 正文 {text.MainDialogueCount:N0} · 选项 {text.ChoiceCount:N0}" +
                    $" · 更新补丁 {text.PatchDialogueCount:N0} · 外置语言 {text.ExternalDialogueCount:N0}" +
                    $" · 具名 {text.NamedLineCount:N0} · 说话人 {text.SpeakerCount:N0}" +
                    $" · 定向语音新增 {text.ExtractedCount:N0} · 复用 {text.ReusedCount:N0} · 待续提 {text.RemainingVoiceStems:N0}" +
                    $" · 解码失败文件 {text.FailedAudioFiles:N0}" +
                    $" · 核验通过引用 {text.VerifiedPlayable:N0}/{text.VoiceReferences:N0} · 严格解码通过 {text.VerifiedAudioFiles:N0} 个文件，未实播" +
                    (text.SampleLimited ? " · 抽样范围" : " · 仅已验输入") +
                    $" · 已绑定 {text.BoundTracks:N0} 轨次 / {text.BoundLines:N0} 行 · 混合候选未绑定 {text.MixedCandidateLines:N0} 行" +
                    $" · 效果待核 {text.EffectCandidate:N0} · 缺失 {text.MissingReference:N0}" +
                    $" · 歧义 {text.AmbiguousReference:N0} · 动态调用 {text.DynamicCall:N0} · 解码失败 {text.AudioDecodeFailed:N0}" : "") +
                (step.Reason is null ? "" : $" · {step.Reason}");
        }

        var current = now.Steps.FirstOrDefault(s => s.State is CoStepState.Running or CoStepState.Verifying)
            ?? now.Steps.FirstOrDefault(s => s.State == CoStepState.Queued);
        _currentCoCall = current?.CallId;
        CoTaskCancelStep.IsEnabled = current != null;
        CoTaskCurrent.Text = now.State switch
        {
            CoTaskState.Finalizing => now.FinalizingProgress is { } progress
                ? DescribeFinalizingProgress(progress) : "正在整理并保存项目",
            CoTaskState.Active when current != null => $"当前步骤　{DescribeStep(current)}",
            CoTaskState.Active when now.HostSecondsLeft != null => "保存还未完成",
            CoTaskState.Active => showCode ? "等待 AI 配对" : "等待 AI 继续",
            CoTaskState.Completed => "任务已完成",
            CoTaskState.Stopped or CoTaskState.Rejected => "任务已取消",
            CoTaskState.Expired => "任务已到期",
            _ => "任务已失效"
        };
        int done = now.Steps.Count(s => s.State == CoStepState.Completed && !PartialStep(s));
        int pendingReview = now.Steps.Count(s => s.State is CoStepState.Skipped or CoStepState.Cancelled or CoStepState.Failed ||
            PartialStep(s));
        CoTaskCounts.Text = $"完成 {done} 步 · 待核 {pendingReview} 步" + DescribeCoTaskBudget(now);
        if (now.HxCommit is { Written: true } saved)
            CoTaskCounts.Text += $"\n资源 {saved.Assets:N0} 项 · 台词 {saved.Dialogue:N0} 行 · 关联语音 {saved.VoiceLinks:N0} 行" +
                (saved.VoiceFollowUp is { } guidance ? "\n" + guidance : "");
        else if (real && active && now.HxCommit == null)
            CoTaskCounts.Text += now.Policy switch
            {
                CoWritePolicy.CreateProject => "\n完成后新建项目",
                CoWritePolicy.PatchProject => "\n完成后补充到当前项目",
                _ => "\n仅保留临时成果，不写入项目"
            } + (now.RegisterOnSuccess ? "并加入资源库" : "");
        string technical =
            $"任务 {now.TaskId} · {now.State} · {now.EffectiveMode} · {now.PublicationState} · {now.Reason}\n" +
            $"范围　{string.Join("、", now.Packages)} · {string.Join("、", now.Tools)} · {now.Policy}\n" +
            $"剩余 {now.AttemptsLeft} 次尝试 · {now.FilesLeft:N0} 个文件 · {now.BytesLeft:N0} 字节" +
            (now.FinalizingProgress is { } closing ? $"\n宿主收尾　{closing.Stage}" : "") +
            (now.HxCommit is { } receipt
                ? $"\n{receipt.Status} · 资源 {receipt.Assets:N0} · 文案 {receipt.Dialogue:N0} · 有语音路径 {receipt.VoiceLinks:N0} 行" +
                    $" · 绑定 {receipt.BoundTracks:N0} 轨次 · 去重 {receipt.DistinctBoundTracks:N0} 轨 · 实播未统计" +
                    (now.Policy == CoWritePolicy.PatchProject ? $" · 新增资源 {receipt.AddedAssets:N0} · 新增文案 {receipt.AddedDialogue:N0}" : "") +
                    (receipt.SnapshotId is { Length: > 0 } id ? $" · 回滚快照 {id}" : "") +
                    (receipt.Written ? $"\n项目位置　{(now.Policy == CoWritePolicy.PatchProject ? binding.ProjectRoot : binding.PlannedOutputRoot)}" : "")
                : "") +
            (!active || now.HxCommit != null ? now.EffectiveMode == "simulation-only"
                ? "\n仅诊断演练，未提取或写入项目。"
                : $"\n写入 {now.Counters.WriteCount} 次 · 登记 {now.Counters.RegisterCount} 次" : "");
        if (now.HxCommit is { FailedStage: not "none" } failed)
            technical += $"\n{DescribeCoFailureDetails(now)}\n{failed.Advice()}";
        CoTaskEventsExpander.Visibility = now.Steps.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (now.Steps.Length != 0)
            technical += "\n" + string.Join("\n", now.Steps.Reverse().Select(DescribeTechnical));
        CoTaskTechnicalReceipt.Text = technical;
        var rows = now.Steps.Reverse().Select(DescribeStep).ToArray();
        if (CoTaskEvents.ItemsSource is not string[] previous || !rows.SequenceEqual(previous))
            CoTaskEvents.ItemsSource = rows;
    }

    private void ReleaseCoTask()
    {
        _previewTask = null;
        CoTaskOpenProject.Visibility = Visibility.Collapsed;
        _stagePreview = null;
        CoCurrentRecoveryResult.Visibility = Visibility.Collapsed;
        CoTaskTechnicalPanel.Visibility = CoTaskDiagnostics.Visibility = Visibility.Collapsed;
        CoTaskLocation.Text = CoTaskLimits.Text = CoTaskTechnicalText.Text = CoTaskTechnicalReceipt.Text = "";
        CoStagePanel.Visibility = Visibility.Collapsed;
        CoStageClear.IsEnabled = false;
        _coTaskTimer.Stop();
        _coTaskTimer.Tick -= RefreshCoTask;
        CoTaskController?.Stop();
        _coWorker?.Dispose();
        _coWorker = null;
        CurrentCoTaskBroker?.Dispose();
        CurrentCoTaskBroker = null;
        CoTaskController = null;
        _coBinding = null;
        _coLockedScan = null;
        _coSelectedHxIndex = -1;
        _coBudgetUserOverride = false;
        SetCoBudgetIndex(0);
        CoTaskByteBudget.IsEnabled = false;
        CoTaskBudgetHint.Text = CoTaskVolumeHint.Text = "";
        CoTaskHxSource.ItemsSource = null;
        CoTaskHxSourcePanel.Visibility = Visibility.Collapsed;
        _coPackageChoices = [];
        CoTaskComponents.Children.Clear();
        CoTaskRegister.IsEnabled = false;
        CoTaskRegister.IsChecked = false;
        _currentCoCall = null;
        CoTaskPairing.Visibility = Visibility.Collapsed;
        SetCoTaskCode("");
        CoTaskProfileOnce.IsChecked = false;
        CoTaskRevokeProfile.Visibility = Visibility.Collapsed;
        CoTaskPackages.ItemsSource = CoTaskEvents.ItemsSource = null;
        CoTaskIdentity.Visibility = CoTaskCard.Visibility = CoTaskProgress.Visibility = Visibility.Collapsed;
    }

    private Task _coShutdown = Task.CompletedTask;

    private bool CoTaskRestartBusy() =>
        _coTaskPreparation != null || _clearingCoStage || _coOperationCancellation != null ||
        !CoTaskOpenOperation.IsCompleted || !_coShutdown.IsCompleted ||
        CoTaskController is { } task && (task.HasActiveWriter ||
            task.Snapshot().State is CoTaskState.PendingDecision or CoTaskState.Active or CoTaskState.Finalizing);

    internal void ShutdownCoTasks()
    {
        if (_coHostClosed) return;
        _coHostClosed = true;
        _coTaskTimer.Stop();
        _coTaskPreparation?.Cancel();
        _recoveringStage?.Cancel();
        CoTaskController?.Stop();
        _coShutdown = DrainCoTasksAsync();
    }

    private async Task DrainCoTasksAsync()
    {
        // Stop revokes admission immediately. A cancelled executor can still be saving its
        // checkpoint. Keep its host alive and yield the UI until the writer has left.
        while (_coTaskPreparation != null || _clearingCoStage || CoTaskController is { HasActiveWriter: true })
            await Task.Delay(50);
        ReleaseCoTask();
    }
}

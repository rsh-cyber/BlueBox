using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;

namespace BlueBox.Desktop;

public partial class MainWindow
{
    private enum CoTargetKind { None, Scan, Project }
    private sealed record CoTargetChoice(CoTargetKind Kind, string Label, string Path);

    private readonly string _settingsPath;
    private readonly string _coRulesPath;
    private readonly bool _canRegisterCoProject;
    private string? _lastLibraryProjectRoot;
    private bool _coPreferProject;
    private bool _suppressCoTargetSwitch;
    private CoTargetKind _activeCoTargetKind;
    private string? _activeCoProjectRoot;
    private ProjectDocument? _activeCoProjectDocument;
    private CancellationTokenSource? _coDiagnosisCancellation;
    private CancellationTokenSource? _coOperationCancellation;
    private static string SkillFile => Path.Combine(AppContext.BaseDirectory, "skill", "SKILL.md");
    public string CurrentProjectBrief { get; private set; } = "";

    public void RefreshLibraryFromStore()
    {
        try
        {
            _settings.Recent = _settingsStore.Read().Recent;
            RefreshRecentMetadata();
            RefreshRecent();
        }
        catch (Exception error) when (IsSettingsError(error)) { ShowError(error); }
    }

    private void RefreshRecentMetadata()
    {
        foreach (var record in _settings.Recent)
            record.RefreshFromDisk();
    }

    private void RefreshLibraryClick(object sender, RoutedEventArgs e) => RefreshLibraryFromStore();
    private async void ShowCoExtract(object sender, RoutedEventArgs e) => await ShowCoExtractionAsync(preferProject: false);
    private async void ShowCoExtractFromResults(object sender, RoutedEventArgs e) => await ShowCoExtractionAsync(preferProject: true);

    public async Task ShowCoExtractionAsync(bool preferProject = false)
    {
        if (_busy || _closeRequested) return;
        _coPreferProject = preferProject;
        Navigate(WorkspacePage.CoExtract);
        string model = Path.Combine(AppContext.BaseDirectory, "models", "e5");
        static string State(bool present) => present ? "已就绪" : "文件缺失";
        CoExtractReadiness.Text = $"bluebox-cli.exe  {State(File.Exists(Path.Combine(AppContext.BaseDirectory, "bluebox-cli.exe")))}" +
            $"     ·     skill\\SKILL.md  {State(File.Exists(SkillFile))}\n" +
            $"multilingual-e5-small-int8  {State(File.Exists(Path.Combine(model, "model_int8.onnx")) && File.Exists(Path.Combine(model, "tokenizer.json")))}";
        CoExtractOpenSkill.IsEnabled = Directory.Exists(Path.GetDirectoryName(SkillFile));
        BindCoProject();
        await DiagnoseCoProjectAsync();
    }

    private string? ActiveScanRoot()
    {
        if (_lastScan == null) return null;
        string root = !string.IsNullOrWhiteSpace(_candidate?.Root) ? _candidate!.Root : _lastScan.SelectedFolder;
        return string.IsNullOrWhiteSpace(root) ? null : root;
    }

    private string ActiveScanTitle(string scanRoot)
    {
        if (!string.IsNullOrWhiteSpace(_candidate?.Title)) return _candidate!.Title;
        string trimmed = Path.TrimEndingDirectorySeparator(scanRoot);
        return Path.GetFileName(trimmed) is { Length: > 0 } name ? name : scanRoot;
    }

    private (string? Root, ProjectDocument? Document) ResolveLibraryProject()
    {
        if (_session != null) return (_session.Root, _session.Document);
        if (string.IsNullOrWhiteSpace(_lastLibraryProjectRoot)) return (null, null);
        string manifest = Path.Combine(_lastLibraryProjectRoot, "bluebox.project.json");
        if (!File.Exists(manifest))
        {
            _lastLibraryProjectRoot = null;
            return (null, null);
        }
        try
        {
            return (_lastLibraryProjectRoot, DataJson.Load<ProjectDocument>(manifest));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            _lastLibraryProjectRoot = null;
            return (null, null);
        }
    }

    private void BindCoProject()
    {
        CancelCoDiagnosis();
        string? sessionDescription = _session == null ? null : AgentWorkspaceBrief.SourceDescription(_session.Document);
        ResultsCoSource.Text = sessionDescription ?? "";

        string? scanRoot = ActiveScanRoot();
        var (projectRoot, projectDoc) = ResolveLibraryProject();
        bool sameAsExtractedScan = scanRoot != null && projectDoc != null &&
            !string.IsNullOrWhiteSpace(projectDoc.SourceRoot) &&
            RecentProject.SameRoot(projectDoc.SourceRoot, scanRoot);

        bool hasScanChoice = scanRoot != null && !sameAsExtractedScan;
        bool hasProjectChoice = projectRoot != null && projectDoc != null;

        // Priority: when both exist, default to the Gal currently loaded in the Extraction screen
        // unless the user explicitly entered from ResultsView or manually switched to the Library project.
        CoTargetKind selectedKind = (hasScanChoice, hasProjectChoice) switch
        {
            (true, true) => _coPreferProject ? CoTargetKind.Project : CoTargetKind.Scan,
            (true, false) => CoTargetKind.Scan,
            (false, true) => CoTargetKind.Project,
            _ => CoTargetKind.None
        };

        _suppressCoTargetSwitch = true;
        try
        {
            if (hasScanChoice && hasProjectChoice)
            {
                var choices = new CoTargetChoice[]
                {
                    new(CoTargetKind.Scan, $"提取界面读取：{ActiveScanTitle(scanRoot!)}", scanRoot!),
                    new(CoTargetKind.Project, $"资源库项目：{projectDoc!.Title}", projectRoot!)
                };
                CoExtractTargetPicker.ItemsSource = choices;
                CoExtractTargetPicker.SelectedIndex = selectedKind == CoTargetKind.Project ? 1 : 0;
                CoExtractTargetRow.Visibility = Visibility.Visible;
            }
            else
            {
                CoExtractTargetPicker.ItemsSource = null;
                CoExtractTargetRow.Visibility = Visibility.Collapsed;
            }
        }
        finally { _suppressCoTargetSwitch = false; }

        _activeCoTargetKind = selectedKind;
        _activeCoProjectRoot = selectedKind == CoTargetKind.Project ? projectRoot : null;
        _activeCoProjectDocument = selectedKind == CoTargetKind.Project ? projectDoc : null;

        if (selectedKind == CoTargetKind.Scan && _lastScan != null && scanRoot != null)
        {
            string title = ActiveScanTitle(scanRoot);
            string engine = _candidate != null
                ? (string.IsNullOrWhiteSpace(_candidate.Engine) ? "未知引擎" : _candidate.Engine)
                : _lastScan.FolderKind == "installer" ? "安装包目录" : "未识别引擎";
            string planned = !string.IsNullOrWhiteSpace(_plannedOutput) ? _plannedOutput : _settings.OutputBase;
            var brief = AgentWorkspaceBrief.FromScan(AppContext.BaseDirectory, _lastScan, _candidate, planned);
            CoExtractSource.Text = $"{title} · 提取界面当前读取 · {engine}";
            CoExtractDiagnosis.Text = brief.Summary;
            CurrentProjectBrief = brief.Text;
            CoExtractCopyBrief.Content = "复制共解简报";
            CoExtractRefresh.Content = "重新扫描目录";
            CoExtractHistory.ItemsSource = null;
            CoExtractHistory.Visibility = Visibility.Collapsed;
            CoExtractHistoryEmpty.Text = "当前为提取界面读取的源目录（尚未生成蓝匣项目），完成提取或 AI 入库后将在此显示补丁历史。";
            CoExtractHistoryEmpty.Visibility = Visibility.Visible;
        }
        else if (selectedKind == CoTargetKind.Project && projectDoc != null)
        {
            string description = AgentWorkspaceBrief.SourceDescription(projectDoc);
            string tag = sameAsExtractedScan ? "提取界面已提取项目" : _session != null ? "资源库当前打开" : "资源库最近项目";
            CoExtractSource.Text = $"{projectDoc.Title} · {description}（{tag}）";
            CoExtractDiagnosis.Text = "";
            CoExtractCopyBrief.Content = "复制项目缺口简报";
            CoExtractRefresh.Content = "刷新当前项目";
            var patches = projectDoc.CoExtraction?.Patches;
            CoExtractHistory.ItemsSource = patches?.AsEnumerable().Reverse().ToArray();
            bool hasPatches = patches is { Count: > 0 };
            CoExtractHistory.Visibility = hasPatches ? Visibility.Visible : Visibility.Collapsed;
            CoExtractHistoryEmpty.Text = "暂无补丁记录";
            CoExtractHistoryEmpty.Visibility = hasPatches ? Visibility.Collapsed : Visibility.Visible;
        }
        else
        {
            CoExtractSource.Text = "尚未读取 Gal 或打开项目";
            CoExtractDiagnosis.Text = "在「提取资源」选择游戏文件夹，或在「资源库」点击已有项目，即可查看共解简报和补丁记录。";
            CoExtractCopyBrief.Content = "复制项目缺口简报";
            CoExtractRefresh.Content = "刷新当前项目";
            CoExtractHistory.ItemsSource = null;
            CoExtractHistory.Visibility = Visibility.Collapsed;
            CoExtractHistoryEmpty.Text = "暂无补丁记录";
            CoExtractHistoryEmpty.Visibility = Visibility.Visible;
        }

        UpdateCoExtractActions();
    }

    private async void CoTargetSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressCoTargetSwitch || _busy || CoExtractTargetPicker.SelectedItem is not CoTargetChoice choice) return;
        _coPreferProject = choice.Kind == CoTargetKind.Project;
        BindCoProject();
        await DiagnoseCoProjectAsync();
    }

    private void CancelCoDiagnosis()
    {
        _coDiagnosisCancellation?.Cancel();
        CurrentProjectBrief = "";
        CoExtractCopyBrief.IsEnabled = false;
    }

    private async Task DiagnoseCoProjectAsync()
    {
        if (_activeCoTargetKind != CoTargetKind.Project || string.IsNullOrWhiteSpace(_activeCoProjectRoot) ||
            _closeRequested || CurrentPage != WorkspacePage.CoExtract) return;
        string targetRoot = _activeCoProjectRoot;
        CancelCoDiagnosis();
        using var source = new CancellationTokenSource();
        _coDiagnosisCancellation = source;
        var token = source.Token;
        CoExtractDiagnosis.Text = "正在核对封包、资源分类、说话人和语音…";
        try
        {
            var brief = await Task.Run(() =>
            {
                var result = new AgentCommands(AppContext.BaseDirectory).Diagnose(targetRoot, sampleLimit: 0, token: token);
                token.ThrowIfCancellationRequested();
                return AgentWorkspaceBrief.FromDiagnosis(AppContext.BaseDirectory, targetRoot, result);
            }, token);
            if (token.IsCancellationRequested || _activeCoTargetKind != CoTargetKind.Project ||
                !RecentProject.SameRoot(_activeCoProjectRoot, targetRoot)) return;
            CurrentProjectBrief = brief.Text;
            CoExtractDiagnosis.Text = brief.Summary;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested) CoExtractDiagnosis.Text = "项目诊断失败：" + error.Message;
        }
        finally
        {
            if (ReferenceEquals(_coDiagnosisCancellation, source)) _coDiagnosisCancellation = null;
            UpdateCoExtractActions();
        }
    }

    private void UpdateCoExtractActions()
    {
        bool hasScan = !_busy && _activeCoTargetKind == CoTargetKind.Scan && _lastScan != null;
        bool hasProject = !_busy && _activeCoTargetKind == CoTargetKind.Project &&
            !string.IsNullOrWhiteSpace(_activeCoProjectRoot) && _activeCoProjectDocument != null;
        bool writable = hasProject && CanChangeProject && !_activeCoProjectDocument!.Imported;
        CoExtractTargetPicker.IsEnabled = !_busy;
        CoExtractRefresh.IsEnabled = hasScan || hasProject;
        CoExtractCopyBrief.IsEnabled = (hasScan || hasProject) && CurrentProjectBrief.Length > 0;
        CoExtractRollback.IsEnabled = writable && CoExtractHistory.SelectedItem is CoExtractionPatchRecord;
        CoExtractHistory.IsEnabled = !_busy;
        CoExtractRules.IsEnabled = !_busy;
        CoExtractRules.CanReorganize = writable;
    }

    private void CoPatchSelected(object sender, SelectionChangedEventArgs e) => UpdateCoExtractActions();

    private async void RefreshCoProject(object sender, RoutedEventArgs e)
    {
        if (_activeCoTargetKind == CoTargetKind.Scan) await RescanCoTargetAsync();
        else await RefreshCurrentProjectAsync();
    }

    public async Task<bool> RescanCoTargetAsync()
    {
        string? scanRoot = ActiveScanRoot();
        if (_busy || _closeRequested || string.IsNullOrWhiteSpace(scanRoot)) return false;
        CancelCoDiagnosis();
        using var source = new CancellationTokenSource();
        _coOperationCancellation = _taskCancellation = source;
        var token = source.Token;
        Busy(true);
        StatusText.Text = "正在重新扫描当前读取的目录…";
        try
        {
            var result = await Task.Run(() => new GameScanner().Scan(scanRoot, null, token), token);
            if (token.IsCancellationRequested) return false;
            _lastScan = result;
            SourceLabel.Text = result.SelectedFolder;
            CandidateBox.ItemsSource = result.Candidates;
            CandidateBox.SelectedIndex = result.Candidates.Count > 0 ? 0 : -1;
            CandidateBox.Visibility = result.Candidates.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            DetectedGameTitle.Text = result.Candidates.FirstOrDefault()?.Title ?? "未识别到入口";
            DetectedGameTitle.Visibility = result.Candidates.Count > 1 ? Visibility.Collapsed : Visibility.Visible;
            if (result.Candidates.Count == 0) _candidate = result.TrialFolder;
            RefreshLibraryFromStore();
            var matched = _settings.Recent.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.SourceRoot) &&
                RecentProject.SameRoot(r.SourceRoot, ActiveScanRoot()) &&
                File.Exists(Path.Combine(r.Root, "bluebox.project.json")));
            if (matched != null) _lastLibraryProjectRoot = matched.Root;
            BindCoProject();
            await DiagnoseCoProjectAsync();
            StatusText.Text = matched != null
                ? "已重新扫描目录，并在资源库检测到同源已入库项目（可在上方切换查看）。"
                : "已重新扫描当前读取的目录。";
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested) ShowError(error);
            return false;
        }
        finally
        {
            _coOperationCancellation = _taskCancellation = null;
            Busy(false);
        }
    }

    public async Task RefreshCurrentProjectAsync() => await RunCoProjectOperationAsync(null, "已刷新当前项目。");

    private async void ReorganizeCoProject(object? sender, EventArgs e) => await ReorganizeCoExtractionAsync();
    public async Task ReorganizeCoExtractionAsync()
    {
        if (CoExtractRules.ReorganizationRule is not { } reviewed) return;
        await RunCoProjectOperationAsync((commands, root, registration, token) =>
            commands.Organize(root, reviewed.Path, reviewed.Revision, token: token, options: registration), "已按当前生效的规则重新整理。");
    }

    private async void RollbackCoPatch(object sender, RoutedEventArgs e)
    {
        if (!CanChangeProject || CoExtractHistory.SelectedItem is not CoExtractionPatchRecord patch || string.IsNullOrWhiteSpace(_activeCoProjectRoot)) return;
        if (MessageBox.Show(this, $"将恢复到补丁 {patch.Id} 应用之前。该补丁及之后应用的所有补丁都会回滚。\n\n项目：{_activeCoProjectRoot}",
            "回滚 AI 补丁", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            await RollbackCoExtractionAsync(patch.SnapshotId);
    }

    public Task<bool> RollbackCoExtractionAsync(string snapshotId)
    {
        if (string.IsNullOrWhiteSpace(snapshotId) ||
            _activeCoProjectDocument?.CoExtraction?.Patches?.Any(p => p?.SnapshotId == snapshotId) != true)
            return Task.FromResult(false);
        return RunCoProjectOperationAsync((commands, root, registration, token) =>
            commands.Rollback(root, snapshotId, registration, token, portableRulesPath: _coRulesPath), "已回滚所选补丁。");
    }

    private async Task<bool> RunCoProjectOperationAsync(
        Func<AgentCommands, string, ProjectCommandOptions?, CancellationToken, AgentResult>? mutation, string completed)
    {
        if (_busy || _closeRequested || _activeCoTargetKind != CoTargetKind.Project ||
            string.IsNullOrWhiteSpace(_activeCoProjectRoot) || _activeCoProjectDocument == null ||
            mutation != null && (!CanChangeProject || _activeCoProjectDocument.Imported)) return false;
        string targetRoot = _activeCoProjectRoot;
        CancelCoDiagnosis();
        using var source = new CancellationTokenSource();
        _coOperationCancellation = _taskCancellation = source;
        var token = source.Token;
        Busy(true);
        StatusText.Text = mutation == null ? "正在重新读取项目…" : "正在更新项目及整理结果…";
        try
        {
            ProjectCommandOptions? registration = _canRegisterCoProject ? new(Register: true, SettingsPath: _settingsPath) : null;
            AgentResult? result = null;
            if (mutation != null)
            {
                result = await Task.Run(() => mutation(new AgentCommands(AppContext.BaseDirectory), targetRoot, registration, token), token);
                if (registration != null) RefreshLibraryFromStore();
            }
            var view = await Task.Run(() => new ProjectBrowseView(ProjectRepository.OpenForBrowse(targetRoot, token), token), token);
            if (token.IsCancellationRequested) return false;
            ShowPreparedSession(view, false);
            if (_taskResultRoot == targetRoot) SetTaskResult(view.Project);
            if (mutation == null || registration == null) Remember(view.Project);
            if (CurrentPage == WorkspacePage.CoExtract) await DiagnoseCoProjectAsync();
            if (!token.IsCancellationRequested && ReferenceEquals(_session, view.Project))
                StatusText.Text = completed + (result?.Warnings is { Count: > 0 } warnings ? " " + string.Join("；", warnings) : "");
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (OrganizeRuleFileChangedException error)
        {
            if (!token.IsCancellationRequested)
            {
                CoExtractRules.ShowDiskChange(error);
                ShowError(error);
            }
            return false;
        }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested) ShowError(error);
            return false;
        }
        finally
        {
            _coOperationCancellation = _taskCancellation = null;
            Busy(false);
        }
    }

    private void CopyToClipboard(string text, string feedback)
    {
        try { Clipboard.SetText(text); StatusText.Text = feedback; }
        catch (ExternalException error) { ShowError(error); }
    }

    private void CopySkillPath(object sender, RoutedEventArgs e) => CopyToClipboard(SkillFile, "已复制 Skill 文件路径。");
    private void CopyMcpConfiguration(object sender, RoutedEventArgs e) =>
        CopyToClipboard(AgentWorkspaceBrief.McpConfiguration(AppContext.BaseDirectory), "已复制 MCP 配置 JSON。");
    private void CopyAgentGuide(object sender, RoutedEventArgs e) => CopyToClipboard(
        $"请先阅读蓝匣 Skill：{SkillFile}\n通过 MCP 的 bluebox_capabilities 查询本机能力，再用 bluebox_inspect 检查所选来源。" +
        "\n对已打开项目先运行 bluebox_diagnose，根据 recommendedActions 核对证据。" +
        "\n使用 bluebox_ingest 将暂存资源加入新项目，或用 bluebox_patch 补全已有项目。登记到蓝匣资源库时传 register=true，并保留返回的快照 ID。",
        "已复制 Agent 协作指引。");
    private void CopyProjectBrief(object sender, RoutedEventArgs e)
    {
        if (CurrentProjectBrief.Length > 0)
            CopyToClipboard(CurrentProjectBrief, _activeCoTargetKind == CoTargetKind.Scan ? "已复制待共解作品简报。" : "已复制当前项目缺口简报。");
    }

    private void OpenSkillDirectory(object sender, RoutedEventArgs e)
    {
        string folder = Path.GetDirectoryName(SkillFile)!;
        if (!Directory.Exists(folder)) return;
        try
        {
            var explorer = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
                { UseShellExecute = false, ArgumentList = { folder } };
            Process.Start(explorer)?.Dispose();
        }
        catch (Exception error) { ShowError(error); }
    }
}

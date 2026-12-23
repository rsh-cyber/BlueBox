using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;

namespace BlueBox.Desktop;

public partial class MainWindow
{
    private void UpdateScanProposalActions()
    {
        // Use the selection, not the default entry or the presence of an unrelated unknown file.
        var scan = _lastScan;
        var candidate = _candidate;
        bool usableScan = !_localEngineScanStale && scan is { FilesVisited: > 0, FolderKind: not "installer",
            SelectedDiscImage: null, Truncated: false, ProbeLimited: false, DepthLimited: false,
            SkippedDirectories: 0, AccessFailures: 0 } && string.IsNullOrEmpty(scan.SuggestedFolder);
        bool local = candidate?.ResolutionTier is LocalEngineResolution.Mechanical or LocalEngineResolution.Recipe;
        bool official = candidate != null && (candidate.PackageReaders.Count > 0 ||
            candidate.IndependentSources.Count > 0 || IssueProposalRouting.HasOfficialSource(candidate.PackageCoverage));
        bool unrecognized = usableScan && !official && candidate is { CanTrial: true, CanExtract: false };
        bool mixed = candidate?.LocalEngineMatches.Count > 0 ||
            candidate?.PackageCoverage.Any(row => row.SourceRole == "unknown") == true;
        ScanLocalEngineButton.Visibility = !_localEngineScanStale && (local || unrecognized || mixed && usableScan)
            ? Visibility.Visible : Visibility.Collapsed;
        ScanIssueButton.Content = !_localEngineScanStale && !official && (local || unrecognized) ? "反馈软件问题" : "问题反馈";
    }

    internal void UpdateResultProposalActions(ProjectDocument project)
    {
        bool official = IssueProposalRouting.HasOfficialSource(project.PackageCoverage);
        bool local = project.ResolutionTier is LocalEngineResolution.Mechanical or LocalEngineResolution.Recipe ||
            project.LocalEngineMatches?.Count > 0 || IssueProposalRouting.HasLocalSource(project.PackageCoverage);
        bool unknown = project.PackageCoverage.Any(row => row.SourceRole == "unknown");
        ResultsLocalEngineButton.Visibility = local || unknown ? Visibility.Visible : Visibility.Collapsed;
        ResultsIssueButton.Content = !official && (local || unknown && project.ResolutionTier == LocalEngineResolution.Independent)
            ? "反馈软件问题" : "问题反馈";
    }

    private void OpenIssues(object sender, RoutedEventArgs e) => ShowIssues((sender as Button)?.Tag as string);

    private string _coIssueObservation = "";
    private bool CanReportCoTarget => _coRoute != CoRoute.Checking && (_activeCoTargetKind switch
    {
        CoTargetKind.Scan => _lastScan != null && !_localEngineScanStale,
        CoTargetKind.Project => _activeCoProjectRoot != null && _activeCoProjectDocument != null,
        _ => false
    });

    // The local brief and diagnostics can include paths and arbitrary text. Keep only
    // typed observations from the same completed route check as the displayed target.
    private static string CoIssueObservation(KirikiriEditionReport? edition, CoRoute route)
    {
        if (edition == null) return "";
        string text = edition.MainArchitecture switch
        {
            "x86" => "主程序为 x86。", "x64" => "主程序为 x64。", _ => ""
        };
        if (route is CoRoute.SandboxTrace or CoRoute.UnsupportedProtected or CoRoute.Uncertain &&
            edition.Packages.Any(p => p.Family == "Hxv4" && !CoHxPlan.Unreadable(p)))
            text += "未确认可用的解密组件（BOOTSTRAP）。";
        int damaged = edition.Packages.Count(CoHxPlan.Unreadable);
        if (damaged > 0)
            text += route == CoRoute.Sandbox ? $"授权时跳过 {damaged} 个异常封包。" : $"有 {damaged} 个封包无法读取。";
        return text;
    }

    private string CoIssueSummary()
    {
        string observation = _coRoute switch
        {
            CoRoute.SandboxTrace => "发现受保护封包，未匹配到内置解密组件，已开放只读沙箱探测。",
            CoRoute.UnsupportedProtected => "发现受保护封包，未匹配到内置沙箱方案。",
            CoRoute.Uncertain => "封包情况尚未完全核实，建议先做常规排查。",
            CoRoute.Sandbox => "发现受保护封包，已匹配可申请授权的沙箱方案。",
            _ => "工作台提供常规共解入口。"
        };
        string summary = "AI 共解工作台。" + observation + _coIssueObservation;
        // A pinned task can outlive its target. Match the actual entrance or project,
        // never its display title or the currently selected tab alone.
        if (_coBinding is not { } binding || CoTaskController == null) return summary;
        bool matches = _activeCoTargetKind == CoTargetKind.Scan
            ? binding.TargetKind == "scan" && _candidate is { } candidate && _lastScan is { } scan &&
                RecentProject.SameRoot(binding.SourceRoot, candidate.Root) &&
                binding.EntranceIndex == Math.Max(0, scan.Candidates.IndexOf(candidate))
            : binding.TargetKind == "project" && RecentProject.SameRoot(binding.ProjectRoot, _activeCoProjectRoot) &&
                binding.ProjectId == _activeCoProjectDocument?.ProjectId;
        if (!matches) return summary;
        var task = CoTaskController.Snapshot();
        if (DescribeCoFailure(task) is { Length: > 0 } failure) return summary + "\n" + failure;
        var status = task.State switch
        {
            CoTaskState.Expired => "本次任务已超时。", CoTaskState.Invalidated => "本次任务已失效。",
            CoTaskState.Stopped => "本次任务已停止。", CoTaskState.Rejected => "本次任务未获授权。",
            _ when task.Steps.Any(s => s.State == CoStepState.Failed) => "本次共解中有步骤失败，需核对处理结果。",
            _ => ""
        };
        return summary + status;
    }

    private static IEnumerable<PackageCoverage>? FeedbackCoverage(IEnumerable<PackageCoverage>? coverage, bool workbench)
    {
        if (!workbench) return coverage;
        return coverage?.Select(row =>
        {
            // Source stays local to the picker. IssueProposalEvidence hashes it for the receiver.
            var safe = row.WithSource(row.Source);
            // SourceRole is computed from Format. A blank replacement would hide unreadable
            // siblings from the local picker. Non-identifier labels never become public facts.
            safe.Format = row.Format switch
            {
                "" or "待识别封包" or LocalEngineFallback.Format or "XP3?" => row.Format,
                string format when format.StartsWith("XP3 (", StringComparison.Ordinal) => "XP3",
                _ => AgentFormatDb.FeedbackIdentifier(row.Format) ?? "格式待核"
            };
            safe.ReaderKey = AgentFormatDb.FeedbackIdentifier(row.ReaderKey);
            return safe;
        });
    }

    private static string? FeedbackVersion(string? value) =>
        value is { Length: <= 32 } && System.Text.RegularExpressions.Regex.IsMatch(value,
            @"\A\d{1,5}\.\d{1,5}\.\d{1,5}(?:-(?:a|b|alpha|beta|rc)\d{0,4})?\z") ? value : null;

    private static Dictionary<string, int>? ProjectFeedbackCategories(ProjectDocument document, string root, ProjectSession? session)
    {
        IEnumerable<AssetRecord>? assets = session?.Assets;
        if (assets == null && document.AssetCount > 0 && document.AssetCount <= 200_000)
        {
            try
            {
                string index = SafeFiles.Child(root, "assets.jsonl");
                if (File.Exists(index) && new FileInfo(index).Length <= 64L * 1024 * 1024)
                    assets = DataJson.ReadLines<AssetRecord>(index);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or JsonException)
            {
                assets = null;
            }
        }
        if (assets == null) return null;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var asset in assets)
        {
            string category = !string.IsNullOrWhiteSpace(asset.Category) ? asset.Category
                : asset.Kind switch
                {
                    "image" => "图像",
                    "audio" => "其他音频",
                    "video" => "视频",
                    "script" => "脚本",
                    _ => "待解码资源"
                };
            counts[category] = counts.GetValueOrDefault(category) + 1;
        }
        return counts.Count > 0 ? counts : null;
    }

    private static object ProjectFeedback(ProjectDocument document, string root, ProjectSession? session, bool workbench)
    {
        var extraction = document.ExtractionSource;
        if (workbench && extraction != null)
            extraction = extraction with { Runs = (extraction.Runs ?? []).Select(run => run with
                { CoreVersion = FeedbackVersion(run.CoreVersion) ?? "" }).ToArray() };
        object summary = session != null ? ProjectSourceCoverage.From(session).NativeSummary :
            document.CoExtraction?.Origin != "ingest" ? CoverageSummary.From(document) :
            document.CoExtraction.NativeBaseline is { DiagnosticOnly: false } baseline ? baseline.Summary :
            new { state = "unrecorded" };
        string mode = document.CoExtraction?.Origin switch
        {
            "ingest" => "ingest",
            { Length: > 0 } => "external",
            _ => "native"
        };
        var categories = ProjectFeedbackCategories(document, root, session);
        return new { schemaVersion = 1, command = "extract", data = new
        {
            project = root, appVersion = workbench ? FeedbackVersion(document.AppVersion) : document.AppVersion,
            mode,
            assets = session?.Assets.Count ?? document.AssetCount, lines = session?.Lines.Count ?? document.DialogueCount,
            engine = workbench ? AgentFormatDb.FeedbackIdentifier(document.Engine) : document.Engine,
            diagnosticOnly = session != null ? !CoverageSummary.HasOutput(session) :
                document.HasVerifiedOutput == false && document.DialogueCount == 0,
            coverageSummary = summary, extractionSource = extraction,
            categories,
            packages = new { coverage = FeedbackCoverage(document.PackageCoverage, workbench) }
        } };
    }

    private void IssueInventoryChanged(int pending, int queued)
    {
        CoExtractIssuesTab.Content = pending == 0 ? "问题反馈" : $"问题反馈 ({pending})";
        TelemetrySettingsView.IssueOutboxButton.Content = queued == 0 ? "问题反馈发件箱" : $"问题反馈发件箱 ({queued})";
    }

    internal void ShowIssues(string? source)
    {
        if (!CanStartAction) return;
        try
        {
            bool workbench = source == "co-extract";
            if (workbench && !CanReportCoTarget) return;
            if (workbench && _activeCoTargetKind == CoTargetKind.Scan) source = "scan";
            object? report = source switch
            {
                "scan" when _lastScan is { } s => new { schemaVersion = 1, command = "scan",
                    data = new { s.SelectedFolder, s.FilesVisited, s.AccessFailures, s.SkippedDirectories, s.ProbeLimited, s.DepthLimited, s.Truncated,
                        reasonCode = !s.Candidates.Any(c => c.CanStart) && s.TrialFolder == null
                            ? CoverageSummary.NoEntryReason(s, false) : null,
                        engineId = workbench ? AgentFormatDb.FeedbackIdentifier(_candidate?.EngineId) : _candidate?.EngineId,
                        packageCoverage = FeedbackCoverage(_candidate?.PackageCoverage, workbench) } },
                "extract" when _session is { } p => ProjectFeedback(p.Document, p.Root, p, false),
                "co-extract" when _activeCoProjectDocument is { } doc && _activeCoProjectRoot is { } root =>
                    ProjectFeedback(doc, root, _session is { } open && RecentProject.SameRoot(open.Root, root) &&
                        open.Document.ProjectId == doc.ProjectId ? open : null, true),
                _ => null
            };
            string? summary = workbench ? CoIssueSummary() : null;
            SelectCoSection(CoIssueLibrary);
            CoIssueLibrary.ShowProposals(report == null ? null : JsonSerializer.SerializeToElement(report, DataJson.LineOptions),
                source == "outbox", summary);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "问题反馈"); }
    }
}

public partial class TelemetrySettingsPanel
{
    private void OpenIssueOutbox(object sender, RoutedEventArgs e) =>
        (Window.GetWindow(this) as MainWindow)?.ShowIssues("outbox");
}

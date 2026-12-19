using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using BlueBox.Core;

namespace BlueBox.Desktop;

public partial class App : Application
{
    private bool _interactiveWindowReady;
    private bool _showingErrorDialog;
    private SingleInstanceGuard? _singleInstanceGuard;

    public App()
    {
        AppDomain.CurrentDomain.UnhandledException += ReportDomainException;
        TaskScheduler.UnobservedTaskException += ReportUnobservedTask;
        DispatcherUnhandledException += ReportDispatcherException;
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string[] arguments = e.Args;
        string? requestedRound = null;
        if (BlindTestMode.IsActive && arguments is ["--round", var id, ..])
        {
            requestedRound = id;
            arguments = arguments[2..];
        }
        if (arguments.Contains("--no-semantic") || arguments.Contains("--rules-only"))
            AppContext.SetSwitch("BlueBox.NoSemantic", true);
        _ = DataJson.Japanese;
        if (arguments.Length > 0)
        {
            try
            {
                string Argument(string name, string fallback = "") {
                    var i = Array.IndexOf(arguments, name); return i >= 0 && i + 1 < arguments.Length ? arguments[i + 1] : fallback;
                }
                if (arguments.FirstOrDefault(a => a is "--skip-existing" or "--resume" or "--retry-failed") is { } continuation)
                    throw new ArgumentException($"桌面旧命令不支持 {continuation}。请改用 bluebox-cli.exe extract <游戏目录> --output <项目目录> {continuation}。");
                bool explicitReport = arguments.Contains("--report");
                if (explicitReport && (arguments.Count(a => a == "--report") != 1 ||
                    string.IsNullOrWhiteSpace(Argument("--report")) || Argument("--report").StartsWith("--", StringComparison.Ordinal)))
                    throw new ArgumentException("请用 --report 指定唯一的新报告路径。");

                // Validate before running a potentially mutating command. The final write must still be create-only.
                string NewReport(string source, string? output = null, string? fallback = null, string? original = null)
                {
                    string path = explicitReport ? Argument("--report") : fallback ?? throw new ArgumentException("缺少报告路径。");
                    string input = File.Exists(source) ? Path.GetDirectoryName(Path.GetFullPath(source))! : source;
                    return AgentCommands.ReportDestination(path, true, output, input,
                        !string.IsNullOrEmpty(original) && Directory.Exists(original) ? original : null);
                }
                static void WriteReport<T>(string path, T report) =>
                    AgentCommands.SaveReport(path, JsonSerializer.SerializeToUtf8Bytes(report, DataJson.Options));
                string? scanReport = null;
                if (BlindRoundPaths.Current is { } selector)
                {
                    bool scan = arguments[0] == "--scan";
                    var round = requestedRound == null ? selector : BlindRoundPaths.Activate(requestedRound, false);
                    if (round.RoundId == null && (!scan || !arguments.Contains("--report")))
                        throw new ArgumentException(BlindRoundPaths.NeedRound);
                    if (arguments.Length > 1 && arguments[0] is "--scan" or "--extract")
                        round.CheckInput(arguments[1]);
                    if (scan)
                    {
                        if (arguments.Length < 2 || arguments[1].StartsWith("--", StringComparison.Ordinal) ||
                            arguments.Count(a => a == "--report") > 1)
                            throw new ArgumentException("请提供扫描输入和唯一的报告路径。");
                        string destinationPath = arguments.Contains("--report") ? Argument("--report") :
                            Path.Combine(round.Evidence, "scan-" + Guid.NewGuid().ToString("N") + ".json");
                        scanReport = round.NewScanReport(arguments[1], destinationPath);
                    }
                    foreach (string option in new[] { "--reader-plan", "--exclude-source-list", "--review-plan", "--scan-folder" })
                        if (Argument(option) is { Length: > 0 } supplied) round.CheckInput(supplied);
                    if (arguments.Length > 1 && arguments[0] is "--organize" or "--parse-text" or "--convert-pgd")
                        round.CheckOutput(arguments[1], round.Projects, round.Work);
                    if (arguments.Length > 1 && arguments[0] == "--render-demo")
                        round.CheckOutput(arguments[1], round.Evidence, round.Work);
                    if (Argument("--output") is { Length: > 0 } destination)
                        round.CheckOutput(destination, round.Projects, round.Work);
                    foreach (string option in new[] { "--report", "--progress" })
                        if (Argument(option) is { Length: > 0 } path)
                        {
                            if (round.RoundId != null) round.CheckOutput(path, round.Evidence);
                            else round.CheckInput(path);
                        }
                }
                if(arguments.Contains("--voice-trace-policy")){
                    string policy=Argument("--voice-trace-policy");
                    if(policy!="rules")throw new ArgumentException("语音试读策略必须是 rules。");
                }
                if(arguments.Contains("--voice-trace-budget")){
                    if(!int.TryParse(Argument("--voice-trace-budget"),out int budget) || budget is <0 or >16)
                        throw new ArgumentException("每句语音试读预算必须介于 0 到 16 次之间。");
                    AppContext.SetData("BlueBox.VoiceBudget",budget);
                }
                string[]? exclusions = null;
                if (arguments[0] is "--scan" or "--extract" && arguments.Contains("--exclude-source-list"))
                {
                    string listPath = Argument("--exclude-source-list");
                    if (listPath.Length == 0) throw new ArgumentException("缺少 --exclude-source-list 的 JSON 文件。");
                    exclusions = DataJson.Load<string[]>(listPath);
                }
                GameScanner Scanner(string folder) {
                    var file=Argument("--reader-plan");
                    if(file.Length==0)return new GameScanner(null, exclusions);
                    var plan=DataJson.Load<Dictionary<string,string>>(file);
                    return new GameScanner((path,_)=>plan.GetValueOrDefault(Path.GetRelativePath(folder,path).Replace('\\','/')), exclusions);
                }
                if (arguments[0] == "--scan")
                {
                    var folder = arguments.Length > 1 ? arguments[1] : throw new ArgumentException("缺少目录。");
                    scanReport ??= NewReport(folder, fallback: Path.Combine(AppContext.BaseDirectory, "scan.json"));
                    var scan = await Task.Run(() => Scanner(folder).Scan(folder));
                    if (BlindRoundPaths.Current is { } activeRound)
                        activeRound.SaveScanReport(folder, scanReport, scan);
                    else WriteReport(scanReport, scan);
                    Shutdown(0); return;
                }
                if (arguments[0] == "--extract")
                {
                    var folder = arguments.Length > 1 ? arguments[1] : throw new ArgumentException("缺少目录。");
                    var output = Argument("--output");
                    if (output.Length == 0) throw new ArgumentException("缺少 --output。");
                    string? report = explicitReport ? NewReport(folder, output) : null;
                    bool scoped = exclusions is { Length: > 0 };
                    if (scoped && Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
                        throw new IOException("应用源路径排除时，请使用空输出目录。");
                    var scan = await Task.Run(() => Scanner(folder).Scan(folder));
                    // Scoped extraction consumes only the inventory-backed YU-RIS plan.
                    var candidate = GameScanner.SelectDefaultExtractionCandidate(scan.Candidates, scoped);
                    if (!scoped) candidate ??= scan.TrialFolder;
                    if (candidate == null)
                    {
                        string missing = CoverageSummary.NoEntryReason(scan, scoped);
                        var rows = scan.Candidates.SelectMany(g => g.PackageCoverage).DistinctBy(r => r.Source, StringComparer.OrdinalIgnoreCase).ToArray();
                        var blocked = ExtractionGap.Collect(rows, scan: true);
                        if (report != null) WriteReport(report, new { schemaVersion = 1, command = "extract", ok = false, exitCode = 1,
                            error = new { type = missing, message = CoverageSummary.NoEntryMessage(missing) },
                            data = new { outcome = "no-result", reasonCode = missing,
                                extractionGaps = blocked, extractionGapCount = blocked.Length, extractionGapsTruncated = false,
                                registrationStatus = new { requested = false, registered = false },
                                completion = new { projectCreated = false, usableOutput = false },
                                diagnosticOnly = false, scan.FilesVisited, scan.Guidance, coverageSummary = CoverageSummary.From(rows, 0) } });
                        Shutdown(1); return;
                    }
                    var workflow = await BlueBox.Core.Workflows.ProjectWorkflow.ExtractAsync(candidate, output, !arguments.Contains("--no-compose"),
                        compose: ProjectComposition.RunAsync, scanLimited: scan.Truncated || scan.DepthLimited || scan.ProbeLimited ||
                            scan.AccessFailures > 0 || scan.SkippedDirectories > 0);
                    var result = workflow.Project;
                    var gaps = ExtractionGap.Collect(result.Document.PackageCoverage);
                    var coverageSummary = CoverageSummary.From(result.Document);
                    bool diagnosticOnly = !CoverageSummary.HasOutput(result);
                    var (outcome, reasonCode, exitCode) = coverageSummary.Classify(!diagnosticOnly,
                        result.Document.MissingDependencies > 0 || result.Document.PgdFailed > 0 || workflow.Text.FailedScripts > 0 ||
                        workflow.Text.Errors.Count > 0 || workflow.Composition.Failed > 0 || workflow.Organization?.Issues.Count > 0 ||
                        scan.Truncated || scan.DepthLimited || scan.ProbeLimited || scan.AccessFailures > 0 || scan.SkippedDirectories > 0 ||
                        gaps.Any(g => g.Role == "primary"));
                    var extractionReport = new { status = result.Document.Status,
                        ok = exitCode is 0 or 2, exitCode, error = diagnosticOnly ? new { code = reasonCode, message = "没有导出可用资源。" } : null,
                        extractionGaps = gaps, extractionGapCount = gaps.Length, extractionGapsTruncated = false,
                        completion = new { projectCreated = true, usableOutput = !diagnosticOnly },
                        registrationStatus = new { requested = false, registered = false },
                        assets = result.Assets.Count, lines = result.Lines.Count, result.Document.MissingDependencies, result.Document.VoiceLinks, result.Document.IndexedVoiceLinks,
                        outcome, reasonCode, diagnosticOnly, coverageSummary, sourceCoverage = ProjectSourceCoverage.From(result),
                        mainPackages=result.Document.PackageCoverage.Count(p=>!p.Temporary),
                        unreadablePackages=result.Document.PackageCoverage.Count(p=>!p.Temporary && !p.DirectoryReadable),
                        unexportedEntries=result.Document.PackageCoverage.Where(p=>!p.Temporary).Sum(p=>p.Unexported),
                        result.Document.CompositionStatus, compositionOutputs = result.Document.CompositionOutputs.Count,
                        videoMp4=result.Assets.Count(a=>a.VideoMp4.Length>0),
                        videoPreserved=result.Assets.Count(VideoConversionService.IsPreservedOmv),
                        videoFailed=result.Assets.Count(a=>a.VideoIssue.Length>0 && !VideoConversionService.IsPreservedOmv(a)),
                        result.Document.ImageConversionStatus, result.Document.PgdConverted, result.Document.PgdFailed };
                    DataJson.Save(Path.Combine(output, "运行结果.json"), extractionReport);
                    if (report != null) WriteReport(report, extractionReport);
                    Shutdown(exitCode); return;
                }
                if (arguments[0] == "--organize")
                {
                    if(arguments.Length<2)throw new ArgumentException("缺少项目目录。");
                    string choices=Argument("--review-plan");
                    var checks=choices.Length==0?null:DataJson.Load<Dictionary<string,string>>(choices);
                    var project=ProjectRepository.Open(arguments[1]);
                    if(ProjectTextService.NeedsVoiceUpgrade(project)){
                        var parsed=await Task.Run(()=>ProjectTextService.Run(project));
                        if(parsed.Errors.Count>0)throw new IOException(parsed.Errors[0]);
                    }
                    var report=await Task.Run(()=>ProjectOrganizer.Run(project,reviewChecks:checks));
                    Shutdown(report.Issues.Count==0 ? 0 : 2);return;
                }
                if (arguments[0] == "--parse-text")
                {
                    var folder = arguments.Length > 1 ? arguments[1] : throw new ArgumentException("缺少项目目录。");
                    var project = await Task.Run(() => ProjectRepository.Open(folder));
                    string? reportPath = explicitReport ? NewReport(folder, original: project.Document.SourceRoot) : null;
                    var report = await Task.Run(() => ProjectTextService.Run(project));
                    if(arguments.Contains("--organize-results"))await Task.Run(()=>ProjectOrganizer.Run(project));
                    if (reportPath != null) WriteReport(reportPath, report);
                    else DataJson.Save(Path.Combine(folder, "诊断", "文案解析运行结果.json"), report);
                    Shutdown(report.Errors.Count == 0 ? 0 : 2); return;
                }
                if (arguments[0] == "--convert-pgd")
                {
                    var folder = arguments.Length > 1 ? arguments[1] : throw new ArgumentException("缺少项目目录。");
                    var project = await Task.Run(() => ProjectRepository.Open(folder));
                    string? reportPath = explicitReport ? NewReport(folder, original: project.Document.SourceRoot) : null;
                    var progressFile = Argument("--progress");
                    if (reportPath != null && progressFile.Length > 0 && string.Equals(Path.GetFullPath(progressFile), reportPath, StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("进度和报告须使用不同路径。");
                    IProgress<WorkProgress>? progress = progressFile.Length == 0 ? null
                        : new Progress<WorkProgress>(p => DataJson.Save(progressFile, p));
                    var result = await Task.Run(() => PgdConversionService.Run(project, progress));
                    if (reportPath != null) WriteReport(reportPath, result);
                    else DataJson.Save(Path.Combine(folder, "诊断", "PGD转换运行结果.json"), result);
                    Shutdown(result.Failed == 0 ? 0 : 2); return;
                }
                if (arguments[0] == "--render-demo")
                {
                    RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
                    var target = arguments.Length > 1 ? arguments[1] : Path.Combine(BlindRoundPaths.Current?.Evidence ?? AppContext.BaseDirectory, "截图");
                    var window = new MainWindow(true);
                    await window.RenderDemoAsync(target, Argument("--scan-folder"));
                    window.Close(); Shutdown(0); return;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                if (BlindRoundPaths.Current is { RoundId: null }) { Shutdown(1); return; }
                var output = Path.Combine(BlindRoundPaths.Current?.Evidence ?? AppContext.BaseDirectory, "last-command-error.json");
                // A failing --report request may itself name this file. Do not replace earlier evidence.
                try
                {
                    AgentCommands.SaveReport(output, JsonSerializer.SerializeToUtf8Bytes(new { error = ex.ToString() }, DataJson.Options));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException) { }
                Shutdown(1); return;
            }
        }
        var singleInstance = new SingleInstanceGuard();
        if (!singleInstance.TryAcquire())
        {
            singleInstance.Dispose();
            MessageBox.Show(SingleInstanceGuard.AlreadyRunningMessage, "蓝匣", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(0);
            return;
        }
        _singleInstanceGuard = singleInstance;

        string? startupUpdateError = null;
        try
        {
            var recovery = PortableUpdateApplier.TryCreateRecoveryRunner(AppContext.BaseDirectory, Environment.ProcessId, out bool updateInProgress);
            if (TryHandOffUpdateRecovery(recovery, updateInProgress, ReleaseSingleInstanceGuard))
            {
                Shutdown(0);
                return;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
                                      JsonException or Win32Exception or InvalidOperationException or ArgumentException)
        {
            startupUpdateError = "更新恢复暂无法启动。" + error.Message;
        }

        if (BlindRoundPaths.Current is { } unbound)
        {
            if (requestedRound == null)
            {
                var picker = new BlindRoundPicker(unbound);
                if (picker.ShowDialog() != true) { Shutdown(0); return; }
                requestedRound = picker.Selected;
            }
            try
            {
                var round = BlindRoundPaths.Activate(requestedRound, requestedRound == null);
                if (!round.WriteVerified) round.CheckAccess();
            }
            catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException or InvalidDataException)
            {
                MessageBox.Show(error.Message, "盲测轮次不可用", MessageBoxButton.OK, MessageBoxImage.Warning);
                Shutdown(1);
                return;
            }
        }

        var main = new MainWindow();
        MainWindow = main;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        main.ContentRendered += StartUpdateAfterFirstRender;
        main.Show();
        _interactiveWindowReady = true;

        async void StartUpdateAfterFirstRender(object? sender, EventArgs args)
        {
            main.ContentRendered -= StartUpdateAfterFirstRender;
            await main.StartAppUpdateStartupAsync(startupUpdateError);
        }
    }

    internal static bool TryHandOffUpdateRecovery(ProcessStartInfo? recovery, bool updateInProgress, Action releaseGuard)
    {
        if (recovery == null && !updateInProgress) return false;
        if (recovery != null)
        {
            using var runner = Process.Start(recovery) ?? throw new InvalidOperationException("无法启动更新恢复程序。");
        }
        releaseGuard();
        return true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (MainWindow is BlueBox.Desktop.MainWindow window) window.ShutdownCoTasks();
        ReleaseSingleInstanceGuard();
        base.OnExit(e);
        DispatcherUnhandledException -= ReportDispatcherException;
        AppDomain.CurrentDomain.UnhandledException -= ReportDomainException;
        TaskScheduler.UnobservedTaskException -= ReportUnobservedTask;
    }

    private void ReleaseSingleInstanceGuard()
    {
        SingleInstanceGuard? guard = Interlocked.Exchange(ref _singleInstanceGuard, null);
        guard?.Dispose();
    }

    private static void ReportDomainException(object sender, UnhandledExceptionEventArgs e) =>
        DesktopErrorLog.TryWrite(BlindRoundPaths.DefaultState, DesktopErrorSource.AppDomain, e.ExceptionObject as Exception, e.IsTerminating);

    private static void ReportUnobservedTask(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        DesktopErrorLog.TryWrite(BlindRoundPaths.DefaultState, DesktopErrorSource.UnobservedTask, e.Exception, terminating: false);
        e.SetObserved();
    }

    private void ReportDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Window? owner = _interactiveWindowReady && !Dispatcher.HasShutdownStarted ? MainWindow : null;
        bool recoverable = owner is { IsLoaded: true, IsVisible: true } && DesktopErrorLog.CanRecoverUiFailure(e.Exception);
        bool written = DesktopErrorLog.TryWrite(BlindRoundPaths.DefaultState, DesktopErrorSource.Dispatcher, e.Exception, terminating: !recoverable);
        if (!recoverable) return;

        e.Handled = true;
        if (_showingErrorDialog) return;
        _showingErrorDialog = true;
        try
        {
            string message = "本次操作未能完成。请确认相关文件可访问后重试。";
            if (written) message += "\n诊断日志：" + Path.Combine(BlindRoundPaths.DefaultState, "Data", "last-error.log");
            MessageBox.Show(owner!, message, "蓝匣", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally { _showingErrorDialog = false; }
    }
}

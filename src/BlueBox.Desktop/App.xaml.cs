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
        if (e.Args.Contains("--no-semantic") || e.Args.Contains("--rules-only"))
            AppContext.SetSwitch("BlueBox.NoSemantic", true);
        _ = DataJson.Japanese;
        if (e.Args.Length > 0)
        {
            try
            {
                string Argument(string name, string fallback = "") {
                    var i = Array.IndexOf(e.Args, name); return i >= 0 && i + 1 < e.Args.Length ? e.Args[i + 1] : fallback;
                }
                if(e.Args.Contains("--voice-trace-policy")){
                    string policy=Argument("--voice-trace-policy");
                    if(policy!="rules")throw new ArgumentException("语音试读策略必须是 rules。");
                }
                if(e.Args.Contains("--voice-trace-budget")){
                    if(!int.TryParse(Argument("--voice-trace-budget"),out int budget) || budget is <0 or >16)
                        throw new ArgumentException("每句语音试读预算必须介于 0 到 16 次之间。");
                    AppContext.SetData("BlueBox.VoiceBudget",budget);
                }
                string[]? exclusions = null;
                if (e.Args[0] is "--scan" or "--extract" && e.Args.Contains("--exclude-source-list"))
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
                if (e.Args[0] == "--scan")
                {
                    var folder = e.Args.Length > 1 ? e.Args[1] : throw new ArgumentException("缺少目录。");
                    var scan = await Task.Run(() => Scanner(folder).Scan(folder));
                    DataJson.Save(Argument("--report", Path.Combine(AppContext.BaseDirectory, "scan.json")), scan);
                    Shutdown(0); return;
                }
                if (e.Args[0] == "--extract")
                {
                    var folder = e.Args.Length > 1 ? e.Args[1] : throw new ArgumentException("缺少目录。");
                    var output = Argument("--output");
                    if (output.Length == 0) throw new ArgumentException("缺少 --output。");
                    bool scoped = exclusions is { Length: > 0 };
                    if (scoped && Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
                        throw new IOException("应用源路径排除时，请使用空输出目录。");
                    var scan = await Task.Run(() => Scanner(folder).Scan(folder));
                    // Scoped extraction consumes only the inventory-backed YU-RIS plan.
                    var candidate = GameScanner.SelectDefaultExtractionCandidate(scan.Candidates, scoped);
                    if (!scoped) candidate ??= scan.TrialFolder;
                    var result = await ProjectWorkflow.ExtractAsync(candidate ?? throw new InvalidDataException(
                        scoped ? "应用源路径排除的提取需要已识别的 YU-RIS 入口。" : "未找到可提取入口。"),
                        output, !e.Args.Contains("--no-compose"));
                    DataJson.Save(Path.Combine(output, "运行结果.json"), new { status = result.Document.Status,
                        assets = result.Assets.Count, lines = result.Lines.Count, result.Document.MissingDependencies, result.Document.VoiceLinks, result.Document.IndexedVoiceLinks,
                        mainPackages=result.Document.PackageCoverage.Count(p=>!p.Temporary),
                        unreadablePackages=result.Document.PackageCoverage.Count(p=>!p.Temporary && !p.DirectoryReadable),
                        unexportedEntries=result.Document.PackageCoverage.Where(p=>!p.Temporary).Sum(p=>p.Unexported),
                        result.Document.CompositionStatus, compositionOutputs = result.Document.CompositionOutputs.Count,
                        videoMp4=result.Assets.Count(a=>a.VideoMp4.Length>0),
                        videoPreserved=result.Assets.Count(VideoConversionService.IsPreservedOmv),
                        videoFailed=result.Assets.Count(a=>a.VideoIssue.Length>0 && !VideoConversionService.IsPreservedOmv(a)),
                        result.Document.ImageConversionStatus, result.Document.PgdConverted, result.Document.PgdFailed });
                    Shutdown(0); return;
                }
                if (e.Args[0] == "--organize")
                {
                    if(e.Args.Length<2)throw new ArgumentException("缺少项目目录。");
                    string choices=Argument("--review-plan");
                    var checks=choices.Length==0?null:DataJson.Load<Dictionary<string,string>>(choices);
                    var project=ProjectRepository.Open(e.Args[1]);
                    if(ProjectTextService.NeedsVoiceUpgrade(project)){
                        var parsed=await Task.Run(()=>ProjectTextService.Run(project));
                        if(parsed.Errors.Count>0)throw new IOException(parsed.Errors[0]);
                    }
                    var report=await Task.Run(()=>ProjectOrganizer.Run(project,reviewChecks:checks));
                    Shutdown(report.Issues.Count==0 ? 0 : 2);return;
                }
                if (e.Args[0] == "--parse-text")
                {
                    var folder = e.Args.Length > 1 ? e.Args[1] : throw new ArgumentException("缺少项目目录。");
                    var project = await Task.Run(() => ProjectRepository.Open(folder));
                    var report = await Task.Run(() => ProjectTextService.Run(project));
                    if(e.Args.Contains("--organize-results"))await Task.Run(()=>ProjectOrganizer.Run(project));
                    DataJson.Save(Argument("--report", Path.Combine(folder, "诊断", "文案解析运行结果.json")), report);
                    Shutdown(report.Errors.Count == 0 ? 0 : 2); return;
                }
                if (e.Args[0] == "--convert-pgd")
                {
                    var folder = e.Args.Length > 1 ? e.Args[1] : throw new ArgumentException("缺少项目目录。");
                    var project = await Task.Run(() => ProjectRepository.Open(folder));
                    var progressFile = Argument("--progress");
                    IProgress<WorkProgress>? progress = progressFile.Length == 0 ? null
                        : new Progress<WorkProgress>(p => DataJson.Save(progressFile, p));
                    var result = await Task.Run(() => PgdConversionService.Run(project, progress));
                    DataJson.Save(Argument("--report", Path.Combine(folder, "诊断", "PGD转换运行结果.json")), result);
                    Shutdown(result.Failed == 0 ? 0 : 2); return;
                }
                if (e.Args[0] == "--render-demo")
                {
                    RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
                    var target = e.Args.Length > 1 ? e.Args[1] : Path.Combine(AppContext.BaseDirectory, "截图");
                    var window = new MainWindow(true);
                    await window.RenderDemoAsync(target, Argument("--scan-folder"));
                    window.Close(); Shutdown(0); return;
                }
            }
            catch (Exception ex)
            {
                var output = Path.Combine(AppContext.BaseDirectory, "last-command-error.json");
                // Folder verification can launch several command processes in parallel.
                string diagnostic = output + "." + System.Environment.ProcessId;
                try
                {
                    DataJson.Save(diagnostic, new { error = ex.ToString() });
                    File.Move(diagnostic, output, overwrite:true);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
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
        DesktopErrorLog.TryWrite(AppContext.BaseDirectory, DesktopErrorSource.AppDomain, e.ExceptionObject as Exception, e.IsTerminating);

    private static void ReportUnobservedTask(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        DesktopErrorLog.TryWrite(AppContext.BaseDirectory, DesktopErrorSource.UnobservedTask, e.Exception, terminating: false);
        e.SetObserved();
    }

    private void ReportDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Window? owner = _interactiveWindowReady && !Dispatcher.HasShutdownStarted ? MainWindow : null;
        bool recoverable = owner is { IsLoaded: true, IsVisible: true } && DesktopErrorLog.CanRecoverUiFailure(e.Exception);
        bool written = DesktopErrorLog.TryWrite(AppContext.BaseDirectory, DesktopErrorSource.Dispatcher, e.Exception, terminating: !recoverable);
        if (!recoverable) return;

        e.Handled = true;
        if (_showingErrorDialog) return;
        _showingErrorDialog = true;
        try
        {
            string message = "本次操作未能完成。请确认相关文件可访问后重试。";
            if (written) message += "\n可在蓝匣目录的 Data\\last-error.log 查看诊断。";
            MessageBox.Show(owner!, message, "蓝匣", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally { _showingErrorDialog = false; }
    }
}

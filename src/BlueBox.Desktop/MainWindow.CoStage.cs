using System.IO;
using System.Windows;
using Microsoft.Win32;
using BlueBox.Core;

namespace BlueBox.Desktop;

public partial class MainWindow
{
    private CoTaskPolicy? _previewTask;
    private CoStageStorage.Preview? _stagePreview;
    private bool _clearingCoStage;
    private CancellationTokenSource? _recoveringStage;
    internal Task CoStageOperation { get; private set; } = Task.CompletedTask;

    private static string StageSize(long size) => size >= 1L << 30
        ? $"{size / (double)(1L << 30):N2} GiB" : size is > 0 and < 10486
            ? $"< 0.01 MiB（{size:N0} 字节）" : $"{size / (double)(1 << 20):N2} MiB";

    private string[] ProtectedCoPaths() => _settingsStore.Read().Recent
        .SelectMany(r => new[] { r.Root, r.SourceRoot, r.IndexRoot ?? "" }).ToArray();

    private async Task ShowStageUsageAsync(CoTaskPolicy task)
    {
        bool isTrace = IsTraceGranted(task.Snapshot());
        void TraceCleaned(string message)
        {
            CoStageUsage.Text = message;
            CoRecoverCurrent.Visibility = Visibility.Collapsed;
            CoStageClear.Visibility = Visibility.Visible;
            CoStageClear.IsEnabled = false;
        }
        CoStagePanel.Visibility = Visibility.Visible;
        _stagePreview = null;
        CoStageClear.IsEnabled = false;
        CoRecoverCurrent.Visibility = Visibility.Collapsed;
        CoStageUsage.Text = "正在检查本次任务的临时缓存…";
        try
        {
            var preview = await Task.Run(() => CoStageStorage.Measure(_stateRoot, task, ProtectedCoPaths()));
            if (_previewTask != task) return;
            if (isTrace && (!preview.Exists || (preview.Files == 0 && preview.Info?.Protected != true && preview.Info?.Published != true)))
            {
                TraceCleaned("只读探测临时环境已自动清理。");
                return;
            }
            _stagePreview = preview;
            string size = $"{preview.Files:N0} 个文件 · {StageSize(preview.Bytes)}";
            // The preview is logical size. Only the final link check during removal can estimate freed bytes.
            CoStageUsage.Text = preview.Info switch
            {
                { Protected: true } => $"临时缓存受保护 · {size}。项目尚未保存或未通过核对，请先尝试恢复。",
                { Published: true } => $"项目已保存，可安全清理临时缓存 · {size}。",
                _ when preview.Exists => $"临时缓存 · {size}。清理后将无法继续使用这些临时文件。",
                _ => "本次任务没有临时缓存。"
            };
            bool protect = preview.Info?.Protected == true;
            CoRecoverCurrent.Visibility = protect ? Visibility.Visible : Visibility.Collapsed;
            CoStageClear.Visibility = protect ? Visibility.Collapsed : Visibility.Visible;
            CoStageClear.IsEnabled = preview.Exists && !protect;
        }
        catch (Exception e) when (CoStageStorage.Expected(e))
        {
            if (_previewTask != task) return;
            if (isTrace && BlindRoundPaths.Current != null) TraceCleaned("只读探测临时环境由沙箱自动回收。");
            else CoStageUsage.Text = "无法确认临时缓存是否安全，已停用清理。";
        }
    }

    private void ShowCoRecoveryResult(bool current, string message, string? details = null)
    {
        CoRecoveryResult.Text = string.IsNullOrEmpty(details) ? message : $"{message}\n{details}";
        if (!current) return;
        CoCurrentRecoveryResult.Text = message;
        CoCurrentRecoveryResult.Visibility = Visibility.Visible;
    }

    private void RecoverStage(object sender, RoutedEventArgs e)
    {
        bool current = sender == CoRecoverCurrent;
        if (_renderMode || _coHostClosed || _clearingCoStage || !CanStartAction || _coTaskPreparation != null ||
            BlindRoundPaths.Current != null || CoTaskController is { } task &&
            (task.HasActiveWriter || task.Snapshot().State is CoTaskState.PendingDecision or CoTaskState.Active or CoTaskState.Finalizing))
        {
            ShowCoRecoveryResult(current, "请在普通模式中等待当前任务完全结束后再恢复。");
            return;
        }
        if (current && (_stagePreview?.Info?.Protected != true || _previewTask != CoTaskController)) return;
        CoStageOperation = RecoverStageAsync(current ? _stagePreview!.Stage : null);
    }

    private async Task RecoverStageAsync(string? stage)
    {
        using var cancellation = new CancellationTokenSource();
        _recoveringStage = cancellation;
        bool current = stage != null;
        void Report(string text, string? details = null) => ShowCoRecoveryResult(current, text, details);
        _clearingCoStage = true;
        CoRecoverHistory.IsEnabled = CoRecoverCurrent.IsEnabled = CoStageClear.IsEnabled = false;
        try
        {
            string parent = Path.Combine(_stateRoot, "Data", "co-tasks");
            if (stage == null)
            {
                if (!Directory.Exists(parent)) { Report("没有可恢复的临时缓存。"); return; }
                var select = new OpenFolderDialog { InitialDirectory = parent, Title = "选择要恢复的任务缓存文件夹" };
                if (select.ShowDialog(this) != true) return;
                stage = select.FolderName;
            }
            foreach (string path in ProtectedCoPaths().Where(p => p.Length > 0)) AgentPaths.KeepDisjoint(stage, path);
            Report("正在检查缓存和项目保存状态…");
            var info = await Task.Run(() => CoStageRecovery.Inspect(_stateRoot, stage));
            if (_closeRequested) return;
            Report(info.Published ? "项目已保存，无需重复恢复。" : info.Protected
                ? "临时缓存已保留。请核对恢复位置和恢复方式。" : "缓存里没有可以恢复的项目。", info.Reason);
            if (info.Published && !info.Registered)
            {
                if (MessageBox.Show(this, $"项目已保存。若之前已允许加入资源库，可以在此重试，不会重复创建项目。\n{info.ProjectPath}\n\n继续吗？",
                    "重新加入资源库", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                var retry = await Task.Run(() => CoStageRecovery.Restore(_stateRoot, stage, info.ProjectPath,
                    info.ExternalOnly, project => _settingsStore.Register(project), cancellation.Token));
                new CoTaskHistory(_stateRoot, stage, info.ProjectPath).Result(retry,
                    register: retry.Status != "already-published", registrationOnly: true);
                Report(retry.Registered ? "已加入资源库。" : retry.Status == "already-published"
                    ? "此前未允许加入资源库，原项目已保留。" : "加入资源库失败。请检查项目位置以及资源库是否正在使用。",
                    $"{retry.Status} · {info.ProjectPath}");
                if (retry.Registered) RefreshLibraryFromStore();
                return;
            }
            if (!info.Protected || info.Published) return;
            var folder = new OpenFolderDialog { Title = "选择恢复位置（可选择另一块磁盘，将新建独立项目目录）" };
            if (folder.ShowDialog(this) != true) { Report("已取消恢复，原缓存已保留。"); return; }
            string target = AgentPaths.Output(Path.Combine(folder.FolderName, "蓝匣恢复_" + Path.GetFileName(stage)), true);
            AgentPaths.KeepDisjoint(Path.Combine(_stateRoot, "Data"), target);
            foreach (string path in ProtectedCoPaths().Where(p => p.Length > 0)) AgentPaths.KeepDisjoint(target, path);
            for (var folderPath = new DirectoryInfo(folder.FolderName); folderPath != null; folderPath = folderPath.Parent)
                if (File.Exists(Path.Combine(folderPath.FullName, "bluebox.project.json")))
                    throw new InvalidDataException();
            if (Directory.Exists(target)) { Report("目标文件夹已存在，请先查看是否已有项目，或换一个保存位置。"); return; }
            bool external = info.ExternalOnly;
            string reason = info.Reason;
            while (!_closeRequested)
            {
                string mode = external ? "按外部文件导入。仅检查素材和剧本原件，不恢复台词及语音关联，项目不会标为已通过蓝匣来源核验。" : "重新核对原件并恢复项目。";
                if (MessageBox.Show(this, $"{reason}\n\n{mode}\n缓存位置　{stage}\n新建项目　{target}\n\n确认后将新建项目并加入资源库，保留原缓存。是否继续？",
                    "确认恢复方式与目标位置", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                { Report("已取消恢复，原缓存已保留。"); return; }
                Report("正在重新核对文件，完成前请勿关闭蓝匣…");
                var result = await Task.Run(() => CoStageRecovery.Restore(_stateRoot, stage, target, external,
                    project => _settingsStore.Register(project), cancellation.Token));
                new CoTaskHistory(_stateRoot, stage, target).Result(result, register: true);
                if (result.Status == "external-required" && !external)
                {
                    reason = "原游戏文件缺失或已变化，蓝匣无法确认素材的原始来源。";
                    external = true;
                    continue;
                }
                string message = result.Status switch
                {
                    "completed" => (external ? "已按外部文件导入项目" : "已核对并恢复项目") +
                        (result.Registered ? "，并加入资源库。" : "，请检查是否已加入资源库。"),
                    "publication-needs-review" or "already-published" => "发现已有项目或保存记录，请先检查项目，避免重复创建。",
                    "verification-failed" => "核对失败。请检查文件是否缺失或被替换，缓存已保留。",
                    _ when result.Written => "项目已保存。请检查是否已加入资源库，避免重复创建。",
                    _ when result.ErrorCategory == "disk-space-low" => "磁盘空间不足，请清理其他文件或换一个保存位置。缓存已保留。",
                    _ => "无法恢复，原缓存已保留。请检查游戏文件、磁盘空间和文件夹权限。"
                };
                Report(message, $"{result.Status} · {result.FailedStage} · {result.ErrorCategory}\n{target}");
                if (result.Registered) RefreshLibraryFromStore();
                if (_previewTask is { } preview && stage == _stagePreview?.Stage) await ShowStageUsageAsync(preview);
                break;
            }
        }
        catch (Exception error) when (CoStageStorage.Expected(error) || error is System.Security.Cryptography.CryptographicException)
        {
            Report("恢复未完成。请检查文件夹是否属于本次任务、是否被占用、磁盘空间是否充足。请保留临时缓存。");
        }
        finally
        {
            _recoveringStage = null;
            _clearingCoStage = false;
            CoRecoverHistory.IsEnabled = CoRecoverCurrent.IsEnabled = true;
            CoStageClear.IsEnabled = _stagePreview is { Exists: true, Info.Protected: false };
        }
    }

    private void ClearCoStage(object sender, RoutedEventArgs e)
    {
        if (_coHostClosed || _clearingCoStage || _previewTask is not { } task || _stagePreview is not { Exists: true } preview ||
            task != CoTaskController || task.TerminalStage == null || !CoStageClear.IsEnabled) return;
        CoStageOperation = ClearCoStageAsync(task, preview);
    }

    private async Task ClearCoStageAsync(CoTaskPolicy task, CoStageStorage.Preview preview)
    {
        _clearingCoStage = true;
        CoStageClear.IsEnabled = false;
        CoTaskBegin.SetCurrentValue(IsEnabledProperty, false);
        CoStageUsage.Text = "正在检查并清理本次任务的临时缓存…";
        try
        {
            long released = await Task.Run(() => CoStageStorage.Clear(_stateRoot, task, preview, ProtectedCoPaths()));
            task.History?.Cleared(preview.Files, released);
            if (_previewTask != task) return;
            _stagePreview = null;
            CoStageUsage.Text = $"已清理 {preview.Files:N0} 个临时文件，预计释放 {StageSize(released)}。仍在其他位置使用的文件不计入释放空间。";
        }
        catch (Exception e) when (CoStageStorage.Expected(e))
        {
            if (_previewTask != task) return;
            await ShowStageUsageAsync(task);
            if (_previewTask == task) CoStageUsage.Text = "清理未完成，文件夹有变化、被占用或未通过安全检查。" + CoStageUsage.Text;
        }
        finally
        {
            _clearingCoStage = false;
            if (_previewTask == task) CoTaskBegin.SetCurrentValue(IsEnabledProperty, CanStartAction);
        }
    }
}

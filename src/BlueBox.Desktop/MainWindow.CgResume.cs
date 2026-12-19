using System.Diagnostics;
using System.Windows;
using BlueBox.Core;

namespace BlueBox.Desktop;

public partial class MainWindow
{
    private bool _cgResumeAvailable;
    private CancellationTokenSource? _cgInspection;
    internal Task CgInspection { get; private set; } = Task.CompletedTask;
    internal Task CgResumeOperation { get; private set; } = Task.CompletedTask;

    // Borrow vertical padding from the workspace while this banner is on screen.
    // The six-row resource viewport and the independently scrollable notes keep their space.
    private void CgResumeVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        bool compact = (bool)e.NewValue;
        WorkspaceHeaderRow.Height = new GridLength(compact ? 54 : 80);
        WorkspaceArea.Margin = compact ? new Thickness(28, 8, 28, 8) : new Thickness(28, 23, 28, 12);
    }

    private void BindCgResume(ProjectSession? session)
    {
        _cgInspection?.Cancel();
        _cgResumeAvailable = CgResumeStart.IsEnabled = false;
        CgResumeBanner.Visibility = Visibility.Collapsed;
        CgResumeTag.Clear();
        CgResumeStart.Content = "继续合成剩余 CG";
        if (session is not { Document.Imported: false } ||
            session.Document.CoExtraction is not { IntakeVerification: "host-verified",
                HostEvidence.CgCoverage: { } coverage }) return;

        if (coverage.PendingSelection is { } pending)
        {
            CgResumeBanner.Visibility = Visibility.Visible;
            _cgResumeAvailable = pending.Choices().Any() && session.Document.CoExtraction.HostEvidence.PendingCgSources != null;
            CgResumeStart.Content = "选择 CG 来源";
            CgResumeSummary.Text = _cgResumeAvailable
                ? $"CG 待选来源 · 可核对 {pending.Choices().Count()} 组目录后继续，暂缓会保留待办。"
                : "CG 目录冲突，项目内没有可复核的组合。请在共解任务中核对来源后补充。";
            RefreshProjectActionAvailability();
            return;
        }
        if (coverage.RemainingPlans <= 0) return;
        CgResumeBanner.Visibility = Visibility.Visible;
        CgResumeSummary.Text = CgCount(coverage.UniqueImages, coverage.RemainingPlans) + " · 正在估算磁盘用量…";
        CgInspection = InspectCgAsync(session);
    }

    private static string CgCount(int completed, int remaining) =>
        $"已合成 {completed:N0} / {(long)completed + remaining:N0} 张 CG · 剩余 {remaining:N0} 张";

    private async Task InspectCgAsync(ProjectSession session)
    {
        using var source = new CancellationTokenSource();
        _cgInspection = source;
        try
        {
            var info = await Task.Run(() => ProjectCgResumeService.Inspect(session.Root, source.Token), source.Token);
            if (source.IsCancellationRequested || _closeRequested || !ReferenceEquals(_session, session)) return;
            CgResumeSummary.Text = CgCount(info.Completed, info.Remaining) +
                $"（预计约 {StageSize(info.EstimatedBytes)}，当前卷可用 {StageSize(info.FreeBytes)}）";
            _cgResumeAvailable = info.Remaining > 0;
            if (!_cgResumeAvailable) CgResumeBanner.Visibility = Visibility.Collapsed;
            RefreshProjectActionAvailability();
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!source.IsCancellationRequested && ReferenceEquals(_session, session))
                CgResumeSummary.Text = "无法检查项目内 CG，请重新打开项目。" + error.Message;
        }
        finally
        {
            if (ReferenceEquals(_cgInspection, source)) _cgInspection = null;
        }
    }

    private void StartCgResume(object sender, RoutedEventArgs e)
    {
        if (!CanChangeProject || !_cgResumeAvailable || CurrentPage != WorkspacePage.Results ||
            _session is not { Document.Imported: false } session) return;
        CoHxCatalogPair? choice = null;
        if (session.Document.CoExtraction?.HostEvidence?.CgCoverage?.PendingSelection is { } pending)
        {
            choice = ChooseCgSource(pending, inProject: true);
            if (choice == null || !ReferenceEquals(_session, session) || !CanChangeProject) return;
        }
        CgResumeOperation = ResumeCgAsync(session, CgResumeTag.Text.Trim(), choice);
    }

    private void PauseCgResume(object sender, RoutedEventArgs e)
    {
        CgResumePause.IsEnabled = false;
        CgResumeSummary.Text = "正在暂停合成，保留已提交的批次…";
        _taskCancellation?.Cancel();
    }

    private async Task ResumeCgAsync(ProjectSession displayed, string tag, CoHxCatalogPair? choice)
    {
        using var source = new CancellationTokenSource();
        _taskCancellation = source;
        Busy(true);
        CgResumeOptions.Visibility = Visibility.Collapsed;
        CgResumePause.Visibility = CgResumeBar.Visibility = Visibility.Visible;
        CgResumePause.IsEnabled = true;
        CgResumeBar.IsIndeterminate = true;
        CgResumeSummary.Text = "正在核验项目内的目录表、图层原件和已有 CG…";
        var watch = Stopwatch.StartNew();
        var progress = new Progress<CgResumeProgress>(step =>
        {
            if (!ReferenceEquals(_taskCancellation, source) || source.IsCancellationRequested) return;
            CgResumeBar.IsIndeterminate = step.BatchTotal == 0;
            CgResumeBar.Maximum = Math.Max(1, step.BatchTotal);
            CgResumeBar.Value = step.BatchCompleted;
            if (step.Verifying)
            {
                CgResumeSummary.Text = $"正在核验项目内的 CG 原件和已有成图 {step.BatchCompleted:N0}/{step.BatchTotal:N0}" +
                    $" · 耗时 {watch.Elapsed:hh\\:mm\\:ss}";
                return;
            }
            CgResumeSummary.Text = CgCount(step.Completed, step.Remaining) +
                $" · 本批 {step.BatchCompleted}/{step.BatchTotal} · 复用 {step.Reused:N0} 张" +
                $" · 新增 {step.Added:N0} 张 {StageSize(step.AddedBytes)} · 耗时 {watch.Elapsed:hh\\:mm\\:ss}";
        });
        string message;
        bool keepTag = true;
        try
        {
            var result = await Task.Run(() => ProjectCgResumeService.Resume(displayed.Root,
                tagFilter: tag.Length == 0 ? null : tag, maxImages: 64, progress: progress, token: source.Token,
                expectedProjectId: displayed.Document.ProjectId, catalogChoice: choice));
            keepTag = result.Status != "completed" || result.Added == 0 && result.Reused == 0;
            message = result.Status switch
            {
                "cancelled" => "已暂停，已提交的批次可继续使用",
                "disk-space-low" => "磁盘空间不足，请释放空间后继续合成",
                _ when tag.Length > 0 && result.Added == 0 && result.Reused == 0 => "未找到匹配的 CG 标签，请检查前缀",
                _ when tag.Length > 0 => "指定标签的 CG 续合完成",
                _ when result.Remaining > 0 => "部分 CG 尚未合成，可继续",
                _ => "CG 续合完成"
            };
            message += $" · 新增 {result.Added:N0} 张 {StageSize(result.AddedBytes)} · 复用 {result.Reused:N0} 张" +
                $" · 剩余 {result.Remaining:N0} 张 · 耗时 {watch.Elapsed:hh\\:mm\\:ss}";
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { message = "已暂停，已提交的批次可继续使用。"; }
        catch (Exception error) { message = "CG 续合中止，请核对项目原件与目录表。" + error.Message; }

        // An interrupted batch may follow several committed ones. Reopen even after cancellation,
        // using a fresh token so the pause request cannot discard the newly published assets.
        _taskCancellation = null;
        CgResumePause.IsEnabled = false;
        CgResumeBar.IsIndeterminate = true;
        CgResumeSummary.Text = "正在刷新 CG 与资源列表…";
        try
        {
            if (_closeRequested || !ReferenceEquals(_session, displayed)) return;
            var current = await Task.Run(() => ProjectRepository.OpenForBrowse(displayed.Root));
            if (current.Document.Imported || current.Document.ProjectId != displayed.Document.ProjectId)
                throw new InvalidDataException("项目已被替换，请重新打开。");
            bool added = current.Assets.Count > displayed.Assets.Count;
            await RefreshDisplayedSessionAsync(displayed, current, true, added ? "group:CG" : _filter);
            if (keepTag && ReferenceEquals(_session, current)) CgResumeTag.Text = tag;
            if (added && ReferenceEquals(_session, current))
            {
                CategoryPicker.SelectedItem = "CG";
                var previous = displayed.Assets.Select(asset => asset.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (AssetList.Items.OfType<AssetRecord>().FirstOrDefault(asset => !previous.Contains(asset.Id)) is { } first)
                {
                    AssetList.SelectedItem = first;
                    AssetList.ScrollIntoView(first);
                }
            }
        }
        catch (Exception error)
        {
            _cgResumeAvailable = false;
            CgResumeSummary.Text = "刷新失败，请关闭项目后重新打开。" + error.Message;
            message += " · " + CgResumeSummary.Text;
        }
        finally
        {
            CgResumeOptions.Visibility = Visibility.Visible;
            CgResumeBar.Visibility = CgResumePause.Visibility = Visibility.Collapsed;
            Busy(false);
            if (!_closeRequested) StatusText.Text = message;
        }
    }
}

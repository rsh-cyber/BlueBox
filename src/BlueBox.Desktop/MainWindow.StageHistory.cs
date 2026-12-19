using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;

namespace BlueBox.Desktop;

public partial class MainWindow
{
    private bool CanCheckHistory => !_renderMode && !_closeRequested && !_coHostClosed && !CoTaskRestartBusy() &&
        CanStartAction && BlindRoundPaths.Current == null;

    private void InspectHistoryStages(object sender, RoutedEventArgs e)
    {
        if (!CanCheckHistory) { CoRecoveryResult.Text = "请在普通模式下等待当前任务结束。"; return; }
        CoStageOperation = ReviewHistoryAsync(null);
    }

    private void HistoryStageSelected(object sender, SelectionChangedEventArgs e)
    {
        if (CoHistoryPicker.SelectedItem is not CoStageStorage.HistoryRow row) return;
        CoHistorySummary.Text = Description(row);
        CoHistoryClear.IsEnabled = row.CanClear && !_clearingCoStage;
    }

    private static string Description(CoStageStorage.HistoryRow row)
    {
        if (row.Snapshot is not { } preview) return row.Reason;
        string project = preview.Info?.ProjectPath is { Length: > 0 } source ? "\n正式项目　" + source : "";
        return $"{preview.Files:N0} 个文件 · 逻辑大小 {StageSize(preview.Bytes)} · 独占空间约 {StageSize(preview.ExclusiveBytes ?? 0)}" +
            $"\n暂存目录　{preview.Stage}{project}\n{row.Reason}。共享硬链接不计入独占空间。";
    }

    private void ClearHistoryStage(object sender, RoutedEventArgs e)
    {
        if (!CanCheckHistory || CoHistoryPicker.SelectedItem is not CoStageStorage.HistoryRow { CanClear: true } selected) return;
        if (MessageBox.Show(this, Description(selected) + "\n\n确认仅删除本次任务的缓存？无法撤销，正式项目会保留。",
            "确认清理选中缓存", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes ||
            !CanCheckHistory || !ReferenceEquals(CoHistoryPicker.SelectedItem, selected)) return;
        CoStageOperation = ReviewHistoryAsync(selected);
    }

    private async Task ReviewHistoryAsync(CoStageStorage.HistoryRow? clear)
    {
        using var cancellation = new CancellationTokenSource();
        _recoveringStage = cancellation;
        _clearingCoStage = true;
        CoHistoryInspect.IsEnabled = CoHistoryClear.IsEnabled = CoHistoryPicker.IsEnabled = false;
        CoHistoryPanel.Visibility = Visibility.Visible;
        CoHistorySummary.Text = clear == null ? "正在按任务检查历史缓存…" : "正在核对正式项目与缓存原件…";
        CoHistoryPicker.ItemsSource = null;
        CoRecoveryResult.Text = "";
        try
        {
            if (clear != null)
            {
                long released = await Task.Run(() => CoStageStorage.ClearHistory(_stateRoot, clear,
                    _settingsStore.Read().Recent, cancellation.Token));
                var preview = clear.Snapshot!;
                new CoTaskHistory(_stateRoot, preview.Stage, preview.Info!.ProjectPath).Cleared(preview.Files, released);
                CoRecoveryResult.Text = $"已清理所选缓存，预计释放 {StageSize(released)}。";
                if (_stagePreview?.Stage == preview.Stage)
                {
                    _stagePreview = null;
                    CoStageClear.IsEnabled = false;
                    CoStageUsage.Text = "本次任务的缓存已经清理。";
                }
            }
            var rows = await Task.Run(() => CoStageStorage.History(_stateRoot, _settingsStore.Read().Recent, cancellation.Token));
            CoHistoryPicker.ItemsSource = rows;
            if (rows.Length > 0) CoHistoryPicker.SelectedIndex = 0;
            else CoHistorySummary.Text = "没有找到历史任务缓存。";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            CoHistorySummary.Text = "已停止缓存检查。";
        }
        catch (Exception error) when (CoStageStorage.Expected(error))
        {
            CoHistorySummary.Text = "检查或清理中止。请确认项目完整、没有未完成的事务且缓存未被占用，再点“查看历史缓存占用”。";
        }
        finally
        {
            _clearingCoStage = false;
            _recoveringStage = null;
            CoHistoryInspect.IsEnabled = CoHistoryPicker.IsEnabled = true;
            CoHistoryClear.IsEnabled = CoHistoryPicker.SelectedItem is CoStageStorage.HistoryRow { CanClear: true };
        }
    }
}

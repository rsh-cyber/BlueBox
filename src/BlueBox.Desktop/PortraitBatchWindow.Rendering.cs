using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BlueBox.Core;
using Microsoft.Win32;

namespace BlueBox.Desktop;

public partial class PortraitBatchWindow
{
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _previewCancellation;
    private CancellationTokenSource? _batchCancellation;
    private Task _previewTask = Task.CompletedTask;
    private Task _batchTask = Task.CompletedTask;
    private string? _writtenOutput;
    private bool _closeRequested;
    private bool _isClosed;

    internal BatchPortraitResult? LastResult { get; private set; }
    internal bool HasActiveExport => _batchCancellation != null;
    internal event Action<BatchPortraitResult>? BatchCompleted;

    private void QueuePreview()
    {
        _previewCancellation?.Cancel();
        BatchPreviewImage.Source = null;
        BatchPreviewMeta.ToolTip = null;
        var sample = _plan?.Jobs.FirstOrDefault();
        if (sample == null)
        {
            BatchPreviewMeta.Text = "选定可组合的图层后显示样图。";
            return;
        }

        BatchPreviewMeta.Text = "正在生成样图…";
        var request = new CancellationTokenSource();
        _previewCancellation = request;
        _previewTask = RenderPreviewAsync(_previewTask, sample, BatchAutoSortBox.IsChecked == true, request);
    }

    private async Task RenderPreviewAsync(Task previous, BatchPortraitJob job, bool autoSort, CancellationTokenSource request)
    {
        CancellationToken token = request.Token;
        try
        {
            // Join the previous preview before using memory for a new raster.
            await previous;
            await Task.Delay(100, token);
            var preview = await Task.Run(() =>
            {
                using var cache = new BatchPortraitRenderCache(DecodeWithDesktop);
                var layers = autoSort
                    ? MultiLayerPortraitComposer.AutoSortLayers(job.Layers, layer => cache.OpaqueWeight(layer, token))
                    : job.Layers;
                using var png = new MemoryStream(cache.RenderPng(layers, token), writable: false);
                return ImageTools.Load(png);
            }, token);
            if (token.IsCancellationRequested || _isClosed) return;
            BatchPreviewImage.Source = preview;
            BatchPreviewMeta.Text = $"{preview.PixelWidth} × {preview.PixelHeight} 像素 · {job.Layers.Count} 个图层";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (CanReport(error))
        {
            if (token.IsCancellationRequested || _isClosed) return;
            BatchPreviewMeta.Text = $"样图生成失败：{error.Message}";
            BatchPreviewMeta.ToolTip = BatchPreviewMeta.Text;
        }
        finally
        {
            if (ReferenceEquals(_previewCancellation, request)) _previewCancellation = null;
            request.Dispose();
        }
    }

    private static PgdRaster DecodeWithDesktop(string path, CancellationToken token) =>
        ProjectComposition.RunOnStaAsync(ct =>
        {
            var image = ImageTools.LoadPortraitLayer(path, ct);
            var source = image.Format == PixelFormats.Bgra32
                ? image : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
            int stride = checked(4 * source.PixelWidth);
            byte[] pixels = new byte[checked(stride * source.PixelHeight)];
            ct.ThrowIfCancellationRequested();
            source.CopyPixels(pixels, stride, 0);
            ct.ThrowIfCancellationRequested();
            return new PgdRaster { Width = source.PixelWidth, Height = source.PixelHeight, Bgra = pixels };
        }, token).GetAwaiter().GetResult();

    private void ChangeOutputPath(object sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        UpdateOutputPathPrompt();
        UpdateRunControls();
    }

    private void UpdateOutputPathPrompt()
    {
        if (string.IsNullOrWhiteSpace(BatchOutputPathBox.Text)) SetStatus("请选择输出目录。");
        else if (LastResult == null) SetStatus("");
    }

    private void ChooseOutput(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择批量拼接输出目录" };
        if (Directory.Exists(BatchOutputPathBox.Text)) dialog.InitialDirectory = BatchOutputPathBox.Text;
        if (dialog.ShowDialog(this) == true) BatchOutputPathBox.Text = dialog.FolderName;
    }

    private void StartBatch(object sender, RoutedEventArgs e)
    {
        if (_closeRequested || _batchCancellation != null ||
            _plan is not { ExceedsLimit: false, Jobs.Count: > 0 } plan ||
            string.IsNullOrWhiteSpace(BatchOutputPathBox.Text)) return;

        var cancellation = new CancellationTokenSource();
        _batchCancellation = cancellation;
        UpdateRunControls();
        BatchProgressBar.Value = 0;
        SetStatus($"准备生成 {plan.Jobs.Count} 张 PNG…");
        _batchTask = RunBatchAsync(plan, BatchOutputPathBox.Text.Trim(), BatchAutoSortBox.IsChecked == true, cancellation);
    }

    private async Task RunBatchAsync(BatchPortraitPlan plan, string output, bool autoSort, CancellationTokenSource cancellation)
    {
        CancellationToken token = cancellation.Token;
        try
        {
            try { await _previewTask.WaitAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            using var cache = new BatchPortraitRenderCache(DecodeWithDesktop);
            var progress = new Progress<WorkProgress>(work =>
            {
                if (!ReferenceEquals(_batchCancellation, cancellation) || _closeRequested) return;
                BatchProgressBar.Value = work.Percent;
                if (!string.IsNullOrEmpty(work.Message))
                {
                    _writtenOutput = Path.GetFullPath(output);
                    BatchOpenOutputButton.IsEnabled = true;
                }
                if (!token.IsCancellationRequested)
                    SetStatus($"已处理 {work.Current} / {work.Total} 个组合。");
            });
            var result = await BatchPortraitComposer.ExecuteAsync(plan, output, cache.RenderPng, autoSort, cache.OpaqueWeight,
                directory => BatchPortraitComposer.ValidateProjectOutputDirectory(_project, directory), progress, token);
            LastResult = result;
            if (result.Succeeded > 0) _writtenOutput = result.OutputDirectory;
            if (!_isClosed)
            {
                BatchProgressBar.Value = result.Total == 0 ? 0 :
                    (result.Cancelled ? result.Succeeded + result.Failed : result.Total) * 100d / result.Total;
                string summary = $"{(result.Cancelled ? "已取消" : "已完成")}，成功 {result.Succeeded} 张，" +
                    $"失败 {result.Failed} 张，跳过 {result.Skipped} 张。";
                SetStatus(result.Errors.Count > 0 ? summary + Environment.NewLine + result.Errors[0] : summary,
                    summary + Environment.NewLine + string.Join(Environment.NewLine, result.Errors.Take(10)));
            }
            BatchCompleted?.Invoke(result);
        }
        catch (Exception error) when (CanReport(error))
        {
            if (!_isClosed) SetStatus(error.Message);
        }
        finally
        {
            _batchCancellation = null;
            cancellation.Dispose();
            if (!_isClosed) UpdateRunControls();
        }
    }

    private void CancelBatch(object sender, RoutedEventArgs e)
    {
        _batchCancellation?.Cancel();
        SetStatus("正在取消批量拼接…");
        UpdateRunControls();
    }

    private void OpenOutput(object sender, RoutedEventArgs e)
    {
        if (_writtenOutput == null) return;
        try
        {
            if (!Directory.Exists(_writtenOutput)) throw new DirectoryNotFoundException("输出目录已不存在。");
            using var process = Process.Start(new ProcessStartInfo(_writtenOutput) { UseShellExecute = true });
        }
        catch (Exception error) when (CanReport(error) || error is Win32Exception) { SetStatus(error.Message); }
    }

    private void SetStatus(string text, string? detail = null)
    {
        BatchStatusText.Text = text;
        BatchStatusText.ToolTip = detail ?? text;
    }

    private void UpdateRunControls()
    {
        bool idle = _batchCancellation == null && !_closeRequested;
        BatchModePicker.IsEnabled = BatchOutputPathBox.IsEnabled = BatchChooseOutputButton.IsEnabled =
            BatchAutoSortBox.IsEnabled = BatchFixedLayersBox.IsEnabled = idle;
        BatchStartButton.IsEnabled = idle && _plan is { ExceedsLimit: false, Jobs.Count: > 0 } &&
            !string.IsNullOrWhiteSpace(BatchOutputPathBox.Text);
        BatchCancelButton.IsEnabled = !_closeRequested && _batchCancellation is { IsCancellationRequested: false };
        BatchOpenOutputButton.IsEnabled = !_closeRequested && _writtenOutput != null;
    }

    private static bool CanReport(Exception error) => error is IOException or UnauthorizedAccessException or
        InvalidDataException or FormatException or ArgumentException or NotSupportedException or InvalidOperationException;

    internal void CancelAndClose() => _ = CancelAndCloseAsync();

    internal Task CancelAndCloseAsync()
    {
        if (!_closeRequested && !_isClosed) Close();
        return _closed.Task;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;
        e.Cancel = !_batchTask.IsCompleted || !_previewTask.IsCompleted;
        if (_closeRequested) return;
        _closeRequested = true;
        _previewCancellation?.Cancel();
        _batchCancellation?.Cancel();
        if (e.Cancel)
        {
            SetStatus("正在取消并关闭窗口…");
            UpdateRunControls();
            _ = CloseWhenIdleAsync();
        }
    }

    private async Task CloseWhenIdleAsync()
    {
        try { await Task.WhenAll(_batchTask, _previewTask); }
        catch (Exception) { /* CompleteCloseAsync observes the same tasks and logs faults. */ }
        finally
        {
            await Dispatcher.Yield(DispatcherPriority.Normal);
            if (!_isClosed) Close();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        _previewCancellation?.Cancel();
        _batchCancellation?.Cancel();
        base.OnClosed(e);
        _ = CompleteCloseAsync();
    }

    private async Task CompleteCloseAsync()
    {
        try { await Task.WhenAll(_batchTask, _previewTask); }
        catch (OperationCanceledException) { }
        catch (Exception error) { Trace.TraceError("批量立绘任务关闭时发生异常。{0}", error); }
        finally { _closed.TrySetResult(); }
    }
}

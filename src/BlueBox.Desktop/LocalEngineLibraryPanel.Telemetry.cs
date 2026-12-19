using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;

namespace BlueBox.Desktop;

public partial class LocalEngineLibraryPanel
{
    private static readonly DependencyPropertyKey CanShareRecipePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(CanShareRecipe), typeof(bool), typeof(LocalEngineLibraryPanel), new PropertyMetadata(false));
    public static readonly DependencyProperty CanShareRecipeProperty = CanShareRecipePropertyKey.DependencyProperty;

    private TelemetryOutbox? _recipeOutbox;
    private CancellationToken _telemetryLifetimeToken;
    internal Task PendingTelemetryEnqueue { get; private set; } = Task.CompletedTask;

    public bool CanShareRecipe => (bool)GetValue(CanShareRecipeProperty);
    public Func<LocalEngineRecord, string, (bool Confirmed, string? UserNote)>? ConfirmShareRecipe { get; set; }
    internal event EventHandler? TelemetryQueueChanged;

    internal void ConfigureTelemetry(TelemetryOutbox outbox, CancellationToken lifetimeToken)
    {
        _recipeOutbox = outbox;
        _telemetryLifetimeToken = lifetimeToken;
        SetValue(CanShareRecipePropertyKey, !lifetimeToken.IsCancellationRequested);
    }

    private async void ShareRecipeClicked(object sender, RoutedEventArgs e)
    {
        if (!CanAct || !CanShareRecipe || _telemetryLifetimeToken.IsCancellationRequested ||
            _portableRoot is not { } root || _recipeOutbox is not { } outbox ||
            sender is not Button { Tag: EngineRow row, IsEnabled: true } || !ConfirmedIds.Contains(row.Record.Id)) return;

        SetValue(CanShareRecipePropertyKey, false);
        var token = _telemetryLifetimeToken;
        string failure = "无法生成脱敏配方预览。请核对本机引擎记录后重试。";
        SetRecipeShareStatus("正在生成脱敏配方预览…");
        try
        {
            var store = new LocalEngineStore(root);
            string id = row.Record.Id;
            (TelemetryEventEnvelope Preview, string Json) prepared;
            try
            {
                prepared = await Task.Run(() =>
                {
                    var envelope = TelemetrySanitizer.CreateLocalEngineRecipe(store, id, token: token);
                    return (envelope, TelemetryReviewDialog.Format(envelope));
                }, token);
            }
            catch (InvalidDataException error)
            {
                string explanation = TelemetrySanitizer.GetRecipePreviewFailure(error) switch
                {
                    TelemetryRecipePreviewFailure.RecordUnavailable => "本机引擎记录已变动或未通过签章校验。请刷新本机引擎库后重试。",
                    TelemetryRecipePreviewFailure.RedactionRejected => "投稿预览脱敏校验失败。" + TelemetrySanitizer.GetRecipePreflightIssue(error).Message,
                    _ => failure
                };
                if (!token.IsCancellationRequested) SetRecipeShareStatus(explanation, error: true);
                return;
            }
            var (preview, json) = prepared;
            token.ThrowIfCancellationRequested();
            var (confirmed, note) = ConfirmShareRecipe?.Invoke(row.Record, json) ?? TelemetryReviewDialog.Show(Window.GetWindow(this),
                "提交到发件箱", "请核对下方将加入发件箱的配方 JSON。配方已移除本地路径、确认签章和签章密钥。附言最多 500 字。", json,
                confirmButtonText: "移动到发件箱", footerHint: "发件箱在设置中的反馈与改进，可以将经验传递给蓝匣官方，感谢支持");
            token.ThrowIfCancellationRequested();
            if (!confirmed)
            {
                SetRecipeShareStatus(null);
                return;
            }

            string? userNote = string.IsNullOrWhiteSpace(note) ? null : note;
            if (userNote != null)
            {
                try { _ = TelemetrySanitizer.ValidateAndSerialize(preview with { UserNote = userNote }); }
                catch (InvalidDataException)
                {
                    SetRecipeShareStatus("请删去附言中的本地路径、凭据或其他敏感内容，并将附言限制在 500 字内后重试。", error: true);
                    return;
                }
            }

            failure = "本机引擎记录未通过复核。请刷新本机引擎库并重新确认配方内容。";
            var approved = await Task.Run(() => TelemetrySanitizer.ConfirmLocalEngineRecipe(store, id, preview, userNote, token), token);
            token.ThrowIfCancellationRequested();
            failure = "无法写入发件箱。请在「设置 → 反馈与改进」查看后重试。";
            SetRecipeShareStatus("正在将配方写入发件箱…");
            var enqueue = Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return outbox.EnqueueRecipe(approved);
            }, token);
            PendingTelemetryEnqueue = enqueue;
            bool queued = await enqueue;
            if (token.IsCancellationRequested) return;
            SetRecipeShareStatus(queued ? "已移入发件箱，请在「设置 → 反馈与改进」查看或发送。"
                : "发件箱未接收这条配方。请刷新队列后重试。", error: !queued);
            if (queued) TelemetryQueueChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (IsStoreError(error))
        {
            if (!token.IsCancellationRequested) SetRecipeShareStatus(failure, error: true);
        }
        finally
        {
            if (!_stopping && !token.IsCancellationRequested) SetValue(CanShareRecipePropertyKey, true);
        }
    }

    private void SetRecipeShareStatus(string? status, bool error = false) => UpdateStatus(EngineRecipeShareStatus, status, error);
}

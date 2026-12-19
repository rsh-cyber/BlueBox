using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BlueBox.Core;

namespace BlueBox.Desktop;

public partial class LocalEngineLibraryPanel : UserControl
{
    private string? _portableRoot;
    private EngineRow[] _confirmed = [];
    private CancellationTokenSource? _cancellation;
    private Task _operation = Task.CompletedTask;
    private bool _stopping;

    public LocalEngineLibraryPanel() => InitializeComponent();

    public Func<LocalEngineRecord, bool>? ConfirmDeleteRecord { get; set; }
    public Func<LocalEngineRecord, LocalEngineRecord, bool>? ConfirmRollbackRecord { get; set; }
    internal int PendingCount { get; private set; }
    internal IReadOnlySet<string> ConfirmedIds { get; private set; } = new HashSet<string>(StringComparer.Ordinal);
    internal event EventHandler? InventoryLoaded;

    internal void Configure(string portableRoot) => _portableRoot = portableRoot;

    internal Task WaitForOperationAsync() => _operation;

    internal async Task RefreshAsync(bool requested = false)
    {
        // A caller may need a new snapshot after an external change, even if a read is already in flight.
        while (!_stopping && !_operation.IsCompleted) await _operation;
        if (_stopping || _portableRoot is not { } root) return;
        await (_operation = RunAsync(root, "正在读取本机引擎库…", "读取本机引擎库失败",
            success: requested ? "已刷新本机引擎库。" : null));
    }

    internal Task StopAsync()
    {
        _stopping = true;
        _cancellation?.Cancel();
        SetValue(CanShareRecipePropertyKey, false);
        return _operation;
    }

    private async void RefreshClicked(object sender, RoutedEventArgs e)
    {
        if (CanAct) await RefreshAsync(requested: true);
    }

    private async void ConfirmClicked(object sender, RoutedEventArgs e)
    {
        if (!CanAct || sender is not Button { Tag: EngineRow row, IsEnabled: true }) return;
        await ChangeAsync("正在复核源封包与项目证据…", "确认写入失败", (store, token) =>
        {
            string? warning = null;
            var confirmed = store.ConfirmProposal(row.Record, row.Current?.Id, token, message => warning = message);
            return $"已写入本机引擎库 · {confirmed.Name}" + (warning == null ? "" : "。" + warning);
        });
    }

    private async void RejectClicked(object sender, RoutedEventArgs e)
    {
        if (!CanAct || sender is not Button { Tag: LocalEngineRecord record, IsEnabled: true }) return;
        await ChangeAsync("正在忽略提案…", "忽略提案失败", (store, token) => store.RejectProposal(record.Id, token)
            ? $"已忽略提案 · {record.Name}" : "这条提案已不在待确认清单中。");
    }

    private async void DeleteClicked(object sender, RoutedEventArgs e)
    {
        if (!CanAct || sender is not Button { Tag: LocalEngineRecord record, IsEnabled: true }) return;
        bool confirmed = ConfirmDeleteRecord?.Invoke(record) ??
            (Window.GetWindow(this) is { } owner && MessageBox.Show(owner,
                $"删除「{record.Name}」的本机引擎记录？后续扫描和提取将停止使用此规则。",
                "删除本机引擎记录", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
        if (!confirmed || !CanAct) return;
        await ChangeAsync("正在删除本机引擎记录…", "删除记录失败", (store, token) => store.DeleteRecord(record.Id, token)
            ? $"已删除本机引擎记录 · {record.Name}" : "这条记录已从本机引擎库移除。");
    }

    private async void RollbackClicked(object sender, RoutedEventArgs e)
    {
        if (!CanAct || sender is not Button { Tag: EngineRow row, IsEnabled: true } ||
            row.Previous is not { } previous || row.Record.LineageId is not { } lineage) return;
        var current = row.Record;
        bool confirmed = ConfirmRollbackRecord?.Invoke(current, previous) ??
            (Window.GetWindow(this) is { } owner && MessageBox.Show(owner,
                $"将「{current.Name}」从 v{current.Revision} 回退至「{previous.Name}」v{previous.Revision}？\n" +
                $"谱系编号 {lineage}\n命中过当前版本的目录需要重新扫描。",
                "回退本机引擎上一版", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
        if (!confirmed || !CanAct) return;
        LocalEngineRecord? restored = null;
        await ChangeAsync("正在复核历史版本…", "回退失败", (store, token) =>
        {
            restored = store.RollbackLineage(lineage, current.Id, previous.Id, token);
            return $"已回退至 v{restored.Revision} · {restored.Name}";
        });
        // If the write committed but the following inventory read failed, the replaced ID is still known.
        if (!_stopping && restored != null && ConfirmedIds.Contains(current.Id))
        {
            ConfirmedIds = ConfirmedIds.Where(id => id != current.Id).Append(restored.Id).ToHashSet(StringComparer.Ordinal);
            InventoryLoaded?.Invoke(this, EventArgs.Empty);
        }
    }

    private bool CanAct => IsEnabled && !_stopping && _cancellation == null;

    private Task ChangeAsync(string progress, string failure, Func<LocalEngineStore, CancellationToken, string> change) =>
        _portableRoot is { } root ? _operation = RunAsync(root, progress, failure, change) : Task.CompletedTask;

    private async Task RunAsync(string root, string progress, string failure,
        Func<LocalEngineStore, CancellationToken, string>? change = null, string? success = null)
    {
        using var source = new CancellationTokenSource();
        _cancellation = source;
        RefreshEnginesButton.IsEnabled = EngineLists.IsEnabled = false;
        SetStatus(progress);
        string? changed = null;
        try
        {
            var (inventory, history) = await Task.Run(() =>
            {
                var store = new LocalEngineStore(root);
                changed = change?.Invoke(store, source.Token);
                var inventory = store.List(source.Token);
                IReadOnlyList<LocalEngineRecord> history = [];
                if (inventory.Confirmed.Any(record => record.Revision > 1))
                {
                    var warnings = inventory.Warnings.ToList();
                    try { history = store.ReadHistory(lineageId: null, token: source.Token, warning: warnings.Add); }
                    catch (Exception error) when (IsStoreError(error))
                    {
                        warnings.Add($"读取本机引擎历史失败。{error.Message}");
                    }
                    if (warnings.Count != inventory.Warnings.Count) inventory = inventory with { Warnings = warnings };
                }
                return (inventory, history);
            }, source.Token);
            if (_stopping) return;
            ShowInventory(inventory, history);
            SetStatus(changed ?? success);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception error) when (IsStoreError(error))
        {
            if (!_stopping) SetStatus(changed == null ? $"{failure}。{error.Message}" : $"{changed}。刷新清单失败。{error.Message}", error: true);
        }
        finally
        {
            _cancellation = null;
            if (!_stopping) RefreshEnginesButton.IsEnabled = EngineLists.IsEnabled = true;
        }
    }

    private static bool IsStoreError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or
        ArgumentException or System.Text.Json.JsonException or WaitHandleCannotBeOpenedException;

    private void ShowInventory(LocalEngineInventory inventory, IReadOnlyList<LocalEngineRecord> history)
    {
        var currentByLineage = inventory.Confirmed.Where(record => record.LineageId != null)
            .ToDictionary(record => record.LineageId!, StringComparer.Ordinal);
        var historyById = history.ToDictionary(record => record.Id, StringComparer.Ordinal);
        var pending = inventory.Pending.OrderByDescending(record => record.CreatedUtc)
            .Select(record => new EngineRow(record, record.LineageId is { } lineage ? currentByLineage.GetValueOrDefault(lineage) : null)).ToArray();
        _confirmed = inventory.Confirmed.OrderByDescending(record => record.ConfirmedUtc)
            .Select(record => new EngineRow(record, previous: Previous(record))).ToArray();
        PendingEngineList.ItemsSource = pending;
        PendingEngineEmpty.Visibility = pending.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EngineLibraryWarningList.ItemsSource = inventory.Warnings;
        EngineLibraryWarningList.Visibility = inventory.Warnings.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ApplySearch();
        PendingCount = pending.Length;
        ConfirmedIds = inventory.Confirmed.Select(record => record.Id).ToHashSet(StringComparer.Ordinal);
        InventoryLoaded?.Invoke(this, EventArgs.Empty);

        LocalEngineRecord? Previous(LocalEngineRecord record)
        {
            string? id = record.RetainedPredecessor?.Id ?? record.SupersedesId;
            int expectedRevision = record.RetainedPredecessor?.Revision ?? record.Revision - 1;
            return id != null && historyById.TryGetValue(id, out var previous) &&
                previous.Revision == expectedRevision && previous.LineageId == record.LineageId ? previous : null;
        }
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (ConfirmedEngineList != null && ConfirmedEngineEmpty != null) ApplySearch();
    }

    private void ApplySearch()
    {
        string query = LocalEngineSearchBox.Text.Trim();
        string hex = string.Concat(query.Where(character => !char.IsWhiteSpace(character)));
        if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
        var matches = query.Length == 0 ? _confirmed : _confirmed.Where(row => row.Matches(query, hex)).ToArray();
        ConfirmedEngineList.ItemsSource = matches;
        ConfirmedEngineEmpty.Text = _confirmed.Length == 0 ? "暂无已收录本机引擎" : "没有匹配的本机引擎";
        ConfirmedEngineEmpty.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetStatus(string? status, bool error = false) => UpdateStatus(EngineLibraryStatus, status, error);

    private static void UpdateStatus(TextBlock block, string? status, bool error)
    {
        block.Text = status ?? "";
        block.Visibility = status == null ? Visibility.Collapsed : Visibility.Visible;
        if (error) block.Foreground = Brushes.DarkRed;
        else block.ClearValue(TextBlock.ForegroundProperty);
    }

    private sealed class EngineRow(LocalEngineRecord record, LocalEngineRecord? current = null, LocalEngineRecord? previous = null)
    {
        public LocalEngineRecord Record { get; } = record;
        public LocalEngineRecord? Current => current;
        public LocalEngineRecord? Previous { get; } = previous;
        public string Identity => $"{Record.EngineId} · {TypeLabel(Record.ExecutionKind)}";
        public string Lineage => current != null
            ? $"[更新已有引擎 · {Record.LineageId} · v{current.Revision} → v{current.Revision + 1}]"
            : (Record.LineageId is { } lineage ? $"谱系编号 {lineage}" : "确认后分配谱系编号") + $" · v{Record.Revision}";
        public string Signature => $"{string.Join(" / ", Record.Extensions)}\n{DescribeSignature(Record)}";
        public string? SubmissionWarning { get; } = record.ConfirmedUtc == null ? TelemetrySanitizer.CheckRecipeShareabilityWarning(record) : null;
        public Visibility SubmissionWarningVisibility => SubmissionWarning == null ? Visibility.Collapsed : Visibility.Visible;
        public string Verification => Record.VerificationSummary() +
            (Record.Verification.Quality is { Conflicts: > 0 } ? " · 需修订后再确认" :
                Record.ConfirmedUtc == null ? " · 待人工确认" : " · 已确认") +
            (Record.VerifiedSamples?.Count is > 1 and var samples ? $" · 已核验样本 {samples:N0} 份" : "");
        public string NetAdded => Record.BoundSnapshotId is not null and not "ingest"
            ? $"本次净增 资产 +{Record.Verification.NetAddedAssets:N0} / 台词 +{Record.Verification.NetAddedDialogue:N0}" : "";
        public Visibility NetAddedVisibility => NetAdded.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        public string Comparison { get; } = current == null ? "" : Compare(current, record);
        public Visibility ComparisonVisibility => Comparison.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        public string RegressionWarning { get; } = DescribeRegression(current, record);
        public Visibility RegressionVisibility => RegressionWarning.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        public string ConfirmLabel => current == null ? "确认写入本机引擎库" : "确认覆盖升级";
        public string ConfirmAccessibleName => $"{ConfirmLabel} {Record.Name}";
        public string RollbackLabel => Previous == null ? "" : $"回退至 v{Previous.Revision}";
        public Visibility RollbackVisibility => Previous == null ? Visibility.Collapsed : Visibility.Visible;
        public Visibility ShareRecipeVisibility => Record is { ConfirmedUtc: not null, ConfirmSeal.Length: > 0 }
            ? Visibility.Visible : Visibility.Collapsed;
        public string ConfirmedTime => Record.ConfirmedUtc is { } time ? $"确认于 {time.ToLocalTime():yyyy-MM-dd HH:mm zzz}" : "";
        public Visibility ConfirmedTimeVisibility => Record.ConfirmedUtc.HasValue ? Visibility.Visible : Visibility.Collapsed;
        public string Details => string.Join("\n\n", new[] { Record.Summary, Record.AlgorithmNotes, string.Join("\n", Record.CompanionHints) }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        public Visibility DetailsVisibility => Record.Summary.Length > 0 || Record.AlgorithmNotes.Length > 0 || Record.CompanionHints.Length > 0
            ? Visibility.Visible : Visibility.Collapsed;

        internal bool Matches(string query, string hex) => Record.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            Record.LineageId?.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
            Record.EngineId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            Record.Extensions.Any(extension => extension.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
            hex.Length > 0 && Record.MagicHex?.Contains(hex, StringComparison.OrdinalIgnoreCase) == true;

        private static string DescribeSignature(LocalEngineRecord record)
        {
            string anchor = record.MagicAnchor switch
            {
                "tail" => "文件尾倒数",
                "pe-overlay" => "PE 附带数据偏移",
                _ => "文件头偏移"
            };
            return $"魔数 0x{record.MagicHex} · {anchor} 0x{record.MagicOffset:X}";
        }

        private static string Compare(LocalEngineRecord current, LocalEngineRecord proposed)
        {
            string mode = TypeLabel(current.ExecutionKind);
            string modeChange = current.ExecutionKind == proposed.ExecutionKind ? $"{mode}（保持一致）" : $"{mode} → {TypeLabel(proposed.ExecutionKind)}";
            string before = DescribeSignature(current);
            string after = DescribeSignature(proposed);
            string signature = before == after ? "签名保持一致" : $"签名 {before} → {after}";
            return $"模式 {modeChange}\n{signature}\n有效资产 {current.Verification.ValidAssets:N0} → {proposed.Verification.ValidAssets:N0} · " +
                $"台词 {current.Verification.ValidDialogue:N0} → {proposed.Verification.ValidDialogue:N0}";
        }

        private static string DescribeRegression(LocalEngineRecord? current, LocalEngineRecord proposed)
        {
            if (current == null) return "";
            long currentOutputs = (long)current.Verification.ValidAssets + current.Verification.ValidDialogue;
            long proposedOutputs = (long)proposed.Verification.ValidAssets + proposed.Verification.ValidDialogue;
            bool fewer = proposedOutputs < currentOutputs;
            bool lessAutomatic = (current.ExecutionKind is "reader-route" or "declarative-archive") && proposed.ExecutionKind == "ai-recipe";
            string? reason = (fewer, lessAutomatic) switch
            {
                (true, true) => "核验产出与自动化程度均下降",
                (true, false) => "核验产出减少",
                (false, true) => "自动化程度下降",
                _ => null
            };
            return reason == null ? "" : $"⚠ 新版{reason}（当前 v{current.Revision}）。请核对是否为有意替换。";
        }

        private static string TypeLabel(string executionKind) => executionKind switch
        {
            "reader-route" => "读取器路由",
            "declarative-archive" => "声明式封包",
            _ => "AI 解码方案"
        };
    }
}

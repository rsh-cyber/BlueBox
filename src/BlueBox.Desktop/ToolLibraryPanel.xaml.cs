using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BlueBox.Core;
using Microsoft.Win32;

namespace BlueBox.Desktop;

public partial class ToolLibraryPanel : UserControl
{
    private const int PageSize = 25;
    private readonly CancellationTokenSource _lifetime = new();
    private string _root = "";
    private bool _configured;
    private ToolDetails? _detail;
    private ToolQuery _query = new(Limit: PageSize);
    private Task _operation = Task.CompletedTask;
    private bool _binding;

    public ToolLibraryPanel() => InitializeComponent();

    public event EventHandler? OpenOutbox;
    internal Func<string, string?>? ChooseExportPath { get; set; }
    internal Func<string, bool>? ConfirmChange { get; set; }

    internal void Configure(string root)
    {
        _root = root;
        if (BlindTestMode.IsActive)
        {
            ToolSource.SelectedIndex = 1;
            ToolSource.IsEnabled = false;
            ToolSource.ToolTip = "盲测仅显示随包官方工具";
        }
        _configured = true;
    }

    internal Task StopAsync()
    {
        _lifetime.Cancel();
        return _operation;
    }

    internal Task RefreshAsync() => RunAsync((library, token) =>
        LoadPageAsync(library, CurrentFilter(), token, _detail?.Tool.Id));

    private ToolQuery CurrentFilter()
    {
        string text = ToolSearch.Text.Trim();
        return new(Query: text.Length == 0 ? null : text,
            Source: (ToolSource.SelectedItem as ComboBoxItem)?.Tag as string,
            Semantic: UseSemantic.IsChecked == true && text.Length > 0, Limit: PageSize);
    }

    private async void RefreshClicked(object sender, RoutedEventArgs e) => await RefreshAsync();
    private async void SearchClicked(object sender, RoutedEventArgs e) => await SearchAsync();
    private async void SourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_configured) await SearchAsync();
    }

    private async void SearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SearchAsync();
    }

    private Task SearchAsync() =>
        RunAsync((library, token) => LoadPageAsync(library, CurrentFilter(), token));

    private async void PreviousClicked(object sender, RoutedEventArgs e) => await ChangePageAsync(-PageSize);
    private async void NextClicked(object sender, RoutedEventArgs e) => await ChangePageAsync(PageSize);

    private Task ChangePageAsync(int delta) =>
        RunAsync((library, token) => LoadPageAsync(library, _query with { Offset = Math.Max(0, _query.Offset + delta) }, token));

    private async Task LoadPageAsync(ToolLibrary library, ToolQuery query, CancellationToken token, string? select = null)
    {
        ClearDetail();
        ToolList.ItemsSource = null;
        Paging.Visibility = NoTools.Visibility = Visibility.Collapsed;
        ToolCount.Text = query.Query == null ? "正在读取工具…" : "正在搜索工具…";
        var result = await Task.Run(() => library.Search(query, token), token);
        token.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(result.Guidance)) Notice(result.Guidance);
        if (result.Items.Count == 0 && query.Offset > 0)
        {
            await LoadPageAsync(library, query with { Offset = 0 }, token, select);
            return;
        }

        _query = query;
        string mode = result.SemanticStatus switch
        {
            "enabled" => " · 关键词与本地 E5",
            "unavailable" => " · E5 不可用，已按关键词搜索",
            _ when query.Query != null => " · 关键词搜索",
            _ => ""
        };
        ToolCount.Text = $"共 {result.Total} 个工具{mode}";
        var rows = result.Items.Select(item => new ToolRow(item, query.Query != null)).ToArray();
        NoTools.Text = query.Source == "local" && query.Query == null
            ? "暂无本机工具。Agent 保存的工具会出现在这里。"
            : "没有匹配项。试试其他关键词或切换来源。";
        NoTools.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        PreviousPage.IsEnabled = query.Offset > 0;
        NextPage.IsEnabled = query.Offset + rows.Length < result.Total;
        Paging.Visibility = result.Total > PageSize ? Visibility.Visible : Visibility.Collapsed;
        PageNumber.Text = $"{query.Offset / PageSize + 1} / {(result.Total + PageSize - 1) / PageSize}";
        _binding = true;
        try
        {
            ToolList.ItemsSource = rows;
            if (select != null) ToolList.SelectedItem = rows.FirstOrDefault(row => row.Item.Id == select);
        }
        finally { _binding = false; }
        if (ToolList.SelectedItem is ToolRow selected)
        {
            ToolList.ScrollIntoView(selected);
            await LoadDetailsAsync(library, selected.Item, token);
        }
    }

    private sealed record ToolRow(ToolCandidate Item, bool IsSearch)
    {
        public string Origin => Item.Source == "local" ? "本机" : "官方";
        public string Context => IsSearch
            ? $"{Item.Runtime} · {Item.Score:0.##} · {string.Join("、", Item.Reasons)}"
            : $"{Item.Id} · {Item.Runtime}";
    }

    private async void ToolSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_binding) return;
        if (ToolList.SelectedItem is not ToolRow row)
        {
            ClearDetail();
            return;
        }
        await RunAsync((library, token) => LoadDetailsAsync(library, row.Item, token));
    }

    private void ClearDetail()
    {
        _detail = null;
        LocalActions.Visibility = SourceCode.Visibility = ToolDetail.Visibility = Visibility.Collapsed;
        ToolHelp.Visibility = Visibility.Visible;
        SourceCode.IsExpanded = false;
        ToolScript.Clear();
    }

    private async Task LoadDetailsAsync(ToolLibrary library, ToolCandidate candidate, CancellationToken token)
    {
        ClearDetail();
        var detail = await Task.Run(() => library.Get(candidate.Id, token), token);
        token.ThrowIfCancellationRequested();
        if (detail.Source != candidate.Source || detail.Revision != candidate.Revision)
            throw new InvalidDataException("工具已变更，请刷新后再查看。");
        _detail = detail;
        var tool = detail.Tool;
        bool local = detail.Source == "local";
        ToolHelp.Visibility = Visibility.Collapsed;
        ToolDetail.Visibility = Visibility.Visible;
        ToolTitle.Text = tool.Name;
        ToolMeta.Text = $"{(local ? "本机" : "官方只读")} · {tool.Id} · 修订 {detail.Revision} · {tool.Category}";
        ToolSummary.Text = tool.Summary;
        ToolUsage.Text = tool.Usage;
        var hints = new List<string>
        {
            $"运行环境　{tool.Runtime}",
            $"依赖　{(tool.Dependencies.Length > 0 ? string.Join("、", tool.Dependencies) : "无额外依赖")}"
        };
        if (tool.Conditions is { } conditions)
        {
            Add("适用阶段", conditions.Stages);
            Add("输入类型", conditions.InputKinds);
            hints.Add("前提　" + conditions.Prerequisite);
            hints.Add("限制　" + conditions.Unsupported);
            hints.Add("写入文件　" + (conditions.WritesFiles ? "是" : "否"));
            hints.Add("核对证据　" + conditions.Evidence);
            hints.Add("下一步　" + conditions.NextStep);
        }
        Add("适用后缀", tool.Extensions);
        Add("引擎提示", tool.EngineHints);
        Add("文件签名", tool.MagicHints);
        Add("标签", tool.Tags);
        ToolHints.Text = string.Join("\n", hints);
        ToolVerification.Text = string.IsNullOrWhiteSpace(tool.LastVerifiedNote)
            ? "暂无验证记录" : $"上次验证　{tool.LastVerifiedNote}";
        if (local)
        {
            ToolScript.Text = detail.Script ?? "";
            LocalActions.Visibility = SourceCode.Visibility = Visibility.Visible;
            if (tool.Id.StartsWith("local~", StringComparison.Ordinal))
            {
                LocalActions.Visibility = Visibility.Collapsed;
                ToolVerification.Text = "历史 ID 与新官方工具冲突。脚本和备份已保留，请复制脚本并使用新 ID 另存。";
            }
            RestoreTool.IsEnabled = detail.HasBackup;
            RestoreTool.ToolTip = detail.HasBackup ? "恢复最近一次修改前的内容" : "没有可恢复的上一版";
        }
        DetailScroll.ScrollToHome();
        void Add(string label, string[] values)
        {
            if (values.Length > 0) hints.Add($"{label}　{string.Join("、", values)}");
        }
    }

    private void OutboxClicked(object sender, RoutedEventArgs e) => OpenOutbox?.Invoke(this, EventArgs.Empty);

    private async void RestoreClicked(object sender, RoutedEventArgs e) => await ChangeToolAsync(restore: true);
    private async void DeleteClicked(object sender, RoutedEventArgs e) => await ChangeToolAsync(restore: false);

    private Task ChangeToolAsync(bool restore)
    {
        if (_detail is not { Source: "local" } detail || (restore && !detail.HasBackup)) return Task.CompletedTask;
        string prompt = restore
            ? $"将「{detail.Tool.Name}」恢复到上一版？当前修订 {detail.Revision} 将成为备份。"
            : $"删除本机工具「{detail.Tool.Name}」及其备份？已确认的发件箱副本仍保留。";
        bool accepted = ConfirmChange?.Invoke(prompt) ?? MessageBox.Show(Window.GetWindow(this), prompt,
            restore ? "恢复上一版" : "删除本机工具", MessageBoxButton.YesNo,
            MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        if (!accepted) return Task.CompletedTask;
        return RunAsync(async (library, token) =>
        {
            string id = detail.Tool.Id;
            ClearDetail();
            await Task.Run(() =>
            {
                if (restore) library.RestoreBackup(id, detail.Revision, token);
                else library.Delete(id, detail.Revision, token);
            }, token);
            token.ThrowIfCancellationRequested();
            await LoadPageAsync(library, _query, token, restore ? id : null);
            Notice(restore ? "已恢复上一版。" : "已删除本机工具。");
        });
    }

    private async void ExportClicked(object sender, RoutedEventArgs e)
    {
        if (_detail is not { Source: "local" } detail) return;
        string? path = ChoosePath($"{detail.Tool.Id}-r{detail.Revision}.json");
        if (path == null) return;
        await RunAsync(async (library, token) =>
        {
            await Task.Run(() =>
            {
                var current = library.Get(detail.Tool.Id, token);
                if (current.Source != "local" || current.Revision != detail.Revision)
                    throw new InvalidDataException("工具已变更，请刷新后重新导出。");
                CommunityToolSubmission.ExportJson(_root, path, JsonSerializer.Serialize(current, DataJson.Options));
            }, token);
            Notice("已导出工具及源码。此文件供本机使用，对外分享前请检查敏感内容。");
        });
    }

    private async void SubmitClicked(object sender, RoutedEventArgs e)
    {
        if (_detail is not { Source: "local" } detail) return;
        await RunAsync(async (_, token) =>
        {
            var service = new CommunityToolSubmission(_root);
            var preview = await Task.Run(() => service.Preview(detail.Tool.Id, detail.Revision, token), token);
            token.ThrowIfCancellationRequested();
            if (!IsVisible) return;
            string size = $"{preview.SizeBytes:N0} 字节";
            if (!preview.CanQueue)
            {
                Notice("投稿超过 32 KiB，无法入队。可离线导出或精简后重新预览。");
                if (!TelemetryReviewDialog.ReviewTool(this, preview.Json,
                    $"本次投稿 {size}，超过 32 KiB。可以将完整内容保存到本机，不会发送。", "离线导出")) return;
                string? path = ChoosePath($"投稿-{detail.Tool.Id}-r{detail.Revision}.json");
                if (path == null) return;
                await Task.Run(() => service.Export(preview, path, token), token);
                Notice("已离线导出完整投稿，未入队。");
                return;
            }
            if (!TelemetryReviewDialog.ReviewTool(this, preview.Json,
                $"投稿包含工具说明和脚本文本，共 {size}。请先检查内容是否可分享，移除个人信息、游戏数据及凭据。",
                "确认加入发件箱")) return;
            bool added = await Task.Run(() => service.Confirm(preview, token), token);
            Notice(added
                ? "已加入发件箱。请到「工具投稿发件箱」手动发送。投稿副本不会随本机工具更新。"
                : "未重复入队。请检查同一修订的投稿记录及发件箱容量。");
        });
    }

    private string? ChoosePath(string fileName)
    {
        if (ChooseExportPath != null) return ChooseExportPath(fileName);
        var dialog = new SaveFileDialog
        {
            Title = "保存到新的 JSON 文件", FileName = fileName, DefaultExt = ".json",
            Filter = "JSON 文件 (*.json)|*.json", AddExtension = true, OverwritePrompt = false, RestoreDirectory = true
        };
        return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FileName : null;
    }

    private Task RunAsync(Func<ToolLibrary, CancellationToken, Task> work)
    {
        if (!_configured || _lifetime.IsCancellationRequested || !_operation.IsCompleted) return Task.CompletedTask;
        return _operation = RunCoreAsync(work);
    }

    private async Task RunCoreAsync(Func<ToolLibrary, CancellationToken, Task> work)
    {
        ToolWorkspace.IsEnabled = false;
        Notice("");
        try { await work(new ToolLibrary(_root), _lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or InvalidOperationException or NotSupportedException or JsonException or KeyNotFoundException)
        {
            if (ToolList.ItemsSource == null) ToolCount.Text = "工具库未就绪";
            Notice(error.Message);
        }
        finally { ToolWorkspace.IsEnabled = !_lifetime.IsCancellationRequested; }
    }

    private void Notice(string text)
    {
        ToolNotice.Text = text;
        ToolNotice.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}

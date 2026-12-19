using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using Microsoft.Win32;

namespace BlueBox.Desktop;

public partial class IssueProposalPanel : UserControl, IDisposable
{
    private IssueProposalStore store = null!;
    private IssueProposalDelivery delivery = null!;
    private Func<string?> endpoint = null!;
    private Row[] history = [];
    private readonly CancellationTokenSource lifetime = new();
    private Task sending = Task.CompletedTask;
    private bool reviewing;
    internal event Action<int, int>? InventoryChanged;

    private sealed record Row(IssueProposal Proposal, IssueDeliveryInfo? Delivery, string? Failure = null)
    {
        public bool Expanded { get; set; }
        private IssueDraft Draft => Proposal.Draft;
        private IssueEvidence Evidence => Proposal.Evidence;
        private string Category => Draft.Category switch { "bug" => "软件缺陷", "compatibility" => "兼容性", _ => "新需求" };
        public string Identity => $"{Category} · {Evidence.Command} · 版本 {Evidence.AppVersion ?? "未知"} · 第 {Proposal.Revision} 版";
        public string StatusLine => (Proposal.Status switch
        {
            "pending-review" => "待确认", "approved" => "已批准 · 等待重新入队",
            "deferred" => "已延期", "withdrawn" => "已撤回", "rejected" => "已忽略",
            "delivered" => $"已收件 #{Proposal.IssueNumber}",
            "queued" => Delivery?.Status switch
            {
                "retry" => "等待重试", "unconfirmed" => "收件待核实", "rejected" => "收件端拒绝",
                "unsupported" => "收件端暂不支持", "sending" => "正在发送", _ => "待发送"
            },
            _ => "待核实"
        }) + (Proposal.ExportedUtc == null ? "" : " · 已导出");
        public string DeliveryMessage => Failure ?? (Delivery == null ? "" : Delivery.Message +
            (Delivery.NextRetryUtc is { } next ? $"  可重试时间 {next.LocalDateTime:g}" : ""));
        public string Details => $"复现步骤\n{Draft.Reproduction}\n\n影响范围\n{Draft.Impact}\n\n改进建议\n{Draft.ProposedChange}" +
            $"\n\n验收条件\n{Draft.Acceptance}" +
            (Draft.Inference.Length == 0 ? "" : "\n\n推断\n" + Draft.Inference) +
            (Draft.MissingEvidence.Length == 0 ? "" : "\n\n待补证据\n" + Draft.MissingEvidence) +
            $"\n\n{(Evidence.Origin == "observed" ? "本次观测" : "外部导入")} · 引用 {string.Join("、", Draft.EvidenceRefs)}\n" +
            string.Join("\n", Evidence.Facts.Select(f => $"{f.Id}   {f.Name} = {f.Value}")) +
            (Evidence.Missing.Length == 0 ? "" : "\n待补字段  " + string.Join("、", Evidence.Missing));
        private static Visibility Visible(bool show) => show ? Visibility.Visible : Visibility.Collapsed;
        public Visibility DeliveryVisibility => Visible(DeliveryMessage.Length > 0);
        public Visibility SendVisibility => Visible(Proposal.Status == "queued" && Delivery != null && Delivery.Status is not ("rejected" or "sending"));
        public bool CanDelete => Delivery?.Status != "sending";
        public Visibility RecallVisibility => Visible(Proposal.Status == "queued" && Delivery?.Status != "sending");
        public Visibility ReopenVisibility => Visible(Proposal.Status is "withdrawn" or "rejected" or "deferred" or "approved");
        public Visibility ExportVisibility => Visible(Proposal.Status is "approved" or "queued" or "delivered");
        public Visibility PendingActions => Visible(Proposal.Status == "pending-review");
    }

    public IssueProposalPanel() => InitializeComponent();

    internal void Configure(string root, Func<string?> endpoint, HttpMessageHandler? handler = null)
    {
        this.endpoint = endpoint;
        store = new(root);
        delivery?.Dispose();
        delivery = new(root, handler);
    }

    internal Task StopAsync() { lifetime.Cancel(); return sending; }
    public void Dispose() { delivery?.Dispose(); lifetime.Dispose(); }

    private void Message(string text)
    {
        Notice.Text = text;
        Notice.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Guard(Action action)
    {
        if (reviewing || !sending.IsCompleted || lifetime.IsCancellationRequested) return;
        reviewing = true;
        try { action(); }
        catch (Exception error) { Message(error.Message); }
        finally { reviewing = false; }
    }

    private static Row Selected(object sender) => (Row)((Button)sender).DataContext;

    private void Count(IReadOnlyList<IssueProposal> all) =>
        InventoryChanged?.Invoke(all.Count(p => p.Status is "pending-review" or "approved"), all.Count(p => p.Status == "queued"));

    internal void RefreshCounts()
    {
        if (store == null || lifetime.IsCancellationRequested) return;
        try { Count(store.List()); }
        catch (Exception error) { Message(error.Message); }
    }

    private Row Entry(IssueProposal proposal)
    {
        if (proposal.Status != "queued") return new(proposal, null);
        try
        {
            var info = delivery.Get(proposal.ProposalId);
            return new(proposal, info, info == null ? "待发记录缺失，请撤回后重新确认。" : null);
        }
        catch (Exception ex) { return new(proposal, null, ex.Message); }
    }

    private void Reload(string? focus = null)
    {
        var all = store.List();
        Count(all);
        var pending = all.Where(p => p.Status is "pending-review" or "approved").Select(Entry).ToArray();
        history = all.Where(p => p.Status is not ("pending-review" or "approved"))
            .OrderByDescending(p => p.Status == "queued").Select(Entry).ToArray();
        PendingIssueList.ItemsSource = pending;
        PendingEmpty.Visibility = pending.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (focus != null) Search.Clear();
        Filter();
        if (focus == null) return;
        foreach (var list in new[] { PendingIssueList, IssueOutboxList })
            if (list.Items.OfType<Row>().FirstOrDefault(r => r.Proposal.ProposalId == focus) is { } match)
            {
                list.SelectedItem = match;
                list.ScrollIntoView(match);
            }
    }

    private void Filter()
    {
        string term = Search.Text.Trim();
        var matches = history.Where(r => $"{r.Proposal.Draft.Title} {r.Identity} {r.StatusLine}".Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
        IssueOutboxList.ItemsSource = matches;
        OutboxEmpty.Text = term.Length == 0 ? "暂无待发反馈或处理记录" : "没有匹配的反馈";
        OutboxEmpty.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void ShowProposals(JsonElement? report = null, bool outbox = false, string? workbenchSummary = null) => Guard(() =>
    {
        Message("");
        Search.Clear();
        Reload();
        if (report.HasValue) Edit(store.Prepare(report.Value, observed: true), report: report, workbenchSummary: workbenchSummary);
        if (outbox)
        {
            if (history.Length != 0) IssueOutboxList.ScrollIntoView(history[0]);
            Search.Focus();
        }
    });

    internal void RefreshIfIdle() => Guard(() => Reload());
    private void RefreshClicked(object sender, RoutedEventArgs e) => Guard(() => { Reload(); Message("已刷新问题反馈。"); });
    private void SearchChanged(object sender, TextChangedEventArgs e) { if (IsInitialized) Filter(); }

    private void Edit(IssueEvidence evidence, IssueProposal? original = null, JsonElement? report = null, string? workbenchSummary = null)
    {
        var editor = new IssueProposalWindow(store, evidence, original, report, workbenchSummary) { Owner = Window.GetWindow(this) };
        if (editor.ShowDialog() == true)
        {
            Reload(editor.SavedProposalId);
            Message("草稿已保存，请核对后确认。");
        }
    }

    private void EditClicked(object sender, RoutedEventArgs e) => Guard(() =>
    {
        var p = Selected(sender).Proposal;
        Edit(p.Evidence, p);
    });

    private void Import(bool report) => Guard(() =>
    {
        var open = new OpenFileDialog { Filter = "JSON 文件|*.json", Title = report ? "选择蓝匣报告" : "选择反馈草稿" };
        if (open.ShowDialog(Window.GetWindow(this)) != true) return;
        if (report)
        {
            var input = store.ReadReport(open.FileName);
            Edit(store.Prepare(input), report: input);
        }
        else { Reload(store.SubmitFile(open.FileName).ProposalId); Message("已读取反馈草稿。"); }
    });
    private void FromReport(object sender, RoutedEventArgs e) => Import(true);
    private void FromDraft(object sender, RoutedEventArgs e) => Import(false);

    private void ReviewClicked(object sender, RoutedEventArgs e) => Guard(() =>
    {
        var p = Selected(sender).Proposal;
        var change = (string)((Button)sender).Tag;
        Reload(store.Review(p.ProposalId, p.Revision, change).ProposalId);
        Message(change == "pending-review" ? "已移回待确认反馈。" : "已更新反馈状态，可在右侧重新审核。");
    });

    private void ExportClicked(object sender, RoutedEventArgs e) => Guard(() =>
    {
        var p = Selected(sender).Proposal;
        var picker = new SaveFileDialog { Filter = "Markdown|*.md|JSON|*.json", FileName = "问题反馈-" + p.ProposalId[..8], AddExtension = true };
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        Reload(store.Export(p.ProposalId, p.Revision, picker.FileName).ProposalId);
        Message("已在本机导出反馈。");
    });

    private void DeleteClicked(object sender, RoutedEventArgs e) => Guard(() =>
    {
        var row = Selected(sender);
        if (!row.CanDelete) return;
        var p = row.Proposal;
        string effect = p.Status switch
        {
            "delivered" => $"本机收件记录 #{p.IssueNumber} 将被删除，线上已收件的内容不会撤回。",
            "queued" => "本机反馈和待发内容将被删除，之后无法重试。已送达的内容不会撤回。",
            _ => "这份本机反馈将被删除，之后无法重新审核。"
        };
        var body = new StackPanel { Margin = new(22) };
        var prompt = new Window
        {
            Title = "删除记录", Owner = Window.GetWindow(this), Content = body, Width = 438,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false
        };
        body.Children.Add(new TextBlock { Text = "删除这条记录？", FontSize = 18, FontWeight = FontWeights.SemiBold });
        body.Children.Add(new TextBlock { Text = p.Draft.Title, TextWrapping = TextWrapping.Wrap,
            Margin = new(0, 10, 0, 10), MaxHeight = 108, TextTrimming = TextTrimming.CharacterEllipsis });
        body.Children.Add(new TextBlock { Text = effect + "已导出的文件不受影响。此操作无法撤销。",
            TextWrapping = TextWrapping.Wrap, Style = (Style)FindResource("MutedText") });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new(0, 18, 0, 0) };
        var cancel = new Button { Content = "取消", IsCancel = true, IsDefault = true, Margin = new(0, 0, 8, 0) };
        var remove = new Button { Content = "删除记录", Foreground = System.Windows.Media.Brushes.Firebrick };
        cancel.Click += (_, _) => prompt.DialogResult = false;
        remove.Click += (_, _) => prompt.DialogResult = true;
        actions.Children.Add(cancel);
        actions.Children.Add(remove);
        body.Children.Add(actions);
        prompt.Loaded += (_, _) => cancel.Focus();
        if (prompt.ShowDialog() != true) return;
        try { delivery.DeleteRecord(p.ProposalId, p.Revision, p.Status, p.UpdatedUtc); }
        finally { Reload(); }
        Message("已删除这条本机记录。");
    });

    private bool Confirm(IssueDeliveryInfo info, bool send)
    {
        var panel = new DockPanel { Margin = new(18) };
        var dialog = new Window { Owner = Window.GetWindow(this), Title = send ? "确认手动发送" : "确认问题反馈", Width = 750,
            Height = 590, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel };
        var target = new TextBlock { Text = $"{info.Endpoint}\nUTF-8 共 {Encoding.UTF8.GetByteCount(info.Json):N0} 字节 · {(send ? "确认后联网发送下方内容" : "仅保存到本机发件箱，不会联网")}",
            TextWrapping = TextWrapping.Wrap, Margin = new(0,0,0,12) };
        DockPanel.SetDock(target, Dock.Top);
        panel.Children.Add(target);
        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0,12,0,0) };
        var confirm = new Button { Content = send ? "确认联网发送" : "确认加入发件箱", Style = (Style)FindResource("Primary") };
        confirm.Click += (_, _) => dialog.DialogResult = true;
        bar.Children.Add(new Button { Content = "取消", IsCancel = true, Margin = new(0,0,8,0) });
        bar.Children.Add(confirm);
        DockPanel.SetDock(bar, Dock.Bottom);
        panel.Children.Add(bar);
        panel.Children.Add(new TextBox { Text = info.Json, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new(10) });
        return dialog.ShowDialog() == true;
    }

    private void ApproveClicked(object sender, RoutedEventArgs e) => Guard(() =>
    {
        var p = Selected(sender).Proposal;
        var preview = delivery.PreviewApproval(p.ProposalId, p.Revision, endpoint());
        if (!Confirm(preview, false)) return;
        var queued = delivery.ApproveAndEnqueue(preview, endpoint());
        Reload(queued.ProposalId);
        Message("已加入右侧发件箱，尚未联网。核对后可手动发送或离线导出。");
    });

    private void RecallClicked(object sender, RoutedEventArgs e) => Guard(() =>
    {
        var p = Selected(sender).Proposal;
        delivery.Withdraw(p.ProposalId);
        Reload(p.ProposalId);
        Message("已撤回待发反馈，可编辑后重新确认。");
    });

    private void SendClicked(object sender, RoutedEventArgs e) => Guard(() =>
    {
        var row = Selected(sender);
        if (row.Delivery is not { } info || row.Proposal.Revision != info.Revision || !Confirm(info, true)) return;
        sending = SendAsync(info);
    });

    private async Task SendAsync(IssueDeliveryInfo info)
    {
        IssueLists.IsEnabled = false;
        Message("正在发送此反馈…");
        try
        {
            var result = await delivery.SendAsync(info, endpoint(), lifetime.Token);
            if (lifetime.IsCancellationRequested) return;
            Reload(info.ProposalId);
            Message(result.IssueNumber is long n ? $"已收件 #{n}，采纳结果由维护者决定。" : result.Message);
        }
        catch (Exception ex) { if (!lifetime.IsCancellationRequested) Message(ex.Message); }
        finally { IssueLists.IsEnabled = true; }
    }
}

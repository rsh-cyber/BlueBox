using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using BlueBox.Core;
using BlueBox.Core.Workflows;

namespace BlueBox.Desktop;

public partial class MainWindow
{
    internal Func<bool>? ConfirmLegacyRecheck { get; set; }

    private bool CanRestartLegacyProject() => ConfirmLegacyRecheck?.Invoke() ??
        MessageBox.Show(this, "旧项目没有阶段记录。将逐项复核原件并重新整理，继续吗？", "复查旧项目",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void ConfigureRecheckMenu()
    {
        var menu = new ContextMenu { Placement = PlacementMode.Bottom, PlacementTarget = RecheckButton };
        foreach (var (tag, title) in new[]
        {
            ("verify", "核对完成状态"), ("resume", "继续提取并整理"),
            ("retry-failed", "仅重试失败包"), ("repair", "检查资源路径…")
        })
        {
            var action = new MenuItem { Header = title, Tag = tag };
            if (tag == "repair") action.Click += ReviewResourcePaths;
            else action.Click += RecheckProject;
            menu.Items.Add(action);
        }
        RecheckButton.ContextMenu = menu;
        RecheckButton.Content = "复查并补提  ▾";
    }

    private static string DescribeRun(ProjectExtractionResult result) => result.Execution.Action switch
    {
        "needs-resume" => "核对完成，项目仍有缺口。请查看逐包明细或选择继续提取。",
        "no-retryable" => "没有可单独重试的失败包。请核对来源、未完成阶段和配置。",
        "skipped" => $"项目已完整，已核对 {result.Execution.ReusedAssets:N0} 项资源，未重复提取。",
        "retried" or "resumed" => $"已复用 {result.Execution.ReusedAssets:N0} 项，重试 {result.Execution.RetriedPackages:N0} 包 · {result.Project.Document.Status}",
        _ => result.Project.Document.Status + " · " + result.Project.Document.OrganizationStatus
    };

    private async void ReviewResourcePaths(object sender, RoutedEventArgs e)
    {
        if (!CanChangeProject || _session is not { Document.Imported: false } project ||
            !ProjectBrowseView.CanRecheckSource(project)) return;
        Busy(true);
        _taskCancellation = new();
        var token = _taskCancellation.Token;
        try
        {
            StatusText.Text = "正在核对原件路径与内容…";
            var issues = await Task.Run(() => ProjectRepository.PreviewResourceRepairs(project.Root, token), token);
            if (issues.Count == 0) { StatusText.Text = "已登记的原件路径和内容均一致。"; return; }
            StatusText.Text = $"发现 {issues.Count:N0} 项差异，未改动原件。";
            var choice = SelectRepair(issues);
            if (choice == null || !ReferenceEquals(_session, project)) return;
            await Task.Run(() => ProjectRepository.RestoreResourceCopy(project.Root, choice.AssetId, choice.Sha256, token), token);
            var updated = await Task.Run(() => ProjectRepository.OpenForBrowse(project.Root, token), token);
            await RefreshDisplayedSessionAsync(project, updated, false);
            StatusText.Text = "已复制回登记路径，手工调整的文件保持原位。";
        }
        catch (OperationCanceledException) { StatusText.Text = "资源路径检查已取消。"; }
        catch (Exception error) { ShowError(error); }
        finally { _taskCancellation.Dispose(); _taskCancellation = null; Busy(false); }
    }

    private ResourceRepair? SelectRepair(IReadOnlyList<ResourceRepair> issues)
    {
        var dialog = new Window { Owner = this, Title = $"检查资源路径 · {issues.Count:N0} 项差异",
            Width = 720, Height = 480, MinWidth = 480, MinHeight = 320, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var content = new DockPanel { Margin = new Thickness(18) };
        var note = new TextBlock { Text = "选择一项查看原路径和候选。只有内容相同且唯一对应的文件可复制回原路径，手工改名的副本会保留。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,12) };
        var accept = new Button { Content = "复制所选文件到原路径", IsEnabled = false, Padding = new Thickness(10,6,10,6) };
        var close = new Button { Content = "关闭", IsCancel = true, Margin = new Thickness(8,0,0,0), Padding = accept.Padding };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(accept); actions.Children.Add(close);
        var info = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Height = 92,
            Margin = new Thickness(0,10,0,10), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var list = new ListBox { ItemsSource = issues.Select(i => (i.Status switch
        {
            "modified" => "内容已改", "ambiguous" => "多项匹配", "moved" => "唯一匹配", _ => "未找到"
        }) + "　" + i.ExpectedRelativePath).ToArray() };
        ResourceRepair? selected = null;
        list.SelectionChanged += (_, _) =>
        {
            selected = list.SelectedIndex < 0 ? null : issues[list.SelectedIndex];
            accept.IsEnabled = selected is { Status: "moved", Candidates.Length: 1 };
            info.Text = selected == null ? "" : "原路径  " + selected.ExpectedRelativePath +
                "\n候选  " + (selected.Candidates.Length == 0 ? "无" : string.Join("\n", selected.Candidates));
        };
        accept.Click += (_, _) => dialog.DialogResult = true;
        DockPanel.SetDock(note, Dock.Top); DockPanel.SetDock(actions, Dock.Bottom); DockPanel.SetDock(info, Dock.Bottom);
        content.Children.Add(note); content.Children.Add(actions); content.Children.Add(info); content.Children.Add(list);
        dialog.Content = content;
        return dialog.ShowDialog() == true ? selected : null;
    }
}

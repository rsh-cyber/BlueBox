using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using BlueBox.Core;

namespace BlueBox.Desktop;

public partial class MainWindow
{
    private void ShowCgSelectionNotice(CoTaskSnapshot now)
    {
        if (now.PendingCgSelection is not { } pending || now.CgGuidance == null) return;
        CoTaskNotice.Text += "\n" + now.CgGuidance;
        if (now.State != CoTaskState.Active || now.HxCommit?.Written == true || !pending.Choices().Any()) return;
        var link = new Hyperlink(new Run("核对目录来源")) { ToolTip = "对照封包、目录版本和标签匹配数，选择后复制给 AI。" };
        link.Click += (_, _) => ChooseCgSource(pending, inProject: false);
        CoTaskNotice.Inlines.Add(new Run("  "));
        CoTaskNotice.Inlines.Add(link);
    }

    private CoHxCatalogPair? ChooseCgSource(CoHxCatalogPreview preview, bool inProject)
    {
        var panel = new DockPanel { Margin = new Thickness(20) };
        var dialog = new Window
        {
            Title = "选择 CG 来源", Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = Math.Min(690, SystemParameters.WorkArea.Width), Height = Math.Min(460, SystemParameters.WorkArea.Height),
            MinWidth = 400, MinHeight = 300, Content = panel, ShowInTaskbar = false
        };
        var explanation = new TextBlock
        {
            Text = (preview.VersionConflict ? "这些目录的内容存在差异。" : "检测到多份同类目录。") +
                "匹配数只表示两张表共有的标签，不保证都能成图。语言未标注，无法仅凭编码判定。" +
                (inProject ? "请核对版本再合成，暂缓可保留待办。" : "选好后将复制的目录参数发给 AI。暂缓时请告知 AI 先保留待办。"),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
        };
        DockPanel.SetDock(explanation, Dock.Top);
        panel.Children.Add(explanation);
        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        DockPanel.SetDock(controls, Dock.Bottom);
        panel.Children.Add(controls);
        var defer = new Button { Content = "暂缓合成", IsCancel = true, Padding = new Thickness(15, 7, 15, 7) };
        var accept = new Button
        {
            Content = inProject ? "确认来源并合成" : "复制所选参数", IsEnabled = false,
            Style = (Style)FindResource("Primary"), Padding = new Thickness(15, 7, 15, 7), Margin = new Thickness(10, 0, 0, 0)
        };
        controls.Children.Add(defer);
        controls.Children.Add(accept);
        var rows = new StackPanel();
        panel.Children.Add(new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        CoHxCatalogPair? choice = null;
        foreach (var item in preview.Choices().Take(16))
        {
            var list = preview.Candidates.FirstOrDefault(c => c.Kind == "cglist" && c.RelativePath == item.CgListPath);
            var map = preview.Candidates.FirstOrDefault(c => c.Kind == "imagediffmap" && c.RelativePath == item.DiffMapPath);
            if (list == null || map == null) continue;
            var option = new RadioButton
            {
                Margin = new Thickness(4, 8, 6, 10), GroupName = "CgSources", VerticalContentAlignment = VerticalAlignment.Center,
                Content = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = $"匹配 {item.MatchedTags:N0} / {list.EntryCount:N0} 个目录标签 · 差分表 {map.EntryCount:N0} 项\n" +
                        $"目录　{list.Archive}　{list.RelativePath}　{list.Encoding}\n" +
                        $"差分　{map.Archive}　{map.RelativePath}　{map.Encoding}"
                }
            };
            option.Checked += (_, _) => { choice = item; accept.IsEnabled = true; };
            rows.Children.Add(option);
        }
        accept.Click += (_, _) => dialog.DialogResult = true;
        if (dialog.ShowDialog() != true || choice == null) return null;
        if (!inProject)
        {
            string parameters = JsonSerializer.Serialize(new { cgListPath = choice.CgListPath, diffMapPath = choice.DiffMapPath });
            CopyToClipboard(parameters, "已复制目录参数，发给当前 AI 后可继续合成。");
        }
        return choice;
    }
}

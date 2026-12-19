using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BlueBox.Core;
using Microsoft.Win32;

namespace BlueBox.Desktop;

/// <summary>Only a human may choose an earlier workspace. No directory listing reaches the Agent.</summary>
internal sealed class BlindRoundPicker : Window
{
    private readonly TextBox id = new() { MinWidth = 296, Margin = new Thickness(0,0,10,0),
        VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "粘贴简报中的 32 位盲测轮次编号" };
    private readonly string parent;
    internal string? Selected { get; private set; }

    internal BlindRoundPicker(BlindRoundPaths round)
    {
        parent = round.Parent;
        Title = "蓝匣 · 独立盲测";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Brushes.White;
        var stack = new StackPanel { Margin = new Thickness(28), Width = 456 };
        stack.Children.Add(new TextBlock { Text = "开始一次盲测", FontSize = 22, FontWeight = FontWeights.SemiBold });
        stack.Children.Add(new TextBlock { Text = "新建轮次会使用空工作区。要查看已入库的项目或继续同一次测试，请粘贴编号，或选择该轮目录内的 round.json。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,12,0,18) });
        var line = new DockPanel();
        var browse = new Button { Content = "选择轮次文件" };
        browse.Click += Choose;
        DockPanel.SetDock(browse, Dock.Right);
        line.Children.Add(browse);
        line.Children.Add(id);
        stack.Children.Add(line);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0,22,0,0) };
        var close = new Button { Content = "退出", IsCancel = true, Margin = new Thickness(0,0,10,0) };
        var resume = new Button { Content = "继续指定轮次", IsEnabled = false, Margin = new Thickness(0,0,10,0) };
        var fresh = new Button { Content = "新建独立轮次", IsDefault = true };
        id.TextChanged += (_, _) =>
        {
            resume.IsEnabled = Guid.TryParseExact(id.Text.Trim(), "N", out _);
            fresh.IsDefault = string.IsNullOrWhiteSpace(id.Text);
            resume.IsDefault = resume.IsEnabled;
        };
        fresh.Click += (_, _) => { Selected = null; DialogResult = true; };
        resume.Click += (_, _) => { Selected = id.Text.Trim().ToLowerInvariant(); DialogResult = true; };
        actions.Children.Add(close);
        actions.Children.Add(resume);
        actions.Children.Add(fresh);
        stack.Children.Add(actions);
        Content = stack;
    }

    private void Choose(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择本轮目录内的 round.json",
            InitialDirectory = parent, Filter = "轮次标识|round.json",
            CheckFileExists = true, Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;
        string? folder = Path.GetDirectoryName(dialog.FileName);
        if (folder != null && string.Equals(Path.GetDirectoryName(folder), parent, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Path.GetFileName(dialog.FileName), "round.json", StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParseExact(Path.GetFileName(folder), "N", out _))
            id.Text = Path.GetFileName(folder);
        else MessageBox.Show(this, "请使用本份测试包的轮次标识。", Title);
    }
}

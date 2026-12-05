using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task023UiAudit
{
    internal static int Run(string projectFolder, string settingsPath, string reportPath)
    {
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        var window = new MainWindow(true, settingsPath);
        var timings = new Dictionary<string, double>();
        var checks = new Dictionary<string, bool>();
        var watch = Stopwatch.StartNew();
        string played = "", state = "", error = "";
        int metaCount = 0, pictures = 0, audioCount = 0;
        T Control<T>(string name) => (T)window.FindName(name);
        try
        {
            var open = window.OpenProjectAsync(projectFolder);
            Task022BrowseTests.WaitFor(() => open.IsCompleted, 60_000);
            open.GetAwaiter().GetResult();
            timings["openMs"] = watch.Elapsed.TotalMilliseconds;
            var project = window.CurrentSession ?? throw new InvalidOperationException("没有打开提取项目。");
            var list = Control<ListBox>("AssetList");
            var picker = Control<ComboBox>("CategoryPicker");
            var meta = Control<Button>("MetaFilterButton");
            var preview = Control<TextBlock>("PreviewMeta");
            checks["interactiveOpen"] = project.Document.Engine == "Unity" && window.CurrentPage == WorkspacePage.Results;
            checks["metaButton"] = meta.Visibility == Visibility.Visible;
            watch.Restart();
            meta.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            timings["metaFilterMs"] = watch.Elapsed.TotalMilliseconds;
            metaCount = list.Items.Count;
            checks["metaFilter"] = metaCount > 0 && list.Items.Cast<AssetRecord>().All(a => MetaAssets.IsCategory(a.BrowseCategory));
            watch.Restart();
            picker.SelectedItem = "Meta图像";
            timings["metaImageFilterMs"] = watch.Elapsed.TotalMilliseconds;
            pictures = list.Items.Count;
            checks["metaImageFilter"] = pictures > 0 && list.Items.Cast<AssetRecord>().All(a => a.IsImage && a.BrowseCategory == "Meta图像");
            if (pictures > 0) list.SelectedIndex = 0;
            checks["metaImagePreview"] = Control<Image>("PreviewImage").Source != null && preview.Text.Contains("分类依据", StringComparison.Ordinal);
            picker.SelectedItem = "Meta文档";
            if (list.Items.Count > 0) list.SelectedIndex = 0;
            checks["metaDocumentPreview"] = Control<TextBox>("TextPreview") is { Visibility: Visibility.Visible, Text.Length: >0 } &&
                preview.Text.Contains("分类依据", StringComparison.Ordinal);

            var tracks = project.Assets.Where(a => a.Kind == "audio" && a.ArchiveLayout?.Contains("FSB5", StringComparison.Ordinal) == true).ToArray();
            audioCount = tracks.Length;
            var track = tracks.OrderBy(a => a.DecodedSize).First();
            played = track.OriginalName ?? track.Name;
            picker.SelectedItem = track.BrowseCategory;
            list.SelectedItem = track;
            var play = Control<Button>("PlayButton");
            var status = Control<TextBlock>("AudioStatus");
            Task022BrowseTests.WaitFor(() => status.Text.StartsWith("音轨核验通过", StringComparison.Ordinal), 10_000);
            checks["audioPreviewReady"] = play is { IsEnabled: true, Visibility: Visibility.Visible };
            watch.Restart();
            play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Task022BrowseTests.WaitFor(() => status.Text.StartsWith("正在播放", StringComparison.Ordinal) ||
                status.Text.StartsWith("无法内置试听", StringComparison.Ordinal) || status.Text.StartsWith("音轨未通过", StringComparison.Ordinal), 20_000);
            timings["playMs"] = watch.Elapsed.TotalMilliseconds;
            state = status.Text;
            checks["actualPlayback"] = state.StartsWith("正在播放", StringComparison.Ordinal);
            Control<Button>("StopButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            checks["stop"] = status.Text == "已停止。";
            Control<Button>("NavLibrary").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            checks["releaseOnLibrary"] = window.CurrentSession == null && meta.Visibility == Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            error = ex.ToString();
        }
        finally { window.Close(); }
        var tested = new[] { typeof(MainWindow).Assembly.Location, typeof(GameScanner).Assembly.Location }
            .ToDictionary(file => Path.GetFileName(file)!, SafeFiles.HashFile);
        DataJson.Save(reportPath, new { error, timings, checks, metaCount, pictures, audioCount, played, state, tested });
        return error.Length == 0 && checks.Count == 10 && checks.Values.All(v => v) ? 0 : 1;
    }
}

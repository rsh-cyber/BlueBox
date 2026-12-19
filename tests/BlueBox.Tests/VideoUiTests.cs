using System.IO;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class VideoUiTests
{
    public static void Run(string root, Action<string, Action> test)
    {
        test("视频页绑定当前项目，区分可播放 MP4、转换失败和旧结果", () =>
        {
            string folder = Path.Combine(root, "视频界面核验");
            Directory.CreateDirectory(folder);
            var window = new MainWindow(true, Path.Combine(folder, "settings.json"));
            T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
            void Click(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            void Require(bool pass, string message) { if (!pass) throw new Exception(message); }
            try
            {
                Click("NavVideos");
                var videos = Control<ListBox>("VideoList");
                var play = Control<Button>("VideoPlayButton");
                var save = Control<Button>("VideoSaveButton");
                var info = Control<TextBlock>("VideoMessage");
                Require(window.CurrentPage == WorkspacePage.Videos && videos.Items.Count == 0 && !play.IsEnabled, "未打开项目时显示了陈旧条目");

                var avi = new AssetRecord { Name = "片头.avi", Kind = "video", RawPath = Path.Combine(folder, "片头.avi"), VideoMp4 = "新片头.mp4" };
                var failed = new AssetRecord { Name = "片尾.wmv", Kind = "video", RawPath = Path.Combine(folder, "片尾.wmv"), VideoIssue = "视频流损坏" };
                var legacy = new AssetRecord { Name = "预告.mp4", Kind = "video", RawPath = Path.Combine(folder, "预告.mp4") };
                var other = new AssetRecord { Name = "对白.txt", Kind = "script", RawPath = Path.Combine(folder, "对白.txt") };
                foreach (var a in new[] { avi, failed, legacy, other }) File.WriteAllBytes(a.RawPath, [1, 2, 3]);
                string derived = Path.Combine(folder, avi.VideoMp4);
                var sample = Path.Combine(root, "视频测试", "native.mp4");
                if (File.Exists(sample)) File.Copy(sample, derived, true);
                else File.WriteAllBytes(derived, [4, 5, 6]);
                var project = new ProjectSession { Root = folder, Assets = [avi, failed, legacy, other] };
                window.DisplaySession(project);
                Control<ListBox>("AssetList").SelectedItem = failed;
                Click("BrowseVideoButton");
                Require(window.CurrentPage == WorkspacePage.Videos && ReferenceEquals(videos.SelectedItem, failed) &&
                    videos.Items.Count == 3 && info.Text.Contains("视频流损坏") && info.Text.Contains("片尾.wmv") && !play.IsEnabled && !save.IsEnabled &&
                    Control<Button>("VideoRevealButton").IsEnabled, "资源页视频和失败原因未联动");

                videos.SelectedItem = avi;
                Require(play.IsEnabled && save.IsEnabled && info.Text.Contains("新片头.mp4"), "未选择转换输出");
                var screen = Control<MediaElement>("VideoSurface");
                Require(screen.Source == null && !Control<Button>("VideoStopButton").IsEnabled, "选择视频时意外启动播放");
                Click("VideoPlayButton");
                Require(screen.Source?.LocalPath == derived && Equals(play.Content, "暂停") && Control<Button>("VideoStopButton").IsEnabled, "未进入内置 MP4 播放状态");
                Click("VideoPlayButton");
                Require(Equals(play.Content, "继续播放"), "未暂停预览");
                Click("VideoStopButton");
                Require(screen.Source == null && !Control<Button>("VideoStopButton").IsEnabled && Control<Button>("VideoExternalButton").IsEnabled, "停止后未释放媒体或丢失外部播放器入口");
                Click("VideoPlayButton"); Click("NavHelp");
                Require(screen.Source == null, "离开视频页后仍占用媒体");
                Click("NavVideos");
                var exported = Path.Combine(folder, "另存.mp4");
                window.ExportSelectedVideoAsync(exported).GetAwaiter().GetResult();
                Require(File.ReadAllBytes(exported).SequenceEqual(File.ReadAllBytes(derived)), "另存未使用转换后的文件");
                Click("VideoPlayButton"); videos.SelectedItem = legacy;
                Require(screen.Source == null && play.IsEnabled && save.IsEnabled && info.Text.Contains("预告.mp4"), "旧项目原始 MP4 不可用");

                avi.VideoMp4 = "../外部.mp4"; videos.SelectedItem = avi;
                Require(!play.IsEnabled && save.IsEnabled, "越界 MP4 被启用，或可读原视频无法单独导出");

                var imported = new ProjectSession { Root = folder, Document = new() { Imported = true }, Assets = [avi] };
                avi.VideoMp4 = ""; window.DisplaySession(imported); Click("NavVideos");
                Require(!play.IsEnabled && save.IsEnabled && info.Text.Contains("另存"), "旧项目 AVI 缺少单独导出入口");
                var outside = Path.Combine(root, "外部另存.mp4");
                bool rejectsExtension = false, protectsInput = false;
                try { window.ExportSelectedVideoAsync(Path.ChangeExtension(outside, ".avi")).GetAwaiter().GetResult(); }
                catch (InvalidDataException) { rejectsExtension = true; }
                try { window.ExportSelectedVideoAsync(Path.Combine(folder, "替换.mp4")).GetAwaiter().GetResult(); }
                catch (InvalidOperationException) { protectsInput = true; }
                Require(rejectsExtension && protectsInput, "另存路径可绕过 MP4 扩展名或覆盖只读项目");
                var realAvi = Path.Combine(root, "视频测试", "silent.avi");
                if (File.Exists(realAvi))
                {
                    File.Copy(realAvi, avi.RawPath, true);
                    window.ExportSelectedVideoAsync(outside).GetAwaiter().GetResult();
                    var output = File.ReadAllBytes(outside);
                    Require(output.Length > 12 && output.AsSpan(4, 4).SequenceEqual("ftyp"u8) &&
                        SafeFiles.HashFile(realAvi) == SafeFiles.HashFile(avi.RawPath) && avi.VideoMp4.Length == 0,
                        "导入视频单独导出失败，或改动了只读项目");
                }
                window.DisplaySession(new ProjectSession { Root = folder, Document = new() { Title = "无影片项目" } });
                Click("NavVideos");
                Require(videos.Items.Count == 0 && !play.IsEnabled && !save.IsEnabled &&
                    Control<TextBlock>("VideoSummary").Text.Contains("无影片项目"), "切换项目遗留旧视频");
                Click("NavHelp");
                Require(Control<Button>("FormatCatalogButton").Visibility == Visibility.Visible &&
                    File.Exists(Path.Combine(AppContext.BaseDirectory, "格式兼容清单.json")), "兼容清单未随程序提供");
                var library = Path.Combine(AppContext.BaseDirectory, "引擎库");
                Require(Control<Button>("EngineLibraryButton").Visibility == Visibility.Visible &&
                    new[] { "引擎库.html", "引擎库.sqlite3", "封包主签名.json" }.All(f => File.Exists(Path.Combine(library, f))),
                    "引擎库入口或发布资料缺失");
            }
            finally { window.Close(); }
        });
    }
}

using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using Microsoft.Win32;

namespace BlueBox.Desktop;

public partial class MainWindow
{
    private CancellationTokenSource? _videoSaveCancellation;
    private bool _videoPaused;

    private void ShowVideos(object sender, RoutedEventArgs e)
    {
        if (!CanStartAction) return;
        Navigate(WorkspacePage.Videos);
    }

    private void ShowSelectedVideo(object sender, RoutedEventArgs e)
    {
        if (!CanStartAction) return;
        var selected = AssetList.SelectedItem as AssetRecord;
        Navigate(WorkspacePage.Videos);
        if (selected is { Kind: "video" }) VideoList.SelectedItem = selected;
    }

    private void BindVideoProject()
    {
        var videos = _browse?.Videos;
        VideoList.ItemsSource = videos;
        VideoSummary.Text = _session == null ? "先从资源库打开游戏项目，或在“提取资源”选择游戏文件夹。"
            : $"{_session.Document.Title}  ·  {videos?.Count ?? 0:N0} 个视频";
        if (_browse is { UnconvertedAsfVideos: > 0 })
            VideoSummary.Text += $"  ·  {_browse.UnconvertedAsfVideos:N0} 个 ASF/WMV 原件尚未转码";
        if (videos?.Count > 0) VideoList.SelectedIndex = 0;
        UpdateVideoSelection();
    }

    private string ExistingVideoFile(string path, bool relativeOnly)
    {
        if (_session == null || string.IsNullOrWhiteSpace(path)) return "";
        try
        {
            var file = relativeOnly || !Path.IsPathRooted(path) ? SafeFiles.Child(_session.Root, path) : Path.GetFullPath(path);
            if (!SafeFiles.Within(file, _session.Root) || !File.Exists(file)) return "";
            // Project files may be moved or replaced between indexing and browsing.
            for (string? part = file; part != null && SafeFiles.Within(part, _session.Root); part = Path.GetDirectoryName(part))
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) return "";
            return file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return ""; }
        catch (InvalidDataException) { return ""; }
    }

    private string PlayableVideo(AssetRecord asset)
    {
        if (!string.IsNullOrWhiteSpace(asset.VideoIssue)) return "";
        var mp4 = ExistingVideoFile(asset.VideoMp4, true);
        if (asset.ExternalMediaFormat is "wmv" or "asf" && !Path.GetExtension(mp4).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            return "";
        if (!Path.GetExtension(mp4).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            mp4 = ExistingVideoFile(asset.RawPath, false);
        return Path.GetExtension(mp4).Equals(".mp4", StringComparison.OrdinalIgnoreCase) ? mp4 : "";
    }

    private string VideoStatus(AssetRecord asset)
    {
        if (!string.IsNullOrWhiteSpace(asset.VideoIssue)) return "未生成可播放的 MP4。\n" + asset.VideoIssue +
            (ExistingVideoFile(asset.RawPath, false).Length > 0
                ? "\n原件位置　" + ExternalIntake.Relative(_session!.Root, asset.RawPath) + "\n可定位原件。重新转换前请核对源文件及时间轴。"
                : "\n项目内找不到可用原件。");
        var playable = PlayableVideo(asset);
        if (playable.Length > 0)
        {
            var ext = Path.GetExtension(asset.Name).TrimStart('.').ToUpperInvariant();
            return (ext is "" or "MP4" ? "MP4" : ext + " → MP4") + "  ·  可播放\n" +
                Path.GetRelativePath(_session!.Root, playable);
        }
        if (!string.IsNullOrWhiteSpace(asset.VideoMp4)) return "找不到已登记的 MP4 文件。";
        if (asset.ExternalMediaFormat is "wmv" or "asf" && ExistingVideoFile(asset.RawPath, false).Length > 0)
            return "ASF/WMV 原件尚未转码，无法直接预览。\n原件位置　" +
                ExternalIntake.Relative(_session!.Root, asset.RawPath) + "\n" + IntakeFormatSummary.VideoHint;
        if (ExistingVideoFile(asset.RawPath, false).Length > 0)
            return "原格式视频可另存为 MP4。转换后可在系统播放器中打开导出的文件。";
        return "视频原文件缺失。";
    }

    private void VideoSelected(object sender, SelectionChangedEventArgs e)
    {
        StopVideoPreview();
        UpdateVideoSelection();
    }

    private void UpdateVideoSelection()
    {
        var asset = VideoList.SelectedItem as AssetRecord;
        VideoTitle.Text = asset?.Name ?? "没有选中的视频";
        VideoMessage.Text = asset != null ? VideoStatus(asset)
            : _session == null ? "" : "当前项目没有已记录的视频资源。";
        bool ready = asset != null && PlayableVideo(asset).Length > 0;
        VideoPlayButton.IsEnabled = ready;
        VideoExternalButton.IsEnabled = ready;
        VideoFrame.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        VideoSaveButton.IsEnabled = _videoSaveCancellation == null && asset != null &&
            (ready || (string.IsNullOrWhiteSpace(asset.VideoIssue) && ExistingVideoFile(asset.RawPath, false).Length > 0));
        VideoRevealButton.IsEnabled = asset != null && ExistingVideoFile(asset.RawPath, false).Length > 0;
    }

    private void PlayVideo(object sender, RoutedEventArgs e)
    {
        if (VideoList.SelectedItem is not AssetRecord asset) return;
        var mp4 = PlayableVideo(asset);
        if (mp4.Length == 0) { StopVideoPreview(); UpdateVideoSelection(); return; }
        try
        {
            if (VideoSurface.Source != null && !_videoPaused)
            {
                VideoSurface.Pause();
                _videoPaused = true;
                VideoPlayButton.Content = "继续播放";
                return;
            }
            VideoSurface.Source ??= new Uri(mp4, UriKind.Absolute);
            VideoSurface.Play();
            _videoPaused = false;
            VideoPlayButton.Content = "暂停";
            VideoStopButton.IsEnabled = true;
        }
        catch (Exception ex) { ShowVideoFailure(ex); }
    }

    private void StopVideoPreview()
    {
        if (VideoSurface.Source != null)
        {
            VideoSurface.Close();
            VideoSurface.Source = null;
        }
        _videoPaused = false;
        VideoPlayButton.Content = "播放 MP4";
        VideoStopButton.IsEnabled = false;
    }

    private void StopVideo(object sender, RoutedEventArgs e) => StopVideoPreview();
    private void VideoEnded(object sender, RoutedEventArgs e) => StopVideoPreview();
    private void VideoFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (VideoSurface.Source != null) ShowVideoFailure(e.ErrorException);
    }
    private void ShowVideoFailure(Exception ex)
    {
        StopVideoPreview();
        VideoMessage.Text = "内置播放失败，可用系统播放器打开。\n" + ex.Message;
    }

    private void OpenVideoExternally(object sender, RoutedEventArgs e)
    {
        if (VideoList.SelectedItem is not AssetRecord asset) return;
        var mp4 = PlayableVideo(asset);
        if (mp4.Length == 0) { UpdateVideoSelection(); return; }
        try { StopVideoPreview(); StartExternalDocument(mp4); }
        catch (Exception ex) { StatusText.Text = "系统播放器打开失败：" + ex.Message; }
    }

    private void RevealVideo(object sender, RoutedEventArgs e)
    {
        if (VideoList.SelectedItem is not AssetRecord asset) return;
        var raw = ExistingVideoFile(asset.RawPath, false);
        if (raw.Length == 0) { UpdateVideoSelection(); return; }
        try { using var process = Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + raw + "\"") { UseShellExecute = true }); }
        catch (Exception ex) { StatusText.Text = "无法打开文件位置：" + ex.Message; }
    }

    private async void SaveVideo(object sender, RoutedEventArgs e)
    {
        if (_videoSaveCancellation != null || VideoList.SelectedItem is not AssetRecord asset) return;
        var dialog = new SaveFileDialog { Filter = "MP4 视频|*.mp4", DefaultExt = ".mp4",
            FileName = Path.GetFileNameWithoutExtension(asset.Name) + ".mp4" };
        if (dialog.ShowDialog(this) != true) return;
        _videoSaveCancellation = new(); UpdateVideoSelection();
        StatusText.Text = "正在另存 MP4…";
        try
        {
            await ExportSelectedVideoAsync(dialog.FileName, _videoSaveCancellation.Token);
            StatusText.Text = "视频已保存到 " + dialog.FileName;
        }
        catch (OperationCanceledException) { StatusText.Text = "视频另存已取消。"; }
        catch (Exception ex) { StatusText.Text = "保存视频失败：" + ex.Message; }
        finally
        {
            _videoSaveCancellation.Dispose(); _videoSaveCancellation = null; UpdateVideoSelection();
            if (_closeRequested && !_busy) _ = Dispatcher.BeginInvoke(new Action(Close));
        }
    }

    public async Task ExportSelectedVideoAsync(string destination, CancellationToken token = default)
    {
        if (VideoList.SelectedItem is not AssetRecord asset || _session is not { } project)
            throw new InvalidOperationException("请选择要导出的视频。");
        destination = Path.GetFullPath(destination);
        if (!Path.GetExtension(destination).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请将视频保存为 .mp4 文件。");
        var source = PlayableVideo(asset);
        var raw = ExistingVideoFile(asset.RawPath, false);
        string? unavailable = source.Length == 0 && (raw.Length == 0 || !string.IsNullOrWhiteSpace(asset.VideoIssue))
            ? VideoStatus(asset) : null;
        await Task.Run(async () =>
        {
            string target = ProjectExportDestination.Validate(project, destination, token);
            if (unavailable != null) throw new InvalidOperationException(unavailable);
            string temp = Path.Combine(Path.GetDirectoryName(target)!, ".bluebox-video-" + Guid.NewGuid().ToString("N") + ".mp4");
            try
            {
                if (source.Length == 0) VideoConversionService.ExportMp4(raw, temp, token);
                else
                {
                    using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
                    using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
                    await input.CopyToAsync(output, token).ConfigureAwait(false);
                }
                ProjectExportDestination.Publish(project, temp, target, token);
            }
            finally { TemporaryFiles.Delete(temp); }
        }, token).ConfigureAwait(false);
    }

    private static void StartExternalDocument(string file)
    {
        using var process = Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
    }

    private void OpenEngineLibrary(object sender, RoutedEventArgs e)
    {
        var file = Path.Combine(AppContext.BaseDirectory, "引擎库", "引擎库.html");
        if (!File.Exists(file)) { StatusText.Text = "发布目录缺少引擎库页面。"; return; }
        try { StartExternalDocument(file); }
        catch (Exception ex) { StatusText.Text = "无法打开引擎库：" + ex.Message; }
    }

    private void OpenFormatCatalog(object sender, RoutedEventArgs e)
    {
        var file = Path.Combine(AppContext.BaseDirectory, "格式兼容清单.json");
        if (!File.Exists(file)) { StatusText.Text = "发布目录缺少格式兼容清单.json。"; return; }
        try
        {
            var editor = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"));
            editor.ArgumentList.Add(file);
            using var process = Process.Start(editor);
        }
        catch (Exception ex) { StatusText.Text = "无法打开格式兼容清单：" + ex.Message; }
    }
}

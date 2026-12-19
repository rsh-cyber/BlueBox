using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;

namespace BlueBox.Desktop;

public partial class MainWindow
{
    private DialogueLine? _previewLine;
    private AssetRecord? _previewAsset;
    private bool _bindingVoices;
    private long _audioGeneration;
    private Task _audioTask = Task.CompletedTask;

    private void ClearPreview()
    {
        CancelPortraitPreview();
        StopAudioCore();
        _previewAsset = null;
        _previewLine = null;
        _selectedFile = "";
        PreviewImage.Source = null;
        TextPreview.Clear();
        OriginalTextPreview.Clear();
        OriginalTextPreview.Visibility = Visibility.Collapsed;
        OriginalTextColumn.Width = new GridLength(0);
        DisplayAuxiliaryText(null, "");
        BrowseVideoButton.Visibility = Visibility.Collapsed;
        ImageFrame.Visibility = TextPreview.Visibility = Visibility.Collapsed;
        EmptyPreview.Visibility = Visibility.Visible;
        PreviewTitle.Text = "选择一个资源";
        PreviewMeta.Text = "";
        PreviewHint.Text = "选择图片、音频或台词，查看内容与来源。";
        AudioStatus.Text = "";
        PlayButton.IsEnabled = RevealButton.IsEnabled = false;
        RevealButton.Content = "文件位置";
        PlayButton.Visibility = StopButton.Visibility = VoiceBox.Visibility = Visibility.Collapsed;
        VoiceBox.ItemsSource = null;
    }

    private void SetVoices(List<string> files, string caption)
    {
        _bindingVoices = true;
        try
        {
            VoiceBox.ItemsSource = files;
            VoiceBox.SelectedIndex = files.Count > 0 ? 0 : -1;
        }
        finally { _bindingVoices = false; }
        var visibility = files.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        VoiceBox.Visibility = PlayButton.Visibility = StopButton.Visibility = visibility;
        PlayButton.Content = caption;
        PlayButton.IsEnabled = RevealButton.IsEnabled = files.Count > 0;
        StartVoiceOperation(false);
    }

    private void VoiceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_bindingVoices) StartVoiceOperation(false);
    }

    private void PlaySelected(object sender, RoutedEventArgs e) => StartVoiceOperation(true);

    private void StartVoiceOperation(bool play)
    {
        if (_busy || _closeRequested || _session is not { } project || VoiceBox.SelectedItem is not string path) return;
        if (_previewLine != null && !ReferenceEquals(StoryList.SelectedItem, _previewLine) ||
            _previewAsset != null && !ReferenceEquals(AssetList.SelectedItem, _previewAsset)) return;
        StopAudioCore();
        var operation = new CancellationTokenSource();
        _audioCancellation = operation;
        _previewLine?.SetPreviewVoiceVerification(null);
        AudioStatus.Text = "正在核验音轨…";
        if (play) PlayButton.IsEnabled = false;
        _audioTask = ReadVoiceAsync(_audioTask, project, _previewLine, path, play, operation);
    }

    private async Task ReadVoiceAsync(Task prior, ProjectSession project, DialogueLine? line, string path, bool play,
        CancellationTokenSource operation)
    {
        var token = operation.Token;
        bool Current() => ReferenceEquals(_audioCancellation, operation) && ReferenceEquals(_session, project) && !token.IsCancellationRequested;
        bool verified = false;
        try
        {
            await prior;
            var wave = await Task.Run(() =>
            {
                using var verifiedAudio = ProjectRepository.OpenAudioForPreview(project, line, path, token);
                verified = true;
                return play ? AudioPreview.DecodeToWave(verifiedAudio, token) : null;
            }, token);
            if (!Current()) return;
            line?.SetPreviewVoiceVerification(true);
            if (wave != null)
            {
                long generation = _audioGeneration;
                AudioPreview.PlayWave(wave, () =>
                {
                    if (Dispatcher.HasShutdownStarted) return;
                    _ = Dispatcher.InvokeAsync(() =>
                    {
                        if (generation == _audioGeneration && ReferenceEquals(project, _session) && !_closeRequested)
                            AudioStatus.Text = "试听已结束 · " + Path.GetFileName(path);
                    });
                });
                AudioStatus.Text = "正在播放：" + Path.GetFileName(path);
            }
            else if (line != null && line.VoicePaths.Count == 0)
                AudioStatus.Text = "音轨核验通过，配音关系仍为候选，请试听核对。";
            else AudioStatus.Text = "音轨核验通过，可试听。";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (Current())
            {
                line?.SetPreviewVoiceVerification(verified);
                AudioStatus.Text = (verified ? "无法内置试听：" : "音轨未通过核验，已阻止试听：") + error.Message;
            }
        }
        finally
        {
            if (ReferenceEquals(_audioCancellation, operation))
            {
                _audioCancellation = null;
                PlayButton.IsEnabled = VoiceBox.Items.Count > 0;
            }
            operation.Dispose();
        }
    }

    private void StopAudioCore()
    {
        _audioGeneration++;
        var previous = _audioCancellation;
        _audioCancellation = null;
        previous?.Cancel();
        AudioPreview.Stop();
        if (VoiceBox?.Items.Count > 0) PlayButton.IsEnabled = true;
    }

    private void StopAudio(object sender, RoutedEventArgs e)
    {
        StopAudioCore();
        AudioStatus.Text = "已停止。";
    }

    private async Task<ProjectSession> StrictProjectAsync(ProjectSession displayed, CancellationToken token)
    {
        await Task.WhenAll(_filterTask, _audioTask);
        token.ThrowIfCancellationRequested();
        if (!displayed.HasDeferredVoiceVerification) return displayed;
        var current = await Task.Run(() => ProjectRepository.OpenForOutput(displayed.Root, token), token);
        if (!displayed.Document.Imported && (current.Document.Imported || current.Document.ProjectId != displayed.Document.ProjectId))
            throw new InvalidDataException("项目清单已经改变，请重新打开项目后操作。");
        return current;
    }
}

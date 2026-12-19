using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;

namespace BlueBox.Desktop;

public partial class MainWindow
{
    // Never blend an uncommitted card into the saved library or retain its entire loaded project.
    private readonly List<RecentProject> _pendingRegistrations = [];
    internal Task LibraryRetryOperation { get; private set; } = Task.CompletedTask;

    private void QueuePendingRegistration(ProjectSession session, bool opened)
    {
        var temporary = new UserSettings();
        temporary.RememberProject(session, opened);
        _pendingRegistrations.RemoveAll(item => RecentProject.SameRoot(item.Root, session.Root));
        _pendingRegistrations.Insert(0, temporary.Recent[0]);
        RefreshPendingRegistrations();
    }

    private void ForgetPendingRegistration(string root)
    {
        if (_pendingRegistrations.RemoveAll(item => RecentProject.SameRoot(item.Root, root)) != 0)
            RefreshPendingRegistrations();
    }

    private void RefreshPendingRegistrations()
    {
        LibraryPendingPanel.Visibility = _pendingRegistrations.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        LibraryPendingPaths.ItemsSource = _pendingRegistrations.ToArray();
        if (_pendingRegistrations.Count != 0) LibraryPendingPaths.SelectedIndex = 0;
    }

    private void PendingRegistrationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LibraryPendingPaths.SelectedItem is not RecentProject pending) return;
        bool known = _settings.Recent.Any(item => RecentProject.SameRoot(item.Root, pending.Root)
            && (item.ProjectId == null || item.ProjectId == pending.ProjectId));
        LibraryPendingNotice.Text = known
            ? "项目已登记，本次记录更新未保存"
            : "项目文件已保留，资源库登记失败。此提示仅本次可见";
        LibraryRetryButton.Content = known ? "重试保存" : "重试登记";
    }

    private void RetryLibraryRegistration(object sender, RoutedEventArgs e)
    {
        if (CanChangeProject && LibraryPendingPaths.SelectedItem is RecentProject pending)
            LibraryRetryOperation = RetryLibraryRegistrationAsync(pending);
    }

    private async Task RetryLibraryRegistrationAsync(RecentProject pending)
    {
        using var source = new CancellationTokenSource();
        _taskCancellation = source;
        Busy(true);
        try
        {
            StatusText.Text = "正在核对项目并重试保存资源库记录…";
            var updated = await Task.Run(() =>
            {
                var project = ProjectRepository.OpenLibraryRecord(pending, source.Token);
                source.Token.ThrowIfCancellationRequested();
                if (pending.LooseResult != (project.Document.Imported && project.BrowseIndexRoot == null)
                    || pending.ProjectId != null && pending.ProjectId != project.Document.ProjectId)
                    throw new InvalidDataException("项目已变化，请核对目录后重新打开。");
                return pending.LastOpenedUtc != default
                    ? _settingsStore.RecordOpened(project, registerIfMissing: true)
                    : _settingsStore.Register(project);
            }, source.Token);
            _settings.Recent = updated.Recent;
            ForgetPendingRegistration(pending.Root);
            RefreshRecent();
            StatusText.Text = "项目已登记，资源库记录已保存。";
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            StatusText.Text = "已取消重试，项目文件已保留。";
        }
        catch (Exception error) when (IsSettingsError(error) || error is ArgumentException or InvalidOperationException
            or JsonException or NotSupportedException)
        {
            StatusText.Text = "资源库记录未保存，请检查目录及设置文件后重试。" + error.Message;
        }
        finally
        {
            _taskCancellation = null;
            Busy(false);
        }
    }

    private void OpenPendingFolder(object sender, RoutedEventArgs e)
    {
        if (_renderMode || !CanStartAction || LibraryPendingPaths.SelectedItem is not RecentProject pending) return;
        try
        {
            if (!Directory.Exists(pending.Root)) throw new DirectoryNotFoundException("项目文件夹不存在，请检查保存位置。");
            using var process = Process.Start(new ProcessStartInfo("explorer.exe")
            {
                UseShellExecute = false, ArgumentList = { pending.Root }
            });
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException) { ShowError(error); }
    }
}

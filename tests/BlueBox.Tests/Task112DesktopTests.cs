using System.IO;
using System.Reflection;
using System.Windows;
using BlueBox.Core;
using BlueBox.Desktop;

internal static partial class TopicCDesktopTests
{
    internal static void CheckPendingLibrary(string root)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "task112-settings")).FullName;
        string path = Path.Combine(folder, "Data", "settings.json");
        var session = DemoData.Create(folder);
        DataJson.Save(path, new UserSettings { OutputBase = folder, TelemetryDesktopConsentInitialized = true });
        var window = new MainWindow(false, path);
        var store = new UserSettingsStore(path);
        try
        {
            window.Show();
            byte[] before = File.ReadAllBytes(path);
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Pump(window.OpenProjectAsync(session.Root));
                window.UpdateLayout();
                Check(window.CurrentSession?.Root == session.Root && window.RecentItems.Items.Count == 0 &&
                    window.LibraryPendingPanel.IsVisible && window.LibraryPendingNotice.Text.Contains("登记失败") &&
                    window.LibraryFolderButton.IsEnabled && !window.LibraryCountLabel.Text.Contains("保存在本机") &&
                    store.Read().Recent.Count == 0 && File.ReadAllBytes(path).SequenceEqual(before),
                    "Locked settings showed success or changed the saved library.");
            }
            window.RefreshLibraryFromStore();
            Check(window.LibraryPendingPaths.Items.Count == 1, "Refreshing discarded the retry action.");
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
            try
            {
                Click(window.LibraryRetryButton);
                Pump(window.LibraryRetryOperation);
                Check(window.LibraryPendingPanel.IsVisible && File.ReadAllBytes(path).SequenceEqual(before) &&
                    window.RecentItems.Items.Count == 0, "Read-only retry discarded the pending change or replaced settings.");
            }
            finally { File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly); }

            using var held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var release = Task.Run(async () => { await Task.Delay(350); held.Dispose(); });
            Click(window.LibraryRetryButton);
            Pump(Task.WhenAll(window.LibraryRetryOperation, release));
            Check(!window.LibraryPendingPanel.IsVisible && window.RecentItems.Items.Count == 1 &&
                store.Read().Recent.Single().ProjectId == session.Document.ProjectId,
                "Transient lock or retry left the library unregistered.");
            Pump(window.OpenProjectAsync(session.Root));
            Check(store.Read().Recent.Count == 1, "Registration retry created duplicate cards.");
        }
        finally { window.Close(); }
        var restarted = new MainWindow(false, path);
        try
        {
            Check(restarted.RecentItems.Items.Count == 1 && restarted.LibraryPendingPanel.Visibility == Visibility.Collapsed,
                "Persisted registration was missing after reopening.");
        }
        finally { restarted.Close(); }
    }

    private sealed class HeldDesktopWrite : ICoTaskExecutor
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<CoTaskOutput> ExecuteAsync(CoTaskCommand command, CancellationToken token)
        {
            Entered.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            return new(true);
        }
    }

    internal static void CheckCoShutdown(string root)
    {
        string work = Path.Combine(root, "task112-close");
        var binding = TopicCStageTests.Binding(work);
        var writer = new HeldDesktopWrite();
        using var policy = new CoTaskPolicy(binding, writer);
        var window = new MainWindow(false, Path.Combine(work, "Data", "settings.json"));
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        bool Blocked() => (bool)typeof(MainWindow).GetMethod("AppUpdateRestartBlocked", flags)!.Invoke(window, null)!;
        void Set(string name, object? value) => typeof(MainWindow).GetField(name, flags)!.SetValue(window, value);
        try
        {
            window.Show();
            Check(!Blocked(), "Idle desktop blocked updates.");
            Set("_clearingCoStage", true);
            Check(Blocked(), "Stage maintenance did not block updates.");
            Set("_clearingCoStage", false);
            using var preparation = new CancellationTokenSource();
            Set("_coTaskPreparation", preparation);
            Check(Blocked(), "Pending preparation did not block updates.");
            Set("_coTaskPreparation", null);
            Pump(window.ScanFolderAsync(binding.SourceRoot));
            Pump(window.ShowCoExtractionAsync());
            window.AttachCoTaskCard("test", ["image.dat"], false, binding, policy,
                new CoWorkerHost(Path.Combine(work, "missing-worker"), binding.StagingRoot));
            Check(Blocked() && policy.Decide(true, ["pkg"], ["mock-inspect"], CoWritePolicy.StageOnly, false) &&
                Blocked(), "Pending or active card allowed restart.");
            var request = policy.HandleAsync(new("invoke", policy.TaskId, "hold", "pkg", "mock-inspect"));
            Pump(writer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(8)));
            policy.Stop();
            Check(Blocked(), "A stopped writer still settling was ignored.");
            window.Close();
            Check(!closed.Task.IsCompleted && policy.HasActiveWriter, "The window did not wait for the host writer.");
            writer.Release.TrySetResult();
            Pump(Task.WhenAll(request, closed.Task).WaitAsync(TimeSpan.FromSeconds(10)));
            Check(!policy.HasActiveWriter && window.CurrentCoTaskBroker == null && window.CoTaskController == null,
                "Closing did not drain and release the host.");
        }
        finally
        {
            writer.Release.TrySetResult();
            Set("_clearingCoStage", false);
            Set("_coTaskPreparation", null);
            if (window.IsVisible) window.Close();
        }
    }
}

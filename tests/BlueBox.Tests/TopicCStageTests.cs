using System.IO;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static class TopicCStageTests
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    private static extern bool Link(string path, string original, IntPtr security);

    internal static CoTaskBinding Binding(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        string output = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        string staged = Directory.CreateDirectory(Path.Combine(root, "Data", "co-tasks", Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllBytes(Path.Combine(staged, "test.bin"), new byte[1 << 20]);
        // Ordinary disposable scratch. Real extract/composed trees are protected by TASK-094.
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(staged, "scratch")).FullName, "second"), "2");
        File.WriteAllText(Path.Combine(output, "bluebox.project.json"), "keep");
        string sourceFile = Path.Combine(source, "image.dat");
        File.WriteAllBytes(sourceFile, new byte[128]);
        return new("scan", "task091", "", output, source, 0, "test", "", staged,
            new() { ["pkg"] = sourceFile }, ["mock-inspect"], new(TimeSpan.FromMinutes(2), 20, 1000, 100, 1));
    }

    internal static void Guards(string root)
    {
        string work = Path.Combine(root, "stage-guards");
        var binding = Binding(work);
        string stage = binding.StagingRoot;
        using var owner = new CoTaskPolicy(binding);
        void Refuse(Action action)
        {
            try { action(); }
            catch (Exception error) when (CoStageStorage.Expected(error)) { return; }
            throw new Exception("Unsafe stage operation accepted.");
        }
        Refuse(() => CoStageStorage.Measure(work, owner, []));
        owner.Decide(false, [], [], CoWritePolicy.StageOnly, false);
        var safe = CoStageStorage.Measure(work, owner, []);
        Require(safe.Files == 2 && safe.Bytes == (1 << 20) + 1, "Wrong stage size.");
        Refuse(() => CoStageStorage.Clear(work, owner, safe, [stage]));
        Refuse(() => CoStageStorage.Clear(work, owner, safe, [Path.Combine(stage, "scratch")]));
        Refuse(() => CoStageStorage.Clear(work, owner, safe with { TaskId = "other" }, []));
        Refuse(() => { using var _ = new CoTaskPolicy(binding with { StagingRoot = Path.Combine(stage, "x", "..") }); });
        using var wrong = new CoTaskPolicy(binding with { StagingRoot = Path.Combine(work, Guid.NewGuid().ToString("N")) });
        wrong.Stop();
        Refuse(() => CoStageStorage.Measure(work, wrong, []));
        string foreign = Path.Combine(stage, "external");
        Task045EngineUpdateHardeningTests.CreateJunction(foreign, binding.PlannedOutputRoot);
        try
        {
            Refuse(() => CoStageStorage.Clear(work, owner, safe, []));
            Refuse(() => CoStageStorage.Measure(work, owner, []));
        }
        finally { Directory.Delete(foreign); }
        string sentinel = Path.Combine(stage, "scratch", "bluebox.project.json");
        File.WriteAllText(sentinel, "keep");
        Refuse(() => CoStageStorage.Measure(work, owner, []));
        File.Delete(sentinel);
        File.WriteAllText(Path.Combine(stage, "new"), "late");
        Refuse(() => CoStageStorage.Clear(work, owner, safe, []));
        Require(File.Exists(Path.Combine(stage, "test.bin")) &&
            File.ReadAllText(Path.Combine(binding.PlannedOutputRoot, "bluebox.project.json")) == "keep",
            "Refused operation removed project or staging files.");
        string kept = Path.Combine(binding.PlannedOutputRoot, "published.bin");
        Require(Link(kept, Path.Combine(stage, "test.bin"), IntPtr.Zero), "Failed to set up shared allocation.");
        var refreshed = CoStageStorage.Measure(work, owner, []);
        long freed = CoStageStorage.Clear(work, owner, refreshed, []);
        Require(freed is >= 0 and < (1 << 20) && !Directory.Exists(stage) && new FileInfo(kept).Length == 1 << 20,
            "A shared allocation was counted as released or its other link was removed.");
    }
}

internal static partial class TopicCDesktopTests
{
    internal static void CheckStorage(string root)
    {
        string work = Path.Combine(root, "stage-window");
        var binding = TopicCStageTests.Binding(work);
        using var policy = new CoTaskPolicy(binding);
        string other = Directory.CreateDirectory(Path.Combine(work, "Data", "co-tasks", Guid.NewGuid().ToString("N"))).FullName;
        string marker = Path.Combine(other, "keep.txt");
        File.WriteAllText(marker, "keep");
        var window = new MainWindow(false, Path.Combine(work, "Data", "settings.json"));
        try
        {
            window.Show();
            Pump(window.ScanFolderAsync(binding.SourceRoot));
            Pump(window.ShowCoExtractionAsync());
            window.AttachCoTaskCard("test", ["image.dat"], false, binding, policy,
                new CoWorkerHost(Path.Combine(work, "missing-worker"), binding.StagingRoot));
            Check(!window.CoStageClear.IsEnabled, "Pending task exposed cleanup.");
            OpenDiagnostics(window);
            Toggle(window.CoTaskInspect, true);
            Click(window.CoTaskApprove);
            Check(policy.Snapshot().State == CoTaskState.Active && !window.CoStageClear.IsEnabled, "Active task exposed cleanup.");
            Click(window.CoTaskStop);
            Pump(window.CoStageOperation);
            Check(window.CoStagePanel.IsVisible && window.CoStageUsage.Text.Contains("MiB") &&
                window.CoStageUsage.Text.Contains("2 个文件") && Directory.Exists(binding.StagingRoot), window.CoStageUsage.Text);
            Click(window.CoStageClear);
            Pump(window.CoStageOperation);
            Check(!window.CoStageClear.IsEnabled && !Directory.Exists(binding.StagingRoot) &&
                window.CoStageUsage.Text.Contains("预计释放") && window.CoStageUsage.Text.Contains("MiB") && File.Exists(marker) &&
                File.Exists(binding.Packages["pkg"]) &&
                File.ReadAllText(Path.Combine(binding.PlannedOutputRoot, "bluebox.project.json")) == "keep",
                "Cleanup scope or receipt error: " + window.CoStageUsage.Text);
            VerifyCleanupHistory(work, policy.TaskId, window.CurrentCoTaskBroker!.PairingCode);
        }
        finally { window.Close(); }
    }
}

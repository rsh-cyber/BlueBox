using System.IO;
using BlueBox.Core;
using BlueBox.Desktop;

internal static partial class TopicCDesktopTests
{
    internal static void CheckStageHistory(string root)
    {
        string home = Directory.CreateDirectory(Path.Combine(root, "stage-history114")).FullName;
        string settings = UserSettingsStore.GetDefaultPath(home);
        var store = new UserSettingsStore(settings);
        (string Stage, string Output) Make(string name, bool publish)
        {
            string stage = Path.Combine(home, "Data", "co-tasks", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(stage, "extract"));
            File.WriteAllBytes(Path.Combine(stage, "extract", "voice.wav"), Task030PatchTests.Wave());
            string output = Path.Combine(home, name);
            if (publish)
            {
                var result = CoStageRecovery.Restore(home, stage, output, true, p => store.Register(p), default);
                Check(result is { Written: true, Registered: true }, "Cannot create published history fixture: " + result.Status);
            }
            return (stage, output);
        }
        var first = Make("first", true);
        var second = Make("second", true);
        var pending = Make("unique", false);
        foreach (string name in new[] { "extract/unique.wav", "notes.txt", "steps/unique.bin", "composed/extra.png", "layers/extra.png", "co-extra-summary.json" })
        {
            string unexpected = Path.Combine(first.Stage, name);
            Directory.CreateDirectory(Path.GetDirectoryName(unexpected)!);
            File.WriteAllBytes(unexpected, Task030PatchTests.Wave());
            var inspection = CoStageStorage.History(home, store.Read().Recent, default)
                .Single(row => row.Identity == Path.GetFileName(first.Stage));
            Check(!inspection.CanClear && File.Exists(unexpected), "Pre-existing extra file allowed cleanup: " + name);
            File.Delete(unexpected);
        }

        var window = new MainWindow(false, settings);
        try
        {
            window.Show();
            Click(window.CoHistoryInspect);
            Pump(window.CoStageOperation);
            var rows = window.CoHistoryPicker.Items.Cast<CoStageStorage.HistoryRow>().ToArray();
            Check(rows.Length == 3 && rows.Count(r => r.CanClear) == 2 &&
                rows.Single(r => r.Identity == Path.GetFileName(pending.Stage)).Snapshot?.Info?.Protected == true,
                "History did not identify the two published stages and the protected copy. " +
                string.Join(", ", rows.Select(r => r.Title)));
            window.CoHistoryPicker.SelectedItem = rows.Single(r => r.Identity == Path.GetFileName(first.Stage));
            Check(window.CoHistoryClear.IsEnabled && window.CoHistorySummary.Text.Contains(first.Output) &&
                window.CoHistorySummary.Text.Contains("独占空间"), "Missing identity or size in history.");
        }
        finally { window.Close(); }

        var restarted = new UserSettingsStore(settings);
        CoStageStorage.HistoryRow Inspect() => CoStageStorage.History(home, restarted.Read().Recent, default)
            .Single(row => row.Identity == Path.GetFileName(first.Stage));
        void Refuse(CoStageStorage.HistoryRow row)
        {
            try { CoStageStorage.ClearHistory(home, row, restarted.Read().Recent, default); }
            catch (Exception ex) when (CoStageStorage.Expected(ex)) { return; }
            throw new Exception("History removed protected output.");
        }
        // A same-ID rollback or a same-size file replace can predate the very first preview.
        string index = Path.Combine(first.Output, "assets.jsonl");
        var priorIndex = File.ReadAllBytes(index);
        File.WriteAllBytes(index, []);
        Check(!Inspect().CanClear, "A project with the same ID but no matching member was accepted.");
        File.WriteAllBytes(index, priorIndex);
        string staged = Path.Combine(first.Stage, "extract", "voice.wav");
        var bytes = File.ReadAllBytes(staged);
        var changed = bytes.ToArray();
        changed[^1] ^= 1;
        File.WriteAllBytes(staged, changed);
        Refuse(Inspect());
        Check(File.ReadAllBytes(staged).SequenceEqual(changed), "A modified unique member was removed.");
        File.WriteAllBytes(staged, bytes);
        string fullCheckpoint = Path.Combine(first.Stage, CoStageRecovery.FileName);
        var signed = File.ReadAllBytes(fullCheckpoint);
        File.WriteAllText(fullCheckpoint, "{}");
        Check(!Inspect().CanClear, "Compact publication marker trusted without the full signed checkpoint.");
        File.WriteAllBytes(fullCheckpoint, signed);
        var preview = Inspect();
        Refuse(preview with { Identity = Path.GetFileName(second.Stage) });
        string lease = Path.Combine(first.Stage, ".co-host-active");
        File.WriteAllText(lease, "held");
        Check(!Inspect().CanClear, "Active host lease not honored.");
        Refuse(preview);
        File.Delete(lease);
        string marker = Path.Combine(Directory.CreateDirectory(Path.Combine(first.Output, "诊断")).FullName, "cg-pending.bin");
        File.WriteAllText(marker, "pending");
        Check(!Inspect().CanClear, "Incomplete project transaction exposed cleanup.");
        Refuse(preview);
        Check(File.ReadAllText(marker) == "pending", "Inspection attempted to recover the project.");
        File.Delete(marker);
        string link = Path.Combine(first.Stage, "link");
        Task045EngineUpdateHardeningTests.CreateJunction(link, second.Output);
        try { Refuse(preview); }
        finally { Directory.Delete(link); }
        var verified = Inspect();
        CoStageStorage.ClearHistory(home, verified, restarted.Read().Recent, default);
        Check(!Directory.Exists(first.Stage) && Directory.Exists(second.Stage) && Directory.Exists(pending.Stage) &&
            File.Exists(Path.Combine(first.Output, "bluebox.project.json")) && File.Exists(Path.Combine(second.Output, "bluebox.project.json")),
            "Historical cleanup escaped the chosen task.");
    }
}

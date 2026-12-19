using System.IO;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static partial class TopicCDesktopTests
{
    private const long GiB = 1L << 30;

    internal static void RunBudgetChecks(string root, Action<string, Action> test)
    {
        test("TASK-107 WPF selected bytes use exact 4 and 10 GiB boundaries, excluding other sources", () =>
            WithBudgetCard(root, "thresholds", [4 * GiB, 1, 6 * GiB - 1, 1], 90, (window, _) =>
            {
                CheckBudget(window, 10 * GiB + 1, 64);
                window.CoTaskPackagesExpander.IsExpanded = true;
                Toggle(PackageAt(window, 3), false);
                CheckBudget(window, 10 * GiB, 32);
                Toggle(PackageAt(window, 2), false);
                CheckBudget(window, 4 * GiB + 1, 32);
                Toggle(PackageAt(window, 1), false);
                CheckBudget(window, 4 * GiB, 16);
                Toggle(window.CoTaskSelectAll, false);
                Check(window.CoTaskByteBudget.SelectedIndex == 0 && !window.CoTaskApprove.IsEnabled,
                    "Empty scope did not reset to the minimum or allowed approval.");
                Toggle(window.CoTaskSelectAll, true);
                CheckBudget(window, 10 * GiB + 1, 64);
            }));
        test("TASK-107 WPF shows a 32 GiB recommendation, respects manual selection and resets on opt-out", () =>
            WithBudgetCard(root, "override", [2 * GiB, 9 * GiB / 2], 50, (window, native) =>
            {
                CheckBudget(window, 13 * GiB / 2, 32);
                window.CoTaskByteBudget.SelectedIndex = 2;
                window.CoTaskPackagesExpander.IsExpanded = true;
                Toggle(PackageAt(window, 1), false);
                CheckBudget(window, 2 * GiB, 16, selected: 64);
                Toggle(PackageAt(window, 1), true);
                CheckBudget(window, 13 * GiB / 2, 32, selected: 64);
                Toggle(native, false);
                Check(window.CoTaskByteBudget is { IsEnabled: false, SelectedIndex: 0 } &&
                    window.CoTaskStage.IsChecked == true, "Disabling sandbox retained the manual limit.");
                Toggle(native, true);
                CheckBudget(window, 13 * GiB / 2, 32);
            }));
        test("TASK-107 WPF protects the staging reserve and counts the project on the same volume", () =>
            WithBudgetCard(root, "reserve", [13 * GiB / 2], 20, (window, _) =>
            {
                CheckBudget(window, 13 * GiB / 2, 32, selected: 16);
                Check(window.CoTaskVolumeHint.IsVisible && window.CoTaskVolumeHint.Text.Contains("20") &&
                    (window.CoTaskVolumeHint.Text + window.CoTaskBudgetHint.Text).Contains("不足"),
                    "Insufficient storage did not explain the conservative selection.");
                window.CoVolumeFreeBytes = _ => 36 * GiB - 1;
                window.CoTaskStage.IsChecked = true;
                CheckBudget(window, 13 * GiB / 2, 32, selected: 16);
                window.CoVolumeFreeBytes = _ => 36 * GiB;
                window.CoTaskCreate.IsChecked = true;
                CheckBudget(window, 13 * GiB / 2, 32, selected: 16);
                window.CoTaskStage.IsChecked = true;
                CheckBudget(window, 13 * GiB / 2, 32);
            }));
        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_SABBAT_STEAM") is { Length: > 0 } sabbat)
            test("TASK-107 WPF Steam Sabbat static scope recommends 32 GiB", () => RealBudget(root, "sabbat", sabbat, 15));
        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_C03_ANGELS_JP") is { Length: > 0 } angels)
            test("TASK-107 WPF Angels JP static scope recommends 32 GiB", () => RealBudget(root, "angels", angels, 13));
    }

    private static void RealBudget(string root, string name, string game, int expectedCount)
    {
        // Read only the verified scope and actual source lengths. Never bind a game executable
        // to a live task or rehash multi-GiB archives for a UI recommendation.
        var report = KirikiriEditionInventory.Inspect(game);
        var files = report.Packages.Select((p, i) => (Id: $"p{i}", Path: SafeFiles.Child(report.ResolvedRoot, p.RelativePath)))
            .ToDictionary(p => p.Id, p => p.Path);
        var preview = CoHxPlan.Prepare(new("scan", name, "", "", report.ResolvedRoot, 0, "test", "",
            Path.Combine(root, "task107-static-" + name), files, ["mock-inspect"],
            new(TimeSpan.FromMinutes(1), 1, 16 * GiB, 1, 1)), report, default, out _);
        var sizes = preview.HxPlan?.Packages.Select(id => new FileInfo(files[id]).Length).ToArray() ?? [];
        long total = sizes.Sum();
        Check(sizes.Length == expectedCount && total > 4 * GiB && total <= 10 * GiB, "Unexpected real package scope.");
        WithBudgetCard(root, name, sizes, 50, (window, _) => CheckBudget(window, total, 32));
        Console.WriteLine($"TASK-107 budget {name} packages={sizes.Length} selectedBytes={total} recommendedGiB=32");
    }

    private static void CheckBudget(MainWindow window, long bytes, int recommended, int? selected = null)
    {
        window.UpdateLayout();
        string hint = window.CoTaskBudgetHint.Text;
        int index = (selected ?? recommended) switch { 16 => 0, 32 => 1, 64 => 2, _ => throw new InvalidOperationException() };
        Check(window.CoTaskBudgetPanel.IsVisible && window.CoTaskBudgetHint.IsVisible &&
            window.CoTaskByteBudget is { IsVisible: true, IsEnabled: true } &&
            window.CoTaskByteBudget.SelectedIndex == index &&
            hint.Contains($"{bytes / (double)GiB:N2} GiB") && hint.Contains($"建议选 {recommended} GiB") &&
            (recommended == 16 || hint.Contains("16 GiB") && hint.Contains("建库后") && hint.Contains("离线续合")),
            $"Missing size, guidance or selected tier for {bytes} bytes, recommended {recommended} GiB.");
    }

    private static void WithBudgetCard(string root, string name, long[] sizes, int freeGiB, Action<MainWindow, CheckBox> check)
    {
        string work = Path.Combine(root, "task107-budget-" + name);
        string settings = Path.Combine(Directory.CreateDirectory(Path.Combine(work, "Data")).FullName, "settings.json");
        DataJson.Save(settings, new { autoCompose = false, recent = Array.Empty<object>() });
        string source = Directory.CreateDirectory(Path.Combine(work, "source")).FullName;
        var paths = Enumerable.Range(0, sizes.Length).ToDictionary(i => $"p{i}", i => Path.Combine(source, $"set{i}.xp3"));
        string[] eligible = [.. paths.Keys];
        paths.Add("other", Path.Combine(source, "launcher.exe"));
        foreach (var path in paths.Values) File.WriteAllText(path, "synthetic");
        var lengths = eligible.Zip(sizes).ToDictionary(x => x.First, x => x.Second);
        lengths["other"] = 80 * GiB;
        var binding = new CoTaskBinding("scan", name, "", Path.Combine(work, "planned"), source, 0, "test", "",
            Path.Combine(work, "stage"), paths, ["mock-inspect", CoHxPlan.Extract],
            new(TimeSpan.FromMinutes(1), 1, 16 * GiB, 100, 1))
        {
            Components = new() { [CoHxPlan.Component] = paths["other"] },
            HxPlan = new("test", "synthetic", SafeFiles.HashFile(paths["other"]), eligible),
            CommitBridge = new(work)
        };
        using var worker = new CoWorkerHost(Path.Combine(AppContext.BaseDirectory, "tools", "co-worker"), binding.StagingRoot);
        using var policy = new CoTaskPolicy(binding, worker);
        var read = new HashSet<string>();
        var window = new MainWindow(false, settings)
        {
            CoVolumeFreeBytes = _ => freeGiB * GiB,
            CoPackageBytes = (owner, id) =>
            {
                Check(owner == policy && read.Add(id), "A package size was queried repeatedly or from the wrong task.");
                return lengths[id];
            }
        };
        try
        {
            window.Show();
            Pump(window.ScanFolderAsync(source));
            Pump(window.ShowCoExtractionAsync());
            window.AttachCoTaskCard(name, paths.Values.Select(p => Path.GetFileName(p)).ToArray(), false, binding, policy, worker);
            var native = window.CoTaskComponents.Children.OfType<CheckBox>().Single();
            Check(native.IsChecked == false && window.CoTaskByteBudget is { IsEnabled: false, SelectedIndex: 0 },
                "A new card changed the default before sandbox opt-in.");
            Toggle(native, true);
            CheckSimpleView(window);
            check(window, native);
            Check(eligible.All(read.Contains) && policy.Snapshot() is { State: CoTaskState.PendingDecision, BytesLeft: 16 * GiB } &&
                !window.CoProfileGranted && worker.ActualProcessStartCount == 0, "Recommendation changed consent or the granted budget.");
        }
        finally { window.Close(); }
    }
}

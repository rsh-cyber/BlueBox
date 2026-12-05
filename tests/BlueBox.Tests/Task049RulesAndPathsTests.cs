using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task049RulesAndPathsTests
{
    private const string OriginalRules = """
        {"schemaVersion":1,"classificationRules":[{"id":"route","kinds":["image"],"targetCategory":"首次分类","overrideBuiltin":true}]}
        """;
    private static readonly string UpdatedRules = OriginalRules.Replace("首次分类", "外部分类", StringComparison.Ordinal);

    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        foreach (var change in new[] { "replace", "create", "delete" })
            test("TASK-049 WPF rejects a disk rule revision the editor has not reloaded: " + change,
                () => CheckRuleRevision(Path.Combine(root, "task049-rules-" + change), change, pump));

        test("TASK-049 Desktop and workspace share the first portable output root", () =>
        {
            string work = Path.Combine(root, "task049-default-output");
            Directory.CreateDirectory(work);
            string settings = Path.Combine(work, "Data", "settings.json");
            string rules = Path.Combine(work, "Data", OrganizeRules.FileName);
            var portable = new AgentCommands(AppContext.BaseDirectory);
            var workspace = JsonSerializer.SerializeToElement(portable.Workspace(settings).Data, DataJson.Options);
            var window = new MainWindow(true, settings, rules);
            try
            {
                string expected = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "06_测试软件输出"));
                Require(workspace.GetProperty("outputBase").GetString() == expected &&
                    !workspace.GetProperty("outputBaseConfigured").GetBoolean(), "workspace default changed from the portable root.");
                Require(Find<TextBox>(window, "OutputLabel").Text == expected,
                    "Desktop and workspace chose different first output roots.");
                Require(!File.Exists(settings), "Resolving the default published a settings file.");
            }
            finally { window.Close(); }
        });

        test("TASK-049 Desktop and workspace retain the explicitly configured output base", () =>
        {
            string work = Path.Combine(root, "task049-custom-output");
            string settings = Path.Combine(work, "Data", "settings.json");
            string rules = Path.Combine(work, "Data", OrganizeRules.FileName);
            string output = Path.Combine(work, "已选输出目录");
            Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
            DataJson.Save(settings, new { outputBase = output, autoCompose = false, future = new { preserve = true } });
            string originalHash = SafeFiles.HashFile(settings);
            var workspace = JsonSerializer.SerializeToElement(new AgentCommands(AppContext.BaseDirectory)
                .Workspace(settings).Data, DataJson.Options);
            var window = new MainWindow(true, settings, rules);
            try
            {
                Require(workspace.GetProperty("outputBaseConfigured").GetBoolean() &&
                    workspace.GetProperty("outputBase").GetString() == output && Find<TextBox>(window, "OutputLabel").Text == output &&
                    SafeFiles.HashFile(settings) == originalHash, "The configured output base or its original settings bytes were replaced.");
            }
            finally { window.Close(); }
        });
    }

    private static void CheckRuleRevision(string work, string change, Action<Task> pump)
    {
        string stage = Path.Combine(work, "stage");
        string project = Path.Combine(work, "project");
        string organizeRoot = Path.Combine(project, ProjectOrganizer.Folder);
        string rules = Path.Combine(work, "Data", OrganizeRules.FileName);
        string settings = Path.Combine(work, "Data", "settings.json");
        Directory.CreateDirectory(stage);
        File.WriteAllBytes(Path.Combine(stage, "witness.png"), PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [27, 52, 91, 255] }));
        if (change != "create") new OrganizeRuleFile(rules).Save(OriginalRules);
        var ingest = new AgentCommands(work).Ingest(stage, project);
        Require(ingest.ExitCode == 0 && (change == "create" || Directory.Exists(Path.Combine(organizeRoot, "首次分类"))),
            "The project does not contain the original organized fixture.");
        var window = new MainWindow(true, settings, rules);
        try
        {
            window.Show();
            pump(window.OpenProjectAsync(project));
            pump(window.ShowCoExtractionAsync(preferProject: true));
            var editor = Find<OrganizeRulesEditor>(window, "CoExtractRules");
            var apply = Find<Button>(editor, "ReorganizeButton");
            var json = Find<TextBox>(editor, "RulesJson");
            Require(apply.IsEnabled, "A saved rules revision cannot be applied.");
            string shown = json.Text;
            string originalCopy = Directory.EnumerateFiles(organizeRoot, "witness.png", SearchOption.AllDirectories).Single();
            string index = Path.Combine(project, "assets.jsonl");
            string before = SafeFiles.HashFile(index);
            var externalEditor = new OrganizeRuleFile(rules);
            if (change == "delete") externalEditor.Delete();
            else
            {
                DateTime savedAt = File.GetLastWriteTimeUtc(rules);
                externalEditor.Save(UpdatedRules);
                if (change == "replace") File.SetLastWriteTimeUtc(rules, savedAt);
            }

            pump(window.ReorganizeCoExtractionAsync());
            Require(SafeFiles.HashFile(index) == before && File.Exists(originalCopy) &&
                Directory.EnumerateFiles(organizeRoot, "witness.png", SearchOption.AllDirectories).Single() == originalCopy,
                "Rules that changed outside the editor were applied to the project.");
            Require(json.Text == shown && !apply.IsEnabled && Find<TextBlock>(editor, "RuleValidation").Text.Contains("重新载入", StringComparison.Ordinal),
                "The workbench did not explain the changed rule revision or invalidate Apply.");

            editor.Configure(rules);
            Require(apply.IsEnabled, "Reloading the file did not establish a new applicable revision.");
            pump(window.ReorganizeCoExtractionAsync());
            string expected = Path.Combine(organizeRoot, change == "delete" ? "其他图像" : "外部分类", "witness.png");
            Require(File.Exists(expected) && !File.Exists(originalCopy) &&
                SafeFiles.HashFile(expected) == SafeFiles.HashFile(Path.Combine(stage, "witness.png")),
                "The reloaded rule revision did not take effect.");
        }
        finally { window.Close(); }
    }

    private static T Find<T>(FrameworkElement root, string name) where T : FrameworkElement => (T)root.FindName(name);
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

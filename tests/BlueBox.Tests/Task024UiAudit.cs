using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task024UiAudit
{
    internal static int Run(string projectPath, string settingsPath, string reportPath)
    {
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        var window = new MainWindow(true, settingsPath);
        var checks = new Dictionary<string, bool>();
        var times = new Dictionary<string, double>();
        string engine = "", error = "";
        int routes = 0, rows = 0, meta = 0, exported = 0;
        T Control<T>(string name) => (T)window.FindName(name);
        void Click(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Await(Task task)
        {
            Task022BrowseTests.WaitFor(() => task.IsCompleted, 60_000);
            task.GetAwaiter().GetResult();
        }
        try
        {
            var stopwatch = Stopwatch.StartNew();
            Await(window.OpenProjectAsync(projectPath));
            times["openMs"] = stopwatch.Elapsed.TotalMilliseconds;
            var session = window.CurrentSession ?? throw new InvalidOperationException("WPF 没有打开项目。");
            engine = session.Document.Engine;
            checks["open"] = window.CurrentPage == WorkspacePage.Results;
            if (engine == "Unity")
            {
                // The real buttons and selected row refresh share the desktop export pipeline.
                Click("StoryFilterButton");
                var list = Control<ListBox>("StoryList");
                var route = Control<ComboBox>("RoutePicker");
                rows = list.Items.Count;
                routes = route.Items.Count - 1;
                var row = session.Lines.First(line => line.PatchReadings?.Any(p => p.Language == "zh-cn" && p.Text.Length > 8) == true &&
                    line.StoryRoute.Length > 0);
                checks["originalTab"] = rows == session.Lines.Count(line => !line.PatchOnly && line.IsStoryText) &&
                    rows > 1000 && route.Visibility == Visibility.Visible;
                route.SelectedItem = row.StoryRoute;
                checks["routeFilter"] = list.Items.Count > 0 && list.Items.Cast<DialogueLine>().All(l => l.StoryRoute == row.StoryRoute);
                list.SelectedItem = row;
                var original = Control<TextBox>("OriginalTextPreview");
                checks["originalPreview"] = original.Visibility == Visibility.Collapsed && Control<TextBox>("TextPreview").Text == row.Original;
                Click("PatchFilterButton");
                route.SelectedItem = row.StoryRoute;
                checks["translationTab"] = Control<Button>("PatchFilterButton").Content?.ToString() == "翻译文本" &&
                    list.Items.Count > 0 && list.Items.Cast<DialogueLine>().All(l => l.HasPatchText && l.StoryRoute == row.StoryRoute);
                list.SelectedItem = row;
                string zh = row.PatchReadings!.First(p => p.Language == "zh-cn").Text;
                checks["parallelPreview"] = original.Visibility == Visibility.Visible && original.Text.Contains(row.Original, StringComparison.Ordinal) &&
                    original.Text.Contains(row.OriginalLanguage!, StringComparison.Ordinal) &&
                    Control<TextBox>("TextPreview").Text.Contains(zh, StringComparison.Ordinal) &&
                    Control<TextBox>("TextPreview").Text.Contains("[zh-cn]", StringComparison.Ordinal);

                var search = Control<TextBox>("SearchBox");
                string query = zh.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .Select(token => token.Trim()).First(token => token.Length >= 3);
                var visibleBefore = list.ItemsSource;
                stopwatch.Restart();
                search.Text = "暂未发布的检索输入 #1";
                search.Text = "暂未发布的检索输入 #2";
                search.Text = query;
                times["searchInputMs"] = stopwatch.Elapsed.TotalMilliseconds;
                checks["debounced"] = ReferenceEquals(list.ItemsSource, visibleBefore);
                Task022BrowseTests.WaitFor(() => !ReferenceEquals(list.ItemsSource, visibleBefore));
                times["searchRenderedMs"] = stopwatch.Elapsed.TotalMilliseconds;
                checks["search"] = list.Items.Cast<DialogueLine>().Any(line => line.Id == row.Id) &&
                    list.Items.Cast<DialogueLine>().All(line => line.StoryRoute == row.StoryRoute);

                string folder = Path.GetDirectoryName(Path.GetFullPath(reportPath))!;
                string comparison = SafeFiles.Child(folder, "wpf-compare.txt");
                string template = SafeFiles.Child(folder, "wpf-template.jsonl");
                stopwatch.Restart();
                Await(window.ExportProjectTextAsync(session, comparison, new UTF8Encoding(true), "台词已导出。",
                    project => MainWindow.DialogueExportRows(project, true, row.StoryRoute)));
                Await(window.ExportProjectTextAsync(session, template, new UTF8Encoding(false), "翻译模板已导出。",
                    MainWindow.TranslationTemplateRows));
                times["exportMs"] = stopwatch.Elapsed.TotalMilliseconds;
                string rendered = File.ReadAllText(comparison);
                checks["bilingualExport"] = rendered.Contains(row.Original, StringComparison.Ordinal) &&
                    rendered.Contains(zh, StringComparison.Ordinal) && rendered.Contains("[zh-cn]", StringComparison.Ordinal);
                bool exact = false;
                foreach (string line in File.ReadLines(template))
                {
                    exported++;
                    using var json = JsonDocument.Parse(line);
                    var entry = json.RootElement;
                    if (entry.GetProperty("id").GetString() == row.Id)
                        exact = entry.GetProperty("originalLanguage").GetString() == row.OriginalLanguage &&
                            entry.GetProperty("localeReadings").EnumerateArray().Any(r =>
                                r.GetProperty("language").GetString() == "zh-cn" && r.GetProperty("text").GetString() == zh);
                }
                checks["template"] = exact && exported == rows;
                search.Clear();
            }
            var listAssets = Control<ListBox>("AssetList");
            var metaButton = Control<Button>("MetaFilterButton");
            stopwatch.Restart();
            Click("MetaFilterButton");
            times["metaFilterMs"] = stopwatch.Elapsed.TotalMilliseconds;
            var assets = listAssets.Items.Cast<AssetRecord>().ToArray();
            meta = assets.Length;
            checks["meta"] = metaButton.Visibility == Visibility.Visible && meta > 0 &&
                assets.All(a => MetaAssets.IsCategory(a.BrowseCategory));
            if (engine == "Ren'Py")
            {
                var picture = assets.First(a => a.IsImage && a.MetaScriptDrops?.Any(p => p.OffsetBasis.StartsWith("RPC2")) == true);
                listAssets.SelectedItem = picture;
                checks["compiledImage"] = Control<Image>("PreviewImage").Source != null &&
                    Control<TextBlock>("PreviewMeta").Text.Contains("RPC2");
                var document = assets.First(a => a.BrowseCategory == "Meta文档" && a.Kind == "script" && a.ParentResource != null &&
                    a.MetaScriptDrops?.Any(p => p.OffsetBasis.StartsWith("RPC2")) == true);
                listAssets.SelectedItem = document;
                checks["compiledDocument"] = Control<TextBox>("TextPreview") is { Visibility: Visibility.Visible, Text.Length: >0 } &&
                    Control<TextBlock>("PreviewMeta").Text.Contains(document.MetaScriptDrops![0].Target);
            }
            Click("NavLibrary");
            checks["release"] = window.CurrentSession == null && metaButton.Visibility == Visibility.Collapsed;
        }
        catch (Exception ex) { error = ex.ToString(); }
        finally { window.Close(); }

        var tested = new[] { typeof(MainWindow).Assembly.Location, typeof(GameScanner).Assembly.Location }
            .ToDictionary(file => Path.GetFileName(file)!, SafeFiles.HashFile);
        DataJson.Save(reportPath, new { engine, projectPath, error, checks, times, routes, rows, meta, exported, tested });
        return error.Length == 0 && (engine == "Unity" ? checks.Count == 12 : engine == "Ren'Py" && checks.Count == 5) &&
            checks.Values.All(v => v) ? 0 : 1;
    }
}

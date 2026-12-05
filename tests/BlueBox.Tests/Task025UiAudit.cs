using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task025UiAudit
{
    internal static int Run(string projectPath, string settingsPath, string reportPath)
    {
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        var window = new MainWindow(true, settingsPath);
        var checks = new List<string>();
        var times = new Dictionary<string, double>();
        string engine = "", error = "";
        int named = 0, narration = 0, unresolved = 0, declared = 0, rows = 0, meta = 0, routes = 0, exported = 0;
        T Control<T>(string name) => (T)window.FindName(name);
        void Click(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Check(string name, bool passed)
        {
            if (!passed) throw new InvalidDataException("WPF " + name);
            checks.Add(name);
        }
        static void Await(Task task)
        {
            Task022BrowseTests.WaitFor(() => task.IsCompleted, 120_000);
            task.GetAwaiter().GetResult();
        }
        try
        {
            var watch = Stopwatch.StartNew();
            Await(window.OpenProjectAsync(projectPath));
            times["openMs"] = watch.Elapsed.TotalMilliseconds;
            var project = window.CurrentSession ?? throw new InvalidOperationException("项目未重开。");
            engine = project.Document.Engine;
            Check("open", window.CurrentPage == WorkspacePage.Results &&
                engine is UnityGame.Engine or StaticScenarioFiles.Renpy);
            var originals = project.Lines.Where(line => line.IsStoryText && !line.PatchOnly).ToArray();
            rows = originals.Length;
            named = originals.Count(line => line.SpeakerBindingStatus == "named" && line.Speaker.Length > 0);
            narration = originals.Count(line => line.SpeakerBindingStatus == "narrator" && line.Speaker.Length == 0);
            unresolved = originals.Count(line => line.SpeakerBindingStatus is "unresolved" or "conflict" or "missing");
            declared = originals.Count(line => line.SpeakerBindingStatus == "unresolved" && line.DeclaredSpeaker is { Length: > 0 });
            Check("compiledDialogueAndNames", rows > 1000 && named > 0 && narration > 0 &&
                project.Document.NativeScenarioRevision >= 2);
            var list = Control<ListBox>("StoryList");
            var speakers = Control<ComboBox>("SpeakerPicker");
            var routesPicker = Control<ComboBox>("RoutePicker");
            var source = Control<TextBox>("OriginalTextPreview");
            var target = Control<TextBox>("TextPreview");
            var previewTitle = Control<TextBlock>("PreviewTitle");
            var previewMeta = Control<TextBlock>("PreviewMeta");
            var main = originals.First(line => line.SpeakerBindingStatus == "named" &&
                line.StoryRoute.Length > 0 && line.SpeakerEvidence is { Length: > 0 } &&
                line.PatchReadings?.Any(p => Chinese(p) && p.Text.Length > 8) == true);
            var narrator = originals.First(line => line.SpeakerBindingStatus == "narrator" &&
                line.SpeakerEvidence is { Length: > 0 } && line.PatchReadings?.Any(Chinese) == true);
            var reading = main.PatchReadings!.First(p => Chinese(p) && p.Text.Length > 8);
            Click("StoryFilterButton");
            routes = routesPicker.Items.Count - 1;
            Check("originalTab", list.Items.Count == rows && speakers.Visibility == Visibility.Visible &&
                speakers.Items.Contains("旁白") && speakers.Items.Contains(main.DisplaySpeaker) && routes > 0);
            speakers.SelectedItem = main.DisplaySpeaker;
            Check("speakerFilter", list.Items.Contains(main) &&
                list.Items.Cast<DialogueLine>().All(line => line.DisplaySpeaker == main.DisplaySpeaker && !line.PatchOnly));
            speakers.SelectedItem = "旁白";
            Check("narratorFilter", list.Items.Contains(narrator) && list.Items.Cast<DialogueLine>()
                .All(line => line.DisplaySpeaker == "旁白" && line.SpeakerBindingStatus == "narrator"));
            if (engine == StaticScenarioFiles.Renpy)
            {
                var role = originals.First(line => line.DeclaredSpeaker is { Length: > 0 } && line.SpeakerBindingStatus == "unresolved");
                speakers.SelectedItem = role.DisplaySpeaker;
                Check("declaredRoleFilter", list.Items.Contains(role) && role.DisplaySpeaker.EndsWith("（声明名）") &&
                    list.Items.Cast<DialogueLine>().All(line => line.DisplaySpeaker == role.DisplaySpeaker &&
                        line.Speaker.Length == 0 && line.SpeakerBindingStatus == "unresolved"));
            }
            if (unresolved > declared)
            {
                speakers.SelectedItem = "说话人待解析";
                Check("unresolvedFilter", list.Items.Count > 0 &&
                    list.Items.Cast<DialogueLine>().All(line => line.DisplaySpeaker == "说话人待解析"));
            }
            speakers.SelectedItem = main.DisplaySpeaker;
            routesPicker.SelectedItem = main.StoryRoute;
            list.SelectedItem = main;
            Check("originalAndEvidence", list.Items.Count > 0 && list.Items.Cast<DialogueLine>().All(line => line.StoryRoute == main.StoryRoute) &&
                target.Text == main.Original && source.Visibility == Visibility.Collapsed &&
                previewTitle.Text == main.DisplaySpeaker && previewMeta.Text.Contains(main.SpeakerEvidence!, StringComparison.Ordinal));

            Click("PatchFilterButton");
            routesPicker.SelectedIndex = 0;
            speakers.SelectedItem = "旁白";
            list.SelectedItem = narrator;
            Check("narratorTranslation", list.Items.Contains(narrator) && list.Items.Cast<DialogueLine>()
                .All(line => line.DisplaySpeaker == "旁白" && line.HasPatchText) &&
                source.Visibility == Visibility.Visible && source.Text.Contains("旁白", StringComparison.Ordinal) &&
                target.Text.Contains(narrator.PatchReadings!.First(Chinese).Text, StringComparison.Ordinal));
            speakers.SelectedItem = main.DisplaySpeaker;
            routesPicker.SelectedItem = main.StoryRoute;
            list.SelectedItem = main;
            Check("parallelTranslation", (string)Control<Button>("PatchFilterButton").Content == "翻译文本" &&
                list.Items.Contains(main) && list.Items.Cast<DialogueLine>().All(line => line.HasPatchText &&
                    line.DisplaySpeaker == main.DisplaySpeaker && line.StoryRoute == main.StoryRoute) &&
                source.Visibility == Visibility.Visible && source.Text.Contains(main.Original, StringComparison.Ordinal) &&
                source.Text.Contains(main.OriginalSpeakerLabel, StringComparison.Ordinal) &&
                target.Text.Contains(reading.Text, StringComparison.Ordinal) &&
                target.Text.Contains(main.TranslationSpeakerLabel(reading), StringComparison.Ordinal));

            var search = Control<TextBox>("SearchBox");
            string query = reading.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(text => text.Trim()).First(text => text.Length >= 3);
            var visibleBefore = list.ItemsSource;
            watch.Restart();
            search.Text = "未选定的检索输入 1";
            search.Text = "未选定的检索输入 2";
            search.Text = query;
            times["searchInputMs"] = watch.Elapsed.TotalMilliseconds;
            Check("debounce", ReferenceEquals(list.ItemsSource, visibleBefore));
            Task022BrowseTests.WaitFor(() => !ReferenceEquals(list.ItemsSource, visibleBefore));
            times["searchRenderedMs"] = watch.Elapsed.TotalMilliseconds;
            Check("searchTranslatedLine", list.Items.Contains(main) &&
                list.Items.Cast<DialogueLine>().All(line => line.DisplaySpeaker == main.DisplaySpeaker && line.StoryRoute == main.StoryRoute));

            string folder = Path.GetDirectoryName(Path.GetFullPath(reportPath))!;
            string comparison = SafeFiles.Child(folder, "comparison.txt");
            string template = SafeFiles.Child(folder, "template.jsonl");
            watch.Restart();
            Await(window.ExportProjectTextAsync(project, comparison, new UTF8Encoding(true), "台词已导出。",
                session => MainWindow.DialogueExportRows(session, true, main.StoryRoute)));
            Await(window.ExportProjectTextAsync(project, template, new UTF8Encoding(false), "模板已导出。",
                MainWindow.TranslationTemplateRows));
            times["exportMs"] = watch.Elapsed.TotalMilliseconds;
            string rendered = File.ReadAllText(comparison);
            Check("dialogueExport", rendered.Contains(main.Original, StringComparison.Ordinal) &&
                rendered.Contains(reading.Text, StringComparison.Ordinal) &&
                rendered.Contains(main.DisplaySpeaker, StringComparison.Ordinal));
            var expected = new[] { main, narrator }.ToDictionary(line => line.Id, StringComparer.Ordinal);
            foreach (string row in File.ReadLines(template))
            {
                exported++;
                using var json = JsonDocument.Parse(row);
                if (expected.Remove(json.RootElement.GetProperty("id").GetString()!, out var line))
                {
                    var value = json.RootElement;
                    if (value.GetProperty("speakerBindingStatus").GetString() != line.SpeakerBindingStatus ||
                        value.GetProperty("displaySpeaker").GetString() != line.DisplaySpeaker ||
                        value.GetProperty("speakerEvidence").GetString() != line.SpeakerEvidence ||
                        !value.GetProperty("localeReadings").EnumerateArray().Any(p => Chinese(p.GetProperty("language").GetString())))
                        throw new InvalidDataException("模板说话人与译文证据不符。");
                }
            }
            Check("translationTemplate", expected.Count == 0 && exported == rows);

            search.Clear();
            Click("MetaFilterButton");
            var assets = Control<ListBox>("AssetList");
            var rowsMeta = assets.Items.Cast<AssetRecord>().ToArray();
            meta = rowsMeta.Length;
            Check("metaCategory", Control<Button>("MetaFilterButton").Visibility == Visibility.Visible &&
                meta >= (engine == UnityGame.Engine ? 369 : 47) && rowsMeta.All(a => MetaAssets.IsCategory(a.BrowseCategory)));
            if (engine == StaticScenarioFiles.Renpy)
            {
                var image = rowsMeta.First(a => a.IsImage && a.MetaScriptDrops?.Any(p => p.OffsetBasis.StartsWith("RPC2")) == true);
                assets.SelectedItem = image;
                Check("metaCompiledProvenance", Control<Image>("PreviewImage").Source != null &&
                    previewMeta.Text.Contains("RPC2", StringComparison.Ordinal));
            }
            Click("NavLibrary");
            Check("releaseProject", window.CurrentSession == null && Control<Button>("MetaFilterButton").Visibility == Visibility.Collapsed);
        }
        catch (Exception ex) { error = ex.ToString(); }
        finally { window.Close(); }

        var tested = new[] { typeof(MainWindow).Assembly.Location, typeof(GameScanner).Assembly.Location }
            .ToDictionary(file => Path.GetFileName(file)!, SafeFiles.HashFile);
        DataJson.Save(reportPath, new { engine, projectPath, error, checks, times, rows, named, narration, unresolved, declared, meta, routes, exported, tested });
        return error.Length == 0 ? 0 : 1;
    }

    private static bool Chinese(PatchReading reading) => Chinese(reading.Language);
    private static bool Chinese(string? locale) =>
        locale == "chinese" || locale != null && (locale.StartsWith("zh-", StringComparison.Ordinal) ||
            locale.StartsWith("zh_", StringComparison.Ordinal) || locale == "zh");
}

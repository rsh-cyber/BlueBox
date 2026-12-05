using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task025SpeakerUiTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-025 WPF Unity filters proven speakers and narration and exports their evidence",
            () => CheckView(root, UnityGame.Engine, "en-us", "zh-cn"));
        test("TASK-025 WPF Ren'Py checks both text panes without inferring a source language",
            () => CheckView(root, StaticScenarioFiles.Renpy, null, "chinese"));
        test("TASK-025 Ren'Py compiled sections are indexed as routes", () =>
        {
            var project = Task024ProjectTests.MakeProject(root, "task025-renpy-route", StaticScenarioFiles.Renpy);
            project.Lines =
            [
                new DialogueLine { Id = "line", Original = "A spoken line.", NativeSection = "landing" },
                new DialogueLine { Id = "patch", Original = "Extra translation.", PatchOnly = true, NativeSection = "unpaired-key" },
                new DialogueLine { Id = "caption", Kind = "system-text", Original = "Caption.", NativeSection = "interface" }
            ];
            DialogueOrder.Apply(project);
            var view = new ProjectBrowseView(project, CancellationToken.None);
            Check(project.Lines[0].StoryRoute == "landing" && view.Routes.Contains("landing") &&
                !view.Routes.Contains("unpaired-key") && !view.Routes.Contains("interface") &&
                project.Lines[1].StorySection == "unpaired-key" &&
                view.Find(new("story", "", null, "landing", false), CancellationToken.None).Lines?.Count == 1,
                "The native label did not become a searchable Ren'Py route.");
        });
    }

    private static void CheckView(string root, string engine, string? sourceLanguage, string targetLanguage)
    {
        var project = Task024ProjectTests.MakeProject(root, "task025-view-" + (sourceLanguage ?? "renpy"), engine);
        project.Lines =
        [
            Row("speaker", "The gate is open.", "门开了。", "Lin", "琳", "named", "dialogue"),
            Row("narrator", "I crossed the yard.", "我穿过院子。", "", "", "narrator", "narration"),
            Row("declared", "The path changed.", "路线变了。", "", "", "unresolved", "script-text", "Lin"),
            Row("unknown", "An unidentified voice.", "未知的声音。", "", "", "conflict", "script-text")
        ];
        DialogueOrder.Apply(project);
        var window = new MainWindow(true, Path.Combine(project.Root, "fixture-settings.json"));
        try
        {
            window.DisplaySession(project);
            var speakerPicker = Control<ComboBox>(window, "SpeakerPicker");
            var story = Control<ListBox>(window, "StoryList");
            Click(window, "StoryFilterButton");
            Check(speakerPicker.Visibility == Visibility.Visible && speakerPicker.Items.Contains("Lin") &&
                speakerPicker.Items.Contains("旁白") && speakerPicker.Items.Contains("Lin（声明名）") &&
                speakerPicker.Items.Contains("说话人待解析"),
                "The picker merged confirmed narration with unresolved speaker records.");
            speakerPicker.SelectedItem = "Lin";
            Check(story.Items.Cast<DialogueLine>().Select(row => row.Id).SequenceEqual(["speaker"]), "Named speaker filter mismatch.");
            speakerPicker.SelectedItem = "旁白";
            Check(story.Items.Cast<DialogueLine>().Select(row => row.Id).SequenceEqual(["narrator"]), "Narrator filter mismatch.");
            speakerPicker.SelectedItem = "Lin（声明名）";
            Check(story.Items.Cast<DialogueLine>().Select(row => row.Id).SequenceEqual(["declared"]), "Declared role filter mismatch.");
            speakerPicker.SelectedItem = "说话人待解析";
            Check(story.Items.Cast<DialogueLine>().Select(row => row.Id).SequenceEqual(["unknown"]), "Unknown speaker filter mismatch.");

            Click(window, "PatchFilterButton");
            speakerPicker.SelectedItem = "旁白";
            story.SelectedIndex = 0;
            var original = Control<TextBox>(window, "OriginalTextPreview");
            var translation = Control<TextBox>(window, "TextPreview");
            string header = sourceLanguage == null ? "原文　旁白" : "原文 [英语]　旁白";
            Check(story.Items.Count == 1 && original.Visibility == Visibility.Visible && original.Text.Contains(header) &&
                translation.Text.Contains("译文 [简体中文]　旁白") &&
                Control<TextBlock>(window, "PreviewMeta").Text.Contains("speaker proof for narrator"),
                "The translated narration lost its pane, speaker label, or provenance.");
            speakerPicker.SelectedItem = "Lin";
            story.SelectedIndex = 0;
            Check(original.Text.Contains("Lin") && translation.Text.Contains("琳") && translation.Text.Contains("门开了。"),
                "The translator-side speaker was not displayed.");
        }
        finally { window.Close(); }

        var report = ProjectOrganizer.Run(project);
        var organized = Path.Combine(project.Root, "整理结果");
        var comparison = Path.Combine(organized, "翻译文本", "逐句对照.txt");
        Check(report.Issues.Count == 0 && File.Exists(Path.Combine(organized, "文案", "按说话人", "旁白.txt")) &&
            File.ReadAllText(comparison).Contains($"译文 [{targetLanguage}]　旁白　我穿过院子。") &&
            MainWindow.DialogueExportRows(project, true, null).Any(row => row.Contains("旁白　我穿过院子。")),
            "Narration labels were lost in organizer or interactive exports.");
        var template = MainWindow.TranslationTemplateRows(project).Select(row => JsonSerializer.Deserialize<JsonElement>(row))
            .Single(row => row.GetProperty("id").GetString() == "narrator");
        Check(template.GetProperty("speaker").GetString() == "" &&
            template.GetProperty("displaySpeaker").GetString() == "旁白" &&
            template.GetProperty("speakerBindingStatus").GetString() == "narrator" &&
            template.GetProperty("speakerEvidence").GetString() == "speaker proof for narrator" &&
            template.GetProperty("localeReadings")[0].GetProperty("language").GetString() == targetLanguage &&
            (sourceLanguage == null ? !template.TryGetProperty("originalLanguage", out _) :
                template.GetProperty("originalLanguage").GetString() == sourceLanguage),
            "The translation template lost narration or invented a source language.");

        DialogueLine Row(string id, string original, string translated, string speaker, string translatedSpeaker, string proof, string kind,
            string? declaredSpeaker = null)
        {
            string evidence = engine == UnityGame.Engine ? UnityScenario.ExactPairEvidence : "Ren'Py AST translation identifier";
            var row = new
            {
                id, original, speaker, kind, declaredSpeaker, originalLanguage = sourceLanguage, nativeSection = "opening",
                sourceScript = "scenario/original", speakerBindingStatus = proof, speakerEvidence = "speaker proof for " + id,
                patchReadings = new[] { new { text = translated, speaker = translatedSpeaker, script = "scenario/translation",
                    location = "opening", line = 4, evidence, language = targetLanguage } }
            };
            return JsonSerializer.Deserialize<DialogueLine>(JsonSerializer.Serialize(row, DataJson.LineOptions), DataJson.LineOptions)!;
        }
    }

    private static void Click(MainWindow window, string name) =>
        Control<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static T Control<T>(MainWindow window, string name) where T : FrameworkElement => (T)window.FindName(name);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}

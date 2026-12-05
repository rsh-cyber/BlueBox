using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task035DesktopTests
{
    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        test("TASK-035 WPF 译文版本选项、双栏与当前行的列表摘要同步", () =>
        {
            var project = Fixture(root);
            var window = new MainWindow(true, Path.Combine(project.Root, "ui-settings.json"));
            try
            {
                window.ShowActivated = window.ShowInTaskbar = false;
                window.Show();
                window.DisplaySession(project);
                var picker = Control<ComboBox>(window, "TranslationLanguagePicker");
                var story = Control<ListBox>(window, "StoryList");
                var original = Control<TextBox>(window, "OriginalTextPreview");
                var translated = Control<TextBox>(window, "TextPreview");
                var route = Control<ComboBox>(window, "RoutePicker");
                var speaker = Control<ComboBox>(window, "SpeakerPicker");
                var row = project.Lines.Single(line => line.Id == "multi");

                Click(window, "StoryFilterButton");
                Check(picker.Visibility == Visibility.Collapsed && !Ids(story).Contains("new-ui-key"),
                    "剧情文案应隐藏译文版本筛选及仅译文的界面条目。");
                route.SelectedItem = "序章";
                speaker.SelectedItem = "Alice";
                story.SelectedItem = row;
                Click(window, "PatchFilterButton");
                Check(picker.Visibility == Visibility.Visible && AutomationProperties.GetName(picker) == "按译文版本筛选" &&
                    Names(picker).SequenceEqual(["全部译文", "简体中文", "繁体中文", "英语", "日语", "其他"]) &&
                    picker.SelectedIndex == 0 && Ids(story).SequenceEqual(["multi", "legacy"]),
                    "译文版本没有按项目中的实际版本排序，或丢失了路线和说话人筛选。");
                int simplified = translated.Text.IndexOf("译文 [简体中文]", StringComparison.Ordinal);
                int traditional = translated.Text.IndexOf("译文 [繁体中文]", StringComparison.Ordinal);
                int english = translated.Text.IndexOf("译文 [英语]", StringComparison.Ordinal);
                int other = translated.Text.IndexOf("译文 [其他]", StringComparison.Ordinal);
                Check(ReferenceEquals(story.SelectedItem, row) && original.Text == "原文 [日语]　Alice\noriginal multi" &&
                    original.Visibility == Visibility.Visible &&
                    simplified >= 0 && simplified < traditional && traditional < english && english < other &&
                    !translated.Text.Contains("脚本版本 2", StringComparison.Ordinal) && !translated.Text.Contains("脚本版本 3", StringComparison.Ordinal) &&
                    translated.Text.Contains("脚本版本 5", StringComparison.Ordinal),
                    "全语种预览没有正确展示友好标签、双栏和未升格的脚本版本。");

                Select(picker, "英语");
                Check(Ids(story).SequenceEqual(["multi"]) && ReferenceEquals(story.SelectedItem, row) &&
                    translated.Text == "译文 [英语]　Alice\nEnglish preview marker" && original.Text.Contains("original multi", StringComparison.Ordinal),
                    "切换语种后没有保留选中行，或英文对照仍夹杂其他译文。");
                Check(Excerpt(story, row, pump) == "English preview marker", "真实列表项未绑定英文摘要。");
                Select(picker, "简体中文");
                Check(ReferenceEquals(story.SelectedItem, row) && translated.Text == "译文 [简体中文]　Alice\n简中预览标识" &&
                    Excerpt(story, row, pump) == "简中预览标识", "同一行的双栏译文或列表摘要没有切回简中。");

                Click(window, "StoryFilterButton");
                Check(picker.Visibility == Visibility.Collapsed && (string)route.SelectedItem == "序章" &&
                    (string)speaker.SelectedItem == "Alice" && ReferenceEquals(story.SelectedItem, row) &&
                    original.Visibility == Visibility.Collapsed && translated.Text.StartsWith("original multi", StringComparison.Ordinal),
                    "切回剧情文案时没有恢复原文和原有筛选状态。");
                Check(row.OriginalLanguage == "ja-jp" && row.Translation == "默认中文" &&
                    row.PatchReadings!.Select(reading => reading.Language).SequenceEqual(["en-us", "zh_tw", "ko", "zh-cn"]),
                    "浏览语言改变了需要持久化的原语言、默认译文或读取顺序。");
            }
            finally { window.Close(); }
        });

        test("TASK-035 WPF 仅译文条目保留证据，传统无语种外挂项目折叠筛选器", () =>
        {
            var project = Fixture(root);
            var window = new MainWindow(true, Path.Combine(project.Root, "ui-settings.json"));
            try
            {
                window.DisplaySession(project);
                Click(window, "PatchFilterButton");
                var picker = Control<ComboBox>(window, "TranslationLanguagePicker");
                var story = Control<ListBox>(window, "StoryList");
                var original = Control<TextBox>(window, "OriginalTextPreview");
                var translated = Control<TextBox>(window, "TextPreview");
                Check(Equals(Control<Button>(window, "PatchFilterButton").Content, "汉化版文本") && Ids(story).Contains("legacy"),
                    "混合项目未保留汉化版文本命名及无语种外挂译文。");
                Select(picker, "英语");
                Check(Ids(story).SequenceEqual(["multi", "english-only", "new-ui-key"]), "英语切片遗漏仅译文条目或包含其他语种。");
                var candidates = Control<CheckBox>(window, "SuggestionOnlyBox");
                candidates.IsChecked = true;
                candidates.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(Ids(story).SequenceEqual(["english-only"]), "候选原句筛选未与当前译文版本求交集。");
                candidates.IsChecked = false;
                candidates.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                story.SelectedItem = project.Lines.Single(line => line.Id == "new-ui-key");
                Check(original.Visibility == Visibility.Collapsed && translated.Text.Contains("New menu action", StringComparison.Ordinal) &&
                    translated.Text.Contains("原句待核对", StringComparison.Ordinal) &&
                    Control<TextBlock>(window, "PreviewMeta").Text.Contains("界面文案同键证据", StringComparison.Ordinal),
                    "仅译文界面条目误显示对照原文，或未保留来源证据。");

                Select(picker, "日语");
                Check(Ids(story).SequenceEqual(["japanese-only"]) && story.SelectedItem == null && translated.Visibility == Visibility.Collapsed,
                    "切换到不含当前行的语种时保留了过期预览。");

                var official = Fixture(Path.Combine(root, "official"));
                official.Lines.RemoveAll(line => line.Id == "legacy");
                ScenarioText.Save(official, official.Lines);
                DataJson.Save(official.ProjectFile, official.Document);
                window.DisplaySession(official);
                Check(Equals(Control<Button>(window, "PatchFilterButton").Content, "翻译文本"), "直接显示纯官方内嵌多语项目时缺少翻译文本入口。");
                pump(window.OpenProjectAsync(official.Root));
                Check(Equals(Control<Button>(window, "PatchFilterButton").Content, "翻译文本"), "从缺省标记的项目 JSON 重开时缺少翻译文本入口。");

                var legacy = Project(root, "task035-legacy-view");
                legacy.Lines.Add(Row("legacy", "legacy.ks", "Alice", Reading(null, "旧式无语种翻译")));
                window.DisplaySession(legacy);
                Click(window, "PatchFilterButton");
                story.SelectedIndex = 0;
                Check(picker.Visibility == Visibility.Collapsed && Ids(story).SequenceEqual(["legacy"]) &&
                    translated.Text.Contains("汉化　Alice\n旧式无语种翻译", StringComparison.Ordinal),
                    "无语种外挂项目出现无效选择器或丢失传统预览。");
            }
            finally { window.Close(); }
        });

        test("TASK-035 WPF 裁剪所选译文的台词文件和模板并保留原语种标识", () =>
        {
            var fixture = Fixture(Path.Combine(root, "exports"));
            ScenarioText.Save(fixture, fixture.Lines);
            DataJson.Save(fixture.ProjectFile, fixture.Document);
            string lineIndex = Path.Combine(fixture.Root, "文本", "台词与原语音.jsonl");
            string originalHash = SafeFiles.HashFile(lineIndex);
            var window = new MainWindow(true, Path.Combine(fixture.Root, "ui-settings.json"));
            try
            {
                pump(window.OpenProjectAsync(fixture.Root));
                var project = window.CurrentSession ?? throw new InvalidDataException("没有打开导出用项目。");
                Click(window, "PatchFilterButton");
                var picker = Control<ComboBox>(window, "TranslationLanguagePicker");
                Select(picker, "英语");
                var language = ((ProjectBrowseView.LanguageChoice)picker.SelectedItem).Bucket;
                string name = MainWindow.DialogueExportFileName(project.Document.Title, language);
                string dialoguePath = Path.Combine(fixture.Root, name);
                string templatePath = Path.Combine(fixture.Root, "english-template.jsonl");
                pump(window.ExportProjectTextAsync(project, dialoguePath, new UTF8Encoding(true), "台词已导出。",
                    session => MainWindow.DialogueExportRows(session, true, null, language)));
                pump(window.ExportProjectTextAsync(project, templatePath, new UTF8Encoding(false), "翻译模板已导出。",
                    session => MainWindow.TranslationTemplateRows(session, language)));

                string english = File.ReadAllText(dialoguePath);
                Check(name.EndsWith("_台词_英语.txt", StringComparison.Ordinal) && english.Contains("English preview marker", StringComparison.Ordinal) &&
                    english.Contains("New menu action", StringComparison.Ordinal) && english.Contains("原句待核对", StringComparison.Ordinal) &&
                    !english.Contains("简中预览标识", StringComparison.Ordinal) && !english.Contains("繁中預覽標記", StringComparison.Ordinal) &&
                    !english.Contains("旧式无语种翻译", StringComparison.Ordinal), "单语台词文件遗漏指定版本或混入了其他译文。");
                var routed = MainWindow.DialogueExportRows(project, true, "序章", language).Single();
                Check(routed.Contains("English preview marker", StringComparison.Ordinal), "台词导出没有保留已有路线筛选。");
                var all = MainWindow.DialogueExportRows(project, true, null).ToArray();
                string comparison = all.Single(row => row.Contains("[multi]", StringComparison.Ordinal));
                Check(comparison.IndexOf("简中预览标识", StringComparison.Ordinal) < comparison.IndexOf("繁中預覽標記", StringComparison.Ordinal) &&
                    comparison.IndexOf("繁中預覽標記", StringComparison.Ordinal) < comparison.IndexOf("English preview marker", StringComparison.Ordinal) &&
                    all.Any(row => row.Contains("旧式无语种翻译", StringComparison.Ordinal)), "全量台词文件没有按语种加总或丢失了传统译文。");

                var template = File.ReadLines(templatePath).Select(row => JsonSerializer.Deserialize<JsonElement>(row))
                    .ToDictionary(row => row.GetProperty("id").GetString()!, StringComparer.Ordinal);
                var multi = template["multi"];
                Check(multi.GetProperty("translation").GetString() == "English preview marker" &&
                    multi.GetProperty("originalLanguage").GetString() == "ja-jp" &&
                    multi.GetProperty("localeReadings").EnumerateArray().Select(row => row.GetProperty("language").GetString()).SequenceEqual(["en-us"]) &&
                    template["chinese-only"].GetProperty("translation").GetString() == "已有默认简体" && template.ContainsKey("untranslated") &&
                    !template.ContainsKey("new-ui-key") && !template.ContainsKey("english-only"), "所选语种未正确预填模板、回退默认或保留原始语言标识。");
                var defaultTemplate = MainWindow.TranslationTemplateRows(project).Select(row => JsonSerializer.Deserialize<JsonElement>(row))
                    .Single(row => row.GetProperty("id").GetString() == "multi");
                Check(defaultTemplate.GetProperty("translation").GetString() == "默认中文" &&
                    defaultTemplate.GetProperty("localeReadings").EnumerateArray().Select(row => row.GetProperty("language").GetString())
                        .SequenceEqual(["en-us", "zh_tw", "ko", "zh-cn"]) && SafeFiles.HashFile(lineIndex) == originalHash,
                    "导出操作改变了磁盘索引、默认译文或原来的语种列表。");
            }
            finally { window.Close(); }
        });

        test("TASK-035 文案索引按当前语种匹配搜索结果", () =>
        {
            var view = new ProjectBrowseView(Fixture(root), CancellationToken.None);
            var filter = new ProjectBrowseView.Filter("patch-text", "简中预览标识", "Alice", "序章", false, "en");
            Check(view.Find(filter, CancellationToken.None).Lines?.Count == 0 &&
                view.Find(filter with { TranslationLanguage = "zh-Hans" }, CancellationToken.None).Lines?.Single().Id == "multi" &&
                view.Find(filter with { TranslationLanguage = null }, CancellationToken.None).Lines?.Single().Id == "multi",
                "译文搜索未使用已选语种和原有说话人/路线过滤。");
        });
    }

    private static ProjectSession Fixture(string root)
    {
        var project = Project(root, "task035-multilingual-view");
        project.Document.ScenarioRoutes = new(StringComparer.OrdinalIgnoreCase)
        {
            ["chapter1.scn"] = "序章",
            ["chapter2.scn"] = "终章"
        };
        var multi = Row("multi", "chapter1.scn", "Alice", Reading("en-us", "English preview marker"),
            Reading("zh_tw", "繁中預覽標記"), Reading("ko", "기타 번역"), Reading("zh-cn", "简中预览标识"));
        multi.OriginalLanguage = "ja-jp";
        multi.Translation = "默认中文";
        multi.ScriptVariants = [new(1, "Alice", "English preview marker"), new(2, "Alice", "简中预览标识"), new(4, "Alice", "未升格旧脚本片段")];
        var japanese = Row("japanese-only", "chapter2.scn", "Alice", Reading("jp", "日本語の訳文"));
        japanese.OriginalLanguage = "en";
        var chinese = Row("chinese-only", "chapter1.scn", "Bob", Reading("schinese", "另一条简体译文"));
        chinese.Translation = "已有默认简体";
        var english = Row("english-only", "chapter2.scn", "Bob", Reading("en", "Single English translation"));
        english.PatchOnly = true;
        english.PatchSuggestion = new("a-source", "chapter2.scn", 15, "Bob", "E5 original candidate", 0.97);
        var menuOnly = Row("new-ui-key", "main/syslangtext_en.ini", "", Reading("en", "New menu action",
            EmbeddedMultilingualText.SystemLanguageConfigEvidence + " · 界面文案同键证据"));
        menuOnly.Kind = "system-text";
        menuOnly.PatchOnly = true;
        menuOnly.Original = "New menu action";
        project.Lines =
        [
            multi,
            Row("legacy", "chapter1.scn", "Alice", Reading(null, "旧式无语种翻译")),
            chinese,
            Row("untranslated", "chapter1.scn", "Alice"),
            english,
            japanese,
            menuOnly
        ];
        return project;
    }

    private static ProjectSession Project(string root, string name)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, name));
        return new() { Root = folder.FullName, Document = new() { Title = name, Engine = "Kirikiri / XP3", MetaRevision = 1 } };
    }

    private static DialogueLine Row(string id, string script, string speaker, params PatchReading[] readings) => new()
    {
        Id = id,
        SourceScript = script,
        Original = "original " + id,
        Speaker = speaker,
        PatchReadings = readings.Length == 0 ? null : [.. readings.Select(reading => reading with { Script = script })]
    };

    private static PatchReading Reading(string? language, string text, string? evidence = null) =>
        new(text, "Alice", "fixture", "line", 1, evidence ?? (language == null ? "外挂原版配对" :
            EmbeddedMultilingualText.EmbeddedMultilingualEvidence + " · fixture")) { Language = language };

    private static T Control<T>(MainWindow window, string name) where T : FrameworkElement =>
        window.FindName(name) is T control ? control : throw new InvalidDataException("缺少窗口控件 " + name);

    private static void Click(MainWindow window, string name) =>
        Control<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static IEnumerable<string> Ids(ListBox story) => story.Items.Cast<DialogueLine>().Select(row => row.Id);

    private static string Name(ComboBox picker, object item) => item as string ??
        (string)(TypeDescriptor.GetProperties(item)[picker.DisplayMemberPath]?.GetValue(item) ?? "");

    private static IEnumerable<string> Names(ComboBox picker) => picker.Items.Cast<object>().Select(item => Name(picker, item));

    private static void Select(ComboBox picker, string name) =>
        picker.SelectedItem = picker.Items.Cast<object>().Single(item => Name(picker, item) == name);

    private static string Excerpt(ListBox story, DialogueLine row, Action<Task> pump)
    {
        story.ScrollIntoView(row);
        story.UpdateLayout();
        pump(story.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle).Task);
        var container = story.ItemContainerGenerator.ContainerFromItem(row);
        return container == null ? "" : Descendants(container).OfType<TextBlock>()
            .Single(text => text.Name == "PatchExcerptText").Text;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var next in Descendants(child)) yield return next;
        }
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidDataException(message);
    }
}

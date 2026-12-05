using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task042PerformanceAndReliabilityTests
{
    internal static void RunCore(string root, Action<string, Action> test)
    {
        test("TASK-042 辅助译文复用原文哈希并拒绝改文后的旧译文", () =>
        {
            var project = CreateProject(root, "hash");
            var line = project.Lines[0];
            var store = new AuxiliaryTranslationStore(project);
            var entry = store.Save(line, "zh-Hans", "红桥", "fixture", "ollama");

            string first = AuxiliaryTranslationStore.HashOriginal(line.Original);
            Check(ReferenceEquals(first, AuxiliaryTranslationStore.HashOriginal(line.Original)),
                "未变化的原文仍重复分配 SHA-256 结果。");
            Check(first == Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(line.Original))) &&
                entry.OriginalSha256 == first, "复用哈希改变了既有 UTF-8 SHA-256。");
            var snapshot = store.Load();
            Check(snapshot.TryGet(line, "zh-Hans", out _), "原文一致的辅助译文不可见。");

            line.Original += "・変わりました";
            Check(!snapshot.TryGet(line, "zh-Hans", out _) && !store.Delete(line, "zh-Hans"),
                "原文改变后复用了过期译文。");
        });
    }

    internal static void RunDesktop(string root, Action<string, Action> test, Action<Task> pump)
    {
        test("TASK-042 WPF 隐藏批量面板时停止更新计数，按语种维护增删", () =>
        {
            var project = CreateProject(root, "auxiliary-panel");
            var store = new AuxiliaryTranslationStore(project);
            var first = project.Lines[0];
            var second = project.Lines[1];
            store.Save(first, "zh-Hans", "红桥", "fixture", "ollama");
            store.Save(second, "ja", "白い橋", "fixture", "ollama");
            string settings = Path.Combine(Path.GetDirectoryName(project.Root)!, "Data", "settings.json");
            var window = new MainWindow(true, settings) { ShowInTaskbar = false, ShowActivated = false };
            try
            {
                window.Show();
                window.DisplaySession(project);
                Click(Find<Button>(window, "StoryFilterButton"));
                Find<ListBox>(window, "StoryList").SelectedIndex = 0;
                pump(WaitUntil(() => Find<Button>(window, "AuxTranslateButton").IsEnabled));
                var summary = Find<TextBlock>(window, "AuxBatchSelectionSummary");
                summary.Text = "隐藏状态占位";
                Invoke(window, "RefreshAuxiliaryTranslation");
                Check(summary.Text == "隐藏状态占位", "单句显示时仍在刷新隐藏的批量计数。");

                Click(Find<Button>(window, "AuxBatchButton"));
                Check(summary.Text.Contains("已译 1 条", StringComparison.Ordinal), "已加载的辅助译文计数不正确。");
                var state = typeof(MainWindow).GetField("_auxProject", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(window)
                    ?? throw new InvalidDataException("未建立辅助译文索引。");
                var update = store.Save(second, "zh-Hans", "白桥", "fixture", "ollama");
                Invoke(state, "Update", update);
                Invoke(state, "Update", update);
                Invoke(window, "RefreshAuxiliaryTranslation");
                Check(summary.Text.Contains("已译 2 条", StringComparison.Ordinal), "重复写入同一条译文增加了计数。");

                Find<ComboBox>(window, "AuxBatchTargetLanguagePicker").SelectedValue = "ja";
                Check(summary.Text.Contains("已译 1 条", StringComparison.Ordinal), "统计混入了其他语种。");
                Check(store.Delete(second, "ja"), "未能删除夹具译文。");
                Invoke(state, "Remove", second, "ja");
                Invoke(window, "RefreshAuxiliaryTranslation");
                Check(summary.Text.Contains("已译 0 条", StringComparison.Ordinal), "删除译文后计数未更新。");

                Find<ComboBox>(window, "AuxBatchTargetLanguagePicker").SelectedValue = "zh-Hans";
                var rows = Find<ListBox>(window, "StoryList");
                var badge = AuxTranslatedBadgeConverter.GetContext(rows) as Predicate<DialogueLine>;
                Check(badge?.Invoke(first) == true, "原文命中时行徽章未显示。");
                first.Original += "（改稿）";
                Check(badge?.Invoke(first) == false, "原文变更后仍显示旧译文徽章。");
                Click(Find<Button>(window, "AuxBatchCheckUntranslatedButton"));
                Check(summary.Text.Contains("已勾选 1 条", StringComparison.Ordinal),
                    "勾选未翻译项时没有发现失效译文。");
            }
            finally { window.Close(); }
        });
    }

    private static ProjectSession CreateProject(string root, string name)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "task042-aux", name, "project")).FullName;
        var project = new ProjectSession { Root = folder, Document = new() { Title = "辅助翻译缓存样本", Engine = "Kirikiri / XP3" } };
        project.Lines.Add(new() { Id = "row-a", Original = "赤い橋。", Kind = "dialogue", Speaker = "灯" });
        project.Lines.Add(new() { Id = "row-b", Original = "白い橋。", Kind = "dialogue", Speaker = "灯" });
        return project;
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, limit.Token);
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static T Find<T>(FrameworkElement target, string name) where T : FrameworkElement =>
        target.FindName(name) as T ?? throw new InvalidDataException("找不到控件 " + name);

    private static object? Invoke(object target, string name, params object[] args) =>
        (target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidDataException("找不到方法 " + name)).Invoke(target, args);

    private static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidDataException(reason);
    }
}

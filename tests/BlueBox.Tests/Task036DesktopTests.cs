using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using BlueBox.Core;
using BlueBox.Desktop;

internal static partial class Task036DesktopTests
{
    private static readonly string[] Originals = ["原文甲・赤い橋", "原文乙・青い橋", "原文丙・白い橋", "原文丁・緑の橋"];
    private static readonly string[] Translations = ["红桥的译文", "蓝桥的译文", "白桥的译文", "绿桥的译文"];

    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        RunTask114Translation(root, test, pump);
        test("TASK-036 WPF 翻译设置使用环回服务、保存密钥并导入项目说话人", () =>
        {
            using var server = new TranslationServer();
            var fixture = Create(root, "settings");
            var window = Open(fixture, pump);
            try
            {
                Click(window, "NavTranslationSettings");
                var page = Get<FrameworkElement>(window, "TranslationSettingsView");
                Check(window.CurrentPage.ToString() == "TranslationSettings" && page.IsVisible, "翻译设置页未显示。");
                var preset = Get<ComboBox>(page, "TranslationPresetBox");
                var url = Get<TextBox>(page, "TranslationBaseUrlBox");
                preset.SelectedValue = "lm-studio";
                Check(url.Text == "http://127.0.0.1:1234/v1", "LM Studio 预设未填充接口。");
                preset.SelectedValue = "ollama";
                Check(url.Text == "http://127.0.0.1:11434/v1", "Ollama 预设未填充接口。");

                var key = Get<PasswordBox>(page, "TranslationApiKeyBox");
                url.Clear();
                key.Password = TranslationServer.FixtureKey;
                Click(page, "TranslationSaveSettingsButton");
                Check(!File.Exists(SettingsPath(fixture)) && key.Password.Length > 0 &&
                    Get<TextBlock>(page, "TranslationSaveStatusLabel").Text.Contains("填写接口地址", StringComparison.Ordinal),
                    "无接口地址时保存了无法绑定来源的密钥。");

                url.Text = server.RootUrl;
                Click(page, "TranslationFetchModelsButton");
                var models = Get<ComboBox>(page, "TranslationModelList");
                Wait(pump, () => models.Items.Contains("fixture-model"), "模型列表未从环回服务返回。");
                models.SelectedItem = "fixture-model";
                Check(Get<TextBox>(page, "TranslationModelBox").Text == "fixture-model", "选择模型未同步模型名。");
                Click(page, "TranslationTestButton");
                Wait(pump, () => server.ModelRequests == 2 &&
                    Get<TextBlock>(page, "TranslationStatusLabel").Text.Contains("成功", StringComparison.Ordinal), "连接测试未成功。");
                Click(page, "TranslationSaveSettingsButton");
                string path = SettingsPath(fixture);
                Wait(pump, () => File.Exists(path) && Get<PasswordBox>(page, "TranslationApiKeyBox").Password.Length == 0, "翻译设置未保存。");
                using var settings = JsonDocument.Parse(File.ReadAllText(path));
                Check(settings.RootElement.GetProperty("model").GetString() == "fixture-model" &&
                    !File.ReadAllText(path).Contains(TranslationServer.FixtureKey, StringComparison.Ordinal) &&
                    server.AuthorizedModelRequests == 2, "密钥落盘或请求鉴权不正确。");

                Get<ComboBox>(page, "TranslationGlossaryScopeBox").SelectedValue = "project";
                Click(page, "TranslationImportSpeakersButton");
                var glossary = Get<DataGrid>(page, "TranslationGlossaryGrid");
                Check(glossary.Items.Count == 2, "项目说话人未去重导入为术语骨架。");
                Click(page, "TranslationSaveGlossaryButton");
                Check(File.Exists(Path.Combine(fixture.Project.Root, "文本", "翻译术语表.json")), "项目术语表未隔离保存。");
                Click(window, "BackToTranslationResults");
                Check(window.CurrentPage == WorkspacePage.Results, "设置页未返回原项目结果。");
            }
            finally { window.Close(); }
        });

        test("TASK-036 WPF 单句流式翻译展开下栏、重开和清除并隔离原文索引", () =>
        {
            using var server = new TranslationServer();
            var fixture = Create(root, "single");
            Configure(fixture, server);
            using var gate = server.Hold(0);
            var window = Open(fixture, pump);
            try
            {
                var list = Story(window);
                var row = (DialogueLine)list.Items[0];
                list.SelectedItem = row;
                Check(!PanelOpen(window) && Badge(list, row, pump).Visibility == Visibility.Collapsed,
                    "空白译文占用了下栏空间或显示了标签。");
                var originalHash = CanonicalHash(fixture);
                Wait(pump, () => Get<Button>(window, "AuxTranslateButton").IsEnabled, "辅助译文读取未就绪。");
                Click(window, "AuxTranslateButton");
                Wait(pump, () => gate.Arrived.IsCompleted && PanelOpen(window) && Preview(window).Text == Translations[0][..2],
                    "流式片段未及时显示，或预览含有推理内容。");
                Check(Badge(list, row, pump).Visibility == Visibility.Collapsed, "尚未落盘就标记为已译。");
                gate.Release();
                Wait(pump, () => ReadTranslations(fixture).Count == 1 && Preview(window).Text == Translations[0] &&
                    Get<Button>(window, "AuxClearButton").IsEnabled, "单句译文未完成并保存。");
                Check(Badge(list, row, pump).Visibility == Visibility.Visible &&
                    Get<Button>(window, "PatchFilterButton").Visibility == Visibility.Collapsed &&
                    row.PatchReadings == null && !row.HasPatchText && row.Translation.Length == 0 &&
                    CanonicalHash(fixture) == originalHash, "辅助译文污染了官方通道或原文索引。");

                pump(window.OpenProjectAsync(fixture.Project.Root));
                list = Story(window);
                row = (DialogueLine)list.Items[0];
                list.SelectedItem = row;
                Wait(pump, () => PanelOpen(window) && Preview(window).Text == Translations[0], "重开未恢复辅助译文。");
                var language = Get<ComboBox>(window, "AuxTargetLanguagePicker");
                Check(language.IsEnabled, "译文显示时目标语种仍在加载。");
                language.SelectedValue = "en";
                Check(Equals(language.SelectedValue, "en") && !PanelOpen(window) && Badge(list, row, pump).Visibility == Visibility.Collapsed,
                    "切换目标语种仍显示原语种的辅助译文。");
                language.SelectedValue = "zh-Hans";
                Check(PanelOpen(window), "切回目标语种未恢复译文。");
                Click(window, "AuxClearButton");
                Wait(pump, () => !PanelOpen(window) && ReadTranslations(fixture).Count == 0, "清除译文未恢复原文面板。");
                Check(Badge(list, row, pump).Visibility == Visibility.Collapsed && CanonicalHash(fixture) == originalHash,
                    "清除译文后遗留标签或改变原文索引。");
            }
            finally { window.Close(); }
        });

        test("TASK-036 WPF 批量勾选、专用选择面板、暂停停止、续翻、失败重试与官方双栏隔离", () =>
        {
            using var server = new TranslationServer();
            var fixture = Create(root, "batch", official: true);
            Configure(fixture, server);
            using var first = server.Hold(0);
            using var second = server.Hold(1);
            server.FailOnce(2);
            var window = Open(fixture, pump);
            try
            {
                string originalHash = CanonicalHash(fixture);
                string comparisonHash = SafeFiles.HashFile(fixture.Comparison);

                // 顶部筛选栏在“全部”页就已展示批量翻译和翻译设置按钮
                var batchBtn = Get<Button>(window, "AuxBatchButton");
                var settingsBtn = Get<Button>(window, "ResultsTranslationSettingsButton");
                Check(batchBtn.Visibility == Visibility.Visible && settingsBtn.Visibility == Visibility.Visible,
                    "批量翻译与翻译设置按钮未移动到结果筛选栏。");

                // 从“全部”页直接点击批量翻译：自动切到原文列表，隐藏单句原文/译文详情，展示专用批量面板与左侧勾选框
                Click(window, "AuxBatchButton");
                var list = Get<ListBox>(window, "StoryList");
                var singleHost = Get<FrameworkElement>(window, "SinglePreviewHost");
                var batchPanel = Get<FrameworkElement>(window, "BatchTranslationPanel");
                Wait(pump, () => list.Visibility == Visibility.Visible && list.Items.Count == 4 &&
                    batchPanel.Visibility == Visibility.Visible && singleHost.Visibility == Visibility.Collapsed &&
                    Get<Button>(window, "AuxBatchCheckUntranslatedButton").IsEnabled,
                    "点击批量翻译未切到原文勾选视图与专用批量面板。");
                Check(Get<FrameworkElement>(window, "AuxTranslationToolbar").Visibility == Visibility.Collapsed &&
                    !PanelOpen(window), "批量翻译界面不应显示原文案或单句译文工具栏。");

                var row0 = (DialogueLine)list.Items[0];
                var row1 = (DialogueLine)list.Items[1];
                var row2 = (DialogueLine)list.Items[2];
                var row3 = (DialogueLine)list.Items[3];
                Check(RowCheckBox(list, row0, pump).Visibility == Visibility.Visible, "进入批量翻译后左侧列表未显示勾选框。");

                // 验证一键全选与清空勾选
                Click(window, "AuxBatchCheckAllButton");
                Check(RowCheckBox(list, row0, pump).IsChecked == true && RowCheckBox(list, row3, pump).IsChecked == true &&
                    Get<TextBlock>(window, "AuxBatchSelectionSummary").Text.Contains("已勾选 4 条", StringComparison.Ordinal),
                    "全选当前列表未同步勾选框与选择统计。");
                Click(window, "AuxBatchClearChecksButton");
                Check(RowCheckBox(list, row0, pump).IsChecked == false && RowCheckBox(list, row3, pump).IsChecked == false &&
                    Get<TextBlock>(window, "AuxBatchSelectionSummary").Text.Contains("已勾选 0 条", StringComparison.Ordinal),
                    "清空勾选未清除勾选状态。");

                // 验证点击整个文本行框即可切换勾选（不必点到勾选框），且点击勾选框同样正常
                ClickRowBody(list, row0, pump);
                Check(RowCheckBox(list, row0, pump).IsChecked == true, "批量模式下点击文本整行未能勾选。");
                ClickRowBody(list, row0, pump);
                Check(RowCheckBox(list, row0, pump).IsChecked == false, "批量模式下再次点击文本整行未能取消勾选。");
                ClickRowBody(list, row0, pump);
                ToggleRowCheck(list, row1, true, pump);
                Click(window, "StoryFilterButton");
                Check(batchPanel.Visibility == Visibility.Visible && singleHost.Visibility == Visibility.Collapsed,
                    "批量模式下不应因点击文案筛选按钮而意外退出批量翻译。");
                var scopes = Get<ComboBox>(window, "AuxBatchScopePicker");
                Check(scopes.Items.Count == 3 && scopes.SelectedIndex == 0 &&
                    Get<TextBlock>(window, "AuxBatchSelectionSummary").Text.Contains("已勾选 2 条", StringComparison.Ordinal),
                    "勾选条目后批量范围或统计未同步。");
                Wait(pump, () => Get<Button>(window, "AuxBatchStartButton").IsEnabled, "勾选批量入口未就绪。");
                Click(window, "AuxBatchStartButton");
                Wait(pump, () => first.Arrived.IsCompleted, "勾选批量未从首句开始。");
                Click(window, "AuxBatchPauseButton");
                first.Release();
                Wait(pump, () => ReadTranslations(fixture).ContainsKey("fixture-0"), "暂停时未保存当前已完成句。");
                Check(server.Calls(1) == 0, "暂停后仍启动了下一句。");
                Click(window, "AuxBatchPauseButton");
                Wait(pump, () => second.Arrived.IsCompleted, "继续后未启动待翻的第二句。");
                list.SelectedItem = row1;
                Check(batchPanel.Visibility == Visibility.Visible && singleHost.Visibility == Visibility.Collapsed && !PanelOpen(window),
                    "批量翻译期间点击条目不应弹出单句原文/译文预览。");
                Click(window, "AuxBatchStopButton");
                Wait(pump, () => Get<Button>(window, "AuxBatchStartButton").IsEnabled, "停止后批量任务未结束。");
                second.Release();
                Check(ReadTranslations(fixture).Count == 1 && server.Calls(2) == 0, "停止未保留已完成进度或多选翻到了未选行。");

                // 验证“仅勾未译”会排除已译的第 1 句并勾选其余 3 句
                Click(window, "AuxBatchCheckUntranslatedButton");
                Check(RowCheckBox(list, row0, pump).IsChecked == false &&
                    RowCheckBox(list, row1, pump).IsChecked == true &&
                    RowCheckBox(list, row2, pump).IsChecked == true &&
                    RowCheckBox(list, row3, pump).IsChecked == true &&
                    Get<TextBlock>(window, "AuxBatchSelectionSummary").Text.Contains("已勾选 3 条", StringComparison.Ordinal),
                    "仅勾未译未准确排除已译条目。");

                scopes.SelectedIndex = 2;
                Click(window, "AuxBatchStartButton");
                var retry = Get<Button>(window, "AuxBatchRetryButton");
                Wait(pump, () => retry.IsEnabled && ReadTranslations(fixture).Count == 3, "全部原文续翻未跳过成功句或未继续处理失败后的下一句。");
                Check(server.Calls(0) == 1 && server.Calls(1) == 2 && server.Calls(2) == 1 && server.Calls(3) == 1,
                    "全部原文续翻请求范围错误。");
                Click(window, "AuxBatchRetryButton");
                Wait(pump, () => ReadTranslations(fixture).Count == 4 && !retry.IsEnabled &&
                    Get<Button>(window, "AuxBatchStartButton").IsEnabled, "重试失败项未完成。");
                Check(server.Calls(0) == 1 && server.Calls(2) == 2 && server.Calls(3) == 1, "重试重复提交了成功行。");

                // 退出批量翻译，回到单句详情查看每条译文与已译标签
                Click(window, "AuxBatchCloseButton");
                Check(batchPanel.Visibility == Visibility.Collapsed && singleHost.Visibility == Visibility.Visible &&
                    RowCheckBox(list, row0, pump).Visibility == Visibility.Collapsed,
                    "退出批量翻译未恢复单句详情或未隐藏勾选框。");
                foreach (var row in list.Items.OfType<DialogueLine>())
                {
                    list.SelectedItem = row;
                    Check(Badge(list, row, pump).Visibility == Visibility.Visible &&
                        Preview(window).Text == ReadTranslations(fixture)[row.Id], "批量完成后的标签或选中行译文错误。");
                }

                // 顶部“翻译设置”按钮可直达设置页并返回，且切换页面会统一退出批量翻译模式
                Click(window, "AuxBatchButton");
                Check(batchPanel.Visibility == Visibility.Visible, "未能再次进入批量翻译模式。");
                Click(window, "ResultsTranslationSettingsButton");
                Check(window.CurrentPage == WorkspacePage.TranslationSettings, "筛选栏翻译设置按钮未进入设置页。");
                Click(window, "BackToTranslationResults");
                Check(window.CurrentPage == WorkspacePage.Results &&
                    batchPanel.Visibility == Visibility.Collapsed && singleHost.Visibility == Visibility.Visible,
                    "切换页面后再返回结果页时未能统一退出批量翻译模式。");

                var patch = Get<Button>(window, "PatchFilterButton");
                Check(Equals(patch.Content, "翻译文本"), "官方多语入口丢失。");
                Click(window, "PatchFilterButton");
                list.SelectedIndex = 0;
                Check(!PanelOpen(window) && Get<FrameworkElement>(window, "AuxTranslationToolbar").Visibility == Visibility.Collapsed &&
                    batchPanel.Visibility == Visibility.Collapsed && singleHost.Visibility == Visibility.Visible &&
                    Get<ComboBox>(window, "TranslationLanguagePicker").Visibility == Visibility.Visible &&
                    Get<TextBox>(window, "OriginalTextPreview").Visibility == Visibility.Visible &&
                    Get<TextBox>(window, "TextPreview").Text.Contains("官方译句", StringComparison.Ordinal) &&
                    !Get<TextBox>(window, "TextPreview").Text.Contains(Translations[0], StringComparison.Ordinal) &&
                    CanonicalHash(fixture) == originalHash && SafeFiles.HashFile(fixture.Comparison) == comparisonHash,
                    "辅助翻译干扰了官方译文页、原文或整理文件。");
            }
            finally { window.Close(); }
        });

        test("TASK-036 WPF 当前筛选范围与翻译任务在导航、切项目和关闭时取消", () =>
        {
            using var server = new TranslationServer();
            var fixture = Create(root, "lifecycle");
            var other = Create(root, "another-project");
            var window = Open(fixture, pump);
            bool closed = false;
            window.Closed += (_, _) => closed = true;
            try
            {
                var list = Story(window);
                list.SelectedIndex = 0;
                Wait(pump, () => Get<Button>(window, "AuxTranslateButton").IsEnabled, "原文操作未就绪。");
                Click(window, "AuxTranslateButton");
                Wait(pump, () => Get<TextBlock>(window, "AuxTranslationStatus").Text.Contains("填写接口地址和模型", StringComparison.Ordinal) &&
                    Get<Button>(window, "AuxTranslateButton").IsEnabled, "未配置时缺少无弹窗的翻译设置引导。");
                Check(!PanelOpen(window) && server.Calls(0) == 0, "未配置时启动了翻译。");

                Configure(fixture, server);
                using var filtered = server.Hold(1);
                Get<ComboBox>(window, "SpeakerPicker").SelectedItem = "青";
                Check(list.Items.Count == 2, "说话人筛选没有收敛到验证范围。");
                Click(window, "AuxBatchButton");
                Get<ComboBox>(window, "AuxBatchScopePicker").SelectedIndex = 1;
                Click(window, "AuxBatchStartButton");
                Wait(pump, () => filtered.Arrived.IsCompleted, "当前筛选范围未启动对应行。");
                Check(server.Calls(0) == 0 && server.Calls(2) == 0, "当前筛选范围提交了未筛中的行。");
                Click(window, "NavLibrary");
                Check(window.CurrentPage == WorkspacePage.Library && window.CurrentSession == null, "返回资源库未释放项目。");
                pump(window.OpenProjectAsync(fixture.Project.Root));
                list = Story(window);
                list.SelectedIndex = 0;
                Wait(pump, () => Get<Button>(window, "AuxTranslateButton").IsEnabled, "从资源库重开时未结束旧翻译。");
                filtered.Release();
                Check(ReadTranslations(fixture).Count == 0, "返回资源库后保存了被取消的请求。");

                using var switched = server.Hold(0);
                Click(window, "AuxTranslateButton");
                Wait(pump, () => switched.Arrived.IsCompleted && PanelOpen(window), "切项目验收未进入流式翻译。");
                pump(window.OpenProjectAsync(other.Project.Root));
                list = Story(window);
                list.SelectedIndex = 2;
                Wait(pump, () => Get<Button>(window, "AuxTranslateButton").IsEnabled, "切换项目没有完成旧会话的取消。");
                switched.Release();
                Check(!PanelOpen(window) && ReadTranslations(fixture).Count == 0 && ReadTranslations(other).Count == 0,
                    "切换项目后串用了旧项目译文。");

                using var closing = server.Hold(2);
                Click(window, "AuxTranslateButton");
                Wait(pump, () => closing.Arrived.IsCompleted && PanelOpen(window), "关窗验收未进入流式翻译。");
                window.Close();
                Wait(pump, () => closed, "窗口未等待在途翻译取消并正常关闭。");
                closing.Release();
                Check(ReadTranslations(other).Count == 0, "关窗后保存了未完成的请求。");
            }
            finally { if (!closed) window.Close(); }
        });

        test("TASK-036 WPF 最小窗口高度下原文与辅助译文位于按钮上方且不被挤扁", () =>
        {
            var fixture = Create(root, "min-height-layout");
            fixture.Project.Document.TextStatus = "12,177 段剧情文案，4,752 段已匹配语音条目，另有 479 段辅助文案，12,402 段附内嵌多语译文，已核验译文语种为简体中文、繁体中文、英语，7,434 条绑定说话人，0 条确认旁白，0 条说话人待核";
            fixture.Project.Document.OrganizationStatus = "已按新版规则整理 13,261 项资源，生成 4 份多语对照视图。";
            DataJson.Save(fixture.Project.ProjectFile, fixture.Project.Document);

            var store = new AuxiliaryTranslationStore(fixture.Project);
            var longTranslation = string.Join("\n", Enumerable.Range(1, 18).Select(n => $"第 {n} 行较长辅助译文内容，用于验证长文本滚动条与最小高度保护。"));
            store.Save(fixture.Project.Lines[0], "zh-Hans", longTranslation, "deepseek-flash", "openai-compatible");

            var window = new MainWindow(true, fixture.LibrarySettings) { ShowActivated = false, ShowInTaskbar = false, Width = 1080, Height = 720 };
            try
            {
                window.Show();
                pump(window.OpenProjectAsync(fixture.Project.Root));
                var list = Story(window);
                Wait(pump, () => Get<Button>(window, "AuxTranslateButton").IsEnabled || list.Items.Count > 0, "最小高度测试未能加载文案列表。");

                void FlushLayout()
                {
                    window.UpdateLayout();
                    pump(window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render).Task);
                    window.UpdateLayout();
                }

                // 1. Untranslated line: original box visible with full min-height, aux area collapsed.
                list.SelectedIndex = 1;
                Wait(pump, () => Get<Button>(window, "AuxTranslateButton").IsEnabled, "未译台词未就绪。");
                FlushLayout();
                var textBox = Get<TextBox>(window, "TextPreview");
                var auxArea = Get<FrameworkElement>(window, "AuxTranslationArea");
                var auxPreview = Preview(window);
                var toolbar = Get<FrameworkElement>(window, "AuxTranslationToolbar");
                var meta = Get<FrameworkElement>(window, "PreviewMeta");
                var scroller = Get<ScrollViewer>(window, "PreviewScrollViewer");
                Check(textBox.ActualHeight >= 72 && auxArea.Visibility == Visibility.Collapsed && auxArea.ActualHeight == 0,
                    $"最小窗口高度下未译状态异常：TextPreview={textBox.ActualHeight:F1}, AuxArea={auxArea.ActualHeight:F1}。");

                // 2. Translated line: both original and aux translation stay visible and ordered above toolbar.
                list.SelectedIndex = 0;
                Wait(pump, () => PanelOpen(window) && auxPreview.Text.Contains("第 18 行"), "已译台词未展开下栏。");
                FlushLayout();
                Check(textBox.ActualHeight >= 72 && auxArea.ActualHeight >= 100 && auxPreview.ActualHeight >= 60,
                    $"最小窗口高度下译文区被挤扁：TextPreview={textBox.ActualHeight:F1}, AuxArea={auxArea.ActualHeight:F1}, AuxPreview={auxPreview.ActualHeight:F1}。");

                double TopOf(FrameworkElement element) => element.TransformToAncestor(scroller).Transform(new Point(0, 0)).Y;
                double metaY = TopOf(meta), textY = TopOf(textBox), auxY = TopOf(auxArea), toolbarY = TopOf(toolbar);
                Check(metaY < textY && textY < auxY && auxY < toolbarY,
                    $"右侧布局顺序不符预期：meta={metaY:F1}, text={textY:F1}, aux={auxY:F1}, toolbar={toolbarY:F1}。");
                Check(auxPreview.ExtentHeight > auxPreview.ViewportHeight,
                    $"长译文未启用文本框内部滚动：extent={auxPreview.ExtentHeight:F1}, viewport={auxPreview.ViewportHeight:F1}。");

                // 3. Opening batch panel switches right card exclusively to batch selection UI (hiding single-line preview)
                //    and closing it restores the single-line preview with full min-heights.
                var singleHost = Get<FrameworkElement>(window, "SinglePreviewHost");
                var batchPanel = Get<FrameworkElement>(window, "BatchTranslationPanel");
                Click(window, "AuxBatchButton");
                FlushLayout();
                Check(singleHost.Visibility == Visibility.Collapsed && batchPanel.Visibility == Visibility.Visible &&
                    batchPanel.ActualHeight >= 150 && RowCheckBox(list, (DialogueLine)list.Items[0], pump).Visibility == Visibility.Visible,
                    $"打开批量面板后界面异常：SingleHost={singleHost.Visibility}, BatchPanel={batchPanel.ActualHeight:F1}。");
                Click(window, "AuxBatchCloseButton");
                FlushLayout();
                Check(singleHost.Visibility == Visibility.Visible && batchPanel.Visibility == Visibility.Collapsed &&
                    textBox.ActualHeight >= 72 && auxPreview.ActualHeight >= 60,
                    $"退出批量面板后单句预览高度未恢复：TextPreview={textBox.ActualHeight:F1}, AuxPreview={auxPreview.ActualHeight:F1}。");
            }
            finally { window.Close(); }
        });
    }

    private sealed record Fixture(ProjectSession Project, string LibrarySettings, string Comparison);

    private static Fixture Create(string root, string name, bool official = false)
    {
        string home = Directory.CreateDirectory(Path.Combine(root, "task036-desktop", name)).FullName;
        var project = new ProjectSession
        {
            Root = Directory.CreateDirectory(Path.Combine(home, "result")).FullName,
            Document = new() { Engine = "Kirikiri / XP3", Title = name, SourceRoot = Directory.CreateDirectory(Path.Combine(home, "source")).FullName }
        };
        for (int i = 0; i < Originals.Length; i++)
        {
            var line = new DialogueLine
            {
                Id = "fixture-" + i, SourceScript = "scene/main.ks", SourceLine = i + 1, Original = Originals[i],
                Kind = "dialogue", Speaker = i % 2 == 0 ? "灯" : "青"
            };
            if (i == 0 && official)
            {
                line.OriginalLanguage = "ja";
                line.PatchReadings = [new("官方译句", line.Speaker, line.SourceScript, "slots[1]", 1,
                    EmbeddedMultilingualText.EmbeddedMultilingualEvidence + " · synthetic") { Language = "zh-Hans" }];
            }
            project.Lines.Add(line);
        }
        ScenarioText.Save(project, project.Lines);
        ProjectRepository.WriteAssetIndex(project);
        DataJson.Save(project.ProjectFile, project.Document);
        if (official) ProjectOrganizer.Run(project, allowExternalMediaTools: false);
        return new(project, Path.Combine(home, "Data", "settings.json"),
            Path.Combine(project.Root, "整理结果", "翻译文本", "逐句对照.txt"));
    }

    private static string SettingsPath(Fixture fixture) => Path.Combine(Path.GetDirectoryName(fixture.LibrarySettings)!, "translator-settings.json");
    private static string CanonicalHash(Fixture fixture) => SafeFiles.HashFile(Path.Combine(fixture.Project.Root, "文本", "台词与原语音.jsonl"));

    private static void Configure(Fixture fixture, TranslationServer server) => DataJson.Save(SettingsPath(fixture),
        new { presetId = "ollama", baseUrl = server.RootUrl, model = "fixture-model", targetLanguage = "zh-Hans", contextWindow = 0, stream = true });

    private static Dictionary<string, string> ReadTranslations(Fixture fixture)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        string path = Path.Combine(fixture.Project.Root, "文本", "辅助翻译.jsonl");
        if (!File.Exists(path)) return result;
        try
        {
            foreach (string line in File.ReadAllLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var row = JsonDocument.Parse(line);
                result[row.RootElement.GetProperty("lineId").GetString()!] = row.RootElement.GetProperty("translatedText").GetString()!;
            }
        }
        catch (Exception error) when (error is IOException or JsonException) { return []; }
        return result;
    }

    private static MainWindow Open(Fixture fixture, Action<Task> pump)
    {
        var window = new MainWindow(true, fixture.LibrarySettings) { ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        pump(window.OpenProjectAsync(fixture.Project.Root));
        return window;
    }

    private static ListBox Story(MainWindow window)
    {
        Click(window, "StoryFilterButton");
        return Get<ListBox>(window, "StoryList");
    }

    private static bool PanelOpen(MainWindow window) =>
        Get<FrameworkElement>(window, "AuxTranslationArea").Visibility == Visibility.Visible &&
        Get<RowDefinition>(window, "AuxTranslationRow").Height.IsStar;

    private static TextBox Preview(MainWindow window) => Get<TextBox>(window, "AuxTranslationPreview");

    private static T Get<T>(FrameworkElement parent, string name) where T : DependencyObject =>
        parent.FindName(name) is T value ? value : throw new InvalidDataException("缺少窗口控件 " + name);

    private static void Click(FrameworkElement parent, string name) => Get<Button>(parent, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static FrameworkElement Badge(ListBox list, DialogueLine row, Action<Task> pump)
    {
        var item = RowContainer(list, row, pump);
        return FindChild<FrameworkElement>(item, "AuxTranslatedBadge") ?? throw new InvalidDataException("缺少已译标签。");
    }

    private static CheckBox RowCheckBox(ListBox list, DialogueLine row, Action<Task> pump)
    {
        var item = RowContainer(list, row, pump);
        return FindChild<CheckBox>(item, "AuxBatchCheck") ?? throw new InvalidDataException("缺少批量勾选框。");
    }

    private static void ToggleRowCheck(ListBox list, DialogueLine row, bool isChecked, Action<Task> pump)
    {
        var checkBox = RowCheckBox(list, row, pump);
        checkBox.SetCurrentValue(CheckBox.IsCheckedProperty, isChecked);
        checkBox.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        pump(list.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle).Task);
    }

    private static void ClickRowBody(ListBox list, DialogueLine row, Action<Task> pump)
    {
        var item = RowContainer(list, row, pump);
        var text = FindExcerptText(item, row.Excerpt) ?? (UIElement)item;
        text.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
        {
            RoutedEvent = Mouse.PreviewMouseDownEvent,
            Source = text
        });
        pump(list.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle).Task);
    }

    private static TextBlock? FindExcerptText(DependencyObject node, string excerpt)
    {
        if (node is TextBlock text && text.Text == excerpt) return text;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            if (FindExcerptText(VisualTreeHelper.GetChild(node, i), excerpt) is { } match) return match;
        }
        return null;
    }

    private static ListBoxItem RowContainer(ListBox list, DialogueLine row, Action<Task> pump)
    {
        list.ScrollIntoView(row);
        list.UpdateLayout();
        pump(list.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle).Task);
        return list.ItemContainerGenerator.ContainerFromItem(row) as ListBoxItem ?? throw new InvalidDataException("未生成测试列表行。");
    }

    private static T? FindChild<T>(DependencyObject node, string name) where T : FrameworkElement
    {
        if (node is T found && found.Name == name) return found;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            if (FindChild<T>(VisualTreeHelper.GetChild(node, i), name) is { } match) return match;
        }
        return null;
    }

    private static void Wait(Action<Task> pump, Func<bool> predicate, string message)
    {
        async Task AwaitCondition()
        {
            var timeout = System.Diagnostics.Stopwatch.StartNew();
            while (!predicate() && timeout.Elapsed < TimeSpan.FromSeconds(8)) await Task.Delay(15);
            Check(predicate(), message);
        }
        pump(AwaitCondition());
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidDataException(message);
    }

    private sealed class TranslationServer : IDisposable
    {
        internal const string FixtureKey = "task036-test-key";
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly ConcurrentBag<Task> clients = [];
        private readonly ConcurrentDictionary<int, Gate> gates = [];
        private readonly ConcurrentDictionary<int, int> calls = [];
        private readonly ConcurrentDictionary<int, byte> failures = [];
        private readonly Task worker;
        private int modelRequests, authorized;

        internal TranslationServer()
        {
            listener.Start();
            worker = ListenAsync();
        }

        internal string RootUrl => $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        internal int ModelRequests => Volatile.Read(ref modelRequests);
        internal int AuthorizedModelRequests => Volatile.Read(ref authorized);
        internal int Calls(int line) => calls.GetValueOrDefault(line);
        internal readonly ConcurrentQueue<string> Messages = new();
        internal Gate Hold(int line) => gates[line] = new();
        internal void FailOnce(int line) => failures[line] = 0;

        private async Task ListenAsync()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                    clients.Add(ReadRequestAsync(await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false)));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (SocketException) when (stop.IsCancellationRequested) { }
        }

        private async Task ReadRequestAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var token = stop.Token;
                    using var stream = client.GetStream();
                    var header = new List<byte>();
                    var single = new byte[1];
                    while (header.Count < 32768 && await stream.ReadAsync(single, token).ConfigureAwait(false) == 1)
                    {
                        header.Add(single[0]);
                        if (header.Count >= 4 && header[^4] == 13 && header[^3] == 10 && header[^2] == 13 && header[^1] == 10) break;
                    }
                    var fields = Encoding.ASCII.GetString(header.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                    if (fields.Length == 0) return;
                    if (fields[0].StartsWith("GET /v1/models ", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref modelRequests);
                        if (fields.Contains("Authorization: Bearer " + FixtureKey, StringComparer.OrdinalIgnoreCase))
                            Interlocked.Increment(ref authorized);
                        await JsonReply(stream, "200 OK", "{\"data\":[{\"id\":\"fixture-model\"}]}", token).ConfigureAwait(false);
                        return;
                    }
                    if (!fields[0].StartsWith("POST /v1/chat/completions ", StringComparison.Ordinal))
                    {
                        await JsonReply(stream, "400 Bad Request", "{}", token).ConfigureAwait(false);
                        return;
                    }
                    var body = await ReadBodyAsync(stream, fields, token).ConfigureAwait(false);
                    using var payload = JsonDocument.Parse(body);
                    string message = payload.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!;
                    int line = Array.FindIndex(Originals, marker => message.Contains(marker, StringComparison.Ordinal));
                    if (line < 0) throw new InvalidDataException("测试请求缺少原文。");
                    Messages.Enqueue(message);
                    calls.AddOrUpdate(line, 1, (_, count) => count + 1);
                    if (failures.TryRemove(line, out _))
                    {
                        await JsonReply(stream, "400 Bad Request", "{\"error\":{}}", token).ConfigureAwait(false);
                        return;
                    }
                    await Write(stream, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n", token).ConfigureAwait(false);
                    string translated = Translations[line];
                    await Delta(stream, "<think>请勿显示的推理</think>\n\n" + translated[..2], token).ConfigureAwait(false);
                    if (gates.TryRemove(line, out var gate))
                    {
                        gate.MarkArrived();
                        await gate.Unblocked.WaitAsync(token).ConfigureAwait(false);
                    }
                    await Delta(stream, translated[2..], token).ConfigureAwait(false);
                    await Write(stream, "data: [DONE]\n\n", token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or SocketException or OperationCanceledException) { }
            }
        }

        private static async Task<byte[]> ReadBodyAsync(NetworkStream stream, string[] fields, CancellationToken token)
        {
            const int maxBody = 65536;
            const string sizePrefix = "Content-Length:";
            var lengthField = fields.FirstOrDefault(field => field.StartsWith(sizePrefix, StringComparison.OrdinalIgnoreCase));
            if (lengthField != null && int.TryParse(lengthField[sizePrefix.Length..], out int length) && length is > 0 and <= maxBody)
            {
                var body = new byte[length];
                await stream.ReadExactlyAsync(body, token).ConfigureAwait(false);
                return body;
            }
            if (!fields.Contains("Transfer-Encoding: chunked", StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("测试请求缺少有效的正文边界。");

            using var result = new MemoryStream();
            while (true)
            {
                string count = await ReadWireLineAsync(stream, token).ConfigureAwait(false);
                if (!int.TryParse(count, System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture, out length) || length < 0 || length > maxBody - result.Length)
                    throw new InvalidDataException("测试请求的分块长度无效。");
                if (length == 0)
                {
                    if (await ReadWireLineAsync(stream, token).ConfigureAwait(false) != "")
                        throw new InvalidDataException("测试请求的分块结束行无效。");
                    return result.ToArray();
                }
                var chunk = new byte[length];
                await stream.ReadExactlyAsync(chunk, token).ConfigureAwait(false);
                result.Write(chunk);
                if (await ReadWireLineAsync(stream, token).ConfigureAwait(false) != "")
                    throw new InvalidDataException("测试请求的分块结尾无效。");
            }
        }

        private static async Task<string> ReadWireLineAsync(NetworkStream stream, CancellationToken token)
        {
            var buffer = new List<byte>();
            var single = new byte[1];
            while (buffer.Count < 128 && await stream.ReadAsync(single, token).ConfigureAwait(false) == 1)
            {
                if (single[0] == 10 && buffer.Count > 0 && buffer[^1] == 13)
                    return Encoding.ASCII.GetString(buffer.ToArray(), 0, buffer.Count - 1);
                buffer.Add(single[0]);
            }
            throw new InvalidDataException("测试请求的 HTTP 行不完整。");
        }

        private static Task Delta(NetworkStream stream, string content, CancellationToken token) =>
            Write(stream, "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } }) + "\n\n", token);

        private static Task JsonReply(NetworkStream stream, string status, string body, CancellationToken token) =>
            Write(stream, $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}", token);

        private static Task Write(NetworkStream stream, string content, CancellationToken token) =>
            stream.WriteAsync(Encoding.UTF8.GetBytes(content), token).AsTask();

        public void Dispose()
        {
            stop.Cancel();
            listener.Stop();
            worker.GetAwaiter().GetResult();
            Task.WhenAll(clients).GetAwaiter().GetResult();
            stop.Dispose();
        }

        internal sealed class Gate : IDisposable
        {
            private readonly TaskCompletionSource arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal Task Arrived => arrived.Task;
            internal Task Unblocked => release.Task;
            internal void MarkArrived() => arrived.TrySetResult();
            internal void Release() => release.TrySetResult();
            public void Dispose() => Release();
        }
    }
}

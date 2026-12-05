using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task049DesktopOptimizationTests
{
    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        string work = Path.Combine(root, "task049-desktop", Guid.NewGuid().ToString("N"));

        test("TASK-049 WPF 翻译设置往返及重复点击保留未保存的词条、接口、密钥和模型列表", () =>
        {
            var window = OpenWindow(Path.Combine(work, "draft"), renderMode: true);
            try
            {
                string projectRoot = Path.Combine(work, "draft", "project");
                var project = Project(projectRoot, "原项目说话人");
                window.DisplaySession(project);
                Click(window, "NavTranslationSettings");
                var page = Find<TranslationSettingsPage>(window, "TranslationSettingsView");
                var address = Find<TextBox>(page, "TranslationBaseUrlBox");
                var model = Find<TextBox>(page, "TranslationModelBox");
                var key = Find<PasswordBox>(page, "TranslationApiKeyBox");
                var picker = Find<ComboBox>(page, "TranslationModelList");
                var scope = Find<ComboBox>(page, "TranslationGlossaryScopeBox");
                var glossary = Find<DataGrid>(page, "TranslationGlossaryGrid");

                page.CreateEndpointHandler = () => new ModelsResponse();
                Find<ComboBox>(page, "TranslationPresetBox").SelectedValue = "openai-compatible";
                address.Text = "https://fixture.example.invalid/v1";
                model.Text = "typed-model";
                key.Password = "test-only-draft-key";
                Click(page, "TranslationFetchModelsButton");
                Task022BrowseTests.WaitFor(() => picker.Items.Contains("fetched-model"));
                scope.SelectedValue = "project";
                Click(page, "TranslationImportSpeakersButton");
                Check(glossary.Items.Count == 1, "测试未创建未保存的项目词条。");

                foreach (string name in new[] { "NavTranslationSettings", "NavHelp", "NavUpdate" })
                {
                    Click(window, name);
                    Click(window, "NavTranslationSettings");
                    Check(address.Text == "https://fixture.example.invalid/v1" && model.Text == "typed-model" &&
                        key.Password == "test-only-draft-key" && picker.Items.Contains("fetched-model") &&
                        Equals(scope.SelectedValue, "project") && glossary.Items.Count == 1,
                        $"经过 {name} 后翻译表单丢失未保存的数据。");
                }

                window.DisplaySession(Project(projectRoot, "原项目更新后的说话人", project.Document.ProjectId), showResults: false);
                Check(glossary.Items.Count == 1 && key.Password == "test-only-draft-key",
                    "同一项目更新索引后丢失草稿。");

                var second = Project(Path.Combine(work, "draft", "second-project"), "另一个项目说话人", project.Document.ProjectId);
                TranslationSettingsStore.SaveProjectGlossary(second, [new("已保存的原文", "已保存的译文", "")]);
                window.DisplaySession(second, showResults: false);
                scope.SelectedValue = "project";
                Check(glossary.Items.Count == 1 && key.Password.Length == 0 && !picker.Items.Contains("fetched-model"),
                    "切换到不同目录的项目后仍显示上一个项目的草稿。");
                Click(page, "TranslationImportSpeakersButton");
                Check(glossary.Items.Count == 2, "新项目的术语及说话人绑定未更新。");

                Click(window, "NavLibrary");
                Click(window, "NavSettings");
                Check(!Find<ComboBoxItem>(page, "TranslationProjectGlossaryOption").IsEnabled &&
                    Equals(scope.SelectedValue, "global") && glossary.Items.Count == 0,
                    "关闭项目后仍显示旧的项目术语表。");
            }
            finally { window.Close(); }
        });

        test("TASK-049 WPF 连续双层偏移只发布最新预览并在离开工作台时取消", () =>
        {
            var window = OpenPortraits(Path.Combine(work, "debounced"), renderMode: false);
            var canvas = Find<Image>(window, "ComposeImage");
            var offset = Find<TextBox>(window, "OffsetXBox");
            var source = DependencyPropertyDescriptor.FromProperty(Image.SourceProperty, typeof(Image));
            var published = new List<BitmapSource>();
            void OnPreview(object? sender, EventArgs args)
            {
                if (canvas.Source is BitmapSource image) published.Add(image);
            }

            source.AddValueChanged(canvas, OnPreview);
            try
            {
                offset.Text = "1";
                offset.Text = "5";
                offset.Text = "3";
                Check(published.Count == 0, "偏移文本输入仍在界面线程同步发布预览。");
                Task022BrowseTests.WaitFor(() => published.Count > 0);
                Check(published.Count == 1 && RedAt(published[0], 3) == 255 && RedAt(published[0], 1) == 0,
                    "双层画布收到过时的偏移结果。");

                offset.Text = "-";
                Check(canvas.Source == null && Find<TextBlock>(window, "ComposeInfo").Text.Contains("整数", StringComparison.Ordinal),
                    "非法偏移输入未立即清除上一张预览。");
                offset.Text = "6";
                Click(window, "NavSettings");
                pump(Task.Delay(350));
                Check(published.Count == 1 && canvas.Source == null, "离开工作台后收到了已取消的预览。");
            }
            finally
            {
                source.RemoveValueChanged(canvas, OnPreview);
                window.Close();
            }
        });

        test("TASK-049 WPF 渲染模式仍能同步读取双层偏移的画布", () =>
        {
            var window = OpenPortraits(Path.Combine(work, "render"), renderMode: true);
            try
            {
                Find<TextBox>(window, "OffsetXBox").Text = "4";
                Check(Find<Image>(window, "ComposeImage").Source is BitmapSource image &&
                    RedAt(image, 4) == 255 && RedAt(image, 0) == 0, "渲染模式未同步完成偏移预览。");
            }
            finally { window.Close(); }
        });

        test("TASK-049 WPF 缩略图限制横纵尺寸和异常的大解码请求", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(work, "thumbnails")).FullName;
            string portrait = WritePng(folder, "tall", 32, 2048, 90);
            var image = ImageTools.LoadThumbnail(portrait, 220);
            Check(image.IsFrozen && image.PixelHeight <= 220 && image.PixelWidth > 0 &&
                image.PixelWidth < image.PixelHeight && ReferenceEquals(image, ImageTools.LoadThumbnail(portrait, 220)),
                "纵向缩略图超过目标尺寸或未缓存。");

            string square = WritePng(folder, "square", 768, 768, 90);
            image = ImageTools.LoadThumbnail(square, 1536);
            Check(image.PixelWidth == image.PixelHeight && image.PixelWidth <= 512,
                "大尺寸缩略图请求绕过了解码上限。");
        });

        test("TASK-049 WPF 缩略图拒绝需要全尺寸解码的超大 BMP", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(work, "bitmap-source-size")).FullName;
            string ordinary = WriteIndexedBmp(folder, "ordinary", 256, 128);
            Check(ImageTools.LoadThumbnail(ordinary, 220).PixelWidth == 220, "普通 BMP 缩略图不可用。");
            string large = WriteIndexedBmp(folder, "large", 8192, 4096);
            try { ImageTools.LoadThumbnail(large, 220); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("超大 BMP 仍进入缩略图解码流程。");
        });

        test("TASK-049 动态立绘核验接收预览取消令牌并保留哈希验证", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(work, "digest")).FullName;
            string image = WritePng(folder, "verified", 8, 2, 90);
            string source = Path.Combine(folder, "model.psb");
            File.WriteAllText(source, "model fixture");
            var preview = new AssetRecord { RawPath = image, Kind = "image", State = PsbResources.PreviewImageTag,
                Width = 8, Height = 2, Sha256 = SafeFiles.HashFile(image) };
            var model = new AssetRecord { RawPath = source, Sha256 = SafeFiles.HashFile(source) };
            FileStream Open(CancellationToken token) => DynamicPortraitModels.OpenVerifiedPreview(folder, preview, model, token);

            using var active = new CancellationTokenSource();
            using (var verified = Open(active.Token))
                Check(verified.Position == 0, "核验完毕后预览流未复位。");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try
            {
                using var ignored = Open(cancelled.Token);
                throw new InvalidDataException("已取消的预览仍执行哈希核验。");
            }
            catch (OperationCanceledException error) when (error.CancellationToken == cancelled.Token) { }

            File.WriteAllText(source, "tampered data");
            try
            {
                using var ignored = Open(active.Token);
            }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("变更后的源模型通过了预览哈希核验。");
        });

        test("TASK-049 WPF 返回结果时恢复同一 PSB 被取消的动态预览", () =>
        {
            var project = Task027PipelineTests.MakePreviewProject(work, "resume-psb");
            var model = project.Assets.Single(asset => asset.DynamicPortraits?.Any(member => member.Summary?.PreviewAssetId != null) == true);
            var window = OpenWindow(Path.Combine(work, "resume-psb-window"), renderMode: true);
            try
            {
                window.DisplaySession(project);
                Click(window, "DynamicPortraitFilterButton");
                var list = Find<ListBox>(window, "AssetList");
                var preview = Find<Image>(window, "PreviewImage");
                using (window.Dispatcher.DisableProcessing())
                {
                    list.SelectedItem = model;
                    Check(ReferenceEquals(list.SelectedItem, model) && preview.Source == null &&
                        Find<TextBox>(window, "TextPreview").Text.Contains("E-mote", StringComparison.Ordinal),
                        "测试未在 PSB 预览完成前选中模型。");
                    Click(window, "ResultsTranslationSettingsButton");
                    Check(window.CurrentPage == WorkspacePage.TranslationSettings, "测试未离开结果页。");
                    Click(window, "BackToTranslationResults");
                }

                Check(window.CurrentPage == WorkspacePage.Results && ReferenceEquals(list.SelectedItem, model),
                    "返回结果后未保留同一个 PSB 选择。");
                Task022BrowseTests.WaitFor(() => preview.Source != null);
                Check(preview.Source is BitmapSource { PixelWidth: 2, PixelHeight: 1 }, "返回结果后没有显示 PSB 默认姿态。");

                var completed = preview.Source;
                Click(window, "ResultsTranslationSettingsButton");
                Click(window, "BackToTranslationResults");
                Check(ReferenceEquals(preview.Source, completed), "再次返回时重载了已完成的 PSB 预览。");
            }
            finally { window.Close(); }
        });

        test("TASK-049 文件哈希在两次读块之间响应取消", () =>
        {
            using var cancelled = new CancellationTokenSource();
            using var input = new CancellingStream(cancelled);
            try
            {
                SafeFiles.HashStream(input, cancelled.Token);
            }
            catch (OperationCanceledException error) when (error.CancellationToken == cancelled.Token && input.Reads == 1) { return; }
            throw new InvalidDataException("读到第一个块后取消未停止哈希读取。");
        });
    }

    private static MainWindow OpenWindow(string folder, bool renderMode)
    {
        var window = new MainWindow(renderMode, Path.Combine(folder, "Data", "settings.json"),
            Path.Combine(folder, "Data", OrganizeRules.FileName)) { ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        return window;
    }

    private static MainWindow OpenPortraits(string folder, bool renderMode)
    {
        var project = Project(Path.Combine(folder, "project"), "说话人");
        foreach (var (id, width, red) in new (string, int, byte)[] { ("background", 8, 0), ("overlay", 1, 255) })
        {
            string file = WritePng(project.Root, id, width, 1, red);
            project.Assets.Add(new AssetRecord { Id = id, Name = id + ".png", Kind = "image", Category = "立绘",
                Package = "st", RawPath = file, PreviewPath = file, MediaExtension = ".png" });
        }
        var window = OpenWindow(folder, renderMode);
        window.DisplaySession(project);
        Click(window, "ComposerNavButton");
        Check(Find<ComboBox>(window, "BaseLayerBox").SelectedItem is AssetRecord { Id: "background" } &&
            Find<ComboBox>(window, "OverlayLayerBox").SelectedItem is AssetRecord { Id: "overlay" },
            "测试没有准备好双层图像。");
        return window;
    }

    private static ProjectSession Project(string folder, string speaker, string? id = null) => new()
    {
        Root = Directory.CreateDirectory(folder).FullName,
        Document = new() { Title = "预览测试", ProjectId = id ?? Guid.NewGuid().ToString("N") },
        Lines = [new DialogueLine { Id = "fixture", Original = "测试台词", Speaker = speaker }]
    };

    private static string WritePng(string folder, string name, int width, int height, byte red)
    {
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i + 2] = red;
            pixels[i + 3] = 255;
        }
        string path = Path.Combine(folder, name + ".png");
        ImageTools.SavePng(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4), path);
        return path;
    }

    private static string WriteIndexedBmp(string folder, string name, int width, int height)
    {
        const int pixelOffset = 62;
        int pixelBytes = ((width + 31) / 32) * 4 * height;
        var header = new byte[pixelOffset];
        "BM"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(2), pixelOffset + pixelBytes);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(10), pixelOffset);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(22), height);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(28), 1);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(34), pixelBytes);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(58), 0x00FFFFFF);
        string path = Path.Combine(folder, name + ".bmp");
        using var stream = File.Create(path);
        stream.Write(header);
        stream.SetLength(pixelOffset + pixelBytes);
        return path;
    }

    private static byte RedAt(BitmapSource image, int x)
    {
        var pixel = new byte[4];
        image.CopyPixels(new Int32Rect(x, 0, 1, 1), pixel, 4, 0);
        return pixel[2];
    }

    private static T Find<T>(FrameworkElement scope, string name) where T : FrameworkElement => scope.FindName(name) as T ??
        throw new InvalidDataException("测试未找到控件 " + name);

    private static void Click(FrameworkElement scope, string name) =>
        Find<Button>(scope, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private sealed class ModelsResponse : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Check(request.RequestUri?.AbsolutePath == "/v1/models", "测试发送了意外的接口请求。");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""
                {"data":[{"id":"fetched-model"}]}
                """) });
        }
    }

    private sealed class CancellingStream(CancellationTokenSource cancellation) : MemoryStream(new byte[256 * 1024])
    {
        public int Reads { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Check(++Reads == 1, "取消后继续读取文件的下一块。");
            int read = base.Read(buffer, offset, count);
            cancellation.Cancel();
            return read;
        }
    }
}

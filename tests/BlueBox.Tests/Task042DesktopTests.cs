using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BlueBox.Desktop;
using NVorbis;

internal static class Task042DesktopTests
{
    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        var fixtures = Path.Combine(root, "task042-desktop");

        test("TASK-042 WPF 缩略图缓存复用未变化位图，按时间及长度失效", () =>
        {
            string directory = Directory.CreateDirectory(Path.Combine(fixtures, "thumbnail")).FullName;
            string file = Path.Combine(directory, "preview.png");
            File.WriteAllBytes(file, Png(0x44));
            var converter = new ThumbnailConverter();
            var first = Thumbnail(converter, file);
            BitmapSource second;
            using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
                second = Thumbnail(converter, Path.Combine(directory, ".", "preview.png"));
            Require(first.IsFrozen && ReferenceEquals(first, second), "回收行再次绑定同一文件时重新解码了缩略图。");

            DateTime modified = File.GetLastWriteTimeUtc(file).AddSeconds(3);
            File.SetLastWriteTimeUtc(file, modified);
            var newer = Thumbnail(converter, file);
            Require(!ReferenceEquals(first, newer), "缩略图缓存忽略了修改时间。");

            using (var append = new FileStream(file, FileMode.Append, FileAccess.Write))
                append.WriteByte(0);
            File.SetLastWriteTimeUtc(file, modified);
            var longer = Thumbnail(converter, file);
            Require(!ReferenceEquals(newer, longer), "修改时间相同时缩略图缓存忽略了文件长度。");
            Require(ReferenceEquals(longer, Thumbnail(converter, file)), "长度变化后的缩略图没有重新缓存。");
            Require(!ReferenceEquals(longer, ImageTools.LoadThumbnail(file, 64)), "不同解码宽度共用了缩略图。");
            var background = ProjectComposition.RunOnStaAsync(_ => ImageTools.LoadThumbnail(file, 220));
            pump(background.WaitAsync(TimeSpan.FromSeconds(6)));
            Require(ReferenceEquals(longer, background.Result), "背景 STA 没有复用已冻结的缩略图。");
        });

        test("TASK-042 WPF 缩略图超出容量时淘汰最近最少使用项", () =>
        {
            string directory = Directory.CreateDirectory(Path.Combine(fixtures, "thumbnail-eviction")).FullName;
            byte[] data = Png(0x55);
            var converter = new ThumbnailConverter();
            string Store(int index)
            {
                string path = Path.Combine(directory, $"{index}.png");
                File.WriteAllBytes(path, data);
                return path;
            }

            string hot = Store(0), cold = Store(1);
            var hotImage = Thumbnail(converter, hot);
            var coldImage = Thumbnail(converter, cold);
            Require(ReferenceEquals(coldImage, Thumbnail(converter, cold)), "测试中的候选位图没有缓存。");
            for (int i = 2; i < 257; i++)
            {
                Thumbnail(converter, hot);
                Thumbnail(converter, Store(i));
            }
            Require(ReferenceEquals(hotImage, Thumbnail(converter, hot)), "常访问的缩略图被提前淘汰。");
            Require(!ReferenceEquals(coldImage, Thumbnail(converter, cold)), "容量已满时保留了最久未访问的缩略图。");
        });

        test("TASK-042 WPF 立绘渲染复用后台 STA，单次异常后仍能继续", () =>
        {
            static (int Id, ApartmentState Apartment, bool Background) Worker() =>
                (Environment.CurrentManagedThreadId, Thread.CurrentThread.GetApartmentState(), Thread.CurrentThread.IsBackground);
            int caller = Environment.CurrentManagedThreadId;
            var first = ProjectComposition.RunOnStaAsync(_ => Worker());
            pump(first.WaitAsync(TimeSpan.FromSeconds(6)));
            Require(first.Result.Id != caller && first.Result.Apartment == ApartmentState.STA && first.Result.Background,
                "渲染工作没有在独立的后台 STA 上执行。");
            try
            {
                pump(ProjectComposition.RunOnStaAsync<int>(_ => throw new InvalidDataException("测试中的渲染错误"))
                    .WaitAsync(TimeSpan.FromSeconds(6)));
                throw new Exception("工作项异常没有传播给调用方。");
            }
            catch (InvalidDataException error) when (error.Message == "测试中的渲染错误") { }

            var next = ProjectComposition.RunOnStaAsync(_ => Worker());
            pump(next.WaitAsync(TimeSpan.FromSeconds(6)));
            Require(next.Result == first.Result, "异常后渲染工作更换了 STA 线程。");
        });

        test("TASK-042 WPF 已取消的立绘工作项在 STA 队列中不会执行", () =>
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var unblock = new ManualResetEventSlim();
            using var cancel = new CancellationTokenSource();
            var running = ProjectComposition.RunOnStaAsync(_ =>
            {
                entered.SetResult();
                if (!unblock.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException("未释放渲染测试门闩。");
                return Environment.CurrentManagedThreadId;
            });
            try
            {
                pump(entered.Task.WaitAsync(TimeSpan.FromSeconds(6)));
                int calls = 0;
                var canceled = ProjectComposition.RunOnStaAsync(_ => Interlocked.Increment(ref calls), cancel.Token);
                var following = ProjectComposition.RunOnStaAsync(_ =>
                {
                    Require(unblock.IsSet, "同时运行了多个 STA 工作项。");
                    return Environment.CurrentManagedThreadId;
                });
                cancel.Cancel();
                unblock.Set();
                pump(running.WaitAsync(TimeSpan.FromSeconds(6)));
                pump(following.WaitAsync(TimeSpan.FromSeconds(6)));
                Require(running.Result == following.Result, "排队工作切换了渲染线程。");
                try
                {
                    pump(canceled.WaitAsync(TimeSpan.FromSeconds(6)));
                    throw new Exception("取消的等待项被执行。");
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
                Require(calls == 0, "取消的工作项调用了实际渲染过程。");
            }
            finally
            {
                unblock.Set();
                pump(running.WaitAsync(TimeSpan.FromSeconds(6)));
            }
        });

        test("TASK-042 WPF 图层下拉框和候选容器继承应用主题", () =>
        {
            var window = new MainWindow(true, Path.Combine(fixtures, "theme", "Data", "settings.json"));
            try
            {
                var picker = (ComboBox)window.FindName("BaseLayerBox");
                var candidates = (ListBox)window.FindName("PortraitCandidateList");
                Require(ReferenceEquals(picker.Style.BasedOn, window.FindResource(typeof(ComboBox))) &&
                        picker.Padding == new Thickness(9, 7, 9, 7) && picker.MinHeight == 34,
                    "缩略图下拉框没有继承默认的间距及高度。");
                Require(ReferenceEquals(candidates.ItemContainerStyle.BasedOn, window.FindResource(typeof(ListBoxItem))),
                    "候选列表容器没有继承默认选中及悬停样式。");
            }
            finally { window.Close(); }
        });

        test("TASK-042 Vorbis 分块转 PCM 保留 RIFF 头和每个样点", () =>
        {
            string directory = Directory.CreateDirectory(Path.Combine(fixtures, "audio")).FullName;
            string file = Path.Combine(directory, "tone.ogg");
            File.WriteAllBytes(file, Task023Fsb5Tests.VorbisTone());
            byte[] actual = AudioPreview.DecodeToWave(file);
            using var decoder = new VorbisReader(file);
            Require(actual.AsSpan(0, 4).SequenceEqual("RIFF"u8) &&
                    actual.AsSpan(8, 8).SequenceEqual("WAVEfmt "u8) &&
                    actual.AsSpan(36, 4).SequenceEqual("data"u8) &&
                    BinaryPrimitives.ReadInt32LittleEndian(actual.AsSpan(4)) == actual.Length - 8 &&
                    BinaryPrimitives.ReadInt32LittleEndian(actual.AsSpan(24)) == decoder.SampleRate &&
                    BinaryPrimitives.ReadInt32LittleEndian(actual.AsSpan(40)) == actual.Length - 44,
                "PCM WAV 头中的格式、采样率或长度错误。");
            var reference = new float[127 * decoder.Channels];
            int offset = 44, count;
            while ((count = decoder.ReadSamples(reference, 0, reference.Length)) > 0)
            {
                for (int i = 0; i < count; i++, offset += sizeof(short))
                {
                    short expected = (short)Math.Clamp(Math.Round(reference[i] * 32767), short.MinValue, short.MaxValue);
                    Require(offset + sizeof(short) <= actual.Length &&
                            BinaryPrimitives.ReadInt16LittleEndian(actual.AsSpan(offset)) == expected,
                        "PCM little-endian 样点与逐样点 Vorbis 参考值不符。");
                }
            }
            Require(offset == actual.Length && offset > 44, "解码截断或附加了 PCM 样点。");
        });

        test("TASK-042 WAV 定时释放按实际 data 区块和填充计算时长", () =>
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write("RIFF"u8); writer.Write(0); writer.Write("WAVE"u8);
            writer.Write("fmt "u8); writer.Write(16); writer.Write((short)1); writer.Write((short)1);
            writer.Write(8_000); writer.Write(8_000); writer.Write((short)1); writer.Write((short)8);
            writer.Write("JUNK"u8); writer.Write(3); writer.Write(new byte[4]);
            writer.Write("data"u8); writer.Write(800); writer.Write(new byte[800]);
            stream.Position = 4;
            writer.Write((int)stream.Length - 8);
            var wave = stream.ToArray();
            Require(AudioPreview.WaveReleaseDelay(wave) == TimeSpan.FromMilliseconds(600),
                "释放时间未计入 PCM 数据时长与 500ms 余量。");
            try
            {
                AudioPreview.WaveReleaseDelay(wave.AsSpan(0, wave.Length - 1));
                throw new Exception("截断的 WAV 可以进入原生试听。");
            }
            catch (InvalidDataException) { }
        });
    }

    private static BitmapSource Thumbnail(ThumbnailConverter converter, string file) =>
        converter.Convert(file, typeof(BitmapSource), null!, CultureInfo.InvariantCulture) as BitmapSource ??
        throw new InvalidDataException("测试缩略图未解码。");

    private static byte[] Png(byte color)
    {
        var image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null,
            new byte[] { color, 0, 0, 255 }, 4);
        return ImageTools.EncodePng(image);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

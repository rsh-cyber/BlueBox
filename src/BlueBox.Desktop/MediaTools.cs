using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NVorbis;
using BlueBox.Core;

namespace BlueBox.Desktop;

public sealed class ThumbnailConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    { try { return value is string p ? ImageTools.LoadThumbnail(p, 220) : null; } catch { return null; } }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
public sealed class FileNameConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => Path.GetFileName(value?.ToString() ?? "");
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
public static class ImageTools
{
    private sealed record OpaqueWeight(long Value);
    private static readonly ConditionalWeakTable<BitmapSource, OpaqueWeight> OpaqueWeights = new();
    private readonly record struct ThumbnailLocation(string Path, int MaxDimension);
    private readonly record struct ThumbnailStamp(DateTime ModifiedUtc, long Length);
    private sealed record Thumbnail(ThumbnailLocation Location, ThumbnailStamp Stamp, BitmapSource Image, long Bytes);
    private const int ThumbnailCapacity = 256;
    private const int MaxThumbnailDimension = 512;
    private const int MaxThumbnailSourcePixels = 4096 * 4096;
    private const long ThumbnailByteLimit = 64L * 1024 * 1024;
    private static readonly object ThumbnailGate = new();
    private static readonly LinkedList<Thumbnail> RecentThumbnails = new();
    private static readonly Dictionary<ThumbnailLocation, LinkedListNode<Thumbnail>> Thumbnails = new();
    private static long _thumbnailBytes;

    internal static BitmapSource LoadThumbnail(string file, int decodeWidth)
    {
        var info = new FileInfo(Path.GetFullPath(file));
        int maxDimension = decodeWidth > 0 ? Math.Min(decodeWidth, MaxThumbnailDimension) : MaxThumbnailDimension;
        var location = new ThumbnailLocation(info.FullName, maxDimension);
        var stamp = new ThumbnailStamp(info.LastWriteTimeUtc, info.Length);
        lock (ThumbnailGate)
        {
            if (FindThumbnail(location, stamp) is { } cached)
                return cached;
        }

        var image = DecodeThumbnail(location);
        long bytes = (long)image.PixelWidth * image.PixelHeight * ((Math.Max(32, image.Format.BitsPerPixel) + 7) / 8);
        info.Refresh();
        if (bytes > ThumbnailByteLimit || !info.Exists || new ThumbnailStamp(info.LastWriteTimeUtc, info.Length) != stamp)
            return image;

        lock (ThumbnailGate)
        {
            if (FindThumbnail(location, stamp) is { } cached)
                return cached;
            Thumbnails.Add(location, RecentThumbnails.AddFirst(new Thumbnail(location, stamp, image, bytes)));
            _thumbnailBytes += bytes;
            while (Thumbnails.Count > ThumbnailCapacity || _thumbnailBytes > ThumbnailByteLimit)
                RemoveThumbnail(RecentThumbnails.Last!);
        }
        return image;
    }

    private static BitmapSource DecodeThumbnail(ThumbnailLocation location)
    {
        using var input = File.OpenRead(location.Path);
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        if (decoder.Frames.Count == 0) throw new InvalidDataException("缩略图文件不包含图像帧。");
        var frame = decoder.Frames[0];
        int width = frame.PixelWidth, height = frame.PixelHeight;
        // WPF can scale PNG and JPEG during decode. Other codecs may first decode the whole frame.
        if (width <= 0 || height <= 0 ||
            (decoder is not (PngBitmapDecoder or JpegBitmapDecoder) && (long)width * height > MaxThumbnailSourcePixels))
            throw new InvalidDataException("原图超过此格式的缩略图解码尺寸上限。");

        int longest = Math.Max(width, height);
        input.Position = 0;
        if (longest <= location.MaxDimension) return Load(input);
        int scaledWidth = Math.Max(1, (int)((long)width * location.MaxDimension / longest));
        int scaledHeight = Math.Max(1, (int)((long)height * location.MaxDimension / longest));
        return Load(input, scaledWidth, scaledHeight);
    }

    private static BitmapSource? FindThumbnail(ThumbnailLocation location, ThumbnailStamp stamp)
    {
        if (!Thumbnails.TryGetValue(location, out var node)) return null;
        if (node.Value.Stamp != stamp)
        {
            RemoveThumbnail(node);
            return null;
        }
        RecentThumbnails.Remove(node);
        RecentThumbnails.AddFirst(node);
        return node.Value.Image;
    }

    private static void RemoveThumbnail(LinkedListNode<Thumbnail> node)
    {
        RecentThumbnails.Remove(node);
        Thumbnails.Remove(node.Value.Location);
        _thumbnailBytes -= node.Value.Bytes;
    }

    public static BitmapSource Load(string file, int decodeWidth = 0)
    {
        using var input=File.OpenRead(file);
        return Load(input,decodeWidth);
    }
    internal static BitmapSource Load(Stream input,int decodeWidth=0,int decodeHeight=0)
    {
        var b = new BitmapImage(); b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad;
        if (decodeWidth > 0) b.DecodePixelWidth = decodeWidth;
        if (decodeHeight > 0) b.DecodePixelHeight = decodeHeight;
        b.StreamSource=input; b.EndInit(); b.Freeze(); return b;
    }

    public static BitmapSource LoadPortraitLayer(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var input = File.OpenRead(path);
        try
        {
            var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            var frames = decoder.Frames;
            if (frames.Count == 0)
                throw new InvalidDataException("图层文件不包含图像帧。");
            int width = frames[0].PixelWidth, height = frames[0].PixelHeight;
            if (width <= 0 || height <= 0 || (long)width * height > PgdDecoder.MaxPixels)
                throw new InvalidDataException("图层尺寸无效或超过 3200 万像素。");
            token.ThrowIfCancellationRequested();
            input.Position = 0;
            var image = Load(input);
            token.ThrowIfCancellationRequested();
            return image;
        }
        catch (FileFormatException error)
        {
            throw new InvalidDataException("无法解码图层：" + Path.GetFileName(path), error);
        }
    }

    public static BitmapSource Composite(BitmapSource background, BitmapSource overlay, int x, int y)
    {
        if ((long)background.PixelWidth * background.PixelHeight > 32_000_000)
            throw new InvalidDataException("画布超过 3200 万像素上限。");
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(background, new Rect(0, 0, background.PixelWidth, background.PixelHeight));
            dc.DrawImage(overlay, new Rect(x, y, overlay.PixelWidth, overlay.PixelHeight));
        }
        var image = new RenderTargetBitmap(background.PixelWidth, background.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual); image.Freeze(); return image;
    }

    public static BitmapSource CompositeMultiLayer(
        IReadOnlyList<(BitmapSource Image, int Left, int Top, int Opacity)> layers,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var canvas = MultiLayerPortraitComposer.GetCanvas(layers.Select(layer =>
            (layer.Left, layer.Top, layer.Image.PixelWidth, layer.Image.PixelHeight)));
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            foreach (var (image, left, top, opacity) in layers)
            {
                token.ThrowIfCancellationRequested();
                if (opacity is < 0 or > 255)
                    throw new InvalidDataException("图层不透明度必须在 0 至 255 之间。");
                if (opacity == 0) continue;
                var source = FrozenSnapshot(image);
                drawing.PushOpacity(opacity / 255.0);
                drawing.DrawImage(source, new Rect(left - canvas.Left, top - canvas.Top,
                    source.PixelWidth, source.PixelHeight));
                drawing.Pop();
            }
        }

        token.ThrowIfCancellationRequested();
        var result = new RenderTargetBitmap(canvas.Width, canvas.Height, 96, 96, PixelFormats.Pbgra32);
        result.Render(visual);
        token.ThrowIfCancellationRequested();
        result.Freeze();
        return result;
    }

    internal static BitmapSource FrozenSnapshot(BitmapSource image) =>
        image.IsFrozen ? image : (BitmapSource)image.GetCurrentValueAsFrozen();

    public static long ComputeOpaqueWeight(BitmapSource image, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return image.IsFrozen
            ? OpaqueWeights.GetValue(image, source => new(SumAlpha(source, token))).Value
            : SumAlpha(image, token);
    }

    private static long SumAlpha(BitmapSource image, CancellationToken token)
    {
        int width = image.PixelWidth, height = image.PixelHeight;
        if (width == 0 || height == 0) return 0;

        var pixels = image.Format == PixelFormats.Bgra32 || image.Format == PixelFormats.Pbgra32
            ? image
            : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        const int pixelsPerBlock = 32_768;
        int columns = Math.Min(width, pixelsPerBlock);
        int rows = Math.Min(height, pixelsPerBlock / columns);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(columns * rows * 4);
        long weight = 0;
        try
        {
            for (int top = 0; top < height; top += rows)
            {
                int rowCount = Math.Min(rows, height - top);
                for (int left = 0; left < width; left += columns)
                {
                    token.ThrowIfCancellationRequested();
                    int columnCount = Math.Min(columns, width - left);
                    int stride = columnCount * 4;
                    pixels.CopyPixels(new Int32Rect(left, top, columnCount, rowCount), buffer, stride, 0);
                    for (int alpha = 3; alpha < stride * rowCount; alpha += 4) weight += buffer[alpha];
                }
            }
            return weight;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public static byte[] EncodePng(BitmapSource image)
    {
        using var buffer = new MemoryStream();
        WritePng(image, buffer);
        return buffer.ToArray();
    }

    public static void SavePng(BitmapSource image, string file) =>
        WritePngAtomically(file, stream => WritePng(image, stream));

    internal static void ReplacePng(string destination, byte[] png) =>
        WritePngAtomically(destination, stream => stream.Write(png));

    private static void WritePngAtomically(string file, Action<Stream> write)
    {
        string destination = Path.GetFullPath(file);
        string folder = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(folder);
        string temporary = Path.Combine(folder, ".bluebox-png-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                write(stream);
            File.Move(temporary, destination, overwrite: true);
        }
        finally { TemporaryFiles.Delete(temporary); }
    }

    private static void WritePng(BitmapSource image, Stream stream)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        encoder.Save(stream);
    }
}

internal static class TemporaryFiles
{
    internal static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

public static class AudioPreview
{
    private static readonly object Gate = new();
    private static GCHandle _buffer;
    private static Timer? _releaseTimer;
    private static long _playbackGeneration;
    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", SetLastError = true)]
    private static extern bool PlaySound(IntPtr data, IntPtr module, uint flags);
    public static void Stop()
    {
        lock (Gate) StopLocked();
    }

    private static void StopLocked()
    {
        _playbackGeneration++;
        _releaseTimer?.Dispose();
        _releaseTimer = null;
        if (!_buffer.IsAllocated) return;
        // Stop the native reader before freeing its pointer, even when a clip's duration is inaccurate.
        PlaySound(IntPtr.Zero, IntPtr.Zero, 0);
        _buffer.Free();
    }
    public static byte[] DecodeToWave(string file, CancellationToken token = default)
    {
        using var fileStream = File.OpenRead(file);
        return DecodeToWave(fileStream, token);
    }

    internal static byte[] DecodeToWave(FileStream input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (input.Length > 256L * 1024 * 1024) throw new IOException("音频超过预览上限，请直接打开原文件。");
        string extension = Path.GetExtension(input.Name).ToLowerInvariant();
        input.Position = 0;
        Span<byte> header = stackalloc byte[12];
        int read = input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        bool waveHeader = read == header.Length && header.StartsWith("RIFF"u8) && header[8..].SequenceEqual("WAVE"u8);
        bool oggHeader = header[..read].StartsWith("OggS"u8);
        string format = KirikiriMedia.Identify(input);
        if (format.Length == 0 && !waveHeader && !oggHeader && extension is (".mp3" or ".wma")) format = extension;
        input.Position = 0;
        if (format is ".opus" or ".m4a" or ".mp3" or ".wma") return DecodeSeekableSnapshot(input, format, token);
        if (waveHeader)
        {
            var wave = new byte[(int)input.Length];
            input.ReadExactly(wave);
            token.ThrowIfCancellationRequested();
            return wave;
        }
        if (!oggHeader)
            throw new NotSupportedException("本版内置试听支持 Ogg Vorbis、Opus、MP3、M4A、WMA 与 WAV。");
        using var decoder = new VorbisReader(input, false);
        if (decoder.Channels < 1 || decoder.Channels > 8 || decoder.SampleRate < 1000 || decoder.SampleRate > 384000)
            throw new InvalidDataException("音频声道或采样率超出支持范围。");
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output, System.Text.Encoding.ASCII, true);
        writer.Write("RIFF"u8); writer.Write(0); writer.Write("WAVEfmt "u8); writer.Write(16);
        writer.Write((short)1); writer.Write((short)decoder.Channels); writer.Write(decoder.SampleRate);
        writer.Write(decoder.SampleRate * decoder.Channels * 2); writer.Write((short)(decoder.Channels * 2)); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(0);
        int chunkSamples = 16_384 / decoder.Channels * decoder.Channels;
        float[] samples = ArrayPool<float>.Shared.Rent(chunkSamples);
        byte[]? pcm = null;
        try
        {
            pcm = ArrayPool<byte>.Shared.Rent(chunkSamples * sizeof(short));
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int count = decoder.ReadSamples(samples, 0, chunkSamples);
                if (count == 0) break;
                int bytes = count * sizeof(short);
                if (output.Length + bytes > 192L * 1024 * 1024)
                    throw new IOException("音频展开超过试听内存上限，请打开原文件。");
                for (int i = 0; i < count; i++)
                {
                    short sample = (short)Math.Clamp(Math.Round(samples[i] * 32767), short.MinValue, short.MaxValue);
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * sizeof(short)), sample);
                }
                output.Write(pcm, 0, bytes);
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(samples);
            if (pcm != null) ArrayPool<byte>.Shared.Return(pcm);
        }
        writer.Flush(); var length = (int)output.Length;
        output.Position = 4; writer.Write(length - 8); output.Position = 40; writer.Write(length - 44);
        return output.ToArray();
    }

    private static byte[] DecodeSeekableSnapshot(FileStream input, string format, CancellationToken token)
    {
        var folder = Directory.CreateTempSubdirectory("BlueBox-audio-");
        string path = Path.Combine(folder.FullName, "track" + format);
        try
        {
            // The path-based FFmpeg reader receives a private seekable copy of the verified bytes.
            using (var snapshot = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                input.CopyToAsync(snapshot, token).GetAwaiter().GetResult();
            using var hold = File.OpenRead(path);
            return KirikiriMedia.DecodeAudio(path, format, token);
        }
        finally
        {
            try { folder.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static void PlayWave(byte[] bytes, Action? onReleased = null)
    {
        TimeSpan releaseDelay = WaveReleaseDelay(bytes);
        lock (Gate)
        {
            StopLocked();
            _buffer = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                if (!PlaySound(_buffer.AddrOfPinnedObject(), IntPtr.Zero, 0x0007))
                    throw new IOException("系统未能播放音频，请检查输出设备或打开原文件试听。");
                _releaseTimer = new Timer(state => Release((long)state!, onReleased), _playbackGeneration,
                    releaseDelay, Timeout.InfiniteTimeSpan);
            }
            catch
            {
                StopLocked();
                throw;
            }
        }
    }

    private static void Release(long generation, Action? onReleased)
    {
        lock (Gate)
        {
            if (_playbackGeneration != generation) return;
            StopLocked();
        }
        onReleased?.Invoke();
    }

    internal static TimeSpan WaveReleaseDelay(ReadOnlySpan<byte> wave)
    {
        if (wave.Length < 12 || !wave.StartsWith("RIFF"u8) || !wave[8..12].SequenceEqual("WAVE"u8))
            throw new InvalidDataException("无法读取 WAV 试听时长。");
        long end = 8L + BinaryPrimitives.ReadUInt32LittleEndian(wave[4..]);
        if (end > wave.Length) throw new InvalidDataException("WAV 试听数据已截断。");
        uint bytesPerSecond = 0;
        long dataLength = -1;
        for (int offset = 12; offset <= end - 8;)
        {
            var chunk = wave[offset..];
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            if (size > end - offset - 8) throw new InvalidDataException("WAV 试听区块已截断。");
            if (chunk.StartsWith("fmt "u8) && size >= 16)
                bytesPerSecond = BinaryPrimitives.ReadUInt32LittleEndian(chunk[16..]);
            else if (chunk.StartsWith("data"u8) && dataLength < 0)
                dataLength = size;
            if (bytesPerSecond > 0 && dataLength >= 0)
            {
                double ms = dataLength * 1000.0 / bytesPerSecond + 500;
                return TimeSpan.FromMilliseconds(Math.Min(ms, uint.MaxValue - 1d));
            }
            long next = offset + 8L + size + (size & 1);
            if (next > end) break;
            offset = (int)next;
        }
        throw new InvalidDataException("WAV 缺少可校验的试听时长。");
    }
}

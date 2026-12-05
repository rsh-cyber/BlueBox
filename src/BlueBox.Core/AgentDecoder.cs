using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static class AgentDecoder
{
    private const int MaxPgdBytes = 256 * 1024 * 1024;
    private const int MaxNwaBytes = 256 * 1024 * 1024 + 44;
    private const int MaxTlgBytes = 64 * 1024 * 1024;
    private const int MaxPngBytes = 128 * 1024 * 1024;
    private const int StandardHeaderBytes = 64;
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed record Audio(int Channels, int SampleRate, int? BitsPerSample, int SampleFrames);
    private sealed record Payload(string Name, string Format, byte[] Content, int? Width = null, int? Height = null, Audio? Sound = null);
    internal sealed record Output(string RelativePath, string Format, int Bytes, string Sha256,
        int? Width, int? Height, int? Channels, int? SampleRate, int? BitsPerSample, int? SampleFrames);

    internal static AgentResult Decode(string input, string output, string format, CancellationToken token) =>
        Decode(input, output, format, token, out _);

    internal static AgentResult Decode(string input, string output, string format, CancellationToken token,
        out IReadOnlyList<Output> outputs)
    {
        format = format.ToLowerInvariant();
        if (format is not ("auto" or "png" or "tlg" or "pgd" or "g00" or "psb" or "nwa" or "fsb5" or "webp"))
            throw new ArgumentException("不支持的解码格式：" + format);

        string source = AgentPaths.Input(input, directory: false);
        string requested = AgentPaths.Output(output);
        string destination = Path.TrimEndingDirectorySeparator(requested);
        AgentPaths.KeepReadOnly(source, destination);
        token.ThrowIfCancellationRequested();
        using var stream = File.OpenRead(source);
        if (format == "auto")
        {
            format = Detect(stream) ?? throw new InvalidDataException("文件头与结构不匹配支持的解码格式。");
            if (format == "lz4") format = "psb";
        }

        bool directory = Directory.Exists(destination) || Path.EndsInDirectorySeparator(requested) ||
            (!File.Exists(destination) && (format == "psb" || !Path.HasExtension(destination)));
        if ((directory && File.Exists(destination)) || (!directory && format == "psb"))
            throw new ArgumentException("此解码输出需要目录路径。");
        string parent = Path.GetDirectoryName(destination) ?? destination;
        string root = directory ? destination : parent;

        var warnings = new List<string>();
        using var decoded = DecodePayloads(stream, source, format, warnings, token).GetEnumerator();
        if (!Next(decoded))
            throw new InvalidDataException(warnings.FirstOrDefault() ?? "没有可验证的解码产物。");

        string existingParent = parent;
        while (!Directory.Exists(existingParent))
            existingParent = Path.GetDirectoryName(existingParent) ?? throw new ArgumentException("找不到输出路径所在目录。");
        using var staged = new StagedOutput(existingParent);
        do
        {
            token.ThrowIfCancellationRequested();
            if (!directory && staged.Files.Count > 0) throw new ArgumentException("多文件解码需要输出目录。");
            var item = decoded.Current;
            staged.Add(directory ? item.Name : Path.GetFileName(destination), item);
        }
        while (Next(decoded));

        // Different commands can target overlapping folders. Serialize publication on their output volume
        // so that a command rolling back its files cannot remove a file that another command reused.
        string volume = Path.GetPathRoot(root)!;
        if (OperatingSystem.IsWindows()) volume = volume.ToUpperInvariant();
        string lockName = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(volume)));
        using var publication = new Mutex(false, "BlueBox.Decode." + lockName);
        try { while (!publication.WaitOne(100)) token.ThrowIfCancellationRequested(); }
        catch (AbandonedMutexException) { } // Ownership transfers even when the preceding process stopped unexpectedly.
        try { staged.Publish(root, source, directory, token); }
        finally { publication.ReleaseMutex(); }
        outputs = staged.Files;
        return new(new { format, outputs }, warnings.Count == 0 ? 0 : 2, warnings);
    }

    private static bool Next(IEnumerator<Payload> decoded)
    {
        try { return decoded.MoveNext(); }
        catch (Exception error) when (error is NotSupportedException or OverflowException or ArgumentOutOfRangeException or IndexOutOfRangeException)
        { throw new InvalidDataException("解码文件的内部格式或边界无效。" + error.Message, error); }
    }

    internal static string? DetectFormat(ReadOnlySpan<byte> header, long length)
    {
        ReadOnlySpan<byte> png = [137, 80, 78, 71, 13, 10, 26, 10];
        if (header.StartsWith(png)) return "png";
        if (TlgImage.HasSignature(header)) return "tlg";
        if (header.StartsWith("PSB\0"u8) || header.Length >= 14 && header.StartsWith("mdf\0"u8) &&
            BinaryPrimitives.ReadInt32LittleEndian(header[4..]) is >= 40 and <= PsbScenario.MaxBytes) return "psb";
        if (Lz4Frame.HasMarker(header)) return "lz4";
        if (header.StartsWith("FSB5"u8)) return "fsb5";
        if (WebpImages.IsCandidate(header, "")) return "webp";
        if (header.StartsWith("GE \0"u8) || header.StartsWith("GE\x1c\0"u8) || header.StartsWith("PGD2"u8) ||
            header.StartsWith("PGD3"u8) || PgdDecoder.ClassicTag(header) != null) return "pgd";
        if (header.Length >= 44 && RealLiveNwa.AcceptsHeader(header[..44].ToArray(), length)) return "nwa";
        if (G00BlockOffset(header, length) is int offset && offset <= header.Length - 8 &&
            HasG00Block(header, offset, length)) return "g00";
        return null;
    }

    internal static string? Detect(Stream input)
    {
        byte[] header = new byte[(int)Math.Min(StandardHeaderBytes, input.Length)];
        input.ReadExactly(header);
        if (DetectFormat(header, input.Length) is {} format) return format;
        if (G00BlockOffset(header, input.Length) is not int offset || offset <= header.Length - 8) return null;
        Array.Resize(ref header, offset + 8);
        input.Position = 0;
        input.ReadExactly(header);
        return HasG00Block(header, offset, input.Length) ? "g00" : null;
    }

    private static int? G00BlockOffset(ReadOnlySpan<byte> header, long length)
    {
        if (header.Length < 9 || length > SiglusImages.MaxInputBytes || !SiglusImages.HasHeader(header[..9].ToArray(), length))
            return null;
        return header[0] == 2 ? 9 + 24 * I32(header, 5) : 5;
    }

    private static bool HasG00Block(ReadOnlySpan<byte> header, int offset, long length)
    {
        int packed = I32(header, offset), unpacked = I32(header, offset + 4);
        if (packed <= 8 || packed != length - offset || unpacked <= 0 || unpacked > 256 * 1024 * 1024) return false;
        int pixels = U16(header, 1) * U16(header, 3);
        int paletteBytes = unpacked - pixels - 2;
        return header[0] switch
        {
            0 => unpacked == 3 * pixels || unpacked == 4 * pixels,
            1 => paletteBytes is >= 4 and <= 1024 && paletteBytes % 4 == 0,
            2 => unpacked >= 4 + 8 * I32(header, 5) + 116,
            _ => false,
        };
    }

    private static IEnumerable<Payload> DecodePayloads(Stream input, string path, string format, List<string> warnings, CancellationToken token)
    {
        string stem = Path.GetFileNameWithoutExtension(path);
        string pngName = stem + ".png";
        switch (format)
        {
            case "png":
                yield return DecodePng(pngName, Load(input, MaxPngBytes, token), token);
                break;
            case "tlg":
                yield return Raster(pngName, TlgImage.Decode(Load(input, MaxTlgBytes, token), token), token);
                break;
            case "pgd":
                yield return Raster(pngName, DecodePgd(input, path, token), token);
                break;
            case "g00":
                var packed = Load(input, SiglusImages.MaxInputBytes, token);
                foreach (var frame in SiglusImages.DecodeFrames(packed, token))
                    yield return Raster(packed[0] == 2 ? $"{stem}.{frame.Index:D4}.png" : pngName, frame.Raster, token);
                break;
            case "nwa":
                var nwa = Load(input, MaxNwaBytes, token);
                if (!RealLiveNwa.AcceptsHeader(nwa, nwa.Length)) throw new InvalidDataException("NWA 文件头与数据长度不符。");
                var wave = RealLiveNwa.Wave(nwa, token);
                int channels = U16(wave, 22), rate = I32(wave, 24), bits = U16(wave, 34);
                yield return new(stem + ".wav", "wav", wave, Sound: new(channels, rate, bits, I32(wave, 40) / U16(wave, 32)));
                break;
            case "fsb5":
                var audio = Fsb5Audio.Decode(Load(input, GameAudioPorts.Limit, token), token, out var info);
                yield return new(stem + audio.Extension, audio.Extension[1..], audio.Data,
                    Sound: new(info.Channels, info.SampleRate, info.BitsPerSample, info.SampleFrames));
                break;
            case "webp":
                yield return DecodeWebp(pngName, Load(input, (int)KirikiriMedia.MaxWebpBytes, token), warnings, token);
                break;
            case "psb":
                foreach (var item in DecodePsb(input, path, warnings, token)) yield return item;
                break;
        }
    }

    private static PgdRaster DecodePgd(Stream source, string path, CancellationToken token)
    {
        string directory = Path.GetDirectoryName(path)!;
        var chain = new HashSet<string>(Paths);
        long retainedBytes = 0;
        return Read(source, path);

        PgdRaster Read(Stream file, string current)
        {
            if (chain.Count >= 32 || !chain.Add(current)) throw new InvalidDataException("PGD3 基底依赖循环或超过层级上限。");
            long sourceBytes = file.Length;
            retainedBytes += sourceBytes;
            try
            {
                if (retainedBytes > 2L * MaxPgdBytes) throw new InvalidDataException("PGD3 基底依赖累计大小超出解码上限。");
                return PgdDecoder.Decode(Load(file, MaxPgdBytes, token), name =>
                {
                    string target = SafeFiles.Child(directory, name);
                    ProjectOrganizer.CheckPath(directory, target);
                    if (!File.Exists(target)) throw new InvalidDataException("缺少同目录 PGD3 基底：" + name);
                    using var basis = File.OpenRead(target);
                    return Read(basis, target);
                }, token);
            }
            finally
            {
                chain.Remove(current);
                retainedBytes -= sourceBytes;
            }
        }
    }

    private static IEnumerable<Payload> DecodePsb(Stream input, string path, List<string> warnings, CancellationToken token)
    {
        if (Path.GetExtension(path).Equals(".scn", StringComparison.OrdinalIgnoreCase) &&
            PsbScenario.IsVerifiedScript(input, token))
        {
            yield return new(Path.GetFileName(path), "scn", Load(input, PsbScenario.MaxBytes, token));
            yield break;
        }
        foreach (var slice in PsbResources.ReadStandalone(input, path, token, (_, name, reason) => warnings.Add(name + "：" + reason)))
        {
            byte[] data = slice.Decoded ?? throw new InvalidDataException("PSB 资源没有可验证的输出数据。");
            if (slice.Decoder == PsbResources.ModelMetadataTag)
            {
                var model = JsonSerializer.Deserialize<PsbModelMetadata>(data, DataJson.LineOptions);
                if (model?.PreviewSkipReason is { Length: > 0 } skipped) warnings.Add("PSB 回退至 L1：" + skipped);
                yield return new(slice.Name, "json", data);
            }
            else if (slice.Decoder == PsbResources.ViewerModelTag) yield return new(slice.Name, "psb", data);
            else if (slice.FrameInfo == "PNG")
                yield return DecodePng(slice.Name, data, token);
            else if (slice.W > 0 && slice.H > 0 && WrappedPictures.HasPngHeader(data, data.Length))
                yield return Png(slice.Name, data);
            else if (slice.FrameInfo == "TLG") yield return Raster(Path.ChangeExtension(slice.Name, ".png"), TlgImage.Decode(data, token), token);
            else if (slice.FrameInfo == "WebP") yield return DecodeWebp(Path.ChangeExtension(slice.Name, ".png"), data, warnings, token);
            else warnings.Add(slice.Name + "：PSB 资源类型暂未导出为图集。");
        }
    }

    private static Payload DecodePng(string name, byte[] data, CancellationToken token)
    {
        var raster = WrappedPictures.DecodePngPixels(data, token, allowAlignedZeroPadding: true);
        return new(name, "png", data, raster.Width, raster.Height);
    }

    private static Payload DecodeWebp(string name, byte[] bytes, List<string> warnings, CancellationToken token)
    {
        byte[] png = WebpImages.PreviewEmbedded(bytes, token, out bool animated);
        if (animated) warnings.Add("WebP 动画仅导出首帧 PNG。");
        return Png(name, png);
    }

    private static Payload Png(string name, byte[] data) => new(name, "png", data,
        BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20)));

    private static Payload Raster(string name, PgdRaster raster, CancellationToken token) =>
        new(name, "png", PgdPng.Encode(raster, token), raster.Width, raster.Height);

    private static byte[] Load(Stream stream, int limit, CancellationToken token)
    {
        if (stream.Length > limit) throw new InvalidDataException("输入文件超出解码器的大小上限。");
        token.ThrowIfCancellationRequested();
        stream.Position = 0;
        var data = new byte[(int)stream.Length];
        for (int at = 0; at < data.Length; at += 128 * 1024)
        {
            token.ThrowIfCancellationRequested();
            stream.ReadExactly(data.AsSpan(at, Math.Min(128 * 1024, data.Length - at)));
        }
        return data;
    }

    private static int U16(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]);
    private static int I32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]);

    private sealed class StagedOutput : IDisposable
    {
        private readonly string stage;
        private readonly List<string> stageFiles = [];
        private readonly List<string> stageDirectories = [];
        private readonly HashSet<string> names = new(Paths);
        internal List<Output> Files { get; } = [];

        internal StagedOutput(string parent)
        {
            stage = CheckedChild(parent, ".bluebox-decode-" + Guid.NewGuid().ToString("N"));
            CreateDirectories(stage, stageDirectories);
        }

        internal void Add(string relative, Payload payload)
        {
            relative = relative.Replace('\\', '/');
            if (!names.Add(relative)) throw new InvalidDataException("解码文件相对路径重复：" + relative);
            string target = CheckedChild(stage, relative);
            CreateDirectories(Path.GetDirectoryName(target)!, stageDirectories);
            using (var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stageFiles.Add(target);
                file.Write(payload.Content);
            }
            Files.Add(new(relative, payload.Format, payload.Content.Length, Convert.ToHexString(SHA256.HashData(payload.Content)),
                payload.Width, payload.Height, payload.Sound?.Channels, payload.Sound?.SampleRate,
                payload.Sound?.BitsPerSample, payload.Sound?.SampleFrames));
        }

        internal void Publish(string root, string source, bool directory, CancellationToken token)
        {
            var destinations = new List<(Output Output, string Path)>();
            foreach (var item in Files)
            {
                token.ThrowIfCancellationRequested();
                string target = CheckedChild(root, item.RelativePath);
                AgentPaths.KeepReadOnly(source, target);
                if (!MatchesExisting(target, item, token)) destinations.Add((item, target));
            }

            var published = new List<(Output Output, string Path)>();
            var createdDirectories = new List<string>();
            try
            {
                if (directory && !Directory.Exists(root))
                {
                    CreateDirectories(Path.GetDirectoryName(root)!, createdDirectories);
                    token.ThrowIfCancellationRequested();
                    Directory.Move(AgentPaths.Output(stage, directory: true), AgentPaths.Output(root, directory: true));
                    return;
                }

                foreach (var item in destinations)
                {
                    token.ThrowIfCancellationRequested();
                    CreateDirectories(Path.GetDirectoryName(item.Path)!, createdDirectories);
                    string target = CheckedChild(root, item.Output.RelativePath);
                    if (MatchesExisting(target, item.Output, token)) continue;
                    File.Move(CheckedChild(stage, item.Output.RelativePath), target);
                    published.Add(item);
                }
            }
            catch
            {
                for (int i = published.Count - 1; i >= 0; i--)
                {
                    var item = published[i];
                    TryCleanup(() =>
                    {
                        string target = CheckedChild(root, item.Output.RelativePath);
                        if (MatchesExisting(target, item.Output, CancellationToken.None)) File.Delete(target);
                    });
                }
                RemoveDirectories(createdDirectories);
                throw;
            }
        }

        private static bool MatchesExisting(string path, Output item, CancellationToken token)
        {
            if (Directory.Exists(path)) throw new IOException("解码输出位置已有目录：" + path);
            if (!File.Exists(path)) return false;
            using var file = File.OpenRead(path);
            if (file.Length != item.Bytes || ScriptAudioProof.Hash(file, token) != item.Sha256)
                throw new IOException("解码输出已存在且内容不同：" + path);
            return true;
        }

        private static string CheckedChild(string root, string name)
        {
            string target = AgentPaths.Output(SafeFiles.Child(root, name));
            ProjectOrganizer.CheckPath(root, target);
            return target;
        }

        private static void CreateDirectories(string path, List<string> created)
        {
            var pending = new Stack<string>();
            while (!Directory.Exists(path))
            {
                pending.Push(path);
                path = Path.GetDirectoryName(path) ?? throw new IOException("输出卷不可用。");
            }
            while (pending.TryPop(out string? item))
            {
                _ = AgentPaths.Output(item, directory: true);
                if (Directory.Exists(item)) continue;
                Directory.CreateDirectory(item);
                created.Add(item);
            }
        }

        private static void RemoveDirectories(List<string> directories)
        {
            for (int i = directories.Count - 1; i >= 0; i--)
            {
                string path = directories[i];
                TryCleanup(() => Directory.Delete(AgentPaths.Output(path, directory: true)));
            }
        }

        private static void TryCleanup(Action cleanup)
        {
            try { cleanup(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException) { }
        }

        public void Dispose()
        {
            foreach (string file in stageFiles) TryCleanup(() => File.Delete(AgentPaths.Output(file, directory: false)));
            RemoveDirectories(stageDirectories);
        }
    }
}

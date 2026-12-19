using NVorbis;
using System.Collections.Concurrent;

namespace BlueBox.Core;

internal sealed class ScriptAudioProof(string root, CancellationToken token, DiagnosticTimings? metrics = null)
{
    private const long MaxPreviewBytes = 256L * 1024 * 1024;
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly Dictionary<AssetRecord, string?> verified = [];

    internal bool IsVerified(AssetRecord asset) => VerifiedExtension(asset) != null;

    internal static bool IsNativeVoice(DialogueLine line) => line.ExternalVoiceAssetId == null && line.VoiceCall is { } call &&
        (call.Operation.StartsWith("BGI ", StringComparison.Ordinal) || call.Operation.StartsWith("Valkyria ", StringComparison.Ordinal) ||
            call.Field == StaticScenarioContext.VoiceField);

    internal void RecheckNativeLinks(ProjectSession project, StaticScenarioEvidence? staticEvidence = null,
        BrowseProjectIndex? browse = null, bool verifyStaticSource = true)
    {
        var lines = project.Lines.Where(line => line.VoicePaths.Count > 0 && IsNativeVoice(line)).ToArray();
        if (lines.Length == 0) return;
        var assets = browse?.AudioByPath ?? project.Assets.Where(asset => asset.Kind == "audio").ToLookup(asset => asset.RawPath, Names);
        if (verifyStaticSource && staticEvidence is null && lines.Any(line => line.VoiceCall?.Field == StaticScenarioContext.VoiceField))
            staticEvidence = new StaticScenarioEvidence(project, token);
        bool changed = false;
        foreach (var line in lines)
        {
            token.ThrowIfCancellationRequested();
            int before = line.VoicePaths.Count;
            line.VoicePaths.RemoveAll(path =>
            {
                var matches = assets[path];
                var asset = matches.FirstOrDefault();
                return asset == null || matches.Skip(1).Any() ||
                    verifyStaticSource && line.VoiceCall?.Field == StaticScenarioContext.VoiceField && !staticEvidence!.VerifyVoice(line, asset) ||
                    !(browse == null ? IsVerified(asset) : asset.Sha256.Length == 64 && browse.AudioAvailable(asset, native: true));
            });
            changed |= before != line.VoicePaths.Count;
            if (line.VoicePaths.Count > 0) continue;
            line.VoiceStatus = line.IndexedVoiceEntries.Count > 0 ? "indexed-reference" : "missing-reference";
            var call = line.VoiceCall!;
            string reason = verifyStaticSource && call.Field == StaticScenarioContext.VoiceField
                ? "当前脚本来源或导出音轨未通过核验" : "当前导出音轨未通过核验";
            line.VoiceEvidence = $"{call.Operation} · {call.Reference} · {reason}";
        }
        if (changed) project.Document.VoiceLinks = project.Lines.Count(line => line.VoicePaths.Count > 0);
    }

    internal string? VerifiedExtension(AssetRecord asset)
    {
        if (verified.TryGetValue(asset, out string? extension)) return extension;
        if (asset.Kind == "audio" && asset.Error.Length == 0 && asset.Sha256.Length == 64)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                ProjectOrganizer.CheckPath(root, asset.RawPath);
                using var stream = File.OpenRead(asset.RawPath);
                if ((asset.DecodedSize <= 0 || stream.Length == asset.DecodedSize) &&
                    Names.Equals(asset.Sha256, VerifiedDigest(stream, token, out string? format)))
                    extension = format;
                else if (asset.PayloadReader == LegacyAudio.Owner("MIO") && VerifyMio(asset, stream))
                    extension = ".wav";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                // A missing, edited, or unreadable track remains unresolved.
            }
        }
        return verified[asset] = extension;
    }

    private bool VerifyMio(AssetRecord asset, Stream original)
    {
        if (!HasMioProof(asset, original)) return false;
        if (!Names.Equals(asset.Sha256, Hash(original, token))) return false;
        ProjectOrganizer.CheckPath(root, asset.PreviewPath);
        using var preview = File.OpenRead(asset.PreviewPath);
        Span<byte> magic = stackalloc byte[4];
        if (preview.Length != asset.PreviewByteLength || preview.Length < 44) return false;
        preview.ReadExactly(magic);
        return magic.SequenceEqual("RIFF"u8) &&
            StringComparer.OrdinalIgnoreCase.Equals(asset.PreviewSha256, VerifiedDigest(preview, token));
    }

    private static bool HasMioProof(AssetRecord asset, Stream original)
    {
        if (original.Length != asset.DecodedSize || original.Length is < 64 or > 64L * 1024 * 1024 ||
            asset.PreviewByteLength <= 0 || asset.PreviewSha256.Length != 64 ||
            !Path.GetExtension(asset.PreviewPath).Equals(".wav", StringComparison.OrdinalIgnoreCase))
            return false;
        original.Position = 0;
        Span<byte> header = stackalloc byte[64];
        original.ReadExactly(header);
        return LegacyAudio.Candidate(header, ".mio", original.Length) == "MIO";
    }

    internal FileStream OpenVerifiedPreview(string selected, AssetRecord? asset, bool native, bool requireHash, PreviewCache cache,
        bool combineAudioHash = false)
    {
        if (asset is { Error.Length: > 0 })
            throw new InvalidDataException("此音轨的导出记录包含错误，无法试听。");
        var original = OpenAudio(asset?.RawPath ?? selected);
        try
        {
            // VerifiedDigest already hashes every byte while it validates Ogg pages or WAV data.
            // Keep the original handle locked and compare its digest before any Vorbis decode.
            if (combineAudioHash && !native && requireHash && asset != null && !BrowseProjectIndex.HasConversion(asset)
                && Names.Equals(Path.GetFullPath(original.Name), selected))
            {
                Span<byte> signature = stackalloc byte[4];
                original.ReadExactly(signature);
                original.Position = 0;
                if (signature.SequenceEqual("OggS"u8) || signature.SequenceEqual("RIFF"u8) || signature.SequenceEqual("fLaC"u8))
                {
                    CheckIndex(original, asset.DecodedSize, asset.Sha256, true);
                    string? actual = VerifiedDigest(original, token, out _, out _, asset.Sha256);
                    if (actual == null || !Names.Equals(actual, asset.Sha256))
                        throw new InvalidDataException("音轨内容、格式或 SHA-256 未通过核验。");
                    original.Position = 0;
                    return original;
                }
            }
            string digest = VerifyBytes(original, asset?.DecodedSize ?? 0, asset?.Sha256 ?? "", requireHash);
            bool mio = asset?.PayloadReader == LegacyAudio.Owner("MIO");
            if (asset != null && BrowseProjectIndex.HasConversion(asset) && (!native || mio))
            {
                if (mio && !HasMioProof(asset, original))
                    throw new InvalidDataException("MIO 原始音轨或转换索引未通过核验。");
                using (original)
                {
                    return OpenConvertedPreview(asset, native, mio, cache);
                }
            }
            if (!Names.Equals(Path.GetFullPath(original.Name), selected))
                throw new InvalidDataException("选中的音轨转换文件未通过索引核验。");
            CheckMedia(original, digest, native, false, cache);
            original.Position = 0;
            return original;
        }
        catch
        {
            original.Dispose();
            throw;
        }
    }

    private FileStream OpenConvertedPreview(AssetRecord asset, bool native, bool mio, PreviewCache cache)
    {
        if (asset.PreviewByteLength <= 0)
            throw new InvalidDataException("转换音轨没有可核验的文件长度。");
        var preview = OpenAudio(asset.PreviewPath);
        try
        {
            string digest = VerifyBytes(preview, asset.PreviewByteLength, asset.PreviewSha256, true);
            CheckMedia(preview, digest, native, mio, cache);
            preview.Position = 0;
            return preview;
        }
        catch
        {
            preview.Dispose();
            throw;
        }
    }

    private FileStream OpenAudio(string path)
    {
        path = SafeFiles.Child(root, Path.GetRelativePath(root, path));
        ProjectOrganizer.CheckPath(root, path);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        try
        {
            ProjectOrganizer.CheckPath(root, path);
            if (stream.Length is < 4 or > MaxPreviewBytes)
                throw new InvalidDataException("音轨文件为空、损坏或超过试听长度上限。");
            metrics?.AddExternalAudio(stream.Length);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static void CheckIndex(FileStream file, long length, string expectedHash, bool requireHash)
    {
        if (length > 0 && file.Length != length)
            throw new InvalidDataException("音轨文件长度与项目索引不符。");
        if (expectedHash.Length != 64 && (requireHash || expectedHash.Length != 0))
            throw new InvalidDataException("音轨缺少有效的 SHA-256 指纹记录。");
    }

    private string VerifyBytes(FileStream file, long length, string expectedHash, bool requireHash)
    {
        CheckIndex(file, length, expectedHash, requireHash);
        string digest = Hash(file, token);
        if (expectedHash.Length > 0 && !Names.Equals(digest, expectedHash))
            throw new InvalidDataException("音轨 SHA-256 指纹与项目索引不符。");
        return digest;
    }

    internal static string Hash(Stream stream, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        stream.Position = 0;
        return SafeFiles.HashStream(stream, token);
    }

    private void CheckMedia(FileStream file, string digest, bool native, bool waveOnly, PreviewCache cache)
    {
        string extension = Path.GetExtension(file.Name).ToLowerInvariant();
        var key = (digest, extension);
        if (!cache.Formats.TryGetValue(key, out string? format))
        {
            format = ProbeMedia(file, digest, extension, native);
            if (format != null) cache.Formats.TryAdd(key, format);
        }
        if (format == null || native && format is not (".wav" or ".ogg" or ".opus") || waveOnly && format != ".wav")
            throw new InvalidDataException("音轨未通过 WAV、Ogg/Vorbis、Ogg/Opus 或受支持媒体格式校验。");
        token.ThrowIfCancellationRequested();
    }

    private string? ProbeMedia(FileStream file, string digest, string extension, bool native)
    {
        file.Position = 0;
        Span<byte> prefix = stackalloc byte[96];
        var header = prefix[..file.ReadAtLeast(prefix, prefix.Length, false)];
        if (header.StartsWith("RIFF"u8) || header.StartsWith("OggS"u8) || header.StartsWith("fLaC"u8))
            return Names.Equals(digest, VerifiedDigest(file, token, out string? format)) ? format : null;
        if (native) return null;
        if (KirikiriMedia.Identify(file, requireAudioPayload: true) == ".m4a") return ".m4a";
        if (extension is not (".mp3" or ".wma")) return null;
        if (extension == ".wma" && LegacyAudio.Candidate(header, extension, file.Length) != "WMA") return null;
        if (extension == ".mp3") return MpegAudioFrames.Valid(file, token) ? ".mp3" : null;
        LegacyAudio.ValidateAudioAsf(file, token);
        return ".wma";
    }

    internal sealed class PreviewCache(ProjectSession project)
    {
        private StaticScenarioEvidence? scenario;
        internal ConcurrentDictionary<(string Digest, string Extension), string> Formats { get; } = new();
        private readonly Lazy<ILookup<string, AssetRecord>> assets = new(() =>
            project.Assets.Where(asset => asset.Kind == "audio")
                .SelectMany(asset => BrowseProjectIndex.HasConversion(asset)
                    ? new[] { (Path: asset.RawPath, Asset: asset), (Path: asset.PreviewPath, Asset: asset) }
                    : [(Path: asset.RawPath, Asset: asset)])
                .ToLookup(item => Path.GetFullPath(item.Path), item => item.Asset, Names));
        internal ILookup<string, AssetRecord> Assets => assets.Value;

        internal StaticScenarioEvidence ScenarioEvidence(ProjectSession project, CancellationToken token)
        {
            var source = project.BrowseIndex?.ScenarioEvidence ?? Volatile.Read(ref scenario);
            if (source == null)
            {
                source = new StaticScenarioEvidence(project, token);
                source = Interlocked.CompareExchange(ref scenario, source, null) ?? source;
            }
            return source.WithFreshScripts(token);
        }
    }

    internal static string? VerifiedDigest(Stream stream, CancellationToken token) => VerifiedDigest(stream, token, out _);

    internal static string? VerifiedDigest(Stream stream, CancellationToken token, out string? extension) =>
        VerifiedDigest(stream, token, out extension, out _);

    internal static string? VerifiedDigest(Stream stream, CancellationToken token, out string? extension, out string? failureReason) =>
        VerifiedDigest(stream, token, out extension, out failureReason, expectedHash: null);

    private static string? VerifiedDigest(Stream stream, CancellationToken token, out string? extension, out string? failureReason,
        string? expectedHash)
    {
        const string headerFailure = "WAV/Ogg 头部标识、流参数或首页段表无效";
        extension = null;
        failureReason = null;
        token.ThrowIfCancellationRequested();
        try
        {
            Span<byte> prefix = stackalloc byte[512];
            stream.Position = 0;
            var header = prefix[..stream.ReadAtLeast(prefix, prefix.Length, false)];
            if (header.StartsWith("fLaC"u8))
            {
                failureReason = "FLAC STREAMINFO 或完整采样核验失败。";
                if (CoScriptVoiceStage.DecodeFlac(stream, token) == null) return null;
                stream.Position = 0;
                string verified = SafeFiles.HashStream(stream, token);
                if (expectedHash != null && !Names.Equals(verified, expectedHash)) return null;
                extension = ".flac";
                failureReason = null;
                return verified;
            }
            if (AudioProof.HasOpusIdentification(header))
            {
                failureReason = "Ogg/Opus 页结构、CRC、OpusHead/OpusTags 或音频包校验失败。";
                var opus = OpusAudioProof.VerifiedDigest(stream, token);
                if (opus == null) return null;
                extension = ".opus";
                failureReason = null;
                return opus;
            }
            stream.Position = 0;
            if (!AudioProof.HasSupportedHeader(stream, out string? headerDetail))
            {
                failureReason = headerDetail == null ? headerFailure + "。" : headerFailure + "：" + headerDetail;
                return null;
            }
            string? digest = AudioProof.MediaDigest(stream, token, out failureReason);
            if (digest is null) return null;
            if (expectedHash != null && !Names.Equals(digest, expectedHash))
            {
                failureReason = "音轨 SHA-256 指纹与项目索引不符。";
                return null;
            }
            if (header.StartsWith("OggS"u8))
            {
                stream.Position = 0;
                if (VorbisFailure(stream) is { } detail)
                {
                    failureReason = "Ogg/Vorbis 头、码本或音频帧解码失败：" + detail;
                    return null;
                }
                extension = ".ogg";
            }
            else extension = ".wav";
            return digest;
        }
        catch (Exception error) when (IsMediaReadFailure(error))
        {
            failureReason ??= "读取音轨以验证结构或指纹时失败。";
            return null;
        }
    }

    private static string? VorbisFailure(Stream stream)
    {
        try
        {
            using var decoder = new VorbisReader(stream, false);
            if (decoder.Channels is < 1 or > 8 || decoder.SampleRate <= 0 || decoder.TotalSamples <= 0)
                return "声道数、采样率或采样总数无效。";
            var frame = new float[decoder.Channels];
            return decoder.ReadSamples(frame, 0, frame.Length) == frame.Length ? null : "未能读出一个完整的采样帧。";
        }
        catch (Exception error) when (IsMediaReadFailure(error) || error is IndexOutOfRangeException)
        {
            // Use bounded descriptions here because exception messages can contain local file paths.
            return error switch
            {
                InvalidDataException when error.Message.Contains("codebook", StringComparison.OrdinalIgnoreCase) => "码本数据无效。",
                InvalidDataException => "解码器拒绝了 Vorbis 数据。",
                EndOfStreamException => "读取 Vorbis 数据时提前结束。",
                IOException => "读取 Vorbis 数据失败。",
                IndexOutOfRangeException or ArgumentOutOfRangeException => "Vorbis 数据索引或参数越界。",
                _ => "解码器无法解析 Vorbis 数据。"
            };
        }
    }

    private static bool IsMediaReadFailure(Exception error) => error is IOException or InvalidDataException or ArgumentException or
        InvalidOperationException or NotSupportedException or OverflowException;
}

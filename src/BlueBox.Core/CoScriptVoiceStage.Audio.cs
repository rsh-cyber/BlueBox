using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using NVorbis;

namespace BlueBox.Core;

internal sealed record CoVoiceAudioProof(string RelativePath, string Format, int Channels, int SampleRate,
    long Samples, string Status, string Sha256)
{
    public long? VorbisFramesBeforeTrim { get; init; }
    public string DecodeStage { get; init; } = "verified";
    public string Codec { get; init; } = "unknown";
    public long? DeclaredFrames { get; init; }
    public long? DecodedFrames { get; init; }
    public string? FailureReason { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ContainerDetail { get; init; }
}

internal static partial class CoScriptVoiceStage
{
    private const int AudioLimit = 256 * 1024 * 1024;
    private const int MaxPcmSamples = 128 * 1024 * 1024;

    // Only finite diagnostic codes and measured frame counts cross into the journal.
    // Null means that decoding did not reach the corresponding measurement.
    private sealed class AudioTrace
    {
        internal string Stage = "header";
        internal string Codec = "unknown";
        internal string? Failure;
        internal long? Declared;
        internal long? Decoded;
        internal long Reject(string reason) { Failure = reason; return 0; }
    }

    private static CoVoiceAudioProof Audio(Stream file, CoHxReceipt row, CancellationToken token, bool deferOverlap = false)
    {
        var trace = new AudioTrace();
        CoVoiceAudioProof Failed(string reason) => new(row.RelativePath, "unknown", 0, 0, 0, "audio-decode-failed", row.Sha256)
        {
            DecodeStage = trace.Stage, Codec = trace.Codec, DeclaredFrames = trace.Declared,
            DecodedFrames = trace.Decoded, FailureReason = trace.Failure ?? reason
        };
        CoVoiceAudioProof Verified(string kind, int channels, int rate, long samples) =>
            new(row.RelativePath, kind, channels, rate, samples, "verified-playable", row.Sha256)
            { Codec = trace.Codec, DeclaredFrames = trace.Declared, DecodedFrames = samples };
        try
        {
            if (file.Length > AudioLimit) return Failed("encoded-size-limit");
            file.Position = 0;
            Span<byte> prefix = stackalloc byte[512];
            var header = prefix[..file.ReadAtLeast(prefix, prefix.Length, false)];
            bool opus = AudioProof.HasOpusIdentification(header);
            trace.Codec = opus ? "opus" : header.StartsWith("fLaC"u8) ? "flac" :
                header.StartsWith("RIFF"u8) ? "wav" : header.StartsWith("OggS"u8) ? "ogg" : "unknown";
            file.Position = 0;
            if (!AudioProof.HasSupportedHeader(file, out var headerIssue))
                return Failed(trace.Codec switch
                {
                    "wav" => "malformed-wave-header", "flac" => "malformed-flac-header",
                    "ogg" or "opus" => "malformed-ogg-header", _ => "unsupported-header"
                }) with { ContainerDetail = headerIssue };
            file.Position = 0;
            trace.Stage = "container";
            if (opus)
            {
                string? digest = OpusAudioProof.VerifiedDigest(file, token, out trace.Declared);
                if (digest == null) return Failed("invalid-opus-stream");
                if (digest != row.Sha256) return Failed("digest-mismatch");
                int channels = header[27 + header[26] + 9];
                if (deferOverlap && channels is >= 1 and <= 8 && trace.Declared is long opusFrames &&
                    opusFrames > 0 && opusFrames <= MaxPcmSamples / channels)
                    return new(row.RelativePath, "ogg-opus", channels, 48000, opusFrames, "pending-opus", row.Sha256)
                    { Codec = trace.Codec, DeclaredFrames = opusFrames };
                long samples = DecodeStream(file, "opus", channels, token, trace);
                return OpusFrameIssue(trace.Declared, samples) is { } issue
                    ? Failed(issue) : Verified("ogg-opus", channels, 48000, samples);
            }
            if (header.StartsWith("fLaC"u8))
                return ReadFlac(file, token, trace) is { } flac ? Verified("flac", flac.Channels, flac.Rate, flac.Samples)
                    : Failed("flac-frame-mismatch");

            if (trace.Codec == "ogg") trace.Codec = "vorbis";
            string? media = AudioProof.MediaDigest(file, token, out var containerIssue);
            if (media == null)
                return Failed(trace.Codec == "vorbis" ? "invalid-ogg-pages" : "invalid-pcm-layout")
                    with { ContainerDetail = containerIssue };
            if (media != row.Sha256) return Failed("digest-mismatch");
            file.Position = 0;
            if (header.StartsWith("OggS"u8))
            {
                trace.Stage = "vorbis-info";
                using var vorbis = new VorbisReader(file, false);
                int channels = vorbis.Channels;
                long declared = vorbis.TotalSamples;
                trace.Declared = declared;
                if (channels is < 1 or > 8 || vorbis.SampleRate <= 0 || declared <= 0) return Failed("invalid-vorbis-info");
                if (declared > MaxPcmSamples / channels) return Failed("pcm-limit");
                trace.Stage = "vorbis-decode";
                var pcm = new float[channels * 4096];
                long samples = 0;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    int n = vorbis.ReadSamples(pcm, 0, pcm.Length);
                    if (n == 0) break;
                    if (n % channels != 0) return Failed("unaligned-pcm");
                    samples += n / channels;
                    trace.Decoded = samples;
                    if (samples > MaxPcmSamples / channels) return Failed("pcm-limit");
                    for (int i = 0; i < n; i++) if (!float.IsFinite(pcm[i])) return Failed("non-finite-pcm");
                }
                trace.Decoded = samples;
                if (samples == declared) return Verified("ogg-vorbis", channels, vorbis.SampleRate, samples);
                // A short/long block transition can expose overlap samples before the presentation
                // interval. Never assume they are padding. Require a second full, exact decode.
                int blockOffset = 27 + header[26] + 28;
                trace.Stage = "vorbis-trim";
                if (deferOverlap && blockOffset < header.Length && PlausibleOverlap(samples, declared, header[blockOffset]))
                    return new(row.RelativePath, "ogg-vorbis", channels, vorbis.SampleRate, declared, "pending-overlap", row.Sha256)
                    { Codec = trace.Codec, DeclaredFrames = declared, VorbisFramesBeforeTrim = samples };
                if (blockOffset >= header.Length || !ConfirmedVorbisTrim(samples, declared, header[blockOffset],
                    () => DecodeStream(file, "vorbis", channels, token, trace)))
                    return Failed(samples < declared ? "vorbis-frames-short" : "vorbis-overlap-unconfirmed") with
                        { VorbisFramesBeforeTrim = samples };
                return Verified("ogg-vorbis", channels, vorbis.SampleRate, declared) with { VorbisFramesBeforeTrim = samples };
            }

            // MediaDigest has checked every PCM chunk, block alignment, format, rate and file boundary.
            file.Position = 12;
            int count = 0, rate = 0, align = 0;
            long frames = 0;
            while (file.Position < file.Length)
            {
                token.ThrowIfCancellationRequested();
                file.ReadExactly(prefix[..8]);
                uint bytes = BinaryPrimitives.ReadUInt32LittleEndian(prefix[4..]);
                long next = file.Position + bytes + (bytes & 1);
                if (prefix.StartsWith("fmt "u8))
                {
                    file.ReadExactly(prefix[..16]);
                    count = BinaryPrimitives.ReadUInt16LittleEndian(prefix[2..]);
                    rate = BinaryPrimitives.ReadInt32LittleEndian(prefix[4..]);
                    align = BinaryPrimitives.ReadUInt16LittleEndian(prefix[12..]);
                }
                else if (prefix.StartsWith("data"u8)) frames += bytes / align;
                file.Position = next;
            }
            trace.Declared = frames;
            return frames > 0 && count > 0 && rate > 0 ? Verified("wav", count, rate, frames) : Failed("invalid-pcm-layout");
        }
        catch (Exception error) when (IsCodecFailure(error))
        {
            return Failed(error switch
            {
                EndOfStreamException => "truncated-stream", UnauthorizedAccessException => "access-denied",
                Win32Exception => "decoder-launch-failed", IOException => "io-error",
                NotSupportedException => "unsupported-format", ArithmeticException => "invalid-parameters",
                _ => "invalid-bitstream"
            });
        }
    }

    private static bool IsCodecFailure(Exception error) => error is IOException or InvalidDataException or
        ArgumentException or InvalidOperationException or NotSupportedException or ArithmeticException or
        IndexOutOfRangeException or Win32Exception or UnauthorizedAccessException;

    internal static string? OpusFrameIssue(long? declared, long decoded) =>
        decoded <= 0 ? "empty-pcm" : decoded != declared ? "opus-frame-mismatch" : null;

    internal static bool ConfirmedVorbisTrim(long frames, long declared, byte blocks, Func<long> decodeAgain) =>
        PlausibleOverlap(frames, declared, blocks) && decodeAgain() == declared;

    private static bool PlausibleOverlap(long frames, long declared, byte blocks)
    {
        int small = blocks & 15, large = blocks >> 4;
        return small >= 6 && large <= 13 && small <= large && declared > 0 && frames > declared &&
            frames - declared <= (1 << large) / 2;
    }

    internal static (int Channels, int Rate, long Samples)? DecodeFlac(Stream file, CancellationToken token)
    {
        try { return ReadFlac(file, token, new()); }
        catch (Exception error) when (IsCodecFailure(error)) { return null; }
    }

    private static (int Channels, int Rate, long Samples)? ReadFlac(Stream file, CancellationToken token, AudioTrace trace)
    {
        file.Position = 0;
        if (file.Length > AudioLimit || !AudioProof.HasSupportedHeader(file)) return null;
        file.Position = 0;
        Span<byte> streamInfo = stackalloc byte[42];
        if (!AudioProof.TryReadExactly(file, streamInfo) || !streamInfo.StartsWith("fLaC"u8)) return null;
        ulong properties = BinaryPrimitives.ReadUInt64BigEndian(streamInfo[18..]);
        int rate = (int)(properties >> 44), channels = (int)((properties >> 41) & 7) + 1;
        long declared = (long)(properties & 0xfffffffffUL);
        trace.Declared = declared;
        trace.Stage = "flac-info";
        if (rate == 0 || declared == 0 || declared > MaxPcmSamples / channels)
        {
            trace.Reject(rate == 0 ? "invalid-rate" : declared == 0 ? "missing-frame-count" : "pcm-limit");
            return null;
        }
        long decoded = DecodeStream(file, "flac", channels, token, trace);
        return decoded == declared ? (channels, rate, decoded) : null;
    }

    // Only the shipped decoder is permitted. Both ends are pipes. No media path, user arguments,
    // shell, network protocol, auto-probed container, or fallback to executables on PATH.
    private static long DecodeStream(Stream file, string codec, int channels, CancellationToken token, AudioTrace trace)
    {
        trace.Stage = "decoder-start";
        if (channels is < 1 or > 8 || codec is not ("opus" or "vorbis" or "flac")) return trace.Reject("invalid-parameters");
        string ffmpeg = SafeFiles.CheckProjectPath(AppContext.BaseDirectory,
            Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg", "ffmpeg.exe"));
        if (!File.Exists(ffmpeg)) return trace.Reject("decoder-unavailable");
        var start = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(ffmpeg)!,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Remove("FFREPORT");
        string[] args = ["-nostdin", "-hide_banner", "-loglevel", "error", "-xerror", "-err_detect", "explode",
            "-protocol_whitelist", "pipe", "-threads", "1", "-f", codec == "flac" ? "flac" : "ogg", "-c:a", codec,
            "-i", "pipe:0", "-map", "0:a:0", "-map_metadata", "-1", "-c:a", "pcm_s16le", "-f", "s16le", "pipe:1"];
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        file.Position = 0;
        try
        {
            return MediaToolProcess.Run(start, limit.Token, async (process, cancel) =>
            {
                trace.Stage = "ffmpeg-decode";
                trace.Decoded = 0;
                async Task Feed()
                {
                    using var stdin = process.StandardInput.BaseStream;
                    await file.CopyToAsync(stdin, cancel).ConfigureAwait(false);
                }
                var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, cancel);
                var feed = Feed();
                try
                {
                    byte[] buffer = new byte[65536];
                    long bytes = 0;
                    var output = process.StandardOutput.BaseStream;
                    int n;
                    while ((n = await output.ReadAsync(buffer, cancel).ConfigureAwait(false)) > 0)
                    {
                        bytes += n;
                        trace.Decoded = bytes / (channels * 2);
                        if (bytes > MaxPcmSamples * 2L)
                        {
                            trace.Reject("pcm-limit");
                            throw new InvalidDataException("audio-limit");
                        }
                    }
                    await Task.WhenAll(errors, feed, process.WaitForExitAsync(cancel)).ConfigureAwait(false);
                    if (process.ExitCode != 0) return trace.Reject("decoder-rejected");
                    if (bytes % (channels * 2) != 0) return trace.Reject("unaligned-pcm");
                    return bytes > 0 ? bytes / (channels * 2) : trace.Reject("empty-pcm");
                }
                finally
                {
                    MediaToolProcess.ObserveFault(errors);
                    MediaToolProcess.ObserveFault(feed);
                }
            });
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return trace.Reject("decoder-timeout"); }
    }
}

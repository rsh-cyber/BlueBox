using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;

namespace BlueBox.Core;

internal static partial class CoScriptVoiceStage
{
    private const int BatchWidth = 24;
    private const int MaxBatchBytes = 32 << 20;
    private sealed class OverlapMetrics { internal int Launched, Confirmed, Fallback, OpusBatches, OpusTracks; }

    private static IEnumerable<(CoHxReceipt, string, CoVoiceAudioProof)> VerifiedPageAudio(
        string root, List<(CoHxReceipt Row, string Logical)> pending, CoHxScriptVoiceSummary summary,
        AudioCache? cache, OverlapMetrics stats, CancellationToken token)
    {
        foreach (var page in pending.Chunk(BatchWidth))
        {
            var proofs = new CoVoiceAudioProof[page.Length];
            var candidates = new List<int>();
            for (int i = 0; i < page.Length; ++i)
            {
                var row = page[i].Row;
                using var input = Open(root, row, token);
                proofs[i] = cache?.Verify(input, row, summary, token, true) ?? Audio(input, row, token, true);
                if (proofs[i].Status is "pending-overlap" or "pending-opus") candidates.Add(i);
            }
            foreach (var group in candidates.GroupBy(i => proofs[i].Codec))
            {
                var deferred = group.ToList();
                bool exact = false;
                if (deferred.Count > 1 && deferred.Sum(i => page[i].Row.Bytes) <= MaxBatchBytes)
                {
                    var streams = new byte[deferred.Count][];
                    for (int j = 0; j < deferred.Count; j++)
                    {
                        using var input = Open(root, page[deferred[j]].Row, token);
                        input.ReadExactly(streams[j] = new byte[checked((int)input.Length)]);
                    }
                    if (group.Key == "opus") stats.OpusBatches++;
                    else stats.Launched++;
                    exact = ExactOggBatch(streams, deferred.Select(i => proofs[i]).ToArray(), token);
                }
                foreach (int i in deferred)
                {
                    token.ThrowIfCancellationRequested();
                    var row = page[i].Row;
                    if (exact)
                    {
                        proofs[i] = proofs[i] with { Status = "verified-playable", DecodedFrames = proofs[i].Samples };
                        stats.Confirmed++;
                        if (group.Key == "opus") stats.OpusTracks++;
                    }
                    else
                    {
                        // Isolate a bad stream and retain the exact single-file rejection reason.
                        using var input = Open(root, row, token);
                        proofs[i] = Audio(input, row, token);
                        stats.Fallback++;
                    }
                    cache?.Remember(row, proofs[i]);
                }
            }
            for (int i = 0; i < page.Length; ++i)
                yield return (page[i].Row, page[i].Logical, proofs[i]);
        }
    }

    // Ogg multiplexing changes only the transport serial and CRC of our private copies.
    // All input streams have already passed digest, page, EOS and either Opus packet or finite NVorbis checks.
    // Keep both ends on pipes. No media path or content-derived argument reaches the decoder.
    private static bool Interleave(byte[][] streams, MemoryStream mux, CancellationToken token)
    {
        var positions = new int[streams.Length];
        bool more;
        do
        {
            more = false;
            for (int i = 0; i < streams.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var page = streams[i].AsSpan(positions[i]);
                if (page.IsEmpty) continue;
                if (page.Length < 27 || page.Length < 27 + page[26] ||
                    ((page[5] & 2) != 0) != (positions[i] == 0)) return false;
                int length = 27 + page[26];
                foreach (byte lace in page.Slice(27, page[26])) length += lace;
                if (length > page.Length || !MappedOggRepair.Validate(page[..length], token)) return false;
                page = page[..length];
                BinaryPrimitives.WriteInt32LittleEndian(page[14..], i + 1);
                MappedOggRepair.RefreshChecksum(page);
                mux.Write(page);
                positions[i] += length;
                more |= positions[i] < streams[i].Length;
            }
        } while (more);
        mux.Position = 0;
        return true;
    }

    internal static bool ExactOggBatch(byte[][] encoded, CoVoiceAudioProof[] checks, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (encoded.Length != checks.Length || checks.Length is < 2 or > BatchWidth ||
            encoded.Sum(s => (long)s.Length) > MaxBatchBytes) return false;
        string codec = checks[0].Codec;
        if (codec is not ("vorbis" or "opus") || checks.Any(c => c.Codec != codec ||
            c.Channels is < 1 or > 8 || c.Samples <= 0 || c.Samples > MaxPcmSamples / c.Channels)) return false;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            using var mux = new MemoryStream(encoded.Sum(s => s.Length));
            if (!Interleave(encoded, mux, limit.Token)) return false;
            string ffmpeg = SafeFiles.CheckProjectPath(AppContext.BaseDirectory,
                Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg", "ffmpeg.exe"));
            if (!File.Exists(ffmpeg)) return false;
            var start = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(ffmpeg)!,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.Environment.Remove("FFREPORT");
            string[] args = ["-nostdin", "-hide_banner", "-loglevel", "error", "-xerror", "-err_detect", "explode",
                "-protocol_whitelist", "pipe", "-threads", "1", "-f", "ogg", "-c:a", codec, "-i", "pipe:0",
                "-map", "0:a", "-map_metadata", "-1", "-c:a", "pcm_s16le", "-f", "framecrc", "pipe:1"];
            foreach (var arg in args) start.ArgumentList.Add(arg);
            return MediaToolProcess.Run(start, limit.Token, async (process, cancel) =>
            {
                async Task Feed()
                {
                    using var stdin = process.StandardInput.BaseStream;
                    await mux.CopyToAsync(stdin, cancel).ConfigureAwait(false);
                }
                var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, cancel);
                var feed = Feed();
                try
                {
                    long[] frames = new long[checks.Length];
                    int rates = 0;
                    while (await process.StandardOutput.ReadLineAsync(cancel).ConfigureAwait(false) is { } line)
                    {
                        if (line.StartsWith("#sample_rate ", StringComparison.Ordinal))
                        {
                            if (rates >= checks.Length || line != FormattableString.Invariant(
                                $"#sample_rate {rates}: {checks[rates].SampleRate}")) return false;
                            rates++;
                        }
                        if (line.StartsWith('#')) continue;
                        if (rates != checks.Length || !Measure(line, frames, checks)) return false;
                    }
                    await Task.WhenAll(errors, feed, process.WaitForExitAsync(cancel)).ConfigureAwait(false);
                    return process.ExitCode == 0 && rates == checks.Length && frames.SequenceEqual(checks.Select(c => c.Samples));
                }
                finally { MediaToolProcess.ObserveFault(errors); MediaToolProcess.ObserveFault(feed); }
            });
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
        catch (Exception error) when (IsCodecFailure(error)) { return false; }
    }

    private static bool Measure(ReadOnlySpan<char> line, long[] frames, CoVoiceAudioProof[] checks)
    {
        Span<Range> columns = stackalloc Range[6];
        if (line.Split(columns, ',', StringSplitOptions.TrimEntries) != 6 ||
            !int.TryParse(line[columns[0]], CultureInfo.InvariantCulture, out int index) || (uint)index >= checks.Length ||
            !int.TryParse(line[columns[3]], CultureInfo.InvariantCulture, out int duration) || duration <= 0 ||
            !int.TryParse(line[columns[4]], CultureInfo.InvariantCulture, out int bytes) ||
            bytes != duration * 2L * checks[index].Channels) return false;
        return (frames[index] += duration) <= checks[index].Samples;
    }
}

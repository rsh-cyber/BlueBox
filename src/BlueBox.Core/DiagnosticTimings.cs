using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BlueBox.Core;

// Per invocation only. No cached validation verdicts or persistent state.
internal sealed class DiagnosticTimings
{
    private readonly long started = Stopwatch.GetTimestamp();
    private long stage = Stopwatch.GetTimestamp(), audioBytes;
    private double treeMs, indexMs, audioMs, classificationMs, scriptMs;
    private long headerBytes, indexBytes, scriptSampledBytes;

    private double Lap()
    {
        long now = Stopwatch.GetTimestamp();
        double elapsed = Stopwatch.GetElapsedTime(stage, now).TotalMilliseconds;
        stage = now;
        return Math.Round(elapsed, 3);
    }

    internal void TreeComplete() => treeMs = Lap();
    internal void IndexComplete(string root, bool headerOnly = false)
    {
        headerBytes = Length(CoExtractionPatchSnapshots.ProjectIndex);
        if (!headerOnly) indexBytes = Length("assets.jsonl") + Length(CoExtractionProject.DialogueRelative);
        indexMs = Lap();
        long Length(string relative)
        {
            var file = new FileInfo(Path.Combine(root, relative));
            return file.Exists ? file.Length : 0;
        }
    }
    internal void AddExternalAudio(long length) => Interlocked.Add(ref audioBytes, length);
    internal void AudioComplete() => audioMs = Lap();
    internal void ClassificationComplete() => classificationMs = Lap();
    internal void ScriptsComplete(long sampledBytes)
    {
        scriptSampledBytes = sampledBytes;
        scriptMs = Lap();
    }

    internal AgentResult Complete(AgentResult result)
    {
        double remainingMs = Lap();
        var payload = JsonSerializer.SerializeToUtf8Bytes(result.Data, DataJson.LineOptions);
        double serializationMs = Lap();
        var root = JsonNode.Parse(payload)!.AsObject();
        root["timings"] = JsonSerializer.SerializeToNode(new
        {
            treeMs, indexMs, audioMs, classificationMs, scriptMs, remainingMs, serializationMs,
            totalMs = Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 3),
            headerBytes, indexBytes, audioBytes, scriptSampledBytes, payloadBytes = payload.Length,
            scope = "单次诊断。字节量为项目头、资源与文案索引、打开的外部音轨逻辑长度及剧本候选抽查量。编码计时仅含 data 首次序列化，不含传输和回执。"
        }, DataJson.LineOptions);
        return result with { Data = root };
    }
}

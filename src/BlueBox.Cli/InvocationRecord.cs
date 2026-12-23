using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Cli;

/// <summary>Opt-in, local to one invocation. Reservations survive an interrupted write.</summary>
internal sealed class InvocationRecord
{
    private static string? directory;
    private static string? recheck;
    private readonly string root;
    private readonly string id;
    internal string Id => id;
    private readonly string transport;
    private readonly CommandLine? options;
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private readonly DateTimeOffset began = DateTimeOffset.UtcNow;
    private readonly StringBuilder messages = new();
    private bool clipped;

    internal static void Configure(string? path, string? previous)
    {
        if (path == null)
        {
            if (previous != null) throw new ArgumentException("--recheck 需同时指定 --receipts。");
            return;
        }
        if (path == "auto" && BlindRoundPaths.Current is { RoundId: not null } round)
            path = Path.Combine(round.Evidence, "receipts");
        directory = AgentEvidence.ValidateReceiptDirectory(path, []);
        if (previous != null)
        {
            if (previous.Length != 8 || !previous.All(char.IsAsciiDigit) || !File.Exists(Path.Combine(directory, previous + ".raw.json")))
                throw new ArgumentException("--recheck 请指定同一留证目录中已有的 8 位回执编号。");
            recheck = previous;
        }
    }

    internal static InvocationRecord? Begin(string transport, CommandLine? command)
    {
        // The edition inventory may never emit implicit receipts, including on a shared MCP transport.
        if (directory == null || command?.Name == "kirikiri inspect") return null;
        string? input = command?.Name is "scan" or "probe" or "inspect" or "extract" or "diagnose" or "ingest" or
            "decode" or "patch" or "rollback" or "voice-align" or "organize" or "project register" or
            "local-engine dry-run" or "local-engine verify-oracle" or "local-engine propose" ? command.Input : null;
        if (command?.Name == "pe")
            input = PeStaticAnalyzer.ResolveInputPath(command.Input!, command.Get("--source-root"));
        string folder;
        try
        {
            // Inline statements fail after a safe reservation, without treating raw JSON as a file path.
            var declaration = RoundControl.ExternalStatement;
            if (declaration != null && AgentEvidence.IsInlineStatement(declaration)) declaration = null;
            folder = AgentEvidence.ValidateReceiptDirectory(directory, [input, command?.Get("--output"),
                command?.Get("--output-json"), command?.Get("--project"), command?.Get("--manifest"),
                command?.Get("--source-root"), command?.Get("--patch"), command?.Get("--reference"), command?.Get("--proposal"), command?.Get("--request"),
                declaration, RoundControl.ScriptFile, RoundControl.ManifestFile]);
        }
        catch (Exception e) when (RoundControl.ExternalStatement != null &&
            e is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new ArgumentException("请核对 JSON 文件路径和独立的留证目录。盲测请使用本轮 work 文件及 --receipts auto。");
        }
        if (command?.Get("--portable-root") is { } portable) new AgentCommands(Path.GetFullPath(portable)).CheckPortableReportTarget(folder);
        Directory.CreateDirectory(folder);
        return new InvocationRecord(folder, transport, command);
    }

    private InvocationRecord(string folder, string channel, CommandLine? command)
    {
        root = folder;
        transport = channel;
        options = command;
        int n = 0;
        foreach (string file in Directory.EnumerateFiles(root, "????????.*.json"))
        {
            string name = Path.GetFileName(file);
            if (name.Length >= 9 && name[8] == '.' &&
                int.TryParse(name.AsSpan(0,8), NumberStyles.None, CultureInfo.InvariantCulture, out var seen)) n = Math.Max(n, seen);
        }
        while (true)
        {
            if (++n > 99_999_999) throw new IOException("留证目录已满，请另选目录。");
            id = n.ToString("D8", CultureInfo.InvariantCulture);
            FileStream reservation;
            try { reservation = Create("request"); }
            catch (IOException) when (File.Exists(FileName("request"))) { continue; }
            using (reservation)
            {
                JsonSerializer.Serialize(reservation, new { receiptId = id, transport, command = command?.Name, began,
                    recheckOf = recheck, roundId = BlindRoundPaths.Current?.RoundId }, DataJson.LineOptions);
                break;
            }
        }
    }

    private string FileName(string kind) => Path.Combine(root, id + "." + kind + ".json");
    private FileStream Create(string kind) => new(FileName(kind), FileMode.CreateNew, FileAccess.Write, FileShare.None);

    internal Program.Envelope Attach(Program.Envelope envelope)
    {
        ManifestReceiptChain? chain = null;
        if (options?.Input is { } input && envelope.Data != null &&
            (options.Name == "ingest" || options.Name == "probe" && options.Get("--mode") == "manifest"))
        {
            // Ingest uses anonymous summary and detailed responses. Use the digest from the actual
            // read, not a second read after a long import, and avoid serializing the full project.
            var review = envelope.Data is IngestPreflightReport probe ? probe.DialogueReview :
                envelope.Data.GetType().GetProperty("dialogueReview")?.GetValue(envelope.Data) as DialogueReview;
            if (review?.ManifestSha256 is { Length: 64 } digest)
                chain = ManifestReceiptChain.Find(root, id, options.Get("--manifest") ?? Path.Combine(input, "ingest-manifest.json"), digest);
        }
        return envelope with { ReceiptId = id, ReceiptChain = chain };
    }

    internal void Message(string line)
    {
        lock (messages)
        {
            if (messages.Length + line.Length < 64 * 1024) messages.AppendLine(line);
            else clipped = true;
        }
    }

    internal string? Finish(Program.Envelope envelope, byte[] payload)
    {
        try
        {
            using (var raw = Create("raw")) { raw.Write(payload); raw.Flush(flushToDisk: true); }
            var runtime = ExtractionSource.CurrentRuntime;
            using var rawJson = JsonDocument.Parse(payload);
            rawJson.RootElement.TryGetProperty("data", out var data);
            JsonElement? Read(string name) => data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty(name, out var value) ? value : null;
            var stage = envelope.Command switch
            {
                "tool-library search" => "search",
                "tool-library get" => "details",
                "workspace" when RoundControl.ExternalStatement != null => "external-script",
                "workspace" => "workspace",
                _ when options == null => "invalid-request",
                _ => "execution"
            };
            var state = envelope.Ok && envelope.ExitCode == 0 ? "completed" : envelope.Ok && envelope.ExitCode == 2
                ? "partial" : "failed";
            if (stage == "external-script" && envelope.Ok) state = "self-reported";
            var sourceDigest = Read("sha256") ?? Read("sourceSha256");
            var summary = new
            {
                schemaVersion = 1, receiptId = id, transport, roundId = BlindRoundPaths.Current?.RoundId,
                began, elapsedMs = elapsed.ElapsedMilliseconds, envelope.AppVersion, runtime.CoreSha256, runtime.EntrySha256,
                stage, command = envelope.Command, mode = options?.Get("--mode"), recheckOf = recheck,
                source = options?.Name == "pe"
                    ? (Read("relativePath") is { ValueKind: JsonValueKind.String } rel ? rel.GetString() :
                        Read("fileName") is { ValueKind: JsonValueKind.String } leaf ? leaf.GetString() : null)
                    : options?.Input,
                sourceId = Read("sourceId"), sourceSha256 = sourceDigest,
                sourceHashStatus = sourceDigest is { ValueKind: JsonValueKind.String } ? "reported" : "not-recorded",
                range = options?.Name == "pe" ? (object)new
                {
                    rva = options.Get("--rva"),
                    length = options.Get("--mode") == "slice" ? options.Number("--length") ?? 256 : (int?)null,
                    count = options.Get("--mode") == "disasm" ? options.Number("--count") ?? 80 : (int?)null,
                    returnedLength = Read("returnedLength"), instructionCount = Read("instructionCount"), endOfSection = Read("endOfSection")
                } : new { anchor = options?.Get("--anchor"), offset = options?.Get("--offset"),
                    requestedBytes = options?.Get("--total-bytes") ?? options?.Get("--scan-bytes") ?? options?.Get("--length"),
                    scanStart = Read("scanStart"), scannedBytes = Read("scannedBytes"), truncated = Read("truncated") },
                state, envelope.ExitCode, envelope.Ok, envelope.Error,
                externalRun = stage == "external-script" && envelope.Ok ? new {
                    authority = "self-reported", independentlyVerified = false, status = Read("status"), statement = Read("statement"),
                    fileEvidence = Read("fileEvidence")
                } : null,
                envelope.ReceiptChain,
                outputBytes = payload.Length, outputSha256 = Convert.ToHexString(SHA256.HashData(payload)),
                warningCount = envelope.WarningCount, stderr = messages.ToString(), stderrTruncated = clipped
            };
            using var file = Create("summary");
            JsonSerializer.Serialize(file, summary, DataJson.Options);
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return "回执 " + id + " 未能完整保存，原命令结果仍按原样返回。请保留此次响应，不要为留证重复执行。";
        }
    }
}

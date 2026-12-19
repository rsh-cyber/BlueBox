using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class CommunityToolTests
{
    private const string Script = "print('你好')\r\n";
    private const string Hash = "b96587810895b24d7d09dd48cab22a31d5a8d24fd59d57b796e428b6eef52616";
    private static readonly LibraryTool Card = new("demo-lines", "台詞リスト", "text", "列出台词数量", "python3",
        "python lines.py", ["本地标签"], [], [], [], ["regex", "pillow"], "2 条");
    private static readonly UserSettings Settings = new()
        { TelemetryEnabled = true, TelemetryEndpointUrl = "https://bluebox.example.invalid/v1/events" };

    internal static void Run(string root, Action<string, Action> test)
    {
        string Work(string name) => Directory.CreateDirectory(Path.Combine(root, "community-tools", name)).FullName;
        test("A4 preflight binds exact UTF-8 wire content and revision, rejecting stale or official entries", () =>
        {
            string work = Work("preview");
            var library = new ToolLibrary(work);
            var service = new CommunityToolSubmission(work);
            var box = new TelemetryOutbox(work);
            Reject(() => service.Preview("inspect", 1));
            library.Save(Card, Script, 0);
            var preview = service.Preview(Card.Id, 1);
            var envelope = TelemetrySanitizer.ReadValidated(Encoding.UTF8.GetBytes(preview.Json));
            Check(preview.EventId == Hash[..32] && envelope.FingerprintHash == Hash &&
                envelope.Payload.GetProperty("script").GetString() == Script &&
                !envelope.Payload.TryGetProperty("tags", out _) && box.ListPending().Count == 0);
            Reject(() => box.Enqueue(envelope));
            Reject(() => box.EnqueueManual(envelope));
            Reject(() => box.TryEnqueueAutomatic(envelope));
            Reject(() => TelemetrySanitizer.ValidateAndSerialize(envelope with { SubmissionMode = "auto" }));
            library.Save(Card, "print(2)", 1);
            Reject(() => service.Confirm(preview));
            Reject(() => service.Export(preview, Path.Combine(work, "stale.json")));
            preview = service.Preview(Card.Id, 2);
            File.WriteAllText(Path.Combine(work, "Data", "tool-library", "scripts", Card.Id + ".txt"), "print(3)");
            Reject(() => service.Confirm(preview));
            Check(box.ListPending().Count == 0);
        });

        test("A4 private paths, credentials, binary data and sensitive metadata fail closed before confirmation", () =>
        {
            string work = Work("redaction");
            var library = new ToolLibrary(work);
            var service = new CommunityToolSubmission(work);
            int revision = 0;
            foreach (string script in new[] { @"open('D:\game\example')", "print('/home/name/file')",
                "password = 'private'", "token='secret'", "pic='data:image/png;base64,aGVsbG8='", "k='ghp_example'" })
            {
                var current = library.Save(Card, script, revision++);
                Reject(() => service.Preview(Card.Id, current.Revision));
            }
            library.Save(Card with { LastVerifiedNote = "C:/Games/sample" }, Script, revision);
            Reject(() => service.Preview(Card.Id, revision + 1));
            Check(new TelemetryOutbox(work).ListPending().Count == 0);
        });

        test("A4 oversized UTF-8 preview exports complete offline JSON, rejects replacement and never queues", () =>
        {
            string work = Work("offline");
            // JSON represents CR/LF as four characters. This stays below 32 Ki characters
            // but exceeds 32 KiB in UTF-8 because of the multibyte text.
            string script = string.Concat(Enumerable.Repeat("# 测试\r\n", 3500));
            new ToolLibrary(work).Save(Card, script, 0);
            var service = new CommunityToolSubmission(work);
            var preview = service.Preview(Card.Id, 1);
            Check(!preview.CanQueue && preview.SizeBytes > 32768 && preview.Json.Length < 32768);
            Reject(() => service.Confirm(preview));
            string path = Path.Combine(work, "offline.json");
            service.Export(preview, path);
            Reject(() => service.Export(preview, path));
            Reject(() => service.Export(preview, Path.Combine(work, "Data", "override.json")));
            Reject(() => service.Export(preview, Path.Combine(work, "unsafe.cmd")));
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            Check(doc.RootElement.GetProperty("payload").GetProperty("script").GetString() == script &&
                File.ReadAllText(path) == preview.Json && new TelemetryOutbox(work).ListPending().Count == 0);
        });

        test("A4 restart, startup, automatic and explicit batch never send code or include it in diagnostics", () =>
        {
            string work = Work("batches");
            var preview = Queue(work);
            var box = new TelemetryOutbox(work);
            var relay = new Relay();
            using var client = new TelemetryRelayClient(box, relay);
            var listed = box.ListPending().Single();
            Check(listed.Kind == CommunityToolSubmission.Kind && listed.ToolName == Card.Name && listed.ToolRevision == 1 &&
                !JsonSerializer.Serialize(listed).Contains("ToolName", StringComparison.Ordinal) &&
                box.ReadPendingJson(preview.EventId) == preview.Json && !box.HasDueAutomaticEvents());
            client.FlushStartupAsync(Settings, default, () => true).GetAwaiter().GetResult();
            client.FlushAsync(Settings).GetAwaiter().GetResult();
            client.FlushAsync(Settings, explicitRequest: true).GetAwaiter().GetResult();
            string bundle = Path.Combine(work, "diagnostics.json");
            Check(relay.Calls == 0 && box.ExportPendingBundle(bundle) == 0 &&
                !File.ReadAllText(bundle).Contains(preview.EventId, StringComparison.Ordinal));
            Check(box.DeletePending(preview.EventId, true) && box.ListPending().Count == 0);
        });

        test("A4 a legacy diagnostic and private script share the view but no disk queue or export", () =>
        {
            string work = Work("legacy");
            var preview = Queue(work);
            var box = new TelemetryOutbox(work);
            var report = TelemetrySanitizer.CreateUnknownEngine(
                new ScanResult { FilesVisited = 1, ExtensionCounts = new() { [".demo"] = 1 } });
            Check(box.Enqueue(report) && box.GetSummary().PendingCount == 2 && box.ListPending().Count == 2);
            string bundle = Path.Combine(work, "legacy.json");
            Check(box.ExportPendingBundle(bundle) == 1);
            string json = File.ReadAllText(bundle);
            Check(json.Contains(report.EventId, StringComparison.Ordinal) && !json.Contains(preview.EventId, StringComparison.Ordinal));
            string path = Directory.GetFiles(Path.Combine(work, "Data", "telemetry", "outbox"), "*.json").Single();
            Check(Path.GetFileNameWithoutExtension(path).EndsWith(report.EventId, StringComparison.Ordinal));
            Check(box.DeletePending(report.EventId) && box.GetSummary().PendingCount == 1);
            Check(box.ReadPendingJson(preview.EventId) == preview.Json && box.ClearPending(true) == 1);
        });

        test("A4 approved single delivery requires private capability, approved bytes and matching receipt", () =>
        {
            foreach (string mode in new[] { "old", "no-kv", "wrong-receipt", "accepted", "deduplicated" })
            {
                string work = Work("manual-" + mode);
                var preview = Queue(work);
                var box = new TelemetryOutbox(work);
                var relay = new Relay(mode);
                using var client = new TelemetryRelayClient(box, relay);
                var result = client.FlushEventAsync(Settings, preview.EventId).GetAwaiter().GetResult();
                bool sent = mode is "accepted" or "deduplicated";
                bool held = mode is "old" or "no-kv";
                Check(result.Sent == (sent ? 1 : 0) && box.ListPending().Count == (sent ? 0 : 1) &&
                    result.CapabilityDeferred == (held ? 1 : 0) &&
                    relay.Calls == (held ? 1 : 2) && relay.Json == (held ? null : preview.Json));
                if (sent) Check(box.GetSentReceipt(preview.EventId)?.Status == mode);
                else Check(box.ReadPendingJson(preview.EventId) == preview.Json);
            }
        });

        test("A4 tampering with a confirmed queue record invalidates the local approval seal", () =>
        {
            string work = Work("tamper");
            var preview = Queue(work);
            var box = new TelemetryOutbox(work);
            string path = Directory.GetFiles(Path.Combine(work, "Data", "community-tool-posts", "outbox"), "*.json").Single();
            File.WriteAllText(path, " " + preview.Json);
            var relay = new Relay();
            using var client = new TelemetryRelayClient(box, relay);
            var result = client.FlushEventAsync(Settings, preview.EventId).GetAwaiter().GetResult();
            Check(relay.Calls == 0 && result.Sent == 0 && box.ListPending().Count == 0);
        });

        if (Task057TelemetryRecipeAndTitleTests.FindNode() is { } node)
            test("A4 the local Worker accepts and deduplicates exact approved desktop bytes without GitHub", () =>
            {
                string work = Work("worker");
                var preview = Queue(work);
                var start = new ProcessStartInfo(node)
                {
                    WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, StandardInputEncoding = new UTF8Encoding(false)
                };
                start.ArgumentList.Add("--input-type=module");
                start.ArgumentList.Add("--eval");
                start.ArgumentList.Add("""
                    import assert from 'node:assert/strict';
                    import {readFileSync} from 'node:fs';
                    const source = readFileSync(process.argv[1]).toString('base64');
                    const {handleRequest} = await import('data:text/javascript;base64,' + source);
                    const kv = new Map(), bytes = readFileSync(0);
                    const env = {BLUEBOX_TELEMETRY_KV: {get: async k => kv.get(k), put: async (k,v) => kv.set(k,v)}};
                    const send = () => handleRequest(new Request('https://test.invalid/v1/events', {
                      method:'POST', headers:{'content-type':'application/json'}, body:bytes
                    }), env, {}, () => assert.fail('unexpected external request'));
                    const posted = JSON.parse(bytes);
                    const first = await (await send()).json();
                    assert.equal(first.status,'accepted');
                    assert.equal(first.eventId,posted.eventId);
                    assert.equal(first.review,'private');
                    assert.equal((await (await send()).json()).status,'deduplicated');
                    const stored = JSON.parse(kv.get('review:community-tool:v1:' + posted.fingerprintHash));
                    assert.deepEqual(stored.payload,posted.payload);
                    """);
                start.ArgumentList.Add(Path.Combine(Task057TelemetryRecipeAndTitleTests.RepositoryRoot(), "infra",
                    "telemetry-worker", "src", "index.js"));
                using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Node。");
                process.StandardInput.Write(new TelemetryOutbox(work).ReadPendingJson(preview.EventId));
                process.StandardInput.Close();
                if (!process.WaitForExit(20_000))
                {
                    process.Kill(entireProcessTree: true);
                    throw new TimeoutException("工具投稿模拟收件超时。");
                }
                Check(process.ExitCode == 0);
            });
    }

    private static CommunityToolPreview Queue(string work)
    {
        new ToolLibrary(work).Save(Card, Script, 0);
        var service = new CommunityToolSubmission(work);
        var preview = service.Preview(Card.Id, 1);
        Check(service.Confirm(preview) && !service.Confirm(service.Preview(Card.Id, 1)));
        return preview;
    }

    private sealed class Relay(string mode = "accepted") : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        internal string? Json { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            if (request.Method == HttpMethod.Get)
            {
                Check(request.RequestUri?.AbsolutePath == "/health" && request.Content == null);
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        kvConfigured = mode != "no-kv", privateToolReview = mode != "old", supportedKinds = new[] { "community-tool" }
                    }))
                };
            }
            Check(request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/v1/events");
            Json = await request.Content!.ReadAsStringAsync(token);
            return new(HttpStatusCode.Accepted)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    ok = true, status = mode == "deduplicated" ? mode : "accepted",
                    review = "private", eventId = mode == "wrong-receipt" ? "bad" : Hash[..32]
                }))
            };
        }
    }

    private static void Check(bool value)
    {
        if (!value) throw new InvalidDataException("Community tool assertion failed.");
    }

    private static void Reject(Action operation)
    {
        try { operation(); }
        catch (Exception error) when (error is InvalidDataException or IOException or ArgumentException) { return; }
        throw new InvalidDataException("Community tool operation should have failed.");
    }
}

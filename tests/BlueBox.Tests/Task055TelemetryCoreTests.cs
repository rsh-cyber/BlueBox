using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Tests;

internal static partial class Task055TelemetryCoreTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task055-telemetry");
        Directory.CreateDirectory(work);
        RunSettingsAndCoordinator(work, test);
        RunSanitizer(work, test);
        RunOutbox(work, test);
        RunRelay(work, test);
        RunCli(work, test);
    }

    private static void RunSettingsAndCoordinator(string work, Action<string, Action> test)
    {
        test("TASK-055 telemetry defaults are opt-in and leave no files or requests", () =>
        {
            string portable = Path.Combine(work, "disabled");
            var store = new UserSettingsStore(UserSettingsStore.GetDefaultPath(portable));
            var settings = store.Read();
            CheckCore(!settings.TelemetryEnabled && settings.TelemetryCollectUnknownEngines
                && settings.TelemetryCollectExtractFailures && settings.TelemetryEndpointUrl == ""
                && !settings.TelemetryPromptDismissed, "Telemetry settings changed the offline defaults.");
            using var handler = new CoreMockHandler();
            var coordinator = new TelemetryCoordinator(portable, handler: handler);
            try
            {
                CheckCore(!coordinator.TryCollectUnknownEngine(UnknownScan(".dat"))
                    && !coordinator.TryCollectExtractFailure(new TelemetryExtractFailure()),
                    "An automatic collector accepted an event while disabled.");
            }
            finally { coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            CheckCore(!Directory.Exists(portable) && handler.Calls == 0, "The disabled collectors wrote files or sent data.");
        });

        test("TASK-055 telemetry preferences persist atomically and keep legacy settings", () =>
        {
            string path = UserSettingsStore.GetDefaultPath(Path.Combine(work, "preferences"));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, """{"autoCompose":false,"recent":[],"futurePreference":{"enabled":true}}""");
            var settings = new UserSettingsStore(path);
            settings.UpdateTelemetryPreferences(enabled: true, collectUnknownEngines: false, collectExtractFailures: false,
                endpointUrl: "https://example.invalid/v1/events", promptDismissed: true);
            settings.SetOutputBase(Path.Combine(work, "output"));
            var merged = settings.Read();
            CheckCore(merged.TelemetryEnabled && !merged.TelemetryCollectUnknownEngines && !merged.TelemetryCollectExtractFailures
                && merged.TelemetryPromptDismissed && merged.TelemetryEndpointUrl == "https://example.invalid/v1/events"
                && !merged.AutoCompose && merged.ExtensionData?["futurePreference"].GetProperty("enabled").GetBoolean() == true,
                "A settings update lost telemetry or existing user preferences.");

            byte[] before = File.ReadAllBytes(path);
            foreach (string invalid in new[] { "http://example.invalid", "file:///report.json", "https://",
                "https://name:secret@example.invalid/v1/events", "https://example.invalid/events#fragment", " " })
            {
                try
                {
                    settings.UpdateTelemetryPreferences(endpointUrl: invalid);
                    throw new InvalidOperationException("Accepted an invalid telemetry URL.");
                }
                catch (ArgumentException) { }
            }
            CheckCore(before.SequenceEqual(File.ReadAllBytes(path)), "An invalid endpoint changed the settings file.");
            settings.UpdateTelemetryPreferences(endpointUrl: "");
            CheckCore(settings.Read().TelemetryEndpointUrl == "", "An empty value did not restore the default.");
        });

        test("TASK-055 automatic collection respects both category switches and fails closed on invalid settings", () =>
        {
            string portable = Path.Combine(work, "category-gate");
            string settingsPath = UserSettingsStore.GetDefaultPath(portable);
            var settings = new UserSettingsStore(settingsPath);
            settings.UpdateTelemetryPreferences(enabled: true, collectUnknownEngines: false, collectExtractFailures: false);
            using var handler = new CoreMockHandler();
            var coordinator = new TelemetryCoordinator(portable, handler: handler);
            try
            {
                CheckCore(!coordinator.TryCollectUnknownEngine(UnknownScan(".dat"))
                    && !coordinator.TryCollectExtractFailure(new TelemetryExtractFailure()), "A disabled category was collected.");
                File.WriteAllText(settingsPath, """{"telemetryEnabled":true,"telemetryEndpointUrl":"http://example.invalid/"}""");
                CheckCore(!coordinator.TryCollectUnknownEngine(UnknownScan(".dat")), "Invalid settings did not fail closed.");
                File.WriteAllText(settingsPath, "{");
                CheckCore(!coordinator.TryCollectUnknownEngine(UnknownScan(".dat")), "Malformed settings interrupted the scan.");
            }
            finally { coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            CheckCore(!Directory.Exists(Path.Combine(portable, "Data", "telemetry")) && handler.Calls == 0,
                "Disabled categories or invalid settings produced side effects.");
        });

        test("TASK-055 coordinator enqueues before background delivery and filters resolved scans", () =>
        {
            string portable = Path.Combine(work, "automatic");
            var settings = new UserSettingsStore(UserSettingsStore.GetDefaultPath(portable));
            settings.UpdateTelemetryPreferences(enabled: true, endpointUrl: "https://example.invalid/v1/events");
            using var handler = new CoreMockHandler(waitForRelease: true);
            var coordinator = new TelemetryCoordinator(portable, handler: handler);
            var outbox = new TelemetryOutbox(portable);
            try
            {
                var resolved = UnknownScan(".dat");
                resolved.Candidates.Add(new GameCandidate { EngineId = "xp3", CanExtract = true });
                CheckCore(!coordinator.TryCollectUnknownEngine(resolved), "A working official route was reported as unknown.");
                var installer = UnknownScan(".dat");
                installer.FolderKind = "installer";
                CheckCore(!coordinator.TryCollectUnknownEngine(installer), "A recognized installer was reported as unknown.");
                CheckCore(coordinator.TryCollectUnknownEngine(UnknownScan(".dat")), "The opt-in event was not enqueued.");
                CheckCore(handler.Requested.Task.Wait(TimeSpan.FromSeconds(5)) && handler.Calls == 1
                    && outbox.GetSummary().PendingCount == 1, "Automatic send did not run in the background against the Mock.");
                CheckCore(!coordinator.TryCollectUnknownEngine(UnknownScan(".dat")), "Automatic deduplication was bypassed.");
                handler.Release.TrySetResult(true);
                CheckCore(SpinWait.SpinUntil(() => outbox.GetSummary().SentCount == 1, TimeSpan.FromSeconds(5))
                    && outbox.GetSummary().PendingCount == 0, "The background acknowledgement was not recorded.");
            }
            finally
            {
                handler.Release.TrySetResult(true);
                coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });

        test("TASK-055 coordinator rechecks withdrawal between background deliveries", () =>
        {
            string portable = Path.Combine(work, "withdrawal");
            var settings = new UserSettingsStore(UserSettingsStore.GetDefaultPath(portable));
            settings.UpdateTelemetryPreferences(enabled: true, endpointUrl: "https://example.invalid/v1/events");
            using var handler = new CoreMockHandler(waitForRelease: true);
            var coordinator = new TelemetryCoordinator(portable, handler: handler);
            var outbox = new TelemetryOutbox(portable);
            try
            {
                CheckCore(coordinator.TryCollectUnknownEngine(UnknownScan(".dat"))
                    && handler.Requested.Task.Wait(TimeSpan.FromSeconds(5)), "The first request did not reach the Mock.");
                CheckCore(coordinator.TryCollectUnknownEngine(UnknownScan(".arc")), "A second technical fingerprint was not queued.");
                settings.UpdateTelemetryPreferences(enabled: false);
                handler.Release.TrySetResult(true);
                coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                CheckCore(handler.Calls == 1 && outbox.GetSummary().PendingCount == 1,
                    "A queued event was sent after the user withdrew consent.");
            }
            finally
            {
                handler.Release.TrySetResult(true);
                coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });

        test("TASK-055 deduplicated automatic collection still drains due events after reopening", () =>
        {
            string portable = Path.Combine(work, "resume");
            new UserSettingsStore(UserSettingsStore.GetDefaultPath(portable)).UpdateTelemetryPreferences(enabled: true,
                endpointUrl: "https://example.invalid/v1/events");
            var scan = UnknownScan(".dat");
            var outbox = new TelemetryOutbox(portable);
            CheckCore(outbox.Enqueue(TelemetrySanitizer.CreateUnknownEngine(scan)), "Could not stage the pending event.");
            using var handler = new CoreMockHandler();
            var coordinator = new TelemetryCoordinator(portable, handler: handler);
            try
            {
                CheckCore(!coordinator.TryCollectUnknownEngine(scan), "Reopening lost the deduplication window.");
                coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                CheckCore(handler.Calls == 1 && outbox.GetSummary().SentCount == 1, "The existing due event was left behind.");
            }
            finally { coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        });

        test("TASK-055 scoped scan telemetry never reintroduces an excluded file", () =>
        {
            string folder = Path.Combine(work, "scoped-source");
            Directory.CreateDirectory(folder);
            byte[] contents = new byte[512];
            for (int i = 0; i < contents.Length; i += 4) contents[i] = (byte)(1 + i / 4);
            string visible = Path.Combine(folder, "candidate.dat");
            string excluded = Path.Combine(folder, "excluded-private.arc");
            File.WriteAllBytes(visible, contents);
            File.WriteAllBytes(excluded, contents);
            var scan = new GameScanner(null, [excluded], Path.Combine(work, "scoped-portable")).Scan(folder);
            CheckCore(scan.FilesVisited == 1 && !scan.ExtensionCounts.ContainsKey(".arc"), "The scanner did not apply its exclusion.");
            var samples = TelemetrySanitizer.CreateUnknownEngine(scan).Payload.GetProperty("magicSamples").EnumerateArray().ToArray();
            CheckCore(samples.Any(sample => sample.GetProperty("extension").GetString() == ".dat")
                && samples.All(sample => sample.GetProperty("extension").GetString() != ".arc"),
                "Telemetry sampled an excluded file or dropped the allowed clue.");
        });
    }

    private static void RunCli(string work, Action<string, Action> test)
    {
        test("TASK-055 CLI telemetry status and empty flush are quiet and offline", () =>
        {
            string portable = Path.Combine(work, "cli-offline");
            var status = TelemetryCliCall(portable, "status");
            Task029CliTests.Expect(status, 0, "telemetry status");
            CheckCore(status.Stderr.Length == 0 && !status.Data.GetProperty("enabled").GetBoolean()
                && status.Data.GetProperty("pendingCount").GetInt32() == 0
                && status.Data.GetProperty("sentCount").GetInt64() == 0
                && status.Data.GetProperty("endpointUrl").GetString() ==
                    "https://telemetry.keetlebluebox.com/v1/events",
                "Status was not a quiet, read-only default.");
            var flush = TelemetryCliCall(portable, "flush");
            Task029CliTests.Expect(flush, 0, "telemetry flush");
            CheckCore(flush.Data.GetProperty("sent").GetInt32() == 0 && !Directory.Exists(portable),
                "Empty flush wrote files or claimed to have sent data.");
            string settingsPath = UserSettingsStore.GetDefaultPath(Path.Combine(work, "cli-settings"));
            new UserSettingsStore(settingsPath).UpdateTelemetryPreferences(enabled: true,
                endpointUrl: "https://example.invalid/relay");
            var custom = Task029CliTests.Invoke("telemetry", "status", "--quiet", "--settings-path", settingsPath);
            Task029CliTests.Expect(custom, 0, "telemetry status");
            CheckCore(custom.Data.GetProperty("enabled").GetBoolean() && custom.Data.GetProperty("hasCustomEndpoint").GetBoolean()
                && custom.Data.GetProperty("endpointUrl").GetString() == "https://example.invalid/relay",
                "Status ignored the explicit portable settings.");
        });

        test("TASK-055 CLI telemetry lists, previews, exports and clears only the local outbox", () =>
        {
            string portable = Path.Combine(work, "cli-outbox");
            var outbox = new TelemetryOutbox(portable);
            var envelope = TelemetrySanitizer.CreateUnknownEngine(UnknownScan(".dat"));
            CheckCore(outbox.Enqueue(envelope), "CLI fixture could not enqueue the event.");
            var list = TelemetryCliCall(portable, "list");
            Task029CliTests.Expect(list, 0, "telemetry list");
            CheckCore(list.Data.GetProperty("events").EnumerateArray().Single().GetProperty("eventId").GetString() == envelope.EventId,
                "CLI list did not return the pending metadata.");
            var show = TelemetryCliCall(portable, "show", envelope.EventId);
            Task029CliTests.Expect(show, 0, "telemetry show");
            using var pending = JsonDocument.Parse(outbox.ReadPendingJson(envelope.EventId)!);
            CheckCore(JsonElement.DeepEquals(show.Data, pending.RootElement), "CLI preview differs from the sanitized archive.");
            string output = Path.Combine(work, "cli-export.json");
            Task029CliTests.Expect(TelemetryCliCall(portable, "export", output, "--output-json", output), 1, "telemetry export");
            CheckCore(!File.Exists(output), "Overlapping export and stdout report changed the destination.");
            string foreignQueue = Path.Combine(portable, "Data", "telemetry", "state.json");
            Task029CliTests.Expect(TelemetryCliCall(portable, "status", "--output-json", foreignQueue), 1, "telemetry status");
            string report = Path.Combine(work, "cli-export-report.json");
            var export = TelemetryCliCall(portable, "export", output, "--output-json", report);
            Task029CliTests.Expect(export, 0, "telemetry export");
            using var exported = JsonDocument.Parse(File.ReadAllBytes(output));
            CheckCore(JsonElement.DeepEquals(exported.RootElement.GetProperty("events").EnumerateArray().Single(), pending.RootElement)
                && File.ReadAllBytes(report).SequenceEqual(export.Stdout),
                "Export did not write the previewed envelope or honor the stdout report.");
            Task029CliTests.Expect(TelemetryCliCall(portable, "clear"), 0, "telemetry clear");
            CheckCore(outbox.GetSummary().PendingCount == 0 && !File.Exists(UserSettingsStore.GetDefaultPath(portable)),
                "Clear changed settings or left pending events behind.");
            Task029CliTests.Expect(TelemetryCliCall(portable, "show", envelope.EventId), 1, "telemetry show");
        });

        test("TASK-055 CLI flush reports invalid settings and damaged state using the standard error envelope", () =>
        {
            string portable = Path.Combine(work, "cli-flush-error");
            string settings = UserSettingsStore.GetDefaultPath(portable);
            Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
            File.WriteAllText(settings, """{"telemetryEndpointUrl":"http://example.invalid/"}""");
            Task029CliTests.Expect(TelemetryCliCall(portable, "flush"), 1, "telemetry flush");
            string state = Path.Combine(portable, "Data", "telemetry", "state.json");
            CheckCore(!Directory.Exists(Path.GetDirectoryName(state)), "Invalid URL created a queue.");
            File.Delete(settings);
            Directory.CreateDirectory(Path.GetDirectoryName(state)!);
            File.WriteAllText(state, "{");
            var broken = TelemetryCliCall(portable, "flush");
            Task029CliTests.Expect(broken, 3, "telemetry flush");
            CheckCore(broken.Stderr.Length == 0 && File.ReadAllText(state) == "{", "Flush changed damaged state or ignored quiet.");
        });
    }

    private static Task029CliTests.Invocation TelemetryCliCall(string portable, params string[] args) =>
        Task029CliTests.Invoke(["telemetry", .. args, "--portable-root", portable, "--quiet"]);

    private static ScanResult UnknownScan(string extension) => new() { FilesVisited = 1, ExtensionCounts = new() { [extension] = 1 } };

    private static void CheckCore(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private sealed class CoreMockHandler(bool waitForRelease = false) : HttpMessageHandler
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);
        internal TaskCompletionSource<bool> Requested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            Requested.TrySetResult(true);
            if (waitForRelease) await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new(HttpStatusCode.Accepted)
            {
                Content = new StringContent("""{"ok":true,"status":"created","issueNumber":44,"count":1}""",
                    Encoding.UTF8, "application/json")
            };
        }
    }
}

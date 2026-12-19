using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using BlueBox.Core;

namespace BlueBox.Tests;

internal static partial class Task055TelemetryCoreTests
{
    private static void RunOutbox(string root, Action<string, Action> test)
    {
        test("TASK-055 absent outbox management leaves no telemetry files", () =>
        {
            var fixture = new OutboxFixture(root, "outbox-absent");
            OutboxRequire(fixture.Box.GetSummary().PendingCount == 0 && fixture.Box.ListPending().Count == 0 &&
                fixture.Box.ClearPending() == 0 && !Directory.Exists(fixture.TelemetryRoot),
                "Read-only management or clearing an empty box created telemetry storage.");
        });

        test("TASK-055 outbox caps the queue, evicting oldest first even in one millisecond", () =>
        {
            var fixture = new OutboxFixture(root, "outbox-cap");
            for (int i = 1; i <= 101; i++)
                OutboxRequire(fixture.Box.Enqueue(fixture.Event(102 - i, i)), "Unique event was not admitted.");
            var listed = fixture.Reopen().ListPending();
            OutboxRequire(listed.Count == 100 && listed[0].EventId == OutboxId(100) &&
                listed[^1].EventId == OutboxId(1) &&
                Directory.GetFiles(fixture.QueueRoot, "*.json").Length == 100, "Queue cap or oldest-first order was lost.");
        });

        test("TASK-055 outbox expiry and version-scoped automatic deduplication survive reopening", () =>
        {
            var fixture = new OutboxFixture(root, "outbox-expiry");
            OutboxRequire(fixture.Box.Enqueue(fixture.Event(1, 1)), "First event was rejected.");
            var reopened = fixture.Reopen();
            OutboxRequire(!reopened.Enqueue(fixture.Event(2, 1)) &&
                reopened.Enqueue(fixture.Event(3, 1) with { AppVersion = "1.0.1" }) &&
                reopened.Enqueue(fixture.Event(4, 1) with { UserNote = "Manual feedback" }), "Deduplication suppressed an allowed event.");
            fixture.Clock.Now += TimeSpan.FromDays(7);
            OutboxRequire(reopened.Enqueue(fixture.Event(5, 1)), "Deduplication continued after seven days.");
            fixture.Clock.Now += TimeSpan.FromDays(24);
            OutboxRequire(reopened.ListPending().Single().EventId == OutboxId(5) &&
                Directory.GetFiles(fixture.QueueRoot, "*.json").Length == 1, "Expired events were not removed.");
        });

        test("TASK-055 a full outbox preserves active delivery and evicts the oldest waiting event", () =>
        {
            var fixture = new OutboxFixture(root, "outbox-cap-lease");
            for (int i = 1; i <= 100; i++)
                OutboxRequire(fixture.Box.Enqueue(fixture.Event(i, i)), "Could not fill the outbox.");
            var lease = fixture.Box.TryLease(OutboxId(1)) ?? throw new InvalidOperationException("Missing active delivery.");
            var producer = fixture.Reopen();
            OutboxRequire(producer.Enqueue(fixture.Event(101, 101)), "The new event was rejected despite a waiting event.");
            var events = producer.ListPending();
            OutboxRequire(events.Count == 100 && events[0].EventId == OutboxId(1) && events[1].EventId == OutboxId(3),
                "Eviction removed the active delivery instead of the oldest waiting event.");
            OutboxRequire(fixture.Box.Complete(lease, TelemetryDeliveryOutcome.Sent, "created", issueNumber: 3) &&
                producer.GetSummary() is { SentCount: 1, PendingCount: 99 }, "Lost the acknowledged delivery.");
        });

        test("TASK-055 outbox provides preview, write-once offline export, delete and clear", () =>
        {
            var fixture = new OutboxFixture(root, "outbox-manage");
            fixture.Box.Enqueue(fixture.Event(1, 1));
            fixture.Box.Enqueue(fixture.Event(2, 2));
            using var preview = JsonDocument.Parse(fixture.Box.ReadPendingJson(OutboxId(1))!);
            OutboxRequire(preview.RootElement.GetProperty("eventId").GetString() == OutboxId(1) &&
                fixture.Box.ReadPendingJson("../state.json") == null, "Preview returned the wrong event or accepted a traversal.");
            string destination = Path.Combine(fixture.Root, "bundle.json");
            OutboxRequire(fixture.Box.ExportPendingBundle(destination) == 2, "Bundle returned the wrong event count.");
            using var bundle = JsonDocument.Parse(File.ReadAllBytes(destination));
            OutboxRequire(bundle.RootElement.GetProperty("events").GetArrayLength() == 2, "Bundle is missing events.");
            try
            {
                fixture.Box.ExportPendingBundle(destination);
                throw new InvalidOperationException("Existing export was overwritten.");
            }
            catch (IOException) { }
            OutboxRequire(fixture.Box.DeletePending(OutboxId(1)) && !fixture.Box.DeletePending(OutboxId(1)) &&
                fixture.Box.ClearPending() == 1 && fixture.Box.GetSummary().PendingCount == 0, "Delete or clear lost track of pending items.");
        });

        test("TASK-055 locally tampered event cannot be previewed, exported or made available for delivery", () =>
        {
            var fixture = new OutboxFixture(root, "outbox-tamper");
            fixture.Box.Enqueue(fixture.Event(1, 1));
            string path = Directory.GetFiles(fixture.QueueRoot, "*.json").Single();
            var document = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            document["sourcePackagePath"] = "C:/private/secret.bin";
            string json = document.ToJsonString();
            File.WriteAllText(path, json);
            OutboxRequire(fixture.Box.ReadPendingJson(OutboxId(1)) == null, "Preview exposed tampered data.");
            File.WriteAllText(path, json);
            OutboxRequire(fixture.Box.TryLease(OutboxId(1)) == null, "Tampered data was available for sending.");
            File.WriteAllText(path, json);
            OutboxRequire(fixture.Box.ExportPendingBundle(Path.Combine(fixture.Root, "sanitized.json")) == 0,
                "Bundle included a tampered event.");
        });

        test("TASK-055 durable outbox leases expire and old tokens cannot complete or revive cleared events", () =>
        {
            var fixture = new OutboxFixture(root, "outbox-lease");
            fixture.Box.Enqueue(fixture.Event(1, 1));
            var first = fixture.Box.TryLease(OutboxId(1)) ?? throw new InvalidOperationException("Missing initial lease.");
            var reopened = fixture.Reopen();
            OutboxRequire(reopened.TryLease(first.EventId) == null, "Another owner claimed a live lease.");
            fixture.Clock.Now += TimeSpan.FromMinutes(3);
            var second = reopened.TryLease(first.EventId) ?? throw new InvalidOperationException("Expired lease blocked delivery.");
            OutboxRequire(!fixture.Box.Complete(first, TelemetryDeliveryOutcome.Sent, "created"), "An expired owner completed a replacement lease.");
            OutboxRequire(reopened.ClearPending() == 1 && fixture.Box.Enqueue(fixture.Event(1, 2)) &&
                !reopened.Complete(second, TelemetryDeliveryOutcome.Sent, "created") &&
                fixture.Box.GetSummary().PendingCount == 1 && fixture.Box.GetSummary().SentCount == 0,
                "An in-flight delivery completed a cleared or replaced event.");
        });

        test("TASK-055 acknowledged delivery cannot be recounted after deferred file removal", () =>
        {
            var fixture = new OutboxFixture(root, "outbox-ack");
            fixture.Box.Enqueue(fixture.Event(1, 1));
            var lease = fixture.Box.TryLease(OutboxId(1)) ?? throw new InvalidOperationException("Missing delivery lease.");
            string path = Directory.GetFiles(fixture.QueueRoot, "*.json").Single();
            using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                OutboxRequire(fixture.Box.Complete(lease, TelemetryDeliveryOutcome.Sent, "aggregated", issueNumber: 5),
                    "Acknowledgement did not persist when the queued file was held open.");
                var summary = fixture.Reopen().GetSummary();
                OutboxRequire(summary.SentCount == 1 && summary.LastIssueNumber == 5 && summary.PendingCount == 0,
                    "A durable receipt failed to hide the acknowledged file or preserve its summary.");
            }
            var reopened = fixture.Reopen();
            OutboxRequire(!reopened.Complete(lease, TelemetryDeliveryOutcome.Sent, "aggregated", issueNumber: 5) &&
                !reopened.Enqueue(fixture.Event(2, 1)) && reopened.GetSummary().SentCount == 1 &&
                !File.Exists(path), "Recovery replayed the receipt or forgot the sent fingerprint.");
        });
    }

    private static string OutboxId(int value) => value.ToString("x32", CultureInfo.InvariantCulture);

    private static void OutboxRequire(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class OutboxTestClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class OutboxFixture
    {
        internal OutboxFixture(string parent, string name)
        {
            Root = Path.Combine(parent, name);
            Box = Reopen();
        }

        internal string Root { get; }
        internal string TelemetryRoot => Path.Combine(Root, "Data", "telemetry");
        internal string QueueRoot => Path.Combine(TelemetryRoot, "outbox");
        internal OutboxTestClock Clock { get; } = new();
        internal TelemetryOutbox Box { get; }

        internal TelemetryOutbox Reopen() => new(Root, Clock);

        internal TelemetryEventEnvelope Event(int id, int fingerprint) => new(1, OutboxId(id), "unknown-engine", "1.0.0",
            "Windows 10.0.22631", Clock.Now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            fingerprint.ToString("x64", CultureInfo.InvariantCulture),
            JsonSerializer.SerializeToElement(new
            {
                extensionCounts = new Dictionary<string, int> { [".dat"] = 1 },
                magicSamples = Array.Empty<object>(),
                runtimeHints = Array.Empty<string>(),
                readerTrials = Array.Empty<object>(),
                filesVisited = 1,
                packageCount = 1,
                hasPeOverlay = false
            }), null);
    }
}

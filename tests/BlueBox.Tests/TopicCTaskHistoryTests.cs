using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using BlueBox.Core;

internal static partial class TopicCDesktopTests
{
    private static JsonElement[] ReadHistory(string work, params string[] excluded)
    {
        string path = Path.Combine(work, "Data", CoTaskHistory.FileName);
        string data = File.ReadAllText(path);
        Check(!Regex.IsMatch(data, @"(?i)pairing|token|pipename|secret|bluebox-co-|[0-9a-f]{32}|[a-z]:\\") &&
            !excluded.Any(value => data.Contains(value, StringComparison.OrdinalIgnoreCase)),
            "Private data appeared in task history.");
        return File.ReadLines(path).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
    }

    private static string Field(JsonElement row, string name) => row.GetProperty(name).GetString()!;
    private static string EventName(JsonElement row) => Field(row, "event");

    private static void VerifyPublicationHistory(string work, bool register, params string[] excluded)
    {
        var rows = ReadHistory(work, excluded);
        Check(rows.Select(r => Field(r, "taskKey")).Distinct().Count() == 1 &&
            EventName(rows[0]) == "created" && Field(rows[1], "mode") == "commit-ready" &&
            rows[1].GetProperty("registerOnSuccess").GetBoolean() == register &&
            rows.Any(r => EventName(r) == "checkpoint" && Field(r, "outcome") == "success") == register &&
            Field(rows.Single(r => EventName(r) == "publication"), "outcome") == "success" &&
            Field(rows.Single(r => EventName(r) == "registration"), "outcome") == (register ? "success" : "not-requested") &&
            EventName(rows[^1]) == "project-opened" && rows.Count(r => EventName(r) == "project-opened") == 1 &&
            Field(rows[^1], "projectKey") == Field(rows.Single(r => EventName(r) == "publication"), "projectKey"),
            "Task creation, consent, checkpoint, publication, registration or actual open was misreported.");
    }

    private static void VerifyCleanupHistory(string work, params string[] excluded)
    {
        var rows = ReadHistory(work, excluded);
        var clean = rows.Single(r => EventName(r) == "stage-cleared");
        Check(Field(rows.Single(r => EventName(r) == "authorization"), "mode") == "simulation-only" &&
            // Allocation excludes inline NTFS data and is not the sum of logical file sizes.
            clean.GetProperty("fileCount").GetInt64() == 2 && clean.GetProperty("releasedBytes").GetInt64() >= (1 << 20),
            "Simulation mode or released byte total not recorded.");
    }

    private static void VerifyBudgetHistory(string work, long expected)
    {
        var grants = ReadHistory(work).Where(row => EventName(row) == "authorization").ToArray();
        Check(grants.Length == 1 && Field(grants[0], "outcome") == "success" &&
            grants[0].GetProperty("budgetBytes").GetInt64() == expected,
            $"Expected one authorization for {expected >> 30} GiB, found {grants.Length} events.");
    }

    internal static void CheckHistory(string root)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "history-098-" + Guid.NewGuid().ToString("N"))).FullName;
        string settings = UserSettingsStore.GetDefaultPath(work);
        var store = new UserSettingsStore(settings);
        var project = new ProjectSession { Root = Path.Combine(work, "project") };
        var registered = store.Register(project).Recent.Single();
        Check(registered.RegisteredUtc != default && registered.LastOpenedUtc == default &&
            registered.RecordTime.Contains("尚未打开") && !File.ReadAllText(settings).Contains("lastOpenedUtc"),
            "Registration wrote an opening timestamp.");
        var opened = store.RecordOpened(project, true).Recent.Single();
        var updated = store.Register(project).Recent.Single();
        Check(opened.LastOpenedUtc >= registered.RegisteredUtc && opened.RegisteredUtc == registered.RegisteredUtc &&
            updated.LastOpenedUtc == opened.LastOpenedUtc, "Repeat registration lost the actual opening time.");
        var old = DateTime.UtcNow.AddYears(-1);
        DataJson.Save(settings, new { recent = new[] { new { root = project.Root, lastOpenedUtc = old } } });
        Check(store.Read().Recent.Single().RegisteredUtc == default && store.Register(project).Recent.Single().LastOpenedUtc == old,
            "A legacy opening timestamp was lost or misused.");
        project.Document.ProjectId = Guid.NewGuid().ToString("N");
        Check(store.Register(project).Recent.Single().LastOpenedUtc == default,
            "New identity at a reused root inherited an unrelated open.");

        string marker = Guid.NewGuid().ToString("N");
        var history = new CoTaskHistory(work, Path.Combine(work, marker));
        history.Created();
        history.Authorization(false, false, CoWritePolicy.StageOnly, false, new(TimeSpan.FromMinutes(2), 1, 1024, 1, 1));
        history.Checkpoint(false);
        history.Result(new(marker, marker, 0, 0, 0, marker, true, false) { FailedStage = "register", ErrorCategory = marker }, true);
        history.Result(new("completed", marker, 0, 0, 0, null, true, true), true, registrationOnly: true);
        var initial = ReadHistory(work, marker);
        Check(Field(initial[1], "outcome") == "denied" && Field(initial[2], "outcome") == "failed" &&
            initial.Count(x => EventName(x) == "publication") == 1 &&
            initial.Where(x => EventName(x) == "registration").Select(x => Field(x, "outcome")).SequenceEqual(["failed", "success"]),
            "Denial, failed checkpoint or registration retry not recorded correctly.");
        for (int i = 0; i < 205; i++) history.Cleared(i, i * 1024L);
        var recent = ReadHistory(work, marker);
        Check(recent.Length == 200 && recent.Select(x => x.GetProperty("fileCount").GetInt32()).SequenceEqual(Enumerable.Range(5, 200)),
            "Task history retention was not bounded to the latest 200 records.");

        // Keep this retention fixture independent of the order and outcomes of the WPF cards.
        // Those tests check their own actual grants, publication and cleanup at the event source.
        var budgets = new[] { 16, 32, 64 };
        foreach (int tier in budgets)
        {
            string area = Directory.CreateDirectory(Path.Combine(work, "budget-" + tier)).FullName;
            var approval = new CoTaskHistory(area, Path.Combine(area, marker));
            approval.Created();
            approval.Authorization(true, true, CoWritePolicy.CreateProject, true,
                new(TimeSpan.FromMinutes(30), 20, (long)tier << 30, 1000, 1));
            VerifyBudgetHistory(area, (long)tier << 30);
        }
        string lifecycle = Directory.CreateDirectory(Path.Combine(work, "lifecycle")).FullName;
        var events = new CoTaskHistory(lifecycle, Path.Combine(lifecycle, marker));
        events.Created();
        events.Authorization(true, true, CoWritePolicy.CreateProject, true,
            new(TimeSpan.FromMinutes(30), 20, 16L << 30, 1000, 1));
        events.Checkpoint(true);
        events.Result(new("completed", marker, 0, 0, 0, null, true, true), true);
        events.Opened(marker);
        VerifyPublicationHistory(lifecycle, true, marker);
        var published = ReadHistory(lifecycle, marker);
        // Read the real final retention entry written above, never a sibling test's stage.
        var cleared = recent[^1];
        DataJson.Save(Path.Combine(root, "task098-history.json"), new
        {
            registeredWithoutOpen = registered.LastOpenedUtc == default,
            realOpenRecorded = opened.LastOpenedUtc != default, preservedOnRegister = updated.LastOpenedUtc == opened.LastOpenedUtc,
            evidence = "isolated-history-fixture", retained = recent.Length, approvedGiB = budgets,
            publicationEvents = published.Select(EventName).ToArray(),
            clearedFiles = cleared.GetProperty("fileCount").GetInt64(), releasedBytes = cleared.GetProperty("releasedBytes").GetInt64(),
            credentialHits = 0, registrationRetryPublications = initial.Count(x => EventName(x) == "publication")
        });
    }
}

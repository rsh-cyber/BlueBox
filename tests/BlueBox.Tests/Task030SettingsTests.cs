using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task030SettingsTests
{
    private const int WorkerCount = 6;
    private const int RecordsPerWorker = 8;

    public static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task030-settings", Guid.NewGuid().ToString("N"));

        if (OperatingSystem.IsWindows())
        {
            test("TASK-088 settings retry a transient replacement lock without losing preferences", () =>
            {
                string file = SettingsPath(work, "short-lock");
                var store = new UserSettingsStore(file);
                store.SetAutoCompose(true);
                using var held = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                var release = new Thread(() => { Thread.Sleep(450); held.Dispose(); });
                release.Start();
                try { store.SetAutoCompose(false); }
                finally { release.Join(); }
                Check(!store.Read().AutoCompose, "The pending settings change was not applied.");
            });

            foreach (bool exclusive in new[] { false, true })
                test("TASK-088 busy settings preserve bytes on " + (exclusive ? "read" : "replace"), () =>
                {
                    string file = SettingsPath(work, exclusive ? "exclusive" : "deny-replacement");
                    var store = new UserSettingsStore(file);
                    store.SetAutoCompose(true);
                    var original = File.ReadAllBytes(file);
                    using (File.Open(file, FileMode.Open, FileAccess.Read, exclusive ? FileShare.None : FileShare.Read))
                    {
                        var watch = Stopwatch.StartNew();
                        try { store.SetAutoCompose(false); throw new InvalidOperationException("Unexpected settings change."); }
                        catch (IOException ex)
                        {
                            Check(ex.InnerException != null && ex.Message.Contains(file) && ex.Message.Contains("占用") &&
                                ex.Message.Contains(exclusive ? "读取" : "写入") && ex.Message.Contains("稍后重试"),
                                "Missing actionable lock diagnostic.");
                            Check(watch.ElapsedMilliseconds is >= 1500 and <= 2500, $"Retry time {watch.ElapsedMilliseconds} ms.");
                        }
                    }
                    Check(original.SequenceEqual(File.ReadAllBytes(file)) && store.Read().AutoCompose, "Settings changed under lock.");
                });

            test("TASK-088 read-only settings fail promptly without retry or replacement", () =>
            {
                string file = SettingsPath(work, "read-only");
                var store = new UserSettingsStore(file);
                store.SetAutoCompose(true);
                var original = File.ReadAllBytes(file);
                var attrs = File.GetAttributes(file);
                try
                {
                    File.SetAttributes(file, attrs | FileAttributes.ReadOnly);
                    var watch = Stopwatch.StartNew();
                    try { store.SetAutoCompose(false); throw new InvalidOperationException("Replaced read-only file."); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        Check(watch.ElapsedMilliseconds < 1000 && !error.Message.Contains("占用"), "Retried read-only settings.");
                    }
                }
                finally { File.SetAttributes(file, attrs); }
                Check(original.SequenceEqual(File.ReadAllBytes(file)), "Read-only bytes changed.");
            });
        }

        test("TASK-030 Desktop output preference preserves externally registered projects and current preferences", () =>
        {
            string settings = SettingsPath(work, "output-preference");
            string previous = Path.Combine(work, "previous-output");
            WriteHistory(settings, previous, true, "existing");

            WithWindow(settings, window =>
            {
                WriteHistory(settings, previous, false, "new registration", "existing");
                string next = Path.Combine(work, "selected-output");
                Directory.CreateDirectory(next);
                window.SetOutputFolder(next);

                using var saved = ReadJson(settings);
                Check(saved.RootElement.GetProperty("outputBase").GetString() == next, "The selected output path was not saved.");
                Check(!saved.RootElement.GetProperty("autoCompose").GetBoolean(), "Desktop restored a stale auto-compose preference.");
                Check(Titles(saved).SequenceEqual(new[] { "new registration", "existing" }), "Desktop dropped a project added after the window opened.");
                Check(saved.RootElement.GetProperty("futurePreference").GetProperty("keep").GetBoolean(), "Desktop erased an unrecognized setting.");
            });
        });

        test("TASK-030 Desktop deletion keeps settings changes from another writer", () =>
        {
            string settings = SettingsPath(work, "remove-record");
            WriteHistory(settings, work, true, "remove", "keep");

            WithWindow(settings, window =>
            {
                string output = Path.Combine(work, "external-output");
                WriteHistory(settings, output, false, "new registration", "remove", "keep");
                Check(window.RemoveRecentRecord(RecordRoot(settings, "remove")), "The recent record was not removed.");

                using var saved = ReadJson(settings);
                Check(Titles(saved).SequenceEqual(new[] { "new registration", "keep" }), "Desktop deletion dropped an unrelated project.");
                Check(saved.RootElement.GetProperty("outputBase").GetString() == output &&
                    !saved.RootElement.GetProperty("autoCompose").GetBoolean(), "Desktop deletion restored stale preferences.");
            });
        });

        test("TASK-030 Desktop starts with defaults and retains invalid settings bytes when saving", () =>
        {
            string settings = SettingsPath(work, "malformed");
            Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
            File.WriteAllText(settings, """{"outputBase":null,"autoCompose":false,"recent":[null]}""");
            byte[] before = File.ReadAllBytes(settings);

            WithWindow(settings, window =>
            {
                var cards = (ItemsControl)window.FindName("RecentItems");
                var autoCompose = (CheckBox)window.FindName("AutoComposeBox");
                Check(cards.Items.Count == 0 && autoCompose.IsChecked == true, "Desktop did not recover with default settings.");
                window.SetOutputFolder(work);
            });

            Check(File.ReadAllBytes(settings).SequenceEqual(before), "An invalid existing settings file was overwritten.");
        });

        test("TASK-030 registration normalizes project roots and preserves settings fields", () =>
        {
            string settings = SettingsPath(work, "normalized-registration");
            string projectRoot = RecordRoot(settings, "project");
            string other = RecordRoot(settings, "project-extra");
            DataJson.Save(settings, new
            {
                outputBase = work,
                autoCompose = false,
                recent = new[]
                {
                    new { root = other, title = "keep", futureRecord = new { note = "another project" } },
                    new { root = projectRoot.ToUpperInvariant() + Path.DirectorySeparatorChar, title = "old alias", futureRecord = new { note = "current project" } },
                    new { root = Path.Combine(projectRoot, "."), title = "second alias", futureRecord = new { note = "duplicate" } }
                },
                futurePreference = new { number = 7 }
            });

            new UserSettingsStore(settings).Register(Project(projectRoot, "updated project"));

            using var saved = ReadJson(settings);
            JsonElement body = saved.RootElement;
            JsonElement records = body.GetProperty("recent");
            Check(Titles(saved).SequenceEqual(new[] { "updated project", "keep" }), "Registration did not remove the aliases and move the updated project first.");
            Check(records[0].GetProperty("root").GetString() == projectRoot &&
                records[0].GetProperty("engine").GetString() == "fixture engine", "The project root or current metadata was not saved.");
            Check(records[0].GetProperty("futureRecord").GetProperty("note").GetString() == "current project" &&
                records[1].GetProperty("futureRecord").GetProperty("note").GetString() == "another project", "Registration erased unrecognized recent record fields.");
            Check(body.GetProperty("outputBase").GetString() == work && !body.GetProperty("autoCompose").GetBoolean() &&
                body.GetProperty("futurePreference").GetProperty("number").GetInt32() == 7, "Registration erased an existing preference.");
        });

        test("TASK-030 registration refuses to overwrite unreadable settings JSON", () =>
        {
            string settings = SettingsPath(work, "invalid-registration");
            VerifySettingsRejected(settings, """{"autoCompose":"false","recent":[]}"""u8.ToArray());
        });

        test("TASK-030 registration rejects corrupted UTF-8 without changing settings", () =>
        {
            string settings = SettingsPath(work, "invalid-settings-encoding");
            byte[] malformed = [.. "{\"outputBase\":\"before"u8, 0xFF, .. "after\",\"recent\":[]}"u8];
            VerifySettingsRejected(settings, malformed);
        });

        test("TASK-030 registration creates missing settings with default preferences", () =>
        {
            string settings = SettingsPath(work, "new-registration");
            new UserSettingsStore(settings).Register(Project(RecordRoot(settings, "new project"), "new project"));

            using var saved = ReadJson(settings);
            Check(Titles(saved).SequenceEqual(new[] { "new project" }), "A new settings file did not contain its project.");
            Check(saved.RootElement.GetProperty("outputBase").GetString() == "" &&
                saved.RootElement.GetProperty("autoCompose").GetBoolean(), "A new settings file did not use default preferences.");
        });

        test("TASK-030 registration recovers when the path mutex is abandoned", () =>
        {
            string settings = SettingsPath(work, "abandoned-registration");
            string pathKey = Path.GetFullPath(settings).ToUpperInvariant();
            string name = @"Global\BlueBox.Settings." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pathKey)));
            using var mutex = new Mutex(false, name);
            bool acquired = false;
            var owner = new Thread(() => acquired = mutex.WaitOne(3_000)) { IsBackground = true };
            owner.Start();
            Check(owner.Join(5_000) && acquired, "The settings mutex was not acquired by its previous owner.");

            new UserSettingsStore(settings).Register(Project(RecordRoot(settings, "recovered"), "recovered"));

            Check(mutex.WaitOne(0), "Registration did not release the settings mutex.");
            mutex.ReleaseMutex();
            using var saved = ReadJson(settings);
            Check(Titles(saved).SequenceEqual(new[] { "recovered" }), "Registration did not save the project after abandonment.");
        });

        test("TASK-030 Desktop startup loads projects registered through Core", () =>
        {
            string settings = SettingsPath(work, "startup-registration");
            WriteHistory(settings, work, false, "existing");
            new UserSettingsStore(settings).Register(Project(RecordRoot(settings, "registered"), "registered"));

            WithWindow(settings, window =>
            {
                var cards = (ItemsControl)window.FindName("RecentItems");
                var autoCompose = (CheckBox)window.FindName("AutoComposeBox");
                var output = (TextBox)window.FindName("OutputLabel");
                Check(cards.Items.Count == 2 && ((RecentProject)cards.Items[0]).Title == "registered",
                    "Desktop startup did not show the latest registered project.");
                Check(autoCompose.IsChecked == false && output.Text == work, "Startup did not load the existing preferences.");
            });
        });

        test("TASK-030 Desktop and independent settings writers preserve concurrent changes", () =>
        {
            string settings = SettingsPath(work, "concurrent-registration");
            WriteHistory(settings, work, false, "existing");
            string nextOutput = Path.Combine(work, "concurrent output");
            Directory.CreateDirectory(nextOutput);

            string startName = "BlueBox.Task030.Settings." + Guid.NewGuid().ToString("N");
            using var start = new EventWaitHandle(false, EventResetMode.ManualReset, startName);
            using var ready = new Semaphore(0, WorkerCount, startName + ".Ready");
            var writers = new List<Process>();
            try
            {
                WithWindow(settings, window =>
                {
                    for (int i = 0; i < WorkerCount; i++)
                    {
                        string path = i % 2 == 0 ? settings : Path.Combine(Path.GetDirectoryName(settings)!, ".",
                            Path.GetFileName(settings).ToUpperInvariant());
                        writers.Add(StartWorker(path, startName, i));
                    }
                    for (int i = 0; i < WorkerCount; i++)
                        Check(ready.WaitOne(TimeSpan.FromSeconds(20)), "A registration process did not start.");

                    start.Set();
                    window.SetOutputFolder(nextOutput);
                    foreach (Process writer in writers)
                        Check(writer.WaitForExit(30_000) && writer.ExitCode == 0, "A registration process failed.");
                });
            }
            finally
            {
                foreach (Process writer in writers)
                {
                    try { if (!writer.HasExited) { writer.Kill(); writer.WaitForExit(5_000); } }
                    catch (InvalidOperationException) when (writer.HasExited) { }
                    finally { writer.Dispose(); }
                }
            }

            using var saved = ReadJson(settings);
            var expected = Enumerable.Range(0, WorkerCount)
                .SelectMany(worker => Enumerable.Range(0, RecordsPerWorker).Select(index => WorkerTitle(worker, index)))
                .Append("existing").ToHashSet();
            var titles = Titles(saved).ToArray();
            Check(titles.Length == expected.Count && expected.SetEquals(titles), "Concurrent writes duplicated or lost recent projects.");
            Check(saved.RootElement.GetProperty("outputBase").GetString() == nextOutput &&
                !saved.RootElement.GetProperty("autoCompose").GetBoolean(), "Concurrent writes lost the Desktop preferences.");
            Check(!Directory.EnumerateFiles(Path.GetDirectoryName(settings)!, "*.tmp").Any(), "Registration left temporary settings files behind.");
        });
    }

    public static int RunWorker(string settings, string startName, int worker)
    {
        using var start = EventWaitHandle.OpenExisting(startName);
        using var ready = Semaphore.OpenExisting(startName + ".Ready");
        ready.Release();
        if (!start.WaitOne(TimeSpan.FromSeconds(30))) return 1;

        try
        {
            var store = new UserSettingsStore(settings);
            for (int index = 0; index < RecordsPerWorker; index++)
            {
                string title = WorkerTitle(worker, index);
                store.Register(Project(RecordRoot(settings, title), title));
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
        return 0;
    }

    private static Process StartWorker(string settings, string startName, int worker)
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("The test executable could not be located.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Task030SettingsTests).Assembly.Location);
        start.ArgumentList.Add("--task030-settings-worker");
        start.ArgumentList.Add(settings);
        start.ArgumentList.Add(startName);
        start.ArgumentList.Add(worker.ToString(CultureInfo.InvariantCulture));
        return Process.Start(start) ?? throw new InvalidOperationException("The registration process could not be started.");
    }

    private static string WorkerTitle(int worker, int index) => FormattableString.Invariant($"worker-{worker}-record-{index}");

    private static ProjectSession Project(string root, string title) => new()
    {
        Root = root,
        Document = new ProjectDocument { Title = title, Engine = "fixture engine", Status = "fixture ready" }
    };

    private static void VerifySettingsRejected(string settings, byte[] malformed)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        File.WriteAllBytes(settings, malformed);
        try { new UserSettingsStore(settings).Register(Project(RecordRoot(settings, "project"), "project")); }
        catch (InvalidDataException)
        {
            Check(File.ReadAllBytes(settings).SequenceEqual(malformed), "Registration changed the invalid settings file.");
            return;
        }
        throw new InvalidOperationException("Registration succeeded with an invalid existing settings file.");
    }

    private static string SettingsPath(string work, string name) => Path.Combine(work, name, "Data", "settings.json");

    private static string RecordRoot(string settings, string title) => Path.Combine(Path.GetDirectoryName(settings)!, title);

    private static void WriteHistory(string settings, string outputBase, bool autoCompose, params string[] titles) =>
        DataJson.Save(settings, new
        {
            outputBase,
            autoCompose,
            recent = titles.Select(title => new { root = RecordRoot(settings, title), title }).ToArray(),
            futurePreference = new { keep = true }
        });

    private static JsonDocument ReadJson(string path) => JsonDocument.Parse(File.ReadAllBytes(path));

    private static IEnumerable<string> Titles(JsonDocument settings) => settings.RootElement.GetProperty("recent")
        .EnumerateArray().Select(record => record.GetProperty("title").GetString() ?? throw new InvalidDataException("A recent record has no title."));

    private static void WithWindow(string settings, Action<MainWindow> action)
    {
        var window = new MainWindow(false, settings);
        try { action(window); }
        finally { window.Close(); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

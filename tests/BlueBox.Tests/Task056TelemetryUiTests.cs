using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Xml.Linq;
using BlueBox.Core;
using BlueBox.Desktop;

internal static partial class Task056TelemetryUiTests
{
    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        string work = Path.Combine(root, "task056-telemetry-ui");
        Directory.CreateDirectory(work);
        RunSettings(work, test, pump);
        RunScanAndExtraction(work, test, pump);
        RunRecipe(work, test, pump);
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { RunDelivery(work, test); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        test("TASK-056 release notes describe opt-in, preview, export and recipe sharing in bounded UTF-8", () =>
        {
            var folder = new DirectoryInfo(AppContext.BaseDirectory);
            while (folder != null && !File.Exists(Path.Combine(folder.FullName, "BlueBox.slnx"))) folder = folder.Parent;
            RequireMain(folder != null, "Could not locate the source release notes.");
            byte[] bytes = File.ReadAllBytes(Path.Combine(folder!.FullName, "docs", "更新记录.md"));
            RequireMain(bytes.Length is > 0 and <= 512 * 1024, "Invalid release notes length.");
            string markdown = new UTF8Encoding(false, true).GetString(bytes);
            const string heading = "## 1.1.0 正式版";
            int start = markdown.IndexOf(heading, StringComparison.Ordinal);
            RequireMain(start >= 0, "Missing 1.1.0 release heading.");
            int next = markdown.IndexOf("\n## ", start + heading.Length, StringComparison.Ordinal);
            string pending = next < 0 ? markdown[start..] : markdown[start..next];
            RequireMain(new[] { "反馈与改进", "默认关闭", "明文", "离线导出", "提交到发件箱", "移动到发件箱", "立即发送" }
                .All(text => pending.Contains(text, StringComparison.Ordinal)), "Missing 1.1.0 privacy and sharing notes.");
            RequireMain(XDocument.Load(Path.Combine(folder.FullName, "Directory.Build.props")).Descendants("Version").Single().Value
                == "1.1.3", "Unexpected app version.");
        });
    }

    private static void RunScanAndExtraction(string work, Action<string, Action> test, Action<Task> pump)
    {
        test("TASK-056 the unknown-engine banner is nonmodal, hides for known scans, and persists dismissal", () =>
        {
            using var fixture = new TelemetryWindowFixture(work, "banner-offline", pump);
            ScanResult unknown = fixture.Scan(fixture.UnknownFolder());
            RequireMain(unknown.CanReportUnknownEngine && fixture.Banner == Visibility.Visible &&
                fixture.Control<Button>("ExtractButton").IsEnabled && fixture.Control<Button>("NavCoExtract").IsEnabled,
                "The unknown banner did not preserve normal extraction and co-extraction actions.");
            fixture.Click("OpenTelemetrySettingsButton");
            RequireMain(fixture.Window.CurrentPage.ToString() == "TelemetrySettings" &&
                fixture.Control<FrameworkElement>("TelemetrySettingsView").IsVisible, "The banner did not open feedback settings.");
            fixture.Click("NavExtraction");
            RequireMain(fixture.Banner == Visibility.Visible, "The unknown scan vanished on navigation.");
            var known = fixture.Scan(fixture.Xp3Folder("known"));
            RequireMain(!known.CanReportUnknownEngine && fixture.Banner == Visibility.Collapsed, "A recognized scan kept the banner.");
            fixture.Extract();
            RequireMain(fixture.Window.CurrentSession?.Assets.Count > 0, "Default-off extraction was not exercised.");
            fixture.Scan(fixture.UnknownFolder());
            RequireMain(fixture.Banner == Visibility.Visible, "A fresh unknown result did not show the prompt.");
            fixture.Click("DismissUnknownTelemetryButton");
            fixture.Wait(() => fixture.Settings.Read().TelemetryPromptDismissed && fixture.Banner == Visibility.Collapsed);
            fixture.Scan(fixture.UnknownFolder());
            RequireMain(fixture.Banner == Visibility.Collapsed && !fixture.Settings.Read().TelemetryEnabled &&
                fixture.HandlersCreated == 0 && fixture.Requests.IsEmpty && !Directory.Exists(fixture.TelemetryDirectory),
                "Default-off scan or extraction wrote a queue, sent a request, or lost prompt dismissal.");
            using var reopened = new TelemetryWindowFixture(work, "banner-offline", pump);
            reopened.Scan(reopened.UnknownFolder());
            RequireMain(reopened.Banner == Visibility.Collapsed && reopened.HandlersCreated == 0,
                "Dismissal did not survive reopening the desktop window.");
        });

        test("TASK-056 manual unknown feedback previews the exact clue and sends only that event with opt-in off", () =>
        {
            using var fixture = new TelemetryWindowFixture(work, "manual", pump);
            var earlier = TelemetrySanitizer.CreateExtractFailure(new TelemetryExtractFailure
            {
                EngineId = "kirikiri", Format = "XP3", ErrorCategory = TelemetryErrorCategory.Rejected
            });
            RequireMain(fixture.Outbox.Enqueue(earlier), "Could not seed the unrelated pending event.");
            fixture.Scan(fixture.UnknownFolder());
            int attempts = 0;
            JsonElement preview = default;
            fixture.Window.ConfirmManualTelemetry = json =>
            {
                attempts++;
                using var document = JsonDocument.Parse(json);
                preview = document.RootElement.Clone();
                return attempts == 1 ? (false, null) : (true, "Reviewed test clue");
            };
            fixture.Click("ManualUnknownFeedbackButton");
            fixture.Wait(() => attempts == 1 && fixture.Control<Button>("ManualUnknownFeedbackButton").IsEnabled);
            RequireMain(fixture.Requests.IsEmpty && fixture.Outbox.ListPending().Single().EventId == earlier.EventId,
                "Cancelling the preview changed the outbox.");
            fixture.Click("ManualUnknownFeedbackButton");
            fixture.Wait(() => fixture.Outbox.GetSummary().SentCount == 1 && fixture.Status.Contains("Issue #56", StringComparison.Ordinal));
            var sent = fixture.Requests.Single();
            RequireMain(JsonElement.DeepEquals(sent.GetProperty("payload"), preview.GetProperty("payload")) &&
                sent.GetProperty("eventId").GetString() == preview.GetProperty("eventId").GetString() &&
                sent.GetProperty("userNote").GetString() == "Reviewed test clue" &&
                !fixture.Settings.Read().TelemetryEnabled && fixture.Outbox.ListPending().Single().EventId == earlier.EventId,
                "Single-event submission changed the reviewed payload, altered consent or sent an unrelated event.");
        });

        test("TASK-056 enabling from the banner persists consent and dispatches the current clue in the background", () =>
        {
            using var fixture = new TelemetryWindowFixture(work, "enable", pump, holdResponse: true);
            fixture.Settings.UpdateTelemetryPreferences(collectUnknownEngines: false);
            fixture.Scan(fixture.UnknownFolder());
            RequireMain(fixture.Banner == Visibility.Visible && fixture.HandlersCreated == 0, "Consent was applied early.");
            fixture.Click("EnableAndSendUnknownButton");
            fixture.Wait(() => fixture.Banner == Visibility.Collapsed && fixture.Requests.Count == 1);
            var settings = fixture.Settings.Read();
            RequireMain(settings.TelemetryEnabled && settings.TelemetryCollectUnknownEngines && !settings.TelemetryCollectExtractFailures &&
                fixture.Window.CanStartAction &&
                fixture.Outbox.ListPending().Single().Kind == "unknown-engine",
                "The banner failed to persist consent or blocked the main workbench during HTTP.");
            fixture.Reply.TrySetResult(true);
            fixture.Wait(() => fixture.Outbox.GetSummary() is { SentCount: 1, PendingCount: 0 });
        });

        test("TASK-056 the co-extraction refresh uses the same authorized unknown scan hook", () =>
        {
            using var fixture = new TelemetryWindowFixture(work, "co-rescan", pump);
            fixture.Scan(fixture.UnknownFolder());
            fixture.Click("OpenTelemetrySettingsButton");
            var panel = fixture.Control<TelemetrySettingsPanel>("TelemetrySettingsView");
            SetTelemetryCheckBox(panel, "TelemetryEnabledCheckBox", value: true, pump);
            SetTelemetryCheckBox(panel, "CollectUnknownCheckBox", value: true, pump);
            RequireMain(fixture.Requests.IsEmpty, "Changing preferences sent a previously unapproved scan without a new action.");
            fixture.Click("NavCoExtract");
            var rescan = fixture.Window.RescanCoTargetAsync();
            pump(rescan.WaitAsync(TimeSpan.FromSeconds(15)));
            RequireMain(rescan.GetAwaiter().GetResult(), "Could not rescan the co-extraction target.");
            fixture.Wait(() => fixture.Outbox.GetSummary().SentCount == 1);
            RequireMain(fixture.Requests.Single().GetProperty("kind").GetString() == "unknown-engine",
                "The co-extraction refresh bypassed the scan telemetry hook.");
        });

        test("TASK-056 Desktop reports actual native rejections and extraction exceptions while normal extraction stays quiet", () =>
        {
            using var fixture = new TelemetryWindowFixture(work, "extraction-errors", pump, enabled: true);
            string clean = fixture.Xp3Folder("complete");
            File.WriteAllBytes(Path.Combine(clean, "preferences.dat"), new byte[128]);
            fixture.Scan(clean);
            fixture.Extract();
            var complete = fixture.Window.CurrentSession;
            RequireMain(complete != null && complete.Document.PackageCoverage.Any(row => row.Attempted && row.Exported == 1) &&
                complete.Document.PackageCoverage.All(row => row.RejectedEntries == 0 && row.Unexported == 0) &&
                fixture.HandlersCreated == 0 && !Directory.Exists(fixture.TelemetryDirectory),
                "A normal native extraction was misreported.");

            string partial = fixture.Xp3Folder("partial", rejected: true);
            fixture.Scan(partial);
            fixture.Extract();
            fixture.Wait(() => fixture.Outbox.GetSummary().SentCount == 1);
            var rejection = fixture.Requests.Single();
            var payload = rejection.GetProperty("payload");
            RequireMain(rejection.GetProperty("kind").GetString() == "extract-failure" &&
                payload.GetProperty("engineId").GetString() == "kirikiri" &&
                payload.GetProperty("errorStage").GetString() == "entry" &&
                payload.GetProperty("rejectedEntries").GetInt32() == 1 &&
                payload.GetProperty("unexportedEntries").GetInt64() == 1 &&
                payload.GetProperty("rejectedByExt").GetProperty(".png").GetInt32() == 1 &&
                !rejection.GetRawText().Contains("private-reject", StringComparison.Ordinal),
                "The emitted counters, rejected extensions, or privacy boundary did not match the real extraction. " + payload);

            string missing = fixture.Xp3Folder("missing-source");
            fixture.Scan(missing);
            File.Delete(Path.Combine(missing, "main.xp3"));
            fixture.Extract();
            fixture.Wait(() => fixture.Outbox.GetSummary().SentCount == 2);
            var failure = fixture.Requests.Last();
            var failed = failure.GetProperty("payload");
            RequireMain(failed.GetProperty("errorCategory").GetString() == "not-found" &&
                failed.GetProperty("errorStage").GetString() == "extract" &&
                !failure.GetRawText().Contains("main.xp3", StringComparison.Ordinal),
                "The native exception was not translated into a path-free category/stage.");
        });

        test("TASK-056 real extraction observations use stable format labels and discard private optional reader labels", () =>
        {
            string folder = Path.Combine(work, "coverage-labels");
            string source = Path.Combine(folder, "main.dat");
            var game = new GameCandidate { Root = folder, EngineId = "reallive", PackageReaders = { [source] = @"D:\private\reader" } };
            var row = new PackageCoverage()
            {
                Source = "main.dat", Format = "SEEN 场景表", DirectoryReadable = false, Attempted = true, RejectedEntries = 2
            };
            var envelope = TelemetrySanitizer.CreateExtractFailure(DesktopTelemetry.ArchiveFailure(game, row));
            RequireMain(envelope.Payload.GetProperty("format").GetString() == "SEEN" &&
                envelope.Payload.GetProperty("readerKey").GetString() == "" &&
                envelope.Payload.GetProperty("rejectedEntries").GetInt64() == 2 && DesktopTelemetry.IsIncompleteArchive(row),
                "A sanitized format or an optional private reader label dropped verified counters.");
        });

        test("TASK-056 short text inside an opaque candidate is not included in the technical sample", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(work, "short-text-clue")).FullName;
            string file = Path.Combine(folder, "candidate.dat");
            byte[] bytes = new byte[512];
            "Hi!"u8.CopyTo(bytes.AsSpan(8));
            File.WriteAllBytes(file, bytes);
            var scan = new ScanResult { SelectedFolder = folder, FilesVisited = 1, TelemetryScannedFiles = [file] };
            var envelope = TelemetrySanitizer.CreateUnknownEngine(scan);
            RequireMain(envelope.Payload.GetProperty("magicSamples").GetArrayLength() == 0,
                "An isolated readable string was included as reversible hexadecimal.");
        });

        test("TASK-056 automatic unknown telemetry honors persisted opt-in and cancels promptly when the window closes", () =>
        {
            using var fixture = new TelemetryWindowFixture(work, "close-during-send", pump, enabled: true, holdResponse: true);
            fixture.Scan(fixture.UnknownFolder());
            fixture.Wait(() => fixture.Requests.Count == 1);
            RequireMain(fixture.Banner == Visibility.Collapsed && fixture.Window.CanStartAction, "Enabled scan prompted or blocked the UI.");
            fixture.Close();
            fixture.Wait(() => !fixture.Window.IsVisible && fixture.RequestCancelled.Task.IsCompleted);
            RequireMain(fixture.Outbox.GetSummary() is { SentCount: 0, PendingCount: 1 },
                "Close lost an unacknowledged event or counted it as sent.");
        });
    }

    private static void RequireMain(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    internal sealed class TelemetryWindowFixture : IDisposable
    {
        private readonly Action<Task> _pump;
        private readonly string _root;
        private readonly bool _holdResponse;
        private int _handlersCreated;
        private bool _closed;
        internal int HandlersCreated => Volatile.Read(ref _handlersCreated);
        internal ConcurrentQueue<JsonElement> Requests { get; } = new();
        internal TaskCompletionSource<bool> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> RequestCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal MainWindow Window { get; }
        internal UserSettingsStore Settings { get; }
        internal TelemetryOutbox Outbox { get; }
        internal string TelemetryDirectory { get; }
        internal Visibility Banner => Control<FrameworkElement>("UnknownEngineTelemetryBanner").Visibility;
        internal string Status => Control<TextBlock>("StatusText").Text;

        internal TelemetryWindowFixture(string work, string name, Action<Task> pump, bool enabled = false, bool holdResponse = false)
        {
            _root = Path.Combine(work, name);
            _pump = pump;
            _holdResponse = holdResponse;
            string portable = Path.Combine(_root, "portable");
            string path = UserSettingsStore.GetDefaultPath(portable);
            Settings = new(path);
            Outbox = new(portable);
            TelemetryDirectory = Path.Combine(portable, "Data", "telemetry");
            if (enabled) Settings.UpdateTelemetryPreferences(enabled: true, endpointUrl: "https://example.invalid/v1/events");
            Window = new MainWindow(settingsPath: path) { ShowActivated = false, ShowInTaskbar = false };
            Window.CreateTelemetryHandler = () =>
            {
                Interlocked.Increment(ref _handlersCreated);
                return new TelemetryWindowHandler(this);
            };
            Window.Show();
            Window.SetOutputFolder(Directory.CreateDirectory(Path.Combine(_root, "output")).FullName);
        }

        internal string UnknownFolder()
        {
            string folder = Path.Combine(_root, "unknown");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "private-input.dat");
            if (!File.Exists(path))
            {
                byte[] data = new byte[512];
                for (int i = 0; i < data.Length; i += 4) data[i] = (byte)(i / 4 + 1);
                File.WriteAllBytes(path, data);
            }
            return folder;
        }

        internal string Xp3Folder(string name, bool rejected = false)
        {
            string folder = Path.Combine(_root, name);
            Directory.CreateDirectory(folder);
            byte[] png = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [19, 52, 91, 255] });
            File.WriteAllBytes(Path.Combine(folder, "main.xp3"), Xp3Tests.MakeOrdinary(("gfx/valid.png", png, false)));
            if (rejected) File.WriteAllBytes(Path.Combine(folder, "extra.xp3"), Xp3Tests.Make("gfx/private-reject.png", png, badHash: true));
            return folder;
        }

        internal ScanResult Scan(string folder)
        {
            var scan = Window.ScanFolderAsync(folder);
            _pump(scan.WaitAsync(TimeSpan.FromSeconds(20)));
            return scan.GetAwaiter().GetResult() ?? throw new InvalidDataException("The window did not complete the scan.");
        }

        internal void Extract()
        {
            Click("ExtractButton");
            Wait(() => Window.CanStartAction);
        }

        internal T Control<T>(string name) where T : FrameworkElement =>
            Window.FindName(name) as T ?? throw new InvalidDataException("Missing window control " + name);

        internal void Click(string name)
        {
            var button = Control<Button>(name);
            RequireMain(button.IsEnabled, "The window action is disabled: " + name);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        internal void Wait(Func<bool> condition)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!condition())
            {
                if (clock.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException("Timed out driving telemetry UI: " + Status);
                _pump(Task.Delay(20));
            }
        }

        internal void Close()
        {
            if (_closed) return;
            _closed = true;
            Window.Close();
        }

        public void Dispose()
        {
            Close();
            Reply.TrySetResult(true);
        }

        private sealed class TelemetryWindowHandler(TelemetryWindowFixture fixture) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                using var document = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
                fixture.Requests.Enqueue(document.RootElement.Clone());
                try
                {
                    if (fixture._holdResponse) await fixture.Reply.Task.WaitAsync(token);
                }
                catch (OperationCanceledException)
                {
                    fixture.RequestCancelled.TrySetResult(true);
                    throw;
                }
                return new(HttpStatusCode.Accepted)
                {
                    Content = new StringContent("""{"ok":true,"status":"created","issueNumber":56,"count":1}""", Encoding.UTF8, "application/json")
                };
            }
        }
    }
}

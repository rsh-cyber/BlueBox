using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class Task044PortableUpdateTests
{
    private const string NewVersion = "0.5.28";
    private const string OldVersion = "0.5.27";
    private const string Worker = "tools/co-worker/BlueBox.CoWorker.x86.exe";
    private const string WorkerReceipt = "tools/co-worker/source.json";
    private static readonly string[] TraceFiles =
        ["tools/co-trace/BlueBox.CoTrace.x86.exe", "tools/co-trace/BlueBox.CoTrace.x64.exe", "tools/co-trace/source.json"];
    private static readonly (string Name, string Content)[] ApplicationFiles =
    [
        ("BlueBox.exe", "new-launcher"),
        ("BlueBox.dll", "new-desktop"),
        ("BlueBox.Core.dll", "new-core")
    ];

    public static void Run(string root, Action<string, Action> check)
    {
        check("TASK-044 rejects invalid, ambiguous and protected ZIP paths", () =>
        {
            var item = new Fixture(root);
            var invalidPaths = new[]
            {
                "../escaped.dll", "/absolute.dll", "C:\\absolute.dll", "part/../escaped.dll",
                "assets/x.dll:stream", "assets//x.dll", "assets/./x.dll", "assets/x.dll.",
                "assets/NUL.dll", "Bluebox.dll", "BlueBox.dll/child.bin", "dAtA/settings.json",
                "models/local.gguf", "tools/llama/llama-server.exe", "TOOLS/ffmpeg/ffmpeg.exe",
                Worker, WorkerReceipt, "tools/co-worker", "tools/co-worker/probe.dll"
            };
            foreach (var path in invalidPaths)
                Reject(() => item.Prepare(item.Zip(ApplicationFiles.Append((path, "untrusted")))));

            var linkedZip = item.Zip(ApplicationFiles.Append(("link.dll", "link")), unixLink: "link.dll");
            Reject(() => item.Prepare(linkedZip));
            Reject(() => item.Prepare(item.Zip([("Data/BlueBox.exe", "e"), ("Data/BlueBox.dll", "d"), ("Data/BlueBox.Core.dll", "c")])));
            Reject(() => item.Prepare(item.Zip([("BlueBox.exe", ""), .. ApplicationFiles.Skip(1)])));
            Require(!File.Exists(Path.Combine(item.Root, "escaped.dll")), "ZIP traversal reached outside the payload.");
        });

        check("TASK-044 co-trace rejects partial, foreign and incorrectly cased updates and removals", () =>
        {
            var item = new Fixture(root);
            foreach (string path in TraceFiles.Concat(["tools/co-trace/fixtures/fixture.exe","tools/Co-Trace/source.json",
                "tools/co-trace/BlueBox.CoTrace.X64.exe","tools/co-trace/unknown.dll","tools/co-trace"]))
                Reject(() => item.Prepare(item.Zip(ApplicationFiles.Append((path,"bad")))));
            foreach (int count in new[]{1,2})
            {
                Reject(() => item.Prepare(item.Zip(ApplicationFiles.Concat(TraceFiles.Take(count).Select(name => (name,"new"))))));
                Reject(() => item.Prepare(item.Zip(ApplicationFiles), removals: TraceFiles.Take(count).ToArray()));
            }
            Reject(() => item.Prepare(item.Zip(ApplicationFiles.Concat(TraceFiles.Select(name => (name.ToUpperInvariant(),"bad"))))));
        });
        check("TASK-044 co-trace complete update and complete deletion", () =>
        {
            var item = new Fixture(root);
            foreach (string name in TraceFiles) item.Write(name,"old");
            var update = item.Prepare(item.Zip(ApplicationFiles.Concat(TraceFiles.Select(name => (name,"new")))));
            Require(Finish(Start(PortableUpdateApplier.StageInstallAndCreateRunner(update,0,OldVersion))) == 0,"Triplet install failed.");
            foreach (string name in TraceFiles) item.CheckFile(name,"new");
            var deletion = new Fixture(root);
            foreach (string name in TraceFiles) deletion.Write(name,"old");
            var remove = deletion.Prepare(deletion.Zip(ApplicationFiles),removals:TraceFiles);
            Require(Finish(Start(PortableUpdateApplier.StageInstallAndCreateRunner(remove,0,OldVersion))) == 0,"Triplet removal failed.");
            foreach (string name in TraceFiles) Require(!File.Exists(Path.Combine(deletion.Root,name)),"Trace file survived deletion.");
        });
        check("TASK-044 co-emu rejects partial/foreign paths and applies complete 11-file update and deletion via runner", () =>
        {
            var emuFiles = UpdateInstallPathPolicy.CoEmuFiles;
            var item = new Fixture(root);
            foreach (string bad in new[]
            {
                "tools/co-emu/fixtures/CoEmuFixture.x86.dll",
                "tools/Co-Emu/source.json",
                "tools/co-emu/BlueBox.CoEmu.EXE",
                "tools/co-emu/licenses/UNKNOWN.txt"
            })
                Reject(() => item.Prepare(item.Zip(ApplicationFiles.Append((bad, "bad")))));
            Reject(() => item.Prepare(item.Zip(ApplicationFiles.Concat(emuFiles.Take(2).Select(n => (n, "partial"))))));
            Reject(() => item.Prepare(item.Zip(ApplicationFiles), removals: emuFiles.Take(2).ToArray()));

            foreach (string name in emuFiles) item.Write(name, "old");
            var update = item.Prepare(item.Zip(ApplicationFiles.Concat(emuFiles.Select(name => (name, "new")))));
            Require(Finish(Start(PortableUpdateApplier.StageInstallAndCreateRunner(update, 0, OldVersion))) == 0, "CoEmu 11-file install failed.");
            foreach (string name in emuFiles) item.CheckFile(name, "new");

            var deletion = new Fixture(root);
            foreach (string name in emuFiles) deletion.Write(name, "old");
            var remove = deletion.Prepare(deletion.Zip(ApplicationFiles), removals: emuFiles);
            Require(Finish(Start(PortableUpdateApplier.StageInstallAndCreateRunner(remove, 0, OldVersion))) == 0, "CoEmu 11-file removal failed.");
            foreach (string name in emuFiles) Require(!File.Exists(Path.Combine(deletion.Root, name)), "CoEmu file survived deletion.");
        });
        check("TASK-044 tools/plugins is permanently protected across updates and removals", () =>
        {
            var item = new Fixture(root);
            item.Write("tools/plugins/demo/keep.txt", "user-plugin");
            Reject(() => item.Prepare(item.Zip(ApplicationFiles.Append(("tools/plugins/demo/keep.txt", "overwrite")))));
            Reject(() => item.Prepare(item.Zip(ApplicationFiles), removals: ["tools/plugins/demo/keep.txt"]));

            var update = item.Prepare(item.Zip(ApplicationFiles));
            Require(Finish(Start(PortableUpdateApplier.StageInstallAndCreateRunner(update, 0, OldVersion))) == 0, "Normal update failed with installed plugin present.");
            item.CheckFile("tools/plugins/demo/keep.txt", "user-plugin");
        });
        check("TASK-044 verifies exact archive bytes and staged files", () =>
        {
            var item = new Fixture(root);
            var zip = item.Zip(ApplicationFiles);
            var package = item.Package(zip);
            var mismatchedSize = package with { Size = package.Size + 1 };
            Reject(() => item.Prepare(zip, package: mismatchedSize));
            var changedZip = File.ReadAllBytes(zip);
            changedZip[^1] ^= 0x80;
            File.WriteAllBytes(zip, changedZip);
            Reject(() => item.Prepare(zip, package: package));

            var update = item.Prepare(item.Zip(ApplicationFiles));
            File.WriteAllText(Path.Combine(update.PayloadDirectory, "BlueBox.dll"), "truncated");
            Reject(() => PortableUpdateApplier.StageInstallAndCreateRunner(update, 0, OldVersion));
            item.CheckOriginalProgram();
        });

        check("TASK-044 runner checks every staged digest before mutating the installation", () =>
        {
            var item = new Fixture(root);
            var update = item.Prepare(item.Zip(ApplicationFiles.Append(("zz-readme.txt", "safe"))));
            var runner = PortableUpdateApplier.StageInstallAndCreateRunner(update, 0, OldVersion);
            File.WriteAllText(Path.Combine(update.PayloadDirectory, "zz-readme.txt"), "edit");
            Require(Finish(Start(runner), expectSuccess: false) != 0, "A same-size staged file change was accepted.");
            Require(!File.Exists(Path.Combine(item.Updates, "transaction.json")), "The runner began a transaction with a tampered payload.");
            Require(PortableUpdateApplier.ConsumeLastUpdateResult(item.Root) is { Success: false, RolledBack: false },
                "Staged payload failure should occur before a rollback is needed.");
            item.CheckOriginalProgram();
            item.CheckLocalAssets();
        });

        check("TASK-044 launch distinguishes downloading from the live install handoff", () =>
        {
            var item = new Fixture(root);
            Directory.CreateDirectory(item.Updates);
            var lockPath = Path.Combine(item.Updates, "update.lock");
            using (var downloader = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                Require(PortableUpdateApplier.TryCreateRecoveryRunner(item.Root, 0, out var downloading) is null && !downloading,
                    "A download-only lock prevented a normal launch.");
            }
            var update = item.Prepare(item.Zip(ApplicationFiles));
            PortableUpdateApplier.StageInstallAndCreateRunner(update, Environment.ProcessId, OldVersion);
            Require(PortableUpdateApplier.TryCreateRecoveryRunner(item.Root, 0, out var handingOff) is null && handingOff,
                "An in-flight install handoff allowed a duplicate launch.");
        });

        check("TASK-044 PowerShell only proceeds after the desktop approval handshake", () =>
        {
            var item = new Fixture(root);
            var update = item.Prepare(item.Zip(ApplicationFiles));
            var abandoned = PortableUpdateApplier.StageInstallAndCreateRunner(update, 0, OldVersion, waitForApproval: true);
            var unapproved = Start(abandoned);
            CheckReady(unapproved);
            unapproved.StandardInput.Close();
            Require(Finish(unapproved, expectSuccess: false) != 0, "The runner proceeded when the approval pipe reached EOF.");
            item.CheckOriginalProgram();
            Require(!File.Exists(Path.Combine(item.Updates, "transaction.json")), "The runner wrote a journal without approval.");

            var approved = PortableUpdateApplier.StageInstallAndCreateRunner(update, 0, OldVersion, waitForApproval: true);
            var process = Start(approved);
            CheckReady(process);
            item.CheckOriginalProgram();
            process.StandardInput.WriteLine("BLUEBOX_UPDATE_APPLY");
            process.StandardInput.Close();
            Require(Finish(process) == 0, "The approved runner failed.");
            item.CheckFile("BlueBox.exe", "new-launcher");
            item.CheckCleaned(update);
        });

        check("TASK-044 PowerShell commits a wrapped full package and retains local assets", () =>
        {
            var item = new Fixture(root);
            (string Name, string Content)[] assets =
            [
                ("models/e5/model.onnx", "shipped-onnx"),
                ("tools/llama/llama-server.exe", "shipped-llama"),
                ("tools/ffmpeg/ffmpeg.exe", "shipped-ffmpeg"),
                ("tools/webp/dwebp.exe", "new-webp"),
                (Worker, "new-worker"),
                (WorkerReceipt, "new-receipt")
            ];
            var wrapped = ApplicationFiles.Concat(assets)
                .Select(file => ($"BlueBox-{NewVersion}-win-x64/{file.Name}", file.Content))
                .Prepend(($"BlueBox-{NewVersion}-win-x64/", string.Empty));
            var update = item.Prepare(item.Zip(wrapped), full: true);
            Require(update.FileCount == 6, "Protected files entered the installation plan.");
            Require(!Directory.Exists(Path.Combine(update.PayloadDirectory, "models")), "Protected files were extracted.");
            var runner = PortableUpdateApplier.StageInstallAndCreateRunner(update, 0, OldVersion);
            Require(File.ReadAllBytes(Path.Combine(item.Updates, "apply-update.ps1")).AsSpan().StartsWith(Encoding.UTF8.Preamble),
                "Runner lacks its UTF-8 BOM.");
            Require(Finish(Start(runner)) == 0, "The PowerShell update failed.");

            foreach (var (name, content) in ApplicationFiles)
                item.CheckFile(name, content);
            item.CheckFile("tools/webp/dwebp.exe", "new-webp");
            item.CheckFile(Worker, "new-worker");
            item.CheckFile(WorkerReceipt, "new-receipt");
            item.CheckLocalAssets();
            var result = PortableUpdateApplier.ConsumeLastUpdateResult(item.Root);
            Require(result is { Success: true, RolledBack: false, AppliedFileCount: 6, FromVersion: OldVersion, ToVersion: NewVersion },
                "Success result was incorrect or missing.");
            Require(PortableUpdateApplier.ConsumeLastUpdateResult(item.Root) is null, "Result was shown twice.");
            item.CheckCleaned(update);
        });

        check("TASK-044 PowerShell rolls back a late exclusive lock", () =>
        {
            var item = new Fixture(root);
            var update = item.Prepare(item.Zip(ApplicationFiles.Append(("A-new/child/new.txt", "added"))
                .Append(("zz-locked.dll", "new-last"))));
            item.Write("zz-locked.dll", "old-last");
            var runner = PortableUpdateApplier.StageInstallAndCreateRunner(update, 0, OldVersion);
            using (var locked = new FileStream(Path.Combine(item.Root, "zz-locked.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                using var process = Start(runner);
                Require(WaitFor(() => File.Exists(Path.Combine(item.Root, "A-new/child/new.txt")), TimeSpan.FromSeconds(10)),
                    "The lock test never observed a new file before rollback.");
                Require(Finish(process, expectSuccess: false) != 0, "A locked destination unexpectedly produced success.");
            }
            item.CheckOriginalProgram();
            item.CheckFile("zz-locked.dll", "old-last");
            item.CheckLocalAssets();
            Require(!Directory.Exists(Path.Combine(item.Root, "A-new")), "New files or directories remained after rollback.");
            Require(PortableUpdateApplier.ConsumeLastUpdateResult(item.Root) is { Success: false, RolledBack: true },
                "Rollback result was incorrect or missing.");
            item.CheckCleaned(update);
        });

        check("TASK-044 startup recovers a journal left by an interrupted PowerShell updater", () =>
        {
            var item = new Fixture(root);
            Require(PortableUpdateApplier.TryCreateRecoveryRunner(item.Root, 0, out var initiallyBusy) is null && !initiallyBusy,
                "Fresh startup incorrectly entered recovery.");
            Require(!Directory.Exists(item.Updates), "Fresh startup wrote an updates directory.");
            item.Write(Worker, "old-worker");
            item.Write(WorkerReceipt, "old-receipt");
            foreach (string name in TraceFiles) item.Write(name,"old-trace");
            var update = item.Prepare(item.Zip(ApplicationFiles.Append(("A-new/new.txt", "added"))
                .Append((Worker, "new-worker")).Append((WorkerReceipt, "new-receipt"))
                .Concat(TraceFiles.Select(name => (name,"new-trace")))
                .Append(("zz-locked.dll", "new-last"))));
            item.Write("zz-locked.dll", "old-last");
            var runner = PortableUpdateApplier.StageInstallAndCreateRunner(update, 0, OldVersion);
            using (var locked = new FileStream(Path.Combine(item.Root, "zz-locked.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            using (var process = Start(runner))
            {
                string receipt = Path.Combine(item.Root, WorkerReceipt);
                Require(WaitFor(() =>
                {
                    try { return File.ReadAllText(receipt) == "new-receipt"; }
                    catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
                    {
                        // The updater is still writing the fixture. Poll again for the complete replacement.
                        return false;
                    }
                }, TimeSpan.FromSeconds(10)), "The interruption test never observed a replaced worker receipt.");
                item.CheckFile(Worker, "new-worker");
                item.CheckFile("BlueBox.exe", "new-launcher");
                Require(PortableUpdateApplier.TryCreateRecoveryRunner(item.Root, 0, out var busy) is null && busy,
                    "An active updater handed out another recovery runner.");
                process.Kill();
                Require(process.WaitForExit(10000), "Interrupted PowerShell process did not exit.");
            }
            Require(File.Exists(Path.Combine(item.Updates, "transaction.json")), "Durable transaction was missing after interruption.");
            Require(PortableUpdateApplier.ConsumeLastUpdateResult(item.Root) is null, "Interrupted update reported a result before recovery.");

            // Recovery must obtain executable code from the embedded resource, even if the old runner changed.
            File.WriteAllText(Path.Combine(item.Updates, "apply-update.ps1"), "exit 99");
            using (var locked = new FileStream(Path.Combine(item.Root, "BlueBox.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var recovery = PortableUpdateApplier.TryCreateRecoveryRunner(item.Root, 0, out var recoveryBusy);
                Require(recovery is not null && !recoveryBusy, "Startup did not provide an orphan recovery runner.");
                Require(Finish(Start(recovery!), expectSuccess: false) != 0, "Recovery incorrectly reported success with a locked destination.");
                Require(PortableUpdateApplier.TryCreateRecoveryRunner(item.Root, 0, out var showResult) is null && !showResult,
                    "Startup tried to recover again before the previous failed recovery could be shown.");
                Require(PortableUpdateApplier.ConsumeLastUpdateResult(item.Root) is { Success: false, RolledBack: false },
                    "Failed recovery was not surfaced to the desktop.");
            }
            var retry = PortableUpdateApplier.TryCreateRecoveryRunner(item.Root, 0, out var retryBusy);
            Require(retry is not null && !retryBusy, "Startup did not offer another recovery after the prior error was shown.");
            Require(Finish(Start(retry!)) == 0, "Interrupted update recovery failed.");
            item.CheckOriginalProgram();
            item.CheckFile(Worker, "old-worker");
            item.CheckFile(WorkerReceipt, "old-receipt");
            foreach (string name in TraceFiles) item.CheckFile(name,"old-trace");
            item.CheckFile("zz-locked.dll", "old-last");
            item.CheckLocalAssets();
            Require(!Directory.Exists(Path.Combine(item.Root, "A-new")), "Recovery left new update files.");
            Require(PortableUpdateApplier.ConsumeLastUpdateResult(item.Root) is { Success: false, RolledBack: true },
                "Recovery result was incorrect or missing.");
            item.CheckCleaned(update);
        });

        check("TASK-044 startup finishes cleanup when a committed runner was interrupted", () =>
        {
            var item = new Fixture(root);
            var update = item.Prepare(item.Zip(ApplicationFiles));
            PortableUpdateApplier.StageInstallAndCreateRunner(update, 0, OldVersion);
            using var plan = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(item.Updates, "pending-update.json")));
            var id = plan.RootElement.GetProperty("updateId").GetString();
            foreach (var (name, content) in ApplicationFiles)
                item.Write(name, content);
            item.Write($"Data/updates/backup/{NewVersion}/original/1", "old-file");
            item.Write("Data/updates/transaction.json", JsonSerializer.Serialize(new
            {
                schemaVersion = 1, updateId = id, packageKind = "patch", fromVersion = OldVersion, toVersion = NewVersion,
                appliedFileCount = 3, committed = true, rolledBack = false, message = "committed"
            }));
            item.Write("Data/updates/last-update-result.json", JsonSerializer.Serialize(new
            {
                updateId = id, success = true, rolledBack = false, fromVersion = OldVersion, toVersion = NewVersion,
                appliedFileCount = 3, recoveryFailed = false, message = "committed"
            }));
            var recovery = PortableUpdateApplier.TryCreateRecoveryRunner(item.Root, 0, out var busy);
            Require(recovery is not null && !busy, "A successful result prevented orphaned journal cleanup.");
            Require(Finish(Start(recovery!)) == 0, "The committed transaction could not finish cleanup.");
            item.CheckFile("BlueBox.Core.dll", "new-core");
            item.CheckLocalAssets();
            item.CheckCleaned(update);
        });

        check("TASK-044 rejects installation junctions at both preparation and application", () =>
        {
            // New-Item resolves its junction target as a PowerShell path even when supplied via the environment.
            var item = new Fixture(root, unusualPath: false);
            var zip = item.Zip(ApplicationFiles.Append(("modules/external.bin", "new")));
            var rootJunction = Path.Combine(root, "junction-" + Guid.NewGuid().ToString("N"));
            CreateJunction(rootJunction, item.Root);
            try { Reject(() => item.Prepare(zip, target: rootJunction)); }
            finally { Directory.Delete(rootJunction); }

            var update = item.Prepare(zip);
            var runner = PortableUpdateApplier.StageInstallAndCreateRunner(update, 0, OldVersion);
            var outside = Path.Combine(root, "outside-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(outside);
            var externalFile = Path.Combine(outside, "external.bin");
            File.WriteAllText(externalFile, "original");
            var destinationJunction = Path.Combine(item.Root, "modules");
            CreateJunction(destinationJunction, outside);
            try
            {
                Require(Finish(Start(runner), expectSuccess: false) != 0, "The runner wrote through a junction.");
                Require(File.ReadAllText(externalFile) == "original", "The junction target was changed.");
                item.CheckOriginalProgram();
                item.CheckLocalAssets();
            }
            finally { Directory.Delete(destinationJunction); }
        });

        check("TASK-044 runner refuses a changed pending plan", () =>
        {
            var item = new Fixture(root);
            var update = item.Prepare(item.Zip(ApplicationFiles));
            var runner = PortableUpdateApplier.StageInstallAndCreateRunner(update, 0, OldVersion);
            var planPath = Path.Combine(item.Updates, "pending-update.json");
            File.WriteAllText(planPath, File.ReadAllText(planPath).Replace("BlueBox.dll", "Data/settings.json", StringComparison.Ordinal));
            Require(Finish(Start(runner), expectSuccess: false) != 0, "The altered update plan was accepted.");
            item.CheckOriginalProgram();
            item.CheckLocalAssets();
        });
    }

    private static Process Start(ProcessStartInfo runner)
    {
        runner.ArgumentList.Add("-NoRelaunch");
        runner.RedirectStandardError = true;
        runner.RedirectStandardOutput = true;
        return Process.Start(runner) ?? throw new InvalidOperationException("Could not start Windows PowerShell.");
    }

    private static void CheckReady(Process process)
    {
        var ready = process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        Require(ready == "BLUEBOX_UPDATE_READY", "The PowerShell updater did not signal it was ready.");
    }

    private static void CreateJunction(string path, string target)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command",
            "$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path $env:BLUEBOX_UPDATE_TEST_LINK -Target $env:BLUEBOX_UPDATE_TEST_TARGET | Out-Null" })
            start.ArgumentList.Add(argument);
        start.Environment["BLUEBOX_UPDATE_TEST_LINK"] = path;
        start.Environment["BLUEBOX_UPDATE_TEST_TARGET"] = target;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not create a junction fixture.");
        Require(Finish(process) == 0, "Could not create a junction fixture.");
    }

    private static int Finish(Process process, bool expectSuccess = true)
    {
        using (process)
        {
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(45000))
            {
                process.Kill();
                process.WaitForExit(10000);
                throw new InvalidOperationException("PowerShell update did not finish within 45 seconds.");
            }
            if ((process.ExitCode == 0) != expectSuccess)
                Console.WriteLine($"  PowerShell exit {process.ExitCode}: {error.GetAwaiter().GetResult()}{output.GetAwaiter().GetResult()}");
            return process.ExitCode;
        }
    }

    private static bool WaitFor(Func<bool> condition, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        do
        {
            if (condition())
                return true;
            Thread.Sleep(15);
        }
        while (watch.Elapsed < timeout);
        return false;
    }

    private static void Reject(Action action)
    {
        try
        {
            action();
        }
        catch (InvalidDataException)
        {
            return;
        }
        throw new InvalidOperationException("The update input should have been rejected.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class Fixture
    {
        private static readonly (string Name, string Content)[] LocalAssets =
        [
            ("Data/settings.json", "{\"saved\":\"本地\"}"),
            ("models/e5/model.onnx", "local-e5"),
            ("models/translation/demo.gguf", "local-model"),
            ("tools/llama/llama-server.exe", "local-llama"),
            ("tools/ffmpeg/ffmpeg.exe", "local-ffmpeg")
        ];

        public Fixture(string root, bool unusualPath = true)
        {
            string prefix = unusualPath ? "更新 [便携] ' & " : "更新 ";
            Root = Path.Combine(root, prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            foreach (var (name, _) in ApplicationFiles)
                Write(name, "old:" + name);
            foreach (var (name, content) in LocalAssets)
                Write(name, content);
        }

        public string Root { get; }
        public string Updates => Path.Combine(Root, "Data", "updates");

        public void Write(string name, string content)
        {
            var path = Path.Combine(Root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        public void CheckFile(string name, string content)
        {
            Require(File.ReadAllBytes(Path.Combine(Root, name)).AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(content)),
                $"Unexpected bytes in {name}.");
        }

        public void CheckOriginalProgram()
        {
            foreach (var (name, _) in ApplicationFiles)
                CheckFile(name, "old:" + name);
        }

        public void CheckLocalAssets()
        {
            foreach (var (name, content) in LocalAssets)
                CheckFile(name, content);
        }

        public void CheckCleaned(PreparedAppUpdate update)
        {
            Require(!Directory.Exists(Path.GetDirectoryName(update.PayloadDirectory)), "Prepared version was left on disk.");
            Require(!Directory.Exists(Path.Combine(Updates, "backup", NewVersion)), "Update backup was left on disk.");
            Require(!File.Exists(Path.Combine(Updates, "transaction.json")), "Update journal was left on disk.");
            Require(!File.Exists(Path.Combine(Updates, "pending-update.json")), "Pending plan was left on disk.");
        }

        public string Zip(IEnumerable<(string Name, string Content)> files, string? unixLink = null)
        {
            var path = Path.Combine(Root, $"package-{Guid.NewGuid():N}.zip");
            using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
            foreach (var (name, content) in files)
            {
                var entry = archive.CreateEntry(name);
                if (name == unixLink)
                    entry.ExternalAttributes = unchecked((int)0xA1FF0000);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(content);
            }
            return path;
        }

        public AppUpdatePackage Package(string zip)
        {
            using var stream = File.OpenRead(zip);
            return new AppUpdatePackage("application.zip", "https://example.test/application.zip", stream.Length,
                Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant());
        }

        public PreparedAppUpdate Prepare(string zip, bool full = false, AppUpdatePackage? package = null, string? target = null, string[]? removals = null)
        {
            package ??= Package(zip);
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var manifest = new AppUpdateManifest
            {
                Version = NewVersion,
                PublishedAtUtc = "2026-12-05T00:00:00Z",
                ReleasePageUrl = "https://example.test/releases/v0.5.28",
                FullPackage = full ? package : null,
                PatchPackage = full ? null : package,
                RemovedFiles = removals
            }.Sign(key.ExportECPrivateKeyPem());
            Require(manifest.VerifySignature(key.ExportSubjectPublicKeyInfoPem()), "The fixture could not sign its manifest.");
            return PortableUpdateApplier.PrepareUpdateAsync(target ?? Root, zip, manifest, package).GetAwaiter().GetResult();
        }
    }
}

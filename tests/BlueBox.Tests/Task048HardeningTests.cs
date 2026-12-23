using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task048HardeningTests
{
    private const string LocalPreset = "llama-server";
    private const string StaleEndpoint = "http://127.0.0.1:49152/v1";
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromSeconds(15);

    internal static void RunCore(string root, Action<string, Action> test)
    {
        test("TASK-048 更新恢复程序启动失败后仍持有桌面互斥锁", () =>
        {
            string home = Fixture(root);
            string name = @"Global\BlueBox.Tests.Recovery." + Guid.NewGuid().ToString("N");
            using var instance = new SingleInstanceGuard(name, checkExistingBlueBoxWindows: false);
            Check(instance.TryAcquire(), "测试主进程无法持锁。");
            var missing = new ProcessStartInfo(Path.Combine(home, "missing-recovery.exe")) { UseShellExecute = false };
            try
            {
                App.TryHandOffUpdateRecovery(missing, false, instance.Dispose);
                throw new InvalidOperationException("缺失的恢复程序未报错。");
            }
            catch (Win32Exception) { }
            Check(!AcquireOnAnotherThread(name), "恢复启动失败时提前释放了互斥锁。");
            Check(!App.TryHandOffUpdateRecovery(null, false, instance.Dispose) && !AcquireOnAnotherThread(name),
                "常规启动错误地释放了互斥锁。");

            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (string argument in new[] { "/d", "/c", "exit", "0" }) start.ArgumentList.Add(argument);
            Check(App.TryHandOffUpdateRecovery(start, false, instance.Dispose) && AcquireOnAnotherThread(name),
                "恢复程序启动后未交出互斥锁。");
            using var busyInstance = new SingleInstanceGuard(name, checkExistingBlueBoxWindows: false);
            Check(busyInstance.TryAcquire() && App.TryHandOffUpdateRecovery(null, true, busyInstance.Dispose) &&
                AcquireOnAnotherThread(name), "更新运行中退出路径未交出互斥锁。");
        });

        test("TASK-048 更新等待本安装目录的真实 CLI 并放行另一目录的 CLI", () =>
        {
            string home = Fixture(root);
            string install = Directory.CreateDirectory(Path.Combine(home, "当前安装 [1]")).FullName;
            // The second path shares the first path's text prefix.
            string outside = Directory.CreateDirectory(install + " other").FullName;
            string runner = Path.Combine(home, "runner.ps1");
            using (var source = typeof(PortableUpdateApplier).Assembly.GetManifestResourceStream("BlueBox.PortableUpdateRunner")!)
            using (var file = File.Create(runner))
            {
                file.Write(Encoding.UTF8.Preamble);
                source.CopyTo(file);
            }

            string probe = WriteScript(home, "wait-probe.ps1", """
                param([string]$Runner,[string]$InstallRoot)
                $ErrorActionPreference='Stop'
                $source=[System.Management.Automation.Language.Parser]::ParseFile($Runner,[ref]$null,[ref]$null)
                $wait=$source.Find({
                    param($node)
                    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Wait-ForApplication'
                },$true)
                Set-StrictMode -Version Latest
                $script:Root=$InstallRoot
                # Reproduce a CLI that exited after enumeration and no longer has a main module.
                $exited=[pscustomobject]@{MainModule=$null;HasExited=$true}
                $exited | Add-Member -MemberType ScriptMethod -Name Dispose -Value {}
                $enumeration='[Diagnostics.Process]::GetProcessesByName($processName)'
                if (!$wait.Extent.Text.Contains($enumeration)) { throw 'Expected process enumeration in update runner' }
                . ([scriptblock]::Create($wait.Extent.Text.Replace($enumeration,'@($exited)')))
                Wait-ForApplication 0 0
                . ([scriptblock]::Create($wait.Extent.Text))
                [Console]::Out.WriteLine('READY')
                [Console]::Out.Flush()
                Wait-ForApplication 0 0
                [Console]::Out.WriteLine('DONE')
                """);
            Process? localCli = null;
            Process? otherCli = null;
            Process? waiting = null;
            try
            {
                localCli = StartWaitingCli(install);
                otherCli = StartWaitingCli(outside);
                waiting = StartPowerShell(probe, "-Runner", runner, "-InstallRoot", install);
                var stderr = waiting.StandardError.ReadToEndAsync();
                Check(ReadLine(waiting) == "READY", "真实运行器等待探针未启动。");
                Check(!waiting.WaitForExit(1000), "运行器在同目录 CLI 尚未退出时继续执行。");
                WaitForQuit(localCli);
                Check(ReadLine(waiting) == "DONE" && waiting.WaitForExit((int)ProcessTimeout.TotalMilliseconds) &&
                    waiting.ExitCode == 0 && !otherCli.HasExited,
                    "同目录 CLI 退出后未继续，或错误等待了另一安装目录。");
                Check(stderr.GetAwaiter().GetResult().Length == 0, "运行器等待期间发生了错误。");
                WaitForQuit(otherCli);
            }
            finally
            {
                StopAndDispose(waiting);
                StopAndDispose(localCli);
                StopAndDispose(otherCli);
            }
        });

        test("TASK-048 co-trace publication rejects unsafe switches and partial removal", () =>
        {
            string home = Fixture(root);
            string script = RepositoryFile("scripts","PublishRelease.ps1");
            string output = Path.Combine(home,"unwritten");
            void Fail(string expected, params string[] args)
            {
                using var process = StartPowerShell(script,args);
                try
                {
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    var stderr = process.StandardError.ReadToEndAsync();
                    Check(process.WaitForExit((int)ProcessTimeout.TotalMilliseconds),"Trace preflight timeout.");
                    Check(process.ExitCode != 0 && (stdout.GetAwaiter().GetResult()+stderr.GetAwaiter().GetResult())
                        .Contains(expected,StringComparison.OrdinalIgnoreCase),"Trace preflight did not reject the supplied options.");
                }
                finally { Stop(process); }
            }
            Fail("SkipOptionalTools requires PortableOnly", "-SkipOptionalTools");
            Fail("Remove the three co-trace files together", "-PortableOnly","-SkipOptionalTools","-Version","1.2.2-rc.1",
                "-SourceRevisionId","08128fe","-OutputDir",output,"-RemovedFiles","tools/co-trace/source.json");
            Check(!Directory.Exists(output),"Failed preflight created output.");
        });
        test("TASK-048 发布入口早期拒绝正式基线以下、晚于发行版及不可达的精简包", () =>
        {
            string home = Fixture(root);
            string scripts = Directory.CreateDirectory(Path.Combine(home, "scripts")).FullName;
            string publish = Path.Combine(scripts, "PublishRelease.ps1");
            File.Copy(RepositoryFile("scripts", "PublishRelease.ps1"), publish);
            string noKey = Path.Combine(home, "missing-signing-key.pem");
            string output = Path.Combine(home, "no-release-written");

            AssertPublish("1.0.0", null, false, "signing private key file is missing");
            AssertPublish("1.0.0", "0.5.27", false, "formal release baseline");
            AssertPublish("1.0.0", "1.0.1", false, "later than the release version");
            AssertPublish("1.0.0", "1.0.0", true, "lower than the release version");
            AssertPublish("1.0.1", null, true, "signing private key file is missing");
            AssertPublish("1.1.0-rc.12", "1.1.0-rc.2", true, "signing private key file is missing");
            AssertPublish("1.1.0-rc.2", "1.1.0-rc.12", false, "later than the release version");
            AssertPublish("1.1.0", "1.1.0-rc.01", false, "valid SemVer");
            Check(!Directory.Exists(output), "无签名的验证尝试创建了发布输出。");

            void AssertPublish(string version, string? minimum, bool skipFull, string expected)
            {
                File.WriteAllText(Path.Combine(home, "Directory.Build.props"),
                    $"<Project><PropertyGroup><Version>{version}</Version></PropertyGroup></Project>");
                List<string> args = ["-OutputDir", output, "-PrivateKeyPath", noKey];
                if (minimum != null) args.AddRange(["-MinSupportedVersion", minimum]);
                if (skipFull) args.Add("-SkipFullPackage");
                using var process = StartPowerShell(publish, [.. args]);
                try
                {
                    var stderr = process.StandardError.ReadToEndAsync();
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    Check(process.WaitForExit((int)ProcessTimeout.TotalMilliseconds), "发布预检超时。");
                    string result = stderr.GetAwaiter().GetResult() + stdout.GetAwaiter().GetResult();
                    Check(process.ExitCode != 0 && result.Contains(expected, StringComparison.OrdinalIgnoreCase),
                        $"发行 {version} / 最低 {minimum} 的预检结果异常。{result}");
                }
                finally { Stop(process); }
            }
        });
    }

    internal static void RunDesktop(string root, Action<string, Action> test, Action<Task> pump)
    {
        test("TASK-048 辅助翻译拒绝失效托管模型并保留显式外部端点", () =>
        {
            string home = Fixture(root);
            string settingsPath = UserSettingsStore.GetDefaultPath(home);
            var store = new TranslationSettingsStore(TranslationSettingsStore.GetDefaultPath(home));
            var session = new ProjectSession { Root = Directory.CreateDirectory(Path.Combine(home, "project")).FullName };
            DataJson.Save(session.ProjectFile, session.Document);
            var window = new MainWindow(true, settingsPath) { ShowActivated = false, ShowInTaskbar = false };
            try
            {
                var settings = new TranslationSettings { PresetId = LocalPreset, Model = "removed-model",
                    LocalModelId = "removed-model", BaseUrl = StaleEndpoint };
                store.Save(settings);
                var missing = window.ReadAuxiliaryRequestSettingsAsync(session, "zh-Hans", CancellationToken.None);
                try
                {
                    pump(missing);
                    throw new InvalidOperationException("辅助翻译接受了已删除托管模型的旧端口。");
                }
                catch (InvalidOperationException error) when (error.Message.Contains("重新选择或导入", StringComparison.Ordinal)) { }
                store.Save(settings with { LocalModelId = "", Model = "manual-model" });
                var manual = window.ReadAuxiliaryRequestSettingsAsync(session, "zh-Hans", CancellationToken.None);
                pump(manual);
                Check(manual.Result.Settings.BaseUrl == StaleEndpoint && manual.Result.Settings.Model == "manual-model",
                    "手动配置的 llama-server 端点受到了影响。");
            }
            finally { window.Close(); }
        });

        test("TASK-048 移除当前 GGUF 只清理托管端口并同步持久化配置", () =>
        {
            string home = Fixture(root);
            var catalog = new LocalTranslationCatalog(home);
            string currentPath = Path.Combine(home, "selected.gguf");
            string otherPath = Path.Combine(home, "another.gguf");
            File.WriteAllBytes(currentPath, "GGUFsample"u8.ToArray());
            File.WriteAllBytes(otherPath, "GGUFother"u8.ToArray());
            var current = catalog.ImportCustomModel(currentPath);
            var other = catalog.ImportCustomModel(otherPath);
            var store = new TranslationSettingsStore(TranslationSettingsStore.GetDefaultPath(home));
            store.Save(new TranslationSettings { PresetId = "mymemory", AppId = "fixture@example.test" });
            var configured = new TranslationSettings { PresetId = LocalPreset, BaseUrl = StaleEndpoint,
                LocalModelId = current.Id, Model = current.Id, ContextWindow = 4 };
            store.Save(configured);
            using var manager = new LocalLlamaServerManager();
            var page = new TranslationSettingsPage();
            page.Bind(store, null, catalog, manager);
            try
            {
                var remove = typeof(TranslationSettingsPage).GetMethod("LocalModelRemoveAction",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                remove.Invoke(page, [new Button { Tag = other.Id }, new RoutedEventArgs()]);
                Check(catalog.FindById(other.Id) == null && store.Load().BaseUrl == StaleEndpoint,
                    "移除其他模型时更改了当前端口。");
                remove.Invoke(page, [new Button { Tag = current.Id }, new RoutedEventArgs()]);
                var saved = store.Load();
                Check(catalog.FindById(current.Id) == null && File.Exists(currentPath) &&
                    saved.BaseUrl == "" && saved.PresetId == LocalPreset && saved.LocalModelId == current.Id &&
                    saved.Model == current.Id && saved.ContextWindow == 4 &&
                    saved.SavedProviders?.GetValueOrDefault("openai") is { BaseUrl: "", EncryptedApiKeyOrigin: null } &&
                    TranslationSettingsStore.GetSavedProvider(saved, "mymemory")?.AppId == "fixture@example.test" &&
                    ((TextBox)page.FindName("TranslationBaseUrlBox")).Text == "",
                    "移除当前模型后端口未清除、表单未刷新或其他设置遭到改动。");
            }
            finally { page.UnbindLocalEngine(); }
        });
    }

    private static bool AcquireOnAnotherThread(string name) => Task.Run(() =>
    {
        using var candidate = new SingleInstanceGuard(name, checkExistingBlueBoxWindows: false);
        return candidate.TryAcquire(TimeSpan.FromMilliseconds(100));
    }).GetAwaiter().GetResult();

    private static Process StartWaitingCli(string directory)
    {
        string original = Task029CliTests.Locate();
        string source = Path.GetDirectoryName(original)!;
        foreach (string file in Directory.EnumerateFiles(source))
        {
            if (Path.GetExtension(file) is ".dll" or ".exe" ||
                Path.GetFileName(file) is "bluebox-cli.runtimeconfig.json" or "bluebox-cli.deps.json")
                File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
        }
        var start = ChildStart(Path.Combine(directory, Path.GetFileName(original)));
        start.RedirectStandardInput = true;
        start.WorkingDirectory = directory;
        start.ArgumentList.Add("--mcp");
        var process = Process.Start(start)!;
        try
        {
            process.StandardInput.WriteLine("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"task048","version":"1.0.0"}}}""");
            process.StandardInput.Flush();
            Check(ReadLine(process)?.Contains("\"serverInfo\"", StringComparison.Ordinal) == true, "隔离的 CLI 未进入 MCP 等待状态。");
            return process;
        }
        catch
        {
            Stop(process);
            process.Dispose();
            throw;
        }
    }

    private static void WaitForQuit(Process process)
    {
        process.StandardInput.Close();
        Check(process.WaitForExit((int)ProcessTimeout.TotalMilliseconds) && process.ExitCode == 0, "CLI 未从 EOF 正常退出。");
    }

    private static Process StartPowerShell(string script, params string[] arguments)
    {
        var start = ChildStart(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"));
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script }.Concat(arguments))
            start.ArgumentList.Add(argument);
        return Process.Start(start)!;
    }

    private static ProcessStartInfo ChildStart(string file) => new(file)
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
    };

    private static string? ReadLine(Process process) =>
        process.StandardOutput.ReadLineAsync().WaitAsync(ProcessTimeout).GetAwaiter().GetResult();

    private static void Stop(Process process)
    {
        if (process.HasExited) return;
        process.Kill(entireProcessTree: true);
        process.WaitForExit();
    }

    private static void StopAndDispose(Process? process)
    {
        if (process == null) return;
        using (process) Stop(process);
    }

    private static string WriteScript(string home, string name, string script)
    {
        string path = Path.Combine(home, name);
        File.WriteAllText(path, script, Encoding.UTF8);
        return path;
    }

    private static string RepositoryFile(params string[] parts)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            string file = Path.Combine(directory.FullName, Path.Combine(parts));
            if (File.Exists(file)) return file;
        }
        throw new FileNotFoundException(string.Join('/', parts));
    }

    private static string Fixture(string root) =>
        Directory.CreateDirectory(Path.Combine(root, "task048", Guid.NewGuid().ToString("N"))).FullName;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BlueBox.Core;

internal static class Task045EngineUpdateHardeningTests
{
    private const string FromVersion = "0.5.28";
    private const string ToVersion = "0.5.29";
    private static readonly (string Path, string Text)[] NewProgram =
    [
        ("BlueBox.exe", "new-apphost"),
        ("BlueBox.dll", "new-desktop"),
        ("BlueBox.Core.dll", "new-core"),
        ("NewEngineCodec.dll", "new-codec")
    ];

    public static void Run(string root, Action<string, Action> check)
    {
        check("TASK-045 保留旧清单签名并绑定新增可选字段", CheckLegacySignature);
        check("TASK-045 删除和工具数组逐项参与签名，空数组区别于缺省", CheckSignatureFields);
        check("TASK-045 清单拒绝保护路径、无效工具、重复删除和过多删除", CheckManifestValidation);
        check("TASK-045 完整包和补丁包都拒绝用户数据与非 E5 模型", () => CheckPermanentArchiveProtection(root));
        check("TASK-045 拒绝替换冲突、目录删除和重解析点扫描", () => CheckUnsafeDeletions(root));
        check("TASK-045 PowerShell 更新和删除引擎文件，逐字节保留便携数据", () => CheckInstallAndRemove(root));
        check("A1 升级替换官方库、失败回滚，真实本机 SQLite 和脚本备份均保留", () => CheckLibraryUpgrade(root));
        check("TASK-045 删除阶段锁定后回滚已删除、已替换和新建文件", () => CheckDeleteRollback(root));
        check("TASK-045 中断恢复还原已删除文件、缺失父目录与授权工具", () => CheckInterruptedDeletion(root));
        check("TASK-045 删除发生前外部改写不阻塞其余文件的恢复", () => CheckPreDetachRecovery(root));
        check("TASK-045 工具升级、工具文件删除仅限清单显式授权", () => CheckToolOptIn(root));
        check("TASK-045 运行器独立拒绝越界删除、未授权工具和冲突计划", () => CheckRunnerPlanPolicy(root));
    }

    private static void CheckLegacySignature()
    {
        const string legacy = """
            {
              "schemaVersion": 1,
              "version": "0.5.29",
              "publishedAtUtc": "2026-12-05T08:00:00Z",
              "minSupportedVersion": null,
              "releasePageUrl": "https://releases.example.invalid/latest",
              "notes": "original manifest",
              "patchPackage": {
                "fileName": "patch.zip",
                "url": "https://releases.example.invalid/patch.zip",
                "size": 10,
                "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
              },
              "fullPackage": null,
              "signatureAlgorithm": "ECDSA-P256-SHA256"
            }
            """;
        byte[] payload = Encoding.UTF8.GetBytes(legacy.Replace("\r\n", "\n", StringComparison.Ordinal));
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string publicKey = key.ExportSubjectPublicKeyInfoPem();
        var json = JsonNode.Parse(payload)!.AsObject();
        json["signature"] = Convert.ToBase64String(key.SignData(payload, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        var unchanged = Parse(json);
        Require(unchanged.VerifySignature(publicKey) && unchanged.BuildCanonicalPayload().SequenceEqual(payload),
            "旧清单的原文或签名验证发生变化。");
        json["removedFiles"] = new JsonArray(JsonValue.Create("OldCodec.dll"));
        Require(!Parse(json).VerifySignature(publicKey), "旧签名被用于声明新的删除动作。");
        json.Remove("removedFiles");
        json["allowedToolUpdates"] = new JsonArray(JsonValue.Create("ffmpeg"));
        Require(!Parse(json).VerifySignature(publicKey), "旧签名被用于放行工具更新。");
    }

    private static void CheckSignatureFields()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string publicKey = key.ExportSubjectPublicKeyInfoPem();
        var manifest = (Manifest(SamplePackage()) with
        {
            RemovedFiles = ["old.dll", "tools/llama/obsolete.dll"],
            AllowedToolUpdates = ["llama", "e5"]
        }).Sign(key.ExportPkcs8PrivateKeyPem());
        Require(Parse(JsonSerializer.SerializeToNode(manifest, DataJson.Options)!.AsObject()).VerifySignature(publicKey),
            "带删除和工具范围的清单无法通过签名。");
        AppUpdateManifest[] changed =
        [
            manifest with { RemovedFiles = ["other.dll", "tools/llama/obsolete.dll"] },
            manifest with { RemovedFiles = ["tools/llama/obsolete.dll", "old.dll"] },
            manifest with { RemovedFiles = null },
            manifest with { AllowedToolUpdates = ["llama", "ffmpeg"] },
            manifest with { AllowedToolUpdates = ["e5", "llama"] },
            manifest with { AllowedToolUpdates = ["LLAMA", "e5"] }
        ];
        Require(changed.All(item => !item.VerifySignature(publicKey)), "修改删除或授权数组后验签未失败。");
        var empty = (Manifest(SamplePackage()) with { RemovedFiles = [], AllowedToolUpdates = [] }).Sign(key.ExportPkcs8PrivateKeyPem());
        Require(empty.VerifySignature(publicKey) && !(empty with { RemovedFiles = null }).VerifySignature(publicKey) &&
            !(empty with { AllowedToolUpdates = null }).VerifySignature(publicKey), "显式空数组未参与签名。");
    }

    private static void CheckManifestValidation()
    {
        var manifest = Manifest(SamplePackage());
        string[] paths = ["Data/settings.json", "dAtA/profiles/custom.json", "models/translation/sakura.gguf", "models/local.txt",
            "tools/llama/llama-server.exe", "tools/ffmpeg/ffmpeg.exe", "models/e5/model.onnx", "BlueBox.exe",
            "BLUEBOX.CORE.DLL", "bluebox-cli.dll", "HOSTFXR.DLL", "hostpolicy.dll", "coreclr.dll", "../old.dll",
            "a\\old.dll", "C:/old.dll", "tools/con.bin", "a/x.dll:stream", "tools/ab~1/file.dll", "a//file.dll"];
        foreach (string path in paths)
            Reject(() => (manifest with { RemovedFiles = [path] }).Validate());
        Reject(() => (manifest with { RemovedFiles = ["Codec.dll", "CODEC.dll"] }).Validate());
        Reject(() => (manifest with { RemovedFiles = Enumerable.Range(0, 4097).Select(i => $"old-{i}.dll").ToArray() }).Validate());
        foreach (string tool in new[] { "translation", "data", "tools/llama", "webp" })
            Reject(() => (manifest with { AllowedToolUpdates = [tool] }).Validate());
        (manifest with { RemovedFiles = ["tools/llama/old.dll", "tools/ffmpeg/old.dll", "models/e5/old.onnx"],
            AllowedToolUpdates = ["llama", "ffmpeg", "e5"] }).Validate();
    }

    private static void CheckPermanentArchiveProtection(string root)
    {
        var sample = new Fixture(root);
        foreach (bool full in new[] { false, true })
        {
            foreach (string path in new[] { "dATa/settings.json", "models/translation/sakura.gguf", "models/misc.onnx" })
            {
                string zip = sample.Zip(NewProgram.Append((path, "must not escape")), wrap: full);
                Reject(() => sample.Prepare(zip, full, allowed: ["e5", "llama", "ffmpeg"]));
            }
        }
        sample.CheckOriginal();
        sample.CheckProtectedFiles();
    }

    private static void CheckUnsafeDeletions(string root)
    {
        var sample = new Fixture(root);
        string zip = sample.Zip(NewProgram.Append(("引擎库/new-engine.json", "new")));
        Reject(() => sample.Prepare(zip, removals: ["NEWENGINECODEC.DLL"]));
        Reject(() => sample.Prepare(zip, removals: ["引擎库"]));

        var outOfManagedTree = Directory.CreateDirectory(sample.PathTo("outside-managed")).FullName;
        sample.Put("outside-managed/keep.txt", "outside bytes");
        Directory.CreateDirectory(sample.PathTo("引擎库"));
        string junction = sample.PathTo("引擎库/linked");
        CreateJunction(junction, outOfManagedTree);
        try { Reject(() => sample.Prepare(zip)); }
        finally { Directory.Delete(junction); }
        sample.CheckFile("outside-managed/keep.txt", "outside bytes");
        sample.CheckOriginal();
    }

    private static void CheckLibraryUpgrade(string root)
    {
        const string official = "工具库/官方工具库.sqlite3";
        foreach (bool rollback in new[] {false, true})
        {
            var sample = new Fixture(root);
            var lib = new ToolLibrary(sample.Root);
            lib.Save(BlueBox.Tests.ToolLibraryTests.Example, "old script", 0);
            lib.Save(BlueBox.Tests.ToolLibraryTests.Example, "current script", 1);
            sample.Put(official, "old catalog");
            sample.Put("zz-locked.dll", "old codec");
            string[] files = ["Data/tool-library/local-tools.sqlite3", "Data/tool-library/scripts/layer-merge.txt",
                "Data/tool-library/backups/layer-merge.txt"];
            var before = files.ToDictionary(name => name, name => SafeFiles.HashFile(sample.PathTo(name)));
            string zip = sample.Zip(NewProgram);
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update))
                archive.CreateEntryFromFile(Path.Combine(AppContext.BaseDirectory, official), official);
            var update = sample.Prepare(zip, removals: ["zz-locked.dll"]);
            var plan = PortableUpdateApplier.StageInstallAndCreateRunner(update, 0, FromVersion);
            using (var locked = rollback ? File.Open(sample.PathTo("zz-locked.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
            using (var runner = Start(plan))
                Require((Finish(runner, expectSuccess: !rollback) == 0) == !rollback, "工具库升级状态不符。");
            sample.CheckCompleted(!rollback, rollback);
            if (rollback) sample.CheckFile(official, "old catalog");
            else Require(new ToolLibrary(sample.Root).Get("inspect").Source == "official", "升级后官方库不可用。");
            foreach (var name in files)
                Require(before[name] == SafeFiles.HashFile(sample.PathTo(name)), "工具库用户文件改变 " + name);
            Require(new ToolLibrary(sample.Root).RestoreBackup("layer-merge", 2).Script == "old script", "更新后无法恢复脚本。");
            sample.CheckProtectedFiles();
        }
    }

    private static void CheckInstallAndRemove(string root)
    {
        var sample = new Fixture(root);
        sample.Put("DeprecatedCodec.dll", "old decoder");
        sample.Put("引擎库/old-engine.json", "old engine entry");
        sample.Put("引擎库/retired/deeper/unused.json", "old nested entry");
        sample.Put("licenses/keep.txt", "unchanged unshipped directory");
        string zip = sample.Zip([.. NewProgram, ("引擎库/new-engine.json", "new engine entry")], wrap: true);
        var update = sample.Prepare(zip, removals: ["DeprecatedCodec.dll", "AbsentCodec.dll"]);
        Require(update.Deletions.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(new[]
            { "DeprecatedCodec.dll", "AbsentCodec.dll", "引擎库/old-engine.json", "引擎库/retired/deeper/unused.json" }),
            "待删除列表未合并显式删除和托管目录中的旧条目。");
        using var runner = Start(PortableUpdateApplier.StageInstallAndCreateRunner(update, 0, FromVersion));
        Require(Finish(runner) == 0, "安装与删除失败。");
        sample.CheckFile("BlueBox.Core.dll", "new-core");
        sample.CheckFile("NewEngineCodec.dll", "new-codec");
        sample.CheckFile("引擎库/new-engine.json", "new engine entry");
        sample.CheckFile("licenses/keep.txt", "unchanged unshipped directory");
        Require(!File.Exists(sample.PathTo("DeprecatedCodec.dll")) && !File.Exists(sample.PathTo("引擎库/old-engine.json")) &&
            !Directory.Exists(sample.PathTo("引擎库/retired")), "旧引擎文件或空目录仍残留。");
        sample.CheckProtectedFiles();
        sample.CheckCompleted(success: true, rolledBack: false);
    }

    private static void CheckDeleteRollback(string root)
    {
        var sample = new Fixture(root);
        sample.Put("a-deprecated.dll", "first old codec");
        sample.Put("zz-locked.dll", "locked old codec");
        var update = sample.Prepare(sample.Zip(NewProgram), removals: ["zz-locked.dll", "a-deprecated.dll"]);
        var plan = PortableUpdateApplier.StageInstallAndCreateRunner(update, 0, FromVersion);
        using (var locked = File.Open(sample.PathTo("zz-locked.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var runner = Start(plan))
        {
            Require(WaitFor(() => !File.Exists(sample.PathTo("a-deprecated.dll")), TimeSpan.FromSeconds(10)),
                "未观察到第一项删除，无法验证中途回滚。");
            sample.CheckFile("BlueBox.Core.dll", "new-core");
            Require(Finish(runner, expectSuccess: false) != 0, "独占锁下删除错误返回成功。");
        }
        sample.CheckOriginal();
        sample.CheckFile("a-deprecated.dll", "first old codec");
        sample.CheckFile("zz-locked.dll", "locked old codec");
        sample.CheckProtectedFiles();
        sample.CheckCompleted(success: false, rolledBack: true);
    }

    private static void CheckInterruptedDeletion(string root)
    {
        var sample = new Fixture(root);
        sample.Put("skill/retired/old.txt", "old skill bytes");
        sample.Put("tools/llama/old-library.dll", "old llama dependency bytes");
        sample.Put("zz-locked.dll", "untouched codec");
        string zip = sample.Zip([.. NewProgram, ("skill/SKILL.md", "new skill"), ("tools/llama/llama-server.exe", "new llama")]);
        var update = sample.Prepare(zip, removals: ["zz-locked.dll", "tools/llama/old-library.dll"], allowed: ["llama"]);
        var plan = PortableUpdateApplier.StageInstallAndCreateRunner(update, 0, FromVersion);
        using (var locked = File.Open(sample.PathTo("zz-locked.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var runner = Start(plan))
        {
            Require(WaitFor(() => !File.Exists(sample.PathTo("skill/retired/old.txt")) &&
                !File.Exists(sample.PathTo("tools/llama/old-library.dll")), TimeSpan.FromSeconds(10)),
                "进程中断用例未到达删除阶段。");
            if (!runner.HasExited) runner.Kill(entireProcessTree: true);
            Require(runner.WaitForExit(10_000), "未能结束测试运行器。");
            Require(File.Exists(sample.PathTo("Data/updates/transaction.json")), "中断前没有可恢复的事务日志。");
            Require(!File.Exists(sample.PathTo("skill/retired/old.txt")), "中断前旧文件已回滚，未覆盖中断恢复。");
        }

        // Reproduce an emptied and pruned directory while keeping the real interrupted transaction.
        string retired = sample.PathTo("skill/retired");
        if (Directory.Exists(retired)) Directory.Delete(retired);
        var recovery = PortableUpdateApplier.TryCreateRecoveryRunner(sample.Root, 0, out bool running);
        Require(recovery != null && !running, "未提供中断恢复入口。");
        using var recoverProcess = Start(recovery!);
        Require(Finish(recoverProcess) == 0, "恢复运行器失败。");
        sample.CheckOriginal();
        sample.CheckFile("skill/retired/old.txt", "old skill bytes");
        sample.CheckFile("tools/llama/old-library.dll", "old llama dependency bytes");
        sample.CheckFile("zz-locked.dll", "untouched codec");
        sample.CheckProtectedFiles();
        sample.CheckCompleted(success: false, rolledBack: true);
    }

    private static void CheckPreDetachRecovery(string root)
    {
        var sample = new Fixture(root);
        string updateId = Guid.NewGuid().ToString("N");
        string backup = $"Data/updates/backup/{ToVersion}";
        const string untouched = "pre-detach external bytes";
        const string original = "original decoder bytes";
        const string target = "DeprecatedCodec.dll";
        sample.Put("BlueBox.Core.dll", "new-core");
        sample.Put(target, untouched);
        sample.Put($"{backup}/original/00000001", "old-core");
        sample.Put($"Data/updates/backup/{updateId}/deleted/{target}", original);
        DataJson.Save(sample.PathTo($"{backup}/intents/00000001.json"), new
        {
            kind = "file", path = "BlueBox.Core.dll", existed = true, size = "new-core"u8.Length,
            sha256 = Convert.ToHexString(SHA256.HashData("new-core"u8)), oldSize = "old-core"u8.Length,
            oldSha256 = Convert.ToHexString(SHA256.HashData("old-core"u8))
        });
        DataJson.Save(sample.PathTo($"{backup}/intents/00000002.json"), new
        {
            kind = "delete", path = target, oldSize = Encoding.UTF8.GetByteCount(original),
            oldSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(original)))
        });
        DataJson.Save(sample.PathTo("Data/updates/transaction.json"), new
        {
            schemaVersion = 1, updateId, fromVersion = FromVersion, toVersion = ToVersion, packageKind = "patch",
            allowedToolUpdates = Array.Empty<string>(), hasDeletions = true, committed = false, rolledBack = false,
            appliedFileCount = 1, message = ""
        });

        var recovery = PortableUpdateApplier.TryCreateRecoveryRunner(sample.Root, 0, out bool running);
        Require(recovery != null && !running, "未提供清理中断日志的入口。");
        using var process = Start(recovery!);
        Require(Finish(process) == 0, "没有实际删除的意图不应阻塞回滚。");
        sample.CheckOriginal();
        sample.CheckFile(target, untouched);
        sample.CheckCompleted(success: false, rolledBack: true);
    }

    private static void CheckToolOptIn(string root)
    {
        var sample = new Fixture(root);
        sample.Put("tools/llama/obsolete.dll", "obsolete local llama file");
        string package = sample.Zip([.. NewProgram,
            ("tools/llama/llama-server.exe", "new llama"),
            ("tools/ffmpeg/ffmpeg.exe", "new ffmpeg"),
            ("models/e5/model.onnx", "new e5")]);
        var defaults = sample.Prepare(package, full: true);
        Require(defaults.FileCount == NewProgram.Length && defaults.AllowedToolUpdates.Count == 0,
            "缺省完整包试图覆盖本地工具。");
        Reject(() => sample.Prepare(package, full: false));
        var optedIn = sample.Prepare(package, full: true, removals: ["tools/llama/obsolete.dll"], allowed: ["LLAMA", "llama"]);
        Require(optedIn.FileCount == NewProgram.Length + 1 && optedIn.AllowedToolUpdates.SequenceEqual(new[] { "llama" }),
            "工具授权未规范化或扩大到其他工具。");
        using var runner = Start(PortableUpdateApplier.StageInstallAndCreateRunner(optedIn, 0, FromVersion));
        Require(Finish(runner) == 0, "授权的 llama 更新失败。");
        sample.CheckFile("tools/llama/llama-server.exe", "new llama");
        Require(!File.Exists(sample.PathTo("tools/llama/obsolete.dll")), "显式授权工具目录中的旧程序未删除。");
        sample.CheckProtectedFiles(exceptLlama: true);
        sample.CheckCompleted(success: true, rolledBack: false);
    }

    private static void CheckRunnerPlanPolicy(string root)
    {
        (string Property, string Value)[] invalid =
        [
            ("allowedToolUpdates", "translation"),
            ("deletions", "Data/settings.json"),
            ("deletions", "models/translation/sakura.gguf"),
            ("deletions", "bluebox-cli.exe"),
            ("deletions", "tools/llama/llama-server.exe"),
            ("deletions", "NEWENGINECODEC.dll")
        ];
        foreach (var (property, value) in invalid)
        {
            var sample = new Fixture(root);
            var update = sample.Prepare(sample.Zip(NewProgram));
            var start = PortableUpdateApplier.StageInstallAndCreateRunner(update, 0, FromVersion);
            string planPath = sample.PathTo("Data/updates/pending-update.json");
            var plan = JsonNode.Parse(File.ReadAllBytes(planPath))!.AsObject();
            plan[property] = new JsonArray(JsonValue.Create(value));
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(plan, DataJson.Options);
            File.WriteAllBytes(planPath, bytes);
            int digestIndex = start.ArgumentList.IndexOf("-PlanSha256") + 1;
            Require(digestIndex > 0 && digestIndex < start.ArgumentList.Count, "找不到测试计划的摘要参数。");
            start.ArgumentList[digestIndex] = Convert.ToHexString(SHA256.HashData(bytes));
            using var runner = Start(start);
            Require(Finish(runner, expectSuccess: false) != 0, "运行器接受了非法计划字段：" + value);
            Require(!File.Exists(sample.PathTo("Data/updates/transaction.json")), "非法计划开始了事务。");
            sample.CheckOriginal();
            sample.CheckProtectedFiles();
        }
    }

    private static AppUpdatePackage SamplePackage() => new("patch.zip", "https://releases.example.invalid/patch.zip", 10, new string('a', 64));

    private static AppUpdateManifest Manifest(AppUpdatePackage package, bool full = false) => new()
    {
        Version = ToVersion,
        PublishedAtUtc = "2026-12-05T08:00:00Z",
        Notes = "original manifest",
        ReleasePageUrl = "https://releases.example.invalid/latest",
        PatchPackage = full ? null : package,
        FullPackage = full ? package : null
    };

    private static AppUpdateManifest Parse(JsonObject body) => AppUpdateManifest.Parse(JsonSerializer.SerializeToUtf8Bytes(body));

    private static Process Start(ProcessStartInfo start)
    {
        start.ArgumentList.Add("-NoRelaunch");
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        return Process.Start(start) ?? throw new InvalidOperationException("无法启动隔离 PowerShell 运行器。");
    }

    private static int Finish(Process process, bool expectSuccess = true)
    {
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(25_000))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5_000);
            throw new TimeoutException("隔离运行器超时。");
        }
        if (expectSuccess && process.ExitCode != 0)
            throw new IOException(stderr.GetAwaiter().GetResult() + stdout.GetAwaiter().GetResult());
        return process.ExitCode;
    }

    internal static void CreateJunction(string link, string destination)
    {
        var tools = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(tools) { UseShellExecute = false, CreateNoWindow = true };
        start.Environment["BLUEBOX045_LINK"] = link;
        start.Environment["BLUEBOX045_LINK_TARGET"] = destination;
        foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
            "New-Item -ItemType Junction -Path $env:BLUEBOX045_LINK -Target $env:BLUEBOX045_LINK_TARGET -ErrorAction Stop | Out-Null" })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法创建测试连接点。");
        Require(process.WaitForExit(10_000) && process.ExitCode == 0, "测试连接点创建失败。");
    }

    private static bool WaitFor(Func<bool> condition, TimeSpan limit)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < limit)
        {
            if (condition()) return true;
            Thread.Sleep(10);
        }
        return condition();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("应拒绝非法更新输入。");
    }

    private sealed class Fixture
    {
        private static readonly (string Path, string Contents)[] ProtectedFiles =
        [
            ("Data/settings.json", "portable settings bytes"),
            ("Data/translator-settings.json", "portable translation preferences"),
            ("Data/profiles/custom-xp3.json", "portable profiles"),
            ("models/translation/sakura.gguf", "GGUF fixture bytes"),
            ("models/e5/model.onnx", "local e5"),
            ("tools/llama/llama-server.exe", "local llama"),
            ("tools/ffmpeg/ffmpeg.exe", "local ffmpeg")
        ];

        public Fixture(string suiteRoot)
        {
            string work = Directory.CreateDirectory(Path.Combine(suiteRoot, "task045-fixtures", Guid.NewGuid().ToString("N"))).FullName;
            Root = Directory.CreateDirectory(Path.Combine(work, "隔离便携版")).FullName;
            PackageRoot = Directory.CreateDirectory(Path.Combine(work, "packages")).FullName;
            Put("BlueBox.exe", "old-apphost");
            Put("BlueBox.dll", "old-desktop");
            Put("BlueBox.Core.dll", "old-core");
            foreach (var (path, contents) in ProtectedFiles) Put(path, contents);
        }

        public string Root { get; }
        private string PackageRoot { get; }
        public string PathTo(string path) => Path.Combine(Root, path);

        public string Zip(IEnumerable<(string Path, string Text)> files, bool wrap = false)
        {
            string zip = Path.Combine(PackageRoot, Guid.NewGuid().ToString("N") + ".zip");
            using var stream = File.Create(zip);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
            foreach (var (path, text) in files)
            {
                using var entry = archive.CreateEntry(wrap ? "BlueBox-portable/" + path : path).Open();
                entry.Write(Encoding.UTF8.GetBytes(text));
            }
            return zip;
        }

        public PreparedAppUpdate Prepare(string zip, bool full = false, IReadOnlyList<string>? removals = null,
            IReadOnlyList<string>? allowed = null)
        {
            using var input = File.OpenRead(zip);
            var package = new AppUpdatePackage(Path.GetFileName(zip), "https://releases.example.invalid/patch.zip",
                input.Length, Convert.ToHexString(SHA256.HashData(input)));
            var manifest = Manifest(package, full) with { RemovedFiles = removals, AllowedToolUpdates = allowed };
            return PortableUpdateApplier.PrepareUpdateAsync(Root, zip, manifest, package).GetAwaiter().GetResult();
        }

        public void Put(string path, string text)
        {
            string file = PathTo(path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, Encoding.UTF8.GetBytes(text));
        }

        public void CheckFile(string path, string text) => Require(File.ReadAllBytes(PathTo(path)).SequenceEqual(Encoding.UTF8.GetBytes(text)),
            "文件字节不一致：" + path);

        public void CheckProtectedFiles(bool exceptLlama = false)
        {
            foreach (var (path, contents) in ProtectedFiles)
                if (!exceptLlama || path != "tools/llama/llama-server.exe") CheckFile(path, contents);
        }

        public void CheckOriginal()
        {
            CheckFile("BlueBox.exe", "old-apphost");
            CheckFile("BlueBox.dll", "old-desktop");
            CheckFile("BlueBox.Core.dll", "old-core");
            Require(!File.Exists(PathTo("NewEngineCodec.dll")), "新建的程序文件仍然存在。");
        }

        public void CheckCompleted(bool success, bool rolledBack)
        {
            var result = PortableUpdateApplier.ConsumeLastUpdateResult(Root);
            Require(result is not null && result.Success == success && result.RolledBack == rolledBack, "事务结果未如实记录。");
            Require(!File.Exists(PathTo("Data/updates/transaction.json")) && !Directory.Exists(PathTo("Data/updates/staging/" + ToVersion)) &&
                (!Directory.Exists(PathTo("Data/updates/backup")) || !Directory.EnumerateFileSystemEntries(PathTo("Data/updates/backup")).Any()),
                "事务完成后仍残留日志或备份。");
        }
    }
}

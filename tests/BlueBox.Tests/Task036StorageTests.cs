using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class Task036StorageTests
{
    private const string InitialKey = "fixture-task036-initial-only";
    private const string RotatedKey = "fixture-task036-rotated-only";

    public static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task036-storage", Guid.NewGuid().ToString("N"));

        test("TASK-036 辅助译文按语种落盘并核验准确的 UTF-8 原文哈希", () =>
        {
            var project = Project(work, "sidecar-round-trip");
            var store = new AuxiliaryTranslationStore(project);
            var line = Line("scene-01", "「雨…」\n二行目");
            string path = Sidecar(project);
            Check(store.Load().Entries.Count == 0 && !File.Exists(path), "打开空项目不应创建辅助译文文件。");

            var first = store.Save(line, "zh-Hans", "第一版", "model-a", "ollama");
            store.Save(line, "en", "English", "model-b", "openai-compatible");
            var snapshot = new AuxiliaryTranslationStore(project).Load();
            var latest = store.Save(line, "zh-Hans", "第二版\n保留换行", "model-c", "lm-studio");
            var reopened = new AuxiliaryTranslationStore(project).Load();
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(line.Original)));

            Check(first.OriginalSha256 == hash && latest.OriginalSha256 == hash && latest.UpdatedUtc.Offset == TimeSpan.Zero,
                "落盘的原文哈希或 UTC 时间不正确。");
            Check(snapshot.TryGet(line, "zh-Hans", out var old) && old.TranslatedText == "第一版" && old.ProfileName == "ollama",
                "已加载的索引应保留其读入时的条目。");
            Check(reopened.Diagnostics.Count == 0 && reopened.Entries.Count == 2 &&
                reopened.TryGet(line, "zh-Hans", out var current) && current == latest &&
                reopened.TryGet(line, "en", out var english) && english.TranslatedText == "English" && english.Model == "model-b",
                "重开后没有得到各语种最新的完整记录。");
            Check(!reopened.TryGet(Line(line.Id, "改动后的原文"), "zh-Hans", out _), "ID 相同但原文已变，旧译文仍能被查到。");
        });

        test("TASK-036 清除辅助译文时按原文哈希和目标语种限界", () =>
        {
            var project = Project(work, "sidecar-removals");
            var store = new AuxiliaryTranslationStore(project);
            var first = Line("scene-01", "一行目");
            var second = Line("scene-02", "二行目");
            store.Save(first, "zh-Hans", "第一行", "fixture", "ollama");
            store.Save(second, "zh-Hans", "第二行", "fixture", "ollama");
            store.Save(first, "en", "First line", "fixture", "ollama");

            Check(!store.Delete(Line(first.Id, "重解析后的原文"), "en") && store.Load().TryGet(first, "en", out _),
                "重解析后的行删除了另一个原文的译文。");
            Check(store.Delete(second, "zh-Hans") && !store.Load().TryGet(second, "zh-Hans", out _), "单条删除没有持久化。");
            Check(store.Clear("zh-Hans") == 1, "指定语种清空计数不正确。");
            var snapshot = new AuxiliaryTranslationStore(project).Load();
            Check(snapshot.Entries.Count == 1 && snapshot.TryGet(first, "en", out _), "清空影响了另一种目标语种。");
            Check(store.Clear("ja") == 0, "清空不存在的语种返回了错误计数。");
        });

        test("TASK-036 辅助译文容忍坏行、非法 UTF-8 与中断尾记录，后续写入仍可读取", () =>
        {
            var project = Project(work, "sidecar-damaged");
            var store = new AuxiliaryTranslationStore(project);
            var first = Line("valid-before", "一行目");
            var next = Line("valid-after", "二行目");
            var saved = store.Save(first, "en", "first valid", "fixture", "ollama");
            byte[] invalidEncoding = JsonSerializer.SerializeToUtf8Bytes(saved with { LineId = "bad-encoding", TranslatedText = "BYTE" },
                DataJson.LineOptions);
            invalidEncoding[invalidEncoding.AsSpan().IndexOf("BYTE"u8)] = 0xFF;
            using (var corrupt = new FileStream(Sidecar(project), FileMode.Append, FileAccess.Write))
            {
                corrupt.Write("not JSON\n"u8);
                corrupt.Write(JsonSerializer.SerializeToUtf8Bytes(saved with { LineId = "bad-hash", OriginalSha256 = "invalid" },
                    DataJson.LineOptions));
                corrupt.WriteByte((byte)'\n');
                corrupt.Write(invalidEncoding);
                corrupt.Write("\n{\"lineId\":"u8);
            }

            var before = store.Load();
            Check(before.Diagnostics.Count == 4 && before.Entries.Count == 1 && before.TryGet(first, "en", out _),
                "坏行应逐条报告并保留此前的有效译文。");

            store.Save(next, "en", "next valid", "fixture", "ollama");
            var after = new AuxiliaryTranslationStore(project).Load();
            Check(after.Diagnostics.Count == 4 && after.Entries.Count == 2 && after.TryGet(first, "en", out _) &&
                after.TryGet(next, "en", out var entry) && entry.TranslatedText == "next valid", "写入中断的尾行后丢失了后续译文。");
        });

        test("TASK-036 辅助批量存储合并重复条目并保留其余台词", () =>
        {
            var project = Project(work, "sidecar-compaction");
            var store = new AuxiliaryTranslationStore(project);
            var first = Line("keep", "一行目");
            var second = Line("retranslated", "二行目");
            store.Save(first, "en", "keep this", "fixture", "ollama");
            for (int i = 0; i < 34; i++)
                store.Save(second, "en", new string('a', 96 * 1024) + i.ToString(CultureInfo.InvariantCulture), "fixture", "ollama");

            var snapshot = store.Load();
            Check(snapshot.Diagnostics.Count == 0 && snapshot.Entries.Count == 2 && snapshot.TryGet(first, "en", out _) &&
                snapshot.TryGet(second, "en", out var latest) && latest.TranslatedText.EndsWith("33", StringComparison.Ordinal),
                "重复翻译后应保留最新条目及其他台词。");
            Check(new FileInfo(Sidecar(project)).Length < 2 * 1024 * 1024, "重复记录没有进行物理整理。");
        });

        test("TASK-036 辅助项目存储不修改原台词、补丁字段、DialogueHash 或原有整理结果", () =>
        {
            var project = Project(work, "canonical-isolation");
            var patched = Line("official-1", "原文と公式訳");
            patched.Translation = "官方译文";
            patched.PatchReadings = [new("官方译文", "说话人", "official/scene.scn", "official-1", 1, "内嵌多语槽位") { Language = "zh-Hans" }];
            var originalOnly = Line("original-2", "原文だけ");
            project.Lines = [patched, originalOnly];
            CoExtractionProject.Save(project, CancellationToken.None, refreshStages: false);
            string output = Path.Combine(project.Root, "整理结果", "翻译文本", "逐句对照.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.WriteAllText(output, "既有官方对照");
            var originalFiles = Directory.GetFiles(project.Root, "*", SearchOption.AllDirectories)
                .ToDictionary(path => path, File.ReadAllBytes);
            string dialogueHash = project.Document.DialogueHash;
            var patchReadings = patched.PatchReadings;

            var store = new AuxiliaryTranslationStore(project);
            store.Save(patched, "zh-Hans", "单独辅助译文", "fixture", "ollama");
            store.Save(originalOnly, "zh-Hans", "原文的辅助译文", "fixture", "ollama");
            store.Delete(originalOnly, "zh-Hans");
            store.Clear("zh-Hans");
            TranslationSettingsStore.SaveProjectGlossary(project, [new("说话人", "译名")]);

            Check(originalFiles.All(file => File.ReadAllBytes(file.Key).SequenceEqual(file.Value)) &&
                Directory.GetFiles(Path.GetDirectoryName(output)!).Select(Path.GetFileName).SequenceEqual(new[] { "逐句对照.txt" }),
                "现有项目文件或官方翻译整理目录发生改变。");
            Check(project.Document.DialogueHash == dialogueHash && patched.HasPatchText && patched.PatchReadings == patchReadings &&
                patched.PatchReadings[0].Text == "官方译文" && patched.Translation == "官方译文" &&
                !originalOnly.HasPatchText && originalOnly.PatchReadings is null && string.IsNullOrEmpty(originalOnly.Translation),
                "辅助译文改变了项目或台词内存中的官方/汉化字段。");
        });

        test("TASK-036 导入项目允许读取辅助数据并拒绝所有辅助写操作", () =>
        {
            var project = Project(work, "imported-read-only");
            var store = new AuxiliaryTranslationStore(project);
            var line = Line("imported", "参照テキスト");
            store.Save(line, "en", "reference text", "fixture", "ollama");
            TranslationSettingsStore.SaveProjectGlossary(project, [new("参照", "reference")]);
            byte[] original = File.ReadAllBytes(Sidecar(project));
            project.Document.Imported = true;

            Check(store.Load().TryGet(line, "en", out _) && TranslationSettingsStore.LoadProjectGlossary(project).Count == 1,
                "只读导入项目无法读取既有辅助数据。");
            Check(Reject<InvalidOperationException>(() => store.Save(line, "en", "changed", "fixture", "ollama")).Message.Contains("只读") &&
                Reject<InvalidOperationException>(() => store.Delete(line, "en")).Message.Contains("只读") &&
                Reject<InvalidOperationException>(() => store.Clear("en")).Message.Contains("只读") &&
                Reject<InvalidOperationException>(() => TranslationSettingsStore.SaveProjectGlossary(project, [])).Message.Contains("只读"),
                "拒绝导入项目写入时缺少中文的只读提示。");
            Check(File.ReadAllBytes(Sidecar(project)).SequenceEqual(original) && TranslationSettingsStore.LoadProjectGlossary(project).Count == 1,
                "拒绝操作改变了导入项目数据。");
        });

        test("TASK-036 辅助项目与便携配置拒绝路径穿越及目录联接逃逸", () =>
        {
            var project = Project(work, "linked-text");
            var external = Project(work, "linked-witness");
            string witness = Path.Combine(external.Root, "辅助翻译.jsonl");
            byte[] original = "witness"u8.ToArray();
            File.WriteAllBytes(witness, original);
            string link = Path.Combine(project.Root, "文本");
            CreateDirectoryLink(link, external.Root);
            try
            {
                var store = new AuxiliaryTranslationStore(project);
                Reject<InvalidDataException>(() => store.Load());
                Reject<InvalidDataException>(() => store.Save(Line("linked", "escape"), "en", "escape", "fixture", "ollama"));
                Reject<InvalidDataException>(() => TranslationSettingsStore.SaveProjectGlossary(project, [new("escape", "escape")]));
                Reject<ArgumentException>(() => new TranslationSettingsStore(Path.Combine(link, "translator-settings.json"))
                    .Save(new(), ""));
                var traversal = new ProjectSession { Root = Path.Combine(project.Root, "下一层", "..") };
                Reject<ArgumentException>(() => new AuxiliaryTranslationStore(traversal)
                    .Save(Line("traversal", "escape"), "en", "escape", "fixture", "ollama"));

                Check(Directory.GetFiles(external.Root).Length == 1 && File.ReadAllBytes(witness).SequenceEqual(original),
                    "被拒绝的路径操作改变了项目外的文件。");
            }
            finally { Directory.Delete(link); }
        });

        test("TASK-036 辅助文件遇到硬链接时独立落盘", () =>
        {
            var project = Project(work, "linked-canonical");
            var line = Line("linked", "原文");
            project.Lines = [line];
            CoExtractionProject.Save(project, CancellationToken.None, refreshStages: false);
            string canonical = Path.Combine(project.Root, "文本", "台词与原语音.jsonl");
            byte[] original = File.ReadAllBytes(canonical);
            Check(CreateHardLink(Sidecar(project), canonical, IntPtr.Zero), "无法创建用于验收的硬链接。");

            var store = new AuxiliaryTranslationStore(project);
            store.Save(line, "en", "sidecar only", "fixture", "ollama");
            Check(File.ReadAllBytes(canonical).SequenceEqual(original), "辅助译文追加修改了硬链接指向的原台词。");
            Check(store.Load().TryGet(line, "en", out var entry) && entry.TranslatedText == "sidecar only", "辅助译文没有独立落盘。");
        });

        test("TASK-036 翻译设置使用便携默认值，读取空配置不落盘", () =>
        {
            string portable = Path.Combine(work, "defaults");
            string path = TranslationSettingsStore.GetDefaultPath(portable);
            var defaults = new TranslationSettingsStore(path).Load();
            Check(path == Path.Combine(portable, "Data", "translator-settings.json") && !Directory.Exists(portable), "空配置读取创建了便携数据。");
            Check(defaults.PresetId == "ollama" && defaults.BaseUrl == "" && defaults.Model == "" &&
                defaults.EncryptedApiKey == "" && defaults.TargetLanguage == "zh-Hans" && defaults.PromptPreset == "galgame-general" &&
                defaults.ContextWindow == 3 && defaults.Stream && defaults.Temperature == 0.2 && defaults.TimeoutSeconds == 90 &&
                defaults.RequestIntervalMs == 0 && defaults.MaxConcurrency == 1 && defaults.GlobalGlossary.Count == 0,
                "便携翻译默认设置不符合约定。");
        });

        test("TASK-036 DPAPI 密钥仅以密文落盘，保留与清除操作互相独立", () =>
        {
            string path = SettingsPath(work, "dpapi");
            var store = new TranslationSettingsStore(path);
            var draft = new TranslationSettings { Model = "alpha", EncryptedApiKey = "caller-supplied-value" };
            var saved = store.Save(draft, InitialKey);
            var existing = new TranslationSettingsStore(path).Load();
            string json = File.ReadAllText(path);
            using var document = JsonDocument.Parse(json);
            string? stored = document.RootElement.GetProperty("encryptedApiKey").GetString();
            Check(!json.Contains(InitialKey, StringComparison.Ordinal) && !json.Contains(draft.EncryptedApiKey, StringComparison.Ordinal) &&
                !string.IsNullOrEmpty(stored) && stored == saved.EncryptedApiKey && Convert.FromBase64String(stored).Length > 0,
                "设置文件没有只保存密钥的 Base64 密文。");
            Check(TranslationSettingsStore.DecryptApiKey(existing) == InitialKey, "无法使用当前 Windows 用户读取已保存的密钥。");

            var retained = store.Save(draft with { Model = "beta" });
            Check(retained.EncryptedApiKey == existing.EncryptedApiKey && retained.Model == "beta", "普通保存覆盖了已存密钥。");
            store.Save(draft, "");
            var cleared = store.Load();
            Check(cleared.EncryptedApiKey == "" && TranslationSettingsStore.DecryptApiKey(cleared) == "" &&
                JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("encryptedApiKey").GetString() == "",
                "清除未对免密服务保存空字符串。");
        });

        test("TASK-036 无效设置与损坏密钥返回安全错误并保护已有数据", () =>
        {
            string path = SettingsPath(work, "settings-damaged");
            var store = new TranslationSettingsStore(path);
            var saved = store.Save(new TranslationSettings { ContextWindow = 10, Temperature = 1.5, TimeoutSeconds = 600,
                RequestIntervalMs = 10000, MaxConcurrency = 4 }, InitialKey);
            byte[] valid = File.ReadAllBytes(path);
            Reject<ArgumentException>(() => store.Save(saved with { ContextWindow = 11 }));
            Reject<ArgumentException>(() => store.Save(saved with { Temperature = double.NaN }));
            Check(File.ReadAllBytes(path).SequenceEqual(valid), "参数错误覆盖了已有设置。");

            var invalid = saved with { EncryptedApiKey = "%fixture-unsafe-value%" };
            var error = Reject<CryptographicException>(() => TranslationSettingsStore.DecryptApiKey(invalid));
            Check(!error.ToString().Contains(invalid.EncryptedApiKey, StringComparison.Ordinal), "解密错误输出了密钥字段原值。");
            byte[] malformed = Encoding.UTF8.GetBytes("{\"encryptedApiKey\":\"%fixture-unsafe-value%\",\"contextWindow\":");
            File.WriteAllBytes(path, malformed);
            var readError = Reject<InvalidDataException>(() => store.Load());
            Reject<InvalidDataException>(() => store.Save(new TranslationSettings { Model = "draft" }));
            Check(!readError.ToString().Contains(invalid.EncryptedApiKey, StringComparison.Ordinal) &&
                File.ReadAllBytes(path).SequenceEqual(malformed), "损坏的设置泄漏了可能的密钥内容或被普通保存覆盖。");
        });

        test("TASK-036 保存其他服务地址时保留密文并限制密钥的发送来源", () =>
        {
            const string firstOrigin = "https://api.first.test/v1";
            const string secondOrigin = "https://api.second.test/v1";
            string path = SettingsPath(work, "key-endpoint-origin");
            var store = new TranslationSettingsStore(path);
            var initial = store.Save(new TranslationSettings { BaseUrl = firstOrigin }, InitialKey);
            Check(TranslationSettingsStore.GetApiKeyForEndpoint(initial, "https://API.first.test:443/proxy/chat/completions") == InitialKey &&
                TranslationSettingsStore.GetApiKeyForEndpoint(initial, "http://api.first.test/v1") == "" &&
                TranslationSettingsStore.GetApiKeyForEndpoint(initial, "https://api.first.test:444/v1") == "",
                "服务密钥没有按协议、主机和端口限定来源。");

            store.Save(initial with { BaseUrl = secondOrigin });
            var changed = new TranslationSettingsStore(path).Load();
            Check(changed.EncryptedApiKey == initial.EncryptedApiKey &&
                TranslationSettingsStore.GetApiKeyForEndpoint(changed, firstOrigin) == InitialKey &&
                TranslationSettingsStore.GetApiKeyForEndpoint(changed, secondOrigin) == "", "地址变更后无法安全保留旧密钥。");

            var replacement = store.Save(changed, RotatedKey);
            Check(TranslationSettingsStore.GetApiKeyForEndpoint(replacement, firstOrigin) == "" &&
                TranslationSettingsStore.GetApiKeyForEndpoint(replacement, secondOrigin) == RotatedKey,
                "替换密钥没有绑定到录入时的地址。");

            DataJson.Save(path, new { BaseUrl = firstOrigin, initial.EncryptedApiKey });
            var legacy = store.Load();
            Check(TranslationSettingsStore.GetApiKeyForEndpoint(legacy, firstOrigin) == InitialKey &&
                TranslationSettingsStore.GetApiKeyForEndpoint(legacy, secondOrigin) == "", "旧格式密钥没有限于其已保存地址。");
            var migrated = store.Save(legacy with { BaseUrl = secondOrigin });
            Check(migrated.EncryptedApiKey == legacy.EncryptedApiKey &&
                TranslationSettingsStore.GetApiKeyForEndpoint(migrated, firstOrigin) == InitialKey &&
                TranslationSettingsStore.GetApiKeyForEndpoint(migrated, secondOrigin) == "", "旧格式密钥被新的地址领取。");
        });

        test("TASK-036 多个进程原子保存翻译设置，旧草稿不会覆盖新的 DPAPI 密钥", () => CheckConcurrentSettings(work));

        test("TASK-036 全局及项目术语表持久化并按原文由项目覆盖", () =>
        {
            string path = SettingsPath(work, "glossaries");
            var store = new TranslationSettingsStore(path);
            var project = Project(work, "glossary-project");
            var global = new[] { new GlossaryEntry("凛", "林", "全局"), new GlossaryEntry("学園", "学院") };
            var local = new[] { new GlossaryEntry("凛", "凛", "项目"), new GlossaryEntry("咲", "") };
            store.Save(new() { GlobalGlossary = [.. global] });
            TranslationSettingsStore.SaveProjectGlossary(project, local);

            var reloadedGlobal = store.Load().GlobalGlossary;
            var reloadedLocal = TranslationSettingsStore.LoadProjectGlossary(project);
            var merged = TranslationSettingsStore.MergeGlossary(reloadedGlobal, reloadedLocal).ToDictionary(entry => entry.Source);
            Check(reloadedGlobal.SequenceEqual(global) && reloadedLocal.SequenceEqual(local) &&
                File.Exists(Path.Combine(project.Root, "文本", "翻译术语表.json")), "术语或待填译名的说话人导入条目没有保存。");
            Check(merged.Count == 3 && merged["凛"] == local[0] && merged["学園"] == global[1] && merged["咲"] == local[1],
                "合并术语表没有保留项目覆盖与其余词条。");
        });
    }

    private static void CheckConcurrentSettings(string work)
    {
        string path = SettingsPath(work, "concurrent");
        var store = new TranslationSettingsStore(path);
        store.Save(new TranslationSettings { Model = "initial" }, InitialKey);
        const int workers = 4;
        string eventName = @"Local\BlueBox.Task036.Settings." + Guid.NewGuid().ToString("N");
        using var begin = new EventWaitHandle(false, EventResetMode.ManualReset, eventName);
        using var rotated = new EventWaitHandle(false, EventResetMode.ManualReset, eventName + ".Rotated");
        using var ready = new Semaphore(0, workers, eventName + ".Ready");
        var processes = new List<Process>(workers);
        try
        {
            for (int worker = 0; worker < workers; worker++)
                processes.Add(StartChild(path, eventName, worker));
            for (int worker = 0; worker < workers; worker++)
                Check(ready.WaitOne(TimeSpan.FromSeconds(12)), "翻译设置测试子进程没有按时读取旧草稿。");
            begin.Set();

            var watch = Stopwatch.StartNew();
            int observations = 0;
            while (processes.Any(process => !process.HasExited) && watch.Elapsed < TimeSpan.FromSeconds(25))
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var document = JsonDocument.Parse(stream);
                Check(document.RootElement.GetProperty("model").GetString()?.Length > 0 &&
                    document.RootElement.GetProperty("encryptedApiKey").GetString()?.Length > 0, "设置保存期间读到不完整的 JSON。");
                observations++;
                Thread.Sleep(2);
            }
            if (observations == 0 || processes.Any(process => !process.HasExited || process.ExitCode != 0))
            {
                string failures = string.Join(" ", processes.Where(process => process.HasExited && process.ExitCode != 0)
                    .Select(process => process.StandardError.ReadToEnd().Trim()));
                throw new InvalidOperationException("翻译设置子进程未成功完成原子保存。" + failures);
            }

            var result = store.Load();
            Check(result.Model.StartsWith("preserved-", StringComparison.Ordinal) && TranslationSettingsStore.DecryptApiKey(result) == RotatedKey,
                "并发保存用子进程的旧草稿重新写入了旧密钥。");
            Check(!Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.tmp").Any(), "并发保存没有清理临时配置。");
        }
        finally
        {
            foreach (var process in processes)
            {
                if (!process.HasExited) { process.Kill(); process.WaitForExit(5000); }
                process.Dispose();
            }
        }
    }

    public static int RunChild(string[] args)
    {
        if (args.Length != 4 || !int.TryParse(args[3], CultureInfo.InvariantCulture, out int worker)) return 1;
        try
        {
            var store = new TranslationSettingsStore(args[1]);
            var draft = store.Load();
            using var begin = EventWaitHandle.OpenExisting(args[2]);
            using var rotated = EventWaitHandle.OpenExisting(args[2] + ".Rotated");
            using var ready = Semaphore.OpenExisting(args[2] + ".Ready");
            ready.Release();
            if (!begin.WaitOne(TimeSpan.FromSeconds(10))) return 1;
            if (worker == 0)
            {
                store.Save(draft with { Model = "rotated" }, RotatedKey);
                rotated.Set();
                return 0;
            }

            if (!rotated.WaitOne(TimeSpan.FromSeconds(10))) return 1;
            string prompt = new('x', 24 * 1024);
            for (int i = 0; i < 20; i++)
                store.Save(draft with { Model = FormattableString.Invariant($"preserved-{worker}-{i}"), CustomUserPrompt = prompt });
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetType().Name + ": " + error.Message);
            return 1;
        }
    }

    private static Process StartChild(string path, string eventName, int worker)
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("找不到测试进程的可执行文件。");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Task036StorageTests).Assembly.Location);
        start.ArgumentList.Add("--task036-storage-child");
        start.ArgumentList.Add(path);
        start.ArgumentList.Add(eventName);
        start.ArgumentList.Add(worker.ToString(CultureInfo.InvariantCulture));
        return Process.Start(start) ?? throw new InvalidOperationException("无法启动翻译设置测试子进程。");
    }

    private static ProjectSession Project(string work, string name)
    {
        string root = Path.Combine(work, name);
        Directory.CreateDirectory(root);
        return new() { Root = root };
    }

    private static DialogueLine Line(string id, string original) => new() { Id = id, Original = original, SourceScript = "data.xp3/scene.ks" };
    private static string Sidecar(ProjectSession project) => Path.Combine(project.Root, "文本", "辅助翻译.jsonl");
    private static string SettingsPath(string work, string name) => TranslationSettingsStore.GetDefaultPath(Path.Combine(work, name));

    private static void CreateDirectoryLink(string link, string target)
    {
        static string Quote(string path) => "'" + path.Replace("'", "''", StringComparison.Ordinal) + "'";
        string script = $"$ErrorActionPreference = 'Stop'\nNew-Item -ItemType Junction -Path {Quote(link)} -Target {Quote(target)} | Out-Null";
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            CreateNoWindow = true,
            UseShellExecute = false,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) }
        }) ?? throw new InvalidOperationException("无法启动目录联接测试。");
        Check(process.WaitForExit(10000) && process.ExitCode == 0 && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0,
            "无法生成用于验收的目录联接。");
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr securityAttributes);

    private static T Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T error) { return error; }
        throw new InvalidOperationException($"预期拒绝该操作（{typeof(T).Name}）。");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

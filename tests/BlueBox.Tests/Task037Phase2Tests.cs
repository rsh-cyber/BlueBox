using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task037Phase2Tests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    internal static void RunCore(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task037-core", Guid.NewGuid().ToString("N"));

        test("TASK-037 占位符术语保护支持最长匹配优先、XML 与纯文本还原且防碰撞", () =>
        {
            var glossary = new GlossaryEntry[]
            {
                new("夏生", "夏生"),
                new("桜庭夏生", "樱庭夏生"),
                new("アトリ", "亚托莉"),
                new("BBTRM", "冲突词"),
            };

            // DeepL XML 模式：最长匹配优先 + 特殊字符转义还原
            var xml = GlossaryPlaceholderProtector.Protect("桜庭夏生 & アトリ <夏生>", glossary, xmlMode: true);
            Check(xml.HasReplacements && xml.Replacements.Count == 3, "XML 保护未命中全部术语。");
            Check(xml.MaskedText == "<x id=\"0\"/> &amp; <x id=\"1\"/> &lt;<x id=\"2\"/>&gt;",
                "XML 占位符或转义格式异常：" + xml.MaskedText);
            string xmlRestored = xml.Restore("<x id='0' /> &amp; <X ID=\"1\"/> &lt;<x id=\"2\"/>&gt;");
            Check(xmlRestored == "樱庭夏生 & 亚托莉 <夏生>", "XML 还原失败：" + xmlRestored);

            // 百度/腾讯纯文本占位符模式：避开原文已有的 BBTRM 前缀，大小写不敏感还原
            var plain = GlossaryPlaceholderProtector.Protect("BBTRM与桜庭夏生和夏生", glossary, xmlMode: false);
            Check(plain.HasReplacements && plain.Prefix != "BBTRM" && plain.Replacements.Count == 3,
                "纯文本占位符未自动避开碰撞前缀。");
            string fakeMt = plain.MaskedText.ToLowerInvariant().Replace("与", " and ").Replace("和", " with ");
            string plainRestored = plain.Restore(fakeMt);
            Check(plainRestored == "冲突词 and 樱庭夏生 with 夏生", "纯文本占位符还原失败：" + plainRestored);

            // 多条（>=11）术语不发生前缀数字串号（如 1X vs 10X）
            var many = Enumerable.Range(0, 12).Select(i => new GlossaryEntry($"词{i:D2}", $"译{i:D2}")).ToArray();
            string sentence = string.Join("，", many.Select(e => e.Source));
            var manyProtected = GlossaryPlaceholderProtector.Protect(sentence, many, xmlMode: false);
            Check(manyProtected.Restore(manyProtected.MaskedText) == string.Join("，", many.Select(e => e.Target)),
                "超过 10 条术语时占位符还原串号。");
        });

        test("TASK-037 DeepL 接口路由、XML 术语保护、配额测试与错误脱敏", () =>
        {
            RunAsync(async () =>
            {
                var captured = new List<(HttpMethod Method, string Url, string? Auth, string Body)>();
                var settings = new TranslationSettings
                {
                    PresetId = "deepl-free",
                    BaseUrl = "https://api-free.deepl.com/v2/translate",
                    TargetLanguage = "zh-Hans",
                    GlossaryPlaceholderProtection = true
                };
                using var translator = new DeepLTranslator(settings, "deepl-secret-key", Handler(async req =>
                {
                    string body = req.Content == null ? "" : await req.Content.ReadAsStringAsync();
                    captured.Add((req.Method, req.RequestUri!.AbsoluteUri, req.Headers.Authorization?.ToString(), body));
                    if (req.Method == HttpMethod.Get)
                        return Json("""{"character_count":123,"character_limit":500000}""");
                    using var doc = JsonDocument.Parse(body);
                    string sent = doc.RootElement.GetProperty("text")[0].GetString()!;
                    Check(doc.RootElement.GetProperty("target_lang").GetString() == "ZH-HANS" &&
                        doc.RootElement.GetProperty("tag_handling").GetString() == "xml" &&
                        doc.RootElement.GetProperty("ignore_tags")[0].GetString() == "x",
                        "DeepL XML 术语保护参数缺失。");
                    return Json(JsonSerializer.Serialize(new { translations = new[] { new { text = "你好 " + sent } } }));
                }));

                await translator.TestConnectionAsync(default);
                string translated = await translator.TranslateAsync(
                    new("アトリへ", "夏生", null, [new("アトリ", "亚托莉")]), null, default);
                Check(translated == "你好 亚托莉へ", "DeepL 译文还原异常：" + translated);
                Check(captured.Count == 2 &&
                    captured[0].Url == "https://api-free.deepl.com/v2/usage" &&
                    captured[0].Auth == "DeepL-Auth-Key deepl-secret-key" &&
                    captured[1].Url == "https://api-free.deepl.com/v2/translate",
                    "DeepL 请求地址或鉴权头不正确。");

                // 456 配额用尽与错误脱敏
                const string secret = "deepl-leak-check-999";
                using var quotaExhausted = new DeepLTranslator(settings, secret, Handler(_ =>
                    Task.FromResult(Json("""{"message":"deepl-leak-check-999"}""", (HttpStatusCode)456))));
                var error = await ThrowsAsync<TranslationProviderException>(() =>
                    quotaExhausted.TranslateAsync(new("テスト", ""), null, default));
                Check(error.Message.Contains("456", StringComparison.Ordinal) &&
                    !error.ToString().Contains(secret, StringComparison.Ordinal),
                    "DeepL 错误未脱敏或缺少 456 提示。");
            });
        });

        test("TASK-037 百度翻译 MD5 签名、多行拼接、术语保护与 54003 限流重试", () =>
        {
            RunAsync(async () =>
            {
                int calls = 0;
                string? lastForm = null;
                var settings = new TranslationSettings
                {
                    PresetId = "baidu",
                    BaseUrl = "https://fanyi-api.baidu.com",
                    AppId = "20260001",
                    TargetLanguage = "zh-Hant",
                    GlossaryPlaceholderProtection = true
                };
                using var translator = new BaiduTranslator(settings, "baidu-secret-88", Handler(async req =>
                {
                    calls++;
                    lastForm = await req.Content!.ReadAsStringAsync();
                    Check(req.RequestUri!.AbsoluteUri == "https://fanyi-api.baidu.com/api/trans/vip/translate",
                        "百度接口默认路径规范化错误。");
                    if (calls == 1)
                        return Json("""{"error_code":"54003","error_msg":"Invalid Access Limit"}""");

                    var pairs = ParseForm(lastForm);
                    string expectedSign = BaiduTranslator.ComputeSign("20260001", pairs["q"], "123456", "baidu-secret-88");
                    Check(pairs["appid"] == "20260001" && pairs["to"] == "cht" && pairs["salt"] == "123456" &&
                        pairs["sign"] == expectedSign, "百度翻译 MD5 签名或语种映射错误。");
                    var lines = pairs["q"].Split('\n').Select(line => new { src = line, dst = "譯:" + line }).ToArray();
                    return Json(JsonSerializer.Serialize(new { trans_result = lines }));
                }), () => "123456");

                string result = await translator.TranslateAsync(
                    new("アトリ\n二行目", "夏生", null, [new("アトリ", "亞托莉")]), null, default);
                Check(calls == 2 && result == "譯:亞托莉\n譯:二行目", "百度限流重试、多行拼接或术语还原失败：" + result);

                // 52003 鉴权错误脱敏
                const string secret = "baidu-secret-do-not-leak";
                using var badAuth = new BaiduTranslator(settings, secret, Handler(_ =>
                    Task.FromResult(Json("""{"error_code":"52003","error_msg":"baidu-secret-do-not-leak"}"""))));
                var err = await ThrowsAsync<TranslationProviderException>(() =>
                    badAuth.TranslateAsync(new("テスト", ""), null, default));
                Check(err.Message.Contains("52003", StringComparison.Ordinal) &&
                    !err.ToString().Contains(secret, StringComparison.Ordinal),
                    "百度错误未脱敏。");
            });
        });

        test("TASK-037 腾讯翻译 TC3-HMAC-SHA256 签名、术语保护与限流重试", () =>
        {
            RunAsync(async () =>
            {
                int calls = 0;
                var fixedTime = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
                var settings = new TranslationSettings
                {
                    PresetId = "tencent",
                    BaseUrl = "https://tmt.tencentcloudapi.com",
                    AppId = "AKID-TEST-001",
                    Region = "ap-tokyo",
                    TargetLanguage = "en",
                    GlossaryPlaceholderProtection = true
                };
                using var translator = new TencentTranslator(settings, "TENCENT-SECRET-KEY", Handler(async req =>
                {
                    calls++;
                    byte[] rawBody = await req.Content!.ReadAsByteArrayAsync();
                    string expectedAuth = TencentTranslator.BuildTc3Authorization(req.RequestUri!, "AKID-TEST-001", "TENCENT-SECRET-KEY", rawBody, fixedTime);
                    string actualAuth = req.Headers.GetValues("Authorization").Single();
                    Check(actualAuth == expectedAuth &&
                        req.Headers.GetValues("X-TC-Action").Single() == "TextTranslate" &&
                        req.Headers.GetValues("X-TC-Version").Single() == "2018-03-21" &&
                        req.Headers.GetValues("X-TC-Region").Single() == "ap-tokyo" &&
                        req.Headers.GetValues("X-TC-Timestamp").Single() == fixedTime.ToUnixTimeSeconds().ToString(),
                        "腾讯 TMT TC3 签名或请求头不正确。");

                    if (calls == 1)
                        return Json("""{"Response":{"Error":{"Code":"RequestLimitExceeded","Message":"rate limited"}}}""");

                    using var payload = JsonDocument.Parse(rawBody);
                    string sourceText = payload.RootElement.GetProperty("SourceText").GetString()!;
                    Check(payload.RootElement.GetProperty("Target").GetString() == "en", "腾讯目标语种映射错误。");
                    return Json(JsonSerializer.Serialize(new { Response = new { TargetText = "Hello " + sourceText } }));
                }), () => fixedTime);

                string result = await translator.TranslateAsync(
                    new("アトリ", "夏生", null, [new("アトリ", "ATRI")]), null, default);
                Check(calls == 2 && result == "Hello ATRI", "腾讯限流重试或术语还原失败：" + result);

                // 鉴权失败脱敏
                const string secret = "tencent-secret-do-not-leak";
                using var badAuth = new TencentTranslator(settings, secret, Handler(_ =>
                    Task.FromResult(Json("""{"Response":{"Error":{"Code":"AuthFailure.SignatureFailure","Message":"tencent-secret-do-not-leak"}}}"""))));
                var err = await ThrowsAsync<TranslationProviderException>(() =>
                    badAuth.TranslateAsync(new("テスト", ""), null, default));
                Check(err.Message.Contains("AuthFailure.SignatureFailure", StringComparison.Ordinal) &&
                    !err.ToString().Contains(secret, StringComparison.Ordinal),
                    "腾讯错误未脱敏。");
            });
        });

        test("TASK-037 多后端 DPAPI 密钥隔离保存、旧配置升级保留与并发批翻", () =>
        {
            string settingsPath = Path.Combine(work, "multi-provider", "Data", "translator-settings.json");
            var store = new TranslationSettingsStore(settingsPath);

            // 1. 模拟一期已保存的 DeepSeek OpenAI 兼容配置（无 savedProviders 字段）
            var phase1 = store.Save(new TranslationSettings
            {
                PresetId = "openai-compatible",
                BaseUrl = "https://api.deepseek.com/v1",
                Model = "deepseek-chat"
            }, "sk-deepseek-key");

            // 2. 切到 DeepL Free 并保存 DeepL 密钥
            var deepl = store.Save(phase1 with
            {
                PresetId = "deepl-free",
                BaseUrl = "https://api-free.deepl.com/v2",
            }, "deepl-key-free");

            // 3. 切到百度并保存 AppID + SecretKey
            var baidu = store.Save(deepl with
            {
                PresetId = "baidu",
                BaseUrl = "https://fanyi-api.baidu.com/api/trans/vip/translate",
                AppId = "baidu-app-99"
            }, "baidu-secret-99");

            // 4. 切到腾讯并保存 SecretId + SecretKey + Region
            var tencent = store.Save(baidu with
            {
                PresetId = "tencent",
                BaseUrl = "https://tmt.tencentcloudapi.com",
                AppId = "AKID-99",
                Region = "ap-shanghai"
            }, "tencent-secret-99");

            string rawJson = File.ReadAllText(settingsPath);
            Check(!rawJson.Contains("sk-deepseek-key", StringComparison.Ordinal) &&
                !rawJson.Contains("deepl-key-free", StringComparison.Ordinal) &&
                !rawJson.Contains("baidu-secret-99", StringComparison.Ordinal) &&
                !rawJson.Contains("tencent-secret-99", StringComparison.Ordinal),
                "配置文件中出现了明文密钥。");

            var loaded = store.Load();
            Check(TranslationSettingsStore.GetApiKeyForEndpoint(loaded, "https://api.deepseek.com/v1", "openai-compatible") == "sk-deepseek-key" &&
                TranslationSettingsStore.GetApiKeyForEndpoint(loaded, "https://api-free.deepl.com/v2", "deepl-free") == "deepl-key-free" &&
                TranslationSettingsStore.GetApiKeyForEndpoint(loaded, "https://fanyi-api.baidu.com/api/trans/vip/translate", "baidu") == "baidu-secret-99" &&
                TranslationSettingsStore.GetApiKeyForEndpoint(loaded, "https://tmt.tencentcloudapi.com", "tencent") == "tencent-secret-99",
                "多后端切换后既有 DPAPI 密钥未能独立保留或按源读取。");

            // 5. 传统机翻批量翻译即使 ContextWindow > 0 也允许并发执行
            RunAsync(async () =>
            {
                int inFlight = 0, peak = 0;
                using var barrier = new SemaphoreSlim(0);
                var lines = Enumerable.Range(0, 3).Select(i => new DialogueLine
                {
                    Id = "mt-" + i, SourceScript = "s.ks", SourceLine = i + 1, Original = "原文" + i, Kind = "dialogue"
                }).ToArray();
                var mtSettings = new TranslationSettings
                {
                    PresetId = "deepl-free", BaseUrl = "https://api-free.deepl.com/v2",
                    ContextWindow = 5, MaxConcurrency = 3
                };
                using var mtTranslator = new DeepLTranslator(mtSettings, "key", Handler(async _ =>
                {
                    int current = Interlocked.Increment(ref inFlight);
                    int observed;
                    do { observed = Volatile.Read(ref peak); }
                    while (current > observed && Interlocked.CompareExchange(ref peak, current, observed) != observed);
                    if (current == 3) barrier.Release(3);
                    await barrier.WaitAsync(TimeSpan.FromSeconds(2));
                    Interlocked.Decrement(ref inFlight);
                    return Json("""{"translations":[{"text":"OK"}]}""");
                }));
                var saved = new ConcurrentDictionary<string, string>();
                using var batch = new BatchTranslationSession(lines, lines, mtSettings, mtTranslator,
                    _ => null, (line, text) => { saved[line.Id] = text; return Task.CompletedTask; });
                await batch.RunAsync();
                Check(saved.Count == 3 && peak >= 2, $"传统机翻批翻未能绕过 LLM 上下文串行限制（peak={peak}）。");
            });
        });

        test("TASK-037 导出台词可选附带辅助译文且默认关闭保持原样", () =>
        {
            string projRoot = Directory.CreateDirectory(Path.Combine(work, "export-aux")).FullName;
            var project = new ProjectSession
            {
                Root = projRoot,
                Document = new() { Engine = "Kirikiri / XP3", Title = "ExportSample" },
                Lines =
                [
                    new DialogueLine
                    {
                        Id = "line-0", SourceScript = "a.ks", SourceLine = 1, Original = "おはよう", Speaker = "夏生", Kind = "dialogue",
                        OriginalLanguage = "ja",
                        PatchReadings = [new("早上好（官方）", "夏生", "a.ks", "s[1]", 1, "内嵌多语槽位") { Language = "zh-Hans" }]
                    },
                    new DialogueLine
                    {
                        Id = "line-1", SourceScript = "a.ks", SourceLine = 2, Original = "こんにちは", Speaker = "亚托莉", Kind = "dialogue"
                    }
                ]
            };
            var store = new AuxiliaryTranslationStore(project);
            store.Save(project.Lines[0], "zh-Hans", "早安（辅助）", "DeepL Free", "deepl-free");
            store.Save(project.Lines[1], "zh-Hans", "你好（辅助）", "DeepL Free", "deepl-free");
            store.Save(project.Lines[1], "en", "Hello (Aux)", "DeepL Free", "deepl-free");
            var snapshot = store.Load();

            // 默认不附带辅助译文：完全不含“辅助译文”字样，文件名保持原样
            Check(MainWindow.DialogueExportFileName("ExportSample", null) == "ExportSample_台词.txt", "默认导出文件名发生意外变化。");
            var plainRows = MainWindow.DialogueExportRows(project, patch: false, route: null, language: null).ToArray();
            Check(plainRows.Length == 2 && plainRows.All(r => !r.Contains("辅助译文", StringComparison.Ordinal)),
                "默认导出台词泄露了辅助译文。");

            // 勾选附带辅助译文（简体中文）
            Check(MainWindow.DialogueExportFileName("ExportSample", null, "zh-Hans") == "ExportSample_台词_附辅助译文_简体中文.txt",
                "附带辅助译文的文件名不符合预期。");
            var auxRows = MainWindow.DialogueExportRows(project, patch: false, route: null, language: null, snapshot, "zh-Hans").ToArray();
            Check(auxRows.Length == 2 &&
                auxRows[0].Contains("辅助译文 [简体中文]　早安（辅助）", StringComparison.Ordinal) &&
                auxRows[1].Contains("辅助译文 [简体中文]　你好（辅助）", StringComparison.Ordinal) &&
                !auxRows[1].Contains("Hello (Aux)", StringComparison.Ordinal),
                "附带辅助译文导出内容错误。");

            // 切换目标语种为英文时只附带英文辅助译文，不混入中文
            var enRows = MainWindow.DialogueExportRows(project, patch: false, route: null, language: null, snapshot, "en").ToArray();
            Check(!enRows[0].Contains("辅助译文", StringComparison.Ordinal) &&
                enRows[1].Contains("辅助译文 [英语]　Hello (Aux)", StringComparison.Ordinal),
                "按语种导出辅助译文时发生了语种串用。");
        });

        test("TASK-037 MyMemory 免密钥翻译、长文本分块、术语保护与额度耗尽提示", () =>
        {
            RunAsync(async () =>
            {
                var queries = new List<string>();
                var settings = new TranslationSettings
                {
                    PresetId = "mymemory",
                    BaseUrl = "https://api.mymemory.translated.net/get",
                    TargetLanguage = "zh-Hans",
                    GlossaryPlaceholderProtection = true
                };
                using var translator = new MyMemoryTranslator(settings, Handler(req =>
                {
                    string q = req.RequestUri!.Query;
                    queries.Add(q);
                    var pairs = ParseForm(q.TrimStart('?'));
                    Check(!pairs.ContainsKey("de"), "未填联系邮箱时不应发送 de 参数。");
                    string text = pairs["q"];
                    return Task.FromResult(Json(JsonSerializer.Serialize(new
                    {
                        responseData = new { translatedText = "译:" + text.Replace("'", "&#39;", StringComparison.Ordinal) },
                        quotaFinished = false,
                        responseStatus = 200
                    })));
                }));

                await translator.TestConnectionAsync(default);
                string single = await translator.TranslateAsync(
                    new("アトリ's 物語", "夏生", null, [new("アトリ", "亚托莉")]), null, default);
                Check(single == "译:亚托莉's 物語", "MyMemory 术语还原或 HTML 解码失败：" + single);
                Check(queries[0].Contains("langpair=en%7Czh-CN", StringComparison.Ordinal) &&
                    queries[1].Contains("langpair=ja%7Czh-CN", StringComparison.Ordinal),
                    "MyMemory 语言对推断错误。");

                // 超过 450 UTF-8 字节的长句自动分段，不截断术语占位符
                string longSentence = string.Concat(Enumerable.Repeat("アトリの長い物語が続いている。", 20));
                int beforeChunks = queries.Count;
                string longResult = await translator.TranslateAsync(
                    new(longSentence, "旁白", null, [new("アトリ", "亚托莉")]), null, default);
                Check(queries.Count - beforeChunks >= 2 &&
                    !longResult.Contains("BBTRM", StringComparison.OrdinalIgnoreCase) &&
                    longResult.Contains("亚托莉", StringComparison.Ordinal),
                    "MyMemory 长句分段或占位符还原失败。");

                // 选填邮箱携带 de 参数 + 额度耗尽返回友好提示
                using var quotaExhausted = new MyMemoryTranslator(settings with { AppId = "user@example.com" }, Handler(req =>
                {
                    Check(req.RequestUri!.Query.Contains("de=user%40example.com", StringComparison.Ordinal),
                        "填写可选邮箱时未附带 de 参数。");
                    return Task.FromResult(Json("""{"responseData":{"translatedText":""},"quotaFinished":true,"responseStatus":429}"""));
                }));
                var err = await ThrowsAsync<TranslationProviderException>(() =>
                    quotaExhausted.TranslateAsync(new("テスト", ""), null, default));
                Check(err.Message.Contains("免费额度已用完", StringComparison.Ordinal), "MyMemory 额度耗尽提示不正确：" + err.Message);

                // 目标为英文时连接测试使用 ja|en，避免 en|en 报错
                using var enTest = new MyMemoryTranslator(settings with { TargetLanguage = "en" }, Handler(req =>
                {
                    Check(req.RequestUri!.Query.Contains("langpair=ja%7Cen", StringComparison.Ordinal),
                        "目标为英语时测试连接未切换源语种。");
                    return Task.FromResult(Json("""{"responseData":{"translatedText":"Good morning"},"quotaFinished":false,"responseStatus":200}"""));
                }));
                await enTest.TestConnectionAsync(default);
            });
        });

        test("TASK-037 LibreTranslate 免密接口、可选 Key、繁中回退与术语保护", () =>
        {
            RunAsync(async () =>
            {
                int translateCalls = 0;
                var settings = new TranslationSettings
                {
                    PresetId = "libretranslate",
                    BaseUrl = "http://127.0.0.1:5000/translate",
                    TargetLanguage = "zh-Hant",
                    GlossaryPlaceholderProtection = true
                };
                using var translator = new LibreTranslateTranslator(settings, "", Handler(async req =>
                {
                    if (req.Method == HttpMethod.Get)
                    {
                        Check(req.RequestUri!.AbsoluteUri == "http://127.0.0.1:5000/languages", "LibreTranslate 语言列表地址规范化错误。");
                        return Json("""[{"code":"ja","name":"Japanese"},{"code":"zh","name":"Chinese"}]""");
                    }
                    translateCalls++;
                    string body = await req.Content!.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(body);
                    Check(!doc.RootElement.TryGetProperty("api_key", out _), "免密模式不应携带 api_key 字段。");
                    string target = doc.RootElement.GetProperty("target").GetString()!;
                    if (target == "zt")
                        return Json("""{"error":"zt is not supported"}""", HttpStatusCode.BadRequest);
                    string q = doc.RootElement.GetProperty("q").GetString()!;
                    return Json(JsonSerializer.Serialize(new { translatedText = "LT:" + q }));
                }));

                await translator.TestConnectionAsync(default);
                string result = await translator.TranslateAsync(
                    new("アトリへ", "夏生", null, [new("アトリ", "亞托莉")]), null, default);
                Check(translateCalls == 2 && result == "LT:亞托莉へ", "LibreTranslate 繁中回退或术语还原失败：" + result);

                // 可选 API Key 模式
                using var withKey = new LibreTranslateTranslator(settings with { TargetLanguage = "zh-Hans" }, "lt-opt-key", Handler(async req =>
                {
                    string body = await req.Content!.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(body);
                    Check(doc.RootElement.GetProperty("api_key").GetString() == "lt-opt-key", "可选 API Key 未写入请求体。");
                    return Json("""{"translatedText":"带Key译文"}""");
                }));
                Check(await withKey.TranslateAsync(new("テスト", ""), null, default) == "带Key译文", "LibreTranslate 可选 Key 翻译失败。");
            });
        });
    }

    internal static void RunDesktop(string root, Action<string, Action> test, Action<Task> pump)
    {
        test("TASK-037 WPF 设置页切换 DeepL / 百度 / 腾讯、保留 OpenAI 密钥并执行 DeepL 翻译", () =>
        {
            using var deeplServer = new LoopbackDeepLServer();
            string home = Directory.CreateDirectory(Path.Combine(root, "task037-desktop")).FullName;
            var project = new ProjectSession
            {
                Root = Directory.CreateDirectory(Path.Combine(home, "result")).FullName,
                Document = new() { Engine = "Kirikiri / XP3", Title = "phase2-ui", SourceRoot = Directory.CreateDirectory(Path.Combine(home, "source")).FullName },
                Lines =
                [
                    new DialogueLine { Id = "p2-0", SourceScript = "s.ks", SourceLine = 1, Original = "アトリおはよう", Speaker = "夏生", Kind = "dialogue" }
                ]
            };
            ScenarioText.Save(project, project.Lines);
            ProjectRepository.WriteAssetIndex(project);
            DataJson.Save(project.ProjectFile, project.Document);
            TranslationSettingsStore.SaveProjectGlossary(project, [new("アトリ", "亚托莉")]);

            string settingsFile = Path.Combine(home, "Data", "settings.json");
            var window = new MainWindow(true, settingsFile) { ShowActivated = false, ShowInTaskbar = false };
            try
            {
                window.Show();
                pump(window.OpenProjectAsync(project.Root));

                // 默认导出附带辅助译文开关为未勾选
                var exportAuxBox = Get<CheckBox>(window, "ExportIncludeAuxBox");
                Check(exportAuxBox.IsChecked != true, "导出台词附带辅助译文开关应默认关闭。");

                // 1. 先保存一套 OpenAI 兼容配置 + 密钥
                Click(window, "NavTranslationSettings");
                var page = Get<FrameworkElement>(window, "TranslationSettingsView");
                var preset = Get<ComboBox>(page, "TranslationPresetBox");
                var url = Get<TextBox>(page, "TranslationBaseUrlBox");
                var key = Get<PasswordBox>(page, "TranslationApiKeyBox");
                var model = Get<TextBox>(page, "TranslationModelBox");

                preset.SelectedValue = "openai-compatible";
                url.Text = "https://api.deepseek.com/v1";
                model.Text = "deepseek-chat";
                key.Password = "sk-keep-me-safe";
                Click(page, "TranslationSaveSettingsButton");
                Check(Get<TextBlock>(page, "TranslationSaveStatusLabel").Text.Contains("已保存", StringComparison.Ordinal),
                    "OpenAI 配置未能保存。");

                // 2. 切到 MyMemory / LibreTranslate / 百度 / 腾讯验证字段动态切换与零配置体验
                preset.SelectedValue = "mymemory";
                Check(Get<FrameworkElement>(page, "TranslationApiKeySection").Visibility == Visibility.Collapsed &&
                    Get<FrameworkElement>(page, "TranslationModelRow").Visibility == Visibility.Collapsed &&
                    Get<Button>(page, "TranslationFetchModelsButton").Visibility == Visibility.Collapsed &&
                    Get<FrameworkElement>(page, "TranslationProviderHint").Visibility == Visibility.Visible &&
                    Get<CheckBox>(page, "TranslationGlossaryProtectionBox").Visibility == Visibility.Visible &&
                    url.Text == "https://api.mymemory.translated.net/get",
                    "切换 MyMemory 免密预设时表单字段或默认地址不正确。");
                Click(page, "TranslationSaveSettingsButton");
                Check(Get<TextBlock>(page, "TranslationSaveStatusLabel").Text.Contains("已保存", StringComparison.Ordinal),
                    "MyMemory 零输入直接保存失败。");

                preset.SelectedValue = "libretranslate";
                Check(Get<FrameworkElement>(page, "TranslationApiKeySection").Visibility == Visibility.Visible &&
                    Get<FrameworkElement>(page, "TranslationAppIdRow").Visibility == Visibility.Collapsed &&
                    Get<FrameworkElement>(page, "TranslationProviderHint").Visibility == Visibility.Visible &&
                    url.Text == "http://127.0.0.1:5000",
                    "切换 LibreTranslate 免密预设时表单字段或默认地址不正确。");

                preset.SelectedValue = "baidu";
                Check(Get<FrameworkElement>(page, "TranslationAppIdRow").Visibility == Visibility.Visible &&
                    Get<FrameworkElement>(page, "TranslationRegionPanel").Visibility == Visibility.Collapsed &&
                    Get<FrameworkElement>(page, "TranslationModelRow").Visibility == Visibility.Collapsed &&
                    Get<CheckBox>(page, "TranslationGlossaryProtectionBox").Visibility == Visibility.Visible,
                    "切换百度预设时表单字段显隐不正确。");

                preset.SelectedValue = "tencent";
                Check(Get<FrameworkElement>(page, "TranslationAppIdRow").Visibility == Visibility.Visible &&
                    Get<FrameworkElement>(page, "TranslationRegionPanel").Visibility == Visibility.Visible,
                    "切换腾讯预设时未显示地域下拉框。");

                // 3. 切到 DeepL Free 并使用回环服务测试连接、保存并翻译单句
                preset.SelectedValue = "deepl-free";
                Check(Get<FrameworkElement>(page, "TranslationAppIdRow").Visibility == Visibility.Collapsed &&
                    Get<FrameworkElement>(page, "TranslationModelRow").Visibility == Visibility.Collapsed &&
                    Get<Button>(page, "TranslationFetchModelsButton").Visibility == Visibility.Collapsed &&
                    Get<TextBlock>(page, "ApiKeyLabel").Text.Contains("DeepL", StringComparison.Ordinal),
                    "切换 DeepL 预设时表单字段不正确。");
                url.Text = deeplServer.RootUrl;
                key.Password = LoopbackDeepLServer.Key;
                Click(page, "TranslationTestButton");
                Wait(pump, () => deeplServer.UsageCalls == 1 &&
                    Get<TextBlock>(page, "TranslationStatusLabel").Text.Contains("成功", StringComparison.Ordinal),
                    "DeepL 回环连接测试未通过。");
                Click(page, "TranslationSaveSettingsButton");
                Check(Get<TextBlock>(page, "TranslationSaveStatusLabel").Text.Contains("已保存", StringComparison.Ordinal),
                    "DeepL 配置未能保存。");

                // 4. 切回 OpenAI 兼容，确认之前的 DeepSeek 地址、模型与已保存密钥提示自动恢复
                preset.SelectedValue = "openai-compatible";
                Check(url.Text == "https://api.deepseek.com/v1" && model.Text == "deepseek-chat" &&
                    Get<FrameworkElement>(page, "TranslationSavedKeyHint").Visibility == Visibility.Visible,
                    "切回 OpenAI 兼容时未能恢复已保存的 DeepSeek 地址、模型与密钥状态。");

                // 切回 DeepL 并直接返回结果页（保留已保存的 DeepL 生效配置）
                Click(window, "BackToTranslationResults");
                Click(window, "StoryFilterButton");
                var list = Get<ListBox>(window, "StoryList");
                list.SelectedIndex = 0;
                Wait(pump, () => Get<Button>(window, "AuxTranslateButton").IsEnabled, "原文行未就绪。");
                Click(window, "AuxTranslateButton");
                Wait(pump, () => Get<FrameworkElement>(window, "AuxTranslationArea").Visibility == Visibility.Visible &&
                    Get<TextBox>(window, "AuxTranslationPreview").Text == "DeepL:亚托莉早安",
                    "DeepL 单句翻译或术语占位符还原失败。");
                Check(Get<TextBlock>(window, "AuxTranslationTitle").Text.Contains("DeepL Free", StringComparison.Ordinal),
                    "辅助译文标题未标注 DeepL Free。");
            }
            finally { window.Close(); }
        });
    }

    private static void RunAsync(Func<Task> action) => action().WaitAsync(TestTimeout).GetAwaiter().GetResult();

    private static HttpMessageHandler Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) => new StubHandler(respond);

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static Dictionary<string, string> ParseForm(string form)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string part in form.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string k = Uri.UnescapeDataString(part[..eq].Replace('+', ' '));
            string v = Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
            result[k] = v;
        }
        return result;
    }

    private static async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T ex) { return ex; }
        throw new InvalidDataException("Expected exception " + typeof(T).Name);
    }

    private static T Get<T>(FrameworkElement parent, string name) where T : DependencyObject =>
        parent.FindName(name) is T value ? value : throw new InvalidDataException("缺少控件 " + name);

    private static void Click(FrameworkElement parent, string name) =>
        Get<Button>(parent, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Wait(Action<Task> pump, Func<bool> predicate, string message)
    {
        async Task Poll()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!predicate() && sw.Elapsed < TimeSpan.FromSeconds(8)) await Task.Delay(15);
            Check(predicate(), message);
        }
        pump(Poll());
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request);
    }

    private sealed class LoopbackDeepLServer : IDisposable
    {
        internal const string Key = "deepl-loopback-key";
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentBag<Task> _clients = [];
        private readonly Task _worker;
        private int _usageCalls;

        internal LoopbackDeepLServer()
        {
            _listener.Start();
            _worker = ListenAsync();
        }

        internal string RootUrl => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/v2";
        internal int UsageCalls => Volatile.Read(ref _usageCalls);

        private async Task ListenAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                    _clients.Add(HandleAsync(await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false)));
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (SocketException) when (_stop.IsCancellationRequested) { }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var token = _stop.Token;
                    using var stream = client.GetStream();
                    var header = new List<byte>();
                    var one = new byte[1];
                    while (header.Count < 16384 && await stream.ReadAsync(one, token).ConfigureAwait(false) == 1)
                    {
                        header.Add(one[0]);
                        if (header.Count >= 4 && header[^4] == 13 && header[^3] == 10 && header[^2] == 13 && header[^1] == 10) break;
                    }
                    var lines = Encoding.ASCII.GetString(header.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length == 0) return;
                    if (!lines.Contains("Authorization: DeepL-Auth-Key " + Key, StringComparer.OrdinalIgnoreCase))
                    {
                        await ReplyAsync(stream, "403 Forbidden", "{}", token).ConfigureAwait(false);
                        return;
                    }
                    if (lines[0].StartsWith("GET /v2/usage ", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref _usageCalls);
                        await ReplyAsync(stream, "200 OK", """{"character_count":10,"character_limit":500000}""", token).ConfigureAwait(false);
                        return;
                    }
                    if (lines[0].StartsWith("POST /v2/translate ", StringComparison.Ordinal))
                    {
                        byte[] body = await ReadBodyAsync(stream, lines, token).ConfigureAwait(false);
                        using var doc = JsonDocument.Parse(body);
                        string sent = doc.RootElement.GetProperty("text")[0].GetString()!;
                        string translated = "DeepL:" + sent.Replace("おはよう", "早安", StringComparison.Ordinal);
                        string reply = JsonSerializer.Serialize(new { translations = new[] { new { text = translated } } });
                        await ReplyAsync(stream, "200 OK", reply, token).ConfigureAwait(false);
                        return;
                    }
                    await ReplyAsync(stream, "404 Not Found", "{}", token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
            }
        }

        private static async Task<byte[]> ReadBodyAsync(NetworkStream stream, string[] headers, CancellationToken token)
        {
            string? lenLine = headers.FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
            if (lenLine != null && int.TryParse(lenLine["Content-Length:".Length..].Trim(), out int len) && len > 0)
            {
                byte[] body = new byte[len];
                await stream.ReadExactlyAsync(body, token).ConfigureAwait(false);
                return body;
            }
            using var ms = new MemoryStream();
            while (true)
            {
                string sizeLine = await ReadLineAsync(stream, token).ConfigureAwait(false);
                int chunkSize = int.Parse(sizeLine.Split(';')[0].Trim(), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
                if (chunkSize == 0)
                {
                    await ReadLineAsync(stream, token).ConfigureAwait(false);
                    return ms.ToArray();
                }
                byte[] chunk = new byte[chunkSize];
                await stream.ReadExactlyAsync(chunk, token).ConfigureAwait(false);
                ms.Write(chunk);
                await ReadLineAsync(stream, token).ConfigureAwait(false);
            }
        }

        private static async Task<string> ReadLineAsync(NetworkStream stream, CancellationToken token)
        {
            var buf = new List<byte>();
            var one = new byte[1];
            while (await stream.ReadAsync(one, token).ConfigureAwait(false) == 1)
            {
                if (one[0] == 10 && buf.Count > 0 && buf[^1] == 13)
                    return Encoding.ASCII.GetString(buf.ToArray(), 0, buf.Count - 1);
                buf.Add(one[0]);
            }
            return Encoding.ASCII.GetString(buf.ToArray());
        }

        private static async Task ReplyAsync(NetworkStream stream, string status, string body, CancellationToken token)
        {
            byte[] payload = Encoding.UTF8.GetBytes(body);
            byte[] head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(head, token).ConfigureAwait(false);
            await stream.WriteAsync(payload, token).ConfigureAwait(false);
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _worker.GetAwaiter().GetResult();
            Task.WhenAll(_clients).GetAwaiter().GetResult();
            _stop.Dispose();
        }
    }
}

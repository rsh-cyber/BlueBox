using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Controls;
using System.Xml.Linq;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task051LocalEngineUiTests;
using EngineFixture = Task051LocalEngineUiTests.Fixture;

internal static class Task057TelemetryRecipeAndTitleTests
{
    private const string RecipeName = "LiveMaker VFF + LiveNovel LSB + Gale 图像";
    // The complete public-facing recipe fields from LE-20261206-BA53AF.
    private const string RecipeSummary = "LiveMaker/GaleLive：资源封包在 PE 覆盖区（首 4 字节 'vff\\0'），剧本为编译态 TpWord，图像为 GraphicsGale Gale105/106；三者均可完整还原。";
    private const string RecipeNotes = "1) 归档：MZ 末尾 2 字节 6C 76('lv')，末 6..末 3 字节 u32 LE 为 base；base 处 76 66('vf') + u32 版本 + u32 条数。" +
        "2) 文件名表：u32 长度 + cp932，逐字节 XOR 密钥流 key=((key<<2)+key+0x75D6EE39)&0xFFFFFFFF，整表连续。" +
        "3) 偏移表：条数+1 个 u32 LE，用独立同种子密钥流每 4 字节一个 key 小端 XOR。" +
        "4) 之后是条数字节 compress_type(0=zlib,1=原样) + u32 unk1 + u32 checksum + 字节 encrypt_flag；载荷按 offsets 取。" +
        "5) .gal（GraphicsGale Gale105/106）：'Gale10x(' + u32 40 + u32 版本 + w/h/bpp + 帧数 + 20B；帧含层数与尺寸，bpp≤8 时带 1<<bpp 组调色板；层 = 名 + u32 压缩长度 + deflate 数据。" +
        "6) 层像素两种布局：a) 裸位图，行距 = w*bpp/8 向上对齐 4 字节；b) 16x16 块流，每块 8 字节描述符(int32 kind, int32 param)，kind -1/0 为该块裸数据紧随表后，kind -2 表示复用已解出的第 param 块。" +
        "7) .lsb 正文：LiveNovel 编译态 TpWord，每字符 15 字节 = 0x01 + link_name(u32 长度+字节) + u32 text_speed + u16 ch + i32 decorator；ch 把两字节 cp932 以大端装入 u16 再按小端落盘，故两字节相反（です 存为 C5 82 B7 82）；0x03 换行、0x02 行属性、0x06 事件串，【名前】行为说话人标签。";
    private static readonly string[] Companions = ["live.dll", "live.lpb", "*.lsb", "*.gal", "TpWord"];

    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "task057-telemetry")).FullName;
        test("TASK-057 真实 yi3 配方字段经隔离签章、重新确认与本地入队", () =>
        {
            var (fixture, record) = SignedYi3(work, "recipe-core");
            var preview = TelemetrySanitizer.CreateLocalEngineRecipe(fixture.Store, record.Id);
            byte[] wire = TelemetrySanitizer.ValidateAndSerialize(preview);
            VerifyYi3Payload(TelemetrySanitizer.ReadValidated(wire));
            var submitted = TelemetrySanitizer.ConfirmLocalEngineRecipe(fixture.Store, record.Id, preview, "已复核格式说明。");
            var outbox = new TelemetryOutbox(PortableRoot(fixture));
            Check(submitted.EventId == preview.EventId && JsonElement.DeepEquals(submitted.Payload, preview.Payload) &&
                submitted.UserNote == "已复核格式说明。" && outbox.EnqueueRecipe(submitted), "已审核配方未保持原载荷、附言或有效本地回执。");
            string queued = outbox.ReadPendingJson(submitted.EventId) ?? throw new InvalidDataException("未找到已确认的待发配方。");
            VerifyYi3Payload(TelemetrySanitizer.ReadValidated(Encoding.UTF8.GetBytes(queued)));
            Check(Encoding.UTF8.GetString(TelemetrySanitizer.ValidateAndSerialize(submitted)) == queued, "入队后待发内容发生变化。");
        });

        test("TASK-057 正常技术斜杠、文件名及文本转义可通过配方验证", () =>
        {
            var recipe = SafeRecipeJson();
            var payload = recipe["payload"]!;
            payload["summary"] = """LiveMaker/GaleLive、Gale105/106、w/h/bpp、w*bpp/8、-1/0、BGR/BGRA、live.lpb、*.gal、*.lsb""";
            payload["algorithmNotes"] = """字面量 'vff\0'，另有 \r、\n、\t、\x00、\r\n、\x00. 技术标识 system.ini。""";
            payload["companionHints"] = new JsonArray("live.dll", "live.lpb", "*.lsb", "*.gal", "TpWord", "system.ini");
            Check(Decode(recipe).Payload.GetProperty("companionHints").GetArrayLength() == 6, "有效技术表述或单段伴随项未保留。");
        });

        test("TASK-057 配方名称、标识、摘要和算法说明仍拦截路径、脚本、凭据及控制字符", () =>
        {
            string[] blocked = [
                @"D:\private\folder", "D:/private/folder", @"\\host\share", "//host/share", "/home/user/data", "/Users/user/data",
                "查看 /etc/private", "读取 /var/cache/data", "/tmp/data", "/opt/app/data", "/Volumes/share/data",
                "去 ../private.dat", @"走 ..\private.dat", "去 ./private.dat", @"走 .\private.dat",
                @"save\private.dat", @"foo\bar", @"sub\new.dat", @"sub\r.dat", @"sub\x00private.dat",
                "save/private.dat", "/data/private.dat", @"logs\$private.dat", @"logs\(private).dat", @"logs\ private.dat",
                "#!/bin/sh\nexit 0", "<script>f()</script>", "测试 ghp_example_only", "测试 sk-example-only",
                "测试 Bearer example-only", "测试 dpapi-hmac-sha256:example-only", "字段\u0001备注"
            ];
            if (Environment.UserName.Length >= 3) blocked = [.. blocked, $"记录 {Environment.UserName} 待验。"];
            foreach (string field in new[] { "name", "engineId", "summary", "algorithmNotes" })
                foreach (string value in blocked)
                {
                    var recipe = SafeRecipeJson();
                    recipe["payload"]![field] = value;
                    Reject(() => Decode(recipe), $"配方字段 {field} 接受了越界输入。");
                }
            var forged = SafeRecipeJson();
            forged["payload"]!["confirmSeal"] = "forged-local-seal";
            Reject(() => Decode(forged), "配方接受了私有签章字段。");
        });

        test("TASK-057 伴随提示只接受单段，技术标签与字节筛查维持原有隐私红线", () =>
        {
            foreach (string hint in new[] { "save/private.dat", "../private.dat", @"sub\private.dat", @"sub\n", "..", "sub..private", "<script>", "marker\u0001" })
            {
                var recipe = SafeRecipeJson();
                recipe["payload"]!["companionHints"] = new JsonArray(hint);
                Reject(() => Decode(recipe), "配方接受了路径型、脚本型或带控制字符的伴随项。");
            }
            var hidden = SafeRecipeJson();
            hidden["payload"]!["magicHex"] = "612f6200"; // a/b followed by a NUL. Recipe text and hex clues use separate rules.
            Reject(() => Decode(hidden), "十六进制中的相对路径逃过了已有筛查。");
            Check(TelemetrySanitizer.SanitizeTechnicalLabel("private.dat") == "", "技术标签开始接受普通文件名。");
        });

        test("TASK-057 未知识别依次取候选标题、试提标题和选择目录末级名称", () =>
        {
            var scan = Unknown();
            scan.Candidates = [new() { Title = " " }, new() { Title = "  作品甲\t第二章\r\n特别篇  " }, new() { Title = "次选" }];
            scan.TrialFolder = new() { Title = "试提作品" };
            scan.SelectedFolder = Path.Combine(work, "目录回退") + Path.DirectorySeparatorChar;
            Check(Title(TelemetrySanitizer.CreateUnknownEngine(scan)) == "作品甲 第二章 特别篇", "首选标题或空白折叠不正确。");
            scan.Candidates.Clear();
            Check(Title(TelemetrySanitizer.CreateUnknownEngine(scan)) == "试提作品", "遗漏试提标题。");
            scan.TrialFolder = new() { Title = "\t" };
            Check(Title(TelemetrySanitizer.CreateUnknownEngine(scan)) == "目录回退", "遗漏末级文件夹标题。");
        });

        test("TASK-057 未知引擎及提取异常的可选标题不参与技术指纹", () =>
        {
            var unknown = TelemetrySanitizer.CreateUnknownEngine(Unknown());
            var first = TelemetrySanitizer.CreateUnknownEngine(Unknown("作品甲"));
            var second = TelemetrySanitizer.CreateUnknownEngine(Unknown("作品乙"));
            Check(unknown.FingerprintHash == "749b3de70bd08b5c1f987c009ca8a391bf611a4d9ad9bd1a0d1fcc5b72fbb990",
                "无标题事件的技术指纹与 TASK-056 基线不一致。");
            Check(Title(unknown) == null && Title(first) == "作品甲" && Title(second) == "作品乙" &&
                unknown.FingerprintHash == first.FingerprintHash && first.FingerprintHash == second.FingerprintHash,
                "未知引擎标题缺失或破坏了跨作品聚合。");
            var different = Unknown("作品甲");
            different.ExtensionCounts[".dat"] = 2;
            Check(TelemetrySanitizer.CreateUnknownEngine(different).FingerprintHash != first.FingerprintHash, "技术特征变化未反映到指纹。");
            var plain = TelemetrySanitizer.CreateExtractFailure(Failure());
            var failureA = TelemetrySanitizer.CreateExtractFailure(Failure("  作品甲\t特别篇 "));
            var failureB = TelemetrySanitizer.CreateExtractFailure(Failure("作品乙"));
            Check(Title(plain) == null && Title(failureA) == "作品甲 特别篇" && Title(failureB) == "作品乙" &&
                plain.FingerprintHash == failureA.FingerprintHash && failureA.FingerprintHash == failureB.FingerprintHash,
                "提取异常标题没有正确清洗或进入了指纹。");
        });

        test("TASK-057 脏标题安全省略，长标题按 UTF-16 限长并保全代理对", () =>
        {
            string[] bad = [@"D:\private\name", "D:/private/name", @"\\server\share", "//server/share", "/Users/user/name",
                "/home/user/name", "/tmp/local-name", "../local-name", "名称 ghp_example_only", "名称 sk-example-only", "名\u0001称",
                new string('A', 130) + " github_pat_example_only", new string('A', 115) + " /optical"];
            if (Environment.UserName.Length >= 3) bad = [.. bad, $"{Environment.UserName} 的作品"];
            if (Environment.UserName.Length is >= 3 and <= 118)
                bad = [.. bad, new string('A', 119 - Environment.UserName.Length) + " " + Environment.UserName + "X"];
            foreach (string title in bad)
            {
                Check(Title(TelemetrySanitizer.CreateUnknownEngine(Unknown(title))) == null &&
                    Title(TelemetrySanitizer.CreateExtractFailure(Failure(title))) == null, "不安全的标题未被省略。");
            }
            string beforePair = new('A', 119);
            string fullPair = new string('B', 118) + "🎮";
            Check(Title(TelemetrySanitizer.CreateUnknownEngine(Unknown(beforePair + "🎮尾"))) == beforePair &&
                Title(TelemetrySanitizer.CreateExtractFailure(Failure(fullPair + "尾"))) == fullPair,
                "标题在代理对中间截断或错误丢弃了能完整保留的 emoji。");
        });

        test("TASK-057 两类事件的网络校验拒绝伪造标题，旧无标题队列仍可读取", () =>
        {
            foreach (var envelope in new[] { TelemetrySanitizer.CreateUnknownEngine(Unknown()), TelemetrySanitizer.CreateExtractFailure(Failure()) })
            {
                var original = JsonNode.Parse(TelemetrySanitizer.ValidateAndSerialize(envelope))!.AsObject();
                Check(Title(Decode(original)) == null, "旧队列的无标题事件未兼容。");
                foreach (var value in new JsonNode?[] { null, JsonValue.Create(10), JsonValue.Create(""), JsonValue.Create(" "),
                    JsonValue.Create(new string('A', 121)), JsonValue.Create("作品\n第二章"), JsonValue.Create("作品\t乙"),
                    JsonValue.Create(@"D:\private\file") })
                {
                    var forged = original.DeepClone();
                    forged["payload"]!["gameTitle"] = value;
                    Reject(() => Decode(forged), $"校验接受了非法 {envelope.Kind} 标题。");
                }
            }
        });

        test("TASK-057 Desktop 封包异常优先采用归属入口的标题并支持主入口回退", () =>
        {
            string source = Path.Combine(work, "chapter.dat");
            var owner = new GameCandidate { Root = work, Title = "附加作品", EngineId = "reallive", Packages = [source] };
            var game = new GameCandidate { Root = work, Title = "主作品", EngineId = "kirikiri", AdditionalEntrances = [owner] };
            var row = new PackageCoverage { Source = "chapter.dat", Format = "SEEN 场景表", Attempted = true };
            Check(Title(TelemetrySanitizer.CreateExtractFailure(DesktopTelemetry.ArchiveFailure(game, row))) == "附加作品",
                "封包事件遗漏归属入口标题。");
            owner.Title = "";
            Check(Title(TelemetrySanitizer.CreateExtractFailure(DesktopTelemetry.ArchiveFailure(game, row))) == "主作品" &&
                Title(TelemetrySanitizer.CreateExtractFailure(DesktopTelemetry.ExtractionException(game, new IOException()))) == "主作品",
                "缺少分入口标题回退或贯通到提取异常。");
        });

        test("TASK-057 真实 yi3 风格签章配方进入 WPF 明文预览回调", () =>
        {
            var (fixture, record) = SignedYi3(work, "recipe-wpf");
            UseWindow(fixture, window =>
            {
                var panel = Panel(window);
                using var handler = new OfflineHandler();
                window.CreateTelemetryHandler = () => handler;
                TelemetryEventEnvelope? reviewed = null;
                panel.ConfirmShareRecipe = (selected, json) =>
                {
                    if (selected.Id == record.Id) reviewed = TelemetrySanitizer.ReadValidated(Encoding.UTF8.GetBytes(json));
                    return (false, null);
                };
                Button share = OpenShare(window, pump);
                Click(share);
                Wait(pump, () => share.IsEnabled);
                Check(reviewed != null, "真实技术说明未进入 WPF 预览回调。");
                VerifyYi3Payload(reviewed!);
                Check(handler.Requests == 0 && !Directory.Exists(Path.Combine(PortableRoot(fixture), "Data", "telemetry")),
                    "关闭配方预览产生了投递或入队。");
            });
        });

        test("TASK-057 WPF 预览对隐私拦截及签章失效分别提示且隐藏私有值", () =>
        {
            const string privatePath = @"D:\private\recipe.dat";
            var invalid = SignedYi3(work, "recipe-private", "样本路径 " + privatePath);
            var unverified = SignedYi3(work, "recipe-bad-seal");
            CheckPreviewFailure(invalid.Fixture, "脱敏校验", privatePath, pump);
            CheckPreviewFailure(unverified.Fixture, "签章", unverified.Record.ConfirmSeal!, pump, () =>
            {
                string records = Path.Combine(PortableRoot(unverified.Fixture), "Data", "engine-library", "local-engines.jsonl");
                string json = File.ReadAllText(records).Replace(RecipeName, "被改动的配方", StringComparison.Ordinal);
                File.WriteAllText(records, json);
                Check(unverified.Fixture.Store.ReadConfirmed(CancellationToken.None).Count == 0, "篡改夹具仍通过签章校验。");
            });
        });

        test("TASK-057 设置与 1.1.0 更新记录明示可选游戏标题及隐私边界", () =>
        {
            string repo = RepositoryRoot();
            var blocks = XDocument.Load(Path.Combine(repo, "src", "BlueBox.Desktop", "TelemetrySettingsPanel.xaml")).Descendants()
                .Where(element => element.Name.LocalName == "TextBlock").Select(element => (string?)element.Attribute("Text")).OfType<string>().ToArray();
            Check(blocks.Any(text => text.Contains("游戏标题（可选", StringComparison.Ordinal) && text.Contains("扩展名统计", StringComparison.Ordinal)),
                "设置的采集范围缺少可选标题。");
            string excluded = blocks.Single(text => text.StartsWith("不附带本地绝对路径", StringComparison.Ordinal));
            Check(!excluded.Contains("游戏标题", StringComparison.Ordinal) &&
                new[] { "Windows 用户名", "素材文件", "剧情台词", "API Key", "本地签章", "发件箱预览" }
                    .All(term => excluded.Contains(term, StringComparison.Ordinal)), "设置的隐私说明过时或缺项。");
            byte[] bytes = File.ReadAllBytes(Path.Combine(repo, "docs", "更新记录.md"));
            string notes = new UTF8Encoding(false, true).GetString(bytes);
            int start = notes.IndexOf("## 1.1.0 正式版", StringComparison.Ordinal);
            Check(start >= 0 && bytes.Length <= 512 * 1024, "缺少 1.1.0 章节或更新记录超限。");
            string section = notes[start..].Split("\n### ", 3, StringSplitOptions.None)[1];
            Check(section.StartsWith("反馈与改进", StringComparison.Ordinal) && section.Contains("可附带游戏标题", StringComparison.Ordinal) &&
                new[] { "本地路径", "用户名", "素材", "台词", "密钥" }.All(term => section.Contains(term, StringComparison.Ordinal)),
                "发布说明没有如实披露可选标题或既有隐私边界。");
        });

        if (FindNode() is { } node)
            test("TASK-057 本地 Node Worker validateEvent 接受三种客户端 JSON", () => CheckWorkerContract(work, node));
        else Console.WriteLine("SKIP TASK-057 Node Worker validateEvent（本机未找到 Node.js）");
    }

    private static (EngineFixture Fixture, LocalEngineRecord Record) SignedYi3(string work, string name, string? notes = null)
    {
        var fixture = new EngineFixture(work, name);
        string source = Path.Combine(fixture.Game, "overlay-fixture.exe");
        File.WriteAllBytes(source, LiveMakerVffTests.WrapPe("vff\0"u8.ToArray(), out _, trailer: false));
        var draft = fixture.Store.Propose(new LocalEngineProposal
        {
            Name = RecipeName, EngineId = "livemaker-vff", ExecutionKind = "ai-recipe", Extensions = [".exe"],
            MagicAnchor = "pe-overlay", MagicOffset = 0, MagicHex = "76666600", CompanionHints = Companions,
            Summary = RecipeSummary, AlgorithmNotes = notes ?? RecipeNotes
        }, source, fixture.Project);
        return (fixture, fixture.Store.ConfirmProposal(draft.Id));
    }

    private static void VerifyYi3Payload(TelemetryEventEnvelope envelope)
    {
        var payload = envelope.Payload;
        Check(envelope.Kind == "local-engine-recipe" && payload.GetProperty("name").GetString() == RecipeName &&
            payload.GetProperty("engineId").GetString() == "livemaker-vff" && payload.GetProperty("magicAnchor").GetString() == "pe-overlay" &&
            payload.GetProperty("magicHex").GetString() == "76666600" && payload.GetProperty("summary").GetString() == RecipeSummary &&
            payload.GetProperty("algorithmNotes").GetString() == RecipeNotes &&
            payload.GetProperty("companionHints").EnumerateArray().Select(value => value.GetString()).Order(StringComparer.Ordinal)
                .SequenceEqual(Companions.Order(StringComparer.Ordinal)), "真实配方的公开字段被改写或遗漏。");
        string text = Encoding.UTF8.GetString(TelemetrySanitizer.ValidateAndSerialize(envelope));
        string[] forbidden = ["sourcePackagePath", "boundProjectPath", "boundSourceRoot", "verifiedSamples", "evidenceSha256",
            "confirmSeal", "dpapi-hmac-sha256:", "localRecipeReceipt", "overlay-fixture.exe", "evidence-project"];
        Check(!forbidden.Any(term => text.Contains(term, StringComparison.OrdinalIgnoreCase)), "配方明文包含本地路径、来源字段或签章。");
    }

    private static ScanResult Unknown(string? title = null) =>
        new() { FilesVisited = 1, ExtensionCounts = new() { [".dat"] = 1 }, Candidates = title == null ? [] : [new() { Title = title }] };

    private static TelemetryExtractFailure Failure(string? title = null) =>
        new() { EngineId = "kirikiri", GameTitle = title, Format = "XP3", ErrorCategory = TelemetryErrorCategory.Rejected,
            ErrorStage = TelemetryErrorStage.Entry };

    private static string? Title(TelemetryEventEnvelope envelope) =>
        envelope.Payload.TryGetProperty("gameTitle", out var title) ? title.GetString() : null;

    private static JsonObject SafeRecipeJson() => JsonNode.Parse("""
        {"schemaVersion":1,"eventId":"00000000000000000000000000000001","kind":"local-engine-recipe","appVersion":"1.1.0",
         "osVersion":"Windows 10.0.22631","createdUtc":"2026-12-07T01:00:00Z",
         "fingerprintHash":"0000000000000000000000000000000000000000000000000000000000000001",
         "payload":{"name":"Fixture archive","engineId":"fixture","revision":1,"executionKind":"ai-recipe",
                   "extensions":[".dat"],"magicOffset":0,"magicHex":"01020000","companionHints":["marker"],
                   "summary":"Fixed table","algorithmNotes":"Read the fixed table.",
                   "verification":{"validAssets":1,"validDialogue":0,"outputCount":1,"validRate":1,"independentlyReproduced":false}}}
        """)!.AsObject();

    private static TelemetryEventEnvelope Decode(JsonNode source) =>
        TelemetrySanitizer.ReadValidated(Encoding.UTF8.GetBytes(source.ToJsonString(DataJson.LineOptions)));

    private static void Reject(Action action, string detail)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException(detail);
    }

    private static string PortableRoot(EngineFixture fixture) => Path.GetDirectoryName(Path.GetDirectoryName(fixture.Settings)!)!;

    private static Button OpenShare(MainWindow window, Action<Task> pump)
    {
        OpenPanel(window, pump, pending: 0);
        Check(Confirmed(window).Items.Count == 1, "隔离签章记录未显示。");
        return ItemButton(Confirmed(window), "ShareEngineRecipeButton");
    }

    private static void CheckPreviewFailure(EngineFixture fixture, string expected, string sensitive, Action<Task> pump, Action? beforeClick = null)
    {
        UseWindow(fixture, window =>
        {
            var panel = Panel(window);
            using var handler = new OfflineHandler();
            window.CreateTelemetryHandler = () => handler;
            bool previewed = false;
            panel.ConfirmShareRecipe = (_, _) => { previewed = true; return (false, null); };
            Button share = OpenShare(window, pump);
            beforeClick?.Invoke();
            Click(share);
            Wait(pump, () => share.IsEnabled);
            string status = Find<TextBlock>(panel, "EngineRecipeShareStatus").Text;
            Check(!previewed && status.Contains(expected, StringComparison.Ordinal) && !status.Contains(sensitive, StringComparison.Ordinal) &&
                handler.Requests == 0 && !Directory.Exists(Path.Combine(PortableRoot(fixture), "Data", "telemetry")),
                "WPF 未区分预览失败原因，或失败操作产生了隐私或投递副作用。");
        });
    }

    internal static string RepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "BlueBox.slnx"))) return directory.FullName;
        throw new DirectoryNotFoundException("无法定位蓝匣仓库。");
    }

    internal static string? FindNode()
    {
        string executable = OperatingSystem.IsWindows() ? "node.exe" : "node";
        foreach (string parent in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string path = Path.Combine(parent.Trim('"'), executable);
            if (File.Exists(path)) return Path.GetFullPath(path);
        }
        return File.Exists(@"D:\New Folder\node.exe") ? @"D:\New Folder\node.exe" : null;
    }

    private static void CheckWorkerContract(string work, string node)
    {
        var (fixture, record) = SignedYi3(work, "recipe-worker");
        var events = new[] { TelemetrySanitizer.CreateLocalEngineRecipe(fixture.Store, record.Id),
            TelemetrySanitizer.CreateUnknownEngine(Unknown("未知作品 🎮")), TelemetrySanitizer.CreateExtractFailure(Failure("异常作品")) };
        var start = new ProcessStartInfo(node)
        {
            WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("--input-type=module");
        start.ArgumentList.Add("--eval");
        start.ArgumentList.Add("""
            import { readFileSync } from "node:fs";
            const [source, ...files] = process.argv.slice(1);
            const { validateEvent } = await import("data:text/javascript;base64," + readFileSync(source).toString("base64"));
            const results = files.map(file => {
                const bytes = readFileSync(file);
                const event = JSON.parse(bytes.toString("utf8"));
                return { kind: event.kind, bytes: bytes.length, ...validateEvent(event) };
            });
            console.log(JSON.stringify(results));
            if (results.some(result => !result.ok)) process.exitCode = 1;
            """);
        start.ArgumentList.Add("--");
        start.ArgumentList.Add(Path.Combine(RepositoryRoot(), "infra", "telemetry-worker", "src", "index.js"));
        foreach (var envelope in events)
        {
            string file = Path.Combine(work, envelope.Kind + ".json");
            File.WriteAllBytes(file, TelemetrySanitizer.ValidateAndSerialize(envelope));
            start.ArgumentList.Add(file);
        }
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动本机 Node.js。");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(25_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("本机 Worker 契约校验超时。");
        }
        string output = stdout.GetAwaiter().GetResult().Trim();
        string workerErrors = stderr.GetAwaiter().GetResult();
        Check(process.ExitCode == 0 && workerErrors.Length == 0, "Worker 契约校验失败。" + output);
        using var results = JsonDocument.Parse(output);
        Check(results.RootElement.GetArrayLength() == 3 &&
            results.RootElement.EnumerateArray().All(result => result.GetProperty("ok").GetBoolean()), "三类真实客户端信封未全部通过 Worker 校验。");
        Console.WriteLine("TASK-057 Worker " + output);
    }

    private sealed class OfflineHandler : HttpMessageHandler
    {
        internal int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }
}

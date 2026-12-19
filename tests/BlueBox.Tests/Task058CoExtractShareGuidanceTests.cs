using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;
using EngineFixture = Task051LocalEngineUiTests.Fixture;

internal static class Task058CoExtractShareGuidanceTests
{
    private const string ProposeTool = "bluebox_local_engine_propose";
    private const string Confirmation = "提案已进入待确认池。请在桌面端「AI 共解 → 本机引擎」或「设置 → 使用说明 → 本机引擎」审阅并点击确认写入，或在本机交互式终端运行 local-engine confirm <id>。";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly string[] Companions = ["live.dll", "live.lpb", "*.lsb", "*.gal", "TpWord"];

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task058-share");
        test("TASK-058 随包技能完整说明投稿脱敏格式及同谱系修订", () =>
        {
            string skill = Section(ReadSkill("SKILL.md"), "## 本机引擎提案", "\n## ");
            ContainsAll(skill, ["投稿脱敏格式要求", "32 KiB", "120", "128", "4,096", "256", "32 项",
                "name", "engineId", "summary", "algorithmNotes", "ai-recipe", "extensions", "带点号",
                "companionHints", "单段", "live.dll", "live.lpb", "*.lsb", "*.gal", "TpWord",
                "本地路径", "用户名", "凭据", "脚本代码块", "控制字符", "sourcePackage", "project", "DPAPI",
                @"C:\", "D:/", @"\\host\share", "//host/share", "/Users/", "/home/", "/etc/", "/tmp/",
                "../", "./", "save/file.dat", @"sub\file.dat", "ghp_", "github_pat_", "sk-", "Bearer ",
                "dpapi-hmac-sha256:", "#!", "<?php", "<script>", "def ...(", "function ...(",
                "LiveMaker/GaleLive", "Gale105/106", "w/h/bpp", "w*bpp/8", "-1/0", @"'vff\0'", @"\r", @"\n",
                "warnings", "lineageId", "修订", "local-engine propose", ProposeTool]);
        });

        test("TASK-058 随包示例保留合法单行 JSON-RPC 并示范单段伴随提示", () =>
        {
            string workflows = ReadSkill("examples/workflows.md");
            string proposalSection = Section(workflows, "## 提交本机引擎提案", "\n## ");
            ContainsAll(proposalSection, ["投稿给蓝匣", "32 KiB", "本地路径", "用户名", "凭据", "脚本代码块",
                "companionHints", "单段", "warnings", "lineageId", "修订"]);

            int proposalCount = 0;
            foreach (string fence in workflows.Split("```"))
            {
                if (!fence.StartsWith("json", StringComparison.Ordinal) || !fence.Contains("\"jsonrpc\"", StringComparison.Ordinal))
                    continue;
                foreach (string line in fence.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Skip(1))
                {
                    using var rpc = JsonDocument.Parse(line);
                    var request = rpc.RootElement;
                    Require(request.GetProperty("jsonrpc").GetString() == "2.0", "示例必须为合法的单行 JSON-RPC 2.0。");
                    if (request.GetProperty("method").GetString() != "tools/call") continue;
                    var parameters = request.GetProperty("params");
                    if (parameters.GetProperty("name").GetString() != ProposeTool) continue;
                    proposalCount++;
                    var hints = parameters.GetProperty("arguments").GetProperty("proposal").GetProperty("companionHints");
                    Require(hints.EnumerateArray().Select(hint => hint.GetString()).SequenceEqual(["sample.dll", "*.bbp"]),
                        "MCP 提案示例缺少单段伴随文件和通配符。");
                }
            }
            Require(proposalCount == 1, "缺少唯一的本机引擎 MCP 提案示例。");
        });

        test("TASK-058 MCP tools/list 披露投稿脱敏、体积与草稿修订要求", () =>
        {
            using var client = new Task031McpClient(Path.Combine(work, "mcp-description"));
            client.Initialize();
            var tools = client.Request("tools/list").GetProperty("result").GetProperty("tools");
            var propose = tools.EnumerateArray().Single(tool => tool.GetProperty("name").GetString() == ProposeTool);
            ContainsAll(propose.GetProperty("description").GetString()!, ["投稿给蓝匣", "local paths", "user names",
                "credentials", "script blocks", "name", "summary", "algorithmNotes", "companionHints", "single-segment",
                "/", "\\", "32 KiB", "warnings", "lineageId", "revise"]);
            client.End();
        });

        test("随包工具说明覆盖实际 MCP，问题反馈模板披露必填项、长度和证据约束", () =>
        {
            string skill = ReadSkill("SKILL.md");
            using var client = new Task031McpClient(Path.Combine(work, "agent-contract"));
            client.Initialize();
            var tools = client.Request("tools/list").GetProperty("result").GetProperty("tools");
            foreach (var tool in tools.EnumerateArray())
                Require(skill.Contains("| `" + tool.GetProperty("name").GetString() + "` |", StringComparison.Ordinal),
                    "随包指引缺少 MCP 功能说明。");
            var submit = tools.EnumerateArray().Single(tool => tool.GetProperty("name").GetString() == "bluebox_issue_proposal_submit");
            var draft = submit.GetProperty("inputSchema").GetProperty("properties").GetProperty("draft");
            var fields = draft.GetProperty("properties");
            foreach (var (name, length) in new[] { ("title", 120), ("reproduction", 2000), ("actual", 1200),
                ("expected", 1200), ("impact", 800), ("proposedChange", 1200), ("acceptance", 1600),
                ("inference", 800), ("missingEvidence", 800) })
                Require(fields.GetProperty(name).GetProperty("maxLength").GetInt32() == length, "反馈字段上限错误：" + name);
            var refs = fields.GetProperty("evidenceRefs");
            Require(fields.GetProperty("evidenceId").GetProperty("pattern").GetString() == "^[0-9a-f]{64}$" &&
                refs.GetProperty("minItems").GetInt32() == 1 && refs.GetProperty("maxItems").GetInt32() == 64 &&
                fields.GetProperty("revision").GetProperty("maximum").GetInt32() == int.MaxValue, "反馈证据约束缺失。");
            string pattern = refs.GetProperty("items").GetProperty("pattern").GetString()!;
            Require(Enumerable.Range(1, 64).All(i => System.Text.RegularExpressions.Regex.IsMatch($"E{i}", pattern)) &&
                new[] { "E0", "E01", "E65", "E100" }.All(id => !System.Text.RegularExpressions.Regex.IsMatch(id, pattern)),
                "反馈证据编号范围错误。");
            ContainsAll(AgentWorkspaceBrief.ProposalGuide, ["问题反馈", "本机引擎", "data.evidence.facts", "data.template", "用户手动发送"]);
            client.End();
        });

        test("复制的扫描命令使用 MCP 契约和选定入口，混合来源单独输出原生基线", () =>
        {
            string source = Path.Combine(work, "game");
            string output = Path.Combine(work, "new-project");
            var scan = new ScanResult { SelectedFolder = source };
            var other = new GameCandidate { Root = source, CanExtract = true };
            var candidate = new GameCandidate { Root = source, Title = "入口乙", CanExtract = true };
            scan.Candidates.AddRange([other, candidate]);
            static JsonElement Args(string text, string tool)
            {
                string prefix = "MCP：" + tool + " ";
                string line = text.Split('\n').Single(line => line.StartsWith(prefix, StringComparison.Ordinal));
                using var json = JsonDocument.Parse(line[prefix.Length..]);
                return json.RootElement.Clone();
            }
            string brief = AgentWorkspaceBrief.FromScan(work, scan, candidate, output, null).Text;
            Require(Args(brief, "bluebox_scan").GetProperty("sourceRoot").GetString() == source, "扫描命令使用了非契约字段。");
            var native = Args(brief, "bluebox_extract");
            Require(native.GetProperty("entrance").GetInt32() == 1 && native.GetProperty("output").GetString() == output &&
                native.GetProperty("register").GetBoolean() && !brief.Contains("MCP：bluebox_ingest "), "原生入口或登记建议错误。");
            candidate.PackageCoverage.Add(new() { Source = "unknown.dat", Format = "待识别封包" });
            scan.SelectedDiscImage = Path.Combine(source, "sample.iso");
            brief = AgentWorkspaceBrief.FromScan(work, scan, candidate, output, null).Text;
            native = Args(brief, "bluebox_extract");
            var ingest = Args(brief, "bluebox_ingest");
            Require(Args(brief, "bluebox_scan").GetProperty("sourceRoot").GetString() == scan.SelectedDiscImage &&
                native.GetProperty("sourceRoot").GetString() == scan.SelectedDiscImage && !native.GetProperty("register").GetBoolean() &&
                native.GetProperty("output").GetString() != output && ingest.GetProperty("sourceRoot").GetString() == source &&
                ingest.GetProperty("output").GetString() == output, "光盘选择、原生基线和外部入库目录未区分。");
        });

        test("TASK-058 待共解扫描简报末尾提示投稿规范，完整内置支持时省略", () =>
        {
            var scan = new ScanResult { SelectedFolder = Path.Combine(work, "scan-target"), FilesVisited = 3 };
            var partial = new GameCandidate { Root = scan.SelectedFolder, Title = "目录样本", EngineId = "sample-bbp", LooseVideos = ["loose.mpg"] };
            foreach (var candidate in new GameCandidate?[] { null, partial })
            {
                var brief = AgentWorkspaceBrief.FromScan(work, scan, candidate);
                string hint = brief.Text.TrimEnd().Split('\n')[^1];
                ContainsAll(hint, ["投稿给蓝匣", "脱敏", "本地路径", "用户名", "凭据", "脚本代码块",
                    "companionHints", "单段", "32 KiB", "warnings"]);
            }
            partial.CanExtract = true;
            Require(!AgentWorkspaceBrief.FromScan(work, scan, partial).Text.Contains("投稿给蓝匣", StringComparison.Ordinal),
                "完整内置支持的扫描简报出现了多余的投稿提示。");
        });

        test("TASK-058 已读外围文件与待核封包分别显示，优先列出未读来源", () =>
        {
            var scan = new ScanResult { SelectedFolder = work, FilesVisited = 29 };
            var candidate = new GameCandidate { Root = work, Engine = "独立格式读取器", CanExtract = true };
            for (int i = 0; i < 20; i++)
                candidate.PackageCoverage.Add(new() { Source = $"online/{i}.jpg", Format = "JPEG",
                    DirectoryReadable = true, DirectoryEntries = 1, PeripheralKind = "静态网页目录资源" });
            candidate.PackageCoverage.Add(new() { Source = "script.dat", Format = "待识别封包", FileSize = 100 });
            var brief = AgentWorkspaceBrief.FromScan(work, scan, candidate);
            ContainsAll(brief.Text, ["主体封包待核", "已识别主体封包 0 个", "用途待核 1 个", "外围来源 20 个", "script.dat · 用途待核"]);
            Require(!brief.Text.Contains("支持内置提取，可进一步排查缺口"), "外围来源掩盖了未读封包。");
            var peripheral = CoverageSummary.From(candidate.PackageCoverage.Where(row => row.PeripheralKind != null), 0);
            Require(peripheral.NeedsSourceReview == "仅识别到外围来源", "只有外围来源时错误宣称支持主体提取。");
            var unread = CoverageSummary.From(candidate.PackageCoverage.Take(1)
                .Append(new PackageCoverage { Format = "PAK", Source = "data.pak" }), 0);
            Require(unread.NeedsSourceReview?.Contains("目录均未读通") == true, "外围读取成功掩盖了主体目录失败。");
            candidate.PackageCoverage.Add(new() { Source = "data.pak", Format = "PAK", DirectoryReadable = true, DirectoryEntries = 3 });
            var mixed = AgentWorkspaceBrief.FromScan(work, scan, candidate);
            ContainsAll(mixed.Text, ["已识别主体封包 1 个", "目录已读 1", "用途待核 1 个", "data.pak · 主体封包"]);
        });

        test("TASK-058 扫描简报与机器入口按最终清单统计多类来源与目录项", () =>
        {
            var scan = new ScanResult { SelectedFolder = work };
            var game = new GameCandidate { Root = work, CanExtract = true, Engine = "样本引擎" };
            game.PackageCoverage.Add(new() { Source = "data/one.pak", Format = "PAK", DirectoryReadable = true, DirectoryEntries = 5 });
            game.PackageCoverage.Add(new() { Source = "data/two.PAK", Format = "PAK", DirectoryReadable = true, DirectoryEntries = 2 });
            var before = new ScanSourceOverview(game);
            Require(before.Coverage.Primary == 2 && before.DirectoryEntries == 7, "单种格式统计错误。");
            var joined = new GameCandidate { Root = work };
            joined.PackageCoverage.Add(new() { Source = "launcher.Exe", Format = "PE", DirectoryReadable = true, DirectoryEntries = 3 });
            joined.PackageCoverage.Add(new() { Source = "DATA\\ONE.PAK", Format = "待识别封包" });
            joined.PackageCoverage.Add(new() { Source = "scratch.tmp", Temporary = true, DirectoryEntries = 20 });
            game.AdditionalEntrances.Add(joined);
            var brief = AgentWorkspaceBrief.FromScan(work, scan, game);
            ContainsAll(brief.Text, ["已识别主体来源 3 个", "PAK 2 个 / 7 项；EXE 1 个 / 3 项", "10 个目录条目", "另列 1 个临时文件",
                "launcher.Exe · 主体程序资源"]);
            var result = JsonSerializer.SerializeToElement(AgentCommands.EntranceSummaries([game]), DataJson.LineOptions)[0];
            Require(result.GetProperty("coverageSummary").GetProperty("primary").GetInt32() == 3 &&
                    result.GetProperty("directoryEntries").GetInt64() == 10 &&
                    result.GetProperty("sourceTypes").GetArrayLength() == 2 &&
                    result.GetProperty("sourceTypes")[1].GetProperty("directoryEntries").GetInt64() == 3 &&
                    result.GetProperty("sourceInventory").GetArrayLength() == 4,
                "机器入口没有使用与界面一致的合并清单。");
        });

        test("TASK-058 盲测旧项目返回新的扫描指引，仅当前构建的项目可复制诊断", () =>
        {
            const string privatePath = "旧项目路径标记";
            const string privateAction = "旧项目建议标记";
            string coreHash = new('A', 64);
            var current = new ExtractionRuntime("工具路径标记", "1.1.3", null, "测试核心", "1.1.3", null, coreHash, true);
            var other = current with { CoreSha256 = new string('B', 64) };
            var known = new ExtractionSource("extract", [current]);
            AgentWorkspaceBrief Format(ExtractionSource? source, ExtractionRuntime? blind) =>
                AgentWorkspaceBrief.FromDiagnosis(work, privatePath, new AgentResult(new
                {
                    extractionSource = source, extractionSourceDescription = "工具路径标记",
                    packages = new { unreadablePackages = 2, unexportedEntries = 5 }, classification = new { pendingAssets = 3 },
                    dialogue = new { lines = 9, namedLines = 1, distinctSpeakers = 1, voiceLinks = 0 },
                    recommendedActions = new[] { new { id = privateAction, count = 1, description = "旧识别结果标记" } }
                }), blind);
            foreach (var prior in new ExtractionSource?[] { null, new("extract", []), new("extract", [other]),
                new("extract", [current, other]), new("extract", [current with { BlindTest = false }]),
                new("extract", [current with { CoreSha256 = null }]), known with { EarlierSourceUnknown = true },
                known with { EvidenceNote = "从历史记录补录的路径" } })
            {
                var brief = Format(prior, current);
                ContainsAll(brief.Text, ["重新扫描", "全新输出目录", BlindTestMode.AgentInstructions]);
                foreach (string item in new[] { privatePath, privateAction, "旧识别结果标记", "工具路径标记", "PowerShell", "bluebox_diagnose" })
                    Require(!brief.Text.Contains(item) && !brief.Summary.Contains(item), "旧项目上下文泄入了独立测试简报。");
            }
            foreach (string operation in new[] { "extract", "ingest" })
                ContainsAll(Format(known with { Operation = operation }, current).Text,
                    [privatePath, privateAction, "bluebox_diagnose", BlindTestMode.AgentInstructions]);
            string ready = Format(null, null).Text;
            ContainsAll(ready, [privatePath, privateAction]);
            Require(!ready.Contains(BlindTestMode.AgentInstructions), "普通构建的旧项目诊断受到盲测限制。");
        });

        test("TASK-058 Core 提案预检保留本地保存、区分风险与体积并支持同谱系修订", () =>
        {
            var (fixture, source, portable) = CreateFixture(work, "core");
            var commands = new AgentCommands(portable);
            CheckDraftFlow(fixture, portable, proposal =>
            {
                var result = commands.LocalEnginePropose(source, fixture.Project, proposal);
                Require(result.ExitCode == 0, "Core 提案预警改变了成功退出码。");
                return (JsonSerializer.SerializeToElement(result.Data, DataJson.LineOptions), result.Warnings?.ToArray() ?? []);
            });
        });

        test("TASK-058 内存预检校验完整候选与 32 KiB 信封字节边界", () =>
        {
            var (fixture, source, _) = CreateFixture(work, "boundary");
            var draft = fixture.Store.Propose(CleanProposal(), source, fixture.Project);
            Require(TelemetrySanitizer.CheckRecipeShareabilityWarning(draft) == null, "未签章的验真草稿无法预检。");
            var known = draft with { MagicHex = Convert.ToHexString("BURIKO ARC20"u8) };
            Require(TelemetrySanitizer.CheckRecipeShareabilityWarning(known) == null, "公开固定格式标识未通过。");
            foreach (var bytes in new[] { "UnpublishedLabel"u8.ToArray(), "BURIKO ARC20UnpublishedLabel"u8.ToArray() })
            {
                string encoded = Convert.ToHexString(bytes);
                var warning = TelemetrySanitizer.CheckRecipeShareability(draft with { MagicHex = encoded });
                Require(warning is { Field: "magicHex", Rule: "signature-content", Stage: "payload" } &&
                    !warning.Message.Contains(encoded, StringComparison.OrdinalIgnoreCase) && !warning.Message.Contains("UnpublishedLabel"),
                    "公开格式的附加文本或未知指纹没有安全定位到字段。");
            }
            foreach (var invalid in new[]
            {
                draft with { Revision = 0 },
                draft with { LineageId = "invalid" },
                draft with { Verification = draft.Verification with { OutputCount = 0 } },
                draft with { Extensions = ["invalid"] },
                draft with { MagicAnchor = "invalid" },
                draft with { MagicOffset = -1 },
                draft with { MagicHex = "zzzz" },
                draft with { ReaderRoute = new() },
                draft with { DeclarativeSpec = new() }
            })
                Require(TelemetrySanitizer.CheckRecipeShareabilityWarning(invalid)?.Contains("脱敏格式预检", StringComparison.Ordinal) == true,
                    "预检跳过了正式投稿校验的候选字段。");

            fixture.Store.ConfirmProposal(draft.Id);
            int initialLength = TelemetrySanitizer.ValidateAndSerialize(TelemetrySanitizer.CreateLocalEngineRecipe(fixture.Store, draft.Id)).Length;
            var atLimit = draft with { AlgorithmNotes = draft.AlgorithmNotes + new string('A', TelemetrySanitizer.MaxEventBytes - initialLength) };
            Require(TelemetrySanitizer.CheckRecipeShareabilityWarning(atLimit) == null, "恰好 32 KiB 的信封被预检拒绝。");
            foreach (var oversize in new[]
            {
                atLimit with { AlgorithmNotes = atLimit.AlgorithmNotes + "A" },
                draft with { AlgorithmNotes = new string('A', TelemetrySanitizer.MaxEventBytes + 1) }
            })
                Require(TelemetrySanitizer.CheckRecipeShareabilityWarning(oversize)?.Contains("超过 32 KiB", StringComparison.Ordinal) == true,
                    "预检未识别超出体积上限的信封或字段。");
        });

        test("TASK-058 主项目选择资产仅计已验证证据，确认时再次核对原件", () =>
        {
            var (fixture, source, _) = CreateFixture(work, "selected-assets");
            string index = Path.Combine(fixture.Project, "assets.jsonl");
            var witness = DataJson.ReadLines<AssetRecord>(index).Single();
            var invalid = DataJson.ReadLines<AssetRecord>(index).Single();
            invalid.Id = "broken";
            invalid.Error = "待核原件";
            invalid.RawPath = Path.Combine(fixture.Project, "missing.bin");
            File.AppendAllText(index, JsonSerializer.Serialize(invalid, DataJson.LineOptions) + "\n", Utf8);
            LocalEngineProposal proposal = CleanProposal() with { EvidenceAssetIds = [witness.Id] };
            foreach (string[] ids in new[] { Array.Empty<string>(), new[] { "missing" }, new[] { witness.Id, witness.Id }, new[] { witness.Id, invalid.Id } })
                Reject(() => fixture.Store.Propose(proposal with { EvidenceAssetIds = ids }, source, fixture.Project));
            var selected = fixture.Store.Propose(proposal, source, fixture.Project);
            Require(selected.Verification is { ValidAssets: 1, ValidDialogue: 0, OutputCount: 1, SourceMappedAssets: 0,
                IndependentlyReproduced: false }, "回执未区分项目样本、逐包映射和机械复现。");
            byte[] original = File.ReadAllBytes(witness.RawPath);
            File.WriteAllBytes(witness.RawPath, [1, 2, 3]);
            Reject(() => fixture.Store.ConfirmProposal(selected));
            File.WriteAllBytes(witness.RawPath, original);
            witness.SourceBinding = new(Path.GetFileName(source), new string('0', 64), "member", null);
            WriteMappedIndex();
            Reject(() => fixture.Store.Propose(proposal, source, fixture.Project));
            witness.SourceBinding = witness.SourceBinding with { Source = "different.bin", SourceSha256 = selected.SourcePackageSha256 };
            WriteMappedIndex();
            Reject(() => fixture.Store.Propose(proposal, source, fixture.Project));
            witness.SourceBinding = witness.SourceBinding with { Source = Path.GetFileName(source) };
            WriteMappedIndex();
            Reject(() => fixture.Store.ConfirmProposal(selected));
            var mapped = fixture.Store.Propose(proposal, source, fixture.Project);
            Require(mapped.Verification.SourceMappedAssets == 1, "经核验的逐包映射未计入回执。");
            var confirmed = fixture.Store.ConfirmProposal(mapped);
            var wire = TelemetrySanitizer.CreateLocalEngineRecipe(fixture.Store, confirmed.Id).Payload;
            Require(!wire.TryGetProperty("evidenceAssetIds", out _) &&
                wire.GetProperty("verification").GetProperty("outputCount").GetInt32() == 1, "投稿泄漏本地资产 ID 或误报验真规模。");

            void WriteMappedIndex() => File.WriteAllText(index, JsonSerializer.Serialize(witness, DataJson.LineOptions) + "\n" +
                JsonSerializer.Serialize(invalid, DataJson.LineOptions) + "\n", Utf8);

            static void Reject(Action action)
            {
                try { action(); } catch (InvalidDataException) { return; }
                throw new InvalidOperationException("无效的所选证据被接受。");
            }
        });

        test("TASK-058 CLI 提案预检保留成功信封并能修订至可投稿", () =>
        {
            var (fixture, source, portable) = CreateFixture(work, "cli");
            string executable = Task032WorkspaceTests.CopyCli(portable);
            string proposalFile = Path.Combine(work, "proposal.json");
            CheckDraftFlow(fixture, portable, proposal =>
            {
                DataJson.Save(proposalFile, proposal);
                var reply = InvokeFrom(executable, "local-engine", "propose", source, "--project", fixture.Project,
                    "--proposal", proposalFile, "--quiet");
                Expect(reply, 0, "local-engine propose");
                return ReadReply(reply.Json);
            });
        });

        test("TASK-058 MCP 提案预检保留成功信封并能修订至可投稿", () =>
        {
            var (fixture, sourcePackage, portable) = CreateFixture(work, "mcp");
            string executable = Task032WorkspaceTests.CopyCli(portable);
            using var client = new Task031McpClient(Path.Combine(work, "mcp-call"), executable: executable);
            client.Initialize(contentLength: true);
            CheckDraftFlow(fixture, portable, proposal => ReadReply(client.Call(ProposeTool,
                new { sourcePackage, project = fixture.Project, proposal }, contentLength: true)));
            client.End();
        });

        test("TASK-058 1.1.0 更新记录以严格 UTF-8 披露提案脱敏预检", () =>
        {
            for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            {
                if (!File.Exists(Path.Combine(directory.FullName, "BlueBox.slnx"))) continue;
                string notes = Section(ReadUtf8(Path.Combine(directory.FullName, "docs", "更新记录.md")),
                    "## 1.1.0 正式版", "\n## ");
                string cli = Section(notes, "### CLI 与 MCP", "\n### ");
                ContainsAll(cli, ["投稿给蓝匣", "共解指南", "共解简报", "提案", "脱敏", "预检", "路径", "脚本块", "体积", "修订"]);
                return;
            }
            throw new DirectoryNotFoundException("无法定位蓝匣仓库。");
        });
    }

    private static void CheckDraftFlow(EngineFixture fixture, string portable,
        Func<LocalEngineProposal, (JsonElement Data, string[] Warnings)> submit)
    {
        const string privatePath = @"D:\private\sample058.dat";
        const string pathHint = "save/data.bin";
        const string script = "#!/bin/sh\nexit 0";
        const string token = "ghp_task058_fixture_value";
        var clean = CleanProposal();
        var initial = ReadPending(fixture.Store, submit(clean), additionalWarning: false);
        Require(fixture.Store.ReadConfirmed(CancellationToken.None).Count == 0 &&
            !File.Exists(Path.Combine(portable, "Data", "engine-library", ".seal.key")) &&
            !Directory.Exists(Path.Combine(portable, "Data", "telemetry")),
            "提案预检触碰了正式记录、签章或发件箱。");
        AssertShareable(fixture.Store, initial, clean, revision: 1);

        string lastId = initial.Id;
        var badCases = new (LocalEngineProposal Proposal, string Original, string Field)[]
        {
            (clean with { Summary = "样本位于 " + privatePath }, privatePath, "summary"),
            (clean with { CompanionHints = [pathHint] }, pathHint, "companionHints"),
            (clean with { AlgorithmNotes = script }, script, "algorithmNotes"),
            (clean with { AlgorithmNotes = "测试凭据 " + token }, token, "algorithmNotes"),
            (clean with { Name = new string('A', 121) }, new string('A', 121), "name"),
            (clean with { AlgorithmNotes = new string('界', 11_200) }, new string('界', 16), "envelope")
        };
        foreach (var item in badCases)
        {
            var reply = submit(item.Proposal with { LineageId = initial.LineageId });
            var draft = ReadPending(fixture.Store, reply, additionalWarning: true);
            string warning = reply.Warnings[1];
            ContainsAll(warning, ["投稿给蓝匣", "lineageId", "修订"]);
            Require(!warning.Contains(item.Original, StringComparison.Ordinal) && !warning.Contains("exit 0", StringComparison.Ordinal),
                "投稿告警回显了原始敏感内容。");
            var issue = reply.Data.GetProperty("submissionPreflight");
            Require(issue.GetProperty("field").GetString() == item.Field &&
                !string.IsNullOrEmpty(issue.GetProperty("rule").GetString()) && !string.IsNullOrEmpty(issue.GetProperty("stage").GetString()),
                "CLI/MCP 缺少可安全重用的字段、规则或阶段。");
            if (item.Field == "envelope")
                ContainsAll(warning, ["超过", "32 KiB", "algorithmNotes", "summary"]);
            else
                ContainsAll(warning, ["脱敏格式预检", item.Field, "skill/SKILL.md"]);
            Require(draft.Id != lastId && draft.LineageId == initial.LineageId &&
                fixture.Store.ReadConfirmed(CancellationToken.None).Single().Id == initial.Id,
                "告警改变了待确认草稿替换或原已确认版本。");
            lastId = draft.Id;
        }

        var revised = ReadPending(fixture.Store, submit(clean with { LineageId = initial.LineageId }), additionalWarning: false);
        Require(revised.Id != lastId && revised.LineageId == initial.LineageId && revised.SupersedesId == lastId,
            "合规修订没有替换同一谱系的带告警草稿。");
        AssertShareable(fixture.Store, revised, clean, revision: 2);
        Require(!Directory.Exists(Path.Combine(portable, "Data", "telemetry")), "验证预览写入了本地发件箱。");
    }

    private static LocalEngineRecord ReadPending(LocalEngineStore store, (JsonElement Data, string[] Warnings) reply, bool additionalWarning)
    {
        Require(reply.Data.GetProperty("confirmationRequired").GetBoolean() &&
            reply.Warnings.Length == (additionalWarning ? 2 : 1) && reply.Warnings[0] == Confirmation,
            "提案确认提示或追加的投稿格式告警不符合契约。");
        var record = reply.Data.GetProperty("proposal");
        var stored = store.List().Pending.Single();
        Require(stored.Id == record.GetProperty("id").GetString() && stored.LineageId == record.GetProperty("lineageId").GetString() &&
            stored.Verification.SourceVerified && stored.Verification.ValidAssets > 0 && stored.Revision == 1 &&
            stored.ConfirmSeal == null && stored.ConfirmedUtc == null, "返回的提案未以验真草稿保存至待确认池。");
        return stored;
    }

    private static void AssertShareable(LocalEngineStore store, LocalEngineRecord draft, LocalEngineProposal clean, int revision)
    {
        store.ConfirmProposal(draft.Id);
        var preview = TelemetrySanitizer.CreateLocalEngineRecipe(store, draft.Id);
        var payload = TelemetrySanitizer.ReadValidated(TelemetrySanitizer.ValidateAndSerialize(preview)).Payload;
        Require(payload.GetProperty("revision").GetInt32() == revision &&
            payload.GetProperty("lineageId").GetString() == draft.LineageId &&
            payload.GetProperty("summary").GetString() == clean.Summary && payload.GetProperty("algorithmNotes").GetString() == clean.AlgorithmNotes &&
            payload.GetProperty("magicAnchor").GetString() == clean.MagicAnchor &&
            payload.GetProperty("magicHex").GetString() == clean.MagicHex &&
            payload.GetProperty("companionHints").EnumerateArray().Select(hint => hint.GetString()).Order(StringComparer.Ordinal)
                .SequenceEqual(Companions.Order(StringComparer.Ordinal)),
            "合规提案确认后未能生成含完整技术说明的脱敏配方。");
    }

    private static (EngineFixture Fixture, string Source, string Portable) CreateFixture(string work, string name)
    {
        var fixture = new EngineFixture(work, name);
        string source = Path.Combine(fixture.Game, "overlay-fixture.exe");
        File.WriteAllBytes(source, LiveMakerVffTests.WrapPe("vff\0"u8.ToArray(), out _, trailer: false));
        return (fixture, source, Path.GetDirectoryName(Path.GetDirectoryName(fixture.Settings)!)!);
    }

    private static LocalEngineProposal CleanProposal() => new()
    {
        Name = "LiveMaker VFF + LiveNovel LSB + Gale 图像", EngineId = "livemaker-vff", ExecutionKind = "ai-recipe",
        Extensions = [".exe"], MagicAnchor = "pe-overlay", MagicHex = "76666600", CompanionHints = Companions,
        Summary = """LiveMaker/GaleLive 读取 PE 附带数据的 'vff\0'，图像为 Gale105/106。""",
        AlgorithmNotes = """按 w/h/bpp 记录图层尺寸，行距为 w*bpp/8，分支 -1/0 取裸像素。"""
    };

    private static (JsonElement Data, string[] Warnings) ReadReply(JsonElement reply) =>
        (reply.GetProperty("data"), reply.GetProperty("warnings").EnumerateArray().Select(warning => warning.GetString()!).ToArray());

    private static string ReadSkill(string relative) => ReadUtf8(Path.Combine(Path.GetDirectoryName(Locate())!, "skill", relative));

    private static string ReadUtf8(string path) => Utf8.GetString(File.ReadAllBytes(path));

    private static string Section(string text, string heading, string nextHeading)
    {
        int start = text.IndexOf(heading, StringComparison.Ordinal);
        Require(start >= 0, "缺少章节 " + heading);
        int end = text.IndexOf(nextHeading, start + heading.Length, StringComparison.Ordinal);
        return end >= 0 ? text[start..end] : text[start..];
    }

    private static void ContainsAll(string text, string[] expected)
    {
        foreach (string term in expected)
            Require(text.Contains(term, StringComparison.Ordinal), "缺少投稿格式说明 " + term);
    }
}

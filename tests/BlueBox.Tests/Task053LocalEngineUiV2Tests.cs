using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task051LocalEngineUiTests;
using EngineFixture = Task051LocalEngineUiTests.Fixture;

internal static class Task053LocalEngineUiV2Tests
{
    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        test("TASK-053 WPF 显示谱系、版本及魔数锚点并按谱系搜索", () =>
        {
            var fixture = new EngineFixture(root, "task053-anchors");
            byte[] package = File.ReadAllBytes(fixture.Archive);
            var first = fixture.Store.Propose(fixture.Proposal("尾部署名", advisory: true) with
            {
                MagicAnchor = "tail", MagicOffset = 4, MagicHex = Convert.ToHexString(package.AsSpan(package.Length - 4))
            }, fixture.Archive, fixture.Project);
            var current = fixture.Store.ConfirmProposal(first);
            byte[] overlay = "PE53-synthetic-data"u8.ToArray();
            string pe = Path.Combine(fixture.Game, "fixture.exe");
            File.WriteAllBytes(pe, LiveMakerVffTests.WrapPe(overlay, out _, trailer: false, emptySection: true));
            var draft = fixture.Store.Propose(fixture.Proposal("附带签名", advisory: true) with
            {
                LineageId = current.LineageId, Extensions = [".exe"],
                MagicAnchor = "pe-overlay", MagicOffset = 2, MagicHex = Convert.ToHexString(overlay.AsSpan(2, 4))
            }, pe, fixture.Project);

            UseWindow(fixture, window =>
            {
                OpenPanel(window, pump, 1);
                var pending = Pending(window);
                var confirmed = Confirmed(window);
                Check(RowText(confirmed, "EngineLineageText").Contains($"谱系编号 {current.LineageId} · v1", StringComparison.Ordinal) &&
                    RowText(confirmed, "EngineSignatureText").Contains("文件尾倒数 0x4", StringComparison.Ordinal),
                    "已收录卡片遗漏谱系、修订或文件尾锚点。");
                Check(RowText(pending, "EngineLineageText").Contains($"更新已有引擎 · {draft.LineageId} · v1 → v2", StringComparison.Ordinal) &&
                    RowText(pending, "EngineSignatureText").Contains("PE 附带数据偏移 0x2", StringComparison.Ordinal),
                    "升级卡片遗漏谱系、版本变化或 PE 附带数据锚点。");
                Check(ItemControl<TextBlock>(pending, "EngineRegressionWarning").Visibility == Visibility.Collapsed,
                    "产出与自动化均持平的升级误显示退化提醒。");
                Check(Find<TextBlock>(Panel(window), "SearchEngineLabel").Text == "搜索名称、谱系编号、引擎 ID、扩展名或魔数",
                    "搜索标签未说明谱系编号。");
                var search = Find<TextBox>(Panel(window), "LocalEngineSearchBox");
                search.Text = current.LineageId!.ToLowerInvariant();
                Check(confirmed.Items.Count == 1, "小写谱系编号未命中正式记录。");
                search.Text += "-extra";
                Check(confirmed.Items.Count == 0, "谱系编号搜索未过滤不匹配的记录。");
            });
        });

        test("TASK-053 WPF 对比机械降级并允许人工升级至 v2", () =>
        {
            var fixture = new EngineFixture(root, "task053-upgrade");
            var current = fixture.Store.ConfirmProposal(fixture.Propose("机械封包"));
            string second = Path.Combine(fixture.Game, "second.bx51");
            File.WriteAllBytes(second, [..File.ReadAllBytes(fixture.Archive), 0x37, 0x48]);
            var proposed = fixture.Store.Propose(fixture.Proposal("待复核方案", advisory: true) with { LineageId = current.LineageId },
                second, fixture.Project);
            Check(proposed.Verification.ValidAssets == current.Verification.ValidAssets &&
                proposed.Verification.ValidDialogue == current.Verification.ValidDialogue,
                "夹具应仅降级自动化程度，以独立验证提醒条件。");

            UseWindow(fixture, window =>
            {
                OpenPanel(window, pump, 1);
                var pending = Pending(window);
                var comparison = RowText(pending, "EngineComparisonText");
                var warning = ItemControl<TextBlock>(pending, "EngineRegressionWarning");
                var confirm = ItemButton(pending, "ConfirmEngineButton");
                Check(comparison.Contains("声明式封包 → AI 解码方案", StringComparison.Ordinal) &&
                    comparison.Contains("签名保持一致", StringComparison.Ordinal) &&
                    comparison.Contains("有效资产 1 → 1", StringComparison.Ordinal) && warning.IsVisible &&
                    warning.Text.Contains("自动化", StringComparison.Ordinal) &&
                    Equals(confirm.Content, "确认覆盖升级") && confirm.IsEnabled,
                    "对比或软提醒缺失，或提醒阻断了人工确认。");
                Click(confirm);
                Wait(pump, () => Ready(Panel(window)));
                var active = fixture.Store.List().Confirmed.Single();
                Check(active.Id == proposed.Id && active.Revision == 2 && active.SupersedesId == current.Id &&
                    Pending(window).Items.Count == 0 &&
                    RowText(Confirmed(window), "EngineLineageText").Contains($"谱系编号 {current.LineageId} · v2", StringComparison.Ordinal) &&
                    RowText(Confirmed(window), "EngineVerificationText").Contains("已核验样本 2 份", StringComparison.Ordinal),
                    "确认后未原地启用 v2、清空草稿或展示多样本统计。");
            });
        });

        test("TASK-053 WPF 独立提示有效产物数量减少", () =>
        {
            var fixture = new EngineFixture(root, "task053-fewer");
            string portable = Path.GetDirectoryName(Path.GetDirectoryName(fixture.Settings)!)!;
            string work = Path.GetDirectoryName(fixture.Game)!;
            string stage = Directory.CreateDirectory(Path.Combine(work, "many-assets")).FullName;
            File.WriteAllBytes(Path.Combine(stage, "one.png"), PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [1, 2, 3, 255] }));
            File.WriteAllBytes(Path.Combine(stage, "two.png"), PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [3, 2, 1, 255] }));
            string project = Path.Combine(work, "many-project");
            new AgentCommands(portable).Ingest(stage, project, sourceRoot: fixture.Game);
            var current = fixture.Store.ConfirmProposal(fixture.Store.Propose(fixture.Proposal("两份有效资源", advisory: true), fixture.Archive, project));
            var draft = fixture.Store.Propose(fixture.Proposal("一份有效资源", advisory: true) with { LineageId = current.LineageId }, fixture.Archive, fixture.Project);
            Check(current.Verification.ValidAssets == 2 && draft.Verification.ValidAssets == 1 &&
                current.ExecutionKind == draft.ExecutionKind, "夹具应仅降低产物数量。");
            UseWindow(fixture, window =>
            {
                OpenPanel(window, pump, 1);
                var warning = ItemControl<TextBlock>(Pending(window), "EngineRegressionWarning");
                Check(warning.IsVisible && warning.Text.Contains("产出", StringComparison.Ordinal) &&
                    RowText(Pending(window), "EngineComparisonText").Contains("有效资产 2 → 1", StringComparison.Ordinal),
                    "自动化模式相同但产出变少时缺少明确提醒。");
            });
        });

        test("TASK-053 WPF 外部回退后拒绝按旧卡片覆盖升级", () =>
        {
            var fixture = new EngineFixture(root, "task053-stale-upgrade");
            var first = fixture.Store.ConfirmProposal(fixture.Propose("原方案", advisory: true));
            var second = UpgradeRecipe(fixture, first, "当前方案");
            var draft = fixture.Store.Propose(fixture.Proposal("待审阅的新方案", advisory: true) with { LineageId = second.LineageId },
                fixture.Archive, fixture.Project);
            UseWindow(fixture, window =>
            {
                OpenPanel(window, pump, 1);
                Check(RowText(Pending(window), "EngineLineageText").Contains("v2 → v3", StringComparison.Ordinal),
                    "夹具没有渲染基于 v2 的升级卡片。");
                _ = fixture.Store.RollbackLineage(second.LineageId!, second.Id, first.Id);
                Click(ItemButton(Pending(window), "ConfirmEngineButton"));
                Wait(pump, () => Ready(Panel(window)));
                var inventory = fixture.Store.List();
                Check(inventory.Confirmed.Single().Id == first.Id && inventory.Pending.Single().Id == draft.Id &&
                    Status(window).Contains("当前版本已改变", StringComparison.Ordinal),
                    "窗口按已失效的前序版本确认了升级，或未反馈变更原因。");
                Click(Panel(window), "RefreshEnginesButton");
                Wait(pump, () => Ready(Panel(window)));
                Check(RowText(Pending(window), "EngineLineageText").Contains("v1 → v2", StringComparison.Ordinal),
                    "刷新未按当前实际版本重建对比。");
            });
        });

        test("TASK-053 WPF 历史回退可取消且成功后令命中 v2 的旧扫描失效", () =>
        {
            var fixture = new EngineFixture(root, "task053-rollback");
            var first = fixture.Store.ConfirmProposal(fixture.Propose("上一版方案", advisory: true));
            var second = UpgradeRecipe(fixture, first, "当前方案");
            UseWindow(fixture, window =>
            {
                var scan = window.ScanFolderAsync(fixture.Game);
                pump(scan);
                Check(scan.Result?.LocalEngineMatches.Single().Id == second.Id, "回退前扫描没有命中 v2。");
                OpenPanel(window, pump, 0);
                var rollback = ItemButton(Confirmed(window), "RollbackEngineButton");
                Check(rollback.IsVisible && Equals(rollback.Content, "回退至 v1"), "未看到已收录 v2 的回退按钮。");
                int confirmations = 0;
                bool allow = false;
                SetRollbackPrompt(window, (current, previous) =>
                {
                    Check(current.Id == second.Id && previous.Id == first.Id, "确认弹窗绑定的版本与卡片不一致。");
                    confirmations++;
                    return allow;
                });
                Click(rollback);
                Check(confirmations == 1 && fixture.Store.List().Confirmed.Single().Id == second.Id, "取消确认后仍改写了正式库。");
                allow = true;
                Click(rollback);
                Wait(pump, () => Ready(Panel(window)));
                Check(confirmations == 2 && fixture.Store.List().Confirmed.Single().Id == first.Id &&
                    Status(window).Contains("已回退至 v1", StringComparison.Ordinal) &&
                    ItemButton(Confirmed(window), "RollbackEngineButton").Visibility == Visibility.Collapsed,
                    "回退后未恢复 v1 或未刷新回退按钮与状态。");

                Click(window, "CoExtractWorkbenchTab");
                Check(window.CurrentProjectBrief.Length == 0 && !Find<Button>(window, "CoExtractCopyBrief").IsEnabled,
                    "共解仍可复制引用已被替换版本的扫描简报。");
                Click(window, "NavExtraction");
                Check(!Find<FrameworkElement>(window, "LocalEngineMatchPanel").IsVisible &&
                    (Find<Button>(window, "ExtractButton").Content as string)?.Contains("重新扫描当前目录", StringComparison.Ordinal) == true,
                    "回退后提取页仍可使用旧版本的扫描结果。");
                string report = Path.Combine(Path.GetDirectoryName(fixture.Game)!, "stale-scan.json");
                try { window.SaveScanReport(report); }
                catch (InvalidOperationException error) when (error.Message.Contains("本机规则有变动", StringComparison.Ordinal)) { }
                Check(!File.Exists(report), "回退后的旧识别报告仍可导出。");
                var refreshed = window.ScanFolderAsync(fixture.Game);
                pump(refreshed);
                Check(refreshed.Result?.LocalEngineMatches.Single().Id == first.Id, "重新扫描未使用恢复的 v1。");
            });
        });

        test("TASK-053 WPF 回退确认期间版本变化会明确拒绝", () =>
        {
            var fixture = new EngineFixture(root, "task053-stale-rollback");
            var first = fixture.Store.ConfirmProposal(fixture.Propose("原始方案", advisory: true));
            var second = UpgradeRecipe(fixture, first, "当前方案");
            UseWindow(fixture, window =>
            {
                OpenPanel(window, pump, 0);
                LocalEngineRecord? third = null;
                SetRollbackPrompt(window, (current, previous) =>
                {
                    Check(current.Id == second.Id && previous.Id == first.Id, "错误的历史版本进入二次确认。");
                    third = UpgradeRecipe(fixture, current, "并发升级的方案");
                    return true;
                });
                Click(ItemButton(Confirmed(window), "RollbackEngineButton"));
                Wait(pump, () => Ready(Panel(window)));
                Check(third is { Revision: 3 } && fixture.Store.List().Confirmed.Single().Id == third.Id &&
                    Status(window).Contains("回退失败", StringComparison.Ordinal) &&
                    Status(window).Contains("版本已改变", StringComparison.Ordinal),
                    "回退未校验用户实际审阅的版本对，或未显示并发变化原因。");
            });
        });

        test("TASK-053 WPF 新扫描等待已开始的历史回退", () =>
        {
            var fixture = new EngineFixture(root, "task053-scan-during-rollback", withPatch: true);
            var first = fixture.Store.ConfirmProposal(fixture.Propose("补丁初版", advisory: true));
            _ = UpgradeRecipe(fixture, first, "当前方案");
            UseWindow(fixture, window =>
            {
                OpenPanel(window, pump, 0);
                SetRollbackPrompt(window, (_, _) => true);
                Task<ScanResult?> scan;
                bool scanStartedDuringRollback;
                using (ProjectMutationGate.Enter(fixture.Project, CancellationToken.None))
                {
                    Click(ItemButton(Confirmed(window), "RollbackEngineButton"));
                    Check(!Ready(Panel(window)), "回退未进入等待证据锁的后台操作。");
                    scan = window.ScanFolderAsync(fixture.Game);
                    scanStartedDuringRollback = !window.CanStartAction || scan.IsCompleted;
                }
                pump(scan);
                Wait(pump, () => Ready(Panel(window)));
                Check(!scanStartedDuringRollback && scan.Result?.LocalEngineMatches.Single().Id == first.Id,
                    "新扫描在历史回退提交前开始并可能发布已替换的识别结果。");
            });
        });

        test("TASK-053 WPF 项目诊断等待已开始的历史回退", () =>
        {
            var fixture = new EngineFixture(root, "task053-diagnose-during-rollback", withPatch: true);
            var first = fixture.Store.ConfirmProposal(fixture.Propose("项目初版", advisory: true));
            var second = UpgradeRecipe(fixture, first, "项目当前版本");
            UseWindow(fixture, window =>
            {
                pump(window.OpenProjectAsync(fixture.Project));
                OpenPanel(window, pump, 0);
                SetRollbackPrompt(window, (_, _) => true);
                Task workbench;
                bool diagnosisStartedDuringRollback;
                using (ProjectMutationGate.Enter(fixture.Project, CancellationToken.None))
                {
                    Click(ItemButton(Confirmed(window), "RollbackEngineButton"));
                    workbench = window.ShowCoExtractionAsync(preferProject: true);
                    diagnosisStartedDuringRollback = Find<TextBlock>(window, "CoExtractDiagnosis").Text.Contains("正在核对封包", StringComparison.Ordinal);
                }
                pump(workbench);
                Check(!diagnosisStartedDuringRollback && window.CurrentProjectBrief.Contains(first.Id, StringComparison.Ordinal) &&
                    !window.CurrentProjectBrief.Contains(second.Id, StringComparison.Ordinal),
                    "项目诊断在历史回退提交前开始并可能复制已被替换的版本。");
            });
        });

        test("TASK-053 WPF 顶部告警显示无效签章原因并过滤伪造记录", () =>
        {
            var fixture = new EngineFixture(root, "task053-seal");
            var valid = fixture.Store.ConfirmProposal(fixture.Propose("完整记录", advisory: true));
            var changed = fixture.Store.ConfirmProposal(fixture.Propose("待篡改记录", advisory: true));
            string path = Path.Combine(Path.GetDirectoryName(fixture.Settings)!, "engine-library", "local-engines.jsonl");
            var rows = File.ReadAllLines(path).Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
            var untouched = rows.Single(row => (string?)row["id"] == valid.Id);
            var rewritten = rows.Single(row => (string?)row["id"] == changed.Id);
            rewritten["name"] = "已篡改记录";
            var unsigned = (JsonObject)untouched.DeepClone();
            unsigned["id"] = Guid.NewGuid().ToString("N");
            unsigned["lineageId"] = "LE-20261207-FFFFFF";
            unsigned["confirmSeal"] = null;
            File.WriteAllLines(path, new[] { untouched, rewritten, unsigned }.Select(row => row.ToJsonString(DataJson.LineOptions)));
            var inventory = fixture.Store.List();
            Check(inventory.Warnings.Count == 2 && inventory.Confirmed.Single().Id == valid.Id, "签章告警夹具未正确拒绝待测记录。");
            UseWindow(fixture, window =>
            {
                OpenPanel(window, pump, 0);
                var warnings = Find<ListBox>(Panel(window), "EngineLibraryWarningList");
                Check(warnings.IsVisible && warnings.Items.Cast<string>().SequenceEqual(inventory.Warnings) &&
                    Confirmed(window).Items.Count == 1 &&
                    RowText(Confirmed(window), "EngineLineageText").Contains(valid.LineageId!, StringComparison.Ordinal),
                    "窗口未展示具体签章告警，或把无效记录列为正式规则。");
                File.WriteAllLines(path, [untouched.ToJsonString(DataJson.LineOptions)]);
                Click(Panel(window), "RefreshEnginesButton");
                Wait(pump, () => Ready(Panel(window)));
                Check(!warnings.IsVisible && warnings.Items.Count == 0, "库恢复完整后仍显示上一轮告警。");
            });
        });

        test("TASK-053 WPF 入库验真总量与补丁净增分别显示", () =>
        {
            foreach (bool patch in new[] { false, true })
            {
                var fixture = new EngineFixture(root, patch ? "task053-patch-evidence" : "task053-ingest-evidence", withPatch: patch);
                var draft = fixture.Propose("验真产物", advisory: true);
                UseWindow(fixture, window =>
                {
                    OpenPanel(window, pump, 1);
                    var pending = Pending(window);
                    string evidence = RowText(pending, "EngineVerificationText");
                    var net = ItemControl<TextBlock>(pending, "EngineNetAddedText");
                    Check(evidence.Contains($"有效资产 {draft.Verification.ValidAssets:N0}", StringComparison.Ordinal) &&
                        evidence.Contains($"有效台词 {draft.Verification.ValidDialogue:N0}", StringComparison.Ordinal) &&
                        evidence.Contains("本批产物基础检查通过率", StringComparison.Ordinal) &&
                        evidence.Contains("覆盖未知", StringComparison.Ordinal) && !evidence.Contains("净增", StringComparison.Ordinal),
                        "卡片没有明确呈现验真总量。");
                    Check(patch ? net.IsVisible && net.Text == "本次净增 资产 +1 / 台词 +0" :
                        net.Visibility == Visibility.Collapsed && !net.Text.Contains("净增", StringComparison.Ordinal),
                        "入库提案误显示净增，或补丁提案遗漏了实证净增。");
                });
            }
        });

        test("TASK-053 WPF 无效历史签章可见且无法回退", () =>
        {
            var fixture = new EngineFixture(root, "task053-invalid-history");
            var first = fixture.Store.ConfirmProposal(fixture.Propose("归档初版", advisory: true));
            var second = UpgradeRecipe(fixture, first, "已签章当前版本");
            string path = Path.Combine(Path.GetDirectoryName(fixture.Settings)!, "engine-library", "history.jsonl");
            var archived = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            archived["summary"] = "测试中已改动的历史摘要";
            File.WriteAllLines(path, [archived.ToJsonString(DataJson.LineOptions)]);
            UseWindow(fixture, window =>
            {
                OpenPanel(window, pump, 0);
                var warnings = Find<ListBox>(Panel(window), "EngineLibraryWarningList");
                Check(warnings.IsVisible && warnings.Items.Cast<string>().Any(message => message.Contains("history.jsonl", StringComparison.Ordinal) &&
                    message.Contains("确认签章校验失败", StringComparison.Ordinal)) &&
                    fixture.Store.List().Confirmed.Single().Id == second.Id &&
                    ItemButton(Confirmed(window), "RollbackEngineButton").Visibility == Visibility.Collapsed,
                    "历史签章无效后告警消失、仍能回退或影响了有效现行版本。");
            });
        });

        test("TASK-053 WPF 提取摘要、扫描与项目共解简报显示命中谱系和版本", () =>
        {
            foreach (bool advisory in new[] { false, true })
            {
                var fixture = new EngineFixture(root, advisory ? "task053-recipe-brief" : "task053-mechanical-brief");
                var first = fixture.Store.ConfirmProposal(fixture.Propose("已确认方案", advisory));
                var active = Upgrade(fixture, first, "当前修订", advisory);
                UseWindow(fixture, window =>
                {
                    var scan = window.ScanFolderAsync(fixture.Game);
                    pump(scan);
                    string expected = $"谱系编号 {active.LineageId} · v2";
                    Check(scan.Result?.LocalEngineMatches.Single().Id == active.Id &&
                        Find<TextBlock>(window, "LocalEngineMatchText").Text.Contains(expected, StringComparison.Ordinal),
                        "提取摘要未显示实际命中的谱系及版本。");
                    pump(window.ShowCoExtractionAsync());
                    Check(window.CurrentProjectBrief.Contains(expected, StringComparison.Ordinal) &&
                        window.CurrentProjectBrief.Contains(active.Id, StringComparison.Ordinal),
                        "扫描共解简报未保留可交给外部 AI 的谱系、版本与记录 ID。");
                    pump(window.OpenProjectAsync(fixture.Project));
                    pump(window.ShowCoExtractionAsync(preferProject: true));
                    Check(window.CurrentProjectBrief.Contains(expected, StringComparison.Ordinal) &&
                        window.CurrentProjectBrief.Contains(active.Id, StringComparison.Ordinal),
                        "资源库项目的实际诊断简报遗漏有效的本机引擎谱系。");
                });
            }
        });

        test("TASK-053 更新记录通过发布说明严格 UTF-8 与 512 KiB 边界", () =>
        {
            string? repo = FindRepo(Directory.GetCurrentDirectory()) ?? FindRepo(AppContext.BaseDirectory);
            Check(repo != null, "找不到仓库中的更新记录。");
            var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            byte[] bytes = File.ReadAllBytes(Path.Combine(repo!, "docs", "更新记录.md"));
            string notes = utf8.GetString(bytes);
            int published = notes.IndexOf("## 1.0.0 正式版", StringComparison.Ordinal);
            Check(bytes.Length is > 0 and <= 512 * 1024 && published > 0, "更新记录为空、超过发布容量或缺少正式版章节。");
            string pending = notes[..published];
            foreach (string term in new[] { "## 1.1.0 正式版", "lineageId", "DPAPI", "回退上一版",
                "PE 附带数据", "通用 EXE 图标", "bluebox_local_engine_withdraw", "--source-root", "capabilities --summary" })
                Check(pending.Contains(term, StringComparison.Ordinal), $"待发布更新缺少 {term}。");
        });
    }

    private static string RowText(ListBox list, string name) => ItemControl<TextBlock>(list, name).Text;

    private static LocalEngineRecord UpgradeRecipe(EngineFixture fixture, LocalEngineRecord prior, string name) => Upgrade(fixture, prior, name, advisory: true);

    private static LocalEngineRecord Upgrade(EngineFixture fixture, LocalEngineRecord prior, string name, bool advisory) =>
        fixture.Store.ConfirmProposal(fixture.Store.Propose(fixture.Proposal(name, advisory) with { LineageId = prior.LineageId },
            fixture.Archive, fixture.Project));

    private static void SetRollbackPrompt(MainWindow window, Func<LocalEngineRecord, LocalEngineRecord, bool> review) =>
        Panel(window).ConfirmRollbackRecord = review;

    private static string? FindRepo(string start)
    {
        for (var folder = new DirectoryInfo(start); folder != null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "BlueBox.slnx"))) return folder.FullName;
        return null;
    }
}

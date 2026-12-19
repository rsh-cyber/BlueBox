using System.IO;
using BlueBox.Core;
using BlueBox.Core.Workflows;
using static TopicBPathsTests;

internal static class TopicBResumeTests
{
    private sealed class Observer(Action<WorkProgress> report) : IProgress<WorkProgress>
    {
        public void Report(WorkProgress value) => report(value);
    }

    private static void Reject(Action action, string expected)
    {
        try { action(); }
        catch (Exception e) when (e is InvalidOperationException or IOException or InvalidDataException &&
                                  e.Message.Contains(expected, StringComparison.Ordinal)) { return; }
        throw new InvalidDataException("预期安全停止：" + expected);
    }

    private static ProjectExtractionResult Extract(GameCandidate candidate, string output, ExtractionMode mode,
        string? reader = null) => ProjectWorkflow.ExtractAsync(candidate, output, false,
            mode: mode, readerFingerprint: reader).GetAwaiter().GetResult();

    private static string Fixture(string root, string name)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        File.WriteAllBytes(Path.Combine(source, "a.webp"), Image);
        return source;
    }

    public static void Run(string root, Action<string, Action> test)
    {
        test("议题B 已完成项目显式跳过不写资源、诊断或清单", () =>
        {
            string source = Fixture(root, "B-skip");
            string output = Path.Combine(root, "B-skip-project");
            var first = Extract(Scan(source), output, ExtractionMode.Default);
            var stamps = Directory.GetFiles(output, "*", SearchOption.AllDirectories)
                .ToDictionary(file => file, File.GetLastWriteTimeUtc);
            foreach (var mode in new[] { ExtractionMode.SkipExisting, ExtractionMode.Resume, ExtractionMode.RetryFailed })
            {
                var result = Extract(Scan(source), output, mode);
                Require(first.Project.Document.ProjectId == result.Project.Document.ProjectId &&
                    result.Execution is { Action: "skipped", ReusedAssets: 1, CompletedStages.Length: 5 } &&
                    stamps.All(kv => File.GetLastWriteTimeUtc(kv.Key) == kv.Value) &&
                    stamps.Count == Directory.GetFiles(output, "*", SearchOption.AllDirectories).Length,
                    "复用时改写了项目或未核实完成状态。");
            }
        });

        test("议题B 假完成、缺清单、空项目重试均不启动写入", () =>
        {
            string source = Fixture(root, "B-fake");
            string output = Path.Combine(root, "B-fake-project");
            Reject(() => Extract(Scan(source), output, ExtractionMode.RetryFailed), "失败记录");
            Require(!Directory.Exists(output), "空项目重试不应建立项目。");
            Directory.CreateDirectory(output);
            string index = Path.Combine(output, "assets.jsonl");
            File.WriteAllText(index, "{}");
            Reject(() => Extract(Scan(source), output, ExtractionMode.SkipExisting), "非项目");
            Require(File.ReadAllText(index) == "{}", "假完成索引被改写。");
            File.Delete(index);
            var old = new ExtractionService().Extract(Scan(source), output);
            string hash = SafeFiles.HashFile(old.ProjectFile);
            Reject(() => Extract(Scan(source), output, ExtractionMode.Resume), "旧项目");
            Require(SafeFiles.HashFile(old.ProjectFile) == hash, "旧版未核项目被改写。");
        });

        test("议题B 来源、产物、读取器、整理输出与提取选项冲突分开报告并保留原件", () =>
        {
            string source = Fixture(root, "B-drift");
            string output = Path.Combine(root, "B-drift-project");
            var candidate = Scan(source);
            var first = Extract(candidate, output, ExtractionMode.Resume);
            var raw = first.Project.Assets.Single().RawPath;
            var image = Path.Combine(source, "a.webp");
            string original = SafeFiles.HashFile(first.Project.ProjectFile);
            Reject(() => Extract(candidate, output, ExtractionMode.Resume, "other-plan"), "读取器");
            Reject(() => ProjectWorkflow.ExtractAsync(candidate, output, true, mode: ExtractionMode.Resume)
                .GetAwaiter().GetResult(), "提取选项");
            File.WriteAllBytes(image, Image.Reverse().ToArray());
            Reject(() => Extract(candidate, output, ExtractionMode.Resume), "来源内容");
            File.Delete(image);
            Reject(() => Extract(candidate, output, ExtractionMode.Resume), "来源缺失");
            File.WriteAllBytes(image, Image);
            File.AppendAllText(raw, "user");
            Reject(() => Extract(candidate, output, ExtractionMode.SkipExisting), "产物已修改");
            Require(File.ReadAllBytes(raw).Length > Image.Length, "有修改的原件被覆盖。");
            File.Delete(raw);
            Reject(() => Extract(candidate, output, ExtractionMode.Resume), "产物缺失");
            File.WriteAllBytes(raw, Image);
            var copy = Directory.GetFiles(Path.Combine(output, ProjectOrganizer.Folder), "*.png", SearchOption.AllDirectories).Single();
            File.AppendAllText(copy, "edited");
            Reject(() => Extract(candidate, output, ExtractionMode.Resume), "产物已修改");
            Require(SafeFiles.HashFile(first.Project.ProjectFile) == original, "拒绝复用时改写了清单。");
        });

        test("议题B 同名来源换角色、交换检查点、规则变化、增加第二包均拒绝复用", () =>
        {
            string source = Directory.CreateDirectory(Path.Combine(root, "B-identity")).FullName;
            string output = Path.Combine(root, "B-identity-project");
            string other = output + "-other";
            WriteBsa(Path.Combine(source, "main.bsa"), "main.webp");
            var first = Extract(Scan(source), output, ExtractionMode.SkipExisting);
            var second = Extract(Scan(source), other, ExtractionMode.SkipExisting);
            string journal = Path.Combine(output, ".bluebox-resume.json");
            byte[] original = File.ReadAllBytes(journal);
            File.Copy(Path.Combine(other, ".bluebox-resume.json"), journal, overwrite: true);
            Reject(() => Extract(Scan(source), output, ExtractionMode.Resume), "项目标识");
            File.WriteAllBytes(journal, original);
            var changed = Scan(source);
            var package = changed.Packages.Single();
            changed.IndependentSources[package] = "BSA";
            changed.Packages.Clear();
            Reject(() => Extract(changed, output, ExtractionMode.Resume), "入口");
            string rules = Path.Combine(output, "organize-rules.json");
            File.WriteAllText(rules, """{"schemaVersion":1,"textViews":{"bySpeaker":false}}""");
            Reject(() => Extract(Scan(source), output, ExtractionMode.SkipExisting), "整理规则");
            File.Delete(rules);
            WriteBsa(Path.Combine(source, "update.bsa"), "update.webp");
            Reject(() => Extract(Scan(source), output, ExtractionMode.SkipExisting), "新增来源");
            Require(first.Project.Document.ProjectId != second.Project.Document.ProjectId &&
                File.ReadAllBytes(journal).SequenceEqual(original), "核验失败后改写了检查点。");
        });

        test("议题B XP3 多语配置重复键只记 Errors 时不得跳过，并从文案阶段续提", () =>
        {
            string source = Directory.CreateDirectory(Path.Combine(root, "B-text-errors")).FullName;
            string output = Path.Combine(root, "B-text-errors-project");
            File.WriteAllBytes(Path.Combine(source, "data.xp3"),
                Xp3Tests.Make("main/syslangtext_en.ini", "!section Menu\nStart\tStart\nStart\tReplay\nClose\tEnd\n"u8.ToArray()));
            var first = Extract(Scan(source), output, ExtractionMode.Default);
            Require(first.Text.FailedScripts == 0 && first.Text.Errors.Any(e => e.Contains("重复的节与键")),
                "夹具未触发只记 Errors 的 KAGEX 界面配置问题。");
            var review = Extract(Scan(source), output, ExtractionMode.SkipExisting);
            Require(review.Execution.Action == "needs-resume" && review.Execution.PendingStages.FirstOrDefault() == "text",
                "只记 Errors 的文案问题被误判为完整项目。");
            var retry = Extract(Scan(source), output, ExtractionMode.Resume);
            Require(retry.Execution.ExecutedStages.SequenceEqual(["text", "convert", "compose", "organize"]) &&
                retry.Text.Errors.Count > 0, "续提未从出错的文案阶段开始。");
        });

        test("议题B 分类索引改动或缺失不得跳过或覆盖", () =>
        {
            string source = Fixture(root, "B-category");
            string output = Path.Combine(root, "B-category-project");
            var first = Extract(Scan(source), output, ExtractionMode.Default);
            string index = Path.Combine(output, "分类索引.json");
            Require(SafeFiles.HashFile(index) == first.Project.Document.CategoryIndexHash, "索引与项目记录不一致。");
            File.WriteAllText(index, """{"userEdited":true}""");
            Reject(() => Extract(Scan(source), output, ExtractionMode.SkipExisting), "产物已修改");
            Require(File.ReadAllText(index).Contains("userEdited"), "手改索引被覆盖。");
            File.Delete(index);
            Reject(() => Extract(Scan(source), output, ExtractionMode.Resume), "产物缺失");
            Require(!File.Exists(index), "未确认就重建了删除的索引。");
        });

        test("议题B KAG 脚本缺失依赖不能跳过，PGD 转换失败从转换阶段续提", () =>
        {
            string source = Directory.CreateDirectory(Path.Combine(root, "B-missing")).FullName;
            string output = Path.Combine(root, "B-missing-project");
            File.WriteAllBytes(Path.Combine(source, "scene.xp3"),
                Xp3Tests.Make("scenario/story.ks", "*start\n[image storage=lost_bg]\nA line.[p]\n"u8.ToArray()));
            var first = Extract(Scan(source), output, ExtractionMode.Default);
            Require(first.Project.Document.MissingDependencies > 0 &&
                Extract(Scan(source), output, ExtractionMode.SkipExisting).Execution.Action == "needs-resume",
                "缺失依赖应当保留为未完成。");
            source = Directory.CreateDirectory(Path.Combine(root, "B-pgd")).FullName;
            output = Path.Combine(root, "B-pgd-project");
            Program.Pack(Path.Combine(source, "st.pac"), [("INVALID.PGD", "invalid PGD"u8.ToArray())]);
            first = Extract(Scan(source), output, ExtractionMode.Default);
            Require(first.Project.Document.PgdFailed > 0, "夹具未触发 PGD 转换故障。");
            var review = Extract(Scan(source), output, ExtractionMode.SkipExisting);
            Require(review.Execution.Action == "needs-resume" && review.Execution.PendingStages.FirstOrDefault() == "convert",
                "PGD 转换失败应从转换继续。");
        });

        test("议题B 合成中断只重做未提交阶段，跳过模式明确要求续提", () =>
        {
            string source = Fixture(root, "B-stage");
            string output = Path.Combine(root, "B-stage-project");
            try
            {
                ProjectWorkflow.ExtractAsync(Scan(source), output, false,
                    compose: (_, _, _, _) => throw new OperationCanceledException()).GetAwaiter().GetResult();
                throw new InvalidDataException("没有触发合成中断。");
            }
            catch (OperationCanceledException) { }
            var review = Extract(Scan(source), output, ExtractionMode.SkipExisting);
            Require(ProjectWorkflow.HasPendingStage(output, review.Project.Document.ProjectId) &&
                !ProjectWorkflow.HasPendingStage(output, Guid.NewGuid().ToString("N")),
                "状态未标暂停时应准确检测同项目的合成中断。");
            Require(review.Execution.Action == "needs-resume" &&
                review.Execution.CompletedStages.SequenceEqual(["extract", "text", "convert"]) &&
                review.Execution.PendingStages.SequenceEqual(["compose", "organize"]), "中断阶段记录有误。");
            var observed = new List<string>();
            var continued = ProjectWorkflow.ExtractAsync(Scan(source), output, false,
                new Observer(p => observed.Add(p.Stage)), mode: ExtractionMode.Resume).GetAwaiter().GetResult();
            Require(continued.Execution.Action == "resumed" && continued.Execution.PendingStages.Length == 0 &&
                !observed.Contains("核对来源") && continued.Execution.ExecutedStages.SequenceEqual(["compose", "organize"]) &&
                continued.Organization?.Assets == 1 &&
                !ProjectWorkflow.HasPendingStage(output, continued.Project.Document.ProjectId), "重读了已完成提取阶段。");
        });

        test("议题B 两次中断后仅重试剩余包，保留已验证资源和全部覆盖", () =>
        {
            string source = Directory.CreateDirectory(Path.Combine(root, "B-interrupt")).FullName;
            string output = Path.Combine(root, "B-interrupt-project");
            WriteBsa(Path.Combine(source, "bg.bsa"), "bg.webp");
            WriteBsa(Path.Combine(source, "fg.bsa"), "fg.webp");
            var seen = new List<string>();
            void Interrupt(int limit)
            {
                using var cancel = new CancellationTokenSource();
                var report = new Observer(p =>
                {
                    if (p.Stage != "核对来源") return;
                    seen.Add(p.Message);
                    if (seen.Count == limit) cancel.Cancel();
                });
                try
                {
                    ProjectWorkflow.ExtractAsync(Scan(source), output, false, report, cancel.Token,
                        mode: ExtractionMode.Resume).GetAwaiter().GetResult();
                    throw new InvalidDataException("预定的包中断没有发生。");
                }
                catch (OperationCanceledException) { }
            }
            Interrupt(2);
            var retained = ProjectRepository.Open(output).Assets.Single();
            var stamp = File.GetLastWriteTimeUtc(retained.RawPath);
            Interrupt(3);
            Require(seen[2] == seen[1] && seen[0] != seen[1], "第二次续提重读了成功包。");
            var last = ProjectWorkflow.ExtractAsync(Scan(source), output, false,
                new Observer(p => { if (p.Stage == "核对来源") seen.Add(p.Message); }),
                mode: ExtractionMode.RetryFailed).GetAwaiter().GetResult();
            Require(last.Execution is { Action: "retried", ReusedAssets: 1, RetriedPackages: 1 } &&
                last.Execution.RetriedSources.Length == 1 && last.Project.Assets.Count == 2 && seen.Count == 4 && seen[3] == seen[1] &&
                last.Project.Document.PackageCoverage.Count == 2 && last.Project.Document.PackageCoverage.All(p => !p.Incomplete) &&
                last.Project.Assets.All(a => SafeFiles.HashFile(a.RawPath) == a.Sha256) &&
                File.GetLastWriteTimeUtc(retained.RawPath) == stamp, "未按包复用，覆盖或内容发生漂移。");
            Require(Extract(Scan(source), output, ExtractionMode.SkipExisting).Execution.Action == "skipped",
                "续提完成后仍无法跳过。");
        });

        test("议题B 多包附带散装视频中断后继续必须覆盖全部来源", () =>
        {
            string source = Directory.CreateDirectory(Path.Combine(root, "B-loose-interrupt")).FullName;
            string output = Path.Combine(root, "B-loose-interrupt-project");
            WriteBsa(Path.Combine(source, "bg.bsa"), "bg.webp");
            WriteBsa(Path.Combine(source, "fg.bsa"), "fg.webp");
            File.WriteAllBytes(Path.Combine(source, "opening.mp4"),
                [0,0,0,24,102,116,121,112,109,112,52,50,0,0,0,0,109,112,52,50,105,115,111,109]);
            using var cancel = new CancellationTokenSource();
            int probes = 0;
            try
            {
                var observer = new Observer(p => { if (p.Stage == "核对来源" && ++probes == 2) cancel.Cancel(); });
                ProjectWorkflow.ExtractAsync(Scan(source), output, false, observer, cancel.Token, organize: false)
                    .GetAwaiter().GetResult();
                throw new InvalidDataException("未中断第二包读取。");
            }
            catch (OperationCanceledException) { }
            var continued = ProjectWorkflow.ExtractAsync(Scan(source), output, false, organize: false, mode: ExtractionMode.Resume)
                .GetAwaiter().GetResult();
            Require(continued.Project.Assets.Count == 3 && continued.Project.Assets.Any(a => a.Package == "opening.mp4"),
                "中断后仅补封包导致散装来源丢失。");
        });

        test("议题B 第二包临时独占导致真实读取失败，解除后单包补提", () =>
        {
            string source = Directory.CreateDirectory(Path.Combine(root, "B-retry")).FullName;
            string output = Path.Combine(root, "B-retry-project");
            string bg = Path.Combine(source, "bg.bsa"), fg = Path.Combine(source, "fg.bsa");
            WriteBsa(bg, "bg.webp");
            WriteBsa(fg, "fg.webp");
            var candidate = Scan(source);
            // Use the per-source I/O isolation path with the same BSA reader.
            candidate.IndependentSources = new(StringComparer.OrdinalIgnoreCase) { [bg] = "BSA", [fg] = "BSA" };
            candidate.Packages.Clear();
            FileStream? held = null;
            ProjectExtractionResult partial;
            try
            {
                var observer = new Observer(p =>
                {
                    if (p.Stage == "核对来源" && held == null)
                        held = new FileStream(fg, FileMode.Open, FileAccess.Read, FileShare.None);
                });
                partial = ProjectWorkflow.ExtractAsync(candidate, output, false, observer).GetAwaiter().GetResult();
            }
            finally { held?.Dispose(); }
            Require(partial.Project.Assets.Count == 1 && partial.Execution.RetryablePackages.SequenceEqual(["fg.bsa"]),
                "故障包未单独列入可重试清单。");
            Require(Extract(candidate, output, ExtractionMode.SkipExisting).Execution.Action == "needs-resume",
                "部分提取误报可跳过。");
            var seen = new List<string>();
            var fixedResult = ProjectWorkflow.ExtractAsync(candidate, output, false,
                new Observer(p => { if (p.Stage == "核对来源") seen.Add(p.Message); }),
                mode: ExtractionMode.RetryFailed).GetAwaiter().GetResult();
            Require(fixedResult.Project.Assets.Count == 2 && fixedResult.Execution.RetriedPackages == 1 &&
                seen.Count == 1 && seen[0].StartsWith("fg.bsa", StringComparison.OrdinalIgnoreCase) &&
                fixedResult.Execution.RetryablePackages.Length == 0 && fixedResult.Organization?.Assets == 2 &&
                fixedResult.Project.Document.PackageCoverage.All(p => !p.Incomplete), "故障包解除后没有按包补齐依赖阶段。");
        });

        test("议题B 提取刚完成时中断，续提和普通重复提取均保留手改说明", () =>
        {
            string source = Fixture(root, "B-guide");
            string output = Path.Combine(root, "B-guide-project");
            using var cancel = new CancellationTokenSource();
            try
            {
                ProjectWorkflow.ExtractAsync(Scan(source), output, false,
                    new Observer(p => { if (p.Stage == "资源提取完成") cancel.Cancel(); }), cancel.Token).GetAwaiter().GetResult();
                throw new InvalidDataException("未复现结束边界中断。");
            }
            catch (OperationCanceledException) { }
            string guide = Path.Combine(output, "开始这里.txt");
            File.WriteAllText(guide, "manual note");
            Extract(Scan(source), output, ExtractionMode.Resume);
            Require(File.ReadAllText(guide) == "manual note", "续提覆盖了手改说明。");
            Extract(Scan(source), output, ExtractionMode.Default);
            Require(File.ReadAllText(guide) == "manual note", "普通重提覆盖了手改说明。");
        });

        test("议题B 同项目并发仅一方执行，另一方锁内重验后跳过", () =>
        {
            string source = Fixture(root, "B-concurrent");
            string output = Path.Combine(root, "B-concurrent-project");
            var runs = Enumerable.Range(0, 2).Select(_ =>
                ProjectWorkflow.ExtractAsync(Scan(source), output, false, mode: ExtractionMode.SkipExisting)).ToArray();
            var two = Task.WhenAll(runs).GetAwaiter().GetResult();
            Require(two.Count(r => r.Execution.Action == "skipped") == 1 &&
                two.Select(r => r.Project.Document.ProjectId).Distinct().Count() == 1 &&
                ProjectRepository.Open(output).Assets.Count == 1, "并发提取重复写入。");
        });
    }
}

using System.IO;
using BlueBox.Core;

internal static partial class Task054PostFieldTestFixTests
{
    private static void RunTextCleanup(string root, Action<string, Action> test)
    {
        test("TASK-054 回滚 21 段旧脚本后归档旧文案，再整理 4 份完整剧本", () =>
            VerifyScriptReplacement(Path.Combine(root, "remove-segments"), edit: false));
        test("TASK-054 回滚保留手工编辑的旧文案并报告，其他旧文案仍被归档", () =>
            VerifyScriptReplacement(Path.Combine(root, "keep-edited-segment"), edit: true));
        test("TASK-054 原生脚本暂时未解析时保留旧文案，同名已移除脚本仍可归档", () =>
            VerifyNativeScriptCollision(Path.Combine(root, "native-script-collision"), legacy: false));
        test("TASK-054 旧整理登记保留暂时未解析的原生文案，同名脚本换分类仍可归档", () =>
            VerifyNativeScriptCollision(Path.Combine(root, "legacy-script-collision"), legacy: true));
        test("TASK-054 同目录新输出不覆盖暂时未解析的同名单脚本文案", () =>
            VerifySameFolderScripts(Path.Combine(root, "same-folder-script-collision"), legacy: false));
        test("TASK-054 旧整理登记的同目录冲突也保留未解析脚本文案", () =>
            VerifySameFolderScripts(Path.Combine(root, "same-folder-legacy-collision"), legacy: true));
    }

    private static void VerifyNativeScriptCollision(string directory, bool legacy)
    {
        const string unparsedText = "暂时未解析的剧本";
        const string otherText = "另一份同名剧本";
        var project = PrepareNativeScriptCollision(directory, legacy ? unparsedText : otherText, legacy ? otherText : unparsedText);
        string projectRoot = project.Root;
        var firstLine = project.Lines.Single(line => line.Id == "a#1");
        var secondLine = project.Lines.Single(line => line.Id == "b#1");
        string folder = Path.Combine(projectRoot, ProjectOrganizer.Folder, "文案");
        string[] generated = Directory.GetFiles(folder, "*.txt");
        string retiredView = generated.Single(path => File.ReadAllText(path).Contains(otherText, StringComparison.Ordinal));
        string unparsedView = generated.Single(path => File.ReadAllText(path).Contains(unparsedText, StringComparison.Ordinal));
        string retiredHash = SafeFiles.HashFile(retiredView);
        string unparsedHash = SafeFiles.HashFile(unparsedView);

        project.Lines.Remove(firstLine);
        if (legacy)
        {
            WriteHashOnlyOrganizerState(projectRoot);
            secondLine.Kind = "system-text";
        }
        else
        {
            project.Assets.RemoveAll(asset => asset.Id == firstLine.SourceScript);
            project.Lines.Remove(secondLine);
        }
        ProjectOrganizer.Run(project, allowExternalMediaTools: false);
        RequireTextCleanup(!File.Exists(retiredView) &&
            SafeFiles.HashFile(ArchivedScript(projectRoot, retiredView, retiredHash)) == retiredHash,
            "同名仍在索引的原生脚本阻止了另一份已作废单脚本文案归档。");
        RequireTextCleanup(SafeFiles.HashFile(unparsedView) == unparsedHash,
            "暂时未解析的原生脚本丢失了旧文案。");
    }

    private static void VerifySameFolderScripts(string directory, bool legacy)
    {
        const string firstText = "仍有原件但本轮没有解析结果";
        const string secondText = "同名剧本本轮重新生成";
        var project = PrepareNativeScriptCollision(directory, firstText, "同名剧本上轮文案");
        string folder = Path.Combine(project.Root, ProjectOrganizer.Folder, "文案");
        string primary = Path.Combine(folder, "scene.txt");
        string alternate = Directory.GetFiles(folder, "scene_*.txt").Single();
        RequireTextCleanup(File.ReadAllText(primary).Contains(firstText, StringComparison.Ordinal), "测试未建立应受保护的同名主文件。");
        string hash = SafeFiles.HashFile(primary);
        if (legacy) WriteHashOnlyOrganizerState(project.Root);
        project.Lines.RemoveAll(line => line.Id == "a#1");
        project.Lines.Single().Original = secondText;

        ProjectOrganizer.Run(project, allowExternalMediaTools: false);
        RequireTextCleanup(SafeFiles.HashFile(primary) == hash, "同名输出覆盖了本轮暂时未解析的原生脚本文案。");
        RequireTextCleanup(File.ReadAllText(alternate).Contains(secondText, StringComparison.Ordinal),
            "同名剧本更新未写入其独立文案。");
    }

    private static ProjectSession PrepareNativeScriptCollision(string directory, string firstText, string secondText)
    {
        string projectRoot = Directory.CreateDirectory(directory).FullName;
        var project = new ProjectSession { Root = projectRoot };
        AddScript("a", "A", firstText);
        AddScript("b", "B", secondText);
        ProjectOrganizer.Run(project, allowExternalMediaTools: false);
        return project;

        void AddScript(string subfolder, string speaker, string content)
        {
            string relative = subfolder + "/scene.ks";
            string source = Path.Combine(projectRoot, "raw", subfolder, "scene.ks");
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            File.WriteAllText(source, content);
            string script = "script/" + relative;
            project.Assets.Add(new() { Id = script, Name = relative, Kind = "script", RawPath = source });
            project.Lines.Add(new() { Id = subfolder + "#1", SourceScript = script, Speaker = speaker, Original = content });
        }
    }

    private static void VerifyScriptReplacement(string work, bool edit)
    {
        const string editedText = "旧分段的手工注释";
        string seed = Directory.CreateDirectory(Path.Combine(work, "seed")).FullName;
        File.WriteAllText(Path.Combine(seed, "witness.ks"), "仅用于建立空白文案项目");
        string projectRoot = Path.Combine(work, "project");
        var commands = new AgentCommands(work);
        _ = commands.Ingest(seed, projectRoot);

        string[] segmented = Enumerable.Range(1, 14).Select(i => $"scene_a_p{i:00}.ks")
            .Concat(Enumerable.Range(1, 7).Select(i => $"scene_b_p{i:00}.ks")).ToArray();
        var initial = ApplyScriptPatch(work, projectRoot, "partial", segmented);
        RequireTextCleanup(initial.AddedDialogue == 21 && initial.AddedAssets == 21 &&
            initial.Project.Lines.Count(line => !string.IsNullOrEmpty(line.Speaker)) == 21,
            "分段补丁未成功建立 21 份有说话人的源脚本和文案。");
        _ = commands.Organize(projectRoot);
        string folder = Path.Combine(projectRoot, ProjectOrganizer.Folder, "文案");
        var partialViews = Directory.GetFiles(folder, "*.txt").ToDictionary(path => path, SafeFiles.HashFile);
        RequireTextCleanup(partialViews.Count == 21, "分段整理未生成 21 份单脚本文案。");
        string editedView = Path.Combine(folder, "scene_a_p01.txt");
        if (edit) File.AppendAllText(editedView, editedText);
        else WriteHashOnlyOrganizerState(projectRoot);

        var rollback = CoExtractionPatchService.Rollback(projectRoot, initial.SnapshotId, work);
        RequireTextCleanup(rollback.Project.Lines.Count == 0 && rollback.Project.Assets.Count == 1 &&
            rollback.RolledBackSnapshots.SequenceEqual([initial.SnapshotId]), "回滚未撤销旧分段脚本和台词。");
        if (edit)
            RequireTextCleanup(rollback.Warnings.Any(issue => issue.Contains("scene_a_p01.txt", StringComparison.Ordinal)),
                "回滚保留手改旧文案时没有报出对应的整理问题。");

        string[] complete = ["scene_a.ks", "scene_b.ks", "scene_c.ks", "scene_d.ks"];
        var replacement = ApplyScriptPatch(work, projectRoot, "complete", complete);
        RequireTextCleanup(replacement.AddedDialogue == 4 && replacement.AddedAssets == 4 &&
            replacement.Project.Lines.Count(line => !string.IsNullOrEmpty(line.Speaker)) == 4,
            "完整剧本补丁未成功补入 4 份有说话人的源脚本和文案。");
        _ = commands.Organize(projectRoot);
        string[] current = Directory.GetFiles(folder, "*.txt").Select(path => Path.GetFileName(path)!).ToArray();
        var expected = complete.Select(script => Path.GetFileNameWithoutExtension(script) + ".txt").ToHashSet();
        if (edit) expected.Add(Path.GetFileName(editedView));
        RequireTextCleanup(expected.SetEquals(current), "单脚本文案目录仍有已回滚的分段文件，或新文案缺失。");
        foreach (var (path, hash) in partialViews)
        {
            string archived = ArchivedScript(projectRoot, path, hash);
            if (edit && path == editedView)
                RequireTextCleanup(File.ReadAllText(path).EndsWith(editedText, StringComparison.Ordinal) && !File.Exists(archived),
                    "手工编辑的旧文案被移动或覆盖。");
            else
                RequireTextCleanup(SafeFiles.HashFile(archived) == hash, "旧文案未归档为原始字节。");
        }
    }

    private static void WriteHashOnlyOrganizerState(string projectRoot)
    {
        // Older projects only recorded the hash for each generated text view.
        string statePath = Path.Combine(projectRoot, ProjectOrganizer.Folder, ".generated.json");
        var state = DataJson.Load<Dictionary<string, string>>(statePath);
        DataJson.Save(statePath, state.Where(item => item.Value.Length == 64 && item.Value.All(Uri.IsHexDigit))
            .ToDictionary(item => item.Key, item => item.Value));
    }

    private static CoExtractionPatchResult ApplyScriptPatch(string work, string projectRoot, string name, string[] scripts)
    {
        string stage = Directory.CreateDirectory(Path.Combine(work, name)).FullName;
        string Original(string script) => "剧本台词 " + script;
        foreach (string script in scripts) File.WriteAllText(Path.Combine(stage, script), Original(script));
        DataJson.Save(Path.Combine(stage, "patch-manifest.json"), new
        {
            schemaVersion = 1,
            addAssets = scripts.Select(path => new { path }),
            addDialogue = scripts.Select(sourceScript => new { sourceScript, sourceLine = 1, speaker = "角色", original = Original(sourceScript) })
        });
        return CoExtractionPatchService.Patch(projectRoot, stage, work);
    }

    private static string ArchivedScript(string projectRoot, string source, string hash) =>
        Path.Combine(projectRoot, "诊断", "整理历史", hash, "文案", Path.GetFileName(source));

    private static void RequireTextCleanup(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

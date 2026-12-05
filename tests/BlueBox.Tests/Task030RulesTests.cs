using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class Task030RulesTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-030 默认整理入口读取项目级规则", () =>
        {
            var project = Project(root, "project-default");
            var asset = Asset(project, "sprites/pose.png");
            File.WriteAllText(Path.Combine(project.Root, "organize-rules.json"), """
                {"schemaVersion":1,"classificationRules":[{"id":"project","kinds":["image"],"targetCategory":"自定义立绘"}]}
                """);
            ResourceGroups.Apply(project);
            Require(asset.BrowseCategory == "自定义立绘" && asset.CategoryEvidence.Contains("[规则:project]", StringComparison.Ordinal),
                "默认入口没有读取项目规则或保留其证据。");
        });

        test("TASK-030 规则分层逐项覆盖并按优先级及文件顺序取首条", () =>
        {
            var project = Project(root, "layers");
            string portable = Portable(project);
            Rules(Path.Combine(portable, "Data"), """
                {"schemaVersion":1,"categoryFolders":{"影像":"portable","附录":"portable/notes"},"textViews":{"byScript":false,"bySpeaker":false},
                "classificationRules":[{"id":"portable","priority":-100,"extensions":[".png"],"targetCategory":"低层"},
                   {"id":"disabled","extensions":[".gif"],"targetCategory":"不可见"}]}
                """);
            Rules(project.Root, """
                {"schemaVersion":1,"categoryFolders":{"影像":"project"},"textViews":{"byScript":true},
                "classificationRules":[{"id":"disabled","enabled":false,"targetCategory":"不可见"},
                   {"id":"last-priority","priority":45,"extensions":[".png"],"targetCategory":"错误顺序"},
                   {"id":"first-tie","priority":12,"extensions":[".png"],"targetCategory":"项目规则"},
                   {"id":"second-tie","priority":12,"extensions":[".png"],"targetCategory":"错误同分顺序"}]}
                """);
            string explicitFolder = Path.Combine(project.Root, "explicit");
            Rules(explicitFolder, """
                {"schemaVersion":1,"categoryFolders":{"影像":"explicit/sub"},"textViews":{"storyFullText":false},
                "classificationRules":[{"id":"explicit","priority":900,"fileNameGlobs":["hero*.png"],"targetCategory":"命令规则"}]}
                """);
            var hero = Asset(project, "hero-1.png");
            var other = Asset(project, "other.png");
            var disabled = Asset(project, "disabled.gif");
            var rules = OrganizeRules.Load(portable, project.Root, Path.Combine(explicitFolder, OrganizeRules.FileName));
            ResourceGroups.Apply(project, rules: rules);
            Require(hero.BrowseCategory == "命令规则" && other.BrowseCategory == "项目规则" && disabled.BrowseCategory == "其他图像",
                "分层顺序、首条匹配或对下层同名规则的禁用失效。");
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(AgentRulesExport.Export(rules).Data, DataJson.Options));
            var data = json.RootElement.GetProperty("organizeRules");
            var folders = data.GetProperty("categoryFolders");
            var views = data.GetProperty("textViews");
            Require(data.GetProperty("schemaVersion").GetInt32() == 1 && folders.GetProperty("影像").GetString() == "explicit/sub" &&
                folders.GetProperty("附录").GetString() == "portable/notes" && views.GetProperty("byScript").GetBoolean() &&
                !views.GetProperty("bySpeaker").GetBoolean() && !views.GetProperty("storyFullText").GetBoolean() &&
                views.GetProperty("translationViews").GetBoolean() && data.GetProperty("classificationRules").GetArrayLength() == 6,
                "导出缺少有效规则、跳过的低层定义或合并结果。");
        });

        test("TASK-030 匹配同时核对引擎 ID、媒体、路径、扩展、尺寸和字节范围", () =>
        {
            var project = Project(root, "matching");
            project.Document.Engine = "Kirikiri / XP3";
            string portable = Portable(project);
            var matching = Asset(project, "MEDIA/Sprites/HeroA.PNG");
            matching.DecodedSize = 128;
            var wrongDirectory = Asset(project, "media/sprites-old/heroA.png");
            var wrongWidth = Asset(project, "media/sprites/heroB.png");
            var noHeight = Asset(project, "media/sprites/heroC.png");
            var wrongBytes = Asset(project, "media/sprites/heroD.png");
            var wrongKind = Asset(project, "media/sprites/heroE.png", "其他资源", "other");
            var wrongEngine = Asset(project, "media/sprites/heroF.png");
            var longFileName = Asset(project, "media/sprites/heroExtra.png");
            var wrongSuffix = Asset(project, "media/sprites/heroG.webp");
            wrongDirectory.DecodedSize = wrongWidth.DecodedSize = noHeight.DecodedSize = wrongKind.DecodedSize =
                wrongEngine.DecodedSize = longFileName.DecodedSize = wrongSuffix.DecodedSize = 128;
            wrongWidth.Width = 721;
            noHeight.Height = 0;
            wrongBytes.DecodedSize = 129;
            wrongEngine.EntranceEngine = "Ren'Py";
            Rules(project.Root, """
                {"schemaVersion":1,"classificationRules":[{"id":"match","engines":["KIRIKIRI"],"kinds":["IMAGE"],
                "extensions":[".png"],"pathPrefixes":["media\\"],"pathSegments":["sprites"],
                "fileNameGlobs":["media/sprites/hero?.*"],"minWidth":720,"maxWidth":720,"minHeight":480,"maxHeight":480,
                "minBytes":128,"maxBytes":128,"targetCategory":"测试分类","targetGroup":"一级\\二级","evidence":"像素和路径均命中"}]}
                """);
            ResourceGroups.Apply(project, rules: OrganizeRules.Load(portable, project.Root));
            Require(project.Assets.Where(asset => asset.BrowseCategory == "测试分类").SequenceEqual([matching]) &&
                matching.BrowseGroup == "一级/二级" && matching.Category == "其他图像" &&
                matching.CategoryEvidence == "像素和路径均命中 [规则:match]", "过滤条件、归一化路径或原始分类溯源错误。");
        });

        test("TASK-030 项目使用引擎 ID 时匹配规则中的引擎显示名", () =>
        {
            var project = Project(root, "engine-alias");
            project.Document.Engine = "kirikiri";
            var matching = Asset(project, "hero.png");
            var otherEntrance = Asset(project, "other.png");
            otherEntrance.EntranceEngine = "renpy";
            Rules(project.Root, """
                {"schemaVersion":1,"classificationRules":[{"id":"engine-alias","engines":["KIRIKIRI / xp3"],"targetCategory":"规则立绘"}]}
                """);
            ResourceGroups.Apply(project, rules: OrganizeRules.Load(Portable(project), project.Root));
            Require(matching.BrowseCategory == "规则立绘" && otherEntrance.BrowseCategory == "其他图像",
                "项目引擎 ID 未识别规则显示名，或应用到了另一处引擎入口。");
        });

        test("TASK-030 损坏或不安全的可选规则报诊断，显式无效输入报参数错误", () =>
        {
            var project = Project(root, "validation");
            string portable = Portable(project);
            Rules(Path.Combine(portable, "Data"), """
                {"schemaVersion":1,"classificationRules":[{"id":"fallback","targetCategory":"低层回退"}]}
                """);
            var asset = Asset(project, "image.png");
            foreach (string invalid in new[]
            {
                "{", "{}", "{\"schemaVersion\":2}", "{\"schemaVersion\":1,\"schemaVersion\":1}",
                "{\"schemaVersion\":1,\"categoryFolders\":{\"CG\":\"\\ud800\"}}",
                "{\"schemaVersion\":1,\"categoryFolders\":{\"CG\":\"../outside\"}}",
                "{\"schemaVersion\":1,\"categoryFolders\":{\"CG\":\"C:\\\\outside\"}}",
                "{\"schemaVersion\":1,\"categoryFolders\":{\"CG\":\"my/LPT¹.txt\"}}",
                "{\"schemaVersion\":1,\"categoryFolders\":{\"CG\":\"Meta图像/伪证\"}}",
                "{\"schemaVersion\":1,\"categoryFolders\":{\"CG\":\".generated.json/sub\"}}",
                "{\"schemaVersion\":1,\"categoryFolders\":{\"CG\":\"文案/文案与配音.jsonl/sub\"}}",
                "{\"schemaVersion\":1,\"classificationRules\":[{\"id\":\"dup\",\"targetCategory\":\"CG\"},{\"id\":\"Dup\",\"targetCategory\":\"CG\"}]}",
                "{\"schemaVersion\":1,\"classificationRules\":[{\"id\":\"bad\",\"targetCategory\":\"Meta图像\",\"overrideBuiltin\":true}]}",
                "{\"schemaVersion\":1,\"classificationRules\":[{\"id\":\"bad\",\"targetCategory\":\"CG\",\"fileNameRegex\":\".*\"}]}",
                "{\"schemaVersion\":1,\"classificationRules\":[{\"id\":\"range\",\"targetCategory\":\"CG\",\"minBytes\":4,\"maxBytes\":3}]}",
                "{\"schemaVersion\":1,\"textViews\":{\"bySpeaker\":\"false\"}}",
                new string(' ', OrganizeRules.MaxFileBytes) + "{\"schemaVersion\":1}"
            })
            {
                Rules(project.Root, invalid);
                var rules = OrganizeRules.Load(portable, project.Root);
                ResourceGroups.Apply(project, rules: rules);
                var result = AgentRulesExport.Export(rules);
                Require(asset.BrowseCategory == "低层回退" && rules.Warnings.Count == 1 && result.ExitCode == 2 &&
                    result.Warnings?.Single().Contains(OrganizeRules.FileName, StringComparison.Ordinal) == true,
                    "可选非法规则未实际回退或缺少错误诊断：" + invalid[..Math.Min(invalid.Length, 100)]);
                MustReject(() => OrganizeRules.Load(portable, project.Root, Path.Combine(project.Root, OrganizeRules.FileName)));
            }
            File.Delete(Path.Combine(project.Root, OrganizeRules.FileName));
            MustReject(() => OrganizeRules.Load(portable, project.Root, Path.Combine(project.Root, OrganizeRules.FileName)));
        });

        test("TASK-030 拒绝经重解析点通向项目外的整理目录或分组", () =>
        {
            var project = Project(root, "reparse");
            string portable = Portable(project);
            string outside = Path.Combine(Path.GetDirectoryName(project.Root)!, "external-junction-target");
            string link = Path.Combine(project.Root, ProjectOrganizer.Folder, "custom", "linked");
            Directory.CreateDirectory(outside);
            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            CreateDirectoryLink(link, outside);
            try
            {
                Rules(project.Root, """
                    {"schemaVersion":1,"categoryFolders":{"CG":"custom"},
                    "classificationRules":[{"id":"reparse","targetCategory":"CG","targetGroup":"linked/subfolder"}]}
                    """);
                var rules = OrganizeRules.Load(portable, project.Root);
                Require(rules.Warnings.Single().Contains("重解析点", StringComparison.Ordinal) && !rules.HasAssetRouting,
                    "组合目录和分组通过了重解析点检查。");
                MustReject(() => OrganizeRules.Load(portable, project.Root, Path.Combine(project.Root, OrganizeRules.FileName)));
                Require(!Directory.EnumerateFileSystemEntries(outside).Any(), "目标目录发生了写入。");
            }
            finally { Directory.Delete(link); }
        });

        test("TASK-030 覆盖规则保留内置明确分类、Meta 证据和完整动态模型", () =>
        {
            var project = Project(root, "protected");
            var generic = Asset(project, "generic.png");
            var known = Asset(project, "known.png", "背景");
            var forced = Asset(project, "force.png", "背景");
            var meta = Asset(project, "meta.png");
            meta.Meta = new(MetaAssets.Image, "已核验", "source", "png", "Meta 检查");
            var model = Asset(project, "actors/rig.moc3", "其他资源", "other");
            byte[] moc = new byte[128];
            "MOC3"u8.CopyTo(moc);
            moc[4] = 3;
            File.WriteAllBytes(model.RawPath, moc);
            model.DecodedSize = moc.Length;
            model.Sha256 = SafeFiles.HashFile(model.RawPath);
            var atlas = Asset(project, "actors/textures/atlas.png");
            byte[] png = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [1, 2, 3, 255] });
            File.WriteAllBytes(atlas.RawPath, png);
            atlas.DecodedSize = png.Length;
            atlas.Sha256 = SafeFiles.HashFile(atlas.RawPath);
            var modelFile = Asset(project, "actors/main.model3.json", "其他资源", "other");
            File.WriteAllText(modelFile.RawPath, """
                {"Version":3,"FileReferences":{"Moc":"rig.moc3","Textures":["textures/atlas.png"]}}
                """);
            modelFile.DecodedSize = new FileInfo(modelFile.RawPath).Length;
            modelFile.Sha256 = SafeFiles.HashFile(modelFile.RawPath);
            Rules(project.Root, """
                {"schemaVersion":1,"classificationRules":[{"id":"force","priority":1,"fileNameGlobs":["force.png","meta.png","*.moc3","atlas.png","*.model3.json"],
                "targetCategory":"用户分类","overrideBuiltin":true},{"id":"fallback","targetCategory":"用户待核"}]}
                """);
            var report = ProjectOrganizer.Run(project, allowExternalMediaTools: false);
            Require(generic.BrowseCategory == "用户待核" && known.BrowseCategory == "背景" && forced.BrowseCategory == "用户分类",
                "缺省与 overrideBuiltin 的边界错误。");
            Require(meta.BrowseCategory == MetaAssets.Image && meta.CategoryEvidence.StartsWith("Meta 检查", StringComparison.Ordinal),
                "声明式规则覆盖了已核验的 Meta 证据。");
            Require(atlas.BrowseCategory == DynamicPortraitModels.Category && model.BrowseCategory == DynamicPortraitModels.Category &&
                modelFile.BrowseCategory == DynamicPortraitModels.Category && modelFile.BrowseGroup.Length > 0 && report.Issues.Count == 0 &&
                File.Exists(Organized(project, DynamicPortraitModels.Category, modelFile.BrowseGroup, "textures", "atlas.png")),
                "完整动态模型的成员分类或成套相对路径被覆盖。");
        });

        test("TASK-030 外部资产分类须来自有效资源且声明式规则在其后生效", () =>
        {
            var project = Project(root, "external");
            var accepted = Asset(project, "accepted.png");
            var overridden = Asset(project, "overridden.png");
            var invalid = Asset(project, "invalid.png");
            var fakeMeta = Asset(project, "fake.png");
            accepted.ExternalClassification = new("外部分组", "来源/层级", "人工用途核对");
            overridden.ExternalClassification = new("外部分类", null, "提示");
            invalid.ExternalClassification = new("不可采纳", null, "缺失资产");
            fakeMeta.ExternalClassification = new(MetaAssets.Image, null, "伪证");
            File.Delete(invalid.RawPath);
            Rules(project.Root, """
                {"schemaVersion":1,"classificationRules":[{"id":"after-external","fileNameGlobs":["overridden.png"],"targetCategory":"最终分类"}]}
                """);
            ResourceGroups.Apply(project);
            Require(accepted.BrowseCategory == "外部分组" && accepted.BrowseGroup == "来源/层级" &&
                accepted.CategoryEvidence == "[外部共解] 人工用途核对" && overridden.BrowseCategory == "最终分类" &&
                invalid.BrowseCategory == "其他图像" && fakeMeta.BrowseCategory == "其他图像", "外部分类未经验证或覆盖了规则的最终顺序。");
        });

        test("TASK-030 自定义发布目录切回默认时只归档经核验的整理副本", () =>
        {
            var project = Project(root, "publication");
            var keep = Asset(project, "images/changed.png");
            var retire = Asset(project, "images/retire.png");
            Rules(project.Root, """
                {"schemaVersion":1,"categoryFolders":{"其他图像":"浏览/图片"}}
                """);
            var first = ProjectOrganizer.Run(project);
            string oldKeep = Organized(project, "浏览", "图片", "changed.png");
            string oldRetire = Organized(project, "浏览", "图片", "retire.png");
            Require(first.Issues.Count == 0 && File.Exists(oldKeep) && File.Exists(oldRetire), "自定义分类目录未发布。");
            File.WriteAllText(oldKeep, "用户修改");
            string manual = Organized(project, "浏览", "图片", "manual.txt");
            File.WriteAllText(manual, "用户新增");
            project.Assets.Remove(retire);
            File.Delete(Path.Combine(project.Root, OrganizeRules.FileName));
            var report = ProjectOrganizer.Run(project);
            Require(File.Exists(Organized(project, "其他图像", "changed.png")) && !File.Exists(oldRetire) &&
                File.ReadAllText(oldKeep) == "用户修改" && File.ReadAllText(manual) == "用户新增" &&
                File.ReadAllText(keep.RawPath) == "images/changed.png" && File.Exists(retire.RawPath) &&
                report.Issues.Any(issue => issue.Contains("changed.png", StringComparison.Ordinal)),
                "规则撤销误删用户内容或遗漏上轮生成的旧文件。");
        });

        test("TASK-030 文案视图开关移除旧生成文件并保护编辑内容和原始索引", () =>
        {
            var project = Project(root, "text-views");
            project.Lines.Add(new()
            {
                Id = "first", Original = "原台词", Translation = "译文", Speaker = "甲", SourceScript = "story/main.ks", SourceLine = 1,
                PatchReadings = [new("译文", "甲", "translated.ks", "", 1, "脚本映射")]
            });
            string paired = Organized(project, "汉化版文本", "逐句对照.txt");
            string script = Organized(project, "文案", "main.txt");
            string story = Organized(project, "文案", "按脚本顺序", "全文.txt");
            string speaker = Organized(project, "文案", "按说话人", "甲.txt");
            string index = Organized(project, "文案", "文案与配音.jsonl");
            var first = ProjectOrganizer.Run(project);
            Require(first.Dialogue == 1 && new[] { paired, script, story, speaker, index }.All(File.Exists) &&
                !File.Exists(Path.Combine(project.Root, OrganizeRules.FileName)), "缺省整理发生退化或写入了默认规则。");
            File.WriteAllText(speaker, "用户编辑");
            Rules(project.Root, """
                {"schemaVersion":1,"textViews":{"byScript":false,"storyFullText":false,"bySpeaker":false,"translationViews":false}}
                """);
            var disabled = ProjectOrganizer.Run(project);
            Require(disabled.Dialogue == 1 && new[] { paired, script, story }.All(path => !File.Exists(path)) &&
                File.ReadAllText(speaker) == "用户编辑" && File.ReadAllText(index).Contains("原台词", StringComparison.Ordinal) &&
                disabled.Issues.Any(issue => issue.Contains("甲.txt", StringComparison.Ordinal)),
                "视图开关影响了原始台词、漏清旧视图或覆盖用户编辑。");
        });

        test("TASK-030 整理中断后的副本日志清理不影响回滚的项目原始索引", () =>
        {
            var project = Project(root, "interrupted-copy");
            var asset = Asset(project, "restored.png");
            var initial = ProjectOrganizer.Run(project);
            Require(initial.Issues.Count == 0 && initial.Assets == 1, "初始整理未成功。");
            string projectHash = SafeFiles.HashFile(project.ProjectFile);
            string index = Path.Combine(project.Root, "分类索引.json");
            string indexHash = SafeFiles.HashFile(index);
            string assets = Path.Combine(project.Root, "assets.jsonl");
            File.WriteAllText(assets, "保留恢复前的精确索引字节");
            string assetHash = SafeFiles.HashFile(assets);

            string old = Organized(project, "中断分类", "old.png");
            string edited = Organized(project, "中断分类", "edited.png");
            Directory.CreateDirectory(Path.GetDirectoryName(old)!);
            File.WriteAllText(old, "已发布后中断");
            File.WriteAllText(edited, "中断前版本");
            string digest = SafeFiles.HashFile(old);
            string pending = Organized(project, ".generated.assets.pending.jsonl");
            File.WriteAllText(pending, JsonSerializer.Serialize(new { output = Path.Combine("中断分类", "old.png"), sha256 = digest }, DataJson.LineOptions) + "\n" +
                JsonSerializer.Serialize(new { output = Path.Combine("中断分类", "edited.png"), sha256 = SafeFiles.HashFile(edited) }, DataJson.LineOptions) + "\n{");
            File.WriteAllText(edited, "中断后用户修改");
            asset.Category = "回滚重建浏览分类";
            var report = ProjectOrganizer.Run(project, allowExternalMediaTools: false, preserveCanonicalIndexes: true);
            Require(!File.Exists(old) && !File.Exists(pending) && File.ReadAllText(edited) == "中断后用户修改" &&
                File.Exists(Path.Combine(project.Root, "诊断", "整理历史", digest, "中断分类", "old.png")) &&
                report.Issues.Any(issue => issue.Contains("edited.png", StringComparison.Ordinal)) &&
                SafeFiles.HashFile(project.ProjectFile) == projectHash && SafeFiles.HashFile(index) == indexHash &&
                SafeFiles.HashFile(assets) == assetHash, "副本恢复漏清文件、覆盖用户编辑或修改了回滚的规范索引。");
        });
    }

    private static ProjectSession Project(string root, string name)
    {
        string folder = Path.Combine(root, "task030-rules", name);
        Directory.CreateDirectory(folder);
        return new() { Root = folder, Document = new() { Engine = "独立测试引擎" } };
    }

    private static AssetRecord Asset(ProjectSession project, string name, string category = "其他图像", string kind = "image")
    {
        string raw = SafeFiles.Child(project.Root, "资源/" + name.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(raw)!);
        File.WriteAllText(raw, name);
        var asset = new AssetRecord { Id = name, Name = name, OriginalName = name, Kind = kind, Category = category,
            RawPath = raw, Sha256 = SafeFiles.HashFile(raw), DecodedSize = new FileInfo(raw).Length, Width = 720, Height = 480 };
        project.Assets.Add(asset);
        return asset;
    }

    private static string Portable(ProjectSession project)
    {
        string path = Path.Combine(project.Root, "empty-portable");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void Rules(string folder, string json)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, OrganizeRules.FileName), json);
    }

    private static string Organized(ProjectSession project, params string[] path) =>
        Path.Combine([project.Root, ProjectOrganizer.Folder, .. path]);

    private static void MustReject(Action load)
    {
        try { load(); }
        catch (ArgumentException) { return; }
        throw new InvalidDataException("非法显式规则被接受。");
    }

    private static void CreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
        string script = $"$ErrorActionPreference = 'Stop'\nNew-Item -ItemType Junction -Path {Quote(link)} -Target {Quote(target)} | Out-Null";
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            CreateNoWindow = true,
            UseShellExecute = false,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) }
        }) ?? throw new InvalidOperationException("无法启动目录联接测试。");
        Require(process.WaitForExit(10000) && process.ExitCode == 0 && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0,
            "无法生成用于验证的目录联接。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}

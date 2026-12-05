using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class Task026DynamicPortraitTests
{
    private const string Category = "动态立绘模型";
    private static readonly byte[] Atlas = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [32, 64, 192, 255] });

    internal static void Run(string root, Action<string, Action> test)
    {
        test("Cubism 3/4/5 按清单导出完整模型和关联文件并保存分类证据", () =>
        {
            var project = Project(root, "cubism-modern", "Ren'Py");
            const string package = "models.rpa";
            var manifest = Packed(project, package, "actors/harbor/harbor.model3.json", """
                {"Version":3,"FileReferences":{
                    "Moc":"data/rig.moc3","Textures":["textures/Texture_00.png"],
                    "Expressions":[{"Name":"smile","File":"expressions/smile.exp3.json"}],
                    "Motions":{"Idle":[{"File":"motions/breathe.motion3.json","Sound":"audio/cue.wav","FadeInTime":0.5,"MotionSync":"Default"}]},
                    "Physics":"config/settings.physics3.json","Pose":"config/settings.pose3.json",
                    "DisplayInfo":"config/settings.cdi3.json","UserData":"config/settings.userdata3.json",
                    "MotionSync":"config/settings.motionsync3.json"},
                 "Groups":[{"Target":"Parameter","Name":"EyeBlink","Ids":["ParamEyeLOpen"]}],
                 "HitAreas":[{"Id":"Head","Name":"Head"}],"Layout":{"CenterX":0.0}}
                """u8.ToArray());
            var files = new Dictionary<string, AssetRecord>
            {
                ["harbor.model3.json"] = manifest,
                ["data/rig.moc3"] = Packed(project, package, "actors/harbor/data/rig.moc3", Moc3(5)),
                // The manifest spelling must survive a case-insensitive source match.
                ["textures/Texture_00.png"] = Packed(project, package, "actors/harbor/textures/texture_00.png", Atlas),
                ["expressions/smile.exp3.json"] = Packed(project, package, "actors/harbor/expressions/smile.exp3.json", "{}"u8.ToArray()),
                ["motions/breathe.motion3.json"] = Packed(project, package, "actors/harbor/motions/breathe.motion3.json", "{}"u8.ToArray()),
                ["audio/cue.wav"] = Packed(project, package, "actors/harbor/audio/cue.wav", Wave()),
            };
            foreach (string name in new[] { "physics3", "pose3", "cdi3", "userdata3", "motionsync3" })
            {
                string path = $"config/settings.{name}.json";
                files[path] = Packed(project, package, "actors/harbor/" + path, "{}"u8.ToArray());
            }
            var unrelated = Packed(project, package, "actors/harbor/unused/texture_00.png", Atlas);
            var otherPackage = Packed(project, "patch.rpa", "actors/harbor/textures/texture_00.png", Atlas);

            var first = ProjectOrganizer.Run(project);
            Check(first.Issues.Count == 0 && first.Categories.GetValueOrDefault(Category) == files.Count,
                "Cubism 清单与 10 个明确引用未按一个模型归组");
            foreach (var (path, asset) in files)
            {
                Check(asset.BrowseCategory == Category && asset.BrowseGroup == "harbor" && asset.CategoryEvidence.Length > 0,
                    "缺少可追溯分类证据 " + path);
                Check(File.ReadAllBytes(Output(project, "harbor", path)).SequenceEqual(File.ReadAllBytes(asset.RawPath)),
                    "未按清单原样导出 " + path);
            }
            Check(unrelated.BrowseCategory != Category && otherPackage.BrowseCategory != Category, "同名未引用纹理被误归组");
            Check(Directory.EnumerateFiles(Output(project, "harbor", "textures"), "*.png").Single().EndsWith("Texture_00.png", StringComparison.Ordinal),
                "导出文件名大小写未保留清单拼写");
            CheckSummary(project, manifest, "Live2D Cubism 5.0", 5, textures: 1, motions: 1, expressions: 1, files.Count);
            var reopened = ProjectRepository.OpenForBrowse(project.Root);
            ResourceGroups.Apply(reopened);
            Check(reopened.Assets.Single(a => a.Id == manifest.Id).BrowseCategory == Category, "重开项目丢失动态模型分类");
        });

        test("Cubism 2 的 model.json 保留旧版动作表情与模型引用", () =>
        {
            var project = Project(root, "cubism-legacy", "Kirikiri / XP3");
            const string package = "data.xp3";
            var manifest = Packed(project, package, "11_stand/legacy/model.json", """
                {"version":"Sample 1.0.0","model":"rig.moc","textures":["atlas/texture.png"],
                 "expressions":[{"name":"smile","file":"face/smile.exp.json"}],
                 "motions":{"tap":[{"file":"motions/nod.mtn","fade_in":200,"fade_out":150}]},
                 "physics":"phys/rig.physics.json","pose":"pose/rig.pose.json"}
                """u8.ToArray());
            var members = new Dictionary<string, byte[]>
            {
                ["rig.moc"] = Moc2(), ["atlas/texture.png"] = Atlas, ["face/smile.exp.json"] = "{}"u8.ToArray(),
                ["motions/nod.mtn"] = "# Live2D Animator Motion Data"u8.ToArray(),
                ["phys/rig.physics.json"] = "{}"u8.ToArray(), ["pose/rig.pose.json"] = "{}"u8.ToArray(),
            };
            foreach (var (relative, bytes) in members)
                Packed(project, package, "11_stand/legacy/" + relative, bytes);

            var result = ProjectOrganizer.Run(project);
            Check(result.Categories.GetValueOrDefault(Category) == 7 && result.Issues.Count == 0, "Cubism 2 资源未组成完整模型");
            Check(File.Exists(Output(project, "rig", "model.json")), "旧版清单路径改变");
            foreach (var (relative, bytes) in members)
                Check(File.ReadAllBytes(Output(project, "rig", relative)).SequenceEqual(bytes), "旧版引用路径或原件改变 " + relative);
            CheckSummary(project, manifest, "Live2D Cubism 2", 2, textures: 1, motions: 1, expressions: 1, files: 7);
        });

        test("Cubism 孤立模型校验二进制头部、版本和截断边界", () =>
        {
            var project = Project(root, "cubism-orphans");
            var old = Packed(project, "base.xp3", "valid-legacy.moc", Moc2());
            var newer = Packed(project, "base.xp3", "valid53.moc3", Moc3(6));
            var bad = new[]
            {
                Packed(project, "base.xp3", "invalid.moc", "moc file contents pretending to be a model"u8.ToArray()),
                Packed(project, "base.xp3", "unknown.moc3", Moc3(255)),
                Packed(project, "base.xp3", "truncated.moc3", "MOC3\u0001"u8.ToArray()),
                Packed(project, "base.xp3", "bad-endian.moc3", Moc3(3, 2)),
            };

            var result = ProjectOrganizer.Run(project);
            Check(result.Categories.GetValueOrDefault(Category) == 2 && bad.All(a => a.BrowseCategory != Category),
                "孤立模型未严格核验版本以及长度");
            Check(File.Exists(Output(project, "valid-legacy", "valid-legacy.moc")) && File.Exists(Output(project, "valid53", "valid53.moc3")),
                "合法孤立模型未整理");
            CheckSummary(project, old, "Live2D Cubism 2", 2, 0, 0, 0, 1);
            CheckSummary(project, newer, "Live2D Cubism 5.3", 6, 0, 0, 0, 1);
        });

        test("Cubism 不借用跨封包或大小写冲突的引用，拒绝越界与损坏模型清单", () =>
        {
            var project = Project(root, "cubism-rejected");
            var manifests = new List<AssetRecord>();
            var textures = new List<AssetRecord>();
            int index = 0;
            void Model(string? json, bool ownTexture = true, bool caseCollision = false, bool validHeader = true, byte[]? texture = null)
            {
                string path = "pair" + index++ + "/";
                manifests.Add(Packed(project, "models.pak", path + "bad.model3.json", Encoding.UTF8.GetBytes(json ?? Basic("rig.moc3", "tex/atlas.png"))));
                Packed(project, "models.pak", path + "rig.moc3", Moc3(validHeader ? (byte)3 : (byte)0));
                textures.Add(Packed(project, ownTexture ? "models.pak" : "unrelated.pak", path + "tex/atlas.png", texture ?? Atlas));
                if (caseCollision) textures.Add(Packed(project, "models.pak", path + "tex/ATLAS.PNG", Atlas));
            }
            Model(null, ownTexture: false);
            Model(null, caseCollision: true);
            Model(null, validHeader: false);
            Model(null, texture: "not a texture"u8.ToArray());
            byte[] badHeader = Atlas.ToArray();
            badHeader[32] ^= 1;
            Model(null, texture: badHeader);
            Model(Basic("rig.moc3", "../tex/atlas.png"));
            Model(Basic("rig.moc3", "C:/tex/atlas.png"));
            Model(Basic("rig.moc3", "https://example.test/atlas.png"));
            Model(Basic("rig.moc3", "tex/atlas.png") + "{");
            Model(Basic("rig.moc3", "tex/\\uD800/atlas.png"));
            Model(Basic("rig.moc3", "tex/atlas.png").Replace("\"Version\":3", "\"Version\":3,\"Version\":3"));
            Model(Basic("rig.moc3", "tex/atlas.png").Replace("\"Moc\":", "\"Physics\":\"missing.physics3.json\",\"Moc\":"));
            Model(Basic("rig.moc3", "tex/atlas.png")[..^1] + ",\"Groups\":[{\"Target\":\"Parameter\",\"Ids\":[1]}]}");
            Model(Basic("rig.moc3", "tex/atlas.png") + new string(' ', 2 * 1024 * 1024));

            ProjectOrganizer.Run(project);
            Check(manifests.Concat(textures).All(a => a.BrowseCategory != Category), "残缺或冲突的模型清单带入纹理或其他引用");
        });

        test("Cubism 同名模型按封包分别整理，共享的图集在每套中都有副本", () =>
        {
            var project = Project(root, "cubism-shared");
            CubismPair(project, "later.xp3", "one/", "actor", "rig.moc3", "atlas.png", version: 3);
            var variant = Packed(project, "later.xp3", "one/variant.model3.json", Encoding.UTF8.GetBytes(Basic("variant.moc3", "atlas.png")));
            Packed(project, "later.xp3", "one/variant.moc3", Moc3(4));
            var first = ProjectOrganizer.Run(project);
            Check(first.Issues.Count == 0 && first.Categories.GetValueOrDefault(Category) == 6 &&
                File.Exists(Output(project, "actor", "atlas.png")) && File.Exists(Output(project, "variant", "atlas.png")),
                "共享图集未复制到每个模型目录");

            var other = CubismPair(project, "earlier.xp3", "two/", "actor", "rig.moc3", "atlas.png", version: 5);
            var after = ProjectOrganizer.Run(project);
            Check(after.Issues.Count == 0 && other.BrowseGroup.Length > 0 && other.BrowseGroup != "actor" &&
                File.ReadAllBytes(Output(project, "actor", "rig.moc3"))[4] == 3 &&
                File.ReadAllBytes(Output(project, other.BrowseGroup, "rig.moc3"))[4] == 5,
                "增补跨封包的同名模型改变了既有路径或串用了字节");

            string previous = Output(project, "variant", "variant.model3.json");
            File.WriteAllText(variant.RawPath, "{broken");
            var reloaded = ProjectRepository.Open(project.Root);
            ProjectOrganizer.Run(reloaded);
            Check(reloaded.Assets.Single(a => a.Id == variant.Id).BrowseCategory != Category && !File.Exists(previous) &&
                !File.Exists(Output(project, "variant", "atlas.png")) && File.Exists(Output(project, "actor", "atlas.png")),
                "清单损坏后旧分类或多余图集副本仍留在有效模型组");
        });

        test("散装 Cubism 模型由扫描、提取和重新打开的普通入口识别", () =>
        {
            string source = Path.Combine(root, "cubism-loose-source");
            Write(source, "portraits/set/loose.model3.json", Encoding.UTF8.GetBytes(Basic("rig/main.moc3", "atlas/main.png")));
            Write(source, "portraits/set/rig/main.moc3", Moc3(2));
            Write(source, "portraits/set/atlas/main.png", Atlas);

            var scan = new GameScanner().Scan(source);
            var game = scan.Candidates.FirstOrDefault(candidate => candidate.CanStart) ?? scan.TrialFolder;
            Check(game != null, "散装模型文件夹没有正常提取入口");
            string destination = Path.Combine(root, "cubism-loose-output");
            new ExtractionService().Extract(game!, destination);
            var reopened = ProjectRepository.OpenForBrowse(destination);
            ResourceGroups.Apply(reopened);
            Check(reopened.Assets.Count(a => a.BrowseCategory == Category) == 3, "散装清单和引用未在提取时形成持久化模型索引");
            ProjectOrganizer.Run(reopened);
            Check(File.Exists(Output(reopened, "loose", "atlas/main.png")) && File.Exists(Output(reopened, "loose", "rig/main.moc3")),
                "散装项目整理时丢失清单相对路径");
        });

        test("Unity TextAsset 的 .bytes 后缀按已登记虚拟路径解析", () =>
        {
            var project = Project(root, "cubism-unity", "Unity");
            var manifest = UnityAsset("harbor.model3.json.bytes", 49, Encoding.UTF8.GetBytes(Basic("./bin/harbor.moc3", "atlas.png")));
            var moc = UnityAsset("bin/harbor.moc3.bytes", 49, Moc3(1));
            var atlas = UnityAsset("atlas.png", 28, Atlas);

            var result = ProjectOrganizer.Run(project);
            Check(result.Issues.Count == 0 && result.Categories.GetValueOrDefault(Category) == 3, "Unity 模型未解析已登记虚拟路径");
            Check(File.ReadAllBytes(Output(project, "harbor", "harbor.model3.json")).SequenceEqual(File.ReadAllBytes(manifest.RawPath)) &&
                File.ReadAllBytes(Output(project, "harbor", "bin/harbor.moc3")).SequenceEqual(File.ReadAllBytes(moc.RawPath)) &&
                File.ReadAllBytes(Output(project, "harbor", "atlas.png")).SequenceEqual(File.ReadAllBytes(atlas.RawPath)),
                "TextAsset 导出未保留清单原件或资源路径");

            AssetRecord UnityAsset(string virtualPath, int type, byte[] bytes)
            {
                var asset = Packed(project, "models.unity3d", "opaque/" + Path.GetFileName(virtualPath), bytes);
                asset.UnityClassId = type;
                asset.UnityVirtualPath = "assets/game/portrait/" + virtualPath;
                asset.UnityPathSource = "AssetBundle (142)";
                return asset;
            }
        });

        test("整理保护用户修改并在关联文件冲突时推迟发布主清单", () =>
        {
            var project = Project(root, "cubism-edits");
            CubismPair(project, "models.rpa", "", "actor", "rig.moc3", "atlas.png", version: 3);
            ProjectOrganizer.Run(project);
            string atlas = Output(project, "actor", "atlas.png");
            string manifest = Output(project, "actor", "actor.model3.json");
            File.WriteAllText(atlas, "用户保留的编辑");

            var blocked = ProjectOrganizer.Run(project);
            Check(File.ReadAllText(atlas) == "用户保留的编辑" && !File.Exists(manifest) && blocked.Issues.Count == 2,
                "已有修改未保留，或冲突时仍发布了不完整的模型");
            File.Move(atlas, Path.Combine(project.Root, "用户保留的编辑.png"));
            var repaired = ProjectOrganizer.Run(project);
            Check(repaired.Issues.Count == 0 && File.Exists(manifest) && File.ReadAllBytes(atlas).SequenceEqual(Atlas),
                "移开编辑后重复整理未恢复完整模型");
        });

        test("同一图集的既有 Meta 证据与明确模型引用分别保留", () =>
        {
            var project = Project(root, "cubism-meta");
            CubismPair(project, "models.pak", "", "actor", "rig.moc3", "atlas.png", version: 3);
            var atlas = project.Assets.Single(asset => asset.Name == "atlas.png");
            atlas.Meta = new("Meta图像", "已核对场景", "models.pak/atlas.png", "PNG", "既有场景证据");

            var report = ProjectOrganizer.Run(project);
            string existingCategory = Path.Combine(project.Root, ProjectOrganizer.Folder, "Meta图像", "已核对场景", "atlas.png");
            Check(report.Issues.Count == 0 && atlas.BrowseCategory == "Meta图像" && File.Exists(existingCategory) &&
                File.ReadAllBytes(Output(project, "actor", "atlas.png")).SequenceEqual(File.ReadAllBytes(existingCategory)),
                "明确引用的图集未同时保存模型路径和既有 Meta 分类");
        });
    }

    private static ProjectSession Project(string root, string name, string engine = "Catalog")
    {
        string folder = Path.Combine(root, name);
        var project = new ProjectSession { Root = folder, Document = new() { Engine = engine } };
        DataJson.Save(project.ProjectFile, project.Document);
        return project;
    }

    private static AssetRecord Packed(ProjectSession project, string package, string member, byte[] bytes)
    {
        int index = project.Assets.Count;
        string raw = Write(project.Root, "资源/fixture/" + index, bytes);
        var (kind, category) = AssetKinds.Classify(member, package);
        var asset = new AssetRecord
        {
            Id = package + "/" + index, Package = package, Name = Path.GetFileName(member), OriginalName = member,
            ArchiveIndex = index, Kind = kind, Category = category, RawPath = raw, DecodedSize = bytes.Length,
            StoredSize = bytes.Length, Sha256 = SafeFiles.HashFile(raw)
        };
        if (kind == "image") asset.PreviewPath = raw;
        project.Assets.Add(asset);
        return asset;
    }

    private static AssetRecord CubismPair(ProjectSession project, string package, string prefix, string name, string moc, string texture, byte version)
    {
        var manifest = Packed(project, package, prefix + name + ".model3.json", Encoding.UTF8.GetBytes(Basic(moc, texture)));
        Packed(project, package, prefix + moc, Moc3(version));
        Packed(project, package, prefix + texture, Atlas);
        return manifest;
    }

    private static string Basic(string moc, string relativeTexture) =>
        "{\"Version\":3,\"FileReferences\":{\"Moc\":\"" + moc + "\",\"Textures\":[\"" + relativeTexture + "\"]}}";

    private static string Write(string root, string relative, byte[] bytes)
    {
        string path = SafeFiles.Child(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string Output(ProjectSession project, string group, string relative) =>
        SafeFiles.Child(Path.Combine(project.Root, ProjectOrganizer.Folder, Category, group), relative);

    private static void CheckSummary(ProjectSession project, AssetRecord primary, string format, int version,
        int textures, int motions, int expressions, int files)
    {
        foreach (var row in DataJson.ReadLines<JsonElement>(Path.Combine(project.Root, "assets.jsonl")))
        {
            if (row.GetProperty("id").GetString() != primary.Id) continue;
            Check(row.TryGetProperty("dynamicPortraits", out var memberships), "主清单缺少持久化动态模型证据");
            var summary = memberships[0].GetProperty("summary");
            Check(summary.GetProperty("format").GetString() == format && summary.GetProperty("version").GetInt32() == version &&
                summary.GetProperty("textureCount").GetInt32() == textures && summary.GetProperty("motionCount").GetInt32() == motions &&
                summary.GetProperty("expressionCount").GetInt32() == expressions && summary.GetProperty("files").GetArrayLength() == files,
                "模型摘要版本或明确关联的数量有误");
            return;
        }
        throw new Exception("索引缺少动态模型主资源");
    }

    private static byte[] Moc3(byte version, byte byteOrder = 0)
    {
        var bytes = new byte[256];
        "MOC3"u8.CopyTo(bytes);
        bytes[4] = version;
        bytes[5] = byteOrder;
        return bytes;
    }

    private static byte[] Moc2()
    {
        var bytes = new byte[128];
        "moc\x0b"u8.CopyTo(bytes);
        return bytes;
    }

    private static byte[] Wave() =>
        Convert.FromHexString("524946462600000057415645666D74201000000001000100401F0000803E00000200100064617461020000000000");

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}

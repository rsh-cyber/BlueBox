using System.Buffers.Binary;
using System.IO;
using System.Text;
using BlueBox.Core;

internal static class BurikoVisualEvidenceTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("BGI 系统图像辅助函数核验资源字面量与封包", () =>
        {
            var project = Create(root, "BGI 系统图像辅助函数");
            var packed = UiLoader(dynamicName: false, nameLocal: 0x28, out int call);
            var script = AddProgram(project, packed, "ui-loader._bp");
            var panel = AddImage(project, "sysgrp.arc", "pane");
            var outside = AddImage(project, "another.arc", "pane");

            ProjectTextService.Run(project, buildVoiceIndex: false);
            var uses = project.Document.ScriptResourceUses ?? [];
            var use = uses.SingleOrDefault(u => u.AssetId == panel.Id);
            Require(use?.Category == "界面" && use.ScriptId == script.Id && use.ByteOffset == call &&
                use.Operation.Contains("90:10", StringComparison.Ordinal) && uses.All(u => u.AssetId != outside.Id),
                "直接调用辅助函数的字面量没有绑定到指定封包成员");
        });
        test("BGI 图像辅助函数拒绝动态名称与错误的参数槽", () =>
        {
            foreach (var (dynamicName, nameLocal) in new[] { (true, (byte)0x28), (false, (byte)0x24) })
            {
                var project = Create(root, $"BGI 系统图像辅助函数反例 {dynamicName}-{nameLocal}");
                AddProgram(project, UiLoader(dynamicName, nameLocal, out _), "ui-loader._bp");
                AddImage(project, "sysgrp.arc", "pane");

                ProjectTextService.Run(project, buildVoiceIndex: false);
                Require((project.Document.ScriptResourceUses ?? []).Count == 0, "动态值或非名称参数槽产生了界面证据");
            }
        });
        test("BGI 系统程序仅压入代码地址时不采集死函数的图像", () =>
        {
            var project = Create(root, "BGI 系统图像未调用");
            var p = new Packed();
            p.Jump("not called"); p.Op(0x17);
            p.Label("not called");
            p.Number(5); p.Text("sysgrp.arc"); p.Text("pane"); p.Op(0x90, 0x10, 0x17);
            AddProgram(project, p.Finish(), "unreachable._bp");
            AddImage(project, "sysgrp.arc", "pane");
            ProjectTextService.Run(project, buildVoiceIndex: false);
            Require((project.Document.ScriptResourceUses ?? []).Count == 0, "仅出现在压栈操作数里的地址被视为已连接的函数");
        });
        test("BGI 原生背景及立绘图层核对分发处理器、显示图和槽位", () =>
        {
            var project = Create(root, "BGI 图层处理器");
            AddProgram(project, BurikoAudioEvidenceTests.BootProgram(), "ipl._bp", "system.arc");
            var bg = AddProgram(project, LayerProgram(0x241, wrongLayer: false), "back-layer._bp");
            var portrait = AddProgram(project, LayerProgram(0x2c6, wrongLayer: false), "front-layer._bp");
            AddDriver(project, ["back-layer._bp", "front-layer._bp"]);
            var backdrop = AddImage(project, "data02910.arc", "blank title");
            var matte = AddImage(project, "data02910.arc", "matte");
            var figure = AddImage(project, "data02910.arc", "actor");
            var invalid = AddImage(project, "data02910.arc", "slot outside");
            var outside = AddImage(project, "another.arc", "blank title");
            var scene = new Scenario();
            scene.Marker(); scene.Word(0, 1, 0, 500, 0, 0); scene.String("matte"); scene.String("blank title");
            int backAt = scene.Word(0x241);
            scene.Marker(); scene.Word(0, 1, 0, 500); scene.String("actor"); scene.Word(0, 3);
            int figureAt = scene.Word(0x2c6);
            scene.Marker(); scene.Word(0, 1, 0, 500); scene.String("slot outside"); scene.Word(0, 32, 0x2c6);
            var script = scene.Save(project, "chapter");

            ProjectTextService.Run(project, buildVoiceIndex: false);
            var uses = project.Document.ScriptResourceUses ?? [];
            Require(uses.Any(u => u.AssetId == backdrop.Id && u.ScriptId == script.Id && u.ByteOffset == backAt &&
                u.Category == "背景" && u.SupportingScriptId == bg.Id), "背景显示图未取得原生图层证据");
            Require(uses.Any(u => u.AssetId == figure.Id && u.ScriptId == script.Id && u.ByteOffset == figureAt &&
                u.Category == "立绘" && u.SupportingScriptId == portrait.Id), "在范围内的立绘槽位没有证据");
            Require(uses.All(u => u.AssetId != matte.Id && u.AssetId != outside.Id &&
                (u.AssetId != invalid.Id || u.Category != "立绘")), "遮罩、非别名封包或越界槽位取得确定用途");
        });
        test("BGI 图层处理器的字面量无法替代分发和渲染链", () =>
        {
            var project = Create(root, "BGI 图层处理器反例");
            AddProgram(project, BurikoAudioEvidenceTests.BootProgram(), "ipl._bp", "system.arc");
            AddProgram(project, LayerProgram(0x240, wrongLayer: true), "back-layer._bp");
            AddDriver(project, ["back-layer._bp"]);
            var image = AddImage(project, "data02910.arc", "misleading");
            var scene = new Scenario();
            scene.Marker(); scene.Word(0, 1, 0, 500); scene.String("misleading"); scene.Word(0x240);
            scene.Save(project, "chapter");

            ProjectTextService.Run(project, buildVoiceIndex: false);
            Require((project.Document.ScriptResourceUses ?? []).Any(u => u.AssetId == image.Id && u.Category == "场景图像") &&
                (project.Document.ScriptResourceUses ?? []).All(u => u.AssetId != image.Id || u.Category != "背景"),
                "只有图层参数诊断的处理器直接提升成背景分类");
        });
        test("BGI 场景无条件跳过的背景指令保留待核对", () =>
        {
            var project = Create(root, "BGI 场景跳过背景");
            AddProgram(project, BurikoAudioEvidenceTests.BootProgram(), "ipl._bp", "system.arc");
            AddProgram(project, LayerProgram(0x240, wrongLayer: false), "back-layer._bp");
            AddDriver(project, ["back-layer._bp"]);
            var image = AddImage(project, "data02910.arc", "skipped");
            var scene = new Scenario();
            scene.Skip(() =>
            {
                scene.Marker(); scene.Word(0, 1, 0, 500); scene.String("skipped"); scene.Word(0x240);
            });
            scene.Save(project, "chapter");

            ProjectTextService.Run(project, buildVoiceIndex: false);
            Require((project.Document.ScriptResourceUses ?? []).All(u => u.AssetId != image.Id || u.Category != "背景"),
                "不可能执行的图层指令提供了背景证据");
        });
        test("BGI 鉴赏注册表分别绑定静态原图和界面缩略图", () =>
        {
            var project = Create(root, "BGI 鉴赏注册");
            var start = AddProgram(project, BurikoAudioEvidenceTests.BootProgram(), "ipl._bp", "system.arc");
            var registry = AddProgram(project, GalleryRegistry(), "register._bp");
            AddProgram(project, LayerProgram(0x240, wrongLayer: false), "back-layer._bp");
            AddGallerySceneLoader(project, loadBackground: true);
            var viewer = AddProgram(project, GalleryViewer("selected table"), "viewer._bp");
            var full = AddImage(project, "data02910.arc", "full art");
            var thumbnail = AddImage(project, "data02997.arc", "small image");
            var outside = AddImage(project, "other.arc", "full art");
            var scene = new Scenario();
            int imageAt = scene.WriteGalleryItem(0, "full art");
            int registerAt = scene.WriteGalleryRow(1, "small image");
            var layout = scene.Save(project, "selected table", "data01900.arc");

            ProjectTextService.Run(project, buildVoiceIndex: false);
            var uses = project.Document.ScriptResourceUses ?? [];
            Require(uses.Any(u => u.AssetId == full.Id && u.Category == "CG" && u.ScriptId == layout.Id &&
                u.ByteOffset == imageAt && u.SupportingScriptId == viewer.Id &&
                u.AdditionalSupportingScriptIds is { } supporting && supporting.Contains(registry.Id) &&
                supporting.Contains(start.Id)), "鉴赏原图没有按表项来源绑定");
            Require(uses.Any(u => u.AssetId == thumbnail.Id && u.Category == "界面" && u.ByteOffset == registerAt) &&
                uses.All(u => u.AssetId != outside.Id), "缩略图角色或归档范围错误");
            ResourceGroups.Apply(project);
            Require(full.BrowseCategory == "CG" && thumbnail.BrowseCategory == "界面", "鉴赏证据没有进入资源整理");

            var chapter = new Scenario();
            chapter.Marker(); chapter.Word(0, 1, 0, 500); chapter.String("full art"); chapter.Word(0x240);
            chapter.Save(project, "background chapter");
            ProjectTextService.Run(project, buildVoiceIndex: false);
            ResourceGroups.Apply(project);
            Require(full.BrowseCategory == "多用途图像" && full.CategoryEvidence.Contains("0x240", StringComparison.Ordinal) &&
                full.CategoryEvidence.Contains("0x139", StringComparison.Ordinal), "同一图像的鉴赏与背景图层证据未同时保留");

            File.WriteAllBytes(registry.RawPath, [0]);
            ResourceGroups.Apply(project);
            Require(full.BrowseCategory == "背景" && thumbnail.BrowseCategory != "界面", "鉴赏注册处理器失效后仍显示旧证据");
        });
        test("BGI 鉴赏表拒绝动态槽位、跳入表内和同名条目", () =>
        {
            foreach (string variant in new[] { "dynamic", "branch", "duplicate", "unreferenced", "registry-noop" })
            {
                var project = Create(root, "BGI 鉴赏注册反例 " + variant);
                AddProgram(project, BurikoAudioEvidenceTests.BootProgram(), "ipl._bp", "system.arc");
                AddProgram(project, GalleryRegistry(noOp: variant == "registry-noop"), "register._bp");
                AddGallerySceneLoader(project);
                AddProgram(project, GalleryViewer(variant == "unreferenced" ? "not this scene" : "selected table"), "viewer._bp");
                var art = AddImage(project, "data02910.arc", "full art");
                if (variant == "duplicate")
                    AddAsset(project, [1], "other.bin", "full art", "data02999.arc", "other", "保留");
                var scene = new Scenario();
                if (variant == "branch") scene.Word(1, 24, 0x18);
                scene.WriteGalleryItem(0, "full art", dynamicIndex: variant == "dynamic");
                scene.WriteGalleryRow(1, "small image");
                scene.Save(project, "selected table", "data01900.arc");

                ProjectTextService.Run(project, buildVoiceIndex: false);
                Require((project.Document.ScriptResourceUses ?? []).All(u => u.AssetId != art.Id || u.Category != "CG"),
                    "不能校验或存在歧义的鉴赏原图被提升为 CG");
            }
        });
    }

    private static ProjectSession Create(string root, string name)
    {
        string folder = Path.Combine(root, name);
        Directory.CreateDirectory(folder);
        return new() { Root = folder, Document = new() { Engine = BurikoArchive.Engine } };
    }

    private static AssetRecord AddProgram(ProjectSession project, byte[] bytes, string name, string package = "sysprg.arc") =>
        AddAsset(project, bytes, name + ".bin", name, package, "other", "DSC 已展开");

    private static AssetRecord AddImage(ProjectSession project, string package, string name) =>
        AddAsset(project, PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [1, 2, 3, 255] }, default),
            name + ".png", name, package, "image", "DSC 位图已转 PNG");

    private static AssetRecord AddAsset(ProjectSession project, byte[] bytes, string name, string original, string package, string kind, string state)
    {
        int index = project.Assets.Count(a => a.Package == package);
        string path = Path.Combine(project.Root, $"asset-{project.Assets.Count}{Path.GetExtension(name)}");
        File.WriteAllBytes(path, bytes);
        var asset = new AssetRecord
        {
            Id = $"{package}#{index}", Package = package, OriginalName = original, Name = name, Kind = kind, State = state,
            RawPath = path, Sha256 = SafeFiles.HashFile(path), ArchiveIndex = index,
        };
        project.Assets.Add(asset);
        var coverage = project.Document.PackageCoverage.SingleOrDefault(row => row.Source == package);
        if (coverage == null)
        {
            coverage = new() { Source = package, Format = BurikoArchive.Format, DirectoryReadable = true, Attempted = true };
            project.Document.PackageCoverage.Add(coverage);
        }
        coverage.DirectoryEntries++;
        coverage.Exported++;
        return asset;
    }

    private static byte[] UiLoader(bool dynamicName, byte nameLocal, out int call)
    {
        var p = new Packed();
        p.Op(0x01, 0x00, 0x04, 0x00, 3, 0x20);
        if (dynamicName) p.Op(0x04, 0x08, 0x00, 0x08, 0x02);
        else p.Text("pane");
        p.Op(0x00, 3);
        call = p.Jump("load", 0x16);
        p.Op(0x17);
        p.Label("load");
        p.Op(0x10, 0x00, 0x2C, 0x20, 0x11,
            0x04, 0x24, 0x00, 0x0A, 0x02,
            0x04, 0x28, 0x00, 0x0A, 0x02,
            0x04, 0x2C, 0x00, 0x0A, 0x02,
            0x01, 0xCF, 0x0E);
        p.Text("sysgrp.arc");
        p.Op(0x04, nameLocal, 0x00, 0x08, 0x02, 0x90, 0x10, 0x17);
        return p.Finish();
    }

    private static byte[] LayerProgram(int opcode, bool wrongLayer)
    {
        var p = new Packed();
        p.Register(opcode, "draw");
        p.Op(0x17);
        p.Label("draw");
        p.Op(0x10, 0x00, 0x20, 0x20, 0x11);
        if (opcode == 0x2c6)
        {
            p.Op(0x02, 0x74, 0x33, 1, 0, 0x08, 2, 0x16, 0x04, 0x20, 0, 0x0a, 2);
            p.Op(0x02, 0x78, 0x33, 1, 0, 0x08, 2, 0x16, 0x04, 0x1c, 0, 0x0a, 2);
            p.Load(0x20);
            p.Op(0x00, 0, 0x00, 32, 0x00, 1, 0x21);
            p.Text("バストショット番号");
            p.Op(0x02, 0x7c, 0x33, 1, 0, 0x08, 2, 0x16);
            p.Text("data02xxx.arc");
            p.Load(0x1c);
            p.Jump("art", 0x16);
            p.CopyBustShot(0x20);
            p.Load(0x20); p.Number(2); p.Load(0x1c);
            for (int slot = 3; slot < 21; slot++) p.Number(0);
            p.Jump("portrait renderer", 0x16);
            p.Op(0x17);
            p.Label("art");
            p.Op(0x10, 0, 12, 0x20, 0x11, 0x04, 8, 0, 0x0a, 2, 0x04, 12, 0, 0x0a, 2);
            p.Load(12); p.Load(8); p.Number(0x132FC); p.Op(0x08, 2, 0x16, 0x17);
            p.Label("portrait renderer");
            p.Op(0x10, 0, 96, 0x20, 0x11);
            for (byte local = 16; local <= 96; local += 4) p.Op(0x04, local, 0, 0x0a, 2);
            p.CopyBustShot(96);
            p.Op(0x17);
        }
        else
        {
            p.Op(0x02, 0x78, 0x33, 1, 0, 0x08, 2, 0x16, 0x04, 0x0c, 0, 0x0a, 2);
            p.Load(0x0c);
            p.Text("背景のビットマップ名");
            p.Op(0x02, 0x80, 0x33, 1, 0, 0x08, 2, 0x16);
            p.Jump("reject", 0x15, 1);
            p.Text("data02xxx.arc");
            p.Load(0x0c);
            p.Op(0x02, 0x3C, 0x33, 1, 0, 0x08, 2, 0x16);
            p.Jump("reject", 0x15, 1);
            p.Load(0x0c);
            p.Op(0x00, 0, 0x00, 0, 0x00, 0, 0x00, 1);
            p.Jump("background", 0x16);
            p.Op(0x17);
            p.Label("reject"); p.Op(0x17);
            p.Label("background");
            p.Op(0x10, 0x00, 0x30, 0x20, 0x11);
            for (byte local = 0x20; local <= 0x30; local += 4) p.Op(0x04, local, 0, 0x0a, 2);
            p.Number(0xECF); p.Text("data02xxx.arc");
            p.Load(0x30);
            p.Number(0x133AC); p.Op(0x08, 2, 0x16); p.Number(0xECF); p.Number(1); p.Op(0x90, 0x17);
            p.Op(0x90, wrongLayer ? (byte)0x50 : (byte)0x43, 0x17);
        }
        return p.Finish();
    }

    private const int GalleryWork = 0x4008c;

    private static void AddGallerySceneLoader(ProjectSession project, bool loadBackground = false)
    {
        AddDriver(project, loadBackground ? ["register._bp", "back-layer._bp"] : ["register._bp"], loadScenes: true);
        var loader = new Packed();
        loader.Text("data01xxx.arc"); loader.Op(0x04, 4, 0, 0x80, 0x30);
        loader.Op(0x04, 8, 0, 0x0a, 2, 0x04, 12, 0); loader.Load(8); loader.Op(0x09, 2);
        loader.Text("BurikoCompiledScriptVer1.00"); loader.Op(0x68, 0x17);
        AddProgram(project, loader.Finish(), "loader._bp");
    }

    private static void AddDriver(ProjectSession project, string[] modules, bool loadScenes = false)
    {
        var p = new Packed();
        p.Op(0x04, 4, 0); p.Number(0); p.Op(0x09, 2);
        p.Label("populate");
        p.Number(0x122FC); p.Load(4); p.Number(2); p.Op(0x29, 0x20);
        p.Jump("fallback"); p.Op(0x09, 2);
        p.Op(0x04, 4, 0); p.Load(4); p.Number(1); p.Op(0x20, 0x09, 2);
        p.Load(4); p.Number(0x400); p.Op(0x34);
        p.Jump("populate", 0x15, 0);
        foreach (string module in modules)
        {
            p.Text("sysprg.arc"); p.Text(module); p.Op(0x80, 0x40, 0x04, 8, 0, 0x0a, 2);
            p.Load(8); p.Op(0x16);
        }
        if (loadScenes)
        {
            p.Text("sysprg.arc"); p.Text("loader._bp"); p.Op(0x80, 0x40);
            p.Number(0x13334); p.Op(0x0a, 2);
            p.Number(0x13334); p.Op(0x08, 2, 0x16);
        }
        p.Op(0x17);
        p.Label("fallback"); p.Op(0x17);
        AddProgram(project, p.Finish(), "scrdrv._bp");
    }

    private static byte[] GalleryRegistry(bool noOp = false)
    {
        var p = new Packed();
        p.Register(0x139, "register");
        p.Register(0x13c, "availability");
        p.Op(0x17);
        p.Label("register");
        p.PopScenarioArguments(44, 0x24, 0x20, 0x1c, 0x18, 0x14, 0x10, 0x0c);
        p.Number(GalleryWork); p.Op(0x08, 2); p.Number(0); p.Op(0x31);
        p.Jump("check record", 0x15, 0);
        p.Text("ギャラリー用ワークが確保されていません"); p.Op(0xb0, 0x80, 0x17);
        p.Label("check record");
        p.Text("サムネイル名"); p.Op(0x10);
        p.Text("コンテンツタイプ"); p.Op(0x10);
        p.Text("コンテンツ名のポインタ配列"); p.Op(0x10);
        if (!noOp)
        {
            p.Local(8); p.Number(GalleryWork); p.Op(0x08, 2); p.Number(64); p.Op(0x20);
            p.Load(0x24); p.Number(20); p.Op(0x22); p.Number(0x102c); p.Op(0x22, 0x20);
            p.Load(0x20); p.Number(0x102c); p.Op(0x22, 0x20, 0x09, 2);
            p.ResolveIndexedName(0x10, 0x2c, 0x28);
            p.Load(8); p.Number(44); p.Op(0x20); p.Load(4); p.Number(32);
            p.Op(0x22, 0x20); p.Number(0); p.Op(0x20); p.Load(0x28); p.Op(0x6a);
        }
        p.Op(0x17);
        p.Label("availability");
        p.PopScenarioArguments(0x324, 12, 8, 4);
        p.Text("有効性の格納先"); p.Op(0x10);
        p.Text("検査対象コンテンツ数"); p.Op(0x10);
        p.Text("コンテンツ名のポインタ配列"); p.Op(0x10);
        p.ResolveIndexedName(4, 0x320, 0x31c);
        p.Local(0x318); p.Load(0x31c); p.Op(0x6a);
        p.Local(0x318); p.Op(0x6d); p.Local(0x318); p.Op(0x80, 0x85);
        p.Local(0x324); p.Op(0x0a, 2);
        p.Load(12); p.Load(0x320); p.Number(4); p.Op(0x22, 0x20); p.Load(0x324); p.Op(0x09, 2, 0x17);
        return p.Finish();
    }

    private static byte[] GalleryViewer(string table)
    {
        var p = new Packed();
        p.Number(GalleryWork); p.Op(0x08, 2);
        p.Load(4); p.Number(0); p.Op(0x30);
        p.Text(table); p.Text("replay table"); p.Op(0x40); p.Jump("run scene", 0x16);
        p.Text("data02xxx.arc"); p.Load(8); p.Number(8); p.Op(0x20, 0x90, 0x10, 0x17);
        p.Label("run scene");
        p.Text("sysprg.arc"); p.Text("scrdrv._bp"); p.Op(0x80, 0x40, 0x04, 4, 0, 0x0a, 2);
        p.Load(4); p.Op(0x16, 0x80, 0x41, 0x17);
        return p.Finish();
    }

    private sealed class Packed
    {
        private readonly List<byte> bytes = [.. new byte[16]];
        private readonly Dictionary<string, int> labels = new(StringComparer.Ordinal);
        private readonly List<(int Offset, string Label)> branches = [];
        private readonly List<(int Offset, string Text)> literals = [];

        internal int Op(params byte[] code)
        {
            int at = bytes.Count;
            bytes.AddRange(code);
            return at;
        }

        internal void Number(int value) => Op(0x02, (byte)value, (byte)(value >> 8), (byte)(value >> 16), (byte)(value >> 24));
        internal void Local(ushort slot) => Op(0x04, (byte)slot, (byte)(slot >> 8));
        internal void Load(ushort slot) { Local(slot); Op(0x08, 2); }
        internal void PopScenarioArguments(int frame, params ushort[] locals)
        {
            Op(0x10); Number(frame); Op(0x20, 0x11);
            foreach (ushort local in locals)
            {
                Number(0x13374); Op(0x08, 2, 0x16); Local(local); Op(0x0a, 2);
            }
        }
        internal void ResolveIndexedName(ushort names, ushort index, ushort result)
        {
            Load(names); Load(index); Number(4); Op(0x22, 0x20, 0x08, 2);
            Number(0x13370); Op(0x08, 2, 0x16); Local(result); Op(0x0a, 2);
        }
        internal void CopyBustShot(ushort slot)
        {
            Number(0x15010); Number(0x92C4); Op(0x20); Number(32); Number(84); Op(0x22, 0x20);
            Load(slot); Number(84); Op(0x22, 0x20); Number(84); Op(0x60);
        }
        internal void Register(int opcode, string handler)
        {
            Op(0x10, 0x00, 0, 0x20, 0x11);
            Op(0x02, 0xfc, 0x22, 1, 0, 0x01, (byte)opcode, (byte)(opcode >> 8), 0x00, 2, 0x29, 0x20);
            Jump(handler);
            Op(0x09, 2);
        }

        internal void Text(string text) => literals.Add((Op(0x05, 0, 0), text));
        internal void Label(string name) => labels.Add(name, bytes.Count);

        internal int Jump(string label, params byte[] modifiers)
        {
            int at = Op(0x06, 0, 0);
            Op(modifiers);
            branches.Add((at, label));
            return at;
        }

        internal byte[] Finish()
        {
            var pointers = new List<(int Offset, int Target)>();
            foreach (var (offset, label) in branches) pointers.Add((offset, labels[label]));
            foreach (var (offset, text) in literals)
            {
                pointers.Add((offset, bytes.Count));
                bytes.AddRange(DataJson.Japanese.GetBytes(text));
                bytes.Add(0);
            }
            byte[] result = bytes.ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(result, 16);
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), result.Length - 16);
            foreach (var (offset, target) in pointers)
                BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(offset + 1), checked((short)(target - offset)));
            return result;
        }
    }

    private sealed class Scenario
    {
        private readonly List<int> words = [];
        private readonly List<(int Operand, string Text)> strings = [];
        private int line;

        internal int Word(params int[] code)
        {
            int at = 32 + words.Count * 4;
            words.AddRange(code);
            return at;
        }

        internal void Marker() { Word(0x7f); Pointer("sample.bss"); Word(++line); }
        internal int String(string text) { int at = Word(3); Pointer(text); return at; }
        private void Pointer(string text) { strings.Add((words.Count, text)); words.Add(0); }
        internal void Skip(Action block)
        {
            int target = words.Count + 1;
            Word(1, 0, 0x18);
            block();
            words[target] = words.Count * 4;
        }

        internal int WriteGalleryItem(int index, string name, bool dynamicIndex = false)
        {
            Marker();
            Word(2, 0x108);
            if (dynamicIndex) Word(2, 4, 8, 2);
            else Word(0, index);
            Word(0, 4, 0x22, 0x20);
            int at = String(name);
            Word(0x09, 2);
            return at;
        }

        internal int WriteGalleryRow(int count, string thumbnail)
        {
            Marker(); Word(2, 0x108, 0, count, 2, 0x88, 0x13c);
            Marker(); Word(2, 0x88, 2, 0x108, 0, count, 0, 0); String(thumbnail);
            Word(2, 4, 8, 2, 2, 8, 8, 2);
            return Word(0x139);
        }

        internal AssetRecord Save(ProjectSession project, string name, string package = "data01401.arc")
        {
            Word(0x1b);
            using var output = new MemoryStream();
            using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
            writer.Write("BurikoCompiledScriptVer1.00\0"u8);
            writer.Write(4);
            int stringStart = words.Count * 4;
            foreach (var (operand, text) in strings)
            {
                words[operand] = stringStart;
                stringStart += DataJson.Japanese.GetByteCount(text) + 1;
            }
            foreach (int word in words) writer.Write(word);
            foreach (var (_, text) in strings) { writer.Write(DataJson.Japanese.GetBytes(text)); writer.Write((byte)0); }
            var asset = AddAsset(project, output.ToArray(), name + ".bsc", name, package, "script", "DSC 脚本已展开");
            asset.Category = "剧情脚本";
            return asset;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}

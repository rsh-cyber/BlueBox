using System.Buffers.Binary;
using System.IO;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class BurikoAudioEvidenceTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("BGI 音乐表的两批静态行经索引播放指令绑定至确切原归档", () =>
        {
            var project = Create(root, "BGI 音乐鉴赏表");
            AddProgram(project, "system.arc", "picker._bp", MusicProgram("local.arc"));
            var first = AddAudio(project, "local.arc", "plain_cue");
            var second = AddAudio(project, "local.arc", "tracks/second");
            var foreign = AddAudio(project, "other.arc", "plain_cue");
            var unrelated = AddAudio(project, "local.arc", "track");
            var open = RunAndReopen(project);
            var uses = open.Document.ScriptResourceUses ?? [];
            Require(uses.Where(u => u.Category == "音乐").Select(u => u.AssetId).ToHashSet().SetEquals([first.Id, second.Id]),
                "音乐表未按定义的原档和所有静态行逐条绑定");
            foreach (var row in open.Assets.Where(a => a.Id == first.Id || a.Id == second.Id))
                Require(row.BrowseCategory == "音乐" && row.CategoryEvidence.Contains("A0:11", StringComparison.Ordinal),
                    "重开后播放指令没有进入资源证据");
            Require(open.Assets.Where(a => a.Id == foreign.Id || a.Id == unrelated.Id).All(a => a.BrowseCategory == "其他音频"),
                "其他归档的同名资源或未使用的资源升级为音乐");
        });

        test("BGI 音乐表拒绝跳入播放栈、动态数组错位和重名原始行", () =>
        {
            foreach (string variant in new[] { "branch", "other-index", "duplicate", "unknown-archive", "discarded-pointer" })
            {
                var project = Create(root, "BGI 音乐表拒绝 " + variant);
                AddProgram(project, "system.arc", "picker._bp",
                    MusicProgram(variant == "unknown-archive" ? "data05xxx.arc" : "local.arc", variant));
                var first = AddAudio(project, variant == "unknown-archive" ? "data05000.arc" : "local.arc", "plain_cue");
                if (variant == "duplicate") AddAudio(project, "local.arc", "plain_cue");
                var open = RunAndReopen(project);
                Require(open.Assets.Single(a => a.Id == first.Id).BrowseCategory == "其他音频",
                    "音乐表使用了不完整的调用栈、同名原始行或未经注册的虚拟包");
            }
        });

        test("BGI 音乐表的分类随已校验系统程序失效而撤销", () =>
        {
            var project = Create(root, "BGI 音乐表源变更");
            var program = AddProgram(project, "system.arc", "picker._bp", MusicProgram("local.arc"));
            var audio = AddAudio(project, "local.arc", "plain_cue");
            var open = RunAndReopen(project);
            Require(open.Assets.Single(a => a.Id == audio.Id).BrowseCategory == "音乐", "有效原始音乐程序没有生成证据");
            File.WriteAllBytes(program.RawPath, [0]);
            ResourceGroups.Apply(open);
            var invalidated = open.Assets.Single(a => a.Id == audio.Id);
            Require(invalidated.BrowseCategory == "其他音频" && invalidated.CategoryEvidence.Length == 0, "改动后仍沿用原有音乐证据");
        });

        test("BGI 鉴赏音乐的虚拟归档以启动程序的实际注册范围为准", () =>
        {
            var project = Create(root, "BGI 音乐表虚拟归档");
            var startup = AddProgram(project, "system.arc", "ipl._bp", BootProgram());
            AddProgram(project, "sysprg.arc", "picker._bp", MusicProgram("data05xxx.arc"));
            var scoped = AddAudio(project, "data05000.arc", "plain_cue");
            AddAudio(project, "data04000.arc", "plain_cue");
            AddAudio(project, "data06abc.arc", "plain_cue");
            var open = RunAndReopen(project);
            var use = open.Document.ScriptResourceUses?.SingleOrDefault(u => u.Category == "音乐");
            Require(use?.AssetId == scoped.Id && use.SupportingScriptId == startup.Id &&
                use.Reference.Contains("80:38", StringComparison.Ordinal), "虚拟包需要当前启动程序的精确注册证据");
            File.WriteAllBytes(startup.RawPath, [0]);
            ResourceGroups.Apply(open);
            Require(open.Assets.All(a => a.BrowseCategory != "音乐"), "重开后引用证据没有检查启动程序变更");
        });

        test("BGI 虚拟归档的竞争目录不完整时保留待核", () =>
        {
            var project = Create(root, "BGI 音乐表缺包");
            AddProgram(project, "system.arc", "ipl._bp", BootProgram());
            AddProgram(project, "sysprg.arc", "picker._bp", MusicProgram("data05xxx.arc"));
            var scoped = AddAudio(project, "data05000.arc", "plain_cue");
            project.Document.PackageCoverage = [new()
            {
                Source = "data05abc.arc", Format = BurikoArchive.Format, DirectoryReadable = true, DirectoryEntries = 1,
            }];
            var open = RunAndReopen(project);
            Require(open.Assets.Single(a => a.Id == scoped.Id).BrowseCategory == "其他音频",
                "候选目录有未导出原始行时仍使用了唯一匹配");
        });

        test("BGI 音乐索引保留无归档目录记录的条目待核", () =>
        {
            var project = Create(root, "BGI 音乐表无目录");
            AddProgram(project, "system.arc", "picker._bp", MusicProgram("local.arc"));
            var audio = AddAudio(project, "local.arc", "plain_cue");
            var open = RunAndReopen(project, skipCoverage: "local.arc");
            Require(open.Assets.Single(a => a.Id == audio.Id).BrowseCategory == "其他音频", "没有已校验的归档目录仍添加了音乐证据");
        });

        test("BGI 旧项目在源目录可读时检查漏记的虚拟归档候选包", () =>
        {
            var project = Create(root, "BGI 虚拟归档源目录");
            AddProgram(project, "system.arc", "ipl._bp", BootProgram());
            AddProgram(project, "sysprg.arc", "picker._bp", MusicProgram("data05xxx.arc"));
            var audio = AddAudio(project, "data05000.arc", "plain_cue");
            string source = Path.Combine(project.Root, "原目录");
            Directory.CreateDirectory(source);
            File.WriteAllBytes(Path.Combine(source, "data05000.arc"), [1]);
            File.WriteAllBytes(Path.Combine(source, "DATA05abc.ARC"), [2]);
            File.WriteAllBytes(Path.Combine(source, "data04000.arc"), [3]);
            project.Document.SourceRoot = source;

            var online = RunAndReopen(project);
            Require(online.Assets.Single(a => a.Id == audio.Id).BrowseCategory == "其他音频", "漏记的原目录同组归档没有阻止分类");

            project.Document.SourceRoot = Path.Combine(project.Root, "离线原目录");
            var offline = RunAndReopen(project);
            Require(offline.Assets.Single(a => a.Id == audio.Id).BrowseCategory == "音乐", "离线项目未能使用已有的完整归档目录");
        });
    }

    private static ProjectSession Create(string root, string name)
    {
        string folder = Path.Combine(root, name);
        Directory.CreateDirectory(folder);
        return new() { Root = folder, Document = new() { Engine = BurikoArchive.Engine } };
    }

    private static ProjectSession RunAndReopen(ProjectSession project, string? skipCoverage = null)
    {
        foreach (var group in project.Assets.GroupBy(a => a.Package))
            if (group.Key != skipCoverage && project.Document.PackageCoverage.All(row => row.Source != group.Key))
                project.Document.PackageCoverage.Add(new() { Source = group.Key, Format = BurikoArchive.Format,
                    DirectoryReadable = true, DirectoryEntries = group.Count(), Exported = group.Count() });
        ProjectRepository.WriteAssetIndex(project);
        ProjectTextService.Run(project, buildVoiceIndex: false);
        var open = ProjectRepository.Open(project.Root);
        ResourceGroups.Apply(open);
        return open;
    }

    private static AssetRecord AddProgram(ProjectSession project, string package, string name, byte[] bytes)
    {
        var asset = Add(project, package, name, name + ".bin", bytes);
        asset.State = "DSC 已展开";
        return asset;
    }

    private static AssetRecord AddAudio(ProjectSession project, string package, string name)
    {
        var asset = Add(project, package, name, name + ".wav", DemoData.Tone());
        asset.Kind = "audio";
        asset.Category = "其他音频";
        return asset;
    }

    private static AssetRecord Add(ProjectSession project, string package, string original, string name, byte[] bytes)
    {
        string id = project.Assets.Count.ToString();
        string path = Path.Combine(project.Root, id + Path.GetExtension(name));
        File.WriteAllBytes(path, bytes);
        var asset = new AssetRecord { Id = id, Package = package, OriginalName = original, Name = name,
            ArchiveIndex = project.Assets.Count(a => a.Package == package), RawPath = path, Sha256 = SafeFiles.HashFile(path),
            StoredSize = bytes.Length, DecodedSize = bytes.Length };
        project.Assets.Add(asset);
        return asset;
    }

    private static byte[] MusicProgram(string archive, string variant = "")
    {
        var code = new ProgramBuilder();
        if (variant == "discarded-pointer")
        {
            code.Jump("dead", 0);
            code.Write(0x17);
            code.Label("dead");
        }
        code.Int(0);
        code.Int(0);
        code.Jump("select", 0x16);
        code.Write(0x17);
        code.Label("select");
        code.Write(0x10);
        code.Int(16);
        code.Write(0x20, 0x11);
        code.Frame(12);
        code.Write(0x0a, 2);
        code.Frame(16);
        code.Write(0x0a, 2);
        for (int slot = 0; slot < 2; slot++)
        {
            code.Frame(8);
            code.Int(slot);
            code.Int(2);
            code.Write(0x29, 0x20);
            code.Literal(slot == 0 ? "plain_cue" : "tracks\\second");
            code.Write(0x0c, 2, 1);
        }
        code.Literal(archive);
        Name(16);
        code.Write(0x80, 0x34);
        code.Jump(variant == "branch" ? "play" : "tail", 0x15, 1);
        Channel();
        code.Int(0);
        code.Write(0xa0, 0x14);
        Channel();
        code.Literal(archive);
        Name(variant == "other-index" ? 12 : 16);
        code.Int(128);
        code.Int(64);
        code.Label("play");
        code.Write(0xa0, 0x11);
        Channel();
        code.Int(1);
        code.Write(0xa0, 0x14);
        code.Label("tail");
        code.Int(0);
        code.Frame(12);
        code.Write(0x08, 2);
        code.Int(1);
        code.Write(0x27, 0x20);
        code.Int(500);
        code.Write(0xa0, 0x19, 0x10);
        code.Int(16);
        code.Write(0x21, 0x11, 0x17);
        return code.Finish();

        void Name(int index)
        {
            code.Frame(8);
            code.Frame(index);
            code.Write(0x08, 2);
            code.Int(2);
            code.Write(0x29, 0x20, 0x08, 2);
        }

        void Channel()
        {
            code.Int(0);
            code.Frame(12);
            code.Write(0x08, 2, 0x20);
        }
    }

    internal static byte[] BootProgram()
    {
        const int names = 4, count = 8, lists = 12, lengths = 32, cursor = 36, counter = 40,
            bucket = 44, length = 48, aliases = 68, groups = 5, capacity = 96;
        var code = new ProgramBuilder();
        code.Write(0x10);
        code.Int(68);
        code.Write(0x20, 0x11);
        Size(24);
        code.Write(0x80, 0x20);
        Save(names);
        Load(names);
        Size(24);
        code.Literal("data0????.arc");
        code.Int(0);
        Elements();
        code.Write(0x80, 0x25);
        Save(count);
        Size(4);
        code.Write(0x80, 0x20);
        Save(lists);
        Load(lists);
        Size(4);
        code.Write(0x61);
        Load(count);
        code.Int(0);
        code.Write(0x35);
        code.Jump("clean", 0x15, 1);
        code.Frame(lengths);
        for (int i = 0; i < groups; i++) code.Int(0);
        code.Write(0x0c, 2, groups);
        code.Frame(cursor);
        Load(names);
        code.Write(0x09, 2);
        ResetCounter();

        code.Label("file");
        code.Frame(bucket);
        Load(cursor);
        code.Int(5);
        code.Write(0x20, 0x08, 0);
        code.Int('1');
        code.Write(0x21, 0x09, 2);
        Load(bucket);
        code.Int(0);
        code.Write(0x33);
        Load(bucket);
        code.Int(groups);
        code.Write(0x34, 0x38);
        code.Jump("skip-file", 0x15, 1);
        Load(cursor);
        code.Write(0x68);
        Save(length);
        Load(length);
        code.Int(13);
        code.Write(0x30);
        code.Jump("skip-file", 0x15, 1);
        ListFor(bucket);
        CountFor(bucket, load: true);
        code.Int(2);
        code.Write(0x29, 0x20);
        Load(cursor);
        code.Write(0x09, 2);
        CountFor(bucket, load: false);
        CountFor(bucket, load: true);
        code.Int(1);
        code.Write(0x20, 0x09, 2);
        code.Frame(cursor);
        Load(cursor);
        Load(length);
        code.Write(0x20);
        code.Int(1);
        code.Write(0x20, 0x09, 2);
        code.Label("skip-file");
        Increment();
        Load(counter);
        Load(count);
        code.Write(0x34);
        code.Jump("file", 0x15, 0);

        code.Frame(aliases);
        for (int i = 1; i <= groups; i++) code.Literal($"data0{i}xxx.arc");
        code.Write(0x0c, 2, groups);
        ResetCounter();
        code.Label("alias");
        CountFor(counter, load: true);
        code.Int(0);
        code.Write(0x35);
        code.Jump("skip-alias", 0x15, 1);
        code.Frame(aliases);
        Load(counter);
        code.Int(2);
        code.Write(0x29, 0x20, 0x08, 2);
        ListFor(counter);
        code.Write(0x80, 0x38);
        code.Label("skip-alias");
        Increment();
        Load(counter);
        code.Int(groups);
        code.Write(0x34);
        code.Jump("alias", 0x15, 0);

        code.Label("clean");
        Load(names);
        code.Write(0x80, 0x21);
        Load(lists);
        code.Write(0x80, 0x21, 0x10);
        code.Int(68);
        code.Write(0x21, 0x11, 0x17);
        return code.Finish();

        void Save(int value) { code.Frame(value); code.Write(0x0a, 2); }
        void Load(int value) { code.Frame(value); code.Write(0x08, 2); }
        void Elements() { code.Int(groups); code.Int(capacity); code.Write(0x22); }
        void Size(int width) { Elements(); code.Int(width); code.Write(0x22); }
        void ResetCounter() { code.Frame(counter); code.Int(0); code.Write(0x09, 2); }
        void Increment() { code.Frame(counter); Load(counter); code.Int(1); code.Write(0x20, 0x09, 2); }
        void CountFor(int index, bool load)
        {
            code.Frame(lengths);
            Load(index);
            code.Int(4);
            code.Write(0x22, 0x20);
            if (load) code.Write(0x08, 2);
        }
        void ListFor(int index)
        {
            Load(lists);
            Load(index);
            code.Int(capacity);
            code.Write(0x22);
            code.Int(2);
            code.Write(0x29, 0x20);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class ProgramBuilder
    {
        private readonly List<byte> bytes = new(new byte[16]);
        private readonly Dictionary<string, int> labels = [];
        private readonly List<(string Value, int At)> literalFixups = [];
        private readonly List<(string Label, int At)> jumpFixups = [];

        internal void Write(params byte[] value) => bytes.AddRange(value);
        internal void Frame(int offset) => Write(0x04, (byte)offset, (byte)(offset >> 8));
        internal void Int(int value) => Write(0x01, (byte)value, (byte)(value >> 8));
        internal void Label(string name) => labels.Add(name, bytes.Count);
        internal void Jump(string label, byte operation, byte? condition = null)
        {
            jumpFixups.Add((label, bytes.Count));
            Write(0x06, 0, 0);
            if (operation != 0) Write(operation);
            if (condition is { } c) Write(c);
        }
        internal void Literal(string value)
        {
            literalFixups.Add((value, bytes.Count));
            Write(0x05, 0, 0);
        }
        internal byte[] Finish()
        {
            foreach (var (value, at) in literalFixups)
            {
                Patch(at, bytes.Count);
                bytes.AddRange(DataJson.Japanese.GetBytes(value));
                bytes.Add(0);
            }
            foreach (var (label, at) in jumpFixups) Patch(at, labels[label]);
            byte[] result = bytes.ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(result, 16);
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), result.Length - 16);
            return result;
        }
        private void Patch(int at, int target)
        {
            int relative = target - at;
            bytes[at + 1] = (byte)relative;
            bytes[at + 2] = (byte)(relative >> 8);
        }
    }
}

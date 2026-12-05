using System.IO;
using BlueBox.Core;

internal static class LiveMakerImageRoleTests
{
    private const int Name = 1, Parent = 2, Source = 3, OnLbtnUp = 38;

    internal static void Run(string root, Action<string, Action> test)
    {
        test("LiveMaker 菜单属性和消息框父对象提供界面图像证据", () =>
        {
            byte[] script = Script(
                Component(0x19, 0, (Name, Str("Menu")), (51, Str("media/not-source.gal")), (55, Str("media/frame.gal"))),
                Component(0x09, 1, (Name, Alias("Panel")), (Source, Alias("media/panel.gal"))),
                Component(0x0A, 2, (Name, Str("MessageBox")), (Parent, Alias("Panel"))),
                Component(0x1E, 3, (Name, Str("Button")), (Parent, Str("Panel")), (84, Str("media/hover.gal"))));
            ProjectSession project = Project(root, "UI", ("intro.lsb", script),
                ("media/frame.gal", Image()), ("media/panel.gal", Image()),
                ("media/hover.gal", Image()), ("media/not-source.gal", Image()));
            HasRole(project, "media/frame.gal", "界面", "PR_BORDERSOURCETL");
            HasRole(project, "media/panel.gal", "界面", "PR_PARENT");
            HasRole(project, "media/hover.gal", "界面", "PR_HOVERSOURCE");
            HasRole(project, "media/not-source.gal", "其他图像", "");
        });

        test("LiveMaker 只接受有静态图层对象的 Source 属性赋值", () =>
        {
            byte[] script = Script(
                Component(0x09, 0, (Name, Str("Picture")), (Source, Str("media/first.gal"))),
                Component(0x09, 1, (Name, Str("VariablePicture")), (Source, Var("media/dynamic.gal"))),
                Op(0x12, 2, Str("Picture"), Int(2), Alias("media/replacement.gal")),
                Op(0x12, 3, Str("Picture"), Int(3), Str("media/wrong-property.gal")),
                Op(0x12, 4, Str("Missing"), Int(2), Str("media/wrong-target.gal")),
                Op(0x13, 5, Str("Picture")),
                Op(0x12, 6, Str("Picture"), Int(2), Str("media/deleted.gal")));
            ProjectSession project = Project(root, "Source", ("story.lsb", script),
                ("media/first.gal", Image()), ("media/replacement.gal", Image()), ("media/dynamic.gal", Image()),
                ("media/wrong-property.gal", Image()), ("media/wrong-target.gal", Image()), ("media/deleted.gal", Image()));
            HasRole(project, "media/first.gal", "场景图像", "PR_SOURCE");
            HasRole(project, "media/replacement.gal", "场景图像", "SetProp");
            foreach (string path in new[] { "dynamic", "wrong-property", "wrong-target", "deleted" })
                HasRole(project, "media/" + path + ".gal", "其他图像", "");
        });

        test("LiveMaker 截断脚本与禁用图像命令不会写入分类证据", () =>
        {
            byte[] good = Script(Component(0x09, 0, (Name, Str("Picture")), (Source, Str("media/rejected.gal"))));
            byte[] muted = (byte[])good.Clone();
            muted[13 + 61 * 21 + 4 + 5] = 1;
            ProjectSession project = Project(root, "Invalid", ("bad.lsb", [.. good, 0]), ("mute.lsb", muted),
                ("media/rejected.gal", Image()));
            HasRole(project, "media/rejected.gal", "其他图像", "");
        });

        test("LiveMaker 场景事件需由消息框回调证明图像来源", () =>
        {
            const string artwork = "グラフィック/story/layer.gal";
            const string unresolved = "グラフィック/story/dynamic.gal";
            const string relative = "story/unqualified.gal";
            const string target = "Dialogue";
            byte[] caller = Script(Raw(0x0F, 0, w =>
                {
                    Sized(w, "CGBASEDIR");
                    w.Write((byte)4);
                    w.Write(Str(""));
                    w.Write((byte)0);
                }),
                Component(0x0A, 1, (Name, Str(target)), (34, Str("image-event.lsc"))),
                TextIns(2, target, SceneEvent(artwork.Replace('/', '\\')), SceneEvent("?" + unresolved), SceneEvent(relative)));
            byte[] handler = Script(Op(0x00, 0, Expression(Assignment("____0", Text("CREATECG")),
                    ArrayRead("____d_1", "@ParamStr", 0), Operation(0x0C, "____2", Variable("____d_1"), Variable("____0")),
                    Assignment("____arg", Variable("____2")))),
                OpAt(0x0E, 1, 1, Expression(ArrayRead("____d_0", "@ParamStr", 2), Assignment("source", Variable("____d_0")))),
                OpAt(0x0E, 2, 1, Expression(ArrayRead("____d_0", "@ParamStr", 1), Assignment("target", Variable("____d_0")))),
                OpAt(0x00, 3, 1, MissingDirectory("source")),
                OpAt(0x0E, 4, 2, Expression(Assignment("____0", Text("グラフィック\\")),
                    Operation(0x13, "____1", Variable("____0"), Variable("source")), Assignment("source", Variable("____1")))),
                ComponentAt(0x09, 5, 1, (Name, Var("target")), (Source, Expression(
                    Operation(0x13, "____0", Variable("CGBASEDIR"), Variable("source")), Assignment("____arg", Variable("____0"))))));
            ProjectSession project = Project(root, "Event", ("story.lsb", caller), ("image-event.lsb", handler),
                (artwork, Image()), (unresolved, Image()), (relative, Image()));
            HasRole(project, artwork, "场景图像", "CREATECG");
            HasRole(project, unresolved, "其他图像", "");
            HasRole(project, relative, "其他图像", "");
            var dispatcher = project.Assets.Single(asset => asset.Name == "image-event.lsb");
            File.AppendAllText(dispatcher.RawPath, "\r\n");
            ResourceGroups.Apply(project);
            HasRole(project, artwork, "其他图像", "");
        });

        test("LiveMaker CG 鉴赏缩略图沿加载表、路径变换和显示命令核对", () =>
        {
            const string index = "media/CGモード/CGモード.TXT";
            const string art = "media/story/painting.gal";
            const string thumbnail = "media/CGモード/painting.gal";
            const string unrelated = "media/CGモード/unused.gal";
            byte[] load = Script(Op(0x0E, 0, Expression(
                Assignment("____0", Text(index)),
                Function("____1", 0x48, Variable("ArtRows"), Variable("____0")),
                Assignment("____arg", Variable("____1")))));
            byte[] menu = Script(Raw(0x1F, 0, w =>
                {
                    w.Write(Expression(Function("____0", 4, Variable("ArtRows")),
                        Operation(0x0E, "____1", Variable("i"), Variable("____0")), Assignment("____arg", Variable("____1"))));
                    w.Write(0);
                }), OpAt(0x0E, 1, 1, Expression(
                Assignment("____0", Text("media/CGモード/")),
                Assignment("____1", Text(".gal")),
                Operation(0x0A, "____d_4", Variable("ArtRows"), Variable("i")),
                Assignment("____3", Variable("____d_4")),
                Function("____2", 0x4C, Variable("____3")),
                Function("____5", 0x50, Variable("____2"), Variable("____1")),
                Operation(0x13, "____6", Variable("____0"), Variable("____5")),
                Assignment("imagePath", Variable("____6")))),
                ComponentAt(0x09, 2, 1, (Name, Str("Thumb")), (Source, Var("imagePath")), (OnLbtnUp, Str("menu-click.lsc:Selected"))));
            ProjectSession project = Project(root, "Gallery", ("gallery-init.lsb", load), ("gallery-menu.lsb", menu),
                ("menu-click.lsb", Script(Raw(0x03, 0, w => Sized(w, "Selected")))),
                (index, DataJson.Japanese.GetBytes(art + "\r\n")), (art, Image()), (thumbnail, Image()), (unrelated, Image()));
            HasRole(project, art, "CG", "鉴赏索引");
            HasRole(project, thumbnail, "界面", "ChangeFileExt");
            HasRole(project, unrelated, "其他图像", "");
            var list = project.Assets.Single(asset => asset.Name == index);
            File.AppendAllText(list.RawPath, "\r\n");
            ResourceGroups.Apply(project);
            HasRole(project, thumbnail, "其他图像", "");
        });

        test("LiveMaker 同一鉴赏原图兼作按钮时显示两条用途证据", () =>
        {
            const string index = "media/CGモード/CGモード.TXT";
            const string artwork = "media/story/artwork.gal";
            byte[] script = Script(Component(0x1E, 0, (Name, Str("Button")), (Source, Str(artwork))));
            ProjectSession project = Project(root, "Multiuse", ("buttons.lsb", script),
                (index, DataJson.Japanese.GetBytes(artwork + "\r\n")), (artwork, Image()));
            HasRole(project, artwork, "多用途图像", "鉴赏索引");
            HasRole(project, artwork, "多用途图像", "Button PR_SOURCE");
        });

        test("LiveMaker 回想索引经过表复制与首列取值后绑定缩略图", () =>
        {
            const string index = "media/シーン回想/シーン回想.TXT";
            const string artwork = "media/story/illustration.gal";
            const string thumbnail = "media/シーン回想/illustration.gal";
            const string indexedThumbnail = "media/シーン回想/preview.GAL";
            byte[] load = Script(Op(0x0E, 0, Expression(Assignment("____0", Text(index)),
                Function("____1", 0x48, Variable("SceneRows"), Variable("____0")), Assignment("____arg", Variable("____1")))));
            byte[] start = Script(Op(0x0E, 0, Expression(Function("____0", 0x46, Variable("VisibleScenes"), Variable("SceneRows")),
                    Assignment("____arg", Variable("____0")))),
                Raw(0x05, 1, w => { Sized(w, "recall-thumbnails.lsb"); w.Write(0); Sized(w, ""); w.Write(Int(1)); w.Write(0); }));
            byte[] menu = Script(Raw(0x1F, 0, w =>
                {
                    w.Write(Expression(Function("____0", 4, Variable("VisibleScenes")),
                        Operation(0x0E, "____1", Variable("i"), Variable("____0")), Assignment("____arg", Variable("____1"))));
                    w.Write(0);
                }), OpAt(0x0E, 1, 1, Expression(
                    Assignment("____0", Text("/")), Operation(0x0A, "____d_3", Variable("VisibleScenes"), Variable("i")),
                    Assignment("____2", Variable("____d_3")), Function("____1", 0x1D, Variable("____2"), Variable("Fields"), Variable("____0")),
                    Assignment("____arg", Variable("____1")))),
                OpAt(0x0E, 2, 1, Expression(Assignment("____0", Text("media/シーン回想/")), Assignment("____1", Text(".gal")),
                    ArrayRead("____d_4", "Fields", 0), Assignment("____3", Variable("____d_4")),
                    Function("____2", 0x4C, Variable("____3")), Function("____5", 0x50, Variable("____2"), Variable("____1")),
                    Operation(0x13, "____6", Variable("____0"), Variable("____5")), Assignment("imagePath", Variable("____6")))),
                ComponentAt(0x09, 3, 1, (Name, Str("Thumb")), (Source, Var("imagePath")), (OnLbtnUp, Str("scene-click.lsc:Selected"))));
            ProjectSession project = Project(root, "Recall", ("recall-init.lsb", load), ("ノベルシステム/シーン回想/■開始.lsb", start),
                ("recall-thumbnails.lsb", menu), ("scene-click.lsb", Script(Raw(0x03, 0, w => Sized(w, "Selected")))),
                (index, DataJson.Japanese.GetBytes(artwork.Replace('/', '\\') + "/19\r\n" + indexedThumbnail.Replace('/', '\\') + "/20\r\n")),
                (artwork, Image()), (thumbnail, Image()), (indexedThumbnail, Image()),
                ("media/シーン回想/unused.gal", Image()));
            HasRole(project, thumbnail, "界面", "CopyArray");
            HasRole(project, indexedThumbnail, "界面", "CopyArray");
            HasRole(project, artwork, "其他图像", "");
            HasRole(project, "media/シーン回想/unused.gal", "其他图像", "");
        });
    }

    private static ProjectSession Project(string root, string name, params (string Name, byte[] Data)[] members)
    {
        string game = Directory.CreateDirectory(Path.Combine(root, "LiveMaker 图像证据", name)).FullName;
        File.WriteAllBytes(Path.Combine(game, "sample.exe"), LiveMakerVffTests.PeArchive(members));
        var candidate = new GameScanner().Scan(game).Candidates.Single(c => c.CanExtract);
        var project = new ExtractionService().Extract(candidate, Path.Combine(root, "LiveMaker 图像整理", name));
        ProjectTextService.Run(project, buildVoiceIndex: false);
        ResourceGroups.Apply(project);
        return project;
    }

    private static void HasRole(ProjectSession project, string path, string category, string evidence)
    {
        var asset = project.Assets.Single(item => item.Name == path);
        if (asset.BrowseCategory != category || !(evidence.Length == 0 ? asset.CategoryEvidence.Length == 0
                : asset.CategoryEvidence.Contains(evidence, StringComparison.Ordinal)))
            throw new InvalidDataException($"{path} 的分类为 {asset.BrowseCategory}，证据为 {asset.CategoryEvidence}。");
    }

    private static byte[] Image() => LiveMakerImageTests.IndexedGal(1, 0, 0, [1, 254, 255, 0, 254, 1, 255, 0], []);

    private sealed record TestCommand(byte Opcode, int Line, int Indent, int[] Properties, Action<BinaryWriter> Body);

    private static TestCommand Component(byte opcode, int line, params (int Property, byte[] Value)[] fields) =>
        ComponentAt(opcode, line, 0, fields);

    private static TestCommand ComponentAt(byte opcode, int line, int indent, params (int Property, byte[] Value)[] fields) =>
        new(opcode, line, indent, fields.Select(f => f.Property).Order().ToArray(),
            w => { foreach (var field in fields.OrderBy(f => f.Property)) w.Write(field.Value); });

    private static TestCommand Raw(byte opcode, int line, Action<BinaryWriter> body) => new(opcode, line, 0, [], body);

    private static TestCommand Op(byte opcode, int line, params byte[][] values) => Raw(opcode, line,
        w => { foreach (byte[] value in values) w.Write(value); });

    private static TestCommand OpAt(byte opcode, int line, int indent, params byte[][] values) => Op(opcode, line, values) with { Indent = indent };

    private static TestCommand TextIns(int line, string target, params string[] events) => Raw(0x14, line, w =>
    {
        byte[] body = Bytes(word =>
        {
            word.Write("TpWord102"u8);
            word.Write(0);
            word.Write(events.Length);
            foreach (string value in events)
            {
                word.Write((byte)6);
                Sized(word, value);
            }
        });
        w.Write(body.Length);
        w.Write(body);
        w.Write(Str(target));
        for (int i = 0; i < 3; i++) w.Write(0);
    });

    private static string SceneEvent(string source) => $"\u0001CREATECG\r\nLayer\r\n{source}\r\nNORMAL\r\n#1\r\nC\r\nB\r\n0\r\n1\r\n500\r\n0\r\n0\r\n";

    private static byte[] MissingDirectory(string source) => Expression(
        Assignment("____0", Text("")), Assignment("____1", Text("グラフィック\\")),
        Function("____2", 0x0F, Variable("____1"), Variable(source)), Function("____3", 0x4D, Variable(source)),
        Operation(0x0C, "____5", Variable("____2"), Number(0)), Operation(0x14, "____7", Variable("____3"), Variable("____0")),
        Operation(0x08, "____8", Variable("____7"), Variable("____5")), Assignment("____arg", Variable("____8")));

    private static byte[] Script(params TestCommand[] commands) => Bytes(w =>
    {
        w.Write(116);
        w.Write((byte)1);
        w.Write(61);
        w.Write(21);
        var masks = new byte[61 * 21];
        foreach (var command in commands)
            foreach (int id in command.Properties)
                masks[command.Opcode * 21 + (id - 1) / 8] |= (byte)(1 << ((id - 1) % 8));
        w.Write(masks);
        w.Write(commands.Length);
        foreach (var command in commands)
        {
            w.Write(command.Opcode);
            w.Write(command.Indent);
            w.Write(false);
            w.Write(false);
            w.Write(command.Line);
            command.Body(w);
        }
    });

    private static byte[] Str(string value) => Expression(Assignment("____arg", Text(value)));
    private static byte[] Int(int value) => Expression(Assignment("____arg", Number(value)));
    private static byte[] Var(string name) => Expression(Assignment("____arg", Variable(name)));

    private static byte[] Alias(string value) => Expression(Assignment("____0", Text(value)), Assignment("____arg", Variable("____0")));

    private static byte[] Expression(params byte[][] operations) => Bytes(w =>
    {
        w.Write(operations.Length);
        foreach (byte[] operation in operations) w.Write(operation);
    });

    private static byte[] Assignment(string result, byte[] operand) => Operation(1, result, operand);

    private static byte[] ArrayRead(string result, string array, int index) => Operation(0x0A, result, Variable(array), Number(index));

    private static byte[] Operation(byte opcode, string result, params byte[][] args) => Operation(opcode, result, null, args);

    private static byte[] Function(string result, byte function, params byte[][] args) => Operation(0x0B, result, function, args);

    private static byte[] Operation(byte opcode, string result, byte? function, byte[][] args) => Bytes(w =>
    {
        w.Write(opcode);
        Sized(w, result);
        w.Write(args.Length);
        if (function.HasValue) w.Write(function.Value);
        foreach (byte[] arg in args) w.Write(arg);
    });

    private static byte[] Text(string value) => Bytes(w => { w.Write((byte)4); Sized(w, value); });
    private static byte[] Variable(string name) => Bytes(w => { w.Write((byte)0); Sized(w, name); });
    private static byte[] Number(int value) => Bytes(w => { w.Write((byte)1); w.Write(value); });

    private static void Sized(BinaryWriter writer, string value)
    {
        byte[] data = DataJson.Japanese.GetBytes(value);
        writer.Write(data.Length);
        writer.Write(data);
    }

    private static byte[] Bytes(Action<BinaryWriter> write)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        write(writer);
        return buffer.ToArray();
    }
}

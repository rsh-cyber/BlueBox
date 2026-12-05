using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class RpgMakerScenarioTests
{
    private static readonly byte[] Pixel = Convert.FromHexString(
        "89504E470D0A1A0A0000000D49484452000000010000000108060000001F15C48900000010494441547801010500FAFF00102040FF02240170BFDDC4D80000000049454E44AE426082");
    private static readonly byte[] Bitmap = Convert.FromHexString(
        "424D3A00000000000000360000002800000001000000010000000100180000000000040000000000000000000000000000000000000010203000");
    private static readonly byte[] Wave = Convert.FromHexString(
        "524946462800000057415645666D74201000000001000100401F0000401F000001000800646174610400000080828780");
    private static readonly byte[] Vorbis = ValkyriaEvidenceTests.CopyVorbisTone();
    private const string LegacyMap = "Data/Map001.rxdata";
    private const string LegacyCommon = "Data/CommonEvents.rxdata";
    private const string JsonMap = "www/data/Map001.json";
    private const string LegacyPicture = "Graphics/Pictures/Bridge.png";
    private const string LegacyText = "石橋に着いた。\n風が冷たい。";
    private const string JsonText = "静かな港。\n船の灯り。";

    internal static void Run(string root, Action<string, Action> test)
    {
        test("RPG Maker XP 解析 RGSSAD 地图、散装公共事件和 System 使用证据", () =>
        {
            var project = Extract(root, "RGSSAD 项目", CreateGame);
            var report = ProjectTextService.Run(project);
            ProjectOrganizer.Run(project);
            var line = project.Lines.SingleOrDefault(row => row.Original == LegacyText);
            Require(line != null && project.Lines.Count == 2 && project.Lines.Any(row => row.Original == "案内放送。"),
                "XP 的 101 首行、401 续行或散装公共事件未按实际格式读取。");
            Require(line!.SourceScript == Member(project, LegacyMap).Id && line.SourceLine == 1 &&
                line.NativeSection?.Contains("Map001", StringComparison.Ordinal) == true &&
                line.NativeSection?.Contains("石橋", StringComparison.Ordinal) == true &&
                project.Lines.Single(row => row.Original == "案内放送。").SourceScript == Member(project, LegacyCommon).Id &&
                File.ReadAllBytes(Member(project, LegacyMap).RawPath)[line.ScriptOffset] == (byte)'o',
                "地图索引、事件命令坐标或实际 Marshal 字节位置丢失。");

            var uses = project.Document.ScriptResourceUses ?? [];
            AssertUse(project, uses, LegacyPicture, "场景图像", "231");
            AssertUse(project, uses, "Graphics/Titles/Heading.png", "界面", "title_name");
            AssertUse(project, uses, "Graphics/Battlebacks/Tiles.png", "背景", "battleback_name");
            AssertUse(project, uses, "Audio/BGM/Opening.wav", "音乐", "title_bgm");
            AssertUse(project, uses, "Audio/BGM/Combat.wav", "音乐", "battle_bgm");
            AssertUse(project, uses, "Audio/BGM/Journey.wav", "音乐", "241");
            AssertUse(project, uses, "Audio/BGS/Wind.wav", "音效", "245");
            AssertUse(project, uses, "Audio/ME/Signal.wav", "音效", "249");
            AssertUse(project, uses, "Audio/SE/Bell.wav", "音效", "250");
            string[] unproven = ["Other/Bridge.png", "Graphics/Pictures/Unused.png", "Audio/SE/Broken.wav",
                "Audio/SE/Twin.wav", "Audio/SE/Twin.ogg"];
            Require(unproven.All(path => uses.All(use => use.AssetId != Member(project, path).Id)) &&
                uses.All(use => use.Category != "语音") && project.Lines.All(row => row.VoiceCall == null && row.VoicePaths.Count == 0) &&
                report.Pending.Any(reason => reason.Contains("Twin", StringComparison.Ordinal)) &&
                report.Pending.Any(reason => reason.Contains("Broken", StringComparison.Ordinal)) &&
                report.Pending.Any(reason => reason.Contains("Missing", StringComparison.Ordinal)),
                "路径冲突、未调用图像、坏音轨或普通 SE 被误作肯定证据。");
        });

        test("RPG Maker VX 和 VX Ace 按新 101 布局关联脸图并保持说话人为空", () =>
        {
            foreach (bool ace in new[] { false, true })
            {
                string ext = ace ? "rvdata2" : "rvdata";
                var project = Extract(root, ext + " 散装", folder => CreateVxGame(folder, ace));
                ProjectTextService.Run(project);
                ProjectOrganizer.Run(project);
                var line = project.Lines.SingleOrDefault();
                Require(line?.Original == "扉を開けた。" && line.Speaker.Length == 0 &&
                    line.NativeSectionEvidence?.Contains("ActorGrid", StringComparison.Ordinal) == true &&
                    line.NativeSectionEvidence?.Contains("3", StringComparison.Ordinal) == true,
                    "VX/VX Ace 将脸图名当成文案/说话人，或丢失脸图索引。");
                var uses = project.Document.ScriptResourceUses ?? [];
                AssertUse(project, uses, "Graphics/Faces/ActorGrid.png", "立绘", "101");
                AssertUse(project, uses, "Audio/BGM/Opening.wav", "音乐", "title_bgm");
                if (ace)
                {
                    AssertUse(project, uses, "Graphics/Titles1/Heading.png", "界面", "title1_name");
                    AssertUse(project, uses, "Graphics/Battlebacks2/Tiles.png", "背景", "battleback2_name");
                }
                else
                {
                    Require(uses.All(use => !use.Operation.Contains("title1_name", StringComparison.Ordinal)),
                        "VX 将未定义的 title1_name 用作脚本证据。");
                }
            }
        });

        test("RPG Maker MV/MZ 识别 www 数据并保留 JSON 命令字节坐标和实际媒体验证", () =>
        {
            foreach (bool mz in new[] { false, true })
            {
                var project = Extract(root, mz ? "MZ 散装" : "MV 散装", folder => CreateJsonGame(folder, mz));
                var report = ProjectTextService.Run(project);
                ProjectOrganizer.Run(project);
                var first = project.Lines.SingleOrDefault(row => row.Original == JsonText);
                var dynamicName = project.Lines.SingleOrDefault(row => row.Original == "名前は変数。");
                Require(first != null && first.Speaker == (mz ? "千夏" : "") && dynamicName?.Speaker == "" &&
                    project.Lines.Any(row => row.Original == "出航します。") &&
                    project.Lines.All(row => !row.Original.Contains("孤立", StringComparison.Ordinal) && row.VoicePaths.Count == 0),
                    "MV/MZ 未使用已知的 101/401 结构，或将动态值、孤立 401、普通 SE 当作证据。");
                var source = Member(project, JsonMap);
                var raw = File.ReadAllBytes(source.RawPath);
                int expectedOffset = raw.AsSpan().IndexOf("{\"code\":101,\"indent\":0"u8);
                Require(expectedOffset >= 0 && raw.AsSpan(0, expectedOffset).IndexOf("暁港"u8) >= 0 &&
                    first!.ScriptOffset == expectedOffset && first.SourceLine == 1 &&
                    first.SourceScript == source.Id && first.NativeSection?.Contains("暁港", StringComparison.Ordinal) == true,
                    "JSON 命令位置没有指向含多字节文本的原始 UTF-8 载荷。");
                var uses = project.Document.ScriptResourceUses ?? [];
                AssertUse(project, uses, "www/img/pictures/Harbor.png", "场景图像", "231");
                AssertUse(project, uses, "www/img/faces/Portrait.png", "立绘", "101");
                AssertUse(project, uses, "www/img/titles1/Heading.png", "界面", "title1Name");
                AssertUse(project, uses, "www/img/battlebacks1/Deck.png", "背景", "battleback1Name");
                AssertUse(project, uses, "www/audio/bgm/Opening.ogg", "音乐", "titleBgm");
                AssertUse(project, uses, "www/audio/bgm/Journey.ogg", "音乐", "241");
                AssertUse(project, uses, "www/audio/se/Signal.ogg", "音效", "250");
                Require(uses.All(use => use.AssetId != Member(project, "www/Graphics/Pictures/Harbor.png").Id &&
                    use.AssetId != Member(project, "www/img/pictures/Other.bmp").Id) &&
                    report.Pending.Any(reason => reason.Contains(mz ? "357" : "356", StringComparison.Ordinal)),
                    "使用了错误的 RPG Maker 目录、MV/MZ 未支持的图像扩展名或动态插件调用。");
            }
        });

        test("RPG Maker 残缺 Marshal 和重复属性或深层 JSON 不产生文案或媒体证明", () =>
        {
            var legacy = Extract(root, "RGSSAD 损坏数据", folder =>
            {
                CreateGame(folder);
                Write(folder, "Data/Map002.rxdata", Dump(Map(Command(101, "截断禁止显示。"), Command(0)))[..^1]);
                Write(folder, "Data/Map003.rxdata", [4, 8, (byte)'d', 5]);
                Write(folder, "Data/Map004.rxdata", DeepMarshal());
            });
            var badLegacy = ProjectTextService.Run(legacy);
            Require(legacy.Lines.Count == 2 && badLegacy.FailedScripts == 3 && legacy.Lines.Any(line => line.Original == LegacyText),
                "Marshal 截断、未知类型或深度预算未隔离，或损坏了其他独立来源。");
            var json = Extract(root, "MV 损坏数据", folder =>
            {
                CreateJsonGame(folder, false);
                File.WriteAllText(Path.Combine(folder, "www/data/Map002.json"),
                    """{"events":[null,{"id":1,"pages":[{"list":[{"code":101,"indent":0,"parameters":["",0,0,2]},{"code":401,"indent":0,"parameters":["重复属性禁止显示。"]},{"code":0,"indent":0,"parameters":[]}]}]}],"events":[]}""");
                File.WriteAllText(Path.Combine(folder, "www/data/Map003.json"),
                    """{"events":[null],"data":""" + new string('[', 80) + "0" + new string(']', 80) + "}");
            });
            var badJson = ProjectTextService.Run(json);
            Require(json.Lines.Count == 3 && badJson.FailedScripts == 2 && json.Lines.Any(line => line.Original == JsonText),
                "重复属性或超深 JSON 未被完整拒绝，或独立的有效地图被牵连。");
        });

        test("RPG Maker 归档与散装重名时保留待核并读取独立地图", () =>
        {
            var project = Extract(root, "RGSSAD 重名", folder =>
            {
                CreateGame(folder);
                Write(folder, LegacyPicture, Pixel);
                Write(folder, LegacyMap, Dump(Map(Command(101, "上書き候補。"), Command(0))));
                Write(folder, "Data/Map002.rxdata", Dump(Map(Command(101, "別の地図。"),
                    Command(231, 1, "Bridge", 0, 0, 0, 0, 100, 100, 255, 0), Command(0))));
            });
            var report = ProjectTextService.Run(project);
            var duplicates = project.Assets.Where(asset => MatchesMember(asset, LegacyPicture)).ToArray();
            var uses = project.Document.ScriptResourceUses ?? [];
            Require(project.Lines.Any(line => line.Original == "別の地図。") &&
                project.Lines.All(line => line.Original != LegacyText && line.Original != "上書き候補。") &&
                duplicates.Length == 2 && duplicates.All(asset => uses.All(use => use.AssetId != asset.Id)) &&
                report.Pending.Any(reason => reason.Contains("Map001.rxdata", StringComparison.Ordinal)) &&
                report.Pending.Any(reason => reason.Contains("Bridge", StringComparison.Ordinal)),
                "归档与散装重名来源被自动选中，或独立地图的读取被一并中止。");
        });
    }

    internal static void CreateGame(string folder)
    {
        Directory.CreateDirectory(folder);
        WriteRgssad(Path.Combine(folder, "Game.rgssad"),
            (LegacyMap, Dump(Map(
                Command(101, "石橋に着いた。"), Command(401, "風が冷たい。"),
                Command(111, 0, 1, 0), NestedCommand(1, 108, "枝の内部"), NestedCommand(1, 0), Command(412),
                Command(231, 1, "Bridge", 0, 0, 0, 0, 100, 100, 255, 0),
                Command(241, Audio("Journey")), Command(245, Audio("Wind")),
                Command(249, Audio("Signal")), Command(250, Audio("Bell")), Command(250, Audio("Broken")),
                Command(250, Audio("Twin")), Command(241, Audio("Missing")),
                Command(401, "孤立した文。"), Command(0)))),
            ("Data/MapInfos.rxdata", Dump(new Dictionary<int, object?> { [1] = MapInfo("石橋") })),
            ("Data/System.rxdata", Dump(Ruby("RPG::System", ("title_name", "Heading"), ("battleback_name", "Tiles"),
                ("title_bgm", Audio("Opening")), ("battle_bgm", Audio("Combat")), ("start_map_id", 1)))),
            (LegacyPicture, Pixel), ("Other/Bridge.png", Pixel), ("Graphics/Pictures/Unused.png", Pixel),
            ("Graphics/Titles/Heading.png", Pixel), ("Graphics/Battlebacks/Tiles.png", Pixel),
            ("Audio/BGM/Opening.wav", Wave), ("Audio/BGM/Combat.wav", Wave), ("Audio/BGM/Journey.wav", Wave),
            ("Audio/BGS/Wind.wav", Wave), ("Audio/ME/Signal.wav", Wave), ("Audio/SE/Bell.wav", Wave),
            ("Audio/SE/Broken.wav", "RIFF broken"u8.ToArray()), ("Audio/SE/Twin.wav", Wave), ("Audio/SE/Twin.ogg", Vorbis));
        Write(folder, LegacyCommon, Dump(new object?[] { null, Common(1, "案内", Command(101, "案内放送。"), Command(0)) }));
    }

    internal static void CreateJsonGame(string folder) => CreateJsonGame(folder, true);

    private static void CreateJsonGame(string folder, bool mz)
    {
        object opening = JsAudio("Opening");
        var system = new Dictionary<string, object?>
        {
            ["gameTitle"] = "合成試作", ["startMapId"] = 1, ["partyMembers"] = new[] { 1 }, ["title1Name"] = "Heading",
            ["title2Name"] = "", ["battleback1Name"] = "Deck", ["battleback2Name"] = "", ["titleBgm"] = opening,
            ["battleBgm"] = opening,
        };
        if (mz)
        {
            system["battleSystem"] = 0;
            system["titleCommandWindow"] = new { background = 0, offsetX = 0, offsetY = 0 };
        }
        WriteJson(folder, "www/data/System.json", system);
        WriteJson(folder, "www/data/MapInfos.json", new object?[] { null, new { id = 1, name = "暁港", order = 1, parentId = 0 } });
        object[] list =
        [
            JsCommand(101, mz ? ["Portrait", 2, 0, 2, "千夏"] : ["Portrait", 2, 0, 2]),
            JsCommand(401, "静かな港。"), JsCommand(401, "船の灯り。"),
            JsCommand(111, 0, 1, 0), JsNestedCommand(1, 108, "枝の内部"), JsNestedCommand(1, 0), JsCommand(412),
            JsCommand(101, mz ? ["", 0, 0, 2, "\\V[1]"] : ["", 0, 0, 2, "MV 不读取名称"]),
            JsCommand(401, "名前は変数。"), JsCommand(231, 1, "Harbor", 0, 1, 3, 4, 100, 100, 255, 0),
            JsCommand(231, 2, "Other", 0, 0, 0, 0, 100, 100, 255, 0),
            JsCommand(241, JsAudio("Journey")), JsCommand(250, JsAudio("Signal")),
            mz ? JsCommand(357, "Custom", "playVoice", "", new { name = "Signal" }) : JsCommand(356, "playVoice Signal"),
            JsCommand(401, "孤立した行。"), JsCommand(0),
        ];
        WriteJson(folder, JsonMap, new
        {
            displayName = "暁港", note = "検査", data = new int[6], width = 1, height = 1,
            events = new object?[] { null, new { id = 1, name = "灯台", pages = new[] { new { list } } } },
        });
        WriteJson(folder, "www/data/CommonEvents.json", new object?[]
        {
            null, new { id = 1, name = "出発", trigger = 0, switchId = 1,
                list = new[] { JsCommand(101, mz ? ["", 0, 0, 2, ""] : ["", 0, 0, 2]), JsCommand(401, "出航します。"), JsCommand(0) } },
        });
        foreach (string path in new[] { "www/img/pictures/Harbor.png", "www/img/faces/Portrait.png",
            "www/img/titles1/Heading.png", "www/img/battlebacks1/Deck.png", "www/Graphics/Pictures/Harbor.png" })
            Write(folder, path, Pixel);
        Write(folder, "www/img/pictures/Other.bmp", Bitmap);
        Write(folder, "www/audio/bgm/Opening.ogg", Vorbis);
        Write(folder, "www/audio/bgm/Journey.ogg", Vorbis);
        Write(folder, "www/audio/se/Signal.ogg", Vorbis);
    }

    private static void CreateVxGame(string folder, bool ace)
    {
        string ext = ace ? "rvdata2" : "rvdata";
        Write(folder, "Data/System." + ext, Dump(Ruby("RPG::System", ("title1_name", "Heading"),
            ("title_bgm", Audio("Opening", "RPG::BGM")), ("battle_bgm", Audio("", "RPG::BGM")),
            ("battleback2_name", "Tiles"), ("start_map_id", 1))));
        Write(folder, "Data/MapInfos." + ext, Dump(new Dictionary<int, object?> { [1] = MapInfo("扉") }));
        Write(folder, "Data/Map001." + ext,
            Dump(Map(Command(101, "ActorGrid", 3, 0, 2), Command(401, "扉を開けた。"), Command(0))));
        Write(folder, "Graphics/Faces/ActorGrid.png", Pixel);
        Write(folder, "Graphics/Titles1/Heading.png", Pixel);
        Write(folder, "Graphics/Battlebacks2/Tiles.png", Pixel);
        Write(folder, "Audio/BGM/Opening.wav", Wave);
    }

    private static object JsAudio(string name) => new { name, volume = 90, pitch = 100, pan = 0 };
    private static object JsCommand(int code, params object[] parameters) => JsNestedCommand(0, code, parameters);
    private static object JsNestedCommand(int indent, int code, params object[] parameters) => new { code, indent, parameters };
    private static void WriteJson(string folder, string path, object value) =>
        Write(folder, path, JsonSerializer.SerializeToUtf8Bytes(value, DataJson.LineOptions));

    private static RubyObject MapInfo(string name) =>
        Ruby("RPG::MapInfo", ("name", name), ("parent_id", 0), ("order", 1));
    private static RubyObject Map(params RubyObject[] list) =>
        Ruby("RPG::Map", ("width", 1), ("height", 1), ("tileset_id", 1),
            ("data", new RubyPayload("Table", Convert.FromHexString("0300000001000000010000000300000003000000000000000000"))),
            ("events", new Dictionary<int, object?>
        {
            [7] = Ruby("RPG::Event", ("id", 7), ("name", "橋係"), ("x", 0), ("y", 0), ("pages", new object?[]
            {
                Ruby("RPG::Event::Page", ("list", list)),
            })),
        }));
    private static RubyObject Common(int id, string name, params RubyObject[] list) =>
        Ruby("RPG::CommonEvent", ("id", id), ("name", name), ("trigger", 0), ("switch_id", 1), ("list", list));
    private static RubyObject Command(int code, params object[] values) => NestedCommand(0, code, values);
    private static RubyObject NestedCommand(int indent, int code, params object[] values) =>
        Ruby("RPG::EventCommand", ("code", code), ("indent", indent), ("parameters", values));
    private static RubyObject Audio(string name, string type = "RPG::AudioFile") =>
        Ruby(type, ("name", name), ("volume", 90), ("pitch", 100));
    private static RubyObject Ruby(string className, params (string Key, object? Value)[] properties) => new(className, properties);
    private sealed record RubyObject(string ClassName, (string Key, object? Value)[] Properties);
    private sealed record RubyPayload(string ClassName, byte[] Data);

    private static byte[] Dump(object? root)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write(new byte[] { 4, 8 });
        var symbols = new Dictionary<string, int>(StringComparer.Ordinal);
        Value(root);
        return output.ToArray();

        void Value(object? value)
        {
            switch (value)
            {
                case null:
                    Tag('0');
                    break;
                case int number:
                    Tag('i');
                    Fixnum(number);
                    break;
                case string literal:
                    Tag('"');
                    String(literal);
                    break;
                case RubyObject item:
                    Tag('o');
                    Symbol(item.ClassName);
                    Fixnum(item.Properties.Length);
                    foreach (var (key, member) in item.Properties)
                    {
                        Symbol("@" + key);
                        Value(member);
                    }
                    break;
                case RubyPayload payload:
                    Tag('u');
                    Symbol(payload.ClassName);
                    Fixnum(payload.Data.Length);
                    writer.Write(payload.Data);
                    break;
                case Dictionary<int, object?> entries:
                    Tag('{');
                    Fixnum(entries.Count);
                    foreach (var (key, member) in entries)
                    {
                        Value(key);
                        Value(member);
                    }
                    break;
                case object?[] array:
                    Tag('[');
                    Fixnum(array.Length);
                    foreach (var member in array) Value(member);
                    break;
                default:
                    throw new InvalidDataException("未定义的 Marshal 测试值。");
            }
        }
        void Symbol(string symbol)
        {
            if (symbols.TryGetValue(symbol, out int index))
            {
                Tag(';');
                Fixnum(index);
                return;
            }
            symbols.Add(symbol, symbols.Count);
            Tag(':');
            String(symbol);
        }
        void String(string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            Fixnum(bytes.Length);
            writer.Write(bytes);
        }
        void Fixnum(int value)
        {
            if (value == 0) writer.Write((byte)0);
            else if (value is > 0 and < 123) writer.Write((byte)(value + 5));
            else if (value is >= 123 and <= 255) { writer.Write((byte)1); writer.Write((byte)value); }
            else if (value is > 255 and <= ushort.MaxValue) { writer.Write((byte)2); writer.Write((ushort)value); }
            else throw new InvalidDataException("超出测试用 Marshal 整数范围。");
        }
        void Tag(char value) => writer.Write((byte)value);
    }

    private static byte[] DeepMarshal()
    {
        var data = new List<byte> { 4, 8 };
        for (int i = 0; i < 90; i++) data.AddRange([(byte)'[', 6]);
        data.Add((byte)'0');
        return data.ToArray();
    }

    private static void WriteRgssad(string path, params (string Name, byte[] Payload)[] entries)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RGSSAD\0\x01"u8);
        uint key = 0xdead_cafe;
        foreach (var (name, payload) in entries)
        {
            byte[] filename = Encoding.UTF8.GetBytes(name.Replace('/', '\\'));
            writer.Write((uint)filename.Length ^ key);
            key = Next(key);
            foreach (byte b in filename)
            {
                writer.Write((byte)(b ^ key));
                key = Next(key);
            }
            writer.Write((uint)payload.Length ^ key);
            key = Next(key);
            uint payloadKey = key;
            for (int i = 0; i < payload.Length; i++)
            {
                writer.Write((byte)(payload[i] ^ (payloadKey >> (8 * (i % 4)))));
                if (i % 4 == 3) payloadKey = Next(payloadKey);
            }
        }
        static uint Next(uint key) => unchecked(key * 7 + 3);
    }

    private static void Write(string folder, string path, byte[] content)
    {
        string file = Path.Combine(folder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, content);
    }

    private static ProjectSession Extract(string root, string label, Action<string> create)
    {
        string folder = Path.Combine(root, label, "游戏");
        create(folder);
        var candidate = new GameScanner().Scan(folder).Candidates.SingleOrDefault(item => item.EngineId == "rgss" && item.CanExtract);
        Require(candidate != null, "目录没有可提取的 RPG Maker 入口。");
        return new ExtractionService().Extract(candidate!, Path.Combine(root, label, "导出"));
    }

    private static AssetRecord Member(ProjectSession project, string path) =>
        project.Assets.Single(asset => MatchesMember(asset, path));

    private static bool MatchesMember(AssetRecord asset, string path) =>
        string.Equals(
            (asset.ArchiveMember ?? asset.OriginalName ?? asset.Name).Replace('\\', '/'), path, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(asset.Package.Replace('\\', '/'), path, StringComparison.OrdinalIgnoreCase);

    private static void AssertUse(ProjectSession project, IReadOnlyList<ScriptResourceUse> uses, string path, string category, string command)
    {
        var asset = Member(project, path);
        Require(uses.Any(use => use.AssetId == asset.Id && use.Category == category &&
            use.Operation.Contains(command, StringComparison.Ordinal) && use.ByteOffset >= 0) &&
            asset.BrowseCategory == category && asset.CategoryEvidence.Contains(command, StringComparison.Ordinal),
            "缺少已核验的分类调用证据 · " + path + " · " + command);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}

using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class LiveMakerAudioRoleTests
{
    private const string Package = "data.exe";
    private const string TextPage = "scene.lsb";
    private const string BoxPage = "create.lsb";
    private const string HandlerPage = "system/on-event.lsb";

    internal static void Run(string root, Action<string, Action> test)
    {
        test("LiveMaker Sound 的 SE 对象和系统音量可证明直接音效调用", () =>
        {
            var project = Project(root, "LSB直接音效");
            var known = Audio(project, "sound/001.wav");
            var unknown = Audio(project, "sound/002.wav");
            var unresolved = Audio(project, "sound/003.wav");
            var script = AddScript(project, TextPage, [
                Command(0x2A, 10, 0, Literal("SE"), Literal(known.Name), Variable("StatusSEVolume")),
                Command(0x2A, 11, 0, Literal("SE"), Literal(unknown.Name), Variable("otherVolume")),
                Command(0x2A, 12, 0, Literal("SE"), Variable(unresolved.Name), Variable("StatusSEVolume")),
                Command(0x37, 13, 0, Literal(unknown.Name)),
                Command(0x2A, 14, 0, Literal("SE"), Literal(unknown.Name), Variable("StatusSEVolume"), muted: true),
            ]);
            ParseAndClassify(project);

            Check(known.BrowseCategory == "音效" && known.CategoryEvidence.Contains("PR_SOURCE", StringComparison.Ordinal) &&
                  known.CategoryEvidence.Contains(script.Id, StringComparison.Ordinal), "直接音效缺少声音命令与位置证据。");
            Check(unknown.BrowseCategory == "其他音频" && unresolved.BrowseCategory == "其他音频",
                "任意声音对象、动态来源、静音命令或 MediaPlay 的对象名被当成了素材调用。");
        });

        test("LiveMaker PLAYSND 按已核验的消息事件分发分类且保留冲突", () =>
        {
            var project = Project(root, "LSB事件音轨");
            var music = Audio(project, "サウンド/clips/001.wav");
            var effect = Audio(project, "サウンド/clips/002.wav");
            var voiceChannel = Audio(project, "サウンド/clips/003.wav");
            var mixed = Audio(project, "サウンド/clips/004.wav");
            var control = Audio(project, "サウンド/clips/005.wav");
            var foreign = Audio(project, music.Name, "other.exe");
            var creator = AddScript(project, BoxPage, CreateBox("Message"));
            var handler = AddScript(project, HandlerPage, StandardHandler());
            var scene = AddScript(project, TextPage, [CallCreator(), Text(8, "Message", [
                Event(@"clips\001.wav", "BGM2"),
                Event(@"サウンド\clips\002.wav", "SE2"),
                Event(@"clips\003.wav", "VOICE"),
                Event(@"clips\004.wav", "BGM"),
                Event(@"clips\004.wav", "SE"),
                Event(@"?clips\005.wav", "SE"),
                Event(@"clips\005.wav", "SE") + "\r\nextra",
                Event(@"clips\005.wav", "SE").TrimStart('\u0001'),
            ], [Event(@"clips\001.wav", "BGM2"), Event(@"サウンド\clips\002.wav", "SE2")])]);
            ParseAndClassify(project);

            Check(music.BrowseCategory == "音乐" && effect.BrowseCategory == "音效",
                "编译后 PLAYSND 的 BGM2 或 SE2 通道未产生静态用途证据。");
            Check(mixed.BrowseCategory == "其他音频" && mixed.CategoryEvidence.Contains("BGM", StringComparison.Ordinal) &&
                mixed.CategoryEvidence.Contains("SE", StringComparison.Ordinal), "同一轨道的音乐和音效用途没有保留冲突。");
            var uses = (project.Document.ScriptResourceUses ?? []).Where(use => use.AssetId == music.Id).ToArray();
            Check(uses.Length == 1 && uses[0].ScriptId == scene.Id && uses[0].ByteOffset > 0 &&
                uses[0].SupportingScriptId == handler.Id && uses[0].AdditionalSupportingScriptIds?.Contains(creator.Id) == true,
                "证据缺少实际字形、消息框创建或事件脚本。");
            Check(voiceChannel.BrowseCategory == "其他音频" && control.BrowseCategory == "其他音频" &&
                foreign.BrowseCategory == "其他音频", "运行通道、动态表达式、坏事件或跨包同路径产生了用途绑定。");
            Check(project.Lines.Count == 2 && project.Lines.All(line => line.VoicePaths.Count == 0 && line.VoiceCall is null),
                "附带语音通道的事件被当成单句对白录音。");
            var textIndex = File.ReadAllLines(Path.Combine(project.Root, "文本", "台词与原语音.jsonl"));
            Check(PageAudio(textIndex[0]).SequenceEqual(new[] { music.Id, effect.Id, mixed.Id, mixed.Id }) &&
                  PageAudio(textIndex[1]).SequenceEqual(new[] { music.Id, effect.Id }),
                "页面音频证据未保留同页事件的物理顺序，或混入了另一页、无效事件或语音候选。");

            File.AppendAllText(handler.RawPath, "modified");
            ResourceGroups.Apply(project);
            Check(music.BrowseCategory == "其他音频" && effect.BrowseCategory == "其他音频",
                "事件脚本更改后仍信任旧调用证据。");
        });

        test("LiveMaker PLAYSND 只接受消息框实际配置的同包事件脚本", () =>
        {
            var project = Project(root, "LSB事件分发边界");
            var asset = Audio(project, "サウンド/clips/001.wav");
            AddScript(project, BoxPage, CreateBox("Other"));
            AddScript(project, HandlerPage, StandardHandler());
            AddScript(project, TextPage, [CallCreator(), Text(8, "Message", [Event(@"clips\001.wav", "BGM")])]);
            ParseAndClassify(project);

            Check(asset.BrowseCategory == "其他音频", "不属于 TextIns 目标消息框的事件处理器产生了绑定。");
        });

        test("LiveMaker 迟建或无场景入口关系的消息框不会认证音轨", () =>
        {
            foreach (bool late in new[] { true, false })
            {
                var project = Project(root, "LSB消息框前置路径" + late);
                var asset = Audio(project, "サウンド/clips/001.wav");
                AddScript(project, HandlerPage, StandardHandler());
                var text = Text(8, "Message", [Event(@"clips\001.wav", "BGM")]);
                if (late)
                    AddScript(project, TextPage, [text, CreateBox("Message")[1]]);
                else
                {
                    AddScript(project, BoxPage, CreateBox("Message"));
                    AddScript(project, "unrelated.lsb", [CallCreator()]);
                    AddScript(project, TextPage, [text]);
                }
                ParseAndClassify(project);
                Check(asset.BrowseCategory == "其他音频", "未在显示前建立的消息框获得了回调用途证据。");
            }
        });

        test("LiveMaker PLAYSND 拒绝提前退出和覆盖路径的通道临时值", () =>
        {
            foreach (bool earlyReturn in new[] { true, false })
            {
                var project = Project(root, "LSB事件处理器数据流" + earlyReturn);
                var asset = Audio(project, "サウンド/clips/001.wav");
                var handler = StandardHandler(overwriteSource: !earlyReturn);
                if (earlyReturn)
                {
                    var stop = Command(0x06, 40, 1, Expression(Move("____arg", writer =>
                    {
                        writer.Write((byte)3);
                        writer.Write((byte)1);
                    })));
                    handler = [handler[0], stop, ..handler[1..]];
                }
                AddScript(project, HandlerPage, handler);
                AddScript(project, BoxPage, CreateBox("Message"));
                AddScript(project, TextPage, [CallCreator(), Text(8, "Message", [Event(@"clips\001.wav", "BGM")])]);
                ParseAndClassify(project);
                Check(asset.BrowseCategory == "其他音频", "退出或被覆盖的来源产生了播放证据。");
            }
        });
    }

    private static byte[][] CreateBox(string target) =>
    [
        Command(0x03, 0, 0, Bytes(writer => TextField(writer, "Start"))),
        Command(0x0A, 1, 0, Literal(target), Literal(@"system\on-event.lsc")),
    ];

    private static byte[] CallCreator() => Command(0x05, 1, 0, Bytes(writer =>
    {
        TextField(writer, BoxPage);
        writer.Write(0); // Destination label
        TextField(writer, ""); // Result variable
        writer.Write(Expression(Move("____arg", operand =>
        {
            operand.Write((byte)3);
            operand.Write((byte)1);
        })));
        writer.Write(0); // Arguments
    }));

    private static byte[][] StandardHandler(bool overwriteSource = false)
    {
        const string prefix = "サウンド\\";
        const string source = "source";
        string channel = overwriteSource ? source : "channel";
        return
        [
            Command(0x00, 4, 0, Expression(
                Move("eventName", Str("PLAYSND")), Param(0, "event"),
                Op(0x0C, "equal", Var("event"), Var("eventName")), Move("____arg", Var("equal")))),
            Command(0x0E, 5, 1, Expression(Param(1, "parameter"), Move(source, Var("parameter")))),
            Command(0x00, 6, 1, Expression(
                Move("empty", Str("")),
                Move("directory", Str(prefix)),
                Function(0x4A, "upper", Var(source)),
                Function(0x0F, "position", Var("directory"), Var("upper")),
                Function(0x4D, "extension", Var(source)),
                Op(0x0C, "absent", Var("position"), Int(0)),
                Op(0x14, "ext", Var("extension"), Var("empty")),
                Op(0x08, "both", Var("ext"), Var("absent")),
                Move("____arg", Var("both")))),
            Command(0x0E, 7, 2, Expression(
                Move("directory", Str(prefix)),
                Op(0x13, "prefixed", Var("directory"), Var(source)), Move(source, Var("prefixed")))),
            Command(0x2A, 8, 1, Expression(Param(2, channel), Move("____arg", Var(channel))),
                Variable(source), Variable("volume")),
        ];
    }

    private static ProjectSession Project(string root, string name)
    {
        string output = Path.Combine(root, name);
        Directory.CreateDirectory(output);
        return new()
        {
            Root = output,
            Document = new()
            {
                Engine = "LiveMaker",
                SourceRoot = output,
                PackageCoverage =
                [
                    new() { Source = Package, Format = "DAT/vf", DirectoryReadable = true },
                    new() { Source = "other.exe", Format = "DAT/vf", DirectoryReadable = true }
                ]
            }
        };
    }

    private static AssetRecord AddScript(ProjectSession project, string name, byte[][] commands)
    {
        byte[] bytes = Bytes(writer =>
        {
            writer.Write(116);
            writer.Write((byte)1);
            const int width = 5;
            writer.Write(61);
            writer.Write(width);
            // MesNew Name + PR_ONNOTIFY, Sound Name + PR_SOURCE + PR_VOLUME.
            var table = new byte[61 * width];
            table[0x0A * width] = 0x01;
            table[0x0A * width + 4] = 0x02;
            table[0x2A * width] = 0x05;
            table[0x2A * width + 3] = 0x10;
            writer.Write(table);
            writer.Write(commands.Length);
            foreach (byte[] command in commands) writer.Write(command);
        });
        return AddAsset(project, name, "script", "剧情脚本", bytes, Package);
    }

    private static AssetRecord Audio(ProjectSession project, string name, string package = Package) =>
        AddAsset(project, name, "audio", "其他音频", DemoData.Tone(), package);

    private static AssetRecord AddAsset(ProjectSession project, string member, string kind, string category,
        byte[] bytes, string package)
    {
        int ordinal = project.Assets.Count;
        string raw = Path.Combine(project.Root, $"payload-{ordinal}{Path.GetExtension(member)}");
        File.WriteAllBytes(raw, bytes);
        var asset = new AssetRecord
        {
            Id = $"{package}:{member}", Package = package, Name = member, OriginalName = member, ArchiveMember = member,
            ArchiveIndex = ordinal, Kind = kind, Category = category, RawPath = raw, Sha256 = SafeFiles.HashFile(raw),
            DecodedSize = bytes.Length, PreviewPath = kind == "audio" ? raw : "",
        };
        project.Assets.Add(asset);
        var coverage = project.Document.PackageCoverage.Single(row => row.Source == package);
        coverage.DirectoryEntries++;
        coverage.Exported++;
        return asset;
    }

    private static void ParseAndClassify(ProjectSession project)
    {
        var report = ProjectTextService.Run(project, buildVoiceIndex: false);
        Check(report.Errors.Count == 0 && report.ParsedScripts == project.Assets.Count(asset => asset.Kind == "script"),
            $"构造脚本未通过字节边界核验：{string.Join(", ", report.Errors)}");
        ResourceGroups.Apply(project);
    }

    private static string Event(string source, string channel) =>
        $"\u0001PLAYSND\r\n{source}\r\n{channel}\r\nNORMAL\r\n1000\r\n0";

    private static string[] PageAudio(string row)
    {
        using var json = JsonDocument.Parse(row);
        return json.RootElement.TryGetProperty("nativePageAudioEvents", out var proof)
            ? proof.EnumerateArray().Select(item => item.GetProperty("assetId").GetString()!).ToArray() : [];
    }

    private static byte[] Text(int line, string target, string[] events, string[]? followingPage = null)
    {
        byte[] word = Bytes(writer =>
        {
            writer.Write("TpWord102"u8);
            writer.Write(0);
            writer.Write(events.Length + 1 + (followingPage is null ? 0 : followingPage.Length + 2));
            WritePage(events, 'A');
            if (followingPage is not null)
            {
                writer.Write((byte)0x03);
                writer.Write((byte)1);
                WritePage(followingPage, 'B');
            }

            void WritePage(string[] pageEvents, char letter)
            {
                foreach (string value in pageEvents)
                {
                    writer.Write((byte)0x06);
                    TextField(writer, value);
                }
                writer.Write((byte)1);
                writer.Write(0); // Link
                writer.Write(0); // Speed
                writer.Write((ushort)letter);
                writer.Write(0); // Style
            }
        });
        return Bytes(writer =>
        {
            Header(writer, 0x14, line, 0, false);
            writer.Write(word.Length);
            writer.Write(word);
            writer.Write(Literal(target));
            for (int i = 0; i < 3; i++) writer.Write(0);
        });
    }

    private static byte[] Command(byte opcode, int line, int indent, params byte[][] fields) =>
        Command(opcode, line, indent, fields, muted: false);

    private static byte[] Command(byte opcode, int line, int indent, byte[] first, byte[] second, byte[] third, bool muted) =>
        Command(opcode, line, indent, [first, second, third], muted);

    private static byte[] Command(byte opcode, int line, int indent, byte[][] fields, bool muted) => Bytes(writer =>
    {
        Header(writer, opcode, line, indent, muted);
        foreach (var field in fields) writer.Write(field);
    });

    private static void Header(BinaryWriter writer, byte opcode, int line, int indent, bool muted)
    {
        writer.Write(opcode);
        writer.Write(indent);
        writer.Write(muted);
        writer.Write(false);
        writer.Write(line);
    }

    private static byte[] Literal(string value) => Expression(Move("____arg", Str(value)));
    private static byte[] Variable(string value) => Expression(Move("____arg", Var(value)));
    private static byte[] Expression(params Action<BinaryWriter>[] operations) => Bytes(writer =>
    {
        writer.Write(operations.Length);
        foreach (var operation in operations) operation(writer);
    });
    private static Action<BinaryWriter> Param(int index, string result) => Op(0x0A, result, Var("@ParamStr"), Int(index));
    private static Action<BinaryWriter> Move(string result, Action<BinaryWriter> value) => Op(0x01, result, value);
    private static Action<BinaryWriter> Op(byte opcode, string result, params Action<BinaryWriter>[] operands) =>
        Operation(opcode, result, null, operands);
    private static Action<BinaryWriter> Function(byte function, string result, params Action<BinaryWriter>[] operands) =>
        Operation(0x0B, result, function, operands);
    private static Action<BinaryWriter> Operation(byte opcode, string result, byte? function, Action<BinaryWriter>[] operands) => writer =>
    {
        writer.Write(opcode);
        TextField(writer, result);
        writer.Write(operands.Length);
        if (function.HasValue) writer.Write(function.Value);
        foreach (var operand in operands) operand(writer);
    };
    private static Action<BinaryWriter> Var(string value) => StringOperand(0, value);
    private static Action<BinaryWriter> Str(string value) => StringOperand(4, value);
    private static Action<BinaryWriter> StringOperand(byte kind, string value) => writer =>
    {
        writer.Write(kind);
        TextField(writer, value);
    };
    private static Action<BinaryWriter> Int(int value) => writer =>
    {
        writer.Write((byte)1);
        writer.Write(value);
    };
    private static void TextField(BinaryWriter writer, string value)
    {
        byte[] bytes = DataJson.Japanese.GetBytes(value);
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static byte[] Bytes(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        write(writer);
        return stream.ToArray();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}

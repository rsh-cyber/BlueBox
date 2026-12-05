using System.Buffers.Binary;
using System.IO;
using System.Text;
using BlueBox.Core;

internal static partial class YurisScenarioTests
{
    private const int Version = 494;
    private const string SchemaMember = "ysbin/ysc.ybn";
    private const string MainMember = "ysbin/yst00000.ybn";
    private const string XorMember = "ysbin/yst00001.ybn";
    private const string Picture = "opaque/r11.png";
    private const string Music = "opaque/r12.wav";
    private const string AdjacentSound = "opaque/r13.wav";
    private const string InvalidAudio = "opaque/r14.wav";
    private const string MissingAudio = "opaque/r15.wav";
    private const string UncalledPicture = "opaque/r16.png";
    private const byte End = 0, NativeString = 1, LoadImage = 2, LoadSound = 3, RenderExpression = 4, SetVariable = 5;
    private const uint Key = 0x30731B78;
    private static readonly byte[] Pixel = Convert.FromHexString(
        "89504E470D0A1A0A0000000D49484452000000010000000108060000001F15C48900000010494441547801010500FAFF00102040FF02240170BFDDC4D80000000049454E44AE426082");
    private static readonly byte[] Wave = Convert.FromHexString(
        "524946462800000057415645666D74201000000001000100401F0000401F000001000800646174610400000080828780");

    internal static void Run(string root, Action<string, Action> test)
    {
        test("YU-RIS 从 YPF 读取明文和四字节 XOR 的 YSTB 文案并定位 YSTL 源脚本", () =>
        {
            var project = Extract(root, "ystb-text", CreateGame);
            ProjectTextService.Run(project);

            var lines = project.Lines.ToDictionary(line => line.Original, StringComparer.Ordinal);
            Require(lines.Count == 3 && lines.ContainsKey("明文の台詞。") && lines.ContainsKey("静的な式の表示。") &&
                lines.ContainsKey("暗号化された台詞。"), "YSTB 未按已核验的指令和操作数读取静态文案。");
            var plain = lines["明文の台詞。"];
            var xor = lines["暗号化された台詞。"];
            Require(plain.ScriptOffset == 44 && plain.SourceLine == 10 && plain.NativeSection == "script/room.yst" &&
                xor.SourceLine == 20 && xor.NativeSection == "script/next.yst" &&
                xor.NativeSectionEvidence?.Contains("YSTL", StringComparison.Ordinal) == true,
                "YSTB 源行、指令字节位置或原始脚本分段证据错误。");
        });

        test("YU-RIS 资源调用核验真实载荷并在旧项目升级后幂等整理", () =>
        {
            var project = Extract(root, "ystb-roles", CreateGame);
            var raw = project.Assets.ToDictionary(asset => asset.Id, asset => SafeFiles.HashFile(asset.RawPath));
            ProjectTextService.Run(project);
            var result = ProjectOrganizer.Run(project);

            var uses = project.Document.ScriptResourceUses ?? [];
            var picture = Member(project, Picture);
            var music = Member(project, Music);
            Require(picture.BrowseCategory == "场景图像" && picture.CategoryEvidence.Contains("CG", StringComparison.Ordinal) &&
                music.BrowseCategory == "音乐" && music.CategoryEvidence.Contains("SOUND", StringComparison.Ordinal),
                "CG.FILE 和 SOUND 的静态用途证据未进入整理结果。");
            var schemaId = Member(project, SchemaMember).Id;
            Require(uses.Where(use => use.AssetId == picture.Id || use.AssetId == music.Id).Count(use =>
                use.SupportingScriptId == schemaId || use.AdditionalSupportingScriptIds?.Contains(schemaId) == true) == 2 &&
                uses.All(use => use.Reference != InvalidAudio && use.Reference != MissingAudio && use.Reference != UncalledPicture),
                "资源用途缺少同项目 YSCM 指令证明，或收录了坏载荷、缺失路径或未调用图像。");
            Require(result.ConfirmedVoice == 0 && project.Lines.All(line => line.VoicePaths.Count == 0) &&
                uses.All(use => use.AssetId != Member(project, AdjacentSound).Id || use.Category != "语音"),
                "普通相邻 SOUND 指令被误写成逐句配音。");

            string manifest = Path.Combine(project.Root, ProjectOrganizer.Folder, "资源清单.jsonl");
            string before = SafeFiles.HashFile(manifest);
            project.Document.NativeScenarioRevision = 0;
            project.Document.ScriptResourceUses = null;
            DataJson.Save(Path.Combine(project.Root, "bluebox.project.json"), project.Document);
            var reopened = ProjectRepository.Open(project.Root);
            Require(ProjectTextService.NeedsVoiceUpgrade(reopened), "旧 YPF 项目没有触发静态脚本证据升级。");
            ProjectTextService.Run(reopened);
            ProjectOrganizer.Run(reopened);
            var roundTrip = ProjectRepository.Open(project.Root);
            ProjectOrganizer.Run(roundTrip);
            Require(!ProjectTextService.NeedsVoiceUpgrade(roundTrip) && SafeFiles.HashFile(manifest) == before &&
                roundTrip.Assets.All(asset => SafeFiles.HashFile(asset.RawPath) == raw[asset.Id]),
                "重开、升级和重复整理改变了脚本证据清单或原件载荷。");
        });

        test("YU-RIS 拒绝越界参数、未知版本、混合加密与不合法的文本编码", () =>
        {
            var project = Extract(root, "ystb-invalid", folder =>
            {
                byte[] damaged = Script(Version, 0, new(NativeString, 2, Word("文字が漏れてはいけない。")),
                    new(NativeString, 3, Word("末尾の検査。")), new(End, 4));
                Put(damaged, 32 + 12 + 12 + 8, 0x7fff_ffff);
                byte[] mixed = Script(Version, Key, new(NativeString, 1, Word("独立セクションの暗号。")), new(End, 2));
                mixed[32 + 8 + 12] = (byte)(Key & 0xff);
                byte[] badText = Script(Version, 0, new(NativeString, 1, new Operand(0, 0, [0x81])), new(End, 2));
                WriteArchive(folder,
                    (SchemaMember, Schema()), ("ysbin/yst00002.ybn", damaged), ("ysbin/yst00003.ybn", mixed),
                    ("ysbin/yst00004.ybn", Script(980, 0, new(NativeString, 1, Word("未知版。")), new(End, 2))),
                    ("ysbin/yst00005.ybn", badText), ("ysbin/yst00006.ybn", [0xFE, 0x14, 0x91, 0x32, 0x75]),
                    ("ysbin/yst00007.ybn", Script(Version, 0, new(NativeString, 1, Word("有効な別ファイル。")), new(End, 2))));
            });
            var report = ProjectTextService.Run(project);
            Require(project.Lines.Select(line => line.Original).SequenceEqual(["有効な別ファイル。"]) &&
                report.FailedScripts >= 5 && report.Pending.Concat(report.Errors).Any(reason => reason.Contains("980", StringComparison.Ordinal)),
                "坏表、未知变体或不自洽的加密脚本泄露了文案，或未保留待核原因。");
        });

        test("YU-RIS 同一引擎路径和同目录 YSCM 有冲突时不生成证据", () =>
        {
            var ambiguousMedia = Extract(root, "ystb-ambiguous-media", folder =>
            {
                CreateGame(folder);
                File.Move(Path.Combine(folder, "resource.data"), Path.Combine(folder, "part.ypf"));
                WriteArchive(folder, (Picture, Pixel));
            });
            ProjectTextService.Run(ambiguousMedia);
            var duplicateImages = ambiguousMedia.Assets.Where(asset => (asset.OriginalName ?? asset.Name).Replace('\\', '/') == Picture).ToArray();
            var uses = ambiguousMedia.Document.ScriptResourceUses ?? [];
            Require(duplicateImages.Length == 2 && duplicateImages.All(asset => uses.All(use => use.AssetId != asset.Id)),
                "跨 YPF 重名资源被擅自选作脚本引用对象。");

            var ambiguousSchema = Extract(root, "ystb-ambiguous-schema", folder =>
            {
                CreateGame(folder);
                File.Move(Path.Combine(folder, "resource.data"), Path.Combine(folder, "part.ypf"));
                WriteArchive(folder, (SchemaMember, Schema("CUSTOM")));
            });
            var report = ProjectTextService.Run(ambiguousSchema);
            Require(ambiguousSchema.Lines.Count == 0 && (ambiguousSchema.Document.ScriptResourceUses?.Count ?? 0) == 0 &&
                report.Pending.Concat(report.Errors).Any(reason => reason.Contains("YSCM", StringComparison.Ordinal)),
                "冲突的同目录指令表被擅自选作 YSTB 解释依据。");
        });

        test("YU-RIS 仅用同版 YSLB 中经索引和哈希核验的标号划分场景", () =>
        {
            var project = Extract(root, "ystb-labels", folder =>
            {
                byte[] labels = LabelList("ROOM.OPEN", 1, "ROOM.CLOSE", 2);
                WriteArchive(folder, (SchemaMember, Schema()), ("ysbin/yst_list.ybn", ScriptList(("script/room.yst", 2))),
                    ("ysbin/ysl.ybn", labels), (MainMember, Script(Version, 0,
                        new(NativeString, 2, Word("説明。")), new(NativeString, 5, Word("場面一。")),
                        new(NativeString, 11, Word("場面二。")), new(End, 12))));
            });
            ProjectTextService.Run(project);
            Require(project.Lines.Select(line => line.NativeSection).SequenceEqual([
                    "script/room.yst", "script/room.yst · ROOM.OPEN", "script/room.yst · ROOM.CLOSE"]) &&
                project.Lines.Skip(1).All(line => line.NativeSectionEvidence?.Contains("YSLB", StringComparison.Ordinal) == true),
                "YSLB 未沿相应指令边界划分场景。");

            var damaged = Extract(root, "ystb-labels-damaged", folder =>
            {
                byte[] labels = LabelList("ROOM.OPEN", 0, "ROOM.CLOSE", 1);
                labels[12 + 256 * 4 + 1] ^= 0x1;
                WriteArchive(folder, (SchemaMember, Schema()), ("ysbin/yst_list.ybn", ScriptList(("script/room.yst", 2))),
                    ("ysbin/ysl.ybn", labels), (MainMember, Script(Version, 0,
                        new(NativeString, 2, Word("安全な本文。")), new(NativeString, 3, Word("安全な続き。")), new(End, 11))));
            });
            var report = ProjectTextService.Run(damaged);
            Require(damaged.Lines.Count == 2 && damaged.Lines.All(line => line.NativeSection == "script/room.yst") &&
                report.Pending.Concat(report.Errors).Any(reason => reason.Contains("YSLB", StringComparison.Ordinal)),
                "损坏标号表影响了已核验的脚本正文或泄露了无效场景名。");
        });

        test("YU-RIS 四字节 XOR 可由操作数表起点复核，缺少 END 仍支持已核文案", () =>
        {
            var project = Extract(root, "ystb-xor-anchor", folder => WriteArchive(folder, (SchemaMember, Schema()),
                (MainMember, Script(Version, 0xa18f_65ce, new Instruction(NativeString, 7, Word("音のない風景。"))))));
            ProjectTextService.Run(project);
            Require(project.Lines.Count == 1 && project.Lines[0].Original == "音のない風景。" &&
                project.Lines[0].NativeSectionEvidence?.Contains("XOR", StringComparison.Ordinal) == true,
                "首个操作数从表达式表起点读取的 XOR 脚本没有经完整区段校验恢复。");
        });

        test("YU-RIS 同名 FILE 参数须由 YSCM 声明为字符串才能证明图像用途", () =>
        {
            var project = Extract(root, "ystb-param-type", folder => WriteArchive(folder, (SchemaMember, Schema(imagePathType: 1)),
                (MainMember, Script(Version, 0, new(LoadImage, 1, PushString(0, Picture)), new(End, 2))), (Picture, Pixel)));
            ProjectTextService.Run(project);
            Require((project.Document.ScriptResourceUses?.Count ?? 0) == 0, "数字类型的 FILE 声明被当作图像路径字段。");
        });
    }

    internal static void CreateGame(string folder)
    {
        byte[] plain = Script(Version, 0,
            new(LoadImage, 3, PushString(1, "LAYER"), PushString(0, Picture)),
            new(LoadSound, 4, PushString(1, "BGM"), PushString(0, Music)),
            new(LoadSound, 9, PushString(0, AdjacentSound), PushString(1, "CUSTOM")),
            new(NativeString, 10, Word("明文の台詞。")),
            new(RenderExpression, 11, PushString(0, "静的な式の表示。")),
            new(RenderExpression, 12, new Operand(0, 3, [0x48, 3, 0, 0x24, 0, 0])),
            new(SetVariable, 13, PushString(0, UncalledPicture)),
            new(LoadSound, 14, PushString(1, "BGM"), PushString(0, InvalidAudio)),
            new(LoadSound, 15, PushString(1, "BGM"), PushString(0, MissingAudio)),
            new(End, 16));
        byte[] xor = Script(Version, Key, new(NativeString, 20, Word("暗号化された台詞。")), new(End, 21));
        WriteArchive(folder, (SchemaMember, Schema()), ("ysbin/yst_list.ybn", ScriptList(("script/room.yst", 0), ("script/next.yst", 0))),
            (MainMember, plain), (XorMember, xor), (Picture, Pixel), (Music, Wave), (AdjacentSound, Wave.ToArray()),
            (InvalidAudio, "RIFF invalid"u8.ToArray()), (UncalledPicture, Pixel));
    }

    private sealed record Operand(ushort Id, byte Type, byte[] Value);
    private sealed record Instruction(byte Opcode, int Line, params Operand[] Operands);

    private static ProjectSession Extract(string root, string name, Action<string> fixture)
    {
        string folder = Path.Combine(root, name, "game");
        fixture(folder);
        var candidate = new GameScanner().Scan(folder).Candidates.Single(found => found.EngineId == "yuris" && found.CanExtract);
        return new ExtractionService().Extract(candidate, Path.Combine(root, name, "project"));
    }

    private static AssetRecord Member(ProjectSession project, string member) =>
        project.Assets.Single(asset => (asset.OriginalName ?? asset.Name).Replace('\\', '/') == member);

    private static byte[] Schema(string name = "WORD", byte imagePathType = 3)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("YSCM"u8);
        writer.Write(Version);
        writer.Write(6);
        writer.Write(0);
        Add("END");
        Add(name);
        Add("CG", "FILE", "ID");
        Add("SOUND", "FILE", "ID");
        Add("_");
        Add("STR", "$");
        writer.Write(new byte[37 + 256]);
        return stream.ToArray();

        void Add(string command, params string[] parameters)
        {
            AsciiZ(command);
            writer.Write((byte)parameters.Length);
            foreach (string parameter in parameters)
            {
                AsciiZ(parameter);
                writer.Write(command == "CG" && parameter == "FILE" ? imagePathType : (byte)3);
                writer.Write((byte)0);
            }
        }

        void AsciiZ(string value)
        {
            writer.Write(Encoding.ASCII.GetBytes(value));
            writer.Write((byte)0);
        }
    }

    private static byte[] ScriptList(params (string Path, int Labels)[] paths)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("YSTL"u8);
        writer.Write(Version);
        writer.Write(paths.Length);
        for (int index = 0; index < paths.Length; index++)
        {
            var path = Encoding.ASCII.GetBytes(paths[index].Path.Replace('/', '\\'));
            writer.Write(index);
            writer.Write(path.Length);
            writer.Write(path);
            writer.Write(0L);
            writer.Write(0);
            writer.Write(paths[index].Labels);
            writer.Write(0);
        }
        return stream.ToArray();
    }

    private static byte[] LabelList(string first, int firstPosition, string second, int secondPosition)
    {
        var rows = new[] { (first, firstPosition), (second, secondPosition) }
            .Select(pair => (Name: Encoding.ASCII.GetBytes(pair.Item1), Position: pair.Item2))
            .Select(row => (row.Name, row.Position, Hash: Murmur2(row.Name)))
            .OrderBy(row => row.Hash).ToArray();
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("YSLB"u8);
        writer.Write(Version);
        writer.Write(rows.Length);
        for (int index = 0; index < 256; index++) writer.Write(rows.Count(row => row.Hash >> 24 < index));
        foreach (var row in rows)
        {
            writer.Write((byte)row.Name.Length);
            writer.Write(row.Name);
            writer.Write(row.Hash);
            writer.Write(row.Position);
            writer.Write((ushort)0);
            writer.Write((ushort)0);
        }
        return stream.ToArray();
    }

    private static byte[] Script(int version, uint key, params Instruction[] instructions)
    {
        using var commands = new MemoryStream();
        using var arguments = new MemoryStream();
        using var values = new MemoryStream();
        using var numbers = new MemoryStream();
        using var commandWriter = new BinaryWriter(commands);
        using var argumentWriter = new BinaryWriter(arguments);
        using var numberWriter = new BinaryWriter(numbers);
        foreach (var instruction in instructions)
        {
            commandWriter.Write(instruction.Opcode);
            commandWriter.Write((byte)instruction.Operands.Length);
            commandWriter.Write((ushort)0);
            numberWriter.Write(instruction.Line);
            foreach (var operand in instruction.Operands)
            {
                argumentWriter.Write(operand.Id);
                argumentWriter.Write(operand.Type);
                argumentWriter.Write((byte)0);
                argumentWriter.Write(operand.Value.Length);
                argumentWriter.Write((int)values.Length);
                values.Write(operand.Value);
            }
        }

        byte[][] sections = [commands.ToArray(), arguments.ToArray(), values.ToArray(), numbers.ToArray()];
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write("YSTB"u8);
        writer.Write(version);
        writer.Write(instructions.Length);
        foreach (var section in sections) writer.Write(section.Length);
        writer.Write(0);
        foreach (byte[] section in sections)
        {
            for (int index = 0; index < section.Length; index++)
                section[index] ^= (byte)(key >> ((index % 4) * 8));
            writer.Write(section);
        }
        return output.ToArray();
    }

    private static Operand Word(string value) => new(0, 0, Japanese(value));

    private static Operand PushString(ushort id, string value, Encoding? encoding = null)
    {
        string quoted = "\"" + value + "\"";
        byte[] literal = encoding == null ? Japanese(quoted) : encoding.GetBytes(quoted);
        byte[] expression = new byte[literal.Length + 3];
        expression[0] = 0x4d;
        BinaryPrimitives.WriteUInt16LittleEndian(expression.AsSpan(1), (ushort)literal.Length);
        literal.CopyTo(expression, 3);
        return new(id, 3, expression);
    }

    private static byte[] Japanese(string value)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(932).GetBytes(value);
    }

    private static void WriteArchive(string folder, params (string Name, byte[] Data)[] entries)
    {
        YpfTests.WriteArchive(folder, 0x1ea, entries.Select(entry =>
        {
            string name = entry.Name.Replace('/', '\\');
            return new YpfTests.Row(name, (byte)(name.Length ^ 0xff), Murmur2(Encoding.ASCII.GetBytes(name)),
                entry.Data.Length, false, Convert.ToBase64String(entry.Data), Murmur2(entry.Data));
        }).ToArray());
    }

    private static uint Murmur2(ReadOnlySpan<byte> payload)
    {
        const uint multiplier = 0x5bd1e995;
        unchecked
        {
            uint hash = (uint)payload.Length;
            while (payload.Length >= 4)
            {
                uint word = BinaryPrimitives.ReadUInt32LittleEndian(payload) * multiplier;
                hash = hash * multiplier ^ (word ^ (word >> 24)) * multiplier;
                payload = payload[4..];
            }
            for (int index = 0; index < payload.Length; index++) hash ^= (uint)payload[index] << (index * 8);
            if (!payload.IsEmpty) hash *= multiplier;
            hash = (hash ^ (hash >> 13)) * multiplier;
            return hash ^ (hash >> 15);
        }
    }

    private static void Put(byte[] bytes, int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), value);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}

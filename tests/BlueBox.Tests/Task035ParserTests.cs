using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using BlueBox.Core;

internal static class Task035ParserTests
{
    private static readonly string[] Japanese = ["わたしはここで待っています。", "あなたも一緒に見にいきませんか？", "明日のことを話しましょう。"];
    private static readonly string[] English = ["I will wait for you here.", "Would you like to go with me?", "We can talk about it tomorrow."];
    private static readonly string[] Simplified = ["我会在这里等你。", "你要和我们一起过去吗？", "请说明天的事情。"];
    private static readonly string[] Traditional = ["我會在這裡等你。", "你要和我們一起過去嗎？", "請說明天的事情。"];

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-035 PSB v3 按全脚本核验日英简繁并保留非中文标记行", () =>
        {
            var project = Kirikiri(root, "psb-four-languages");
            var asset = Add(project, "script.xp3", "chapter.scn", Scenario(3, Japanese, English, Simplified, Traditional));
            Add(project, "script.xp3", "punctuation.scn", Scenario(3,
                [.. Japanese, "……"], [.. English, "……"], [.. Simplified, "……"], [.. Traditional, "……"]));

            Parse(project);
            var lines = project.Lines.Where(line => line.SourceScript == asset.Id).ToArray();
            Require(lines.Length == 3 && lines.All(line => line.Speaker == "原話者" && line.OriginalLanguage == "ja" &&
                line.PatchReadings?.Select(reading => reading.Language).SequenceEqual(["zh-Hans", "zh-Hant", "en"]) == true),
                "整份脚本未核验出主语和三个译文语种。");
            Require(lines[0].Translation == Simplified[0] && lines[0].ScriptVariants is { Count: 3 } &&
                lines[0].PatchReadings![0] is { Speaker: "Speaker 2", Location: "scenes[0].texts[0].slots[2]", Line: 1 } reading &&
                reading.Script == asset.Id && reading.Evidence.Contains("PSB slot 2", StringComparison.Ordinal),
                "首选中文、翻译说话人、原槽位或字段位置证据丢失。");
            Require(project.Lines.Single(line => line.Original == "……").PatchReadings?.Count == 3,
                "已核验槽位里的标点行被逐句猜语种或按相同字符串丢弃。");
        });

        test("TASK-035 PSB v2 双语槽位可按任意顺序核验", () =>
        {
            var project = Kirikiri(root, "psb-two-languages");
            // Slot 0 is the original even when its language is English.
            Add(project, "script.xp3", "chapter.scn", Scenario(2, English, Japanese));

            Parse(project);
            Require(project.Lines.Count == 3 && project.Lines.All(line => line.OriginalLanguage == "en" &&
                line.PatchReadings is [{ Language: "ja" }] && line.Translation.Length == 0),
                "固定位置语种假设覆盖了全脚本证据，或非中文进入了默认中文字段。");
        });

        test("TASK-035 PSB 的单语、过短、重复及稀疏槽位保守回退", () =>
        {
            var project = Kirikiri(root, "psb-unproved-languages");
            Add(project, "script.xp3", "mono.scn", Scenario(3, Japanese));
            Add(project, "script.xp3", "tiny.scn", Scenario(3, Japanese[..2], English[..2]));
            Add(project, "script.xp3", "same.scn", Scenario(3, Japanese, Japanese));
            Add(project, "script.xp3", "edited.scn", Scenario(3, Japanese,
                ["ここでちょっとだけ待つよ。", "あとで一緒に行ってみよう。", "きっと明日も話せるよ。"]));
            Add(project, "script.xp3", "sparse.scn", Scenario(3, Japanese, [English[0], "", ""]));

            Parse(project);
            Require(project.Lines.Count == 14 && project.Lines.Count(line => line.ScriptVariants is { Count: > 0 }) == 11 &&
                project.Lines.All(line => line.OriginalLanguage == null && line.PatchReadings == null && line.Translation.Length == 0),
                "未核验的槽位被升格，或原脚本版本回退被丢弃。");
        });

        test("TASK-035 PSB 并行法语和韩语保留为其他", () =>
        {
            var project = Kirikiri(root, "psb-other-languages");
            string[] french = ["Je vais vous attendre ici.", "Est-ce que tu veux venir avec moi ?", "Nous pouvons en parler demain."];
            string[] korean = ["나는 여기서 너를 기다릴게.", "나와 함께 가 보지 않을래?", "내일 이야기하면 돼."];
            Add(project, "script.xp3", "chapter.scn", Scenario(3, Japanese, french, korean));

            Parse(project);
            Require(project.Lines.Count == 3 && project.Lines.All(line => line.OriginalLanguage == "ja" &&
                line.PatchReadings is [{ Language: "other" }, { Language: "other" }] && line.Translation.Length == 0) &&
                project.Lines[0].PatchReadings!.Select(reading => reading.Text).SequenceEqual([french[0], korean[0]]),
                "已对齐的其他语种被当成英语，或同一语种分组吞掉了独立译文。");
        });

        test("TASK-035 PSB 成组显式语种表支持极短记录且受正文交叉校验", () =>
        {
            var project = Kirikiri(root, "psb-explicit-languages");
            var declared = Add(project, "script.xp3", "explicit.scn", ScenarioWithMetadata(3, ["ja", "en"], Japanese[..1], English[..1]));
            var conflicting = Add(project, "script.xp3", "wrong.scn", ScenarioWithMetadata(3, ["en", "ja"], Japanese, English));
            var wrongWidth = Add(project, "script.xp3", "wrong-width.scn", ScenarioWithMetadata(3, ["ja", "en", "ko"], Japanese[..1], English[..1]));

            Parse(project);
            Require(project.Lines.Single(line => line.SourceScript == declared.Id).PatchReadings is [{ Language: "en" } explicitReading] &&
                explicitReading.Evidence.Contains("languages[1]=en", StringComparison.Ordinal) &&
                project.Lines.Where(line => line.SourceScript == conflicting.Id).All(line => line.OriginalLanguage == "ja" &&
                    line.PatchReadings is [{ Language: "en" }] &&
                    !line.PatchReadings[0].Evidence.Contains("languages[", StringComparison.Ordinal)) &&
                project.Lines.Single(line => line.SourceScript == wrongWidth.Id).PatchReadings == null,
                "显式表未用于极短脚本，或接受了与槽位结构及正文有冲突的错误语种。");
        });

        test("TASK-035 Artemis 精确槽位保留原语种键、中文优先级和发言者", () =>
        {
            string folder = Path.Combine(root, "task035-artemis", "game");
            Directory.CreateDirectory(folder);
            byte[] script = Encoding.UTF8.GetBytes("""
                ast={block_00000={{"text"},text={
                    en={{name={"guide","Guide"},"We should get going."}},
                    ja={{name={"guide","案内人"},"そろそろ行きましょう。"}},
                    zh_tw={{name={"guide","嚮導"},"我們該走了。"}},
                    zh_cn={{name={"guide","向导"},"我们该走了。"}},
                    eo={{name={"guide","Gvidisto"},"Ni devus ekiri."}},
                    ru={{name={"another-id","Гид"},"Нам пора."}},
                    kr={{"먼저 갑시다."},{"여기요."}},
                }}}
                """);
            using (var archive = new BinaryWriter(File.Create(Path.Combine(folder, "game.pfs"))))
            {
                byte[] name = "script/chapter.ast"u8.ToArray();
                const int header = 7;
                int directory = sizeof(int) + name.Length + 4 * sizeof(int);
                archive.Write("pf6"u8);
                archive.Write(directory);
                archive.Write(1);
                archive.Write(name.Length);
                archive.Write(name);
                archive.Write(0);
                archive.Write(header + directory);
                archive.Write(script.Length);
                archive.Write(script);
            }
            var candidate = new GameScanner().Scan(folder).Candidates.Single(item => item.EngineId == "catalog-archives" && item.CanExtract);
            var project = new ExtractionService().Extract(candidate, Path.Combine(Path.GetDirectoryName(folder)!, "output"));

            Parse(project);
            var line = project.Lines.Single();
            Require(line is { OriginalLanguage: "ja", Translation: "我们该走了。", Speaker: "案内人", ScriptVariants.Count: 4 } &&
                line.PatchReadings is [
                    { Language: "zh-Hans", Speaker: "向导", Location: "text.zh_cn[1]" },
                    { Language: "zh-Hant", Speaker: "嚮導" },
                    { Language: "en", Speaker: "Guide" },
                    { Language: "other", Speaker: "Gvidisto", Location: "text.eo[1]" } other] &&
                other.Line > line.SourceLine && other.Evidence.Contains("text.eo[1] @0x", StringComparison.Ordinal),
                "Artemis 语言位置、中文优先级或未知语种的原始字段证据不正确。");
        });

        test("TASK-035 KAGEX 四语按目录、节和键对齐并保留译文独有键", () =>
        {
            var project = Kirikiri(root, "syslangtext");
            var ja = Add(project, "data.xp3", "main/syslangtext_jp.ini", TextStream1("""
                # これはコメント
                ZERO	読み飛ばす
                !section Menu
                Start		はじめる
                Quit	やめる
                  	
                BAD LINE
                !section Dialog
                Start	はじめますか？
                """));
            var en = Add(project, "data.xp3", "main/syslangtext_en.ini", Encoding.UTF8.GetBytes("""
                !section Menu
                Start	Start game
                Quit	Exit
                Extra	English only
                !section Dialog
                Start	Start now?
                """));
            Add(project, "data.xp3", "main/syslangtext_cn.ini", [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("""
                !section Menu
                Start	开始游戏
                Quit	
                !section Dialog
                Start	要开始吗？
                """)]);
            Add(project, "data.xp3", "main/syslangtext_tw.ini", TextStream1("""
                !section Menu
                Start	開始遊戲
                Quit	離開
                !section Dialog
                Start	要開始嗎？
                """));
            Add(project, "data.xp3", "main/syslangtext_ko.ini", Encoding.UTF8.GetBytes("!section Menu\nStart\t게임 시작"));
            Add(project, "data.xp3", "unrelated/syslangtext_en.ini", Encoding.UTF8.GetBytes("!section Menu\nStart\tWrong directory"));
            Add(project, "patch.xp3", "main/syslangtext_en.ini", Encoding.UTF8.GetBytes("!section Menu\nStart\tWrong package"));
            Add(project, "data.xp3", "main/ordinary.ini", Encoding.UTF8.GetBytes("!section Menu\nStart\tWrong filename"));
            Add(project, "scenario.xp3", "scene.ks", Encoding.UTF8.GetBytes("*opening\n「これは物語です」[p]"));

            Parse(project);
            var start = project.Lines.Single(line => line.SourceScript == ja.Id && line.SourceScope == "Menu.Start");
            var quit = project.Lines.Single(line => line.SourceScript == ja.Id && line.SourceScope == "Menu.Quit");
            var extra = project.Lines.Single(line => line.SourceScript == en.Id && line.SourceScope == "Menu.Extra");
            Require(start is { Kind: "system-text", NativeSection: "界面文本 · Menu", OriginalLanguage: "ja", Original: "はじめる", SourceLine: 4,
                    Translation: "开始游戏", TextFolder: "界面文案" } &&
                start.PatchReadings?.Select(reading => reading.Language).SequenceEqual(["zh-Hans", "zh-Hant", "en", "other"]) == true &&
                start.PatchReadings.Any(reading => reading.Text == "Start game" && reading.Script == en.Id && reading.Location == "Menu.Start" &&
                    reading.Evidence.Contains("同键精确对齐 (Menu.Start)", StringComparison.Ordinal)) &&
                start.PatchReadings.Any(reading => reading.Text == "게임 시작" && reading.Evidence.Contains("ko", StringComparison.Ordinal)),
                "INI 编码、语种、空白行、目录范围或同键证据不正确。");
            Require(quit is { Translation: "離開", PatchReadings.Count: 2 } &&
                extra is { PatchOnly: true, Original.Length: 0, PatchReadings: [{ Text: "English only", Language: "en" } unpaired] } &&
                unpaired.Evidence.Contains("主语配置缺少此键 (Menu.Extra)", StringComparison.Ordinal) &&
                project.Lines.Count(line => line.SourceScript == ja.Id) == 3 &&
                project.Lines.Single(line => line.SourceScript == ja.Id && line.SourceScope == "Dialog.Start").Original == "はじめますか？" &&
                project.Lines.Count(line => line.IsStoryText) == 1,
                "界面文案污染剧情计数，或译文单独存在、空简中及重名节没有安全处理。");
        });

        test("TASK-035 KAGEX 验证字节来源并支持 Kirikiri 其他文本编码", () =>
        {
            var project = Kirikiri(root, "syslangtext-encodings");
            var japanese = Add(project, "data.xp3", "a/syslangtext_jp.ini", DataJson.Japanese.GetBytes("!section UI\nK\tはい"));
            Add(project, "data.xp3", "a/syslangtext_en.ini", TextStream2("!section UI\nK\tYes"));
            var damaged = Add(project, "data.xp3", "a/syslangtext_cn.ini", Encoding.UTF8.GetBytes("!section UI\nK\t确认"));
            File.AppendAllText(damaged.RawPath, "，伪造");
            Add(project, "data.xp3", "a/syslangtext_tw.ini", [0xfe, 0xfe, 0x00, 0xff, 0xfe, 0x00]);

            var report = Parse(project, failed: 2);
            var line = project.Lines.Single();
            Require(line.SourceScript == japanese.Id && line.Original == "はい" &&
                line.PatchReadings is [{ Language: "en", Text: "Yes" }] && report.Errors.Any(error => error.Contains(damaged.Id, StringComparison.Ordinal)),
                "变更和损坏来源应逐件报告，CP932 及 TextStream 2 有效记录仍应配对。");
        });
    }

    private static TextParsingReport Parse(ProjectSession project, int failed = 0)
    {
        var report = ProjectTextService.Run(project, enableSemantic: false);
        Require(report.FailedScripts == failed, string.Join(" · ", report.Errors));
        return report;
    }

    private static ProjectSession Kirikiri(string root, string sample) => new()
    {
        Root = Path.Combine(root, "task035-" + sample),
        Document = new() { Engine = "Kirikiri / XP3" }
    };

    private static AssetRecord Add(ProjectSession project, string package, string name, byte[] bytes)
    {
        string id = package + "/" + name;
        string path = SafeFiles.Child(project.Root, id);
        var asset = new AssetRecord
        {
            Id = id, Name = name, Package = package, RawPath = path, Kind = "script", DecodedSize = bytes.Length,
            Sha256 = SafeFiles.WriteNew(path, bytes),
        };
        project.Assets.Add(asset);
        return asset;
    }

    private static byte[] TextStream1(string text)
    {
        char[] swapped = text.Select(c => (char)(((c & 0x5555) << 1) | ((c & 0xaaaa) >> 1))).ToArray();
        return [0xfe, 0xfe, 0x01, 0xff, 0xfe, .. Encoding.Unicode.GetBytes(swapped)];
    }

    private static byte[] TextStream2(string text)
    {
        byte[] plain = Encoding.Unicode.GetBytes(text);
        using var buffer = new MemoryStream();
        using (var zip = new ZLibStream(buffer, CompressionLevel.Optimal, leaveOpen: true)) zip.Write(plain);
        return [0xfe, 0xfe, 0x02, 0xff, 0xfe, .. BitConverter.GetBytes(buffer.Length), .. BitConverter.GetBytes((long)plain.Length), .. buffer.ToArray()];
    }

    // Minimal independent PSB fixture writer. Each name node gets its own 256-byte
    // alphabet range, and its terminating node supplies the dictionary's key ID.
    private static byte[] Scenario(int version, params string[][] slots) => ScenarioWithMetadata(version, null, slots);

    private static byte[] ScenarioWithMetadata(int version, string[]? languages, params string[][] slots)
    {
        var strings = new List<string>();
        byte[] StringValue(string value)
        {
            strings.Add(value);
            return [0x17, .. LittleEndian(strings.Count - 1, 3)];
        }

        var rows = new List<byte[]>();
        for (int i = 0; i < slots[0].Length; i++)
        {
            var localized = slots.Select((slot, index) => Container(0x20, null,
                [StringValue(index == 0 ? "原話者" : $"Speaker {index}"), StringValue(slot[i]), StringValue(""), StringValue("")])).ToArray();
            rows.Add(Container(0x20, null, [StringValue("原話者"), Container(0x20, null, localized), [1]]));
        }
        byte[] scene = Container(0x21, [1], [Container(0x20, null, rows)]);
        byte[] scenes = Container(0x20, null, [scene]);
        byte[] root = languages == null ? Container(0x21, [0], [scenes]) :
            Container(0x21, [0, 2], [scenes, Container(0x20, null, languages.Select(StringValue).ToArray())]);

        var bases = new Dictionary<int, int> { [0] = 0 };
        var parents = new Dictionary<int, int>();
        var leaves = new List<int>();
        foreach (string key in new[] { "scenes", "texts", "languages" })
        {
            int node = 0;
            foreach (byte letter in Encoding.ASCII.GetBytes(key))
            {
                int child = bases[node] + letter;
                parents[child] = node;
                bases.TryAdd(child, bases.Count * 256);
                node = child;
            }
            parents[bases[node]] = node;
            leaves.Add(bases[node]);
        }
        int nameNodes = parents.Keys.Max() + 1;
        byte[] names = [.. Table(Enumerable.Range(0, nameNodes).Select(index => bases.GetValueOrDefault(index))),
            .. Table(Enumerable.Range(0, nameNodes).Select(index => parents.GetValueOrDefault(index))), .. Table(leaves)];

        using var stringBytes = new MemoryStream();
        var offsets = new List<int>();
        foreach (string value in strings)
        {
            offsets.Add((int)stringBytes.Length);
            stringBytes.Write(Encoding.UTF8.GetBytes(value));
            stringBytes.WriteByte(0);
        }
        byte[] offsetBytes = Table(offsets);
        byte[] header = new byte[version == 2 ? 40 : 44];
        "PSB\0"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), (ushort)version);
        int objectAt = header.Length + names.Length;
        int offsetsAt = objectAt + root.Length;
        int stringsAt = offsetsAt + offsetBytes.Length;
        int end = stringsAt + (int)stringBytes.Length;
        int[] pointers = [header.Length, offsetsAt, stringsAt, end, end, end, objectAt];
        for (int i = 0; i < pointers.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12 + 4 * i), pointers[i]);
        return [.. header, .. names, .. root, .. offsetBytes, .. stringBytes.ToArray()];
    }

    private static byte[] Container(byte type, int[]? fields, IReadOnlyList<byte[]> contents)
    {
        int offset = 0;
        var positions = new List<int>();
        foreach (var content in contents)
        {
            positions.Add(offset);
            offset += content.Length;
        }
        return [type, .. (fields == null ? [] : Table(fields)), .. Table(positions), .. contents.SelectMany(content => content)];
    }

    private static byte[] Table(IEnumerable<int> source)
    {
        var values = source.ToArray();
        return [16, .. LittleEndian(values.Length, 4), 16, .. values.SelectMany(value => LittleEndian(value, 4))];
    }

    private static IEnumerable<byte> LittleEndian(int value, int width) =>
        Enumerable.Range(0, width).Select(index => (byte)(value >> (index * 8)));

    private static void Require(bool witness, string message)
    {
        if (!witness) throw new Exception(message);
    }
}

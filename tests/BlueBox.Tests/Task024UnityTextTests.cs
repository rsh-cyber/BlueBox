using System.Buffers.Binary;
using System.IO;
using System.Text;
using BlueBox.Core;

internal static class Task024UnityTextTests
{
    private const int AlignFlag = 0x4000;
    private sealed record Field(byte Level, string Type, string Name, int Size = -1, int Flags = 0);
    private sealed record Item(int Class, long Id, Field[]? Tree, byte[] Body);

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-024 Unity MonoBehaviour joins labels and signed keys across reordered locales", () =>
        {
            var project = Fixture(root, "keyed-locales");
            var japanese = Add(project, "ja.assets", Behaviour(12, "Dialogues_ja",
                ("intro", [2, -7], ["戻る", "始めよう"]), ("next", [-7], ["次へ"])));
            var english = Add(project, "en.assets", Behaviour(-9, "Dialogues_en-us",
                ("intro", [-7, 2, 10], ["Let's start.", "Go back.", "  "]), ("next", [-7], ["Next scene."])),
                Script(81));
            var chinese = Add(project, "zh.assets", Behaviour(18, "Dialogues_zh-cn",
                ("next", [-7], ["继续"]), ("intro", [2, -7, 10], ["", "开始吧", "补充台词"])));
            Add(project, "zh-tw.assets", Behaviour(18, "Dialogues_zh-tw",
                ("intro", [-7, 2], ["開始吧", "回去"]), ("next", [-7], ["繼續"])));
            var script = project.Assets.Single(a => a.UnityClassId == 115);
            Require(english.UnityClassId == 114 && english.UnityScript is
                { Name: "Dialogues_en-us", Member: "en.assets", PathId: -9, Script: { FileId: 0, PathId: 81, Member: "en.assets" } }
                && script.UnityScript is { Name: "StoryTable", ClassName: "StoryTable", Namespace: "Fixture.Scenario", AssemblyName: "Fixture.dll", PathId: 81 },
                "Unity object identifiers or the local class-115 PPtr were lost");

            var report = Parse(project);
            var original = project.Lines.Where(line => !line.PatchOnly).ToArray();
            Require(report.Errors.Count == 0 && original.Select(line => line.Original).SequenceEqual(["Let's start.", "Go back.", "Next scene."]),
                "Source locale, order or blank filtering changed");
            Require(original.Select(line => line.StoryRoute).SequenceEqual(["intro", "intro", "next"]) &&
                original.Select(line => line.StorySection).SequenceEqual(["intro", "intro", "next"]),
                "The stored native label is not used for route and section");
            Require(original[0].OriginalLanguage == "en-us" && original[0].SourceScript == english.Id &&
                original[0].Translation == "开始吧" && original[1].Translation == "回去" && original[2].Translation == "继续",
                "A reused key crossed labels or Chinese priority failed");
            Require(original[0].PatchReadings is { Count: 3 } first &&
                first.Any(reading => reading.Language == "ja" && reading.Script == japanese.Id && reading.Text == "始めよう") &&
                first.Any(reading => reading.Language == "zh-cn" && reading.Script == chinese.Id &&
                    reading.Evidence.Contains("label=intro · key=-7", StringComparison.Ordinal)) &&
                original[1].PatchReadings?.Any(reading => reading.Language == "zh-cn") == false,
                "Multilingual key, locale, source or blank alignment evidence was lost");
            Require(project.Lines.Single(line => line.PatchOnly).PatchReadings?.Single().Text == "补充台词",
                "Nonblank translator-only text was lost");
        });

        test("TASK-024 Unity MonoBehaviour refuses damaged shapes and preserves unrelated raw objects", () =>
        {
            var project = Fixture(root, "damaged");
            var duplicate = Behaviour(1, "Dialogue_en", ("section", [9, 9], ["a", "b"]));
            var unequal = Behaviour(2, "Dialogue_en", ("section", [1, 2], ["a"]));
            var valid = Behaviour(3, "Dialogue_en", ("section", [3], ["sample"]));
            var truncated = valid with { Body = valid.Body[..^7] };
            Add(project, "duplicates.assets", duplicate);
            Add(project, "mismatch.assets", unequal);
            Add(project, "truncation.assets", truncated);
            var ordinary = Add(project, "settings.assets", new Item(114, 4,
                [.. Prefix(), new(1, "string", "text"), new Field(1, "int", "style", 4)], Bytes(w =>
                {
                    BehaviourPrefix(w, "Settings");
                    Aligned(w, "System settings");
                    w.Write(3);
                })));
            var report = Parse(project);
            Require(report.FailedScripts == 3 && project.Lines.Count == 0, "Damaged typed dialogue was accepted");
            Require(ordinary.UnityScript is { Name: "Settings", Layout: null } && File.Exists(ordinary.RawPath),
                "Non-dialogue MonoBehaviour was deleted or became a text candidate");
        });

        test("TASK-024 Unity MonoBehaviour accepts typed line records and string keys", () =>
        {
            var project = Fixture(root, "record-list");
            Add(project, "list.assets", new Item(114, 1,
                [.. Prefix(), new(1, "vector", "dialogue"), .. Array(2, "DialogueRecord"),
                    new(4, "string", "content"), new(4, "string", "character"), new(4, "string", "section"),
                    new Field(4, "string", "id")], Bytes(w =>
                {
                    BehaviourPrefix(w, "Dialogue");
                    w.Write(2);
                    Aligned(w, "A line."); Aligned(w, "M"); Aligned(w, "scene"); Aligned(w, "007");
                    Aligned(w, "Another line."); Aligned(w, "N"); Aligned(w, "scene"); Aligned(w, "7");
                })));
            Require(Parse(project).Errors.Count == 0 && project.Lines.Select(line => line.Speaker).SequenceEqual(["M", "N"]) &&
                project.Lines.Select(line => line.Original).SequenceEqual(["A line.", "Another line."]) &&
                project.Lines.All(line => line.StorySection == "scene"),
                "Typed dialogue lost text, speaker, explicit section or a distinct string key");
        });

        test("TASK-024 Unity commits only unambiguous cross-table keys", () =>
        {
            var project = Fixture(root, "conflicts");
            Add(project, "en.assets", Behaviour(1, "Dialogues_en", ("scene", [1], ["Source."])));
            Add(project, "zh-cn.assets", Behaviour(1, "Dialogues_zh-cn", ("scene", [1], ["译文甲"])));
            Add(project, "zh_cn.assets", Behaviour(1, "Dialogues_zh-cn", ("scene", [1], ["译文乙"])));
            Add(project, "other-series.assets", Behaviour(1, "Different_ja", ("scene", [1], ["別作品"])));
            Require(Parse(project).Errors.Count == 0 &&
                project.Lines.Single(line => line.Original == "Source.") is { Translation: "", PatchReadings: null } &&
                project.Lines.Count(line => line.PatchOnly) == 2 &&
                project.Lines.Single(line => line.Original == "別作品").OriginalLanguage == "ja",
                "Conflicting or unrelated labels and keys were claimed as paired");
        });

        test("TASK-024 Unity pairs by locale-stripped package family and preserves package-only locales", () =>
        {
            var project = Fixture(root, "package-family");
            Add(project, "chapter1_en-us.assets", Behaviour(1, "Dialogues_en-us", ("intro", [1], ["Chapter one."])));
            Add(project, "chapter2_zh-cn.assets", Behaviour(1, "Dialogues_zh-cn", ("intro", [1], ["第二章。"])));
            Add(project, "chapter1_ja.assets", Behaviour(1, "Dialogues_ja", ("intro", [1], ["第一章。"])));
            Add(project, "langpt-br.assets", Behaviour(1, "Standalone", ("intro", [1], ["Capítulo."])));
            Require(Parse(project).Errors.Count == 0 &&
                project.Lines.Single(line => line.Original == "Chapter one.") is
                    { Translation: "", PatchReadings: [{ Language: "ja", Text: "第一章。" }] } &&
                project.Lines.Single(line => line.Original == "第二章。") is { OriginalLanguage: "zh-cn", PatchOnly: false },
                "Two unrelated packages reused a dialogue key and were incorrectly aligned.");
            Require(project.Lines.Single(line => line.Original == "Capítulo.").OriginalLanguage == "pt-br" &&
                project.Document.TextStatus.Contains("精确对齐译文", StringComparison.Ordinal) &&
                !project.Document.TextStatus.Contains("汉化补丁", StringComparison.Ordinal),
                "The package locale or Unity-only translation status was lost.");
        });

        test("TASK-024 Unity TextAsset validates JSON CSV TSV and explicit locale rows", () =>
        {
            var project = Fixture(root, "structured");
            var story = Add(project, "json.assets", Text(4, "episode.json",
                """
                {"dialogue":[{"label":"opening","id":"01","speaker":"X","text":"The sky.","locale":"en-us"},
                {"label":"opening","id":"01","speaker":"X","text":"天空。","locale":"zh-cn"}]}
                """));
            Add(project, "csv.assets", Text(5, "episode2.csv",
                "label,key,speaker,text\r\nmeeting,id2,Y,\"He said \"\"hello\"\".\r\nStay here.\"\r\n"));
            Add(project, "tsv.assets", Text(6, "episode3.tsv", "section\tid\tname\tline\nforest\tx\tZ\tDeep in the forest."));
            var report = Parse(project);
            Require(report.Errors.Count == 0 && project.Lines.Count == 3, "Valid JSON, CSV or TSV dialogue was lost");
            var paired = project.Lines.Single(line => line.SourceScript == story.Id);
            Require(paired.Original == "The sky." && paired.Translation == "天空。" && paired.OriginalLanguage == "en-us" &&
                paired.PatchReadings?.Single() is { Language: "zh-cn", Text: "天空。" } && paired.StoryRoute == "opening",
                "The explicitly declared rows in one TextAsset did not align");
            Require(project.Lines.Any(line => line.Speaker == "Y" && line.Original == "He said \"hello\".\r\nStay here.") &&
                project.Lines.Any(line => line.Speaker == "Z" && line.StorySection == "forest"), "CSV escape/newline or TSV fields were lost");
        });

        test("TASK-024 Unity TextAsset ignores licenses configs typography and malformed dialogue", () =>
        {
            var project = Fixture(root, "not-dialogue");
            Add(project, "license.assets", Text(1, "LICENSE.txt", "Copyright 2025. Permission is hereby granted."));
            Add(project, "settings.assets", Text(2, "settings.json", """{"quality":"high","text":"pressed","volume":100}"""));
            Add(project, "tmpsettings.assets", Text(3, "TMP Settings.json", """{"lines":[{"key":"id","text":"TMP text"}]}"""));
            Add(project, "font.assets", Text(4, "LineBreaking Leading Characters.txt", "！），,."));
            Add(project, "generic.assets", Text(5, "generic.json", """[{"name":"v1","content":"Developer option"}]"""));
            Add(project, "badjson.assets", Text(6, "dialogue.json", """{"dialogue":[{"label":"scene","id":"1","text":"a","line":"duplicate"}]}"""));
            Add(project, "badcsv.assets", Text(7, "dialogue.csv", "label,key,speaker,text\nscene,1,X,\"unterminated\n"));
            Add(project, "values.assets", Text(8, "parameters.csv", "key,value\ntext,setting\n"));
            Require(Parse(project).Errors.Count == 0 && project.Lines.Count == 0,
                "A non-dialogue TextAsset or malformed input turned into plot text");
        });

        test("TASK-024 Unity reparse retains the index when a typed raw asset has changed", () =>
        {
            var project = Fixture(root, "changed");
            var asset = Add(project, "dialogue.assets", Behaviour(1, "Lines_en-us", ("intro", [1], ["Original line."])));
            Require(Parse(project).Errors.Count == 0 && project.Lines.Count == 1, "Fixture did not parse");
            string saved = project.Document.DialogueHash;
            File.AppendAllText(asset.RawPath, "edited");
            var report = Parse(project);
            Require(report.Errors.Count > 0 && project.Document.DialogueHash == saved &&
                project.Lines.Single().Original == "Original line.", "The verified prior dialogue index was overwritten");
        });
    }

    private static ProjectSession Fixture(string root, string folder)
    {
        string path = Path.Combine(root, "task024-unity-" + folder);
        Directory.CreateDirectory(path);
        return new() { Root = path, Document = new() { Engine = UnityGame.Engine } };
    }

    private static TextParsingReport Parse(ProjectSession project)
    {
        var report = ProjectTextService.Run(project, buildVoiceIndex: false);
        DialogueOrder.Apply(project);
        return report;
    }

    private static AssetRecord Add(ProjectSession project, string package, params Item[] objects)
    {
        string path = Path.Combine(project.Root, package);
        WriteAssets(path, objects);
        var rejected = new List<string>();
        var slices = LegacyArchives.Read(path, UnityGame.Serialized, default, (_, _, why) => rejected.Add(why)).ToArray();
        Require(rejected.Count == 0 && slices.Length == objects.Length, "Unity raw object entries were lost: " + string.Join(" / ", rejected));
        var assets = new List<AssetRecord>();
        using var input = File.OpenRead(path);
        foreach (var slice in slices)
        {
            byte[] raw;
            if (slice.Decoded != null) raw = slice.Decoded;
            else
            {
                raw = new byte[checked((int)slice.Length)];
                input.Position = slice.Offset;
                input.ReadExactly(raw);
            }
            string output = path + "." + assets.Count + ".raw";
            File.WriteAllBytes(output, raw);
            assets.Add(new()
            {
                Id = package + "/" + slice.Name, Package = package, Name = slice.Name, Offset = slice.Offset,
                OriginalName = slice.OriginalName, UnityVirtualPath = slice.UnityVirtualPath, UnityPathSource = slice.UnityPathSource,
                RawPath = output, Sha256 = SafeFiles.HashFile(output), StoredSize = slice.Length, DecodedSize = raw.Length,
                UnityClassId = slice.UnityClassId, UnityScript = slice.UnityScript
            });
        }
        project.Assets.AddRange(assets);
        return assets[0];
    }

    private static Item Behaviour(long id, string name, params (string Label, int[] Keys, string[] Texts)[] sections) =>
        new(114, id, [.. Prefix(), new(1, "DictionarySection", "chapterTable"), .. Array(2, "DictionarySection"),
            new(4, "vector", "values"), .. Array(5, "string"), new(4, "string", "label"),
            new(4, "vector", "keys"), .. Array(5, "int", 4), new Field(1, "int", "DataVersion", 4)], Bytes(w =>
        {
            BehaviourPrefix(w, name);
            w.Write(sections.Length);
            foreach (var (label, keys, texts) in sections)
            {
                w.Write(texts.Length);
                foreach (string text in texts) Aligned(w, text);
                Aligned(w, label);
                w.Write(keys.Length);
                foreach (int key in keys) w.Write(key);
            }
            w.Write(1);
        }));

    private static Item Script(long id) => new(115, id,
        [
            new(0, "MonoScript", "Base"), new(1, "string", "m_Name"), new(1, "int", "m_ExecutionOrder", 4),
            new(1, "Hash128", "m_PropertiesHash", 16), new(1, "string", "m_ClassName"),
            new(1, "string", "m_Namespace"), new(1, "string", "m_AssemblyName")
        ], Bytes(w =>
        {
            Aligned(w, "StoryTable"); w.Write(0); w.Write(new byte[16]);
            Aligned(w, "StoryTable"); Aligned(w, "Fixture.Scenario"); Aligned(w, "Fixture.dll");
        }));

    private static Item Text(long id, string name, string text) => new(49, id, null, Bytes(w =>
    {
        Aligned(w, name);
        var encode = Encoding.UTF8.GetBytes(text);
        w.Write(encode.Length); w.Write(encode);
    }));

    private static Field[] Prefix() =>
    [
        new(0, "MonoBehaviour", "Base"), new(1, "PPtr<GameObject>", "m_GameObject", 12),
        new(1, "UInt8", "m_Enabled", 1, AlignFlag), new(1, "PPtr<MonoScript>", "m_Script", 12),
        new(2, "int", "m_FileID", 4), new(2, "SInt64", "m_PathID", 8), new(1, "string", "m_Name")
    ];

    private static Field[] Array(byte level, string element, int size = -1) =>
        [new(level, "Array", "Array", Flags: AlignFlag), new((byte)(level + 1), "int", "size", 4),
            new((byte)(level + 1), element, "data", size)];

    private static void BehaviourPrefix(BinaryWriter writer, string name)
    {
        writer.Write(0); writer.Write(0L); writer.Write((byte)1); Pad(writer, 4);
        writer.Write(0); writer.Write(81L); Aligned(writer, name);
    }

    private static void WriteAssets(string path, Item[] items)
    {
        var metadata = Bytes(w =>
        {
            CString(w, "2019.4.20f1");
            w.Write(19); w.Write(true); w.Write(items.Length);
            foreach (var item in items)
            {
                w.Write(item.Class); w.Write(false); w.Write((short)-1);
                if (item.Class == 114) w.Write(Convert.FromHexString("ABCDEF0123456789ABCDEF0123456789"));
                w.Write(new byte[16]);
                Field[] tree = item.Tree ?? [];
                using var names = new MemoryStream();
                using var writer = new BinaryWriter(names, Encoding.UTF8, leaveOpen: true);
                var offsets = new List<(int Type, int Name)>();
                foreach (var field in tree)
                {
                    int type = (int)names.Position; CString(writer, field.Type);
                    int name = (int)names.Position; CString(writer, field.Name);
                    offsets.Add((type, name));
                }
                w.Write(tree.Length); w.Write((int)names.Length);
                for (int i = 0; i < tree.Length; i++)
                {
                    w.Write((short)1); w.Write(tree[i].Level); w.Write((byte)0);
                    w.Write(offsets[i].Type); w.Write(offsets[i].Name); w.Write(tree[i].Size);
                    w.Write(i); w.Write(tree[i].Flags); w.Write(0L);
                }
                w.Write(names.ToArray()); w.Write(0);
            }
            w.Write(items.Length);
            int at = 0;
            for (int i = 0; i < items.Length; i++)
            {
                // SerializedFile v21 aligns PathID relative to the file header.
                w.Write(new byte[-(20 + (int)w.BaseStream.Position) & 3]);
                var item = items[i];
                w.Write(item.Id); w.Write(at); w.Write(item.Body.Length); w.Write(i);
                at += (item.Body.Length + 7) & ~7;
            }
            w.Write(0); w.Write(0); w.Write(0); w.Write((byte)0);
        });
        var header = new byte[20];
        int dataOffset = (20 + metadata.Length + 15) & ~15;
        int length = dataOffset + items.Sum(item => (item.Body.Length + 7) & ~7);
        BinaryPrimitives.WriteInt32BigEndian(header, metadata.Length);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), length);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(8), 21);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(12), dataOffset);
        using var asset = File.Create(path);
        asset.Write(header); asset.Write(metadata); asset.Write(new byte[dataOffset - 20 - metadata.Length]);
        foreach (var item in items)
        {
            asset.Write(item.Body); asset.Write(new byte[-item.Body.Length & 7]);
        }
    }

    private static byte[] Bytes(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        write(writer);
        return stream.ToArray();
    }

    private static void CString(BinaryWriter writer, string text)
    {
        writer.Write(Encoding.UTF8.GetBytes(text)); writer.Write((byte)0);
    }

    private static void Aligned(BinaryWriter writer, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        writer.Write(bytes.Length); writer.Write(bytes);
        Pad(writer, 4);
    }

    private static void Pad(BinaryWriter writer, int alignment) =>
        writer.Write(new byte[-(int)writer.BaseStream.Position & (alignment - 1)]);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}

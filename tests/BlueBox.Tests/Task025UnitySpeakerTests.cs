using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class Task025UnitySpeakerTests
{
    private const int Align = 0x4000;
    private const string TransportTypeHash = "D3E7A000F213B90A04050607F8911011";
    private sealed record FlowRow(string Operation, string Speaker, int Key);

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-025 Unity binds typed speaker and string declarations to every exact reading", () =>
        {
            var project = Fixture(root, "localized");
            Add(project, "flow.asset", 15, "ActionGraph", FlowTree(), w =>
            {
                w.Write(2);
                WriteSection(w, "intro", new FlowRow("say", "a", -7));
                WriteSection(w, "later", new FlowRow("say", "b", -7));
            });
            Add(project, "roles.asset", 23, "ParticipantIndex", RoleTree(), w =>
            {
                w.Write(2); String(w, "a"); String(w, "b");
                w.Write(2); String(w, "a_name"); Bool(w, true); String(w, "Bruno"); Bool(w, false);
            });
            Add(project, "variables.asset", 39, "ResetValues", VariableTree(), w =>
            {
                w.Write(0);
                w.Write(1); String(w, "a_name"); w.Write(0); w.Write(0);
                w.Write(1); String(w, "Ada");
                w.Write(0); w.Write(0);
            });
            AddTexts(project, "en-us", ("intro", -7, "Hello."), ("later", -7, "Goodbye."));
            AddTexts(project, "zh-cn", ("later", -7, "再见。"), ("intro", -7, "你好。"));
            AddTexts(project, "ja", ("intro", -7, "こんにちは。"), ("later", -7, "さようなら。"));

            var report = ProjectTextService.Run(project, buildVoiceIndex: false);
            var first = project.Lines.Single(line => line.Original == "Hello.");
            var second = project.Lines.Single(line => line.Original == "Goodbye.");
            Require(report.Errors.Count == 0 && report.NamedLines == 2 && first.Speaker == "Ada" && second.Speaker == "Bruno",
                "Cross-object speaker declarations did not reach the original rows by exact label and key");
            Require(first.Translation == "你好。" && first.PatchReadings is { Count: 2 } readings &&
                readings.All(row => row.Speaker == "Ada" && row.Evidence.Contains("key=-7", StringComparison.Ordinal)) &&
                readings.Any(row => row.Language == "ja" && row.Text == "こんにちは。"),
                "A localized reading lost its exact speaker or character definition evidence");
            Require(first.SpeakerEvidence is { } proof && proof.Contains("flow.asset", StringComparison.Ordinal) &&
                proof.Contains("roles.asset", StringComparison.Ordinal) && proof.Contains("variables.asset", StringComparison.Ordinal) &&
                proof.Contains("key=-7", StringComparison.Ordinal) && first.SpeakerToken == "a" && first.SpeakerBindingStatus == "named",
                "The line did not retain the command, speaker token and definition evidence");
        });

        test("TASK-025 Unity distinguishes explicit narrator, missing data and conflicting instructions", () =>
        {
            var project = Fixture(root, "unresolved");
            Add(project, "commands.asset", 70, "Statements", FlowTree(), w =>
            {
                w.Write(1);
                WriteSection(w, "route", new("say", "", 1), new("say", "unlisted", 2),
                    new("say", "a", 3), new("say", "b", 3), new("show", "", 4));
            });
            AddTexts(project, "en", ("route", 1, "Narrator."), ("route", 2, "Unknown variable."),
                ("route", 3, "Ambiguous."), ("route", 4, "No say."));
            var report = ProjectTextService.Run(project, buildVoiceIndex: false);
            Require(report.Errors.Count == 0 && report.NamedLines == 0 && project.Lines.Count == 4,
                "Uncertain speaker bindings removed lines or created speakers");
            Require(project.Lines[0] is { Speaker: "", Kind: "narration", DisplaySpeaker: "旁白", SpeakerBindingStatus: "narrator" } &&
                project.Lines[1] is { Speaker: "", DisplaySpeaker: "说话人待解析", SpeakerToken: "unlisted", SpeakerBindingStatus: "unresolved" } &&
                project.Lines[2] is { Speaker: "", DisplaySpeaker: "说话人待解析", SpeakerBindingStatus: "conflict" } &&
                project.Lines[3] is { Speaker: "", DisplaySpeaker: "说话人待解析", SpeakerBindingStatus: "missing" },
                "A missing or contradictory speaker became narration or an explicit narrator disappeared");
            Require(project.Lines[2].SpeakerEvidence is { } proof && proof.Contains("commands.asset", StringComparison.Ordinal) &&
                proof.Contains("0x", StringComparison.Ordinal), "Conflicting instruction evidence lost the object and byte offset");
        });

        test("TASK-025 Unity reads static character declarations and refuses conflicting names", () =>
        {
            var project = Fixture(root, "definition-conflict");
            Add(project, "commands.asset", 81, "Instructions", FlowTree(), w =>
            {
                w.Write(1);
                WriteSection(w, "opening", new("say", "c", 5), new("say", "d", 6), new("say", "e", 7));
            });
            Add(project, "cast.asset", 82, "Cast", DefinitionTree(), w =>
            {
                w.Write(4);
                String(w, "c"); String(w, "Character('Tess', color='orange')");
                String(w, "d"); String(w, "DynamicCharacter('d_name')");
                String(w, "d_name"); String(w, "\"Léa\"");
                String(w, "e"); String(w, "Character('Safe') + redirect()");
            });
            Add(project, "other.asset", 83, "LocalData", DefinitionTree(), w =>
            {
                w.Write(1); String(w, "d_name"); String(w, "\"Lena\"");
            });
            AddTexts(project, "en-us", ("opening", 5, "Direct."), ("opening", 6, "Conflict."), ("opening", 7, "Computed."));
            var report = ProjectTextService.Run(project, buildVoiceIndex: false);
            Require(report.Errors.Count == 0 && project.Lines[0] is { Speaker: "Tess", SpeakerBindingStatus: "named" },
                "A plain Character constructor's static display name was lost");
            Require(project.Lines[1] is { Speaker: "", SpeakerBindingStatus: "conflict", SpeakerEvidence: { } proof } &&
                proof.Contains("cast.asset", StringComparison.Ordinal) && proof.Contains("other.asset", StringComparison.Ordinal),
                "Competing declarations were used as an authoritative display name");
            Require(project.Lines[2] is { Speaker: "", SpeakerBindingStatus: "unresolved" },
                "A computed declaration was treated as a static speaker name");
        });

        test("TASK-025 Unity does not attribute a shared line from an unrelated table or a repeated fallback key", () =>
        {
            var project = Fixture(root, "key-boundary");
            Add(project, "commands.asset", 50, "Commands", FlowTree(), w =>
            {
                w.Write(2);
                WriteSection(w, "opening", new("say", "", 1), new("say", "", 2));
                WriteSection(w, "different", new FlowRow("say", "", 2));
            });
            AddTexts(project, "en", ("opening", 1, "First family."), ("other", 2, "Key reused elsewhere."));
            AddTextObject(project, "other-story-en.assets", "OtherStory_en", ("opening", 1, "Second family."));
            var report = ProjectTextService.Run(project, buildVoiceIndex: false);
            Require(report.Errors.Count == 0 && project.Lines.Count == 3 &&
                project.Lines.All(line => line.Speaker.Length == 0 && line.Kind == "script-text"),
                "A line with an ambiguous localization family or a repeated global key acquired a narrator");
        });

        test("TASK-025 Unity counts physical same-locale rows before joining an unlabeled key", () =>
        {
            var project = Fixture(root, "duplicate-locale-rows");
            Add(project, "commands.asset", 54, "Commands", FlowTree(), w =>
            {
                w.Write(1);
                WriteSection(w, "", new("say", "", 1), new("say", "", 2));
            });
            Add(project, "translations_en.assets", 55, "Lines_en", DialogueTree(label: false), w =>
            {
                w.Write(2); w.Write(1); String(w, "First occurrence."); w.Write(2); String(w, "Unique row.");
            });
            Add(project, "translations.en.assets", 56, "Lines_en", DialogueTree(label: false), w =>
            {
                w.Write(1); w.Write(1); String(w, "Second occurrence.");
            });
            Add(project, "translations_zh-cn.assets", 57, "Lines_zh-cn", DialogueTree(label: false), w =>
            {
                w.Write(1); w.Write(2); String(w, "唯一一行。");
            });

            var report = ProjectTextService.Run(project, buildVoiceIndex: false);
            Require(report.Errors.Count == 0 && project.Lines.Count == 3 &&
                project.Lines.Single(line => line.Original == "Unique row.") is { Kind: "narration", Translation: "唯一一行。" },
                "A valid unique unscoped key across languages lost its binding");
            Require(project.Lines.Where(line => line.Original.EndsWith("occurrence.", StringComparison.Ordinal))
                .All(line => line is { Speaker: "", Kind: "script-text", SpeakerBindingStatus: "conflict" }),
                "Two physical rows in the same locale were counted as one unscoped speaker target");
        });

        test("TASK-025 Unity extracts valid dialogue when an optional declaration index is invalid", () =>
        {
            var project = Fixture(root, "mixed-invalid-declaration");
            Add(project, "mixed.asset", 62, "SceneAndVariables", [.. DialogueTree(label: true), .. VariableTree()], w =>
            {
                w.Write(1); String(w, "intro"); w.Write(1); String(w, "Valid line.");
                w.Write(0);
                w.Write(1); String(w, "alias"); w.Write(0); w.Write(99);
                w.Write(1); String(w, "A value");
                w.Write(0); w.Write(0);
            });

            var report = ProjectTextService.Run(project, buildVoiceIndex: false);
            Require(project.Lines is [{ Original: "Valid line.", Kind: "script-text", SpeakerBindingStatus: "missing" }],
                "An out-of-range optional declaration index discarded the verified dialogue table");
            Require(report.Errors.Count == 0 && report.ParsedScripts == 1 && report.Pending.Any(note =>
                note.Contains("mixed.asset", StringComparison.Ordinal) && note.Contains("说话人", StringComparison.Ordinal)),
                "The invalid speaker declaration was not diagnosed independently of successful dialogue extraction");
        });

        test("TASK-025 Unity collapses a proven stripped copy into its embedded localization family", () =>
        {
            var project = TransportCopy(root, "equal-copy", "", translated: true);
            var report = ProjectTextService.Run(project, buildVoiceIndex: false);
            Require(report.Errors.Count == 0 && project.Lines is [{ Original: "Original line.", Kind: "narration", Translation: "译文。" } line] &&
                line.SourceScript.Contains("locale_en-us.assets", StringComparison.Ordinal),
                "An equivalent stripped table duplicated originals or hid the exact narrator and the translated reading");
            string detail = JsonSerializer.Serialize(report.Scripts);
            Require(detail.Contains("\"deduplicatedSource\":", StringComparison.Ordinal) && detail.Contains("\"canonicalSource\":", StringComparison.Ordinal) &&
                detail.Contains("transport.assets", StringComparison.Ordinal), "The table copy and retained source were not recorded");
        });

        test("TASK-025 Unity keeps different typed tables and cannot collapse an isolated embedded table", () =>
        {
            foreach (var (name, value, localized) in new[] { ("different-blank", " ", true), ("single-locale", "", false) })
            {
                var project = TransportCopy(root, name, value, localized);
                var report = ProjectTextService.Run(project, buildVoiceIndex: false);
                Require(report.Errors.Count == 0 && project.Lines.Count(line => !line.PatchOnly) == 2 &&
                    project.Lines.Where(line => !line.PatchOnly).All(line => line.SpeakerBindingStatus == "conflict"),
                    "An uncertain copy hid a separate localization source or made its narrator authoritative: " + name);
            }
        });
    }

    private static ProjectSession TransportCopy(string root, string name, string strippedBlank, bool translated)
    {
        var project = Fixture(root, name);
        project.Document.SourceRoot = project.Root;
        string data = "Story_Data";
        string managed = Directory.CreateDirectory(Path.Combine(project.Root, data, "Managed")).FullName;
        string assembly = typeof(Task025UnitySpeakerTests).Assembly.Location;
        File.Copy(assembly, Path.Combine(managed, Path.GetFileName(assembly)), overwrite: true);
        AddObject(project, data + "/scripts.assets", 31, 115, null, Pack(w =>
        {
            String(w, "TransportFixture"); w.Write(0); w.Write(new byte[16]);
            String(w, "TransportFixture"); String(w, "SpeakerFixtures"); String(w, Path.GetFileName(assembly));
        }), null, null);
        Add(project, data + "/transport.assets", 65, "Lines_en-us", null,
            w => WriteTexts(w, ("intro", 1, "Original line."), ("intro", 2, strippedBlank)), "scripts.assets", TransportTypeHash);
        Add(project, data + "/locale_en-us.assets", 66, "Lines_en-us", DialogueTree(label: true),
            w => WriteTexts(w, ("intro", 1, "Original line."), ("intro", 2, "")), scriptTypeHash: TransportTypeHash);
        if (translated)
            Add(project, data + "/locale_zh-cn.assets", 67, "Lines_zh-cn", DialogueTree(label: true),
                w => WriteTexts(w, ("intro", 1, "译文。")), scriptTypeHash: TransportTypeHash);
        Add(project, data + "/cue.asset", 68, "Commands", FlowTree(), w =>
        {
            w.Write(1); WriteSection(w, "intro", new FlowRow("say", "", 1));
        });
        return project;
    }

    private static ProjectSession Fixture(string root, string name)
    {
        string path = Path.Combine(root, "task025-unity-speaker-" + name);
        Directory.CreateDirectory(path);
        return new() { Root = path, Document = new() { Engine = UnityGame.Engine } };
    }

    private static void AddTexts(ProjectSession project, string locale, params (string Label, int Key, string Text)[] rows) =>
        AddTextObject(project, "translations_" + locale + ".assets", "Lines_" + locale, rows);

    private static void AddTextObject(ProjectSession project, string package, string name, params (string Label, int Key, string Text)[] rows) =>
        Add(project, package, 10, name, DialogueTree(label: true), w => WriteTexts(w, rows));

    private static void WriteTexts(BinaryWriter writer, params (string Label, int Key, string Text)[] rows)
    {
        writer.Write(rows.Length);
        foreach (var row in rows) { String(writer, row.Label); writer.Write(row.Key); String(writer, row.Text); }
    }

    private static UnityTextField[] DialogueTree(bool label) =>
        [new(1, "vector", "dialogue", -1, 0), .. Array(2, "DialogueRecord"),
         .. label ? new UnityTextField[] { new(4, "string", "label", -1, 0) } : [],
         new(4, "int", "key", 4, 0), new(4, "string", "text", -1, 0)];

    private static UnityTextField[] FlowTree() =>
        [new(1, "vector", "groups", -1, 0), .. Array(2, "SceneRecord"), new(4, "string", "section", -1, 0),
         new(4, "vector", "operations", -1, 0), .. Array(5, "ActionRecord"), new(7, "string", "opcode", -1, 0),
         new(7, "string", "who", -1, 0), new(7, "int", "text_id", 4, 0)];

    private static UnityTextField[] RoleTree() =>
        [new(1, "vector", "characterKeys", -1, 0), .. Array(2, "string"),
         new(1, "vector", "characterValues", -1, 0), .. Array(2, "CharacterData"),
         new(4, "string", "name", -1, 0), new(4, "bool", "dynamic", 1, Align)];

    private static UnityTextField[] VariableTree() =>
        [new(1, "vector", "scopes", -1, 0), .. Array(2, "string"), new(1, "vector", "declarations", -1, 0),
         .. Array(2, "Declaration"), new(4, "string", "name", -1, 0), new(4, "int", "type", 4, 0), new(4, "int", "index", 4, 0),
         new(1, "vector", "stringList", -1, 0), .. Array(2, "string"),
         new(1, "vector", "floatList", -1, 0), .. Array(2, "float", 4),
         new(1, "vector", "expressionList", -1, 0), .. Array(2, "Expression"), new(4, "string", "data", -1, 0)];

    private static UnityTextField[] DefinitionTree() =>
        [new(1, "vector", "variables", -1, 0), .. Array(2, "VariableDefinition"),
         new(4, "string", "variable", -1, 0), new(4, "string", "definition", -1, 0)];

    private static UnityTextField[] Array(int level, string type, int size = -1) =>
        [new(level, "Array", "Array", -1, Align), new(level + 1, "int", "size", 4, 0), new(level + 1, type, "data", size, 0)];

    private static void WriteSection(BinaryWriter writer, string label, params FlowRow[] rows)
    {
        String(writer, label); writer.Write(rows.Length);
        foreach (var row in rows) { String(writer, row.Operation); String(writer, row.Speaker); writer.Write(row.Key); }
    }

    private static void Add(ProjectSession project, string package, long id, string name, UnityTextField[]? fields,
        Action<BinaryWriter> payload, string? external = null, string? scriptTypeHash = null)
    {
        UnityTextField[]? tree = fields == null ? null : [new(0, "MonoBehaviour", "Base", -1, 0), new(1, "PPtr<GameObject>", "m_GameObject", 12, 0),
            new(1, "UInt8", "m_Enabled", 1, Align), new(1, "PPtr<MonoScript>", "m_Script", 12, 0),
            new(2, "int", "m_FileID", 4, 0), new(2, "SInt64", "m_PathID", 8, 0), new(1, "string", "m_Name", -1, 0), .. fields];
        byte[] body = Pack(w =>
        {
            w.Write(0); w.Write(0L); Bool(w, true); w.Write(external == null ? 0 : 1); w.Write(31L); String(w, name);
            payload(w);
        });
        AddObject(project, package, id, 114, tree, body, external, scriptTypeHash);
    }

    private static void AddObject(ProjectSession project, string package, long id, int classId, UnityTextField[]? tree,
        byte[] body, string? external, string? scriptTypeHash)
    {
        string path = Path.Combine(project.Root, package);
        WriteAsset(path, id, classId, tree, body, external, scriptTypeHash);
        var failures = new List<string>();
        var entries = LegacyArchives.Read(path, UnityGame.Serialized, default, (_, _, reason) => failures.Add(reason)).ToArray();
        Require(failures.Count == 0 && entries.Length == 1, "Fixture did not produce its embedded object: " + string.Join(" / ", failures));
        var entry = entries[0];
        string raw = path + ".raw";
        using (var input = File.OpenRead(path))
        {
            input.Position = entry.Offset;
            byte[] indexed = new byte[checked((int)entry.Length)];
            input.ReadExactly(indexed);
            File.WriteAllBytes(raw, indexed);
        }
        project.Assets.Add(new()
        {
            Id = package + "/" + entry.Name, Package = package, Name = entry.Name, RawPath = raw, Sha256 = SafeFiles.HashFile(raw),
            Offset = entry.Offset, StoredSize = entry.Length, DecodedSize = entry.Length, UnityClassId = entry.UnityClassId,
            UnityScript = entry.UnityScript
        });
    }

    private static void WriteAsset(string path, long id, int classId, UnityTextField[]? tree, byte[] body,
        string? external, string? scriptTypeHash)
    {
        using var names = new MemoryStream();
        using var strings = new BinaryWriter(names, Encoding.UTF8, leaveOpen: true);
        var offsets = tree?.Select(field => (StringIndex(field.Type), StringIndex(field.Name))).ToArray();
        byte[] metadata = Pack(w =>
        {
            CString(w, "2019.4.20f1"); w.Write(19); w.Write(tree != null); w.Write(1);
            w.Write(classId); w.Write(false); w.Write((short)-1);
            if (classId == 114) w.Write(scriptTypeHash == null ? new byte[16] : Convert.FromHexString(scriptTypeHash));
            w.Write(new byte[16]);
            if (tree != null)
            {
                w.Write(tree.Length); w.Write((int)names.Length);
                for (int i = 0; i < tree.Length; i++)
                {
                    w.Write((short)1); w.Write((byte)tree[i].Level); w.Write((byte)0);
                    w.Write(offsets![i].Item1); w.Write(offsets[i].Item2); w.Write(tree[i].Size);
                    w.Write(i); w.Write(tree[i].Flags); w.Write(0L);
                }
                w.Write(names.ToArray()); w.Write(0);
            }
            w.Write(1); Pad(w);
            w.Write(id); w.Write(0); w.Write(body.Length); w.Write(0);
            w.Write(0); w.Write(external == null ? 0 : 1);
            if (external != null) { CString(w, ""); w.Write(new byte[20]); CString(w, external); }
            w.Write(0); w.Write((byte)0);
        });
        int data = (metadata.Length + 20 + 15) & ~15;
        var header = new byte[20];
        BinaryPrimitives.WriteInt32BigEndian(header, metadata.Length);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), data + body.Length);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(8), 21);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(12), data);
        using var output = File.Create(path);
        output.Write(header); output.Write(metadata); output.Write(new byte[data - 20 - metadata.Length]); output.Write(body);

        int StringIndex(string value)
        {
            int offset = checked((int)names.Position);
            CString(strings, value);
            return offset;
        }
    }

    private static byte[] Pack(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        write(writer);
        return stream.ToArray();
    }

    private static void Bool(BinaryWriter writer, bool value) { writer.Write(value); Pad(writer); }
    private static void Pad(BinaryWriter writer) => writer.Write(new byte[-(int)writer.BaseStream.Position & 3]);
    private static void CString(BinaryWriter writer, string value) { writer.Write(Encoding.UTF8.GetBytes(value)); writer.Write((byte)0); }
    private static void String(BinaryWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        writer.Write(bytes.Length); writer.Write(bytes); Pad(writer);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}

namespace SpeakerFixtures
{
    public sealed class TransportFixture : UnityEngine.ScriptableObject
    {
        public List<TransportRow> dialogue = [];
    }

    [Serializable]
    public struct TransportRow
    {
        public string label;
        public int key;
        public string text;
    }
}

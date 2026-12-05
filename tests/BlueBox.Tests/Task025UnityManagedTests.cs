using System.Buffers.Binary;
using System.IO;
using System.Text;
using BlueBox.Core;

internal static class Task025UnityManagedTests
{
    private const long ScriptId = -451;
    private const string ScriptNamespace = "Fixture.Scenarios";
    private const string AssemblyName = "BlueBox.Tests";
    private const string PropertyHash = "00112233445566778899AABBCCDDEEFF";

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-025 Unity stripped MonoScript headers retain class identity across versions and byte orders", () =>
        {
            foreach (var (version, format, bigEndian, editorScript) in new[]
            {
                ("5.0.0f4", 14, false, true), ("2018.1.0f2", 17, false, true),
                ("2018.2.0f2", 17, false, false), ("2019.4.20f1", 21, false, false),
                ("2023.2.8f1", 22, true, false)
            })
            {
                var project = Fixture(root, version);
                var monoScript = WriteObject(project, "scripts.assets", 115, ScriptId, version, format, bigEndian,
                    ScriptBody(bigEndian, editorScript));
                Require(monoScript.UnityScript is { PathId: ScriptId, Name: "Table source", ClassName: "SerializedTable",
                    Namespace: ScriptNamespace, AssemblyName: AssemblyName }, $"The class-115 player header was lost for Unity {version}.");
                Require(monoScript.UnityScript is { ExecutionOrder: -12, PropertiesHash: PropertyHash },
                    "Execution order or Hash128 was lost.");
            }
        });

        test("TASK-025 Unity stripped MonoBehaviour keeps a signed external MonoScript pointer", () =>
        {
            var project = Fixture(root, "external-pointer");
            var behaviour = WriteObject(project, "content.assets", 114, 911, "2023.2.8f1", 22, true,
                BehaviourBody(bigEndian: true, fileId: 1), "scripts.assets");
            Require(behaviour.UnityScript is { PathId: 911, Member: "content.assets", Name: "Table instance",
                Script: { FileId: 1, PathId: ScriptId, Member: "scripts.assets" } }, "The external m_Script pointer was lost or changed.");
        });

        test("TASK-025 Unity stripped MonoScript rejects truncated class identity", () =>
        {
            var project = Fixture(root, "short-script");
            var script = WriteObject(project, "scripts.assets", 115, ScriptId, "2019.4.20f1", 21, false,
                ScriptBody(bigEndian: false, editorScript: false)[..^4]);
            Require(script.UnityScript is { ClassName: null, AssemblyName: null } && File.Exists(script.RawPath),
                "A truncated MonoScript yielded class metadata or was lost from the catalog.");
        });

        test("TASK-025 Unity restores managed fields in serialization order and reads the typed dialogue", () =>
        {
            var project = Fixture(root, "synthesized-tree");
            InstallTestAssembly(project);
            var (behaviour, script) = AddTable(project);
            var layout = Resolve(project, behaviour, out string? evidence);
            Require(layout != null && evidence?.Contains(script.Id, StringComparison.Ordinal) == true,
                "The managed layout did not retain the exact MonoScript source.");
            var top = layout!.Fields.Where(field => field.Level == 1).ToArray();
            Require(top.Select(field => field.Name).SequenceEqual(["m_GameObject", "m_Enabled", "m_Script", "m_Name",
                "rowCount", "subtitle", "warm", "cold", "letter", "marks", "dialogue", "anchor", "position"]),
                "Inherited, attributed or excluded managed fields were ordered or filtered incorrectly.");
            Require(top.Any(field => field is { Name: "anchor", Type: "PPtr<Anchor>", Size: 12 }) &&
                top.Any(field => field is { Name: "letter", Size: 2 }) &&
                layout.Fields.Any(field => field is { Name: "mood", Type: "SInt32", Size: 4 }),
                "UnityEngine.Object, char, or enum were assigned the wrong width.");
            var rows = LegacyArchives.ReadUnityMonoBehaviour(File.ReadAllBytes(behaviour.RawPath), layout, default).Rows;
            Require(rows.Single() is { Label: "prologue", Key: "-3", Speaker: "Iris", Text: "The station is quiet." },
                "The synthesized tree could not decode the full serialized object.");
        });

        test("TASK-025 Unity refuses missing, corrupt and nonlocal managed assemblies", () =>
        {
            foreach (string state in new[] { "missing", "corrupt", "external" })
            {
                var project = Fixture(root, "assembly-" + state);
                var managed = ManagedDirectory(project);
                if (state == "corrupt") File.WriteAllBytes(Path.Combine(managed, AssemblyName + ".dll"), [0x4D, 0x5A, 0]);
                if (state == "external") File.Copy(typeof(Task025UnityManagedTests).Assembly.Location,
                    Path.Combine(project.Document.SourceRoot, AssemblyName + ".dll"), overwrite: true);
                var (behaviour, _) = AddTable(project, assembly: state == "external" ? "../" + AssemblyName + ".dll" : AssemblyName);
                Require(Resolve(project, behaviour, out _) == null, state + " metadata yielded a managed layout.");
            }
        });

        test("TASK-025 Unity reopens the exact class metadata for a pre-upgrade stripped index", () =>
        {
            var project = Fixture(root, "old-index");
            InstallTestAssembly(project);
            var (behaviour, script) = AddTable(project);
            behaviour.UnityScript = new("content.assets", 911);
            script.UnityScript = new("scripts.assets", ScriptId);
            Require(Resolve(project, behaviour, out _) != null, "The old stripped index could not be parsed again from its original packages.");
        });

        test("TASK-025 Unity retained stripped indexes reject metadata from changed archives", () =>
        {
            var project = Fixture(root, "changed-original");
            InstallTestAssembly(project);
            var (behaviour, script) = AddTable(project);
            string path = Path.Combine(project.Document.SourceRoot, script.Package);
            project.Document.SourceFingerprints.Add(path, SafeFiles.HashFile(path));
            script.UnityScript = new("scripts.assets", ScriptId);
            byte[] bytes = File.ReadAllBytes(path);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan((int)script.Offset + 16), -13);
            File.WriteAllBytes(path, bytes);
            Require(Resolve(project, behaviour, out _) == null, "A modified archive supplied replacement metadata for a retained asset.");
        });

        test("TASK-025 Unity rejects conflicting external MonoScript paths", () =>
        {
            var project = Fixture(root, "duplicate-script-id");
            InstallTestAssembly(project);
            var (behaviour, script) = AddTable(project);
            project.Assets.Add(new() { Id = "duplicate", Package = script.Package, UnityClassId = 115, UnityScript = script.UnityScript });
            Require(Resolve(project, behaviour, out _) == null, "A conflicting MonoScript was selected arbitrarily.");
        });
    }

    private static UnityTextLayout? Resolve(ProjectSession project, AssetRecord behaviour, out string? evidence)
    {
        using var managed = new UnityManagedTypeTrees(project, default);
        return managed.Resolve(behaviour, out evidence);
    }

    private static (AssetRecord Behaviour, AssetRecord Script) AddTable(ProjectSession project, string assembly = AssemblyName)
    {
        var script = WriteObject(project, "scripts.assets", 115, ScriptId, "2019.4.20f1", 21, false,
            ScriptBody(bigEndian: false, editorScript: false, assembly: assembly));
        var behaviour = WriteObject(project, "content.assets", 114, 911, "2019.4.20f1", 21, false,
            BehaviourBody(bigEndian: false, fileId: 1, w =>
            {
                w.Int(1); w.Text("Fixture subtitle");
                w.Byte(1); w.Align(); w.Byte(0); w.Align(); w.Short(0x5B57); w.Align();
                w.Int(3); w.Bytes([10, 20, 30]); w.Align();
                w.Int(1); w.Text("prologue"); w.Int(-3); w.Text("Iris"); w.Text("The station is quiet."); w.Int(1);
                w.Int(2); w.Long(391);
                w.Int(0x3F800000); w.Int(0x3F000000);
            }), "scripts.assets");
        return (behaviour, script);
    }

    private static string ManagedDirectory(ProjectSession project) =>
        Directory.CreateDirectory(Path.Combine(project.Document.SourceRoot, "Story_Data", "Managed")).FullName;

    private static void InstallTestAssembly(ProjectSession project) =>
        File.Copy(typeof(Task025UnityManagedTests).Assembly.Location, Path.Combine(ManagedDirectory(project), AssemblyName + ".dll"), overwrite: true);

    private static ProjectSession Fixture(string root, string name)
    {
        string path = Path.Combine(root, "task025-managed-" + name);
        string source = Path.Combine(path, "source");
        Directory.CreateDirectory(Path.Combine(source, "Story_Data"));
        return new() { Root = path, Document = new() { Engine = "Unity", SourceRoot = source } };
    }

    private static byte[] ScriptBody(bool bigEndian, bool editorScript, string className = "SerializedTable", string assembly = AssemblyName) =>
        Write(bigEndian, w =>
        {
            w.Text("Table source"); w.Int(-12); w.Bytes(Convert.FromHexString(PropertyHash));
            w.Text(className); w.Text(ScriptNamespace); w.Text(assembly);
            if (editorScript) w.Byte(0);
        });

    private static byte[] BehaviourBody(bool bigEndian, int fileId, Action<Writer>? values = null) => Write(bigEndian, w =>
    {
        w.Int(0); w.Long(0); w.Byte(1); w.Align(); w.Int(fileId); w.Long(ScriptId); w.Text("Table instance");
        values?.Invoke(w);
    });

    private static AssetRecord WriteObject(ProjectSession project, string member, int classId, long id, string version,
        int format, bool bigEndian, byte[] body, string? external = null)
    {
        int headerSize = format == 22 ? 48 : 20;
        int typeId = format < 16 && classId == 114 ? -1 : classId;
        byte[] metadata = Write(bigEndian, w =>
        {
            w.CString(version); w.Int(19); w.Byte(0);
            w.Int(1); w.Int(typeId);
            if (format >= 16) w.Byte(0);
            if (format >= 17) w.Short(-1);
            if (classId == 114) w.Bytes(new byte[16]);
            w.Bytes(new byte[16]);
            w.Int(1); w.Align(headerSize); w.Long(id);
            if (format == 22) w.Long(0);
            else w.Int(0);
            w.Int(body.Length); w.Int(format >= 16 ? 0 : typeId);
            if (format < 16) w.Short(classId);
            if (format < 17) w.Short(0);
            if (format is 15 or 16) w.Byte(0);
            w.Int(0); // Local serialized script table.
            w.Int(external == null ? 0 : 1);
            if (external != null)
            {
                w.CString(""); w.Bytes(new byte[20]); w.CString(external);
            }
            if (format >= 20) w.Int(0);
            w.CString("");
        });
        int offset = (headerSize + metadata.Length + 15) & ~15;
        byte[] file = new byte[offset + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(file, metadata.Length);
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(4), file.Length);
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(8), format);
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(12), offset);
        file[16] = bigEndian ? (byte)1 : (byte)0;
        if (format == 22)
        {
            BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(20), metadata.Length);
            BinaryPrimitives.WriteInt64BigEndian(file.AsSpan(24), file.Length);
            BinaryPrimitives.WriteInt64BigEndian(file.AsSpan(32), offset);
        }
        metadata.CopyTo(file, headerSize);
        body.CopyTo(file, offset);
        string package = Path.Combine("Story_Data", member);
        string path = Path.Combine(project.Document.SourceRoot, package);
        File.WriteAllBytes(path, file);
        var slices = LegacyArchives.Read(path, UnityGame.Serialized, default, null).ToArray();
        var slice = slices.Single();
        string raw = Path.Combine(project.Root, member + ".raw");
        File.WriteAllBytes(raw, body);
        var asset = new AssetRecord
        {
            Id = package + "/" + slice.Name, Package = package, Name = slice.Name, Offset = slice.Offset,
            RawPath = raw, Sha256 = SafeFiles.HashFile(raw), StoredSize = slice.Length, DecodedSize = body.Length,
            UnityClassId = slice.UnityClassId, UnityScript = slice.UnityScript
        };
        project.Assets.Add(asset);
        return asset;
    }

    private static byte[] Write(bool bigEndian, Action<Writer> action)
    {
        using var stream = new MemoryStream();
        action(new(stream, bigEndian));
        return stream.ToArray();
    }

    private sealed class Writer(Stream stream, bool bigEndian)
    {
        internal void Byte(byte value) => stream.WriteByte(value);
        internal void Bytes(ReadOnlySpan<byte> bytes) => stream.Write(bytes);
        internal void Align(int origin = 0) => Bytes(new byte[-((int)stream.Position + origin) & 3]);

        internal void CString(string value)
        {
            Bytes(Encoding.UTF8.GetBytes(value)); Byte(0);
        }

        internal void Text(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            Int(bytes.Length); Bytes(bytes); Align();
        }

        internal void Short(int value)
        {
            Span<byte> bytes = stackalloc byte[2];
            if (bigEndian) BinaryPrimitives.WriteInt16BigEndian(bytes, (short)value);
            else BinaryPrimitives.WriteInt16LittleEndian(bytes, (short)value);
            Bytes(bytes);
        }

        internal void Int(int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            if (bigEndian) BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            else BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
            Bytes(bytes);
        }

        internal void Long(long value)
        {
            Span<byte> bytes = stackalloc byte[8];
            if (bigEndian) BinaryPrimitives.WriteInt64BigEndian(bytes, value);
            else BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
            Bytes(bytes);
        }
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidDataException(message);
    }
}

// These types supply metadata for the fixture. The fixture assembly is parsed from disk.
namespace Fixture.Scenarios
{
    public abstract class TableBase<T> : UnityEngine.ScriptableObject
    {
        public T rowCount = default!;
        [UnityEngine.SerializeField] private string subtitle = "";
        public string GetSubtitle() => subtitle;
    }

    public sealed class SerializedTable : TableBase<int>
    {
        public bool warm;
        public bool cold;
        public char letter;
        public byte[] marks = [];
        public List<DialogueEntry> dialogue = [];
        public Anchor? anchor;
        public UnityEngine.Vector2 position;
        [NonSerialized] public int transient;
        public static int shared;
        public const int Constant = 7;
        public readonly int readOnly = 1;
        [field: UnityEngine.SerializeField] public int AutoProperty { get; set; }
        public object? Unsupported;
        public Dictionary<string, int> keys = [];
    }

    public class Anchor : UnityEngine.Object;
    public enum Mood { Calm, Pensive }

    [Serializable]
    public struct DialogueEntry
    {
        public string label;
        public int key;
        public string speaker;
        public string text;
        public Mood mood;
    }
}

namespace UnityEngine
{
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class SerializeField : Attribute;
    public class Object;
    public class ScriptableObject : Object;
    public struct Vector2 { public float x, y; }
}

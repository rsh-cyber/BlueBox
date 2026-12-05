using System.Text.Json;

namespace BlueBox.Core;

internal sealed record Live2DReference(string Path, string Role);

internal sealed record Live2DModelManifest(string Moc, int Textures, int Motions, int Expressions, IReadOnlyList<Live2DReference> References)
{
    internal const string AtlasRole = "纹理图集";
    internal const string BinaryRole = "模型二进制";

    internal static Live2DModelManifest Read(JsonElement root, bool modern)
    {
        RequireKind(root, JsonValueKind.Object);
        var files = root;
        if (modern)
        {
            var version = Field(root, "Version", JsonValueKind.Number);
            if (!version.TryGetInt32(out int revision) || revision != 3) throw InvalidManifest();
            files = Field(root, "FileReferences", JsonValueKind.Object);
            if (files.EnumerateObject().Any(property => property.Name is not ("Moc" or "Textures" or "Expressions" or "Motions" or
                "Physics" or "Pose" or "DisplayInfo" or "UserData" or "MotionSync"))) throw InvalidManifest();
            ValidateGroups(root);
        }
        else if (root.TryGetProperty("version", out var version) && version.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
            throw InvalidManifest();

        string moc = Text(Field(files, modern ? "Moc" : "model", JsonValueKind.String));
        if (!HasExtension(moc, modern ? ".moc3" : ".moc")) throw InvalidManifest();
        var references = new List<Live2DReference> { new(moc, BinaryRole) };
        var textures = Field(files, modern ? "Textures" : "textures", JsonValueKind.Array);
        int textureCount = textures.GetArrayLength();
        if (textureCount == 0) throw InvalidManifest();
        foreach (var texture in textures.EnumerateArray())
            AddReference(references, Text(texture), AtlasRole, ".png");

        string file = modern ? "File" : "file";
        string name = modern ? "Name" : "name";
        int expressionCount = 0;
        if (files.TryGetProperty(modern ? "Expressions" : "expressions", out var expressions))
        {
            RequireKind(expressions, JsonValueKind.Array);
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var expression in expressions.EnumerateArray())
            {
                RequireKind(expression, JsonValueKind.Object);
                if (!names.Add(Text(Field(expression, name, JsonValueKind.String)))) throw InvalidManifest();
                AddReference(references, Text(Field(expression, file, JsonValueKind.String)), "表情", ".json");
                expressionCount++;
            }
        }

        int motionCount = 0;
        if (files.TryGetProperty(modern ? "Motions" : "motions", out var motions))
        {
            RequireKind(motions, JsonValueKind.Object);
            foreach (var motionGroup in motions.EnumerateObject())
            {
                RequireKind(motionGroup.Value, JsonValueKind.Array);
                foreach (var motion in motionGroup.Value.EnumerateArray())
                {
                    RequireKind(motion, JsonValueKind.Object);
                    AddReference(references, Text(Field(motion, file, JsonValueKind.String)), "动作", modern ? ".json" : ".mtn");
                    OptionalNumeric(motion, modern ? "FadeInTime" : "fade_in");
                    OptionalNumeric(motion, modern ? "FadeOutTime" : "fade_out");
                    if (motion.TryGetProperty(modern ? "Sound" : "sound", out var sound))
                    {
                        string path = Text(sound);
                        if (AssetKinds.Classify(path).Kind != "audio") throw InvalidManifest();
                        AddReference(references, path, "动作音频");
                    }
                    if (modern && motion.TryGetProperty("MotionSync", out var motionSync)) _ = Text(motionSync);
                    motionCount++;
                }
            }
        }

        OptionalReference(modern ? "Physics" : "physics", "物理");
        OptionalReference(modern ? "Pose" : "pose", "姿势");
        if (modern)
        {
            OptionalReference("DisplayInfo", "显示信息");
            OptionalReference("UserData", "用户数据");
            OptionalReference("MotionSync", "动作同步");
        }
        return new(moc, textureCount, motionCount, expressionCount, references);

        void OptionalReference(string property, string role)
        {
            if (files.TryGetProperty(property, out var value)) AddReference(references, Text(value), role, ".json");
        }
    }

    private static void ValidateGroups(JsonElement root)
    {
        if (root.TryGetProperty("Groups", out var groups))
        {
            RequireKind(groups, JsonValueKind.Array);
            foreach (var group in groups.EnumerateArray())
            {
                RequireKind(group, JsonValueKind.Object);
                _ = Text(Field(group, "Target", JsonValueKind.String));
                _ = Text(Field(group, "Name", JsonValueKind.String));
                foreach (var id in Field(group, "Ids", JsonValueKind.Array).EnumerateArray()) _ = Text(id);
            }
        }
        if (root.TryGetProperty("HitAreas", out var areas))
        {
            RequireKind(areas, JsonValueKind.Array);
            foreach (var area in areas.EnumerateArray())
            {
                RequireKind(area, JsonValueKind.Object);
                _ = Text(Field(area, "Id", JsonValueKind.String));
                _ = Text(Field(area, "Name", JsonValueKind.String));
            }
        }
        if (root.TryGetProperty("Layout", out var layout))
        {
            RequireKind(layout, JsonValueKind.Object);
            foreach (var parameter in layout.EnumerateObject()) RequireNumber(parameter.Value);
        }
    }

    private static void AddReference(List<Live2DReference> references, string path, string role, string? extension = null)
    {
        if (references.Count >= 4096 || extension != null && !HasExtension(path, extension)) throw InvalidManifest();
        references.Add(new(path, role));
    }

    // Unity commonly imports raw model data and JSON settings as TextAssets named *.bytes.
    internal static bool HasExtension(string value, string extension) =>
        value.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ||
        value.EndsWith(extension + ".bytes", StringComparison.OrdinalIgnoreCase);

    private static JsonElement Field(JsonElement obj, string name, JsonValueKind kind)
    {
        if (!obj.TryGetProperty(name, out var value)) throw InvalidManifest();
        RequireKind(value, kind);
        return value;
    }

    private static string Text(JsonElement value)
    {
        RequireKind(value, JsonValueKind.String);
        string? text = value.GetString();
        if (string.IsNullOrWhiteSpace(text)) throw InvalidManifest();
        return text;
    }

    private static void OptionalNumeric(JsonElement obj, string property)
    {
        if (obj.TryGetProperty(property, out var value)) RequireNumber(value);
    }

    private static void RequireNumber(JsonElement value)
    {
        RequireKind(value, JsonValueKind.Number);
        if (!value.TryGetDouble(out double number) || !double.IsFinite(number)) throw InvalidManifest();
    }

    private static void RequireKind(JsonElement value, JsonValueKind kind)
    {
        if (value.ValueKind != kind) throw InvalidManifest();
    }

    private static InvalidDataException InvalidManifest() => new("Live2D 模型清单字段不符。");
}

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using BlueBox.Core;

namespace BlueBox.Cli;

internal static class ToolLibraryCli
{
    internal sealed record Change(string Action, string Id, int ExpectedRevision, LibraryTool? Tool = null, string? Script = null);

    internal static readonly string[] SearchFields = ["query", "engine", "extension", "magic", "runtime", "category",
        "stage", "inputKind", "recipeKind", "hasProject", "hasDialogue", "hasReference", "hasPatch"];

    private static readonly JsonSerializerOptions Strict = new(DataJson.LineOptions)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(), AllowDuplicateProperties = false,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 10
    };

    internal static JsonNode Schema()
    {
        static JsonObject Id() => new() { ["type"] = "string", ["pattern"] = ToolLibrary.IdPattern,
            ["minLength"] = 1, ["maxLength"] = 64 };
        var tool = Strict.GetJsonSchemaAsNode(typeof(LibraryTool),
            new JsonSchemaExporterOptions { TreatNullObliviousAsNonNullable = true });
        var fields = tool["properties"]!.AsObject();
        fields.Remove("conditions");
        fields["id"] = Id();
        return new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false,
            ["properties"] = new JsonObject
            {
                ["id"] = Id(),
                ["expectedRevision"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = int.MaxValue },
                ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("save", "delete", "restore-backup") },
                ["tool"] = tool,
                ["script"] = new JsonObject { ["type"] = "string", ["minLength"] = 1,
                    ["description"] = "UTF-8 source text up to 256 KiB. Stored locally, never run." }
            },
            ["required"] = new JsonArray("action", "id", "expectedRevision"),
            ["if"] = new JsonObject { ["properties"] = new JsonObject { ["action"] = new JsonObject { ["const"] = "save" } } },
            ["then"] = new JsonObject { ["required"] = new JsonArray("tool", "script") },
            ["else"] = new JsonObject { ["properties"] = new JsonObject { ["tool"] = false, ["script"] = false,
                ["expectedRevision"] = new JsonObject { ["minimum"] = 1 } } }
        };
    }

    internal static CommandLine Bind(string command, JsonElement arguments)
    {
        try { return new(command, null, new(StringComparer.Ordinal), toolChange: Parse(arguments)); }
        catch (ArgumentException error) { throw McpError.Parameters(error.Message); }
    }

    private static Change Parse(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new ArgumentException("需要本机工具操作对象。");
        Change change;
        try { change = value.Deserialize<Change>(Strict) ?? throw new JsonException(); }
        catch (JsonException) { throw new ArgumentException("本机工具请求字段、类型或格式无效。"); }
        if (!ToolLibrary.ValidId(change.Id) || change.ExpectedRevision < 0)
            throw new ArgumentException("需要有效的工具 id 和非负 expectedRevision。ID 仅限 1 至 64 位小写字母、数字或短横线，不能以短横线开头或使用设备名。");
        if (change.Action == "save")
        {
            if (change.Tool != null && value.GetProperty("tool").TryGetProperty("conditions", out _))
                throw new ArgumentException("适用条件只由随包工具索引声明。");
            if (change.Tool == null || change.Tool.Id != change.Id || string.IsNullOrWhiteSpace(change.Script))
                throw new ArgumentException("保存需要 tool.id 与 id 一致及非空的 script。");
        }
        else if (change.Action is not ("delete" or "restore-backup") || change.ExpectedRevision == 0 ||
            value.TryGetProperty("tool", out _) || value.TryGetProperty("script", out _))
            throw new ArgumentException("删除或恢复仅接受 action、id 与当前 expectedRevision。");
        return change;
    }

    private static Change Read(string input)
    {
        using var file = File.OpenRead(input);
        if (file.Length > 2 * 1024 * 1024) throw new ArgumentException("本机工具 JSON 超过 2 MiB。");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        try
        {
            using var doc = JsonDocument.Parse(bytes.AsMemory(bytes.AsSpan().StartsWith(new byte[] { 239, 187, 191 }) ? 3 : 0),
                new JsonDocumentOptions { MaxDepth = 10 });
            return Parse(doc.RootElement);
        }
        catch (JsonException) { throw new ArgumentException("需要有效 UTF-8 工具 JSON。"); }
    }

    internal static AgentResult Execute(AgentCommands service, CommandLine options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool list = options.Name == "tool-library list";
        int limit = options.Number("--limit") ?? (list ? 50 : 5);
        if (limit is < 1 or > 100) throw new ArgumentException("limit 应在 1–100。");
        string? query = options.Get("--query");
        if (options.Name == "compatibility search")
        {
            if (query == null) throw new ArgumentException("兼容性查询需要 --query。");
            return new(new { items = CompatibilityLibrary.Search(query, limit) });
        }
        var library = service.Tools;
        if (options.Name == "tool-library get") return new(library.Get(options.Input!, token));
        if (options.Name == "tool-library manage")
        {
            var change = options.ToolChange ?? Read(options.Input!);
            if (change.Action == "delete")
            {
                library.Delete(change.Id, change.ExpectedRevision, token);
                return new(new { change.Action, change.Id, deleted = true });
            }
            var saved = change.Action == "save"
                ? library.Save(change.Tool!, change.Script!, change.ExpectedRevision, token)
                : library.RestoreBackup(change.Id, change.ExpectedRevision, token);
            return new(new { change.Action, change.Id, saved.Source, saved.Revision, saved.HasBackup });
        }
        if (!list && !SearchFields.Any(field => options.Has("--" + JsonNamingPolicy.KebabCaseLower.ConvertName(field))))
            throw new ArgumentException("请提供查询条件，浏览请使用 tool-library list。");
        bool? BooleanOption(string option) => options.Get(option) switch
        {
            null => null, "true" => true, "false" => false,
            _ => throw new ArgumentException($"{option} 需要 true 或 false。")
        };
        return new(library.Search(new ToolQuery(query, options.Get("--category"), options.Get("--extension"),
            options.Get("--magic"), options.Get("--engine"), options.Get("--runtime"), options.Get("--source"),
            limit, !list && !options.Has("--no-semantic"), options.Number("--offset") ?? 0,
            options.Get("--stage"), options.Get("--input-kind"), options.Get("--recipe-kind"),
            BooleanOption("--has-project"), BooleanOption("--has-dialogue"), BooleanOption("--has-reference"), BooleanOption("--has-patch")), token));
    }
}

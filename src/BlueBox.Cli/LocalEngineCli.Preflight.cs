using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BlueBox.Core;

namespace BlueBox.Cli;

internal static partial class LocalEngineCli
{
    private sealed record DraftIssue(string Path, string Message);
    private sealed record PreviewInput(string ExecutionKind, JsonElement Proposal = default);

    // The envelope is strict. Accept malformed *draft fields* to report them with their paths.
    internal static object PreflightSchema => new
    {
        type = "object",
        additionalProperties = false,
        required = new[] { "executionKind" },
        properties = new
        {
            executionKind = new { type = "string", @enum = new[] { "reader-route", "declarative-archive", "ai-recipe" } },
            proposal = new { type = "object", description = "Omit for a branch-specific template." }
        }
    };

    internal static CommandLine BindMcpPreflight(string command, JsonElement arguments)
    {
        try
        {
            var request = arguments.Deserialize<PreviewInput>(ProposalJson);
            if (request == null || request.ExecutionKind is not ("reader-route" or "declarative-archive" or "ai-recipe") ||
                request.Proposal.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
                throw McpError.Parameters("Expected executionKind and optional proposal object.");
            return new(command, null, new(StringComparer.Ordinal) { ["--recipe-kind"] = request.ExecutionKind },
                preflight: request.Proposal);
        }
        catch (JsonException error) { throw McpError.Parameters("Invalid preflight arguments: " + error.Message); }
    }

    internal static AgentResult Preflight(CommandLine options, CancellationToken token)
    {
        string kind = options.Get("--recipe-kind")!;
        string extra = kind switch
        {
            "reader-route" => "readerRoute",
            "declarative-archive" => "declarativeSpec",
            "ai-recipe" => "algorithmNotes",
            _ => throw new ArgumentException("recipe-kind 应为 reader-route、declarative-archive 或 ai-recipe。")
        };
        bool ai = kind == "ai-recipe";
        var schema = ProposalSchema["properties"]!["proposal"]!.DeepClone().AsObject();
        var fields = schema["properties"]!.AsObject();
        foreach (var branch in new[] { "readerRoute", "declarativeSpec" })
            if (branch != extra) fields.Remove(branch);
        fields["executionKind"]!["enum"] = new JsonArray(kind);
        string[] required = [.. schema["required"]!.AsArray().Select(p => p!.GetValue<string>()), extra];
        schema["required"] = JsonSerializer.SerializeToNode(required);
        string[] allowed = fields.Select(p => p.Key).ToArray();
        var issues = new List<DraftIssue>();
        JsonElement draft = options.Preflight;
        if (options.Get("--proposal") is string path)
        {
            ReadOnlySpan<byte> bytes = ReadJsonBytes(path, token);
            if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
            try { draft = JsonSerializer.Deserialize<JsonElement>(bytes, ProposalJson); }
            catch (JsonException error) { issues.Add(new(error.Path ?? "$", error.Message)); }
        }
        if (draft.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in draft.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                if (issues.Count >= 64) break;
                if (!seen.Add(property.Name)) issues.Add(new("$." + property.Name, "字段重复。"));
                else if (!fields.ContainsKey(property.Name)) issues.Add(new("$." + property.Name, "此类型不接受该字段。"));
            }
            foreach (var field in required)
                if (!draft.TryGetProperty(field, out _)) issues.Add(new("$." + field, "缺少必填字段。"));
            if (draft.TryGetProperty("executionKind", out var selected) &&
                (selected.ValueKind != JsonValueKind.String || selected.GetString() != kind))
                issues.Add(new("$.executionKind", "草稿与所选分支不一致。"));
            try
            {
                var proposal = draft.Deserialize<LocalEngineProposal>(ProposalJson)!;
                LocalEngineStore.ValidateDraft(proposal);
            }
            catch (JsonException error)
            {
                if (!issues.Any(issue => issue.Path == error.Path)) issues.Add(new(error.Path ?? "$", error.Message));
            }
            catch (InvalidDataException error) { issues.Add(new("$", error.Message)); }
        }
        else if (draft.ValueKind != JsonValueKind.Undefined) issues.Add(new("$", "提案 JSON 必须是对象。"));

        bool supplied = draft.ValueKind != JsonValueKind.Undefined || options.Has("--proposal");
        bool valid = supplied && issues.Count == 0;
        string guidance = ai ? "ai-recipe 不支持 dry-run。核对输入、依赖、步骤、预期结果、反例及证据，人工复现后通过 propose 提请用户审核。" :
            "机械规则先 dry-run 试验有限样本。试跑草稿应省略 evidenceAssetIds，正式 propose 时再绑定证据。";
        return new(new
        {
            executionKind = kind, mode = supplied ? "validate" : "template",
            template = Template(kind, extra), allowedFields = allowed, requiredFields = required, schema,
            valid, issues, dryRunSupported = !ai, independentlyReproduced = false,
            next = !supplied ? "prepare-draft" : !valid ? "revise" : ai ? "manual-review" : "dry-run",
            guidance, scope = "只查草稿结构和证据编号格式，未打开游戏或项目，未执行或保存提案。"
        }, issues.Count == 0 ? 0 : 2, issues.Count == 0 ? [] : ["请修正 issues 所列草稿字段。", guidance]);
    }

    private static JsonObject Template(string kind, string extra)
    {
        var example = new JsonObject
        {
            ["name"] = "示例，提交前替换", ["engineId"] = "example", ["extensions"] = new JsonArray(".bin"),
            ["executionKind"] = kind
        };
        example[extra] = kind switch
        {
            "ai-recipe" => JsonValue.Create("填写实际输入、依赖、复现步骤、预期结果、证据与例外。"),
            "reader-route" => JsonSerializer.SerializeToNode(new { family = "catalog-archives", tag = "ZIP" }),
            _ => JsonSerializer.SerializeToNode(new
            {
                count = new { offset = 0, width = 4 }, directoryOffset = 4,
                entries = new { nameLength = 16, recordSize = 24, offset = new { offset = 16, width = 4 },
                    storedLength = new { offset = 20, width = 4 } }
            })
        };
        return example;
    }
}

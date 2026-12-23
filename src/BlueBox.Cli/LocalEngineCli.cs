using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using BlueBox.Core;

namespace BlueBox.Cli;

internal static partial class LocalEngineCli
{
    private const int MaxProposalFileBytes = 4 * 1024 * 1024;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ?
        StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly JsonSerializerOptions ProposalJson = CreateProposalJson(dryRun: false);
    private static readonly JsonSerializerOptions DryRunJson = CreateProposalJson(dryRun: true);
    private static readonly JsonSerializerOptions OracleJson = CreateOracleJson();
    private static readonly Lazy<JsonNode> McpSchema = new(() => CreateProposalSchema(dryRun: false));
    private static readonly Lazy<JsonNode> McpDryRunSchema = new(() => CreateProposalSchema(dryRun: true));
    private static readonly Lazy<JsonNode> McpVerifyOracleSchema = new(CreateVerifyOracleSchema);

    private sealed record ProposalSubmission(string SourcePackage, string Project, LocalEngineProposal Proposal);
    private sealed record DryRunSubmission(string SourcePackage, LocalEngineProposal Proposal, int SampleLimit = 10);
    private sealed record VerifyOracleSubmission(string SourcePackage, DeclarativeArchiveSpec Spec, LocalEngineOracleCase[] Cases);

    internal static JsonNode ProposalSchema => McpSchema.Value;
    internal static JsonNode DryRunSchema => McpDryRunSchema.Value;
    internal static JsonNode VerifyOracleSchema => McpVerifyOracleSchema.Value;

    internal static string ResolvePortableRoot(CommandLine options)
    {
        if (BlindRoundPaths.Current is { } round && options.IsLocalEngine)
        {
            if (options.Get("--portable-root") is { } external && !Path.TrimEndingDirectorySeparator(Path.GetFullPath(external)).Equals(round.State, PathComparison) ||
                options.Get("--settings-path") is { } redirected && !Path.GetFullPath(redirected).Equals(round.Settings, PathComparison))
                throw new ArgumentException("盲测本机引擎只允许使用本轮状态目录。");
            return round.State;
        }
        if (options.Get("--portable-root") is {} root) return Path.GetFullPath(root);
        if ((!options.IsLocalEngine && !options.IsTelemetry) || options.Get("--settings-path") is not {} settings)
            return BlindRoundPaths.DefaultState;
        string path = Path.GetFullPath(settings);
        if (Path.GetFileName(path).Length == 0 || Directory.Exists(path) || Path.GetDirectoryName(path) is not {} directory)
            throw new ArgumentException("--settings-path 需要设置文件路径。");
        return Path.GetFileName(directory).Equals("Data", PathComparison) && Path.GetDirectoryName(directory) is {} portable
            ? portable : directory;
    }

    internal static void CheckSettingsReport(CommandLine options, string report)
    {
        if (options.Get("--settings-path") is {} settings && Path.GetFullPath(settings).Equals(report, PathComparison))
            throw new ArgumentException("请将 --output-json 放在不同于 --settings-path 的位置。");
    }

    private static byte[] ReadJsonBytes(string path, CancellationToken token, string flagLabel = "--proposal")
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(path)) throw new ArgumentException($"找不到 {flagLabel} 指定的 JSON 文件。");
        using var stream = File.OpenRead(path);
        long length = stream.Length;
        if (length > MaxProposalFileBytes) throw new ArgumentException($"{flagLabel} 指定的 JSON 文件超过 4 MiB。");
        byte[] bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        token.ThrowIfCancellationRequested();
        return bytes;
    }

    internal static LocalEngineProposal ReadProposalFile(string path, CancellationToken token, bool dryRun = false)
    {
        ReadOnlySpan<byte> json = ReadJsonBytes(path, token, "--proposal");
        if (json.StartsWith(Encoding.UTF8.Preamble)) json = json[Encoding.UTF8.Preamble.Length..];
        try
        {
            return JsonSerializer.Deserialize<LocalEngineProposal>(json, dryRun ? DryRunJson : ProposalJson)
                ?? throw new ArgumentException("提案 JSON 必须是对象。");
        }
        catch (JsonException error)
        {
            throw new ArgumentException("提案 JSON 无效：" + error.Message + " 请按 executionKind 使用 local-engine preflight 检查。ai-recipe 不支持 dry-run。", error);
        }
    }

    internal static CommandLine BindMcpProposal(string command, JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            throw McpError.Parameters("arguments must be an object containing sourcePackage, project, and proposal.");
        ProposalSubmission? submission;
        try { submission = arguments.Deserialize<ProposalSubmission>(ProposalJson); }
        catch (JsonException error) { throw McpError.Parameters("Invalid local engine proposal arguments: " + error.Message); }
        if (submission == null || string.IsNullOrWhiteSpace(submission.SourcePackage) || string.IsNullOrWhiteSpace(submission.Project))
            throw McpError.Parameters("sourcePackage and project must be nonempty paths.");
        return new CommandLine(command, submission.SourcePackage,
            new(StringComparer.Ordinal) { ["--project"] = submission.Project }, submission.Proposal);
    }

    internal static LocalEngineOracleRequest ReadOracleRequestFile(string path, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("缺少 --request 指定的 JSON 文件。");
        string safePath;
        try
        {
            safePath = Path.GetFullPath(path);
            if (!File.Exists(safePath))
                throw new ArgumentException("无法访问 --request 指定的 JSON 文件。");
            for (string? cursor = safePath; cursor != null; cursor = Path.GetDirectoryName(cursor))
            {
                if ((File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0)
                    throw new ArgumentException("无法访问 --request 指定的 JSON 文件。");
            }
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new ArgumentException("无法访问 --request 指定的 JSON 文件。");
        }
        ReadOnlySpan<byte> json = ReadJsonBytes(safePath, token, "--request");
        if (json.StartsWith(Encoding.UTF8.Preamble)) json = json[Encoding.UTF8.Preamble.Length..];
        try
        {
            var request = JsonSerializer.Deserialize<LocalEngineOracleRequest>(json, OracleJson)
                ?? throw new ArgumentException("verify-oracle 请求 JSON 必须是对象。");
            if (request.Spec == null || request.Cases is not { Length: >= 1 and <= AgentCommands.MaxLocalEngineOracleCases })
                throw new ArgumentException("verify-oracle 请求缺少有效的 spec 或 cases（1–8 条）。");
            return request;
        }
        catch (JsonException error)
        {
            throw new ArgumentException("verify-oracle 请求 JSON 无效：" + error.Message, error);
        }
    }

    internal static CommandLine BindMcpVerifyOracle(string command, JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            throw McpError.Parameters("arguments must be an object containing sourcePackage, spec, and cases.");
        if (Encoding.UTF8.GetByteCount(arguments.GetRawText()) > MaxProposalFileBytes)
            throw McpError.Parameters("verify-oracle request exceeds 4 MiB limit.");
        VerifyOracleSubmission? submission;
        try { submission = arguments.Deserialize<VerifyOracleSubmission>(OracleJson); }
        catch (JsonException error) { throw McpError.Parameters("Invalid verify-oracle arguments: " + error.Message); }
        if (submission == null || string.IsNullOrWhiteSpace(submission.SourcePackage))
            throw McpError.Parameters("sourcePackage must be a nonempty path.");
        if (submission.Spec == null)
            throw McpError.Parameters("spec must be an object.");
        if (submission.Cases is not { Length: >= 1 and <= AgentCommands.MaxLocalEngineOracleCases })
            throw McpError.Parameters("cases must contain 1 to 8 items.");
        try { AgentCommands.ValidateOracleCasesContract(submission.Cases); }
        catch (ArgumentException error) { throw McpError.Parameters(error.Message); }
        return new CommandLine(command, submission.SourcePackage, new(StringComparer.Ordinal),
            oracleRequest: new LocalEngineOracleRequest { Spec = submission.Spec, Cases = submission.Cases });
    }

    internal static CommandLine BindMcpDryRun(string command, JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            throw McpError.Parameters("arguments must be an object containing sourcePackage and proposal.");
        DryRunSubmission? submission;
        try { submission = arguments.Deserialize<DryRunSubmission>(DryRunJson); }
        catch (JsonException error) { throw McpError.Parameters("Invalid local engine dry-run arguments: " + error.Message); }
        if (submission == null || string.IsNullOrWhiteSpace(submission.SourcePackage))
            throw McpError.Parameters("sourcePackage must be a nonempty path.");
        if (submission.Proposal == null)
            throw McpError.Parameters("proposal must be an object.");
        if (submission.SampleLimit is < 1 or > AgentCommands.MaxLocalEngineDryRunSamples)
            throw McpError.Parameters("sampleLimit must be between 1 and 32.");
        return new CommandLine(command, submission.SourcePackage, new(StringComparer.Ordinal)
        {
            ["--sample-limit"] = submission.SampleLimit.ToString(CultureInfo.InvariantCulture)
        }, submission.Proposal);
    }

    internal static AgentResult Manage(string portableRoot, CommandLine options, CancellationToken token)
    {
        if (Console.IsInputRedirected || Console.IsErrorRedirected)
            throw new ArgumentException("本机引擎库管理命令需要通过交互式终端输入记录 ID。");

        var store = new LocalEngineStore(portableRoot);
        if (options.Name == "local-engine rollback") return Rollback(store, options.Input!, token);

        var inventory = store.List(token);
        var entries = options.Name == "local-engine delete" ? inventory.Confirmed : inventory.Pending;
        var record = entries.FirstOrDefault(item => item.Id.Equals(options.Input, StringComparison.Ordinal))
            ?? throw new ArgumentException("找不到要操作的本机引擎记录。");

        string action = options.Name switch
        {
            "local-engine confirm" => "确认并启用",
            "local-engine delete" => "删除",
            _ => "拒绝"
        };
        Console.Error.WriteLine($"{action}以下本机引擎记录（{portableRoot}）：");
        Console.Error.WriteLine(JsonSerializer.Serialize(record with { ConfirmSeal = null }, DataJson.Options));
        Console.Error.Write($"请输入完整记录 ID {record.Id} 以确认：");
        if (!string.Equals(Console.ReadLine(), record.Id, StringComparison.Ordinal))
            throw new ArgumentException("确认文本与记录 ID 不符，操作已取消。");

        token.ThrowIfCancellationRequested();
        if (options.Name == "local-engine confirm")
        {
            var warnings = new List<string>();
            var confirmed = store.ConfirmProposal(record, token, warnings.Add);
            return new(new { record = confirmed with { ConfirmSeal = null } }, Warnings: warnings);
        }
        bool changed = options.Name == "local-engine delete" ? store.DeleteRecord(record.Id, token) : store.RejectProposal(record.Id, token);
        if (!changed) throw new ArgumentException("找不到要操作的本机引擎记录。");
        return new(new { record.Id });
    }

    private static AgentResult Rollback(LocalEngineStore store, string lineageId, CancellationToken token)
    {
        var current = store.List(token).Confirmed.FirstOrDefault(item => item.LineageId == lineageId)
            ?? throw new ArgumentException("未找到具有此谱系编号的本机引擎正式记录。");
        var previous = store.ReadHistory(lineageId, token).FirstOrDefault()
            ?? throw new ArgumentException("此谱系没有可回退的历史版本。");

        Console.Error.WriteLine($"将本机引擎谱系 {lineageId} 从修订 {current.Revision} ({current.Id}) 回退到修订 {previous.Revision} ({previous.Id})。");
        Console.Error.WriteLine(JsonSerializer.Serialize(previous with { ConfirmSeal = null }, DataJson.Options));
        Console.Error.Write($"请输入完整谱系编号 {lineageId} 以确认：");
        if (!string.Equals(Console.ReadLine(), lineageId, StringComparison.Ordinal))
            throw new ArgumentException("确认文本与谱系编号不符，操作已取消。");

        var restored = store.RollbackLineage(lineageId, current.Id, previous.Id, token);
        return new(new { record = restored with { ConfirmSeal = null } });
    }

    private static JsonSerializerOptions CreateProposalJson(bool dryRun)
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            if (info.Type != typeof(LocalEngineProposal)) return;
            if (dryRun) info.Properties.Remove(info.Properties.Single(property => property.Name == "evidenceAssetIds"));
            foreach (var property in info.Properties)
                if (property.Name == "executionKind" || !dryRun && property.Name is "name" or "engineId" or "extensions")
                    property.IsRequired = true;
        });
        return new JsonSerializerOptions(DataJson.LineOptions)
        {
            TypeInfoResolver = resolver,
            PropertyNameCaseInsensitive = false,
            AllowDuplicateProperties = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            // The dry-run validator reports the location of incomplete draft fields.
            RespectNullableAnnotations = !dryRun,
            RespectRequiredConstructorParameters = true
        };
    }

    private static JsonNode CreateProposalSchema(bool dryRun)
    {
        var schema = (dryRun ? DryRunJson : ProposalJson).GetJsonSchemaAsNode(dryRun ? typeof(DryRunSubmission) : typeof(ProposalSubmission),
            new JsonSchemaExporterOptions { TreatNullObliviousAsNonNullable = true });
        var properties = schema["properties"]!;
        properties["sourcePackage"]!["description"] = "Authorized local source archive file.";
        properties["sourcePackage"]!["minLength"] = 1;
        if (dryRun)
        {
            var limit = properties["sampleLimit"]!;
            limit["minimum"] = 1;
            limit["maximum"] = AgentCommands.MaxLocalEngineDryRunSamples;
            limit["description"] = "Number of initial entries to check, default 10.";
        }
        else
        {
            properties["project"]!["description"] = "BlueBox project with verified ingest or patch evidence.";
            properties["project"]!["minLength"] = 1;
        }
        properties["proposal"]!["description"] = dryRun ? "Mechanical rule for read-only verification." : "Local engine discovery for user review.";
        var proposal = properties["proposal"]!["properties"]!;
        if (!dryRun)
        {
            var selected = proposal["evidenceAssetIds"]!;
            selected["minItems"] = 1;
            selected["maxItems"] = 128;
            selected["uniqueItems"] = true;
            selected["description"] = "Optional exact asset IDs from the bound ingest or added by the bound patch. Only these witnesses are counted and rechecked on confirmation.";
        }
        proposal["executionKind"]!["enum"] = dryRun ? new JsonArray("reader-route", "declarative-archive") :
            new JsonArray("reader-route", "declarative-archive", "ai-recipe");
        proposal["lineageId"]!["pattern"] = "^LE-[0-9]{8}-[0-9A-F]{6}$";
        proposal["lineageId"]!["description"] = "Omit for a new lineage or reuse the ID of a listed proposal or confirmed engine.";
        proposal["magicAnchor"]!["enum"] = new JsonArray((JsonNode?)null, "head", "tail", "pe-overlay");
        proposal["magicAnchor"]!["description"] = "Origin for magicOffset. Omitted or null means head.";
        var specProps = proposal["declarativeSpec"]!["properties"]!;
        AnnotateDeclarativeSpecSchema(specProps);
        return schema;
    }

    private static JsonSerializerOptions CreateOracleJson() => new(DataJson.LineOptions)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = false,
        RespectRequiredConstructorParameters = true
    };

    private static JsonNode CreateVerifyOracleSchema()
    {
        var schema = OracleJson.GetJsonSchemaAsNode(typeof(VerifyOracleSubmission),
            new JsonSchemaExporterOptions { TreatNullObliviousAsNonNullable = true });
        var properties = schema["properties"]!;
        properties["sourcePackage"]!["description"] = "Authorized local source archive file (read-only).";
        properties["sourcePackage"]!["minLength"] = 1;
        properties["spec"]!["description"] = "DeclarativeArchiveSpec v1 or v2 to verify against oracle bytes.";
        AnnotateDeclarativeSpecSchema(properties["spec"]!["properties"]!);
        var cases = properties["cases"]!;
        cases["minItems"] = 1;
        cases["maxItems"] = AgentCommands.MaxLocalEngineOracleCases;
        cases["description"] = "1 to 8 oracle test cases. Must include at least 1 real source-slice case for each exercised stage (directory/payload).";
        var itemProps = cases["items"]!["properties"]!;
        itemProps["stage"]!["enum"] = new JsonArray("directory", "payload");
        itemProps["sourceOffset"]!["minimum"] = 0;
        itemProps["sourceLength"]!["minimum"] = 1;
        itemProps["sourceLength"]!["maximum"] = 65536;
        itemProps["relativePosition"]!["minimum"] = 0;
        itemProps["expectedExpandedLength"]!["minimum"] = 1;
        itemProps["expectedExpandedLength"]!["maximum"] = 134_217_728;
        itemProps["expectedLength"]!["minimum"] = 1;
        itemProps["expectedLength"]!["maximum"] = 134_217_728;
        itemProps["expectedSha256"]!["pattern"] = "^[0-9A-Fa-f]{64}$";
        return schema;
    }

    private static void AnnotateDeclarativeSpecSchema(JsonNode specProps)
    {
        var specVersion = specProps["specVersion"]!;
        specVersion["enum"] = new JsonArray(1, 2);
        specVersion["default"] = 1;
        specVersion["description"] = "Declarative spec version: 1 (default, legacy directoryXorHex/payloadXorHex) or 2 (ordered transforms + optional LZSS compressionParameters; mutually exclusive with v1 XOR fields).";
        var compression = specProps["compression"]!;
        compression["enum"] = new JsonArray(DeclarativeArchiveSpec.CompressionModes.Select(codec => (JsonNode?)JsonValue.Create(codec)).ToArray());
        compression["description"] = "Entry compression. Every codec other than none requires an expandedLength field.";
        foreach (string stage in new[] { "directoryTransforms", "payloadTransforms" })
        {
            var arr = specProps[stage]!;
            arr["maxItems"] = DeclarativeArchiveSpec.MaxTransformsPerStage;
            arr["description"] = "v2 only (0..4 ordered transform steps). Mutually exclusive with v1 XOR hex fields. S-Box steps (sbox-xor/sbox-sub) are local-only and blocked from community telemetry sharing.";
            // JsonSchemaExporter deduplicates identical item types via $ref on the second array.
            if (arr["items"]?["properties"] is JsonObject stepProps)
            {
                stepProps["kind"]!["enum"] = new JsonArray(DeclarativeTransformStep.Kinds.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray());
                stepProps["keyHex"]!["minLength"] = 2;
                stepProps["keyHex"]!["maxLength"] = 128;
                stepProps["offset"]!["minimum"] = 0;
                stepProps["seed"]!["minimum"] = 0;
                stepProps["seed"]!["maximum"] = 4_294_967_295L;
                stepProps["step"]!["minimum"] = 0;
                stepProps["step"]!["maximum"] = 255;
                stepProps["mode"]!["enum"] = new JsonArray((JsonNode?)null, "add", "sub");
                stepProps["mul"]!["minimum"] = 0;
                stepProps["mul"]!["maximum"] = 4_294_967_295L;
                stepProps["inc"]!["minimum"] = 0;
                stepProps["inc"]!["maximum"] = 4_294_967_295L;
                stepProps["shift"]!["minimum"] = 0;
                stepProps["shift"]!["maximum"] = 24;
                stepProps["width"]!["enum"] = new JsonArray((JsonNode?)null, 1, 4);
                stepProps["updateOrder"]!["enum"] = new JsonArray((JsonNode?)null, "before", "after");
                stepProps["delta"]!["minimum"] = -128;
                stepProps["delta"]!["maximum"] = 127;
                stepProps["bits"]!["minimum"] = 1;
                stepProps["bits"]!["maximum"] = 7;
                stepProps["direction"]!["enum"] = new JsonArray((JsonNode?)null, "left", "right");
                stepProps["tableHex"]!["minLength"] = 512;
                stepProps["tableHex"]!["maxLength"] = 512;
                stepProps["indexBias"]!["minimum"] = 0;
                stepProps["indexBias"]!["maximum"] = 255;
                stepProps["indexStep"]!["minimum"] = 1;
                stepProps["indexStep"]!["maximum"] = 255;
            }
        }
        specProps["directoryResetPerEntry"]!["description"] = "v2 only. When true, directory transform state resets at byte 0 of each entry record.";
        var lzss = specProps["compressionParameters"]!;
        lzss["description"] = "v2 + compression=lzss only. Optional LZSS parameters.";
        if (lzss["properties"] is JsonObject lzssProps)
        {
            lzssProps["windowSize"]!["minimum"] = 32;
            lzssProps["windowSize"]!["maximum"] = 65536;
            lzssProps["ringStart"]!["minimum"] = 0;
            lzssProps["ringStart"]!["maximum"] = 65535;
            lzssProps["fillByte"]!["minimum"] = 0;
            lzssProps["fillByte"]!["maximum"] = 255;
        }
    }
}

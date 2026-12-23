using System.Text.Json.Serialization;

namespace BlueBox.Core;

internal static partial class AgentFormatDb
{
    private sealed record EngineInfo(string Id, string Name, string[] FormatIds, string[] Operations);
    private sealed record SignaturePart(int Offset, string Hex)
    {
        [JsonIgnore]
        internal byte[] Bytes { get; } = Convert.FromHexString(Hex);
    }
    private sealed record PublicSignature(SignaturePart[] Parts);
    private sealed record FormatInfo(string Id, string Name, string Kind, string[] EngineIds, string[] Extensions,
        PublicSignature[] Signatures, string[] Operations, string? Notes, string? DecodeFormat = null,
        [property: JsonIgnore] bool IsBuiltinPrimary = true,
        [property: JsonIgnore] string? CatalogOwner = null,
        [property: JsonIgnore] string? CatalogTag = null);
    private sealed record DecoderInfo(string Id, string Format);

    private static readonly string[] Discover = ["inspect", "scan"];
    private static readonly string[] Extract = ["inspect", "scan", "extract"];
    private static readonly string[] Parse = ["inspect", "scan", "extract", "parse-text"];
    private static readonly Lazy<FormatInfo[]> Formats = new(BuildFormats);
    private static readonly Lazy<HashSet<string>> ExtractableExtensions = new(() => Formats.Value
        .Where(format => format.Operations.Contains("extract")).SelectMany(format => format.Extensions)
        .ToHashSet(StringComparer.OrdinalIgnoreCase));
    private static readonly Lazy<EngineInfo[]> Engines = new(BuildEngines);
    private static readonly string[] ReaderPlanIds = ["advdx", "bgi1", "bgi20", "nwk", "ovk", "skip", "xp3"];
    // Project manifests can supply arbitrary labels in fields normally filled by a reader.
    // Only built-in identifiers may become public workbench feedback.
    private static readonly Lazy<HashSet<string>> FeedbackIdentifiers = new(() =>
        Engines.Value.SelectMany(e => new[] { e.Id, e.Name })
            .Concat(Formats.Value.SelectMany(f => new[] { f.Id, f.Name }))
            .Concat(CatalogArchives.Readers.SelectMany(r => new[] { r.Key, r.Value }))
            .Concat(ReaderPlanIds).Append("unknown")
            .ToHashSet(StringComparer.OrdinalIgnoreCase));

    internal static string? FeedbackIdentifier(string? value) =>
        value is { Length: > 0 and <= 64 } && !value.Contains('.') && FeedbackIdentifiers.Value.Contains(value)
            ? value : null;
    private static readonly string[] CliOperations =
        ["capabilities", "db query", "inspect", "kirikiri inspect", "pe", "probe", "scan", "extract", "decode", "diagnose", "organize", "rules export", "ingest", "patch", "voice-align", "rollback", "workspace",
         "local-engine list", "local-engine preflight", "local-engine dry-run", "local-engine verify-oracle", "local-engine propose", "local-engine confirm", "local-engine reject", "local-engine delete",
         "local-engine withdraw", "local-engine rollback", "project register",
         "issue-proposal prepare", "issue-proposal submit", "issue-proposal list", "issue-proposal show", "issue-proposal revise",
         "tool-library search", "tool-library list", "tool-library get", "tool-library manage", "compatibility search"];

    internal static bool HasExtractableExtension(string extension) => ExtractableExtensions.Value.Contains(extension);

    internal static AgentResult Capabilities(string portableRoot, bool summary)
    {
        var formats = Formats.Value;
        var projected = ProjectFormats(portableRoot);
        var formatMatrix = BuildMatrixSummary(projected, "all");
        var profiles = Xp3CxCatalog.PublicCounts(portableRoot);
        string modelFolder = SafeFiles.Child(BlindRoundPaths.Current?.Package ?? portableRoot, "models/e5");
        string version = new ProjectDocument().AppVersion;
        var voiceAlignment = AgentVoiceAlignment.Capabilities();
        var kirikiri = new
        {
            Cli = "kirikiri inspect <sourceRoot> [--hash]", Mcp = AgentMcpCatalog.ToolName("kirikiri inspect"),
            ReadOnly = true, ExecutesGameCode = false, RequestsConsent = false, FullPackageHashByDefault = false,
            Routes = new[] { "normal-readonly", "co-extract-candidate", "incomplete-or-ambiguous" },
            Scope = "仅静态盘点 Kirikiri / XP3 发行版。兼容性线索不证明当前版本可读，不替代提取或验真。"
        };
        // Advertise the protocol without connecting to the desktop or attempting to pair.
        var coTask = new
        {
            McpOnly = true, RequiresDesktop = true, UserInitiated = true, SimulationOnly = false,
            SimulationTools = new[] { "mock-inspect", "mock-verify" }, IsolatedEcho = "echo",
            Hxv4 = new
            {
                ToolId = CoHxPlan.Action, ComponentId = CoHxPlan.Component, Policy = "stage-only",
                Probe = AgentMcpCatalog.ToolName("kirikiri inspect"), Invoke = AgentMcpCatalog.ToolName("co invoke"),
                RequiresProfileConsent = true, AcceptsLimit = false, MaxMembers = 1, Evidence = "step.hxEvidence",
                Extraction = new
                {
                    ToolId = CoHxPlan.Extract, Scopes = new[] { "member", "package", "edition" },
                    MemberSelectors = new[] { "memberIndex", "fileHash", "storedName" },
                    Optional = new[] { "maxMembers", "useHxNames", "candidateNames", "voiceScope", "maxVoices" },
                    Evidence = "step.hxExtract", Policy = "stage-only", RegistersProject = false,
                    Guidance = "Only on the same approved edition. For package scope use voiceScope=targeted with maxVoices for verified script references or voiceScope=full with maxMembers to retain the remaining members. Check effectiveScope, unselectedMemberCount and guidance. Resume with a new callId."
                },
                Composition = new
                {
                    ToolId = CoHxPlan.Compose, Scopes = new[] { "single", "staged" }, Policy = "stage-only",
                    Single = new { Required = "containerPath", OptionalSelectors = new[] { "diffName", "layerId" } },
                    Staged = new { Optional = "maxImages", Maximum = 10000 },
                    Optional = new[] { "exportLayers", "cgListPath", "diffMapPath" },
                    Evidence = "step.hxCompose", StartsWorker = false, RegistersProject = false,
                    Guidance = "Use verified task-relative inputs under extract/. Omit packageId. Select a catalog tag or layer with diffName. Report missing bases separately."
                },
                ScriptVoice = new
                {
                    ToolId = CoHxPlan.Audit, Evidence = "step.hxScriptVoice", Requires = new[] { CoHxPlan.Extract },
                    Optional = new[] { "maxScripts", "maxVoices", "voicePackageId" },
                    MaxScripts = 200_000, MaxVoices = 10_000, DefaultVoiceSampleWithPackage = 16,
                    Guidance = "Omit scope and packageId. Use voicePackageId only for targeted extraction from approved script references. Check dialogue, choices, named lines, speakers and actual playback separately."
                },
                Pipeline = new
                {
                    ToolId = CoHxPlan.Pipeline, Evidence = "step.hxPipeline",
                    Requires = new[] { CoHxPlan.Extract, CoHxPlan.Compose, CoHxPlan.Audit },
                    Optional = new[] { "packageId", "maxMembers", "maxImages", "exportLayers", "cgListPath",
                        "diffMapPath", "maxScripts", "maxVoices", "voicePackageId" },
                    Guidance = "Omit scope. Select one approved package or process the approved non-voice set. Check each step summary. Retry only an interrupted phase within the same grant using a new callId."
                },
                Guidance = "Keep ordinary readable packages on the official route. Only an eligible blocked edition may use these task steps. A verified member does not imply full coverage."
            },
            DefaultPolicy = "stage-only", ConsentScope = "task", Transport = "local-named-pipe",
            Entry = AgentMcpCatalog.ToolName("co request"),
            Finish = new
            {
                Mcp = AgentMcpCatalog.ToolName("co finish"), Evidence = "task.hxCommit",
                DesktopPolicies = new[] { "stage-only", "create-project", "patch-project" },
                Guidance = "Pass taskId only. Approved project writes run at finish. Preserve snapshotId for rollback. If registration-pending, retry finish only."
            },
            Guidance = "Prefer read-only tools. Use the current desktop task only. Stop denied paths without requesting more permission."
        };
        var extractionPolicies = new
        {
            cli = new[] { "--skip-existing", "--resume", "--retry-failed" },
            mcp = new[] { "skipExisting", "resume", "retryFailed" },
            guidance = "Use at most one. Check action, execution, extractionGaps, registrationStatus and outcome. A source, rule or output conflict needs review."
        };
        var intake = new { SchemaVersion = 1, DialogueReview = true, Strict = true, ReviewId = true,
            Summary = true, PatchPreflight = true, MixedWitnessReview = true, ManifestReceiptChain = true,
            RuleVersion = DialogueChecks.Version };
        var diagnostics = new { Quick = true, Timings = true, QuickRechecksFiles = false,
            SpeakerCandidates = true, SpeakerCandidatePaging = true };
        var strategyModel = new { Id = "qwen3.5-2b", Status = "removed" };
        var embedding = new
        {
            Id = "multilingual-e5-small-int8", Kind = "embedding", Role = "patch-original-candidates",
            Roles = new[] { "patch-original-candidates", "tool-search" },
            FilesPresent = File.Exists(Path.Combine(modelFolder, "model_int8.onnx")) &&
                File.Exists(Path.Combine(modelFolder, "tokenizer.json")),
            VerifyFingerprintsOnUse = true, DefaultEnabled = true, OptOut = "--no-semantic",
        };
        var pluginSummaries = BlindRoundPaths.Current != null
            ? Array.Empty<PluginCapabilitySummary>()
            : PluginInstaller.ReadCapabilitySummaries(portableRoot);
        var plugins = new
        {
            SchemaVersion = 1,
            DisabledInBlindMode = BlindRoundPaths.Current != null,
            ProbeOnEnable = true,
            Installed = pluginSummaries
        };
        var archives = formats.Where(row => row.Kind == "archive").Select(row => row.Id).ToArray();
        var scriptParsers = formats.Where(row => row.Kind == "script" && row.Operations.Contains("parse-text"))
            .Select(row => row.Id).ToArray();
        DecoderInfo[] decoders =
        [
            .. AgentDecoder.MediaFormats.Select(id => new DecoderInfo(id, formats.Single(row => row.Id == id).Name)),
            new("legacy:*", "LegacyPictures 单文件图像。通过 db query 获取规范解码标识。"),
            .. LegacyCompression.StreamCodecs.Select(id => new DecoderInfo(id, id + " 流解压")),
        ];
        if (summary)
        {
            return WithProfileWarnings(new
            {
                Version = version, Runtime = ExtractionSource.CurrentRuntime, intake, diagnostics, coTask, kirikiri,
                ToolLibrary = new
                {
                    Cli = "tool-library search" + (BlindTestMode.IsActive ? " --source official" : "") + " --query <task> --limit 3",
                    Get = "tool-library get <id>", Mcp = "bluebox_tool_search / bluebox_tool_get",
                    Sources = BlindTestMode.IsActive ? new[] { "official" } : new[] { "official", "local" },
                    When = "Before custom scripts for unknown sources, empty extraction or project gaps. Search does not execute tools."
                },
                VoiceAlignment = voiceAlignment,
                extractionPolicies,
                InferenceMode = "rules",
                StrategyModel = strategyModel,
                Embedding = embedding,
                Plugins = plugins,
                Counts = new
                {
                    Engines = Engines.Value.Length, Formats = formats.Length, Archives = archives.Length,
                    Decoders = decoders.Length, ScriptParsers = scriptParsers.Length, ReaderPlans = ReaderPlanIds.Length,
                    Operations = CliOperations.Length, McpTools = AgentMcpCatalog.Commands.Count
                },
                FormatMatrix = formatMatrix,
                Profiles = profiles,
                Mcp = new { Tools = AgentMcpCatalog.Commands.Select(AgentMcpCatalog.ToolName) }
            }, profiles);
        }
        return WithProfileWarnings(new
        {
            Version = version, Runtime = ExtractionSource.CurrentRuntime, intake, diagnostics, coTask, kirikiri,
            VoiceAlignment = voiceAlignment,
            extractionPolicies,
            InferenceMode = "rules",
            StrategyModel = strategyModel,
            Embedding = embedding,
            Plugins = plugins,
            FormatMatrix = formatMatrix,
            Engines = Engines.Value,
            Formats = projected,
            Archives = archives,
            Decoders = decoders,
            ScriptParsers = scriptParsers,
            Meta = new
            {
                Categories = new[] { MetaAssets.Image, MetaAssets.Document, MetaAssets.Audio },
                Evidence = new[] { "disguised-media", "polyglot-tail", "embedded-hex", "embedded-base64", "data-uri", "script-drop", "unity-virtual-path", "engine-effect" }
            },
            DynamicPortraits = new
            {
                Category = DynamicPortraitModels.Category,
                Formats = new[] { "psb", "live2d-cubism2", "live2d-cubism3" },
                Psb = new
                {
                    Versions = new[] { 2, 3, 4 },
                    Wrappers = new[] { "direct", "lz4" },
                    Outputs = new[] { "atlas PNG", PsbResources.ModelMetadataFileName, PsbResources.ViewerModelFileName, PsbResources.PreviewImageFileName }
                },
                Levels = new[] { "L1", "L2", "L2+" }
            },
            Classification = AgentRulesExport.Categories(),
            Profiles = profiles,
            Operations = CliOperations,
            ToolLibrary = new { Sources = BlindTestMode.IsActive ? new[] { "official" } : new[] { "official", "local" }, DefaultSearchLimit = 5,
                Management = BlindTestMode.IsActive ? "Official read-only tools only." : "Local only. Save, delete or restore-backup with expectedRevision. Never executes scripts or sends submissions.",
                Discovery = "Search returns summaries. Use get for a selected tool's usage and local script." },
            Compatibility = BlindTestMode.IsActive ? "Unavailable in blind rounds." : "Search historical, version-specific evidence. External references do not imply verified support.",
            ExtractionOutcomes = new { Completed = 0, Partial = 2, NoResult = 1,
                Guidance = "Read outcome, reasonCode, sourceRoutes and registration. ok alone is not an extraction verdict." },
            Mcp = AgentMcpCatalog.Describe(),
            LocalEngineLibrary = new
            {
                Root = "Data/engine-library",
                ExecutionKinds = new[] { "reader-route", "declarative-archive", "ai-recipe" },
                ResolutionTiers = new[] { LocalEngineResolution.Official, LocalEngineResolution.Mechanical, LocalEngineResolution.Recipe, LocalEngineResolution.Independent },
                Confirmation = "local-cli",
                ConfirmationSurfaces = new[] { "desktop", "local-cli" },
                McpCanConfirm = false,
                McpCanWithdrawPending = true
            },
            OrganizeRules = new
            {
                SchemaVersion = BlueBox.Core.OrganizeRules.SchemaVersion,
                DefaultPath = "Data/" + BlueBox.Core.OrganizeRules.FileName,
                ProjectPath = BlueBox.Core.OrganizeRules.FileName,
                Precedence = new[] { "--rules", "project", "portable", "built-in" },
                Export = "rules export"
            },
            ReaderPlanIds
        }, profiles);
    }

    internal static AgentResult Query(string portableRoot, string? engine, string? ext, string? magic, bool stats,
        CancellationToken token = default) =>
        Query(portableRoot, engine, ext, magic, stats, kind: null, capability: null, token);

    internal static AgentResult Query(string portableRoot, string? engine, string? ext, string? magic, bool stats,
        string? kind, string? capability, CancellationToken token = default)
    {
        var allFormats = ProjectFormats(portableRoot);
        var warnings = new List<string>();
        var local = LocalEngineFallback.ReadLibrary(portableRoot, warnings.Add, token);
        string? selectedEngine = engine == null ? null :
            Engines.Value.FirstOrDefault(row => row.Id.Equals(engine.Trim(), StringComparison.OrdinalIgnoreCase))?.Id
            ?? local.FirstOrDefault(row => row.EngineId.Equals(engine.Trim(), StringComparison.OrdinalIgnoreCase))?.EngineId
            ?? throw new ArgumentException("--engine 需要已登记的引擎 ID，可通过 capabilities 查询。");
        string? extension = ext == null ? null : NormalizeExtension(ext);
        byte[]? prefix = magic == null ? null : ParseMagic(magic);
        string? selectedKind = kind == null ? null : NormalizeKind(kind);
        string? selectedCapability = capability == null ? null : NormalizeCapability(capability);
        var matching = allFormats.Where(row =>
            (selectedEngine == null || row.EngineIds.Contains(selectedEngine, StringComparer.Ordinal)) &&
            (extension == null || row.Extensions.Contains(extension, StringComparer.Ordinal)) &&
            (prefix == null || row.Signatures.Any(signature => Matches(prefix, signature, complete: false))) &&
            (selectedKind == null || row.Kind.Equals(selectedKind, StringComparison.Ordinal)) &&
            (selectedCapability == null || MatchesCapability(row.Capabilities, selectedCapability))).ToArray();
        bool summarize = stats || (selectedEngine == null && extension == null && prefix == null &&
            selectedKind == null && selectedCapability == null);
        Xp3CxCatalog.Counts? profiles = summarize ? Xp3CxCatalog.PublicCounts(portableRoot) : null;
        return WithProfileWarnings(new
        {
            Filters = new
            {
                Engine = selectedEngine, Ext = extension, Magic = prefix == null ? null : Convert.ToHexString(prefix),
                Kind = selectedKind, Capability = selectedCapability, LocalEngineKindFilterApplied = false
            },
            Formats = matching,
            LocalEngines = local.Where(row =>
                (selectedEngine == null || row.EngineId.Equals(selectedEngine, StringComparison.OrdinalIgnoreCase)) &&
                (extension == null || row.Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase)) &&
                (prefix == null || (row.MagicAnchor is null or "head") && row.MagicHex is { Length: > 0 } hex &&
                    Matches(prefix, new PublicSignature([new SignaturePart(row.MagicOffset, hex)]), complete: false)) &&
                MatchesLocalEngineCapability(row, selectedCapability))
                .Select(row => new
                {
                    row.Id, row.LineageId, row.Revision, row.Name, row.EngineId, row.ExecutionKind, row.Extensions,
                    MagicAnchor = row.MagicAnchor ?? "head", row.MagicHex, row.MagicOffset,
                    row.Summary, AlgorithmNotes = row.ExecutionKind == "ai-recipe" ? row.AlgorithmNotes : null, row.ConfirmedUtc,
                    Capabilities = BuildLocalEngineCapabilities(row)
                }).ToArray(),
            Classification = AgentRulesExport.Categories(),
            Stats = !summarize ? null : new
            {
                TotalFormats = allFormats.Length,
                MatchedFormats = matching.Length,
                TotalEngines = Engines.Value.Length,
                TotalExtensions = allFormats.SelectMany(format => format.Extensions).Distinct(StringComparer.Ordinal).Count(),
                CategoryCount = AgentRulesExport.Categories().Length,
                ByKind = matching.GroupBy(format => format.Kind).OrderBy(group => group.Key, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal),
                FormatMatrix = BuildMatrixSummary(allFormats, "all"),
                MatchedMatrix = BuildMatrixSummary(matching, "matched"),
                Profiles = profiles
            }
        }, profiles, warnings);
    }

    internal static string[] MatchPublicSignatures(ReadOnlySpan<byte> header)
    {
        var found = new List<string>();
        foreach (var format in Formats.Value)
        {
            foreach (var signature in format.Signatures)
            {
                if (!Matches(header, signature, complete: true)) continue;
                found.Add(format.Id);
                break;
            }
        }
        return found.ToArray();
    }

    private static AgentResult WithProfileWarnings(object data, Xp3CxCatalog.Counts? profiles, List<string>? warnings = null)
    {
        if (profiles is { Diagnostics: > 0 })
            (warnings ??= []).Add("部分 XP3 外置配置未加载。请核对 Data/profiles 中配置文件的结构、读取权限和目录。");
        return warnings is { Count: > 0 } ? new(data, 2, warnings) : new(data);
    }

    private static string NormalizeExtension(string value)
    {
        var extension = value.AsSpan().Trim();
        if (!extension.IsEmpty && extension[0] == '.') extension = extension[1..];
        if (extension.Length is < 1 or > 32 ||
            !extension.ToString().All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-'))
            throw new ArgumentException("--ext 需要单个扩展名，例如 .xp3。");
        return "." + extension.ToString().ToLowerInvariant();
    }

    private static byte[] ParseMagic(string value)
    {
        var input = value.AsSpan().Trim();
        if (input.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) input = input[2..].TrimStart();
        Span<char> hex = stackalloc char[32];
        int digits = 0;
        foreach (char character in input)
        {
            if (character is ' ' or '\t' or '\r' or '\n')
            {
                if (digits > 0 && digits % 2 == 0) continue;
                throw InvalidMagic();
            }
            if (digits == hex.Length || !char.IsAsciiHexDigit(character)) throw InvalidMagic();
            hex[digits++] = character;
        }
        if (digits == 0 || digits % 2 != 0) throw InvalidMagic();
        return Convert.FromHexString(hex[..digits]);
    }

    private static ArgumentException InvalidMagic() =>
        new("--magic 需要 1–16 字节的十六进制文件头，例如 89 50 4E 47。");

    private static bool Matches(ReadOnlySpan<byte> header, PublicSignature signature, bool complete)
    {
        foreach (var part in signature.Parts)
        {
            int available = header.Length - part.Offset;
            if (complete && available < part.Bytes.Length) return false;
            if (available <= 0) continue;
            int count = Math.Min(available, part.Bytes.Length);
            if (!header.Slice(part.Offset, count).SequenceEqual(part.Bytes.AsSpan(0, count))) return false;
        }
        return !header.IsEmpty;
    }

    private static string[] Tokens(string values) => values.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    private static string[] Sorted(IEnumerable<string> values) => values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    private static PublicSignature Header(ReadOnlySpan<byte> marker) => new([new(0, Convert.ToHexString(marker))]);
    private static PublicSignature Hex(string marker) => new([new(0, marker)]);
    private static PublicSignature WithSubtype(ReadOnlySpan<byte> marker, ReadOnlySpan<byte> subtype) =>
        new([new(0, Convert.ToHexString(marker)), new(8, Convert.ToHexString(subtype))]);

    private static FormatInfo Format(string id, string name, string kind, string engines, string extensions,
        string[] operations, PublicSignature[]? signatures = null, string? notes = null) =>
        new(id, name, kind, Tokens(engines), Tokens(extensions), signatures ?? [], operations, notes);

    private static EngineInfo[] BuildEngines() => EngineProfiles.RegisteredNames
        .Concat(new Dictionary<string, string>
        {
            ["artemis"] = StaticScenarioFiles.Artemis, ["nitroplus"] = StaticScenarioFiles.Nitroplus,
            ["qlie"] = StaticScenarioFiles.Qlie, ["entis"] = StaticScenarioFiles.Entis
        })
        .Select(pair =>
        {
            var formats = Formats.Value.Where(format => format.EngineIds.Contains(pair.Key)).ToArray();
            return new EngineInfo(pair.Key, pair.Value, formats.Select(format => format.Id).ToArray(),
                Sorted(formats.SelectMany(format => format.Operations)));
        })
        .OrderBy(engine => engine.Id, StringComparer.Ordinal).ToArray();

    private static FormatInfo[] BuildFormats()
    {
        // Independently initialized CLI processes can query the registry before a scanner has registered CP932.
        _ = DataJson.Japanese;
        var formats = PrimaryFormats().ToDictionary(row => row.Id, StringComparer.Ordinal);
        foreach (var reader in CatalogArchives.RegisteredFormats)
        {
            string id = reader.Id switch
            {
                "PSB/EMOTE" => "psb",
                "UNITY/FS" => "unityfs",
                "ASSETS/UNITY" => "unity-serialized",
                "DAT/vf" => "vff",
                _ => reader.Id.ToLowerInvariant()
            };
            string engine = StaticScenarioFiles.CatalogArchiveProfile(reader.Id) switch
            {
                StaticScenarioFiles.Artemis => "artemis",
                StaticScenarioFiles.Nitroplus => "nitroplus",
                StaticScenarioFiles.Qlie => "qlie",
                StaticScenarioFiles.Entis => "entis",
                _ when reader.Owner.Contains(".Artemis.", StringComparison.Ordinal) => "artemis",
                _ when reader.Owner.Contains(".Qlie.", StringComparison.Ordinal) => "qlie",
                _ when reader.Owner.Contains(".Entis.", StringComparison.Ordinal) => "entis",
                _ => ""
            };
            if (formats.TryGetValue(id, out var primary))
            {
                formats[id] = primary with
                {
                    EngineIds = Sorted(primary.EngineIds.Concat(Tokens("catalog-archives " + engine))),
                    Operations = Sorted(primary.Operations.Concat(Extract)),
                    CatalogOwner = primary.CatalogOwner ?? reader.Owner,
                    CatalogTag = primary.CatalogTag ?? reader.Id
                };
                continue;
            }

            var declared = LegacyArchives.FormatHints(reader.Id);
            var layout = FixedDirectoryFormats.Find(reader.Id);
            var hints = ModernIndieCatalog.TryFormat(reader.Id, out var modern)
                ? (Extensions: modern.Extensions, Signatures: reader.Id == GameMakerFormats.WinTag
                    ? new PublicSignature[] { new([new(0, "464F524D"), new(8, "47454E38")]) }
                    : modern.Magic.Select(signature => Hex(signature)).ToArray())
                : AdditionalHints(reader.Id);
            string extensions = string.Join(' ', declared.Extensions, layout?.Extension, hints.Extensions).Replace('|', ' ');
            if (Tokens(extensions).Length == 0)
            {
                string tag = reader.Id.Split('/')[0];
                if (tag.Length is >= 2 and <= 8 && tag.All(char.IsAsciiLetterOrDigit))
                    extensions = "." + tag.ToLowerInvariant();
            }
            string? marker = declared.Magic.Length > 0 ? declared.Magic : layout?.Magic ?? OtherCatalogIndexes.FormatMagic(reader.Id);
            // A numeric layout field alone yields false file-header matches. The reader still appears by extension.
            var signatures = (marker is { Length: > 0 } && Convert.FromHexString(marker).Count(value => value >= 0x20) >= 2
                ? new[] { Hex(marker) } : []).Concat(hints.Signatures).ToArray();
            string[] operations = reader.Kind switch
            {
                "audio" when MusicSequenceFormats.Handles(reader.Id) => Extract,
                "image" or "audio" or "video" => [.. Extract, "convert"],
                "script" => [.. Extract, "restore-script"],
                "protected" => Discover,
                _ => Extract
            };
            formats.Add(id, Format(id, reader.Name, reader.Kind, "catalog-archives " + engine, extensions, operations, signatures) with
            {
                IsBuiltinPrimary = false,
                CatalogOwner = reader.Owner,
                CatalogTag = reader.Id
            });
        }
        return formats.Values.Select(row =>
        {
            string? decoder = DecodeFormat(row);
            return row with
            {
                EngineIds = Sorted(row.EngineIds), Extensions = Sorted(row.Extensions.Select(extension => extension.ToLowerInvariant())),
                Operations = Sorted(decoder == null ? row.Operations : [.. row.Operations, "decode"]),
                DecodeFormat = decoder
            };
        }).OrderBy(row => row.Id, StringComparer.Ordinal).ToArray();
    }

    private static string? DecodeFormat(FormatInfo row)
    {
        if (AgentDecoder.MediaFormats.Contains(row.Id, StringComparer.Ordinal) ||
            row.Kind == "wrapper" && LegacyCompression.StreamCodecs.Contains(row.Id, StringComparer.Ordinal)) return row.Id;
        if (row.Id == "psb-scn") return "psb";
        string key = row.Id switch { "gal/x" => "GAL/X200", "hg-2" => "HG2", _ => row.Id };
        if (row.Kind == "image" && LegacyPictures.CanonicalTag(key) is { } tag &&
            !LegacyPictures.RequiresCompanion(tag)) return AgentDecoder.LegacyPrefix + tag;
        return null;
    }
}

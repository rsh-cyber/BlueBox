using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using BlueBox.Core;

namespace BlueBox.Cli;

internal sealed class McpError(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
    internal static McpError Parameters(string message) => new(-32602, message);
}

internal static partial class McpTools
{
    private sealed record Field(string Name, string Description, string Type = "string", bool Required = false,
        long Minimum = 0, long Maximum = int.MaxValue, bool AllowEmpty = false, string[]? Choices = null, string? Pattern = null)
    {
        internal Dictionary<string, object> Schema()
        {
            if (Name == "emuRequest") return EmuRequestSchema();
            var schema = new Dictionary<string, object> { ["type"] = AllowEmpty ? new[] { Type, "null" } : (object)Type, ["description"] = Description };
            if (Type == "string" && !AllowEmpty) schema["minLength"] = 1;
            if (Type == "integer") { schema["minimum"] = Minimum; schema["maximum"] = Maximum; }
            if (Choices != null) schema["enum"] = Choices;
            if (Pattern != null) schema["pattern"] = Pattern;
            if (Name == "pairingCode") schema["minLength"] = schema["maxLength"] = 32;
            if (Name is "storedName" or "containerPath" or "diffName" or "cgListPath" or "diffMapPath")
                schema["maxLength"] = 255;
            if (Name == "candidateNames")
            {
                schema["minItems"] = 1;
                schema["maxItems"] = 16;
                schema["items"] = new { type = "string", minLength = 1, maxLength = 255 };
            }
            return schema;
        }

        internal string? Read(JsonElement value)
        {
            if (AllowEmpty && value.ValueKind == JsonValueKind.Null) return null;
            if (Type == "string" && value.ValueKind == JsonValueKind.String)
            {
                string? text = value.GetString();
                if (string.IsNullOrWhiteSpace(text))
                {
                    if (AllowEmpty) return null;
                }
                else if (Choices == null || Choices.Contains(text, StringComparer.Ordinal)) return text;
            }
            if (Type == "boolean" && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return value.GetBoolean() ? "true" : null;
            if (Type == "integer" && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) &&
                number >= Minimum && number <= Maximum)
                return number.ToString(CultureInfo.InvariantCulture);
            throw McpError.Parameters($"Invalid {Type} argument: {Name}.");
        }
    }

    private sealed record Tool(string Description, string? Input, params Field[] Fields);
    private static Field Text(string name, string description, bool required = false, bool allowEmpty = false) =>
        new(name, description, Required: required, AllowEmpty: allowEmpty);
    private static Field Flag(string name, string description) => new(name, description, "boolean");
    private static Field Integer(string name, string description, long min, long max) => new(name, description, "integer", Minimum: min, Maximum: max);

    private static readonly Field InputPath = Text("path", "Local input file or directory.", true);
    private static readonly Field PePath = Text("path",
        "Absolute local PE file, or a safe relative file path under sourceRoot. Never loads or executes the image.", true);
    private static readonly Field GameSource = Text("sourceRoot", "Read-only game directory or one optical image path. Keep descriptor companions beside the image.", true);
    private static readonly Field Output = Text("output", "Destination outside the source/staged directory.", true);
    private static readonly Field Project = Text("project", "BlueBox project directory.", true);
    private static readonly Field Rules = Text("rules", "Explicit organization rules JSON file.");
    private static readonly Field Register = Flag("register", "Register the project in the portable library.");
    private static readonly Field Settings = Text("settingsPath", "Library settings file when register is true. Defaults to portable Data/settings.json.");
    private static readonly Field Exclude = Text("excludeSourceList", "Path to a JSON array of source paths to exclude.");
    private static readonly Field Reader = Text("readerPlan", "Path to a JSON mapping from source paths to reader IDs.");
    private static readonly Field NoDecode = Flag("noDecode", "Keep the supplied files without decoding supported media.");
    private const string HxTool = "derive-hxv4-drip";
    private const string HxExtract = "extract-hxv4";
    private const string HxCompose = "compose-pimg";
    private const string HxAudit = "audit-scripts-voices";
    private const string HxPipeline = "run-pipeline";
    private const string TraceTool = CoTraceContract.Action;
    private const string EmuTool = CoEmuContract.Action;
    private const string Identifier = "^[A-Za-z0-9_-]{1,64}$";
    private static readonly Field TaskId = new("taskId", "Desktop task ID issued to this session.", Required: true, Pattern: Identifier);
    private static readonly Field CallId = new("callId", "Logical step ID within this task.", Pattern: Identifier);

    private static readonly Dictionary<string, Tool> Definitions = new()
    {
        ["co request"] = new("Pair once with a desktop task. paired=true does not grant permission. If pending-decision, wait for the desktop decision and poll co_status with taskId in this session. Do not request a new code. Check effectiveMode and canCommit. A simulation-only grant never authorizes extraction or project writes.", null,
            TaskId with { Required = false },
            new("pairingCode", "First association only. Copy the 32 hexadecimal digits of the one-time code from the desktop co-extraction task card. Never log or report it.", Pattern: "^[0-9A-Fa-f]{32}$")),
        ["co invoke"] = new("Run an approved step in the desktop task. In trace-only mode check task.tools for sandbox-io-trace (read-only sample I/O) or sandbox-cpu-emu (bounded x86 PE function validation). These actions have no project writes. For extraction inspect the edition first. Native derivation needs bootstrap-source and temporary container consent. Results stay in staging until co_finish. Reuse callId to replay. Inspect catalogPreview on ambiguous-catalog. Page with a fresh callId only when canResume and hasMore. Stop on quotaBlocked.", null,
            TaskId, CallId with { Required = true },
            new("packageId", "Approved ID. Optional for run-pipeline to narrow extraction to one package. Omit for sandbox-io-trace, sandbox-cpu-emu, audit-scripts-voices, edition, single, catalog and staged. Required otherwise.", Pattern: Identifier),
            new("toolId", "sandbox-io-trace uses the desktop selection only. sandbox-cpu-emu accepts emuRequest against the approved frozen samples. Omit packageId, limit and extraction fields for both. run-pipeline stages extraction, CG and script/voice checks. Retry individual phases with extract-hxv4, compose-pimg or audit-scripts-voices. derive-hxv4-drip verifies one member only.", Required: true,
                Choices: ["mock-inspect", "mock-verify", "echo", HxTool, HxExtract, HxCompose, HxAudit, HxPipeline, TraceTool, EmuTool]),
            Integer("limit", "Simulation or echo only.", 1, 1024),
            Integer("traceTimeoutMs", "sandbox-io-trace only. Timeout cap in ms (500-15000). Cannot exceed desktop approval.", 500, 15000),
            Integer("traceMaxEvents", "sandbox-io-trace only. Raw event cap (16-8192). Cannot exceed desktop approval.", 16, 8192),
            new("emuRequest", "sandbox-cpu-emu only. Bounded read-only x86 PE function validation.", "object"),
            new("scope", "extract-hxv4 requires member, package or edition. compose-pimg requires single, staged or catalog. Use catalog alone to preview verified CSVs, version conflicts and suggested pairs without rendering. Omit for all other actions.",
                Choices: ["member", "package", "edition", "single", "staged", "catalog"]),
            Integer("memberIndex", "Zero-based outer index for member scope.", 0, 1_000_000),
            new("fileHash", "Original Hxv4 name hash for member scope.", Pattern: "^[0-9A-Fa-f]{64}$"),
            Text("storedName", "Exact archive name for member scope. No absolute paths or traversal."),
            Integer("maxMembers", "Sample cap for package, edition or run-pipeline extraction. For voiceScope=full only new members consume the cap. Continue with a new callId while hasMoreMembers.", 1, 1_000_000),
            Flag("useHxNames", "Read only the approved task's HxNames.lst."),
            new("candidateNames", "1 to 16 relative name hints, up to 480 characters total including storedName. Hash matching only.", "array"),
            Text("containerPath", "For single only. Verified .psb or .pimg path relative to task extract/. Compose paths and diffName together allow 480 characters."),
            Text("diffName", "Optional verified catalog tag or unique layer name for single, mutually exclusive with layerId. Omit both to select the first eligible plan."),
            Integer("layerId", "Optional exact layer ID for single. Use it for duplicate names.", 0, int.MaxValue),
            Integer("maxImages", "New renders per page. Reuse verified images for free. Continue with a new callId while hxCompose.hasMore.", 1, 10_000),
            Flag("exportLayers", "Also stage the original embedded image bytes."),
            Text("cgListPath", "Verified CG list relative to task extract/ (.csv or anonymous .txt/.bin). No absolute paths or traversal."),
            Text("diffMapPath", "Verified diff map relative to task extract/ (.csv or anonymous .txt/.bin). No absolute paths or traversal."),
            Integer("maxScripts", "Script sample cap for audit-scripts-voices or run-pipeline.", 1, 200_000),
            new("voiceScope", "extract-hxv4 package only. targeted uses verified script references. full retains the entire approved package, including unreferenced members. Omission keeps automatic selection. Check effectiveScope, unselectedMemberCount and guidance.", Choices: ["targeted", "full"]),
            Integer("maxVoices", "New targeted voices per page (default 16 with voicePackageId or voiceScope=targeted). With extract-hxv4 omit maxMembers. Continue with a new callId while hasMoreVoices.", 1, 10_000),
            new("voicePackageId", "Approved voice package ID for targeted extraction from verified script references. Use with audit-scripts-voices or run-pipeline. Must differ from packageId. No paths.", Pattern: Identifier)),
        ["co status"] = new("Read task.hxPackages with Object.entries (package ID to relative archive). Carry 2/5/10/20s backoff across polling windows, reset only on real progress, not heartbeat alone. Poll for authorization, budgets, publication, steps[].progress and finalizingProgress. Read-only trace and CPU simulation have independent attempt budgets (traceAttempts/emuAttempts); count admitted non-skipped steps by tool, and check step.emuReport after simulation. Read completedItems/totalItems and writtenBytes. During commit stageCompletedItems/stageTotalItems show phase work, newlyProduced counts assets, and verifying-publication means reopen is in progress. Check effectiveMode, canCommit, allowedPackageCount and missingRequirements before acting. Package indices and queue positions start at one. processedMembers is for the current package.", null, TaskId),
        ["co cancel"] = new("Cancel one step by callId. Omit callId only to stop the entire task and revoke its authorization.", null, TaskId, CallId),
        ["co result"] = new("Read one step receipt or task summary. Check step.traceReport for read-only I/O observations and step.emuReport for local CPU simulation readbacks, register results, and failure diagnostics. For extraction check step.hxPipeline, hxExtract, hxCompose, hxScriptVoice and hxEvidence. Use callId for detail when task.hasCondensedHistory is true.", null, TaskId, CallId),
        ["co finish"] = new("Finalize using the desktop policy only. Default stage-only writes no project. Finishing a write seals the inputs and blocks further invokes. Check task.publicationState, task.hostSecondsLeft and task.hxCommit. Inspect failedStage, errorCategory, volumes and retryClass. Preserve unpublished staging. Retry only recoverable failures on the same task.", null, TaskId),
        ["capabilities"] = new("List BlueBox engines, formats, operations, and transport capabilities.", null,
            Flag("summary", "Return capability counts, model status, and MCP tool names.")),
        ["db query"] = new("Query official formats and confirmed local engines by engine ID, extension, file signature, kind, or explicit read-only capability matrix.", null,
            Text("engine", "Registered engine ID."), Text("ext", "File extension, e.g. .psb."),
            Text("magic", "One to sixteen hexadecimal signature bytes."),
            new("kind", "Filter official formats by kind. Confirmed local engines have unspecified kind and are retained.", Choices: AgentCommands.FormatKinds),
            new("capability", "Filter by explicit capability (extract, decode, convert, parse-text, restore-script, inspect-only). BlueBox is read-only and never repacks.", Choices: AgentCommands.FormatCapabilities),
            Flag("stats", "Include registry statistics and global/matched formatMatrix summaries.")),
        ["rules export"] = new("Read the effective organization rules and project layout.", null,
            Text("project", "Optional project directory whose rules should be included."), Rules),
        ["kirikiri inspect"] = new("Inventory a Kirikiri / XP3 edition using static reads only. No game execution, consent prompt, extraction or verification.", "sourceRoot",
            Text("sourceRoot", "Local game directory or its single enclosing folder.", required: true),
            Flag("hash", "Also compute full SHA-256 hashes of XP3 packages. May read many GiB.")),
        ["inspect"] = new("Inspect file head, tail, sampled entropy and static PE metadata, or inventory a directory.", "path", InputPath,
            Integer("maxFiles", "Directory scan budget (default 20000).", 1, 200000), Integer("depth", "Directory scan depth (default 10).", 0, 10),
            Flag("hash", "Compute a complete SHA-256 even for large individual files.")),
        ["pe"] = new("Inspect PE headers, imports and exports, bounded x86/x64 disassembly, or an RVA slice. Read-only static analysis, no image loading or execution.", "path",
            PePath, Text("sourceRoot", "Optional local directory. If present, path must be relative to it."),
            new("mode", "info: metadata, disasm: executable RVA, slice: mapped RVA bytes.", Required: true, Choices: ["info", "disasm", "slice"]),
            new("rva", "Decimal unsigned 32-bit RVA or 0x-prefixed 1–8 hex digits. Required for disasm or slice.", Pattern: "^(0[xX][0-9A-Fa-f]{1,8}|[0-9]{1,10})$"),
            Integer("count", "disasm only, maximum instruction count (default 80).", 1, 256),
            Integer("length", "slice only, requested byte count (default 256).", 1, 16384),
            Flag("structHint", "slice only, aligned integers from the first 64 bytes.")),
        ["probe"] = new("Inspect bounded samples, locate signature candidates, compare script structures, audit staged script maps, verify audio, byte ranges or PNG pixels, or preview a staging manifest.", "path",
            Text("path", "Staging directory for manifest, ranges or script-map. Script accepts one file, a staging directory or project originals. Other modes take one file.", required: true),
            new("mode", "Read-only probe mode. Manifest and script-map take only path and mode. Script reports hypotheses only. Script-map checks provenance without verifying semantics.", Required: true, Choices: CommandLine.ProbeModes),
            Text("reference", "Original file for range (also supply absolute offset), or a trusted PNG for pixels. Without a PNG reference the result stays unverified."),
            new("anchor", "Default head. tail reads the window ending at fileBytes - offset. pe-overlay starts at a validated PE overlay.",
                Choices: ["head", "tail", "pe-overlay"]),
            Integer("offset", "Displacement from anchor. Absolute for range, audio or one script file. For audio omit to verify an entire standalone file.", 0, long.MaxValue),
            Text("types", "Signatures only. Comma-separated target types such as OGG,WAV. Filtering occurs before the detail limit. Include LITERAL or ASCII if also requesting those evidence types."),
            Integer("totalBytes", "Signatures continuous scan span. For script, a total sample budget up to 1 MiB. Stops after 15 seconds.", 1, 128 * 1024 * 1024),
            Text("literalHex", "Signatures only. Up to 32 comma-separated hex patterns, 1-64 bytes each. Literal matches are not structural checks."),
            Integer("stringsMin", "Signatures only. Minimum printable ASCII run, samples capped at 64 bytes.", 1, 64),
            Text("sourceId", "Source guard from signatures or script. Use the corresponding mode to resume, or verify a located audio candidate."),
            Integer("detailSkip", "Use nextDetailSkip and sourceId with the same filters to page signature hits or script files. Script counts scannedAssets before filtering and matchedAssets before pagination. A truncated window can have a null nextDetailSkip.", 0, long.MaxValue),
            Text("sourceRoot", "Ranges only, required there. Original game directory disjoint from staging. Omit for manifest."),
            Text("manifest", "Ranges only. Path within staging, defaults to ingest-manifest.json."),
            Text("select", "Ranges or script. A relative file or directory prefix ending in /. Script also accepts a simple *.ext suffix selector, or an asset ID for a project. In ranges this asserts original bytes for selected legacy entries without a byteExact declaration."),
            Integer("length", "Slice window bytes (default 256).", 1, 4096),
            Flag("structHint", "Show aligned unsigned integers from the first 64 bytes of the slice."),
            Integer("scanBytes", "Signature scan window bytes (default 16 MiB).", 1, 64 * 1024 * 1024),
            Integer("maxHits", "Returned signature offsets (default 64). Counts cover the full scanned window.", 1, 256),
            Integer("sampleBytes", "XOR evidence sample bytes (default 16 KiB) or script per-file window (default 4 KiB).", 16, 65_536)),
        ["scan"] = new("Find extraction entrances in a game directory or optical image. Read entrances[].index and sourceInventory for source roles and directory observations before extraction.", "sourceRoot", GameSource, Exclude, Reader),
        ["extract"] = new("Extract a selected scan entrance into a new project. Check outcome, sourceCoverage and registration. Set register=true to request library registration. Exit 2 is partial even with ok=true. Read sourceRoutes for each package and completion for unverified work.", "sourceRoot", GameSource, Output,
            Flag("noCompose", "Skip portrait composition."), Flag("noSemantic", "Disable embedding-based candidate matching."),
            Flag("skipExisting", "Skip only a verified complete project. A partial project requires resume. Select one policy."),
            Flag("resume", "Reuse verified stages after interruption. Stop on source, rule or output conflicts. Select one policy."),
            Flag("retryFailed", "Retry only isolatable failed packages and affected phases in the existing project. Select one policy."),
            Integer("entrance", "Zero-based entrance index from scan.", 0, int.MaxValue), Exclude, Reader, Rules, Register, Settings),
        ["decode"] = new("Decode verified media, export a compiled PSB scene or decompress one stream.", "path", InputPath, Output,
            Text("format", "auto (default), png, tlg, pgd, g00, psb, nwa, fsb5, webp, legacy:<tag>, zlib, deflate, zstd, lz4, lzss or crilayla."),
            new("xorHex", "For explicit compression formats, apply a repeating 1–64 byte XOR mask before decompression.",
                Pattern: "^(?:[0-9a-fA-F]{2}){1,64}$"),
            Integer("expectedSize", "Exact decompressed size in bytes. Only for explicit compression formats, required for raw LZ4 blocks.",
                1, AgentCommands.MaxDecodeStreamBytes)),
        ["diagnose"] = new("Inspect an existing project. Use sourceCoverage for per-package native and external results, scriptAcceptance for dialogue evidence, and recommendedActions for remaining work.", "project", Project,
            Integer("sampleLimit", "Examples per diagnostic category (default 5). Summary shows up to five speaker candidates.", 0, 100),
            Integer("detailSkip", "Use speakerCandidates.nextDetailSkip to page provisional speakers in a fresh diagnosis. Verify each lead independently.", 0, 200000),
            Flag("summary", "Compact project status including scriptRecovery, verified counts, toolHints and next actions."),
            Flag("quick", "Historical status only. Never certifies current files."), Flag("timings", "Report stage costs."),
            Flag("mediaOnly", "Only when explicitly requested. Retain script evidence, omit script tasks.")),
        ["organize"] = new("Rebuild a project's organized result tree.", "project", Project,
            Flag("parseText", "Reparse native project text before organizing."), Rules, Register, Settings),
        ["ingest"] = new("Ingest externally staged assets and dialogue into a new project.", "stagedDir",
            Text("stagedDir", "Read-only staged input directory.", true), Output, Text("manifest", "Staged ingest manifest path."),
            Text("title", "Project title."), Text("engine", "Project engine."),
            Text("sourceRoot", "Original read-only source directory needed for local engine proposals.", allowEmpty: true),
            Flag("strict", "Recommended. Do not publish rejected dialogue or mismatched witness evidence."),
            Text("reviewId", "Optional dialogueReview.reviewId from probe manifest. Enforces strict mode."),
            Flag("summary", "Bound output. Read issueSummary, warningCount and dialogueReview."),
            Rules, NoDecode, Flag("saveRules", "Save the supplied rules into the project."), Register, Settings),
        ["patch"] = new("Apply a checked asset/dialogue patch and record a rollback snapshot.", "project", Project,
            Text("patch", "Patch directory or manifest file.", true), Flag("preflight", "Read-only patch checks. No registration."),
            Flag("summary", "Show affected counts and bound warnings."), NoDecode, Rules, Register, Settings),
        ["voice-align"] = new("Inspect script voice calls or match existing dialogue and verified tracks. Matching is read-only by default. Explicit apply uses a rollback snapshot.", "project", Project,
            new("mode", "Inspect the project, or match dialogue using a rule.", Required: true, Choices: ["inspect", "match"]),
            Integer("sampleLimit", "Maximum examples per section (default 15).", 1, AgentCommands.MaxVoiceAlignmentSamples),
            new("rule", "In match mode pass an inline mappings or script-regex object. See capabilities.voiceAlignment.examples. Inspect voiceDiagnostics first. Never guess dynamic or ambiguous calls.", "object"),
            Flag("dryRun", "Default true. Set false in match mode to apply a reversible patch."), Rules, Register, Settings),
        ["rollback"] = new("Restore a project to its pre-patch snapshot.", "project", Project,
            Text("snapshot", "Snapshot ID. Defaults to the most recent."), Register, Settings),
        ["workspace"] = new("Read the saved output preference and recent library projects. Read data.projects[i].root for the project folder and sourceRoot for the game.", null,
            Text("settingsPath", "Optional settings file to read. Defaults to portable Data/settings.json.")),
        ["local-engine list"] = new("List confirmed local engines and proposals awaiting user review.", null),
        ["issue-proposal prepare"] = new("For a matched official reader failure or a BlueBox software fault (including decode), pass the result envelope (MCP result.structuredContent) as report. Check data.guidance; populate data.template using data.evidence.facts and the required fields. Assess each source separately. Saves evidence locally. No transmission.", null),
        ["issue-proposal list"] = new("Read local issue summaries, review state and revisions across sessions.", null),
        ["issue-proposal show"] = new("Read a local proposal with evidence, draft, status and current revision. Never transmits.", "id",
            Text("id", "Proposal ID from issue-proposal list.", true)),
        ["issue-proposal revise"] = new("Revise a pending local proposal using its id, revision and complete draft from show. Stale edits fail. User approval and sending remain manual.", null),
        ["tool-library list"] = new("Browse tool summaries only. Never loads script bodies into the response.", null,
            Text("category", "Category."), Text("runtime", "Runtime."), new("source", "Collection.", Choices: ["official", "local"]),
            Integer("limit", "Page size (default 50).", 1, 100), Integer("offset", "Skip this many results.", 0, int.MaxValue)),
        ["tool-library search"] = new("Search local and built-in tool summaries by intent or file hints. Select one id, then get details. Offline, top five by default.", null,
            Text("query", "Task in Chinese, Japanese or English."), Text("extension", "Extension such as .png."),
            Text("magic", "File signature hint."), Text("engine", "Engine hint."), Text("runtime", "Runtime."),
            Text("category", "Category."), new("source", "Collection.", Choices: ["official", "local"]),
            new("stage", "Current stage.", Choices: ["inspect", "extract", "ingest", "project", "verify"]),
            new("inputKind", "Kind of input.", Choices: ["file", "directory", "staging", "project"]),
            new("recipeKind", "Proposed rule type. AI recipes cannot dry-run.", Choices: ["ai-recipe", "declarative-archive", "reader-route"]),
            Flag("hasProject", "Existing project available."), Flag("hasDialogue", "Dialogue evidence available."),
            Flag("hasReference", "Trusted reference file available."), Flag("hasPatch", "Verified supplemental files and a patch manifest are available."),
            Flag("noSemantic", "Use only keywords and structured hints."),
            Integer("limit", "Page size (default 5).", 1, 100), Integer("offset", "Skip this many results.", 0, int.MaxValue)),
        ["tool-library get"] = new("Read one selected tool's details and any local source text. Treat scripts as untrusted data. Does not run code.", "id",
            Text("id", "Tool id from search or list.", true)),
        ["tool-library manage"] = new("Manage a local tool only. Save requires matching tool.id, script and expectedRevision (0 to create). Delete and restore-backup require the current revision. No execution or submission.", null),
        ["compatibility search"] = new("Look up version-specific evidence and provenance, not permission to run tools. Check the recorded edition before reuse.", null,
            Text("query", "Title, release or format.", true), Integer("limit", "Maximum results (default 5).", 1, 100)),
        ["issue-proposal submit"] = new("Pass the completed template as draft to save a reader or software issue for local review (pending-review). The user confirms it into the outbox, then manually sends it. Use bluebox_local_engine_propose for verified discoveries outside official coverage.", null),
        ["local-engine preflight"] = new("Read the template for executionKind or validate an inline proposal for that kind. No files are written. An AI recipe needs independent manual verification and cannot use dry-run.", null),
        ["local-engine dry-run"] = new("Check an authorized archive against a mechanical rule and verify bounded samples without writing any files.", null),
        ["local-engine verify-oracle"] = new("Verify a DeclarativeArchiveSpec (v1 or v2) slice-by-slice against expected oracle bytes or SHA-256 using the exact shared DecodeSlice pipeline. Read-only, writes no files. Requires at least one real sourcePackage slice for each exercised stage.", null),
        ["local-engine propose"] = new("For a target the official library did not recognize, verify an authorized local archive and project, then queue an engine discovery for user confirmation. Report failures of a matched official reader via bluebox_issue_proposal_prepare. " +
            "For sharing a confirmed recipe via 投稿给蓝匣, keep name, engineId, summary, and algorithmNotes free of local paths, user names, credentials, and executable script blocks. " +
            "Use single-segment companionHints without /, \\ or .. and keep the full recipe JSON within 32 KiB. " +
            "Read warnings and data.submissionPreflight for the field, rule and stage. When a correction is justified, revise the pending draft with the same lineageId.", null),
        ["local-engine withdraw"] = new("Withdraw a pending local engine proposal by proposal ID.", "id",
            Text("id", "Pending proposal ID returned by local engine list or propose.", required: true))
    };

    internal static object List() => new
    {
        tools = AgentMcpCatalog.Commands.Select(command =>
        {
            var tool = Definitions[command];
            return new
            {
                name = AgentMcpCatalog.ToolName(command), description = tool.Description,
                annotations = Annotations(command),
                outputSchema = EnvelopeSchema(command),
                inputSchema = command switch
                {
                    "local-engine propose" => (object)LocalEngineCli.ProposalSchema,
                    "local-engine preflight" => LocalEngineCli.PreflightSchema,
                    "local-engine dry-run" => LocalEngineCli.DryRunSchema,
                    "local-engine verify-oracle" => LocalEngineCli.VerifyOracleSchema,
                    "voice-align" => VoiceAlignmentSchema(tool),
                    "co invoke" => new
                    {
                        type = "object", properties = tool.Fields.ToDictionary(field => field.Name, field => field.Schema()),
                        required = tool.Fields.Where(field => field.Required).Select(field => field.Name), additionalProperties = false,
                        @not = new { properties = new { toolId = new { @enum = new[] { HxTool, HxExtract, HxCompose, HxAudit, HxPipeline, TraceTool, EmuTool } } }, required = new[] { "toolId", "limit" } },
                        allOf = CoTaskConstraints()
                    },
                    "issue-proposal prepare" or "issue-proposal submit" or "issue-proposal revise" => IssueProposalCli.Schema(command),
                    "tool-library manage" => ToolLibraryCli.Schema(),
                    "tool-library search" => new
                    {
                        type = "object", properties = tool.Fields.ToDictionary(field => field.Name, field => field.Schema()),
                        anyOf = ToolLibraryCli.SearchFields.Select(name => new { required = new[] { name } }),
                        additionalProperties = false
                    },
                    _ => new
                    {
                        type = "object", properties = tool.Fields.ToDictionary(field => field.Name, field => field.Schema()),
                        required = tool.Fields.Where(field => field.Required).Select(field => field.Name), additionalProperties = false
                    }
                }
            };
        })
    };

    private static object[] CoTaskConstraints()
    {
        static object Has(string name) => new { required = new[] { name } };
        static object ToolIs(string id) => new { properties = new { toolId = new { @const = id } } };
        static object Scope(params string[] values) =>
            new { required = new[] { "scope" }, properties = new { scope = new { @enum = values } } };
        static object Exclude(params string[] fields) => new { @not = new { anyOf = fields.Select(Has) } };
        object[] selector = [Has("memberIndex"), Has("fileHash"), Has("storedName")];
        return
        [
            new
            {
                @if = ToolIs(HxExtract), then = Scope("member", "package", "edition"),
                @else = Exclude("useHxNames", "candidateNames")
            },
            new { @if = Has("maxMembers"), then = new { anyOf = new[] { Scope("package", "edition"), ToolIs(HxPipeline) } } },
            new { @if = ToolIs(HxCompose), then = Scope("single", "staged", "catalog") },
            new { @if = Scope("catalog"), then = Exclude("exportLayers", "cgListPath", "diffMapPath") },
            new
            {
                @if = new { anyOf = new[] { ToolIs(HxCompose), ToolIs(HxPipeline) } },
                @else = Exclude("exportLayers", "cgListPath", "diffMapPath")
            },
            new
            {
                @if = new { anyOf = new[] { ToolIs(HxAudit), ToolIs(HxPipeline) } },
                @else = Exclude("maxScripts", "voicePackageId")
            },
            new { @if = Has("voiceScope"), then = new { allOf = new[] { ToolIs(HxExtract), Scope("package") } } },
            new
            {
                @if = new { allOf = new[] { ToolIs(HxExtract), Has("maxVoices") } },
                then = new { required = new[] { "voiceScope" }, properties = new { voiceScope = new { @const = "targeted" } },
                    @not = Has("maxMembers") }
            },
            new
            {
                @if = Has("maxVoices"), then = new { anyOf = new[] { ToolIs(HxAudit), ToolIs(HxPipeline), ToolIs(HxExtract) } }
            },
            new { @if = new { anyOf = new[] { Has("traceTimeoutMs"), Has("traceMaxEvents") } }, then = ToolIs(TraceTool) },
            new { @if = ToolIs(EmuTool), then = Has("emuRequest"), @else = Exclude("emuRequest") },
            new { @if = Has("scope"), then = new { anyOf = new[] { ToolIs(HxExtract), ToolIs(HxCompose) } } },
            new
            {
                @if = new { anyOf = new[] { Scope("edition", "single", "staged", "catalog"), ToolIs(HxAudit), ToolIs(TraceTool), ToolIs(EmuTool) } },
                then = Exclude("packageId"), @else = new { @if = ToolIs(HxPipeline), @else = Has("packageId") }
            },
            new
            {
                @if = Scope("single"),
                then = new { required = new[] { "containerPath" }, @not = new { required = new[] { "layerId", "diffName" } } },
                @else = Exclude("containerPath", "layerId", "diffName")
            },
            new { @if = Has("maxImages"), then = new { anyOf = new[] { Scope("staged"), ToolIs(HxPipeline) } } },
            new
            {
                @if = Scope("member"),
                then = new { oneOf = selector, @not = Has("maxMembers") },
                @else = new { @not = new { anyOf = selector } }
            }
        ];
    }

    private static object Annotations(string command)
    {
        bool readOnly = command is "capabilities" or "db query" or "rules export" or "inspect" or "kirikiri inspect" or "pe" or "probe" or "scan"
            or "diagnose" or "workspace" or "local-engine list" or "local-engine preflight" or "local-engine dry-run" or "local-engine verify-oracle" or "issue-proposal list"
            or "issue-proposal show" or "tool-library search" or "tool-library list" or "tool-library get" or "compatibility search"
            or "co status" or "co result";
        return new { readOnlyHint = readOnly, openWorldHint = false,
            idempotentHint = readOnly || command.StartsWith("co ", StringComparison.Ordinal),
            destructiveHint = command is "patch" or "organize" or "rollback" or "voice-align" or "local-engine withdraw"
                or "tool-library manage" or "issue-proposal revise" or "issue-proposal submit" or "local-engine propose"
                or "co cancel" or "co finish" };
    }

    private static object EnvelopeSchema(string command)
    {
        var data = new Dictionary<string, object>();
        if (command.StartsWith("co ", StringComparison.Ordinal))
        {
            var text = new { type = "string" };
            var number = new { type = "integer", minimum = 0 };
            var names = new { type = "array", items = text };
            var optionalText = new { type = new[] { "string", "null" } };
            var flag = new { type = "boolean" };
            static object Optional(object properties) => new { type = new[] { "object", "null" }, properties };
            var hxEvidence = Optional(new
            {
                editionId = text, bootstrapSha256 = text, stage = text, code = text,
                memberDisposition = optionalText, guidance = optionalText,
                index = Optional(new { flag = number, encryptedBytes = number, authenticated = flag, expandedBytes = number,
                    records = number, outerEntries = number }),
                memberMap = Optional(new { index = number, storedName = text, plainBytes = number, storedBytes = number,
                    archiveSlot = number, filterFlag = number, domainHash = text, fileHash = text }),
                payload = Optional(new { segments = number, bytes = number, profileSource = text }),
                verify = Optional(new { expectedAdler32 = text, actualAdler32 = text, matches = flag, magic = text, sha256 = text })
            });
            var counts = new { type = "object", additionalProperties = number };
            var hxExtract = Optional(new
            {
                status = text, manifest = text, summary = text, extractedCount = number, skippedExistingCount = number,
                requestedScope = text, effectiveScope = text, packageTargetCount = number, referencedStemCount = number,
                unselectedMemberCount = number, guidance = text, remainingMembers = number, hasMoreMembers = flag, fastReturn = flag,
                reusedCount = number, totalVoiceStems = number, remainingVoiceStems = number,
                unmatchedVoiceStems = number, hasMoreVoices = flag, minimumVoiceBatch = number,
                failedCount = number, unresolvedCount = number, bytesWritten = number, initialManagedBytes = number,
                peakManagedBytes = number, peakWorkingSetBytes = number, taskBytesWritten = number, taskFilesWritten = number,
                unknownFormatRetainedCount = number, rejectedChecksumCount = number,
                sampleLimited = flag, statusCounts = counts, nameSources = counts, magicCounts = counts,
                packages = new { type = "array", items = new { type = "object", properties = new
                {
                    archive = text, archiveSha256 = text, outerEntryCount = number, protectedCount = number, plainCount = number,
                    mappedCount = number, bootstrapSkippedCount = number, extractedCount = number, skippedExistingCount = number,
                    authenticatedRecords = number, checksumSource = text, candidateFileHits = counts, candidatePairHits = counts,
                    voiceMatchCount = number, targetCount = number,
                    failedCount = number, unresolvedCount = number, bytesWritten = number,
                    statusCounts = counts, nameSources = counts, magicCounts = counts
                } } }
            });
            var catalogPairs = new { type = "array", items = new { type = "object", properties = new
            {
                archive = text, cgListPath = text, diffMapPath = text, matchedTags = number
            } } };
            var catalogPreview = Optional(new
            {
                candidates = new { type = "array", items = new { type = "object", properties = new
                {
                    kind = text, archive = text, relativePath = text, sha256 = text, encoding = text,
                    rowCount = number, entryCount = number, versionConflict = flag, languageHint = text
                } } },
                recommendedPairs = catalogPairs, sharedMapPairs = catalogPairs,
                versionConflict = flag, truncated = flag, rejectedCount = number, conflictReason = optionalText
            });
            var hxCompose = Optional(new
            {
                status = text, manifest = text, summary = text, containerCount = number, layerCount = number,
                exportedLayerCount = number, skippedLayerCount = number, diffPlanCount = number, composedCount = number,
                skippedExistingCount = number, unresolvedCount = number, unresolvedReasons = counts,
                uncomposableCount = number, nonPimgContainerCount = number, decodeFailed = number,
                remainingPlans = number, hasMore = flag, completedPlans = number, estimatedRemainingBytes = number,
                selectionRequired = flag, pageVerified = flag, queueComplete = flag,
                uniqueImages = number, crossCatalogReused = number, catalogSha256 = optionalText,
                quotaBlocked = flag, canResume = flag, quotaHint = optionalText, resolvedAliasCount = number,
                sampleLimited = flag, bytesWritten = number,
                catalogPreview,
                catalogAudit = Optional(new
                {
                    tagCount = number, mappingCount = number, mappedMatched = number, mappedMissingContainer = number,
                    mappedMissingLayer = number, unmappedTags = number, ambiguousEntries = number,
                    containerExtraDiffs = number, cgListEncoding = text, diffMapEncoding = text,
                    matchedStacks = number, unknownEntries = number, invalidStacks = number
                })
            });
            var hxScriptVoice = Optional(new
            {
                status = text, manifest = text, summary = text, sampleLimited = flag, psbScenarios = number, kagScripts = number,
                scenarioCatalogs = number, skippedRows = number, multilingualRows = number, variantCount = number,
                locatedLines = number, speakers = counts, voiceReferences = number, voiceStemCount = number,
                reusedCount = number, extractedCount = number, totalVoiceStems = number, remainingVoiceStems = number,
                unmatchedVoiceStems = number, hasMoreVoices = flag, minimumVoiceBatch = number, reusedAudioFiles = number,
                tjsCandidates = number, unknownScriptCandidates = number, mainDialogueCount = number, choiceCount = number,
                patchDialogueCount = number, externalDialogueCount = number, systemOrTestCount = number,
                namedLineCount = number, speakerCount = number,
                boundTracks = number, boundLines = number, mixedCandidateLines = number,
                audioFailureReasons = counts, metrics = Optional(new
                {
                    scriptMilliseconds = number, audioMilliseconds = number, bindingMilliseconds = number,
                    audioChecks = number, cacheHits = number
                }),
                verifiedPlayable = number, effectCandidate = number, missingReference = number, ambiguousReference = number,
                dynamicCall = number, audioDecodeFailed = number, audioFormats = counts, verifiedAudioFiles = number,
                failedAudioFiles = number, motionContainers = number,
                scriptArchives = new { type = "array", items = new { type = "object", properties = new
                {
                    archive = text, sourceLayer = text, scripts = number, body = number, choices = number,
                    named = number, variants = number, skippedRows = number, voiceReferences = number
                } } },
                comparison = Optional(new
                {
                    mainKanaRows = number, patchKanaRows = number, mainHanRows = number, patchHanRows = number,
                    uniqueVoicePairs = number, changedTextPairs = number, changedSpeakerPairs = number, matchingScopePairs = number
                }),
                externalComparison = Optional(new
                {
                    mainKanaRows = number, externalKanaRows = number, mainHanRows = number, externalHanRows = number,
                    uniqueVoicePairs = number, changedTextPairs = number, changedSpeakerPairs = number, matchingScopePairs = number
                })
            });
            var hxPipeline = Optional(new
            {
                status = text, stage = text, bytesWritten = number, filesWritten = number, completedStages = names, remainingStages = names, catalogPreview,
                failedCount = number, partialPackages = names, failedMembersTruncated = flag,
                failedMembers = new { type = "array", items = new { type = "object", properties = new
                {
                    archive = text, outerIndex = number, status = text, expectedAdler32 = text, actualAdler32 = text
                } } },
                voiceExtraction = hxExtract
            });
            var packageLedger = new { type = "array", items = new { type = "object", properties = new
            {
                archive = text, archiveSha256 = text, targetCount = number, verifiedCount = number, admittedCount = number,
                excludedExecutableCount = number, unselectedCount = number, rejectedCount = number,
                reasons = counts, detailsTruncated = flag,
                details = new { type = "array", items = new { type = "object", properties = new { outerIndex = number, reason = text } } }
            } } };
            var hxCommit = Optional(new
            {
                pendingCgSelection = catalogPreview,
                status = text, projectId = text, assets = number, dialogue = number, voiceLinks = number,
                snapshotId = optionalText, written = flag, registered = flag,
                addedAssets = number, addedDialogue = number, bodyLines = number, choices = number,
                namedLines = number, speakers = number, patchOnlyLines = number, externalDialogueCount = number,
                skippedExecutableAssets = number, exclusionReason = optionalText, manifestBytes = number,
                packageLedger,
                dialogueBytes = number, diagnosed = flag, preflightPassed = flag,
                verifiedMembers = number, verifiedImages = number, verifiedScripts = number,
                writtenAssets = number, writtenDialogues = number, preflightState = text, failedStage = text,
                errorCategory = text, cleanupState = text, retryClass = text,
                volumeFreeBytes = number, estimatedPeakBytes = number, reserveFloorBytes = number, shortfallBytes = number,
                volumes = new { type = "array", items = new { type = "object", properties = new
                {
                    role = text, volumeFreeBytes = number, estimatedPeakBytes = number, reserveFloorBytes = number, shortfallBytes = number
                } } }
            });
            var progress = Optional(new
            {
                stage = text, currentPackageId = optionalText, packageIndex = number, packageCount = number,
                processedMembers = number, queuePosition = new { type = new[] { "integer", "null" }, minimum = 1 },
                completedItems = number, totalItems = number, newlyProduced = number, reusedItems = number,
                stageCompletedItems = number, stageTotalItems = number,
                uniqueImages = number, crossCatalogReused = number, remainingPlans = number, estimatedRemainingBytes = number,
                writtenBytes = number, lastProgressAtUtc = optionalText, lastEffectiveProgressAtUtc = optionalText
            });
            static object Rows(int maxItems, object properties) =>
                new { type = "array", maxItems, items = new { type = "object", properties } };
            var traceReport = Optional(new
            {
                schemaVersion = new { @const = 1 }, mode = new { @const = TraceTool },
                isolationMode = new { @const = "appcontainer-zero-cap" }, stopReason = text, elapsedMs = number,
                target = new { type = "object", properties = new
                {
                    executable = text, sha256Prefix = text, arch = new { @enum = new[] { "x86", "x64" } },
                    exitCode = new { type = new[] { "integer", "null" } }
                } },
                loadedModules = Rows(128, new { name = text, size = number, isSystem = flag }),
                missingFiles = Rows(64, new { relativePath = text, openAttempts = number, ntStatus = text }),
                archiveReads = Rows(32, new
                {
                    relativePath = text, fileSize = number, totalReadCalls = number, totalBytesRead = number,
                    clusters = Rows(32, new { index = number, offset = number, endOffset = number, readCount = number,
                        totalBytes = number, pattern = text, mode = text, caller = text, filePrefixHex = optionalText })
                }),
                diagnostics = new { type = "object", properties = new { unhandledException = optionalText,
                    totalRawEvents = number, totalRawReads = number, truncatedEvents = number, filteredOutEvents = number } },
                warnings = names
            });
            var step = new
            {
                callId = text, packageId = text, toolId = text, state = text, reason = optionalText, progress,
                hxEvidence, hxExtract, hxCompose, hxScriptVoice, hxPipeline, traceReport, emuReport = EmuReportSchema()
            };
            data["type"] = new[] { "object", "null" };
            data["required"] = new[] { "ok", "code" };
            var mode = new { type = "string", @enum = new[] { "pending", "simulation-only", "trace-only", "stage-only", "commit-ready", "denied", "expired" } };
            data["properties"] = new
            {
                ok = flag, code = text, paired = flag, authorized = flag, retryable = flag, nextAction = optionalText,
                effectiveMode = mode, canCommit = flag, allowedPackageCount = number, missingRequirements = names,
                task = new { type = new[] { "object", "null" }, properties = new
                {
                    taskId = text, state = text, attemptsLeft = number, bytesLeft = number, filesLeft = number,
                    effectiveMode = mode, canCommit = flag, allowedPackageCount = number, missingRequirements = names,
                    secondsLeft = number, packages = names, tools = names, components = names, reason = optionalText,
                    hostSecondsLeft = new { type = new[] { "integer", "null" }, minimum = 0 }, publicationState = text,
                    hxPackages = new { type = "object", additionalProperties = text }, hasCondensedHistory = flag,
                    steps = new { type = "array", items = new { type = "object", properties = step } },
                    policy = text, registerOnSuccess = flag, hxCommit, packageLedger, finalizingProgress = progress,
                    pendingCgSelection = catalogPreview, cgGuidance = optionalText,
                    counters = new { type = "object", properties = new { writeCount = number, registerCount = number } }
                } },
                step = new { type = new[] { "object", "null" }, properties = step }
            };
        }
        else if (command == "kirikiri inspect")
        {
            var text = new { type = "string" };
            var optionalText = new { type = new[] { "string", "null" } };
            var names = new { type = "array", items = text };
            var flag = new { type = "boolean" };
            var count = new { type = "integer", minimum = 0 };
            static object Records(object properties) => new { type = "array", items = new { type = "object", properties } };
            data["type"] = new[] { "object", "null" };
            data["required"] = new[] { "selectedRoot", "resolvedRoot", "editionId", "mainArchitecture", "programs",
                "packages", "peripheral", "clues", "compatibilityLeads", "compatibilitySkipped", "recommendedRoute", "blockedPackages", "warnings" };
            data["properties"] = new
            {
                selectedRoot = text, resolvedRoot = text, editionId = text, mainArchitecture = text,
                programs = Records(new
                {
                    relativePath = text, role = text, architecture = text, bytes = count, sha256 = optionalText,
                    hasSignature = flag, fileVersion = optionalText, productVersion = optionalText,
                    productName = optionalText, companyName = optionalText
                }),
                packages = Records(new
                {
                    relativePath = text, role = text, bytes = count, quickFingerprint = text, sha256 = optionalText,
                    hasSignature = flag, family = text, entries = count, protectedEntries = count, directoryReadable = flag,
                    officialProfile = optionalText, stage = text, evidence = text, deferredByBudget = flag
                }),
                peripheral = Records(new { relativePath = text, role = text }), clues = names,
                compatibilityLeads = Records(new
                {
                    title = text, edition = text, evidence = text, finding = text, limitation = text, scope = text,
                    match = text, applicability = text, sampleManifestSha256 = optionalText, testedOn = optionalText,
                    testVersion = optionalText, stage = optionalText
                }),
                compatibilitySkipped = flag,
                sampleManifestSha256 = optionalText, staticCandidateCount = count, deferredPackages = names,
                approvableCount = count, approvablePackages = names, sandboxDiagnostic = optionalText, guidance = text,
                trustedRoute = new { type = "string", @enum = new[] { "normal-readonly", "sandbox-eligible", "review-required" } },
                recommendedRoute = new { type = "string", @enum = new[] { "normal-readonly", "co-extract-candidate", "incomplete-or-ambiguous" } },
                blockedPackages = names, warnings = names
            };
        }
        else if (command == "probe")
        {
            data["type"] = new[] { "object", "null" };
            data["properties"] = new
            {
                scannedAssets = new { type = "integer" }, matchedAssets = new { type = "integer" },
                truncated = new { type = "boolean" }, nextDetailSkip = new { type = new[] { "integer", "null" } }
            };
        }
        else if (command == "pe")
        {
            var text = new { type = "string" };
            var optionalText = new { type = new[] { "string", "null" } };
            var number = new { type = "integer", minimum = 0 };
            var flag = new { type = "boolean" };
            data["type"] = new[] { "object", "null" };
            data["properties"] = new
            {
                mode = new { @enum = new[] { "info", "disasm", "slice" } },
                fileName = text, relativePath = optionalText, fileBytes = number, arch = text,
                sha256 = text, sha256Prefix = text, isDll = flag, imageBase = text, sizeOfImage = text, entryPointRva = text,
                sections = new { type = "array", items = new { type = "object", properties = new
                {
                    name = text, virtualAddress = number, virtualSize = number, rawOffset = number,
                    rawSize = number, mappedSize = number, readableRawSize = number, flags = text, hasBssTail = flag
                } } },
                imports = new { type = "array", items = new { type = "object", properties = new
                {
                    dll = text, bound = flag, symbols = new { type = "array", items = new { type = "object", properties = new
                    {
                        name = optionalText, ordinal = new { type = new[] { "integer", "null" } }, symbol = text,
                        iatRva = new { type = new[] { "integer", "null" } }
                    } } }
                } } }, importsTruncated = flag,
                exports = new { type = "array", items = new { type = "object", properties = new
                { name = optionalText, ordinal = number, rva = text, forwarded = flag } } }, exportsTruncated = flag,
                sectionName = text, flags = text, rva = text, requestedCount = number, instructionCount = number,
                instructions = new { type = "array", items = new { type = "object", properties = new
                { rva = text, length = number, bytes = text, mnemonic = text, text, invalid = flag, branchTargetRva = optionalText, annotation = optionalText } } },
                nextRva = optionalText, endOfSection = flag, requestedLength = number, returnedLength = number,
                rawBytesRead = number, zeroFilledBytes = number, truncated = flag, hex = text, asciiPreview = text,
                structHint = new { type = new[] { "object", "null" } }
            };
        }
        else if (command is "db query" or "capabilities")
        {
            data["type"] = new[] { "object", "null" };
            data["properties"] = command == "db query"
                ? new
                {
                    filters = new { type = "object" },
                    formats = new { type = "array" },
                    localEngines = new { type = "array" },
                    classification = new { type = "array" },
                    stats = new { type = new[] { "object", "null" } }
                }
                : new
                {
                    version = new { type = "string" },
                    counts = new { type = "object" },
                    formatMatrix = new { type = "object" },
                    mcp = new { type = "object" }
                };
        }
        else if (command == "local-engine verify-oracle")
        {
            var text = new { type = "string" };
            var optionalText = new { type = new[] { "string", "null" } };
            var number = new { type = "integer", minimum = 0 };
            var optionalNumber = new { type = new[] { "integer", "null" }, minimum = 0 };
            var flag = new { type = "boolean" };
            data["type"] = new[] { "object", "null" };
            data["required"] = new[] { "verified", "schemaValid", "specVersion", "realSliceCaseCount", "cases" };
            data["properties"] = new
            {
                verified = flag, schemaValid = flag, specVersion = number, specDigest = optionalText,
                sourcePackageSha256Prefix = optionalText, realSliceCaseCount = number,
                specError = new { type = new[] { "object", "null" }, properties = new { field = text, message = text } },
                sourceError = optionalText,
                stageCoverage = new { type = "object", properties = new { directory = flag, payload = flag } },
                cases = new { type = "array", items = new { type = "object", properties = new
                {
                    index = number, stage = text, inputSource = text, inputLength = number, inputSha256 = text,
                    actualLength = optionalNumber, actualSha256 = optionalText, matched = flag,
                    firstMismatchOffset = optionalNumber, expectedByteHex = optionalText, actualByteHex = optionalText,
                    actualHeadHex = optionalText, expectedHeadHex = optionalText,
                    relativePosition = optionalNumber, error = optionalText
                } } }
            };
        }
        else if (command is "extract" or "diagnose" or "scan" or "decode")
        {
            data["type"] = new[] { "object", "null" };
            data["properties"] = command switch
            {
                "extract" => new { outcome = new { @enum = new[] { "completed", "partial", "no-result" } },
                    action = new { type = "string" }, execution = new { type = "object" },
                    extractionGaps = new { type = "array" }, extractionGapCount = new { type = "integer" },
                    registrationStatus = new { type = "object" }, sourceRoutes = new { type = "array" }, completion = new { type = "object" } },
                "diagnose" => new { sourceRoutes = new { type = "array" }, recommendedActions = new { type = "array" },
                    extractionGaps = new { type = "array" }, extractionGapsTruncated = new { type = "boolean" },
                    scriptRecovery = new { type = "object" }, speakerCandidates = new { type = new[] { "object", "null" } },
                    completion = new { type = "object" }, toolHints = new { type = "array" } },
                "scan" => new { entrances = new { type = "array" }, sourceRoutes = new { type = "array" } },
                _ => new { outputs = new { type = "array" }, reasonCode = new { type = "string" } }
            };
        }
        return new { type = "object", required = new[] { "schemaVersion", "command", "ok", "exitCode", "data", "warnings", "error" },
            properties = new {
                schemaVersion = new { type = "integer" }, command = new { type = "string", @const = command },
                ok = new { type = "boolean", description = "Call succeeded. Also inspect exitCode and the operation-specific outcome." },
                warningCount = new { type = "integer" }, omittedWarnings = new { type = "integer" }, partial = new { type = "boolean" },
                issueSummary = new { type = "array", items = new { type = "object" } },
                receiptChain = new { type = "object", description = "Optional local file digest comparison. Execution remains self-reported." },
                guide = new { type = "string", description = "Optional allowlisted BlueBox MCP resource URI for on-demand workflow or failure attribution guidance." },
                exitCode = new { type = "integer" }, data, warnings = new { type = "array", items = new { type = "string" } },
                error = new { type = new[] { "object", "null" } }, appVersion = new { type = "string" }
            } };
    }

    private static object VoiceAlignmentSchema(Tool tool)
    {
        var options = new JsonSerializerOptions(DataJson.LineOptions)
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
            RespectRequiredConstructorParameters = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };
        var rule = options.GetJsonSchemaAsNode(typeof(VoiceAlignmentRule),
            new JsonSchemaExporterOptions { TreatNullObliviousAsNonNullable = true });
        var fields = rule["properties"]!;
        fields["strategy"]!["enum"] = new JsonArray("script-regex", "mappings");
        fields["pattern"]!["minLength"] = 1;
        fields["pattern"]!["maxLength"] = 512;
        fields["windowLines"]!["minimum"] = 0;
        fields["windowLines"]!["maximum"] = 20;
        fields["entries"]!["minItems"] = 1;
        fields["entries"]!["maxItems"] = 100_000;
        var properties = tool.Fields.ToDictionary(field => field.Name, field => (object)field.Schema());
        properties["rule"] = rule;
        ((Dictionary<string, object>)properties["dryRun"])["default"] = true;
        ((Dictionary<string, object>)properties["sampleLimit"])["default"] = AgentCommands.DefaultVoiceAlignmentSamples;
        return new { type = "object", properties, required = new[] { "project", "mode" }, additionalProperties = false };
    }

    internal static CommandLine Bind(string name, JsonElement arguments, out string? pairingCode)
    {
        pairingCode = null; // Never add the pairing secret to CLI arguments or invocation records.
        string command = AgentMcpCatalog.Commands.FirstOrDefault(command => AgentMcpCatalog.ToolName(command) == name)
            ?? throw McpError.Parameters("Unknown BlueBox tool.");
        if (command == "local-engine propose") return LocalEngineCli.BindMcpProposal(command, arguments);
        if (command == "local-engine preflight") return LocalEngineCli.BindMcpPreflight(command, arguments);
        if (command == "local-engine dry-run") return LocalEngineCli.BindMcpDryRun(command, arguments);
        if (command == "local-engine verify-oracle") return LocalEngineCli.BindMcpVerifyOracle(command, arguments);
        if (command is "issue-proposal prepare" or "issue-proposal submit" or "issue-proposal revise") return IssueProposalCli.Bind(command, arguments);
        if (command == "tool-library manage") return ToolLibraryCli.Bind(command, arguments);
        var tool = Definitions[command];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? input = null;
        JsonElement voiceRule = default;
        JsonElement emuRequest = default;
        if (arguments.ValueKind != JsonValueKind.Undefined)
        {
            if (arguments.ValueKind != JsonValueKind.Object) throw McpError.Parameters("arguments must be an object.");
            foreach (var property in arguments.EnumerateObject())
            {
                var field = tool.Fields.FirstOrDefault(field => field.Name == property.Name);
                if (field == null || !seen.Add(field.Name))
                    throw McpError.Parameters(command == "co request" ? "Unknown or duplicate pairing argument." :
                        command == "pe" ? "Unknown or duplicate PE argument." : "Unknown or duplicate tool argument: " + property.Name);
                if (field.Name == "pairingCode")
                {
                    if (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() is not { Length: 32 } code ||
                        !code.All(char.IsAsciiHexDigit))
                        throw McpError.Parameters("pairingCode 格式不正确。请填写桌面端共解任务卡上显示的 32 位十六进制一次性配对码。");
                    pairingCode = code;
                    continue;
                }
                if (command == "voice-align" && field.Name == "rule")
                {
                    if (property.Value.ValueKind != JsonValueKind.Object) throw McpError.Parameters("rule must be an object.");
                    voiceRule = property.Value.Clone();
                    continue;
                }
                if (command == "co invoke" && field.Name == "candidateNames")
                {
                    if (property.Value.ValueKind != JsonValueKind.Array || property.Value.GetArrayLength() is < 1 or > 16 ||
                        property.Value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String ||
                            item.GetString() is not { Length: >= 1 and <= 255 }))
                        throw McpError.Parameters("Invalid candidateNames list.");
                    values.Add("--candidate-names", property.Value.GetRawText());
                    continue;
                }
                if (command == "co invoke" && field.Name == "emuRequest")
                {
                    if (property.Value.ValueKind != JsonValueKind.Object || HasEmuNull(property.Value))
                        throw McpError.Parameters("emuRequest must be a non-null object with no null fields.");
                    emuRequest = property.Value.Clone();
                    continue;
                }
                string? value = field.Read(property.Value);
                if (command.StartsWith("co ", StringComparison.Ordinal) && field.Pattern != null &&
                    (value == null || value.Length > 64 || value.EndsWith('\n') ||
                     !System.Text.RegularExpressions.Regex.IsMatch(value, field.Pattern)))
                    throw McpError.Parameters($"Invalid co-extraction argument: {field.Name}.");
                if (command == "co invoke" && field.Name is "useHxNames" or "exportLayers")
                    values.Add("--" + JsonNamingPolicy.KebabCaseLower.ConvertName(field.Name), value ?? "false");
                else if (command == "voice-align" && field.Name == "dryRun")
                {
                    if (value == null) values.Add("--apply", null);
                }
                else if (command == "tool-library search" && field.Name is "hasProject" or "hasDialogue" or "hasReference" or "hasPatch")
                    values.Add("--" + JsonNamingPolicy.KebabCaseLower.ConvertName(field.Name), value ?? "false");
                else if (field.Name == tool.Input) input = value;
                else if (value != null)
                {
                    string key = "--" + JsonNamingPolicy.KebabCaseLower.ConvertName(field.Name);
                    values.Add(key, field.Type == "boolean" ? null : value);
                }
            }
        }
        foreach (var field in tool.Fields)
            if (field.Required && !seen.Contains(field.Name)) throw McpError.Parameters("Missing tool argument: " + field.Name);
        if (command == "tool-library search" && !ToolLibraryCli.SearchFields.Any(seen.Contains))
            throw McpError.Parameters("工具搜索至少需要一项查询条件。浏览请使用 bluebox_tool_list。");
        if (command == "co invoke")
        {
            var invocation = new CommandLine(command, null, values, emuRequest: emuRequest);
            CoTaskCommand request;
            try { request = invocation.ToCoTask(); }
            catch (JsonException) { throw McpError.Parameters("Invalid emuRequest structure."); }
            if (!request.ValidExtractionOptions() || request.ToolId == HxTool && request.Limit != null ||
                request.ToolId is not (HxAudit or HxPipeline or TraceTool or EmuTool) &&
                request.Scope is not ("edition" or "single" or "staged" or "catalog") && request.PackageId == null)
                throw McpError.Parameters("Invalid scope, limit, selector, staged path or emuRequest for this action.");
            if (!CoTaskWire.FitsRequest(new CoRequest(Environment.ProcessId, new string('0', 32), request)))
                throw McpError.Parameters("invalid-request: serialized request envelope exceeds 4096 bytes.");
            return invocation;
        }
        if (command == "extract")
        {
            try { CommandLine.ValidateExtractionPolicy(values); }
            catch (ArgumentException error) { throw McpError.Parameters(error.Message); }
        }
        if (command == "voice-align")
        {
            try { CommandLine.ValidateVoiceAlignment(values, voiceRule.ValueKind == JsonValueKind.Object); }
            catch (ArgumentException error) { throw McpError.Parameters(error.Message); }
        }
        if (command == "probe")
        {
            // An explicitly supplied false flag is still a field for mode validation.
            // Do not send it to the CLI executor as an enabled flag.
            var supplied = new Dictionary<string, string?>(values);
            if (seen.Contains("structHint")) supplied.TryAdd("--struct-hint", null);
            string McpName(string key) => tool.Fields.Single(field =>
                "--" + JsonNamingPolicy.KebabCaseLower.ConvertName(field.Name) == key).Name;
            try { CommandLine.ValidateProbe(supplied, McpName); }
            catch (ArgumentException error) { throw McpError.Parameters(error.Message); }
        }
        if (command == "pe")
        {
            var supplied = new Dictionary<string, string?>(values);
            if (seen.Contains("structHint")) supplied.TryAdd("--struct-hint", null);
            try { CommandLine.ValidatePe(supplied, input!); }
            catch (ArgumentException error) { throw McpError.Parameters(error.Message); }
        }
        if (command != "workspace" && values.ContainsKey("--settings-path") && !values.ContainsKey("--register"))
            throw McpError.Parameters("settingsPath requires register: true.");
        return new CommandLine(command, input, values, voiceRule: voiceRule);
    }

    internal static async Task<object> CallAsync(AgentCommands service, CommandLine command, CancellationToken token,
        IProgress<WorkProgress>? progress, CoTaskClient? client, string? pairingCode)
    {
        Program.Envelope envelope;
        InvocationRecord? record = null;
        try
        {
            record = InvocationRecord.Begin("mcp", command);
            var result = await Program.Execute(service, command, report: null, progress, token,
                coClient: client, pairingCode: pairingCode);
            envelope = Program.ResultEnvelope(command.Name, result, command.Has("--summary"));
        }
        catch (ArgumentException error) when (command.Name == "local-engine verify-oracle")
        {
            envelope = Program.Failure(command.Name, error);
            if (record != null)
            {
                envelope = record.Attach(envelope);
                record.Finish(envelope, JsonSerializer.SerializeToUtf8Bytes(envelope, DataJson.LineOptions));
            }
            throw McpError.Parameters(error.Message);
        }
        catch (Exception error)
        {
            envelope = Program.Failure(command.Name, error);
        }
        if (record != null) envelope = record.Attach(envelope);
        if (record != null && record.Finish(envelope, JsonSerializer.SerializeToUtf8Bytes(envelope, DataJson.LineOptions)) is {} warning)
            envelope = envelope with { Warnings = [.. envelope.Warnings, warning] };
        token.ThrowIfCancellationRequested();
        string text = JsonSerializer.Serialize(envelope, DataJson.LineOptions);
        return new { content = new[] { new { type = "text", text } }, structuredContent = envelope, isError = !envelope.Ok };
    }
}

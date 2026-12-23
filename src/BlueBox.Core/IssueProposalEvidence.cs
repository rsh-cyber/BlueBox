using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

// Only project known fields. Raw warnings, entry names, header bytes and configuration never enter evidence.
internal static partial class IssueProposalEvidence
{
    private const int MaxFacts = 64;
    private const int MaxExtensionGroups = 3;
    private static readonly Regex Identifier = new(@"\A[a-zA-Z0-9][a-zA-Z0-9._+-]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> Containers = new(
        (".xp3 .fpk .pak .arc .dat .exe .bin .pck .rpa .wolf .rgssad .rgss2a .rgss3a .asar .vfs .pac .pack .pfs .gpk " +
         ".afa .ald .war .ypf .zip .7z .rar .iso .cab .cpk .unity3d .bundle .assets .lib .nsa .sar .int .bsa .grp " +
         ".paz .mbl .szs .hed .dxa .pfa .npa").Split(' '), StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Resources = new(
        (".png .jpg .jpeg .webp .bmp .gif .tlg .psb .pbd .dds .tga .ogg .wav .opus .mp3 .flac .m4a .wma .mid " +
         ".mp4 .mpg .mpeg .wmv .avi .webm .ogv .mkv .m4v .ks .tjs .txt .csv .json .xml .scn .s .scr .mes .rpy " +
         ".rpyc .lua .bin .dat").Split(' '), StringComparer.OrdinalIgnoreCase);

    internal static bool RequiresExtendedFacts(string name) =>
        name.StartsWith("resources.", StringComparison.Ordinal) || name.StartsWith("container", StringComparison.Ordinal) ||
        name.StartsWith("protected", StringComparison.Ordinal) ||
        name[(name.LastIndexOf('.') + 1)..] is "looksLikeText" or "hasWarning" or "sampled" or "verified" or "verifiedContent";

    internal static bool Supported(string? command) => command is "extract" or "scan" or "diagnose" or
        "workspace" or "project register" or "voice-align" or "local-engine propose" or "decode";

    // Only imported local-engine propose reports can contain these diagnostics.
    // The desktop observes scans and projects, never a proposal's original input.
    internal static readonly IReadOnlyDictionary<string, string[]> PreflightFacts =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["submissionPreflight.stage"] = ["payload", "serialization", "validation"],
            ["submissionPreflight.rule"] = ["size-limit", "signature-content", "single-token", "private-value", "text-safety", "hex-format", "schema"],
            ["submissionPreflight.field"] = ["magicHex", "companionHints", "name", "engineId", "lineageId", "extensions",
                "algorithmNotes", "summary", "readerRoute", "declarativeSpec", "readerRoute.payloadXorHex",
                "declarativeSpec.payloadXorHex", "declarativeSpec.directoryXorHex",
                "declarativeSpec.specVersion", "declarativeSpec.directoryTransforms", "declarativeSpec.directoryResetPerEntry",
                "declarativeSpec.payloadTransforms", "declarativeSpec.compressionParameters",
                "magicAnchor", "magicOffset",
                "executionKind", "recipe", "envelope"]
        };

    internal static bool IsFact(IssueFact fact, IssueEvidence evidence, bool historical)
    {
        if (!Regex.IsMatch(fact.Name, @"\A[A-Za-z][A-Za-z0-9.]{0,71}\z", RegexOptions.CultureInvariant) ||
            !Regex.IsMatch(fact.Value, @"\A[A-Za-z0-9._+-]{1,64}\z", RegexOptions.CultureInvariant)) return false;
        if (historical) return true;
        if (fact.Name.StartsWith("submissionPreflight.", StringComparison.Ordinal))
            return evidence.Command == "local-engine propose" && evidence.Origin == "imported" &&
                PreflightFacts.TryGetValue(fact.Name, out var allowed) && allowed.Contains(fact.Value);
        string key = fact.Name[(fact.Name.LastIndexOf('.') + 1)..];
        if (fact.Name == "decode.format" || key is not ("format" or "reader" or "readerId" or "engine" or "engineId")) return true;
        if (fact.Name.StartsWith("entry", StringComparison.Ordinal) &&
            evidence.Facts.Any(f => f?.Name == fact.Name[..^key.Length] + "role" && f.Value == "extractor"))
            return key == "format" ? TelemetrySanitizer.IsIssueVersion(fact.Value) :
                key == "reader" && fact.Value is "extract" or "diagnostic-attempt" or "ingest";
        return AgentFormatDb.FeedbackIdentifier(fact.Value) != null;
    }

    private static JsonElement Field(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var property) ? property : default;

    private static string? Text(JsonElement parent, string name) =>
        Field(parent, name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;

    private static long? Count(JsonElement element) =>
        element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out long n) && n >= 0 ? n : null;

    private static ArchiveDiagnostic[] ArchiveSteps(JsonElement row)
    {
        var recorded = Field(row, "diagnostics");
        var steps = recorded.ValueKind == JsonValueKind.Array
            ? recorded.EnumerateArray().Take(ArchiveDiagnostic.Limit).Select(ArchiveDiagnostic.FromJson).OfType<ArchiveDiagnostic>().ToArray() : null;
        static Dictionary<string, int> Counts(JsonElement value)
        {
            var result = new Dictionary<string, int>(StringComparer.Ordinal);
            if (value.ValueKind == JsonValueKind.Object)
                foreach (var field in value.EnumerateObject())
                    if (Count(field.Value) is > 0 and <= int.MaxValue) result[field.Name] = field.Value.GetInt32();
            return result;
        }
        var extensions = Counts(Field(Field(row, "rejectedSample"), "byExtension"));
        var profile = Field(row, "xp3Protection");
        return ArchiveDiagnostic.Describe(steps, Field(row, "attempted").ValueKind == JsonValueKind.True,
            Field(row, "directoryReadable").ValueKind == JsonValueKind.True, Count(Field(row, "exported")) ?? -1,
            Count(Field(row, "unexported")) ?? 0, Count(Field(row, "existingNotVerified")) ?? 0,
            Count(Field(row, "rejectedEntries")) ?? 0, extensions, Text(profile, "status"), Count(Field(profile,"protectedEntries")) ?? 0, Counts(Field(profile,"unverifiedByExtension")));
    }

    // Browse categories can be customized. Only count recognized categories that were actually present.
    private static void CaptureResources(JsonElement data, Action<string, string> add)
    {
        var classification = Field(data, "classification");
        var categories = Field(classification, "categories");
        if (categories.ValueKind != JsonValueKind.Object) categories = Field(data, "categories");
        if (Count(Field(classification, "pendingAssets")) is long pending)
            add("resources.pendingClassification", pending.ToString(CultureInfo.InvariantCulture));
        if (categories.ValueKind != JsonValueKind.Object) return;
        var totals = new SortedDictionary<string, long>(StringComparer.Ordinal);
        foreach (var category in categories.EnumerateObject())
        {
            string? key = category.Name switch
            {
                "CG" or "CG候选" or "立绘" or "立绘候选" or "背景" or "背景候选" or "图像部件" or "场景图像" or
                "界面" or "头像与表情" or "蒙版" or "蒙版候选" or "图像" or "其他图像" or "演出图像" or "前景层候选" or
                "背景层候选" or "CG 缩略图" or "SD" or "SD图像" or "多用途图像" or "分层图像" or "立绘合成" or
                "本机覆盖图像" or "备份版图像" or "图像用途待验证" => "images",
                "语音" or "角色语音" => "voice",
                "系统语音" or "音乐" or "音效" or "其他音频" => "otherAudio",
                "视频" => "video",
                "剧情脚本" or "补丁脚本" or "界面脚本" or "其他版本脚本" or "测试脚本" or "补丁剧本" or "脚本" => "scripts",
                "待解码资源" => "pendingDecode",
                _ => null
            };
            if (key != null && Count(category.Value) is long count && count <= int.MaxValue)
                totals[key] = totals.GetValueOrDefault(key) + count;
        }
        foreach (var pair in totals) add("resources." + pair.Key, pair.Value.ToString(CultureInfo.InvariantCulture));
    }

    private sealed record Gap(string Extension, long Unexported, long? Packages = null, long? Unreadable = null);

    // The extension sets bound memory even for imported reports containing many duplicate or custom suffixes.
    private static Gap[] FindGaps(JsonElement packages, bool members)
    {
        var gaps = new Dictionary<string, Gap>(StringComparer.OrdinalIgnoreCase);
        if (members && Field(packages, "protectedUnverifiedByExtension") is { ValueKind: JsonValueKind.Object } entries)
        {
            foreach (var entry in entries.EnumerateObject())
                if (Resources.Contains(entry.Name) && Count(entry.Value) is long count && count > 0)
                    gaps.TryAdd(entry.Name, new(entry.Name.ToLowerInvariant(), count));
        }
        if (!members && Field(packages, "byContainerExtension") is { ValueKind: JsonValueKind.Array } containers)
        {
            foreach (var row in containers.EnumerateArray())
            {
                if (Text(row, "extension") is not { } extension || !Containers.Contains(extension) ||
                    Count(Field(row, "packageCount")) is not long count || count == 0 ||
                    Count(Field(row, "unexportedEntries")) is not long unexported ||
                    Count(Field(row, "unreadablePackages")) is not long unreadable || unreadable > count ||
                    (unexported == 0 && unreadable == 0)) continue;
                gaps.TryAdd(extension, new(extension.ToLowerInvariant(), unexported, count, unreadable));
            }
        }
        return gaps.Values.OrderByDescending(gap => gap.Unexported).ThenByDescending(gap => gap.Unreadable)
            .ThenBy(gap => gap.Extension, StringComparer.Ordinal).ToArray();
    }

    internal static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal static IssueEvidence Project(JsonElement report, bool observed, string? targetPackage = null)
    {
        var schema = Field(report, "schemaVersion");
        if (schema.ValueKind != JsonValueKind.Undefined &&
            (schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var number) || number != 1))
            throw new InvalidDataException("报告 schemaVersion 不受支持。");
        var command = Text(report, "command");
        if (command == null || !Supported(command))
            throw new InvalidDataException("请提供 scan、extract、diagnose、decode、workspace、project register、voice-align 或 local-engine propose 的 JSON 结果。");
        var target = ChooseTarget(report, targetPackage);
        var data = Field(report, "data");
        var error = Field(report, "error");
        if (data.ValueKind != JsonValueKind.Object && error.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("报告缺少有效的 data 或 error 对象。");
        string? appVersion = Text(report, "appVersion") ?? Text(data, "appVersion");
        if (appVersion == null && observed) appVersion = AppUpdateService.CurrentVersion;
        if (appVersion != null && !TelemetrySanitizer.IsIssueVersion(appVersion)) appVersion = null;

        var facts = new List<IssueFact>();
        var missing = new List<string>();
        if (appVersion == null) missing.Add("appVersion");
        void MarkTruncated()
        {
            if (!missing.Contains("additionalFacts")) missing.Add("additionalFacts");
        }
        bool Full()
        {
            if (facts.Count < MaxFacts) return false;
            MarkTruncated();
            return true;
        }
        void Add(string name, string value)
        {
            if (TelemetrySanitizer.IsPrivateIssueText(value)) return;
            if (Full()) return;
            facts.Add(new("E" + (facts.Count + 1).ToString(CultureInfo.InvariantCulture), name, value));
        }
        void Capture(JsonElement parent, string prefix, params string[] keys)
        {
            foreach (var key in keys)
            {
                var element = Field(parent, key);
                if (key is "format" or "reader" or "readerId" or "engine" or "engineId")
                {
                    if (AgentFormatDb.FeedbackIdentifier(Text(parent, key)) is { } known && Identifier.IsMatch(known))
                        Add(prefix + key, known);
                }
                else if (element.ValueKind == JsonValueKind.Null && (key is "assets" or "lines"))
                    Add(prefix + key, "null");
                else if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var value))
                    Add(prefix + key, value.ToString(CultureInfo.InvariantCulture));
                else if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    Add(prefix + key, element.GetBoolean() ? "true" : "false");
                else if (element.ValueKind == JsonValueKind.String &&
                    key is "type" or "code" or "outcome" or "reasonCode" or "stage" or
                        "preflightCode" or "mode" or "state" or "role" or
                        "sourceRole" or "diagnosticCode" or "availability" or "status" &&
                    element.GetString() is { } token &&
                    Identifier.IsMatch(token) && !TelemetrySanitizer.IsPrivateIssueText(token))
                    Add(prefix + key, token);
            }
        }

        if (command == "decode")
        {
            // A decode result may contain paths, masks, nested media details or raw messages.
            // Derive compact typed facts in isolation. Never fall through to archive projection.
            if (Count(Field(report, "exitCode")) is long exit) Add("exitCode", exit.ToString(CultureInfo.InvariantCulture));
            if (Field(report, "ok").ValueKind is JsonValueKind.True or JsonValueKind.False) Capture(report, "", "ok");
            if (Text(error, "type") is "InvalidDataException" or "EndOfStreamException" or "ArgumentException" or
                "IOException" or "UnauthorizedAccessException" or "FileNotFoundException" or "OperationCanceledException")
                Capture(error, "error.", "type");
            if (Text(data, "reasonCode") is "format-mismatch" or "input-truncated" or "decoder-rejected")
                Capture(data, "", "reasonCode");
            if (Text(data, "format") is { } format &&
                (format is "legacy" or "auto" || AgentDecoder.MediaFormats.Contains(format) || LegacyCompression.StreamCodecs.Contains(format)))
                Add("decode.format", format);
            if (Count(Field(data, "inputBytes")) is long bytes) Add("decode.inputBytes", bytes.ToString(CultureInfo.InvariantCulture));
            if (Field(data, "framed").ValueKind is JsonValueKind.True or JsonValueKind.False) Capture(data, "decode.", "framed");
            if (Field(data, "outputs") is { ValueKind: JsonValueKind.Array } outputs)
                Add("decode.outputCount", outputs.GetArrayLength().ToString(CultureInfo.InvariantCulture));
            if (facts.Count == 0) throw new InvalidDataException("没有可核对的解码事实。");
            string decodeOrigin = observed ? "observed" : "imported";
            string identityJson = JsonSerializer.Serialize(new { command, appVersion, origin = decodeOrigin, facts }, DataJson.LineOptions);
            return new(1, Hash(identityJson), command, appVersion, decodeOrigin, facts.ToArray(), missing.ToArray());
        }
        var sources = new StringBuilder(Text(data, "source") ?? Text(data, "selectedFolder") ?? Text(data, "project"));
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        var packages = Field(data, "packages");
        if (target != null)
        {
            // A dense summary or an unrelated package must never consume the requested row's budget.
            var rows = target.Group == "source" ? Field(packages, "coverage") : Field(data, "packageCoverage");
            CaptureRows(rows, target.Group, -1);
        }
        Capture(report, "", "exitCode", "ok");
        Capture(error, "error.", "type", "code");
        Capture(data, "", "outcome", "reasonCode", "diagnosticOnly", "stage", "engineId", "engine", "readerId",
            "assets", "lines", "filesVisited", "accessFailures", "skippedDirectories", "truncated", "probeLimited", "depthLimited", "projectCount",
            "registered", "alreadyRegistered", "preflightCode", "mode");
        Capture(Field(data, "registration"), "registration.", "registered", "alreadyRegistered");
        if (!observed && command == "local-engine propose")
        {
            var preflight = Field(data, "submissionPreflight");
            foreach (var (name, allowed) in PreflightFacts)
                if (Text(preflight, name["submissionPreflight.".Length..]) is { } value && allowed.Contains(value))
                    Add(name, value);
        }
        Capture(packages, "packages.", "totalPackages", "mainPackages", "unreadablePackages", "unexportedEntries",
            "rejectedEntries", "partialDirectories", "exportedContent", "directoryEntries");
        void Coverage(JsonElement parent, string prefix) =>
            Capture(Field(parent, "coverageSummary"), prefix + "coverage.", "state", "primary", "auxiliary", "unknown",
                "temporary", "primaryGaps", "recognizedArchives", "unreadablePrimary", "zeroExports");
        Coverage(data, "");
        var warnings = Field(report, "warnings");
        if (warnings.ValueKind == JsonValueKind.Array) Add("warningCount", warnings.GetArrayLength().ToString(CultureInfo.InvariantCulture));
        CaptureResources(data, Add);

        var containers = FindGaps(packages, members: false);
        var members = FindGaps(packages, members: true);
        if (containers.Length > MaxExtensionGroups || members.Length > MaxExtensionGroups) MarkTruncated();
        void AddGap(Gap[] gaps, int index)
        {
            if (index >= gaps.Length) return;
            var gap = gaps[index];
            bool container = gap.Packages.HasValue;
            int size = container ? 4 : 2;
            if (facts.Count + size > MaxFacts) { MarkTruncated(); return; }
            string prefix = (container ? "container" : "protected") + (index + 1).ToString(CultureInfo.InvariantCulture) + ".";
            Add(prefix + "extension", gap.Extension);
            if (gap.Packages is long count && gap.Unreadable is long unreadable)
            {
                Add(prefix + "packageCount", count.ToString(CultureInfo.InvariantCulture));
                Add(prefix + "unreadablePackages", unreadable.ToString(CultureInfo.InvariantCulture));
            }
            Add(prefix + (container ? "unexportedEntries" : "unverified"), gap.Unexported.ToString(CultureInfo.InvariantCulture));
        }
        // Reserve the largest gap in each scope, then give priority to anomalous individual packages.
        AddGap(containers, 0);
        AddGap(members, 0);

        int Priority(JsonElement row)
        {
            if (command is "extract" or "diagnose" && (Count(Field(row, "rejectedEntries")) > 0 ||
                Field(row, "diagnostics").ValueKind == JsonValueKind.Array || Text(row, "diagnosticCode") == "zero-export" ||
                Text(Field(row, "xp3Protection"), "status") == "profile-unverified")) return 3;
            if (Text(row, "diagnosticCode") != null || Text(Field(row, "xp3Protection"), "status") == "profile-unverified" ||
                Field(row, "duplicateOf").ValueKind == JsonValueKind.Number) return 2;
            if (Text(row, "sourceRole") == "unknown" || Field(row, "directoryReadable").ValueKind == JsonValueKind.False ||
                (Field(row, "attempted").ValueKind is JsonValueKind.True ||
                 command != "scan" && Field(row, "attempted").ValueKind != JsonValueKind.False) &&
                 Count(Field(row, "unexported")) > 0 ||
                Text(row, "availability") is not (null or "ready")) return 1;
            return 0;
        }

        // The deployed receiver supports typed entry rows. Keep a link to their source and keep each set of facts atomic.
        void CaptureSteps(JsonElement row, string owner, int ownerIndex)
        {
            if (command is not ("extract" or "diagnose") || owner is not ("source" or "package")) return;
            foreach (var detail in ArchiveSteps(row))
            {
                if (detail.Stage == "summary") { MarkTruncated(); continue; }
                int required = 5 + (detail.Extension == null ? 0 : 1) + (detail.RetainedOriginals.HasValue ? 4 : 0);
                if (facts.Count + required > MaxFacts) { MarkTruncated(); return; }
                int id = positions.GetValueOrDefault("entry") + 1;
                positions["entry"] = id;
                string prefix = $"entry{id}.";
                Add(prefix + "role", owner + "-failure");
                Add(prefix + "index", ownerIndex.ToString(CultureInfo.InvariantCulture));
                Add(prefix + "diagnosticCode", detail.Stage);
                Add(prefix + "reasonCode", detail.Reason);
                if (detail.Stage == "archive-read") Add(prefix + "attempted", "true");
                else Add(prefix + (detail.Stage switch { "xp3-profile" => "xp3.protectedEntries", "entry-output" => "unexported",
                    _ => "rejectedEntries" }), detail.Count.ToString(CultureInfo.InvariantCulture));
                if (detail.Extension != null) Add(prefix + "extension", detail.Extension);
                if (detail.RetainedOriginals is long originals && detail.DerivedOutputs is long outputs)
                {
                    Add(prefix + "exported", originals.ToString(CultureInfo.InvariantCulture));
                    positions["entry"] = id + 1;
                    string child = $"entry{id + 1}.";
                    Add(child + "role", "derived-output");
                    Add(child + "index", id.ToString(CultureInfo.InvariantCulture));
                    Add(child + "exported", outputs.ToString(CultureInfo.InvariantCulture));
                }
            }
        }

        void CaptureRows(JsonElement rows, string group, int rank)
        {
            if (rows.ValueKind != JsonValueKind.Array) return;
            foreach (var row in rows.EnumerateArray())
            {
                bool selected = target != null && row.Equals(target.Row);
                if (row.ValueKind != JsonValueKind.Object || (selected ? -1 : Priority(row)) != rank) continue;
                if (Full()) return;
                int before = facts.Count;
                int position = positions.GetValueOrDefault(group) + 1;
                var prefix = group + position.ToString(CultureInfo.InvariantCulture) + ".";
                string? source = Text(row, "source");
                sources.Append('\n').Append(source ?? Text(row, "root"));
                if (source != null && Path.GetExtension(source) is { Length: >= 2 and <= 12 } extension &&
                    (Containers.Contains(extension) || Resources.Contains(extension)))
                    Add(prefix + "extension", extension.ToLowerInvariant());
                Capture(row, prefix, "format", "engineId", "reader", "role", "sourceRole", "diagnosticCode", "reasonCode", "directoryReadable",
                    "directoryEntries", "rejectedEntries");
                if (Text(row, "reader") == null && AgentFormatDb.FeedbackIdentifier(Text(row, "readerKey")) is { } reader &&
                    Identifier.IsMatch(reader)) Add(prefix + "reader", reader);
                if (Field(row, "attempted").ValueKind != JsonValueKind.False)
                    Capture(row, prefix, "exported", "exportedContent", "unexported");
                if (Text(row, "warning") is string warning) Add(prefix + "hasWarning", string.IsNullOrWhiteSpace(warning) ? "false" : "true");
                var protection = Field(row, "xp3Protection");
                if (Text(protection, "status") is string profile && ArchiveDiagnostic.KnownProfile(profile))
                    Add(prefix + "xp3.status", profile);
                Capture(protection, prefix + "xp3.", "protectedEntries", "matchingSamples", "voteSamples");
                Capture(row, prefix, "attempted", "existingNotVerified", "fileSize");
                if (selected) CaptureTarget(target!, data, targetPackage != null, positions, Add);
                if ((selected || target == null) && Field(row, "attempted").ValueKind != JsonValueKind.False)
                    CaptureSteps(row, group, position);
                if (Count(Field(row, "sampled")) > 0)
                    foreach (string key in new[] { "sampled", "verified", "verifiedContent" })
                        if (Count(Field(row, key)) is long count) Add(prefix + key, count.ToString(CultureInfo.InvariantCulture));
                if (Field(row, "looksLikeText") is { ValueKind: JsonValueKind.True or JsonValueKind.False } text)
                    Add(prefix + "looksLikeText", text.GetBoolean() ? "true" : "false");
                Capture(row, prefix, "isPe", "existsOnDisk", "availability", "canStart", "index", "duplicateOf");
                Coverage(row, prefix);
                if (facts.Count > before) positions[group] = position;
            }
        }
        for (int rank = 3; rank >= 0; rank--)
        {
            if (rank == 0)
            {
                for (int index = 1; index < MaxExtensionGroups; index++)
                {
                    AddGap(containers, index);
                    AddGap(members, index);
                }
            }
            CaptureRows(Field(packages, "coverage"), "source", rank);
            CaptureRows(Field(data, "packageCoverage"), "package", rank);
            CaptureRows(Field(data, "entrances"), "entry", rank);
            CaptureRows(Field(data, "projects"), "project", rank);
            if (command == "scan" && Field(data, "candidates") is { ValueKind: JsonValueKind.Array } candidates)
            {
                int index = 0;
                foreach (var candidate in candidates.EnumerateArray())
                {
                    if (Full()) break;
                    CaptureRows(Field(candidate, "packageCoverage"), "candidate" + (++index).ToString(CultureInfo.InvariantCulture) + ".source", rank);
                }
            }
        }
        if (facts.Count == 0) throw new InvalidDataException("报告中没有可引用的诊断事实。");
        if (command == "extract" && !facts.Any(f => f.Name == "assets"))
            missing.Add("assets");
        if (command is "scan" or "extract" or "diagnose" && !facts.Any(f => f.Name == "reasonCode"))
            missing.Add("reasonCode");
        string origin = observed ? "observed" : "imported";
        var identity = new { command, appVersion, origin, facts, source = Hash(sources.ToString()) };
        // Same top three groups can represent complete and truncated reports. Preserve existing complete IDs.
        string key = JsonSerializer.Serialize(identity, DataJson.LineOptions);
        if (missing.Contains("additionalFacts")) key += "\nadditionalFacts";
        return new(1, Hash(key), command, appVersion, origin,
            facts.ToArray(), missing.ToArray());
    }
}

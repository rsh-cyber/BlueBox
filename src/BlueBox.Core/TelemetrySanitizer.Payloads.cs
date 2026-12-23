using System.Text.Json;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

public static partial class TelemetrySanitizer
{
    private const int MaxGameTitleLength = 120;
    private static readonly Regex ExtensionPattern = new(@"\A\.[a-z0-9][a-z0-9_-]{0,15}\z", RegexOptions.CultureInvariant);
    private static readonly Regex TechnicalLabelPattern = new(@"\A[0-9A-Za-z][0-9A-Za-z+_. ()-]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly Regex LineagePattern = new(@"\ALE-[0-9]{8}-[0-9A-F]{6}\z", RegexOptions.CultureInvariant);
    private static readonly Regex RelativePathPattern = new(@"(?:\.{1,2}[\\/]|[A-Za-z0-9_.-]+[\\/][A-Za-z0-9_.-]+)", RegexOptions.CultureInvariant);
    private static readonly Regex FilenamePattern = new(@"(?<![\p{L}\p{N}_.-])[\p{L}\p{N}_-]+(?:\.[\p{L}\p{N}_-]+)*\.[a-zA-Z][a-zA-Z0-9]{0,8}(?![\p{L}\p{N}_-])",
        RegexOptions.CultureInvariant);
    private static readonly Regex ScriptPattern = new(@"(?:^|\n)\s*(?:#!|<\?php|<script\b|label\s+\w+\s*:|def\s+\w+\s*\(|function\s+\w+\s*\()",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PathTraversalPattern = new(@"(?<![\p{L}\p{N}_.])\.{1,2}[\\/]", RegexOptions.CultureInvariant);
    private static readonly Regex PosixSystemPathPattern = new(
        @"(?<![\p{L}\p{N}_./-])/(?:etc|var|tmp|opt|volumes|usr|dev|proc|sys|run|bin|sbin|lib(?:32|64)?|mnt|media|root|private|srv|system|applications|library|users|home)(?=[/\s'""),;:\]\x60]|\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private const string PathSegment = @"[\p{L}\p{N}_.-]+";
    // A standalone absolute path or a slash before a filename carries more evidence than a technical slash token.
    private static readonly Regex ForwardFilePathPattern = new(
        $@"(?<![-\p{{L}}\p{{N}}_.*+/])(?:/{PathSegment}/{PathSegment}|(?:{PathSegment}(?:/{PathSegment})*)?/{PathSegment}\.[a-zA-Z][a-zA-Z0-9]{{0,8}}(?![\p{{L}}\p{{N}}_-]))",
        RegexOptions.CultureInvariant);
    // Match Windows path separators while allowing complete, delimited technical escape tokens.
    private static readonly Regex WindowsRelativePathPattern = new(
        @"(?:(?<=[\p{L}\p{N}_.-])\\ +|\\(?!(?:[0abfnrtv]|[xX][0-9a-fA-F]{2}|u[0-9a-fA-F]{4}|U[0-9a-fA-F]{8})(?![\p{L}\p{N}_-]|\.[\p{L}\p{N}_-])))[^\p{C}\s<>:""'/\\|?*]",
        RegexOptions.CultureInvariant);
    private static readonly Regex GameTitleWhitespacePattern = new(@"\s+", RegexOptions.CultureInvariant);
    private static readonly Lazy<HashSet<string>> RegisteredFormatLabels = new(() => CatalogArchives.RegisteredFormats
        .SelectMany(format => new[] { format.Id, format.Name, format.Owner }).ToHashSet(StringComparer.OrdinalIgnoreCase));
    private static readonly HashSet<string> ErrorStages = new(StringComparer.Ordinal) { "directory", "entry", "image", "script", "extract" };
    private static readonly Dictionary<string, string> ErrorSummaries = new(StringComparer.Ordinal)
    {
        ["unknown"] = "The reader did not complete the operation.",
        ["invalid-data"] = "The reader encountered invalid structure.",
        ["unsupported-format"] = "The format or variant is unsupported.",
        ["not-found"] = "A required input was unavailable.",
        ["access-denied"] = "A required input could not be accessed.",
        ["io-error"] = "A read operation failed.",
        ["decode-error"] = "A decoding operation failed.",
        ["out-of-bounds"] = "An offset or length exceeded the input bounds.",
        ["truncated"] = "The input ended before the expected structure.",
        ["corrupt-data"] = "The input failed an integrity check.",
        ["encrypted"] = "The data uses an unsupported encryption method.",
        ["budget"] = "The reader reached a processing limit.",
        ["missing-dependency"] = "A required companion input or reader was unavailable.",
        ["rejected"] = "The reader rejected one or more entries."
    };

    private static string ErrorCategoryName(TelemetryErrorCategory value) => value switch
    {
        TelemetryErrorCategory.Unknown => "unknown", TelemetryErrorCategory.InvalidData => "invalid-data",
        TelemetryErrorCategory.UnsupportedFormat => "unsupported-format", TelemetryErrorCategory.NotFound => "not-found",
        TelemetryErrorCategory.AccessDenied => "access-denied", TelemetryErrorCategory.IoError => "io-error",
        TelemetryErrorCategory.DecodeError => "decode-error", TelemetryErrorCategory.OutOfBounds => "out-of-bounds",
        TelemetryErrorCategory.Truncated => "truncated", TelemetryErrorCategory.CorruptData => "corrupt-data",
        TelemetryErrorCategory.Encrypted => "encrypted", TelemetryErrorCategory.Budget => "budget",
        TelemetryErrorCategory.MissingDependency => "missing-dependency", TelemetryErrorCategory.Rejected => "rejected",
        _ => throw InvalidEvent()
    };

    private static bool IsExtension(string value) => value.Length <= 17 && ExtensionPattern.IsMatch(value);

    private static Dictionary<string, int> AggregateExtensions(IReadOnlyDictionary<string, int>? counts, int limit) =>
        (counts ?? new Dictionary<string, int>()).Where(pair => pair.Value > 0)
            .Select(pair => (Key: pair.Key.ToLowerInvariant(), Count: pair.Value))
            .Where(pair => IsExtension(pair.Key) && !ContainsPrivateText(pair.Key))
            .GroupBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(group => (Key: group.Key, Count: (int)Math.Min(int.MaxValue, group.Sum(pair => (long)pair.Count))))
            .OrderByDescending(pair => pair.Count).ThenBy(pair => pair.Key, StringComparer.Ordinal).Take(limit)
            .ToDictionary(pair => pair.Key, pair => pair.Count, StringComparer.Ordinal);

    private static void ValidatePayload(TelemetryEventEnvelope envelope)
    {
        switch (envelope.Kind)
        {
            case UnknownEngine: ValidateScanPayload(envelope.Payload); break;
            case ExtractFailure: ValidateFailurePayload(envelope.Payload); break;
            case LocalEngineRecipe: ValidateRecipePayload(envelope.Payload); break;
            case CommunityToolSubmission.Kind: ValidateToolPost(envelope); break;
        }
    }

    private static void ValidateScanPayload(JsonElement payload)
    {
        RequireFields(payload, ["extensionCounts", "magicSamples", "runtimeHints", "readerTrials", "filesVisited", "packageCount", "hasPeOverlay"],
            ["gameTitle"]);
        ValidateGameTitle(payload);
        CheckCounts(payload.GetProperty("extensionCounts"), 32, IsExtension);
        _ = NonNegativeInteger(payload.GetProperty("filesVisited"));
        _ = NonNegativeInteger(payload.GetProperty("packageCount"));
        bool hasOverlay = Boolean(payload.GetProperty("hasPeOverlay"));
        foreach (JsonElement value in ArrayItems(payload.GetProperty("runtimeHints"), RuntimeHints.Count))
            if (!RuntimeHints.Contains(ShortString(value, 32))) throw InvalidEvent();
        foreach (JsonElement trial in ArrayItems(payload.GetProperty("readerTrials"), 20))
        {
            RequireFields(trial, ["reader", "result", "reason"]);
            string reader = ShortString(trial.GetProperty("reader"), 128);
            string result = ShortString(trial.GetProperty("result"), 32);
            string reason = ShortString(trial.GetProperty("reason"), 32);
            if (reader != "other-reader" && !TrialReaders.Value.Contains(reader) || result != "other-result" && !TrialResults.Contains(result) ||
                reason != "other-reason" && !TrialReasons.Contains(reason)) throw InvalidEvent();
        }
        foreach (JsonElement sample in ArrayItems(payload.GetProperty("magicSamples"), 8))
        {
            RequireFields(sample, ["extension", "sizeBucket", "headHex"], ["tailHex", "overlayOffsetBucket", "overlaySizeBucket", "overlayHeadHex"]);
            string extension = ShortString(sample.GetProperty("extension"), 17);
            if (!IsExtension(extension) || NonPackageExtensions.Contains(extension)) throw InvalidEvent();
            CheckBucket(sample.GetProperty("sizeBucket"));
            string head = ShortString(sample.GetProperty("headHex"), MagicHeadBytes * 2);
            bool overlay = sample.TryGetProperty("overlayOffsetBucket", out var overlayOffset);
            bool overlaySize = sample.TryGetProperty("overlaySizeBucket", out var size);
            bool overlayHead = sample.TryGetProperty("overlayHeadHex", out var bytes);
            bool tail = sample.TryGetProperty("tailHex", out var tailHex);
            if (head == MzMarker)
            {
                if (tail || overlay != overlaySize || overlayHead && !overlay || overlay && !hasOverlay) throw InvalidEvent();
                if (overlay) { CheckBucket(overlayOffset); CheckBucket(size); }
                if (overlayHead) CheckHex(ShortString(bytes, MagicHeadBytes * 2), MagicHeadBytes, technical: true);
            }
            else
            {
                if (extension == ".exe" || overlay || overlaySize || overlayHead) throw InvalidEvent();
                CheckHex(head, MagicHeadBytes, technical: true);
                if (tail) CheckHex(ShortString(tailHex, MagicTailBytes * 2), MagicTailBytes, technical: true);
            }
        }
    }

    private static void ValidateFailurePayload(JsonElement payload)
    {
        RequireFields(payload, ["engineId", "format", "readerKey", "errorCategory", "errorStage", "errorSummary", "totalEntries",
            "exportedEntries", "rejectedEntries", "unexportedEntries", "rejectedByExt", "errorReasons"], ["headHex", "sizeBucket", "gameTitle", "diagnostics", "xp3", "target"]);
        if (payload.TryGetProperty("target", out var target))
        {
            RequireFields(target, ["selectionReason", "attempted", "role", "blindTest"], ["relativeNameSha256", "coreSha256"]);
            foreach (string key in new[] { "relativeNameSha256", "coreSha256" })
                if (target.TryGetProperty(key, out var hash) && ShortString(hash, 64) is var digest &&
                    (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit))) throw InvalidEvent();
            if (ShortString(target.GetProperty("selectionReason"), 32) is not ("name-index" or "directory-blocked" or
                "directory-unreadable" or "directory-partial" or "profile-unverified" or "entry-review" or "missing-output" or "review") ||
                ShortString(target.GetProperty("role"), 16) is not ("primary" or "peripheral") ||
                target.GetProperty("attempted").ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                target.GetProperty("blindTest").ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw InvalidEvent();
        }
        ValidateGameTitle(payload);
        CheckLabel(ShortString(payload.GetProperty("engineId"), 64), allowEmpty: false);
        CheckLabel(ShortString(payload.GetProperty("format"), 128), allowEmpty: true);
        CheckLabel(ShortString(payload.GetProperty("readerKey"), 128), allowEmpty: true);
        string category = ShortString(payload.GetProperty("errorCategory"), 32);
        if (!ErrorSummaries.TryGetValue(category, out var summary) || summary != ShortString(payload.GetProperty("errorSummary"), 200) ||
            !ErrorStages.Contains(ShortString(payload.GetProperty("errorStage"), 16))) throw InvalidEvent();
        foreach (string name in new[] { "totalEntries", "exportedEntries", "rejectedEntries", "unexportedEntries" })
            _ = NonNegativeInteger(payload.GetProperty(name));
        CheckCounts(payload.GetProperty("rejectedByExt"), 24, IsExtension);
        CheckCounts(payload.GetProperty("errorReasons"), 16, ErrorSummaries.ContainsKey);
        if (payload.TryGetProperty("diagnostics", out var diagnostics))
        {
            foreach (var item in ArrayItems(diagnostics, ArchiveDiagnostic.Limit))
            {
                RequireFields(item, ["stage", "reason", "count"], ["extension", "retainedOriginals", "derivedOutputs"]);
                if (ArchiveDiagnostic.FromJson(item) == null) throw InvalidEvent();
            }
        }
        if (payload.TryGetProperty("xp3", out var profile))
        {
            RequireFields(profile, ["status", "protectedEntries", "voteSamples", "matchingSamples"]);
            long votes = NonNegativeInteger(profile.GetProperty("voteSamples"));
            if (!ArchiveDiagnostic.KnownProfile(ShortString(profile.GetProperty("status"),32)) ||
                NonNegativeInteger(profile.GetProperty("protectedEntries")) > int.MaxValue ||
                votes > int.MaxValue || NonNegativeInteger(profile.GetProperty("matchingSamples")) > votes) throw InvalidEvent();
        }
        bool head = payload.TryGetProperty("headHex", out var bytes);
        bool bucket = payload.TryGetProperty("sizeBucket", out var size);
        if (head != bucket) throw InvalidEvent();
        if (head)
        {
            CheckBucket(size);
            string sample = ShortString(bytes, MagicHeadBytes * 2);
            if (sample != MzMarker) CheckHex(sample, MagicHeadBytes, technical: true);
        }
    }

    private static void ValidateRecipePayload(JsonElement payload)
    {
        RequireFields(payload, ["name", "engineId", "revision", "executionKind", "extensions", "magicOffset",
            "companionHints", "summary", "algorithmNotes", "verification"],
            ["lineageId", "magicAnchor", "magicHex", "readerRoute", "declarativeSpec"]);

        string execution = ShortString(payload.GetProperty("executionKind"), 32);
        ValidateTextField("name", 120, required: true);
        ValidateTextField("engineId", 128, required: true);
        ValidateTextField("summary", 4096, required: false);
        ValidateTextField("algorithmNotes", MaxEventBytes, required: execution == "ai-recipe");
        if (payload.TryGetProperty("lineageId", out var lineage) && !LineagePattern.IsMatch(ShortString(lineage, 18))) throw InvalidEvent();
        if (NonNegativeInteger(payload.GetProperty("revision")) is 0 or > int.MaxValue) throw InvalidEvent();

        var extensions = ArrayItems(payload.GetProperty("extensions"), 32).Select(value => ShortString(value, 17)).ToArray();
        var companions = ArrayItems(payload.GetProperty("companionHints"), 32).Select(value => ShortString(value, 256)).ToArray();
        if (extensions.Length == 0 || extensions.Any(extension => !IsExtension(extension))) throw RecipeFieldError("extensions", "schema");
        if (companions.Any(InvalidCompanionHint)) throw RecipeFieldError("companionHints", "single-token");

        string? magic = payload.TryGetProperty("magicHex", out var magicHex) ? ShortString(magicHex, MagicHeadBytes * 2) : null;
        if (magic != null) CheckHex(magic, MagicHeadBytes, technical: false, field: "magicHex");
        long offset = NonNegativeInteger(payload.GetProperty("magicOffset"));
        if (offset > int.MaxValue) throw InvalidEvent();
        var route = OptionalObject<LocalEngineReaderRoute>(payload, "readerRoute");
        var spec = OptionalObject<DeclarativeArchiveSpec>(payload, "declarativeSpec");
        if (route?.PayloadXorHex is { } routeXor) CheckHex(routeXor, 64, technical: false, allowUppercase: true, field: "readerRoute.payloadXorHex");
        if (spec != null)
        {
            if (DeclarativeTransformPipeline.HasSbox(spec, out string? sboxField))
                throw RecipeFieldError(sboxField!, "private-value");
            if (spec.SpecVersion == 1)
            {
                if (spec.DirectoryXorHex is { } dirXor) CheckHex(dirXor, 64, technical: false, allowUppercase: true, field: "declarativeSpec.directoryXorHex");
                if (spec.PayloadXorHex is { } payloadXor) CheckHex(payloadXor, 64, technical: false, allowUppercase: true, field: "declarativeSpec.payloadXorHex");
            }
            else if (spec.SpecVersion == 2)
            {
                CheckV2Keys(spec.DirectoryTransforms, "declarativeSpec.directoryTransforms");
                CheckV2Keys(spec.PayloadTransforms, "declarativeSpec.payloadTransforms");
            }
        }
        var mechanical = new LocalEngineProposal
        {
            ExecutionKind = execution, ReaderRoute = route, DeclarativeSpec = spec,
            MagicOffset = (int)offset, MagicHex = magic,
            MagicAnchor = payload.TryGetProperty("magicAnchor", out var anchor) ? ShortString(anchor, 16) : null
        };
        string mechanicalField = "executionKind";
        try { LocalEngineArchiveReader.Validate(mechanical, field => mechanicalField = field); }
        catch (InvalidDataException) { throw RecipeFieldError(NormalizeMechanicalField(mechanicalField), "schema"); }

        static void CheckV2Keys(DeclarativeTransformStep[]? steps, string coarseField)
        {
            if (steps == null) return;
            foreach (var step in steps)
            {
                if (step?.KeyHex is { } keyHex)
                    CheckHex(keyHex, 64, technical: false, allowUppercase: true, field: coarseField);
            }
        }

        static string NormalizeMechanicalField(string field)
        {
            if (field.StartsWith("declarativeSpec.directoryTransforms", StringComparison.Ordinal)) return "declarativeSpec.directoryTransforms";
            if (field.StartsWith("declarativeSpec.payloadTransforms", StringComparison.Ordinal)) return "declarativeSpec.payloadTransforms";
            if (field.StartsWith("declarativeSpec.compressionParameters", StringComparison.Ordinal)) return "declarativeSpec.compressionParameters";
            if (field is "declarativeSpec.specVersion" or "declarativeSpec.directoryResetPerEntry"
                or "declarativeSpec.directoryXorHex" or "declarativeSpec.payloadXorHex"
                or "readerRoute.payloadXorHex" or "readerRoute" or "declarativeSpec"
                or "magicHex" or "magicAnchor" or "magicOffset" or "executionKind") return field;
            return field.StartsWith("declarativeSpec.", StringComparison.Ordinal) ? "declarativeSpec" : "executionKind";
        }

        JsonElement verification = payload.GetProperty("verification");
        RequireFields(verification, ["validAssets", "validDialogue", "outputCount", "validRate", "independentlyReproduced"]);
        long assets = NonNegativeInteger(verification.GetProperty("validAssets"));
        long dialogue = NonNegativeInteger(verification.GetProperty("validDialogue"));
        long outputs = NonNegativeInteger(verification.GetProperty("outputCount"));
        JsonElement rate = verification.GetProperty("validRate");
        if (outputs > int.MaxValue || assets > outputs || dialogue > outputs - assets || assets + dialogue == 0 ||
            rate.ValueKind != JsonValueKind.Number || !rate.TryGetDouble(out double validRate) || validRate is < 0.9 or > 1 ||
            Boolean(verification.GetProperty("independentlyReproduced")) != (execution != "ai-recipe")) throw InvalidEvent();

        void ValidateTextField(string field, int maximum, bool required)
        {
            if (payload.GetProperty(field) is not { ValueKind: JsonValueKind.String } text ||
                text.GetString() is not { } value || value.Length > maximum || required && string.IsNullOrWhiteSpace(value))
                throw RecipeFieldError(field, "schema");
            if (CheckRecipeText(value)) throw RecipeFieldError(field, "text-safety");
        }
    }

    private static bool CheckRecipeText(string value) => ContainsLocalPath(value) || ScriptPattern.IsMatch(value) ||
        value.Any(character => char.IsControl(character) && character is not ('\t' or '\r' or '\n'));

    private static bool InvalidCompanionHint(string value) => string.IsNullOrWhiteSpace(value) || value.Trim() == "." ||
        value.Contains("..", StringComparison.Ordinal) || value.Contains('/') || value.Contains('\\') ||
        value.Any(char.IsControl) || ScriptPattern.IsMatch(value);

    private static bool ContainsLocalPath(string value) =>
        PathTraversalPattern.IsMatch(value) || PosixSystemPathPattern.IsMatch(value) ||
        ForwardFilePathPattern.IsMatch(value) || WindowsRelativePathPattern.IsMatch(value);

    private static string? ScanGameTitle(ScanResult scan)
    {
        string? candidate = scan.Candidates.Select(game => game.Title).FirstOrDefault(title => !string.IsNullOrWhiteSpace(title));
        if (candidate != null) return candidate;
        string? trial = scan.TrialFolder?.Title;
        if (!string.IsNullOrWhiteSpace(trial)) return trial;
        return Path.GetFileName(scan.SelectedFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }

    private static string? SanitizeGameTitle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string title = GameTitleWhitespacePattern.Replace(raw.Trim(), " ");
        if (UnsafeGameTitle(title)) return null;
        if (title.Length <= MaxGameTitleLength) return title;
        int length = char.IsHighSurrogate(title[MaxGameTitleLength - 1]) ? MaxGameTitleLength - 1 : MaxGameTitleLength;
        string shortened = title[..length].TrimEnd();
        return UnsafeGameTitle(shortened) ? null : shortened;
    }

    private static void ValidateGameTitle(JsonElement payload)
    {
        if (!payload.TryGetProperty("gameTitle", out var title)) return;
        if (UnsafeGameTitle(ShortString(title, MaxGameTitleLength))) throw InvalidEvent();
    }

    private static bool UnsafeGameTitle(string title) => string.IsNullOrWhiteSpace(title) || title.Any(char.IsControl) ||
        ContainsPrivateText(title) || ContainsLocalPath(title);

    private static T? OptionalObject<T>(JsonElement parent, string name) where T : class =>
        parent.TryGetProperty(name, out var value) ? value.ValueKind == JsonValueKind.Object
            ? value.Deserialize<T>(WireJson) ?? throw InvalidEvent() : throw InvalidEvent() : null;

    private static void CheckLabel(string value, bool allowEmpty)
    {
        if (value.Length == 0 && allowEmpty) return;
        if (!IsTechnicalLabel(value)) throw InvalidEvent();
    }

    public static string SanitizeTechnicalLabel(string? label) => label is { Length: > 0 and <= 128 } &&
        !ContainsPrivateText(label) && IsTechnicalLabel(label) ? label : "";

    private static bool IsTechnicalLabel(string value) =>
        value is "BIN/HED" or "DAT/yanepack" or "PKG/ARCHIVE" or "XARC/XUSE" || RegisteredFormatLabels.Value.Contains(value) ||
        TechnicalLabelPattern.IsMatch(value) && !FilenamePattern.IsMatch(value);

    private static void CheckBucket(JsonElement value)
    {
        if (!SizeBuckets.Contains(ShortString(value, 16))) throw InvalidEvent();
    }

    private static void CheckHex(string value, int maxBytes, bool technical, bool allowUppercase = false, string? field = null)
    {
        if (value.Length < (technical ? 8 : 2) || value.Length > maxBytes * 2 || value.Length % 2 != 0 ||
            !value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f' || allowUppercase && character is >= 'A' and <= 'F'))
            throw field == null ? InvalidEvent() : RecipeFieldError(field, "hex-format");
        byte[] bytes = Convert.FromHexString(value);
        if (bytes.AsSpan().StartsWith("MZ"u8) && technical || !IsTechnicalBytes(bytes, rejectShortText: technical))
            throw field == null ? InvalidEvent() : RecipeFieldError(field, "signature-content");
    }

    private static void CheckCounts(JsonElement value, int limit, Func<string, bool> validKey)
    {
        if (value.ValueKind != JsonValueKind.Object) throw InvalidEvent();
        int count = 0;
        foreach (var property in value.EnumerateObject())
            if (++count > limit || !validKey(property.Name) || NonNegativeInteger(property.Value) is 0 or > int.MaxValue) throw InvalidEvent();
    }

    private static void RequireFields(JsonElement value, string[] required, string[]? optional = null)
    {
        if (value.ValueKind != JsonValueKind.Object || required.Any(name => !value.TryGetProperty(name, out _)) ||
            value.EnumerateObject().Any(property => !required.Contains(property.Name, StringComparer.Ordinal) &&
                optional?.Contains(property.Name, StringComparer.Ordinal) != true)) throw InvalidEvent();
    }

    private static JsonElement.ArrayEnumerator ArrayItems(JsonElement value, int maxLength) =>
        value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= maxLength ? value.EnumerateArray() : throw InvalidEvent();

    private static string ShortString(JsonElement value, int maxLength) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { } text && text.Length <= maxLength ? text : throw InvalidEvent();

    private static long NonNegativeInteger(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) && number >= 0 ? number : throw InvalidEvent();

    private static bool Boolean(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true, JsonValueKind.False => false, _ => throw InvalidEvent()
    };
}

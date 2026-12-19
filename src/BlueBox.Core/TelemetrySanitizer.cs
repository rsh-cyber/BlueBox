using System.Globalization;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

public static partial class TelemetrySanitizer
{
    public const int MaxEventBytes = 32 * 1024;
    private const int MaxDepth = 8;
    private const int MaxNodes = 500;
    private const string UnknownEngine = "unknown-engine";
    private const string ExtractFailure = "extract-failure";
    private const string LocalEngineRecipe = "local-engine-recipe";
    private static readonly object RecipePreviewFailureKey = new();
    private static readonly object RecipePreflightKey = new();
    private static readonly object EventSizeLimitKey = new();

    private static readonly JsonSerializerOptions WireJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        MaxDepth = MaxDepth + 1
    };
    private static readonly JsonDocumentOptions DocumentJson = new()
    {
        MaxDepth = MaxDepth + 1,
        AllowDuplicateProperties = false
    };
    private static readonly Regex EventIdPattern = new(@"\A[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
    private static readonly Regex HashPattern = new(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);
    private static readonly Regex VersionPattern = new(@"\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z.-]+)?\z", RegexOptions.CultureInvariant);
    private static readonly Regex OsPattern = new(@"\A(?:Windows|Linux|macOS|Other) [0-9]+\.[0-9]+(?:\.[0-9]+)?\z", RegexOptions.CultureInvariant);
    private static readonly Regex TimestampPattern = new(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?Z\z", RegexOptions.CultureInvariant);
    private static readonly Regex SensitivePattern = new(
        @"[A-Za-z]:[\\/]|\\\\[^\\/\s]+[\\/][^\\/\s]+|//[^/\\\s]+[/\\][^/\\\s]+|/(?:Users|home)/|(?:ghp|gho|ghu|ghs|ghr)_|github_pat_|\bsk-|\bBearer\s+|dpapi-hmac-sha256:",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex? UserNamePattern = Environment.UserName.Length >= 3
        ? new Regex(@"(?<![\p{L}\p{N}_])" + Regex.Escape(Environment.UserName) + @"(?![\p{L}\p{N}_])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) : null;
    private static readonly HashSet<string> PrivateKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "__proto__", "constructor", "prototype", "sourcePackagePath", "sourcePackageSha256", "sourceHeaderHex",
        "boundProjectPath", "boundSourceRoot", "boundProjectId", "boundSnapshotId", "boundSnapshotSha256",
        "evidenceSha256", "confirmSeal", "verifiedSamples", "source", "path", "fileName"
    };

    public static TelemetryEventEnvelope CreateUnknownEngine(ScanResult scan, string? userNote = null,
        CancellationToken token = default, string? submissionMode = null)
    {
        ArgumentNullException.ThrowIfNull(scan);
        token.ThrowIfCancellationRequested();
        ScanClues clues = CollectScanClues(scan, token);
        var features = new
        {
            extensionCounts = AggregateExtensions(scan.ExtensionCounts, 32),
            magicSamples = clues.Samples,
            runtimeHints = clues.RuntimeHints,
            readerTrials = clues.Trials,
            filesVisited = scan.FilesVisited,
            packageCount = clues.PackageCount,
            hasPeOverlay = clues.HasPeOverlay
        };
        var payload = new
        {
            features.extensionCounts, features.magicSamples, features.runtimeHints, features.readerTrials,
            features.filesVisited, features.packageCount, features.hasPeOverlay,
            gameTitle = SanitizeGameTitle(ScanGameTitle(scan))
        };
        return CreateEvent(UnknownEngine, payload, userNote, features, submissionMode ?? (userNote != null ? "manual" : "auto"));
    }

    public static TelemetryEventEnvelope CreateExtractFailure(TelemetryExtractFailure failure, string? userNote = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(failure);
        token.ThrowIfCancellationRequested();
        string category = ErrorCategoryName(failure.ErrorCategory);
        string stage = failure.ErrorStage switch
        {
            TelemetryErrorStage.Directory => "directory", TelemetryErrorStage.Entry => "entry", TelemetryErrorStage.Image => "image",
            TelemetryErrorStage.Script => "script", TelemetryErrorStage.Extract => "extract", _ => throw InvalidEvent()
        };
        MagicSample? sample = SampleFailureSource(failure.PackagePath);
        var payload = new
        {
            failure.EngineId, failure.Format, failure.ReaderKey,
            errorCategory = category, errorStage = stage, errorSummary = ErrorSummaries[category],
            failure.TotalEntries, failure.ExportedEntries, failure.RejectedEntries, failure.UnexportedEntries,
            rejectedByExt = AggregateExtensions(failure.RejectedByExt, 24),
            errorReasons = (failure.ErrorReasons ?? new Dictionary<TelemetryErrorCategory, int>())
                .Where(pair => pair.Value > 0).OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key).Take(16)
                .ToDictionary(pair => ErrorCategoryName(pair.Key), pair => pair.Value, StringComparer.Ordinal),
            diagnostics = failure.Diagnostics is { Length: > 0 } ? failure.Diagnostics : null,
            failure.Xp3, failure.Target,
            headHex = sample?.HeadHex, sizeBucket = sample?.SizeBucket,
            gameTitle = SanitizeGameTitle(failure.GameTitle)
        };
        return CreateEvent(ExtractFailure, payload, userNote, new
        {
            failure.EngineId, failure.Format, failure.ReaderKey, Category = category, Stage = stage,
            failure.DiagnosticSignature, profileStatus = failure.Xp3?.Status,
            failure.Target?.RelativeNameSha256, failure.Target?.SelectionReason,
            headHex = sample?.HeadHex, sizeBucket = sample?.SizeBucket
        }, submissionMode: "auto");
    }

    public static TelemetryEventEnvelope CreateLocalEngineRecipe(LocalEngineStore store, string id, string? userNote = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        token.ThrowIfCancellationRequested();
        LocalEngineRecord? recipe;
        try { recipe = store.ReadConfirmed(token).SingleOrDefault(record => string.Equals(record.Id, id, StringComparison.Ordinal)); }
        catch (InvalidDataException error) { throw UnavailableRecipe(error); }
        if (recipe is not { ConfirmedUtc: not null, ConfirmSeal.Length: > 0 })
            throw UnavailableRecipe();

        return FinalizeEnvelope(BuildRecipeEnvelope(recipe, userNote));
    }

    public static string? CheckRecipeShareabilityWarning(LocalEngineRecord candidate) => CheckRecipeShareability(candidate)?.Message;

    public static RecipePreflightIssue? CheckRecipeShareability(LocalEngineRecord candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        try
        {
            _ = ValidateAndSerialize(BuildRecipeEnvelope(candidate, userNote: null));
            return null;
        }
        catch (InvalidDataException error)
        {
            return GetRecipePreflightIssue(error);
        }
    }

    public static RecipePreflightIssue GetRecipePreflightIssue(InvalidDataException error) =>
        error.Data.Contains(EventSizeLimitKey) ? new("envelope", "size-limit", "serialization") :
        error.Data[RecipePreflightKey] as RecipePreflightIssue ?? new("recipe", "schema", "validation");

    private static InvalidDataException RecipeFieldError(string field, string rule)
    {
        var error = InvalidEvent();
        error.Data[RecipePreflightKey] = new RecipePreflightIssue(field, rule, "payload");
        return error;
    }

    private static TelemetryEventEnvelope BuildRecipeEnvelope(LocalEngineRecord recipe, string? userNote)
    {
        var payload = new
        {
            recipe.Name, recipe.EngineId, recipe.LineageId, recipe.Revision, recipe.ExecutionKind,
            extensions = recipe.Extensions.Select(value => value.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            recipe.MagicAnchor, recipe.MagicOffset, magicHex = recipe.MagicHex?.ToLowerInvariant(),
            companionHints = recipe.CompanionHints.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            recipe.Summary, recipe.AlgorithmNotes, recipe.ReaderRoute, recipe.DeclarativeSpec,
            verification = new
            {
                recipe.Verification.ValidAssets, recipe.Verification.ValidDialogue, recipe.Verification.OutputCount,
                recipe.Verification.ValidRate, recipe.Verification.IndependentlyReproduced
            }
        };
        return BuildEnvelope(LocalEngineRecipe, payload, userNote, new
        {
            recipe.EngineId, recipe.Revision, recipe.ExecutionKind, payload.extensions, recipe.MagicAnchor,
            recipe.MagicOffset, payload.magicHex, recipe.ReaderRoute, recipe.DeclarativeSpec, recipe.AlgorithmNotes
        }, submissionMode: "manual");
    }

    public static TelemetryRecipePreviewFailure? GetRecipePreviewFailure(InvalidDataException error) =>
        error.Data[RecipePreviewFailureKey] is TelemetryRecipePreviewFailure reason ? reason : null;

    private static InvalidDataException UnavailableRecipe(InvalidDataException? cause = null)
    {
        var error = new InvalidDataException("A current local-engine recipe with a verified seal is required.", cause);
        error.Data[RecipePreviewFailureKey] = TelemetryRecipePreviewFailure.RecordUnavailable;
        return error;
    }

    public static TelemetryEventEnvelope ConfirmLocalEngineRecipe(LocalEngineStore store, string id, TelemetryEventEnvelope reviewed,
        string? userNote = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        token.ThrowIfCancellationRequested();
        if (reviewed.Kind != LocalEngineRecipe || reviewed.UserNote != null ||
            !TelemetryRecipeReceipt.Matches(reviewed.LocalRecipeReceipt, ValidateAndSerialize(reviewed)))
            throw new InvalidDataException("A locally authorized recipe preview is required.");

        var current = CreateLocalEngineRecipe(store, id, token: token);
        if (current.FingerprintHash != reviewed.FingerprintHash || !JsonElement.DeepEquals(current.Payload, reviewed.Payload))
            throw new InvalidDataException("The current recipe differs from the reviewed recipe.");

        token.ThrowIfCancellationRequested();
        if (userNote == null) return reviewed;
        var approved = reviewed with { UserNote = userNote };
        return approved with { LocalRecipeReceipt = TelemetryRecipeReceipt.Create(ValidateAndSerialize(approved)) };
    }

    public static byte[] ValidateAndSerialize(TelemetryEventEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.Payload.ValueKind != JsonValueKind.Object) throw InvalidEvent();
        try
        {
            // Validate note, metadata and payload before dropping any optional clues.
            ValidateEnvelope(envelope);
            int nodes = 8 + (envelope.UserNote != null ? 1 : 0) + (envelope.SubmissionMode != null ? 1 : 0); // Root and its non-payload members.
            InspectJson(envelope.Payload, 1, ref nodes, recipe: envelope.Kind == LocalEngineRecipe);
            ValidatePayload(envelope);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, WireJson);
            if (bytes.Length <= MaxEventBytes) return bytes;
            if (envelope.Kind == UnknownEngine)
            {
                var fields = envelope.Payload.EnumerateObject().ToDictionary(property => property.Name, property => property.Value);
                foreach (string name in new[] { "readerTrials", "magicSamples" })
                {
                    var values = fields[name].EnumerateArray().ToArray();
                    for (int length = values.Length - 1; length >= 0; length--)
                    {
                        fields[name] = JsonSerializer.SerializeToElement(values.AsSpan(0, length).ToArray(), WireJson);
                        var trimmed = envelope with { Payload = JsonSerializer.SerializeToElement(fields, WireJson) };
                        bytes = JsonSerializer.SerializeToUtf8Bytes(trimmed, WireJson);
                        if (bytes.Length <= MaxEventBytes) return bytes;
                    }
                }
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            throw InvalidEvent();
        }
        throw EventTooLarge();
    }

    public static TelemetryEventEnvelope ReadValidated(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.IsEmpty || utf8Json.Length > MaxEventBytes) throw InvalidEvent();
        try
        {
            var envelope = JsonSerializer.Deserialize<TelemetryEventEnvelope>(utf8Json, WireJson) ?? throw InvalidEvent();
            // JsonElement payloads preserve nested properties for the same validation used on enqueue.
            _ = ValidateAndSerialize(envelope);
            return envelope;
        }
        catch (JsonException)
        {
            throw InvalidEvent();
        }
    }

    private static TelemetryEventEnvelope CreateEvent<T>(string kind, T payload, string? userNote, object fingerprintFeatures, string submissionMode) =>
        FinalizeEnvelope(BuildEnvelope(kind, payload, userNote, fingerprintFeatures, submissionMode));

    private static TelemetryEventEnvelope BuildEnvelope<T>(string kind, T payload, string? userNote, object fingerprintFeatures, string submissionMode)
    {
        Version os = Environment.OSVersion.Version;
        string family = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" :
            OperatingSystem.IsMacOS() ? "macOS" : "Other";
        var element = JsonSerializer.SerializeToElement(payload, WireJson);
        string digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { kind, features = fingerprintFeatures }, WireJson)));
        return new TelemetryEventEnvelope(1, Guid.NewGuid().ToString("N"), kind, AppUpdateService.CurrentVersion,
            string.Create(CultureInfo.InvariantCulture, $"{family} {os.Major}.{os.Minor}.{Math.Max(0, os.Build)}"),
            DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), digest, element, userNote, submissionMode);
    }

    private static TelemetryEventEnvelope FinalizeEnvelope(TelemetryEventEnvelope envelope)
    {
        byte[] bytes;
        try { bytes = ValidateAndSerialize(envelope); }
        catch (InvalidDataException error) when (envelope.Kind == LocalEngineRecipe)
        {
            error.Data[RecipePreviewFailureKey] = TelemetryRecipePreviewFailure.RedactionRejected;
            throw;
        }
        using var document = JsonDocument.Parse(bytes, DocumentJson);
        return envelope with
        {
            Payload = document.RootElement.GetProperty("payload").Clone(),
            LocalRecipeReceipt = envelope.Kind == LocalEngineRecipe ? TelemetryRecipeReceipt.Create(bytes) : null
        };
    }

    private static void ValidateEnvelope(TelemetryEventEnvelope eventData)
    {
        if (eventData.SchemaVersion != 1 || eventData.EventId is not { Length: 32 } id || !EventIdPattern.IsMatch(id) ||
            eventData.Kind is not (UnknownEngine or ExtractFailure or LocalEngineRecipe or CommunityToolSubmission.Kind) ||
            eventData.AppVersion is not { Length: > 0 and <= 32 } version || !VersionPattern.IsMatch(version) ||
            eventData.OsVersion is not { Length: > 0 and <= 64 } os || !OsPattern.IsMatch(os) ||
            eventData.CreatedUtc is not { Length: >= 20 and <= 28 } created || !TimestampPattern.IsMatch(created) ||
            !DateTimeOffset.TryParse(created, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _) ||
            eventData.FingerprintHash is not { Length: 64 } hash || !HashPattern.IsMatch(hash) || eventData.UserNote?.Length > 500 ||
            eventData.SubmissionMode is not (null or "auto" or "manual"))
            throw InvalidEvent();

        // Fixed names and version/timestamp formats are also checked for local private values.
        foreach (string value in new[] { id, eventData.Kind, version, os, created, hash }) CheckPrivacy(value);
        if (eventData.UserNote != null) CheckPrivacy(eventData.UserNote);
    }

    private static void InspectJson(JsonElement element, int depth, ref int nodes, bool recipe = false, string? field = null)
    {
        if (depth > MaxDepth || ++nodes > MaxNodes) throw InvalidEvent();
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                HashSet<string> names = new(StringComparer.Ordinal);
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (!names.Add(property.Name) || PrivateKeys.Contains(property.Name)) throw InvalidEvent();
                    CheckPrivacy(property.Name);
                    string? owner = recipe && depth == 1 && property.Name is
                        ("name" or "engineId" or "lineageId" or "extensions" or "magicHex" or "summary" or "algorithmNotes"
                         or "companionHints" or "readerRoute" or "declarativeSpec") ? property.Name : field;
                    InspectJson(property.Value, depth + 1, ref nodes, recipe, owner);
                }
                break;
            case JsonValueKind.Array:
                foreach (JsonElement child in element.EnumerateArray()) InspectJson(child, depth + 1, ref nodes, recipe, field);
                break;
            case JsonValueKind.String:
                try { CheckPrivacy(element.GetString()!); }
                catch (InvalidDataException error) when (field != null && !error.Data.Contains(EventSizeLimitKey))
                {
                    throw RecipeFieldError(field, "private-value");
                }
                break;
        }
    }

    private static void CheckPrivacy(string value)
    {
        if (value.Length > MaxEventBytes) throw EventTooLarge();
        if (ContainsPrivateText(value))
            throw new InvalidDataException("Telemetry contains a private value.");
    }

    private static bool ContainsPrivateText(string value) => SensitivePattern.IsMatch(value) || UserNamePattern?.IsMatch(value) == true;

    private static InvalidDataException EventTooLarge()
    {
        var error = new InvalidDataException("Telemetry event exceeds 32 KiB.");
        error.Data[EventSizeLimitKey] = true;
        return error;
    }

    private static InvalidDataException InvalidEvent() => new("Telemetry does not match the supported event contract.");
}

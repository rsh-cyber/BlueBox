using System.Net.Http;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Desktop;

internal static class DesktopTelemetry
{
    private const string QueuedMessage = "已加入本地发件箱。联网后可在「设置 → 反馈与改进」查看或重发。";

    internal static Task<string> SendApprovedAsync(TelemetryEventEnvelope envelope, UserSettingsStore settings,
        TelemetryOutbox outbox, Func<HttpMessageHandler>? createHandler, string sentLabel, CancellationToken token) =>
        Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            if (!outbox.EnqueueManual(envelope)) return "发件箱未接收这条线索。请刷新队列后重试。";
            try
            {
                token.ThrowIfCancellationRequested();
                var preferences = settings.Read();
                using var relay = new TelemetryRelayClient(outbox, createHandler?.Invoke());
                var result = await relay.FlushEventAsync(preferences, envelope.EventId, token).ConfigureAwait(false);
                if (outbox.GetSentReceipt(envelope.EventId) is { } receipt)
                    return receipt.IssueNumber is { } issue ? $"{sentLabel}（Issue #{issue}）" : sentLabel + "。";
                return result.Dropped > 0 ? "中转端点未接收这条线索，已从发件箱移除。" : QueuedMessage;
            }
            catch (Exception error) when (IsOperationError(error)) { return QueuedMessage; }
        }, token);

    internal static bool IsOperationError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or OperationCanceledException
            or JsonException or HttpRequestException or WaitHandleCannotBeOpenedException or System.Security.SecurityException;

    internal static bool IsIncompleteArchive(PackageCoverage row) => !row.Temporary &&
        row.SourceRole is "primary" or "peripheral" && row.Format != "本机引擎库" &&
        (row.Attempted
            ? !row.DirectoryReadable || row.DirectoryIsPartial || RejectedEntries(row) > 0 || row.Unexported > row.ExistingNotVerified
            : TelemetrySanitizer.IsKnownArchiveFormat(row.Format) && (!row.DirectoryReadable || row.DirectoryIsPartial ||
                RejectedEntries(row) > 0 || IssueProposalRouting.NameIndexFailure(row)));

    internal static IEnumerable<TelemetryExtractFailure> SelectFailures(GameCandidate game, IEnumerable<PackageCoverage> coverage) =>
        coverage.Where(IsIncompleteArchive)
            .OrderBy(row => IssueProposalRouting.PackagePriority(IssueProposalRouting.PackageReason(row), row.SourceRole))
            // A rejected member can already be in the unexported set.
            .ThenByDescending(row => Math.Max(RejectedEntries(row), row.Unexported))
            .Select(row => ArchiveFailure(game, row))
            .DistinctBy(failure => (failure.EngineId, failure.Format, failure.ErrorCategory, failure.ErrorStage,
                Detail: failure.ErrorStage == TelemetryErrorStage.Directory ? failure.Target?.SelectionReason : failure.DiagnosticSignature))
            .Take(2);

    internal static TelemetryExtractFailure ArchiveFailure(GameCandidate game, PackageCoverage row)
    {
        string? source = string.IsNullOrEmpty(row.Source) ? null : Path.GetFullPath(row.Source, game.Root);
        if (source != null && !SafeFiles.Within(source, game.Root)) source = null;
        var owner = source == null ? game : game.AdditionalEntrances.FirstOrDefault(candidate =>
            candidate.PackageReaders.ContainsKey(source) || candidate.IndependentSources.ContainsKey(source) ||
            candidate.Packages.Contains(source, StringComparer.OrdinalIgnoreCase) ||
            candidate.PackageCoverage.Any(package => package.Source.Equals(row.Source, StringComparison.OrdinalIgnoreCase))) ?? game;
        string engineId = TechnicalLabel(owner.EngineId);
        bool directoryFailure = !row.Attempted || !row.DirectoryReadable || row.DirectoryIsPartial;
        int rejected = RejectedEntries(row);
        var category = directoryFailure ? TelemetryErrorCategory.InvalidData
            : rejected > 0 ? TelemetryErrorCategory.Rejected : TelemetryErrorCategory.Unknown;
        return new()
        {
            EngineId = engineId.Length is > 0 and <= 64 ? engineId : "unknown",
            GameTitle = string.IsNullOrWhiteSpace(owner.Title) ? game.Title : owner.Title,
            Format = TechnicalLabel(row.Format),
            ReaderKey = SourceReader(owner, source),
            ErrorCategory = category,
            ErrorStage = directoryFailure ? TelemetryErrorStage.Directory : TelemetryErrorStage.Entry,
            TotalEntries = row.DirectoryEntries,
            ExportedEntries = row.Exported,
            RejectedEntries = rejected,
            UnexportedEntries = Math.Max(0, row.Unexported - row.ExistingNotVerified),
            RejectedByExt = row.RejectedByExtension ?? row.RejectedSample?.ByExtension,
            Diagnostics = row.Attempted ? ArchiveDiagnostic.ForRow(row) : null,
            Target = new(IssueProposalRouting.PackageId(row.Source), IssueProposalRouting.PackageReason(row), row.Attempted,
                row.SourceRole, ExtractionSource.CurrentRuntime.BlindTest, ExtractionSource.CurrentRuntime.CoreSha256),
            Xp3 = row.Xp3Protection is { } xp3 && ArchiveDiagnostic.KnownProfile(xp3.Status)
                ? new(xp3.Status, xp3.ProtectedEntries, xp3.VoteSamples, xp3.MatchingSamples) : null,
            ErrorReasons = rejected > 0
                ? new Dictionary<TelemetryErrorCategory, int> { [TelemetryErrorCategory.Rejected] = rejected } : null,
            PackagePath = source
        };
    }

    internal static TelemetryExtractFailure ExtractionException(GameCandidate game, Exception error)
    {
        string? source = game.Packages.Count == 1 && SafeFiles.Within(game.Packages[0], game.Root) ? game.Packages[0] : null;
        return new()
        {
            EngineId = game.EngineId,
            GameTitle = game.Title,
            Format = game.PackageCoverage is [var package] ? TechnicalLabel(package.Format) : "",
            ReaderKey = SourceReader(game, source),
            ErrorStage = TelemetryErrorStage.Extract,
            ErrorCategory = error switch
            {
                FileNotFoundException or DirectoryNotFoundException => TelemetryErrorCategory.NotFound,
                UnauthorizedAccessException => TelemetryErrorCategory.AccessDenied,
                EndOfStreamException => TelemetryErrorCategory.Truncated,
                InvalidDataException => TelemetryErrorCategory.InvalidData,
                NotSupportedException => TelemetryErrorCategory.UnsupportedFormat,
                OverflowException => TelemetryErrorCategory.OutOfBounds,
                IOException => TelemetryErrorCategory.IoError,
                _ => TelemetryErrorCategory.Unknown
            },
            PackagePath = source
        };
    }

    internal static int RejectedEntries(PackageCoverage row) => Math.Max(row.RejectedEntries, row.ObservedRejectedEntries);

    private static string SourceReader(GameCandidate game, string? source) => TechnicalLabel(source == null ? game.EngineId :
        game.PackageReaders.GetValueOrDefault(source) ?? game.IndependentSources.GetValueOrDefault(source) ?? game.EngineId);

    private static string TechnicalLabel(string value) => value switch
    {
        "XP3 (Enigma Virtual Box 外置)" => "XP3 (Enigma Virtual Box external)",
        "SEEN 场景表" => "SEEN",
        "本机引擎库" => "local-engine",
        "BIN/FVP" => "FVP BIN",
        "PKD/AdvDX" => "AdvDX PKD",
        _ => TelemetrySanitizer.SanitizeTechnicalLabel(value)
    };
}

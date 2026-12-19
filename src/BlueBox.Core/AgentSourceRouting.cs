namespace BlueBox.Core;

// A project-wide fallback says nothing about the reader that actually handled an individual source.
internal static class AgentSourceRouting
{
    internal sealed record Route(string Source, string Role, string Reader, string ReaderKind, string NextAction,
        string Stage, long? Exported, long? Unexported, string DerivedState, ArchiveDiagnostic[] Diagnostics,
        int? Entrance, string? MatchedLocalId, PriorReaderEvidence? PriorOfficial);

    internal static bool Limited(ScanResult scan) => scan.Truncated || scan.DepthLimited || scan.ProbeLimited ||
        scan.AccessFailures > 0 || scan.SkippedDirectories > 0;

    // Pending EXEs are inspection evidence only. Keep them out of archive and coverage counts.
    internal static IEnumerable<ExecutableHint> PendingPrograms(GameCandidate game) =>
        game.ProgramCandidates.Where(e => e is { ValidPe: true, Role: "candidate", OverlayOffset: > 0, OverlayBytes: >= 65536 })
            .OrderByDescending(e => e.Rank).ThenByDescending(e => e.OverlayBytes);

    internal static Route[] FromScan(ScanResult scan, IReadOnlyList<GameCandidate> entrances) =>
        entrances.SelectMany((game, index) => Routes(new ScanSourceOverview(game).Rows, game.Root,
            scan.LocalEngineMatches, Limited(scan), index)).ToArray();

    internal static Route[] Routes(IEnumerable<PackageCoverage> rows, string root, IEnumerable<LocalEngineMatch>? matches,
        bool limited = false, int? entrance = null)
    {
        string Key(string source)
        {
            try
            {
                return Path.IsPathFullyQualified(root) ? Path.GetFullPath(source, root) : source.Replace('\\', '/');
            }
            catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException) { return source; }
        }
        var local = (matches ?? []).ToLookup(m => Key(m.Source), StringComparer.OrdinalIgnoreCase);
        return rows.Where(row => !row.Temporary).Select(row =>
        {
            var match = local[Key(row.Source)].FirstOrDefault();
            bool official = row.SourceRole == "primary" && row.Format != LocalEngineFallback.Format;
            bool knownLocal = row.Format == LocalEngineFallback.Format || !official && match != null;
            bool scan = entrance.HasValue;
            var diagnostics = ArchiveDiagnostic.ForRow(row);
            bool failed = !row.DirectoryReadable || row.DirectoryIsPartial || row.RejectedEntries > 0 ||
                !scan && row.Attempted && row.Unexported > 0 || diagnostics.Length > 0;
            string kind = official ? "official" : knownLocal ? "local" : "unconfirmed";
            string action = row.SourceRole == "peripheral" ? "review-peripheral" :
                limited ? "check-scan-scope" :
                row.PriorOfficial != null || official && failed ? "issue-feedback" :
                official ? scan || !row.Attempted ? "extract" : "verify-output" :
                knownLocal ? "review-local-engine" : "confirm-source-before-local-engine";
            string stage = diagnostics.FirstOrDefault()?.Stage ??
                (!row.DirectoryReadable || row.DirectoryIsPartial ? "directory" : scan ? "scan" :
                 !row.Attempted ? "not-attempted" : row.Unexported > 0 ? "entry-output" : "exported");
            string derived = diagnostics.Any(d => d.Stage.StartsWith("psb-", StringComparison.Ordinal)) ?
                "incomplete" : "not-verified";
            return new Route(row.Source, row.SourceRole, row.Format, kind, action, stage,
                scan || !row.Attempted ? null : row.Exported, scan || !row.Attempted ? null : row.Unexported,
                derived, diagnostics, entrance, match?.Id, row.PriorOfficial);
        }).ToArray();
    }

    internal static string Tier(string? recorded, IEnumerable<PackageCoverage> rows) =>
        recorded == LocalEngineResolution.Independent && IssueProposalRouting.HasOfficialSource(rows)
            ? LocalEngineResolution.Official : recorded ?? LocalEngineResolution.Official;

    internal static object Completion(bool created, bool usable, AgentProjectDiagnostics.DialogueFacts? dialogue = null,
        CompositionReport? composition = null, ProjectSession? project = null)
    {
        int tracks = dialogue?.LinkedVoiceTracks ?? 0;
        int external = project?.Assets.Count(IsComposedAsset) ?? 0;
        int local = project?.Document.CompositionOutputs.Count ?? composition?.Generated ?? 0;
        string state = composition is { Requested: true, Failed: > 0 } ? "incomplete" :
            local > 0 ? "generated" :
            composition is { Requested: true } || project?.Document.CompositionStatus is not
                (null or "" or "尚未检查本游戏的合成条件" or "本次未开启自动合成") ? "not-verified" : "not-run";
        string localSummary = state switch
        {
            "generated" => $"项目内合成 {local:N0} 张",
            "incomplete" => $"项目内合成 {local:N0} 张，仍有失败项",
            "not-run" => "项目内合成未运行",
            _ => "项目内合成结果待核"
        };
        return new
        {
            projectCreated = created, usableOutput = usable,
            script = dialogue == null || dialogue.BodyLines == 0 ? "not-verified" :
                dialogue.FailedScripts > 0 || dialogue.UnparsedScripts > 0 ? "review-required" : "lines-observed",
            dialogueUnavailableReason = dialogue?.DialogueUnavailableReason,
            voice = tracks > 0 ? "links-observed" : "not-verified",
            linkedVoiceTracks = tracks,
            voiceSummary = dialogue == null ? "语音关联未核对" : $"已关联 {tracks:N0} 轨（未实播验证）",
            composition = external > 0 && state == "not-run" ? "external-observed" : state,
            projectComposition = state, projectComposedImages = local, externalComposedImages = external,
            compositionSummary = external > 0 ? $"外部/宿主合成 {external:N0} 张（{localSummary}）" : localSummary,
            voicePlayback = "not-verified", completeCg = "not-verified"
        };
    }

    private static bool IsComposedAsset(AssetRecord asset)
    {
        // Count derived canvases only. A source role or a texture alone does not establish composition.
        // This is an inventory count, never a claim that an external asset was verified by the host.
        if (asset.Kind != "image" || asset.SourceBinding?.Kind != "derived" || asset.Error.Length != 0 ||
            asset.ExternalParentAssetId != null || asset.Category is "动画纹理" or "分层图像" or "静态预览") return false;
        string name = asset.Name.Replace('\\', '/');
        return name.StartsWith("composed/", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("/composed/", StringComparison.OrdinalIgnoreCase);
    }
}

using System.Security.Cryptography;
using System.Text.Json;
using static BlueBox.Core.Xp3Archive;

namespace BlueBox.Core;

// Only the host constructs these settings. The broker cannot supply paths, free-space floors or callbacks.
internal sealed record HxExtractionLimits(long MinFreeBytes = 256L << 20, Func<long>? Available = null,
    Action<long>? Progress = null);

internal sealed class Xp3Hxv4Extractor(string root, string edition, CoTaskCommand command,
    long bytesLeft, int filesLeft, Func<Xp3Hxv4CompatProfile> getProfile, CancellationToken token,
    HxExtractionLimits? limits = null, CoPimgStage? stage = null, string[]? voiceStems = null,
    string[]? voiceMounts = null)
{
    private readonly HxExtractionLimits settings = limits ?? new();
    private readonly CoHxExtractSummary summary = new()
    {
        InitialManagedBytes = GC.GetTotalMemory(false), RequestedScope = command.Scope ?? "",
        EffectiveScope = voiceStems != null ? "targeted-voices" : command.Scope switch
        {
            "edition" => "full-edition", "member" => "member", _ => "full-package"
        }
    };
    private int remaining = command.MaxVoices ?? command.MaxMembers ?? int.MaxValue;
    private Xp3HxNameResolver resolver = null!;
    private CoHxJournal journal = null!;
    private long nextSample;

    private void Observe()
    {
        summary.PeakManagedBytes = Math.Max(summary.PeakManagedBytes, GC.GetTotalMemory(false));
        summary.PeakWorkingSetBytes = Math.Max(summary.PeakWorkingSetBytes, Environment.WorkingSet);
    }

    private void Progress(long bytes)
    {
        settings.Progress?.Invoke(bytes);
        if (bytes < nextSample) return;
        nextSample = bytes + (1 << 20);
        Observe();
    }

    private static string? Failure(Exception error) => error switch
    {
        HxExtractionError known => known.Message,
        OperationCanceledException => "cancelled",
        EndOfStreamException => "truncated",
        InvalidDataException or OverflowException or CryptographicException => "corrupt-segment",
        IOException or UnauthorizedAccessException or ArgumentException or JsonException => "io-error",
        _ => null
    };

    internal CoHxExtractSummary Run(CoHxTarget[] targets, bool standalone = true)
    {
        Observe();
        try
        {
            token.ThrowIfCancellationRequested();
            resolver = NameResolver();
            using var checkpoint = new CoHxJournal(root, summary, token);
            journal = checkpoint;
            foreach (var target in targets)
            {
                if (remaining == 0) { summary.SampleLimited = true; break; }
                var package = new CoHxPackageSummary { Archive = target.RelativePath.Replace('\\', '/'),
                    ArchiveSha256 = target.Sha256 };
                summary.Packages.Add(package);
                try
                {
                    if (!ProcessPackage(target, package, targets.Length)) break;
                }
                catch (Exception e) when (Failure(e) is string status)
                {
                    Fail(package, status);
                    break;
                }
            }
            // A later catalog can name a verified sample without rewriting its receipt or staging file.
            if (voiceStems == null) stage?.RefreshAliases(root, edition, command.TaskId, token);
            summary.PublishRejections();
            if (standalone && command.Scope == "edition") summary.CompleteEdition(targets.Length);
            Observe();
            checkpoint.SaveSummary();
        }
        catch (Exception e) when (Failure(e) is string status)
        {
            summary.Status = status;
            summary.PartialPackages = [];
            summary.Count(status);
        }
        return summary;
    }

    private void Fail(CoHxPackageSummary package, string status)
    {
        package.Count(status);
        summary.Count(status);
        summary.Status = status;
    }

    private Xp3HxNameResolver NameResolver() =>
        new(command.UseHxNames == true ? root : null, command.CandidateNames, token,
            catalogNames: stage?.CatalogCandidates(root, edition, command.TaskId, token));

    private bool ProcessPackage(CoHxTarget target, CoHxPackageSummary package, int packageCount)
    {
        token.ThrowIfCancellationRequested();
        int processed = 0;
        void Report() => command.ReportProgress?.Invoke(new(voiceStems == null ? CoHxPlan.Extract : "voice-lookup",
            target.PackageId, summary.Packages.Count, packageCount, processed));
        Report();
        using var input = File.OpenRead(target.Path);
        if (!target.Verify(input, token)) throw new HxExtractionError("input-changed");
        var directory = ExtractionDirectory(input, target, edition, getProfile, package, token);
        stage?.ObserveDirectory(command.TaskId, edition, package);
        if (voiceStems == null && command.Scope is "package" or "edition")
            stage?.NamesForCheckpoint.ObserveFull(package.Archive, package.ArchiveSha256, package.TargetCount);
        Observe();
        var selected = directory.Items.Where(i => !i.Bootstrap);
        foreach (var item in directory.Items)
        {
            token.ThrowIfCancellationRequested();
            if (item.Map == null || item.Bootstrap) continue;
            var hits = resolver.ProbeFiles(item.Identity.FileHash);
            if (hits.Count == 0) continue;
            foreach (string candidate in hits)
                package.CandidateFileHits[candidate] = package.CandidateFileHits.GetValueOrDefault(candidate) + 1;
            var match = resolver.Resolve(item.Identity, true, "unknown");
            package.CandidateLocations.Add((item.Identity.OuterIndex, item.Identity.FileHash, item.Identity.DomainHash,
                match.NameSource == "candidate-hash" ? match.RelativePath : null));
            if (match.NameSource == "candidate-hash")
                package.CandidatePairHits[match.RelativePath] = package.CandidatePairHits.GetValueOrDefault(match.RelativePath) + 1;
        }

        if (voiceStems != null)
        {
            var byIndex = selected.ToDictionary(i => i.Identity.OuterIndex);
            // Page over authenticated matches, not over the first N index slots. A replayed
            // receipt is eligible for free reuse only after both payload checks pass.
            var groups = resolver.MatchVoiceIndex(byIndex.Values.Select(i => i.Identity), voiceStems,
                int.MaxValue, token, voiceMounts).GroupBy(hit => Path.GetFileNameWithoutExtension(hit.Name),
                    StringComparer.OrdinalIgnoreCase).ToArray();
            // Bind by the verified source index before paging. The checkpoint only knows
            // the physical path chosen on the first extraction, which may be anonymous.
            stage?.RememberVoiceNames(groups, index => byIndex[index].Identity, token);
            summary.TotalVoiceStems = voiceStems.Distinct(StringComparer.OrdinalIgnoreCase).Count();
            summary.ReferencedStemCount = summary.TotalVoiceStems;
            summary.UnselectedMemberCount = byIndex.Count - groups.Sum(group => group.Count());
            summary.UnmatchedVoiceStems = summary.TotalVoiceStems - groups.Length;
            summary.RemainingVoiceStems = groups.Length;
            remaining = Math.Min(remaining, CoTaskCommand.MaxVoiceBatch);
            var admitted = new List<CoVoiceMatch>();
            try
            {
                foreach (var group in groups)
                {
                    token.ThrowIfCancellationRequested();
                    // Do not cut a same-stem conflict in half. An incomplete group could
                    // otherwise make an ambiguous script reference appear unique.
                    var pending = new List<(CoVoiceMatch Hit, HxItem Item, CoHxReceipt? Reuse)>();
                    int needed = 0;
                    foreach (var hit in group)
                    {
                        var item = byIndex[hit.Index];
                        var reuse = Reuse(item);
                        if (reuse == null && ++needed > CoTaskCommand.MaxVoiceBatch)
                            throw new HxExtractionError("voice-limit");
                        if (needed <= remaining) pending.Add((hit, item, reuse));
                    }
                    if (needed > remaining)
                    {
                        if (summary.MinimumVoiceBatch == 0 || needed < summary.MinimumVoiceBatch)
                            summary.MinimumVoiceBatch = needed;
                        continue;
                    }
                    if (needed > filesLeft - summary.ExtractedCount ||
                        pending.Where(p => p.Reuse == null).Sum(p => (long)p.Item.Entry.Plain) > bytesLeft - summary.BytesWritten)
                    {
                        // Never publish half of a same-stem group at the task quota boundary.
                        Fail(package, "budget-exceeded");
                        return false;
                    }
                    foreach (var (hit, item, reuse) in pending)
                    {
                        admitted.Add(hit);
                        int before = summary.ExtractedCount;
                        if (!Process(item, reuse)) return false;
                        remaining -= summary.ExtractedCount - before;
                    }
                    summary.RemainingVoiceStems--;
                }
                return true;
            }
            finally
            {
                package.VoiceMatches = admitted.ToArray();
                package.VoiceMatchCount = admitted.Count;
                summary.SampleLimited = summary.HasMoreVoices;
            }
        }
        else if (command.VoiceScope == "full")
        {
            // Explicit full-package pages use the authenticated directory and count only
            // newly produced members. Include all reuses even if they follow a page break.
            summary.ReferencedStemCount = stage?.ReferencedStems(command.TaskId, edition, target) ?? 0;
            summary.RemainingMembers = package.TargetCount;
            var missing = new List<HxItem>();
            foreach (var item in selected)
            {
                token.ThrowIfCancellationRequested();
                var reused = Reuse(item);
                if (reused == null) { missing.Add(item); continue; }
                if (!Process(item, reused)) return false;
                summary.RemainingMembers--;
            }
            foreach (var item in missing)
            {
                if (remaining == 0) break;
                int before = summary.ExtractedCount;
                if (!Process(item, null)) { summary.SampleLimited = true; return false; }
                remaining -= summary.ExtractedCount - before;
                summary.RemainingMembers--;
            }
            summary.SampleLimited = summary.HasMoreMembers;
            return true;
        }
        else if (command.Scope == "member")
        {
            var matches = selected.Where(i => command.MemberIndex == i.Identity.OuterIndex ||
                i.Identity.FileHash.Equals(command.FileHash, StringComparison.OrdinalIgnoreCase) ||
                i.Identity.StoredName.Equals(command.StoredName, StringComparison.Ordinal)).Take(2).ToArray();
            if (matches.Length != 1) throw new HxExtractionError("unresolved-mapping");
            selected = matches;
        }
        foreach (var item in selected)
        {
            if (remaining == 0) { summary.SampleLimited = true; break; }
            --remaining;
            if (!Process(item, null)) return false;
        }
        return true;

        bool Process(HxItem item, CoHxReceipt? reuse)
        {
            token.ThrowIfCancellationRequested();
            CoHxReceipt receipt;
            try { receipt = reuse ?? ProcessMember(input, item, directory); }
            catch (Exception e) when (Failure(e) is string status) { receipt = new(item.Identity, status); }
            receipt = receipt with { CallId = command.CallId ?? "",
                OuterAdler32 = item.Entry.SegmentChecksumsOnly ? "00000000" : item.Identity.ExpectedAdler32 };
            if (receipt.Status is "verified" or "skipped-existing")
            {
                package.Count(receipt.Status, receipt.Bytes, receipt.NameSource, receipt.Magic);
                summary.Count(receipt.Status, receipt.Bytes, receipt.NameSource, receipt.Magic);
            }
            else
            {
                Fail(package, receipt.Status);
                if (receipt.Status == "adler-mismatch" && item.Entry.Protected && item.Map != null &&
                    package.AuthenticatedRecords > 0 && package.MappedCount == package.ProtectedCount &&
                    receipt.ActualAdler32.Length == 8 && receipt.ActualAdler32 != item.Identity.ExpectedAdler32)
                    summary.RecordRejection(package, receipt);
            }
            stage?.ObserveDisposition(command.TaskId, receipt);
            journal.Append(receipt);
            processed++;
            Report();
            // Also refresh for subsequent members/packages in a single edition-wide request.
            if (receipt.Status == "verified" && stage?.RememberExtraction(command.TaskId, target, receipt) == true)
                resolver = NameResolver();
            return receipt.Status is not ("disk-space-low" or "budget-exceeded" or "cancelled" or "io-error");
        }
    }

    private CoHxReceipt? Reuse(HxItem item)
    {
        token.ThrowIfCancellationRequested();
        if (journal.Find(item.Identity) is not { } prior) return null;
        string old = journal.FilePath(prior.RelativePath);
        if (Directory.Exists(old)) throw new IOException();
        if (!File.Exists(old)) return null;
        nextSample = 0;
        using var existing = File.OpenRead(old);
        var check = RehashHxMember(existing, item.Entry.Plain, item.Entry.Hash, token, Progress);
        if (check.Status == "io-error") throw new IOException();
        if (check.Status != "verified" || check.Sha256 != prior.Sha256) return null;
        return prior with { Status = "skipped-existing", ReplacedCorrupt = false, Bytes = item.Entry.Plain,
            Magic = Xp3HxNameResolver.Magic(check.Header, old, token) };
    }

    private CoHxReceipt ProcessMember(FileStream input, HxItem item, HxDirectory directory)
    {
        token.ThrowIfCancellationRequested();
        var id = item.Identity;
        var entry = item.Entry;
        if (entry.Protected && item.Map == null) return new(id, "unresolved-mapping");
        if (voiceStems == null && command.VoiceScope != "full" && Reuse(item) is { } reused) return reused;
        var prior = journal.Find(id);
        bool repair = prior != null && File.Exists(journal.FilePath(prior.RelativePath));
        nextSample = 0;
        if (summary.ExtractedCount >= filesLeft || entry.Plain > bytesLeft - summary.BytesWritten)
            return new(id, "budget-exceeded");
        long free = settings.Available?.Invoke() ?? new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace;
        if (free < settings.MinFreeBytes || entry.Plain > free - settings.MinFreeBytes)
            return new(id, "disk-space-low");

        string part = journal.Part();
        bool created = false;
        try
        {
            HxStreamResult result;
            using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                result = StreamHxMember(input, output, entry, directory.Profile, item.Map, directory.Flag, token, Progress);
            }
            if (result.Status != "verified")
                return new(id, result.Status, ActualAdler32: $"{result.Adler32:X8}");
            string magic = Xp3HxNameResolver.Magic(result.Header, part, token);
            var name = prior == null
                ? resolver.Disambiguate(id, resolver.Resolve(id, entry.Protected, magic), journal.Occupied)
                : new Xp3HxName(prior.RelativePath, prior.NameSource, prior.Reason, prior.Collision, prior.OriginalResolvedPath);
            token.ThrowIfCancellationRequested();
            journal.Publish(part, name.RelativePath, repair);
            created = false;
            return new(id, "verified", result.Bytes, result.Sha256, $"{result.Adler32:X8}", magic, name.RelativePath,
                name.NameSource, name.Reason, name.Collision, name.OriginalResolvedPath, repair);
        }
        finally { if (created) File.Delete(part); }
    }
}

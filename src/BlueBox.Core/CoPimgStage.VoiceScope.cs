namespace BlueBox.Core;

internal sealed partial class CoPimgStage
{
    // No replayable authority: one in-memory, read-only result for this host's last
    // complete selection. It neither admits files nor replaces strong checks at finish.
    private sealed record VoiceCompletion(string Task, string Edition, string Package, string Archive, string Sha256,
        long Length, DateTime WriteUtc, Dictionary<string, DateTime> Stamps, CoHxExtractSummary Summary);
    private VoiceCompletion? completeVoices;

    internal int ReferencedStems(string? task, string edition, CoHxTarget target) => task == null ? 0 :
        archiveFacts.GetValueOrDefault((task, edition, target.RelativePath.Replace('\\', '/'), target.Sha256))?.Stems ?? 0;

    internal void RememberVoiceScope(string root, string task, string edition, CoHxTarget target,
        CoHxExtractSummary summary, bool completeScripts, CancellationToken token)
    {
        completeVoices = null;
        if (summary.Packages is not [var package]) return;
        if (archiveFacts.TryGetValue((task, edition, package.Archive, target.Sha256), out var facts))
            facts.Stems = summary.ReferencedStemCount;
        if (!completeScripts || summary.Status != "verified" || summary.HasMoreVoices ||
            summary.UnmatchedVoiceStems != 0 || summary.ReferencedStemCount == 0 ||
            package.VoiceMatchCount != summary.SkippedExistingCount + summary.ExtractedCount) return;
        var live = Members(task, edition, [target]).Select(r => r.Identity.OuterIndex).ToHashSet();
        if (package.VoiceMatches.Any(hit => !live.Contains(hit.Index))) return;
        // Computing an optional fast path must not lose the current page's byte debit
        // when cancellation races the last successful rename.
        try
        {
            var stamps = Stamps(root, task, edition, token);
            var source = new FileInfo(target.Path);
            if (stamps != null && source.Exists)
                completeVoices = new(task, edition, target.PackageId, target.RelativePath, target.Sha256, source.Length,
                    source.LastWriteTimeUtc, stamps, summary);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or UnauthorizedAccessException) { }
    }

    internal CoHxExtractSummary? CompletedVoices(string root, string task, string edition, CoHxTarget target,
        CancellationToken token)
    {
        if (completeVoices is not { } saved || saved.Task != task || saved.Edition != edition ||
            saved.Package != target.PackageId || saved.Archive != target.RelativePath || saved.Sha256 != target.Sha256)
            return null;
        var source = new FileInfo(target.Path);
        if (!source.Exists || source.Length != saved.Length || source.LastWriteTimeUtc != saved.WriteUtc) return null;
        using var stream = File.OpenRead(target.Path);
        if (!target.Verify(stream, token)) return null;
        var stamps = Stamps(root, task, edition, token);
        if (stamps == null || saved.Stamps.Count != stamps.Count ||
            stamps.Any(kv => !saved.Stamps.TryGetValue(kv.Key, out var write) || write != kv.Value))
        {
            completeVoices = null;
            return null;
        }
        return saved.Summary.AsVoiceReplay();
    }

    // One metadata enumeration per known directory, no recursive search or per-member
    // payload reads. Files absent from live receipts never become inputs.
    private Dictionary<string, DateTime>? Stamps(string root, string task, string edition, CancellationToken token)
    {
        var stamps = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var folders = inputs.Values.Where(r => owners.GetValueOrDefault(r.RelativePath) == task &&
                r.Identity.EditionId == edition).GroupBy(r => Path.GetDirectoryName(r.RelativePath) ?? "",
                    StringComparer.OrdinalIgnoreCase);
            foreach (var folder in folders)
            {
                token.ThrowIfCancellationRequested();
                var names = folder.ToDictionary(r => Path.GetFileName(r.RelativePath), StringComparer.OrdinalIgnoreCase);
                string path = SafeFiles.Child(root, folder.Key.Length == 0 ? "extract" : "extract/" + folder.Key);
                var dir = new DirectoryInfo(SafeFiles.CheckProjectPath(root, path));
                foreach (var file in dir.EnumerateFiles())
                {
                    token.ThrowIfCancellationRequested();
                    if (!names.Remove(file.Name, out var row)) continue;
                    if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length != row.Bytes) return null;
                    stamps.Add(row.RelativePath, file.LastWriteTimeUtc);
                }
                if (names.Count != 0) return null;
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
        return stamps;
    }
}

namespace BlueBox.Core;

internal static partial class CoStageRecovery
{
    // The publication marker authorizes a lookup, never a recursive delete. Prove the reverse
    // mapping for every file in the exact tree that the desktop will unlink. A current project
    // with the same ID can have lost a patch, or a user may have added unrelated files.
    internal static void VerifyCleanup(string stateRoot, string stage, ProjectSession project,
        IEnumerable<string> relativeFiles, bool verifyContents, CancellationToken token)
    {
        stage = Managed(stateRoot, stage);
        var files = new HashSet<string>(Names);
        foreach (string path in relativeFiles)
        {
            token.ThrowIfCancellationRequested();
            if (!files.Add(path)) throw Invalid();
        }
        if (!files.Remove(FileName) || !files.Remove(PublishedFile)) throw Invalid();
        var marker = Read(stage) ?? throw Invalid();
        var saved = Read(stage, useMarker: false) ?? throw Invalid();
        var compact = saved with { Originals = [], Images = [], AmbiguousVoices = [], Evidence = [], Seal = "" };
        if (saved.PublicationState != "published" || !saved.Diagnosed ||
            !Names.Equals(saved.PublishedProjectPath, project.Root) || saved.PublishedProjectId != project.Document.ProjectId ||
            !Digest(compact).AsSpan().SequenceEqual(Digest(marker with { Seal = "" }))) throw Invalid();
        if (saved.PublishedSnapshotId is { } snapshot &&
            project.Document.CoExtraction?.Patches.Any(p => p.SnapshotId == snapshot) != true) throw Invalid();

        // Only host-defined journals with an exact signed file proof are disposable.
        foreach (var proof in saved.Evidence)
        {
            if (proof.RelativePath is not ("co-extract-manifest.jsonl" or "co-extract-summary.json" or
                "co-compose-manifest.jsonl" or "co-compose-summary.json" or
                "co-script-voice-manifest.jsonl" or "co-script-voice-summary.json") ||
                !files.Remove(proof.RelativePath)) throw Invalid();
            if (verifyContents) Verify(Child(stage, proof.RelativePath), proof.Bytes, proof.Sha256);
        }

        var originals = new Dictionary<string, Original>(Names);
        var images = new Dictionary<string, CoPimgOutput>(Names);
        foreach (var original in saved.Originals)
            if (!originals.TryAdd("extract/" + original.Receipt.RelativePath, original)) throw Invalid();
        foreach (var image in saved.Images)
            if (!images.TryAdd(image.RelativePath, image)) throw Invalid();
        bool signedMembers = !saved.ExternalOnly || originals.Count != 0 || images.Count != 0;
        if (files.Count == 0 || signedMembers && files.Count != originals.Count + images.Count) throw Invalid();
        var formal = new Dictionary<string, AssetRecord>(Names);
        foreach (var asset in project.Assets)
        {
            if (string.IsNullOrEmpty(asset.Name)) continue;
            string name = asset.Name.Replace('\\', '/');
            if (files.Contains(name) && !formal.TryAdd(name, asset)) throw Invalid();
        }

        foreach (string name in files)
        {
            token.ThrowIfCancellationRequested();
            if (!name.StartsWith("extract/", StringComparison.Ordinal) &&
                !name.StartsWith("composed/", StringComparison.Ordinal) &&
                !name.StartsWith("layers/", StringComparison.Ordinal)) throw Invalid();

            CoHxMemberIdentity? identity = null;
            string? digest = null;
            long? bytes = null;
            string kind = "member";
            if (originals.TryGetValue(name, out var original))
            {
                var receipt = original.Receipt;
                if (receipt.Status != "verified") throw Invalid();
                digest = receipt.Sha256;
                bytes = receipt.Bytes;
                identity = receipt.Identity;
                if (original.ExecutableFiltered)
                {
                    if (verifyContents)
                    {
                        string path = Child(stage, name);
                        Verify(path, receipt.Bytes, receipt.Sha256);
                        if (!ExternalMediaProbe.IsExecutable(path, name)) throw Invalid();
                    }
                    continue;
                }
            }
            else if (images.TryGetValue(name, out var image))
            {
                if (!originals.TryGetValue("extract/" + image.Source, out var container)) throw Invalid();
                identity = container.Receipt.Identity;
                digest = image.FileSha256;
                bytes = image.Bytes;
                kind = "derived";
            }
            else if (signedMembers) throw Invalid();

            // Legacy external recovery has no signed member list. It still needs an exact
            // archive-relative name and equal bytes in both files, with no filter exception.
            if (!formal.TryGetValue(name, out var asset) || !CoExtractionPatchSnapshots.IsDigest(asset.Sha256) ||
                digest != null && !Names.Equals(asset.Sha256, digest) ||
                bytes != null && bytes != asset.StoredSize ||
                !saved.ExternalOnly && (identity == null || asset.SourceBinding is not { } binding ||
                    binding.Kind != kind || !Names.Equals(binding.Source, identity.Archive) ||
                    !Names.Equals(binding.SourceSha256, identity.ArchiveSha256)) ||
                string.IsNullOrWhiteSpace(asset.RawPath) || !SafeFiles.Within(asset.RawPath, project.Root))
                throw Invalid();
            if (!verifyContents) continue;
            Verify(Child(stage, name), asset.StoredSize, asset.Sha256);
            Verify(AgentPaths.Input(asset.RawPath, false), asset.StoredSize, asset.Sha256);
        }

        void Verify(string path, long length, string sha256)
        {
            token.ThrowIfCancellationRequested();
            using var stream = File.OpenRead(path);
            if (stream.Length != length || !Names.Equals(SafeFiles.HashStream(stream, token), sha256)) throw Invalid();
        }
    }
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

internal sealed partial class CoTaskCommitBridge
{
    // Only receipt-backed files enter this private v1 staging directory. In particular the task
    // journal, untrusted files dropped next to it, and native worker material never become assets.
    private sealed class Bundle : IDisposable
    {
        private sealed record Proof(string Path, long Bytes, string Digest);
        private sealed record Source(string Digest, CoHxMemberIdentity Identity);
        private static readonly JsonSerializerOptions Compact = new(DataJson.LineOptions)
            { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        private readonly string stage;
        private readonly CoTaskBinding binding;
        private readonly CoCommitBatch batch;
        private readonly CancellationToken token;
        private readonly Dictionary<string, Source> inventory = new(Names);
        private readonly Dictionary<string, Proof> copies = new(Names);
        private readonly Dictionary<string, string> archives = new(Names);
        private readonly List<Proof> originals = [];
        private readonly List<Proof> reused = [];
        private readonly List<DialogueLine> parsed = [];
        private readonly List<CoFailedAudio> audioFailures = [];
        private readonly List<(string Source, string Witness, int Start, int Count)> witnessed = [];
        internal int VerifiedScripts => witnessed.Count;
        private ILookup<string, AssetRecord>? existing;
        private int priorAssets;
        private int priorLines;
        internal readonly List<ExternalAssetInput> Assets = [];
        internal readonly List<ExternalDialogueInput> Rows = [];
        internal string Root { get; }
        internal string Manifest { get; private set; } = "";
        internal long ManifestBytes { get; private set; }
        internal long DialogueBytes { get; private set; }
        internal int SkippedExecutableAssets { get; private set; }
        private readonly List<CoHxMemberIdentity> excluded = [];
        internal CoPackageLedger[] PackageLedger
        {
            get
            {
                var byPackage = excluded.ToLookup(id => (id.Archive, id.ArchiveSha256), id => id.OuterIndex);
                return batch.PackageLedger.Select(p => p.Exclude(byPackage[(p.Archive, p.ArchiveSha256)])).ToArray();
            }
        }
        internal HashSet<string> RejectedAudio { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal int ExpectedAssets => priorAssets + Assets.Count;
        internal int ExpectedLines => priorLines + Rows.Count;

        internal Bundle(string stage, CoTaskBinding binding, CoCommitBatch batch, CancellationToken token)
        {
            this.stage = stage;
            this.binding = binding;
            this.batch = batch;
            this.token = token;
            Root = AgentPaths.Output(SafeFiles.Child(stage, ".intake-" + Guid.NewGuid().ToString("N")), true);
        }

        public void Dispose()
        {
            if (!Directory.Exists(Root)) return;
            try
            {
                SafeFiles.CheckProjectPath(stage, Root);
                AgentPaths.CheckProjectTree(Root, default);
                Directory.Delete(Root, recursive: true);
            }
            catch (Exception e) when (ExternalIntake.IsInputFailure(e))
            {
                // Do not mask the primary failure. The caller reports partial-cleanup for a retained directory.
            }
        }

        internal void Prepare(string? project, long snapshotBytes)
        {
            if (project != null)
            {
                var old = ProjectRepository.OpenPatchAssets(project, token);
                existing = old.Assets.ToLookup(a => a.Name.Replace('\\', '/'), Names);
                priorAssets = old.Assets.Count;
                priorLines = old.Document.DialogueCount;
            }
            var authorized = binding.Packages.Values.Select(Path.GetFullPath).ToHashSet(Names);
            var members = new Dictionary<string, CoHxReceipt>(Names);
            foreach (var row in batch.Members)
            {
                token.ThrowIfCancellationRequested();
                var id = row.Identity;
                var path = AgentPaths.SourceMember(binding.SourceRoot, id.Archive, false);
                if (row.Status != "verified" || !authorized.Contains(path) ||
                    binding.HxPlan != null && id.EditionId != binding.HxPlan.EditionId ||
                    !Xp3HxNameResolver.IsSafePath(row.RelativePath) ||
                    !archives.TryAdd(path, id.ArchiveSha256) && archives[path] != id.ArchiveSha256)
                    throw new Refused("source-mismatch");
                if (!members.TryAdd(row.RelativePath, row)) throw new Refused("duplicate-asset");
                Map("extract/" + row.RelativePath, row.Bytes, row.Sha256, id, "member", "extract-hxv4");
            }
            foreach (var image in batch.Images)
            {
                token.ThrowIfCancellationRequested();
                if (image.Kind is not ("layers" or "composed") ||
                    !image.RelativePath.StartsWith(image.Kind + "/", StringComparison.Ordinal) ||
                    !members.TryGetValue(image.Source, out var container) ||
                    image.Kind == "composed" && image.Proof?.FileSha256 != image.FileSha256)
                    throw new Refused("unverified-image");
                Map(image.RelativePath, image.Bytes, image.FileSha256, container.Identity, "derived", "compose-pimg");
            }
            var io = CoCommitIo.Current!;
            io.PlanAdmitted(batch.Audit?.Lines ?? [], snapshotBytes);
            io.Phase("bundle-prepare");
            io.Bind(Root);
            Directory.CreateDirectory(Root);
            if (batch.Audit != null) PrepareScripts(batch.Audit, members);
            if (Assets.Count == 0 && Rows.Count == 0) throw new Refused("no-new-assets");
            WriteManifest(project != null);
        }

        private void Map(string name, long length, string digest, CoHxMemberIdentity identity, string kind, string tool)
        {
            string path = AgentPaths.SourceMember(stage, name, false);
            var info = new FileInfo(path);
            if (length < 0 || !info.Exists || info.Length != length) throw new Refused("input-changed");
            originals.Add(new(path, length, digest));
            if (ExternalMediaProbe.IsExecutable(path, name))
            {
                // Exclusions still need a valid receipt, even for a batch with no importable members.
                if (Capture(path).Digest != digest) throw new Refused("input-changed");
                if (kind == "member") excluded.Add(identity);
                SkippedExecutableAssets++;
                return;
            }
            if (!Admit(name, digest, identity, kind, tool)) return;
            CoCommitIo.Current!.Add(name, length, digest);
        }

        private bool Admit(string name, string digest, CoHxMemberIdentity identity, string kind, string tool)
        {
            if (!inventory.TryAdd(name, new(digest, identity))) throw new Refused("duplicate-asset");
            if (existing != null)
            {
                var matches = existing[name].Take(2).ToArray();
                if (matches.Length > 0)
                {
                    var asset = matches[0];
                    if (matches.Length != 1 || asset.Sha256 != digest || asset.SourceBinding?.SourceSha256 != identity.ArchiveSha256 ||
                        asset.SourceBinding.Kind != kind ||
                        !Names.Equals(asset.SourceBinding.Source, identity.Archive))
                        throw new Refused("asset-conflict");
                    reused.Add(new(asset.RawPath, asset.StoredSize, digest));
                    return false;
                }
            }
            CoIntakeLimits.CheckAssets(Assets.Count + 1L);
            Assets.Add(new(name, Evidence: $"{tool} #{identity.OuterIndex} sha256={digest}",
                Package: identity.Archive, SourcePackage: identity.Archive, SourceKind: kind,
                TextRole: tool == "audit-scripts-voices" ? "script" : null));
            return true;
        }

        // The strict public v1 input only accepts literal text at a 1-based line in a verified
        // readable asset. Keep every compiled original and create one deterministic witness per
        // script. Its package/hash, source line and expanded offset are preserved with the row.
        private void PrepareScripts(CoScriptVoiceResult audit, Dictionary<string, CoHxReceipt> members)
        {
            var scripts = audit.ScriptPaths.ToHashSet(Names);
            var playable = audit.PlayablePaths.ToHashSet(Names);
            var counts = DialogueLineCounts.From(audit.Lines, token);
            if (audit.Summary.Status != "verified" || counts.BodyLines + counts.PatchOnlyLines == 0 && counts.ChoiceLines > 0 ||
                counts.BodyLines != audit.Summary.MainDialogueCount + audit.Summary.ExternalDialogueCount ||
                counts.ChoiceLines != audit.Summary.ChoiceCount ||
                counts.PatchOnlyLines != audit.Summary.PatchDialogueCount || audit.Lines.Length != audit.Summary.LocatedLines)
                throw new Refused("script-body-missing");
            foreach (var proof in audit.Scripts)
                if (!members.TryGetValue(proof.RelativePath, out var row) || row.Sha256 != proof.Sha256 ||
                    row.Identity.Archive != proof.Archive) throw new Refused("script-source-changed");
            foreach (var proof in audit.Audio)
            {
                if (!members.TryGetValue(proof.RelativePath, out var row) || row.Sha256 != proof.Sha256)
                    throw new Refused("audio-source-changed");
                if (proof.Status == "audio-decode-failed")
                {
                    RejectedAudio.Add(proof.Sha256);
                    audioFailures.Add(new("extract/" + row.RelativePath, row.Sha256, proof.DecodeStage, proof.Codec,
                        proof.DeclaredFrames, proof.DecodedFrames, proof.FailureReason));
                }
            }
            var parsedSources = audit.Scripts.Where(s => s.Format is "kag" or "psb-scenario")
                .Select(s => s.RelativePath).ToHashSet(Names);
            foreach (var group in audit.Lines.GroupBy(l => l.SourceScript, Names))
            {
                token.ThrowIfCancellationRequested();
                if (!scripts.Contains(group.Key) || !members.TryGetValue(group.Key, out var source) ||
                    !inventory.ContainsKey("extract/" + group.Key) ||
                    audit.Scripts.Length != 0 && !parsedSources.Contains(group.Key))
                    throw new Refused("missing-script");
                string layer = CoScriptVoiceStage.LayerFor(source.Identity.Archive);
                var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                    source.Identity.ArchiveSha256 + "/" + source.Identity.OuterIndex + "/" + group.Key)));
                string name = "w/" + key[..20] + ".txt";
                string file = AgentPaths.SourceMember(Root, name, false);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                var lines = new List<ExternalDialogueInput>();
                using (var output = new StreamWriter(new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None),
                    new UTF8Encoding(false, true)))
                {
                    foreach (var line in group)
                    {
                        token.ThrowIfCancellationRequested();
                        if (line.SourceLine < 1 || line.ScriptOffset < 0 || string.IsNullOrWhiteSpace(line.SourceScope) ||
                            (line.SourceLayer ?? "main") != layer ||
                            line.PatchOnly != (layer == "patch" && line.IsStoryText && line.Kind != "choice"))
                            throw new Refused("source-mismatch");
                        string? voice = null;
                        // v1 has one slot. For a multi-call, retain the full list only on the
                        // private side and verify every claim in VerifyPublication.
                        if (line.VoicePaths.Count > 256) throw new Refused("unverified-voice");
                        foreach (string path in line.VoicePaths)
                        {
                            if (!playable.Contains(path) || !members.ContainsKey(path) || !inventory.ContainsKey("extract/" + path))
                                throw new Refused("unverified-voice");
                            if (line.VoicePaths.Count == 1) voice = "extract/" + path;
                        }
                        string text = line.Original.ReplaceLineEndings("\n");
                        string raw = text.Replace("\n", @"\n", StringComparison.Ordinal);
                        output.WriteLine($"{line.SourceLine}\t{line.ScriptOffset}\t{raw}");
                        lines.Add(new(name, lines.Count + 1, Empty(line.Speaker), text, Empty(line.Translation),
                            line.Kind, voice, null, raw == text ? null : raw));
                    }
                }
                var proof = Capture(file);
                if (Admit(name, proof.Digest, source.Identity, "derived", "audit-scripts-voices"))
                {
                    copies.Add(name, proof);
                    if (parsedSources.Contains(group.Key))
                        witnessed.Add(("extract/" + group.Key, name, parsed.Count, lines.Count));
                    Rows.AddRange(lines);
                    parsed.AddRange(group);
                }
                else File.Delete(file); // An already imported script must not duplicate its dialogue.
            }
            static string? Empty(string value) => string.IsNullOrEmpty(value) ? null : value;
        }

        private void WriteManifest(bool patch)
        {
            const string dialogue = "lines.jsonl";
            var provenance = new CoExtractionProvenance("BlueBox", "C-07", "Pending verification", DateTimeOffset.UtcNow);
            if (!patch && Rows.Count > 0)
            {
                string file = AgentPaths.SourceMember(Root, dialogue, false);
                using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    foreach (var row in Rows)
                    {
                        token.ThrowIfCancellationRequested();
                        JsonSerializer.Serialize(stream, row, Compact);
                        stream.WriteByte(10);
                        CoIntakeLimits.CheckDialogue(stream.Position);
                    }
                var proof = Capture(file);
                DialogueBytes = proof.Bytes;
                copies.Add(dialogue, proof);
            }
            string name = patch ? "patch-manifest.json" : ExternalIngest.ManifestName;
            Manifest = AgentPaths.SourceMember(Root, name, false);
            using (var stream = new FileStream(Manifest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (patch)
                    JsonSerializer.Serialize(stream, new { schemaVersion = 1, provenance, addAssets = Assets, addDialogue = Rows }, Compact);
                else
                    JsonSerializer.Serialize(stream, new
                    {
                        schemaVersion = 1, title = Path.GetFileName(binding.SourceRoot), engine = "Kirikiri / XP3",
                        sourceRoot = binding.SourceRoot, provenance, dialogue = Rows.Count > 0 ? dialogue : null,
                        assetHints = Assets.ToDictionary(a => a.Path,
                            a => new { a.Package, a.SourcePackage, a.SourceKind, a.Evidence, a.TextRole }, Names)
                    }, Compact);
                CoIntakeLimits.CheckManifest(stream.Length, patch);
            }
            var manifest = Capture(Manifest);
            ManifestBytes = manifest.Bytes;
            copies.Add(name, manifest);
        }

        private Proof Capture(string path)
        {
            using var stream = File.OpenRead(path);
            return new(path, stream.Length, SafeFiles.HashStream(stream, token));
        }

        internal void Verify()
        {
            foreach (var (file, digest) in archives)
            {
                using var source = File.OpenRead(AgentPaths.Input(file, false));
                if (SafeFiles.HashStream(source, token) != digest) throw new Refused("source-mismatch");
            }
            foreach (var proof in reused) CheckFile(binding.ProjectRoot, proof);
            foreach (var proof in originals.Concat(copies.Values)) CheckFile(stage, proof);

            void CheckFile(string root, Proof proof)
            {
                token.ThrowIfCancellationRequested();
                using var input = File.OpenRead(SafeFiles.CheckProjectPath(root, proof.Path));
                if (input.Length != proof.Bytes || SafeFiles.HashStream(input, token) != proof.Digest)
                    throw new Refused("input-changed");
            }
        }

        // Runs after the final copy but before the atomic directory move / publication of a snapshot.
        internal void VerifyPublication(ProjectSession project, CoExtractionProject.VoiceProofCache verified)
        {
            token.ThrowIfCancellationRequested();
            if (project.Assets.Count != ExpectedAssets || project.Lines.Count != ExpectedLines)
                throw new Refused("incomplete-intake");
            if (project.Document.Engine is "Kirikiri" or "kirikiri")
                project.Document.Engine = "Kirikiri / XP3";
            var io = CoCommitIo.Current;
            io?.Phase("intake-verify", Assets.Count + parsed.Count + witnessed.Count);
            var published = project.Assets.Skip(priorAssets).ToDictionary(a => a.Name, Names);
            foreach (var output in batch.Images)
            {
                if (output.Kind != "composed" || !published.TryGetValue(output.RelativePath, out var image)) continue;
                string path = "extract/" + output.Source;
                var source = published.GetValueOrDefault(path) ?? existing?[path].SingleOrDefault();
                if (source != null && source.Sha256 == output.ContainerSha256 && image.Sha256 == output.FileSha256 &&
                    output.StackLayerIds.Length > 0)
                    image.CgImageProof = ProjectCgImageProof.Create(image, source, output.StackLayerIds, resumed: false);
            }
            foreach (var hint in Assets)
            {
                var expected = inventory[hint.Path];
                if (!published.TryGetValue(hint.Path, out var asset) || asset.Sha256 != expected.Digest ||
                    asset.SourceBinding?.SourceSha256 != expected.Identity.ArchiveSha256 ||
                    !Names.Equals(asset.SourceBinding.Source, expected.Identity.Archive) ||
                    asset.SourceBinding.Kind != hint.SourceKind)
                    throw new Refused("source-mismatch");
                io?.Advance();
            }
            // Only trusted receipt names may bind a PBD layer. Never parse collision suffixes
            // or infer an original name from the order of anonymous files on disk.
            foreach (var row in batch.Members)
            {
                token.ThrowIfCancellationRequested();
                if (!published.TryGetValue("extract/" + row.RelativePath, out var asset) ||
                    asset.Kind != "image" && asset.ExternalMediaFormat != "pbd") continue;
                asset.KirikiriStandMemberName = CoPimgStage.TrustedLogicalName(row)
                    ? row.Collision ? row.OriginalResolvedPath : row.RelativePath
                    : "";
            }
            ILookup<string, AssetRecord>? audio = null;
            for (int i = 0; i < parsed.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var source = parsed[i];
                var imported = project.Lines[priorLines + i];
                if (imported.ExternalSource is not { } proof || imported.Kind != source.Kind ||
                    imported.Translation != source.Translation ||
                    imported.Original != Rows[i].Original || imported.SourceLine != Rows[i].SourceLine ||
                    imported.Speaker != source.Speaker || imported.VoicePaths.Count != (source.VoicePaths.Count == 1 ? 1 : 0) ||
                    imported.VoicePaths.Count != 0 && imported.ExternalVoiceSha256 != inventory[Rows[i].VoiceRelativePath!].Digest)
                    throw new Refused("dialogue-mismatch");
                imported.ExternalSource = proof with { Evidence =
                    $"extract/{source.SourceScript} #{source.SourceLine} @{source.ScriptOffset}" };
                imported.SourceScope = source.SourceScope;
                imported.ScriptOffset = source.ScriptOffset;
                imported.TextId = source.TextId;
                imported.SourceLayer = source.SourceLayer;
                imported.StorySourceArchive = StorySources.ArchiveName(inventory["extract/" + source.SourceScript].Identity.Archive);
                imported.PatchOnly = source.PatchOnly;
                imported.OriginalLanguage = source.OriginalLanguage;
                imported.ScriptVariants = source.ScriptVariants;
                imported.PsbReference = source.PsbReference;
                if (source.VoicePaths.Count > 1)
                {
                    audio ??= project.Assets.Where(a => a.Kind == "audio").ToLookup(a => a.Name.Replace('\\', '/'), Names);
                    var tracks = new List<AssetRecord>(source.VoicePaths.Count);
                    foreach (string path in source.VoicePaths)
                    {
                        string name = "extract/" + path;
                        var matches = audio[name];
                        if (matches.Count() != 1 || matches.First() is not { } track || track.Sha256 != inventory[name].Digest)
                            throw new Refused("unverified-voice");
                        tracks.Add(track);
                    }
                    if (!CoExtractionProject.BindTracks(project, imported, tracks, token, verified))
                        throw new Refused("unverified-voice");
                }
                imported.VoiceName = source.VoiceName;
                if (source.VoicePaths.Count == 0) imported.VoiceStatus = source.VoiceStatus;
                if (!string.IsNullOrEmpty(source.VoiceEvidence)) imported.VoiceEvidence = source.VoiceEvidence;
                io?.Advance();
            }
            // Only the private, receipt-backed path can create these proofs. An append attests
            // its own rows without upgrading the origin of an existing project.
            var origin = project.Document.CoExtraction ??= new() { Origin = "patch" };
            var prior = origin.HostEvidence;
            var scripts = new List<CoHostScript>(prior?.Scripts ?? []);
            foreach (var item in witnessed)
            {
                token.ThrowIfCancellationRequested();
                var source = published.GetValueOrDefault(item.Source) ?? existing?[item.Source].Single()
                    ?? throw new Refused("missing-script");
                var witness = published[item.Witness];
                scripts.Add(new(source.Id, source.Sha256, witness.Id, witness.Sha256, item.Count,
                    HostScriptAudit.RowHash(project.Lines.GetRange(priorLines + item.Start, item.Count), token)));
                io?.Advance();
            }
            var evidence = new CoHostEvidence((prior?.AudioFailures ?? []).Concat(audioFailures)
                    .DistinctBy(f => (f.RelativePath, f.Sha256)).ToArray(),
                prior?.CgCoverage ?? batch.CgCoverage, scripts.ToArray());
            evidence = ProjectCgPatch.MergeLedger(evidence, prior, PackageLedger, batch.Members);
            evidence = evidence with
            {
                PendingCgSources = existing == null ? ProjectCgSelection.Capture(batch, published) : prior?.PendingCgSources
            };
            origin.HostEvidence = existing == null ? evidence :
                ProjectCgPatch.Append(project.Root, evidence, prior, batch, published);
            if (existing == null && batch.CgCoverage != null)
                ProjectCgResumeService.PersistInitial(project, batch, token);
        }
    }
}

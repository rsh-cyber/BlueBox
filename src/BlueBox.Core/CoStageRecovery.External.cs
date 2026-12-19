using System.Text.Json;

namespace BlueBox.Core;

internal static partial class CoStageRecovery
{
    // An unsealed journal can veto an import. It can never supply paths, source bindings,
    // dialogue, playback claims, aliases or authority to call the host verification hook.
    private static void CheckLegacy(string stage, Dictionary<string, FileProof> files, CancellationToken token)
    {
        foreach (var path in Directory.EnumerateFiles(stage, "*.jsonl"))
        {
            string name = Path.GetFileName(path);
            if (name is not ("co-extract-manifest.jsonl" or "co-compose-manifest.jsonl" or "co-script-voice-manifest.jsonl"))
                throw Invalid();
            using var stream = File.OpenRead(Child(stage, name));
            if (stream.Length is 0 or > (512L << 20)) throw Invalid();
            foreach (var row in Rows(stream))
            {
                token.ThrowIfCancellationRequested();
                using var json = JsonDocument.Parse(row,
                    new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 32 });
                var entry = json.RootElement;
                if (name == "co-extract-manifest.jsonl")
                {
                    var receipt = entry.Deserialize<CoHxReceipt>(Json) ?? throw Invalid();
                    if (receipt.Identity?.ArchiveSha256 is not { Length: 64 } ||
                        receipt.Status is not ("verified" or "skipped-existing" or "adler-mismatch" or "unresolved-mapping" or
                        "budget-exceeded" or "disk-space-low" or "cancelled" or "io-error" or "corrupt-segment" or
                        "truncated" or "input-changed" or "size-mismatch")) throw Invalid();
                    if (receipt.Status is "verified" or "skipped-existing")
                    {
                        if (receipt.Identity.ExpectedAdler32 != receipt.ActualAdler32 ||
                            !files.TryGetValue("extract/" + receipt.RelativePath, out var proof) ||
                            proof.Bytes != receipt.Bytes || proof.Sha256 != receipt.Sha256) throw Invalid();
                    }
                }
                else
                {
                    if (!entry.TryGetProperty("kind", out var kind) || !entry.TryGetProperty("data", out var data) ||
                        data.ValueKind != JsonValueKind.Object || !data.EnumerateObject().Any()) throw Invalid();
                    if (name == "co-script-voice-manifest.jsonl")
                    {
                        switch (kind.GetString())
                        {
                            case "script" or "audio":
                                if (!data.TryGetProperty("relativePath", out var relative) ||
                                    !data.TryGetProperty("sha256", out var hash) ||
                                    !files.TryGetValue("extract/" + relative.GetString(), out var asset) ||
                                    asset.Sha256 != hash.GetString()) throw Invalid();
                                break;
                            case "line":
                                if (!data.TryGetProperty("sourceScript", out var script) ||
                                    !files.ContainsKey("extract/" + script.GetString()) ||
                                    !data.TryGetProperty("sourceLine", out var line) || line.GetInt32() < 1) throw Invalid();
                                break;
                            case "summary" when data.TryGetProperty("status", out _): break;
                            default: throw Invalid();
                        }
                        continue;
                    }
                    if (kind.GetString() is not ("summary" or "non-pimg" or "container" or "layer" or "plan" or
                        "catalog-source" or "catalog-format" or "catalog-definition" or "catalog" or "unresolved" or
                        "composed" or "exported-layer" or "skipped-existing" or "skipped-layer")) throw Invalid();
                    if (name == "co-compose-manifest.jsonl" &&
                        kind.GetString() is "composed" or "exported-layer" or "skipped-existing" or "skipped-layer")
                    {
                        var image = data.Deserialize<CoPimgOutput>(Json) ?? throw Invalid();
                        if (!files.TryGetValue(image.RelativePath, out var proof) || proof.Bytes != image.Bytes ||
                            proof.Sha256 != image.FileSha256) throw Invalid();
                    }
                }
            }
        }

        static IEnumerable<ReadOnlyMemory<byte>> Rows(Stream stream)
        {
            byte[] buffer = new byte[65536];
            using var row = new MemoryStream();
            int count;
            while ((count = stream.Read(buffer, 0, buffer.Length)) != 0)
            {
                int start = 0;
                while (start < count)
                {
                    int end = Array.IndexOf(buffer, (byte)10, start, count - start);
                    row.Write(buffer, start, (end < 0 ? count : end) - start);
                    if (row.Length > 2 << 20) throw Invalid();
                    if (end < 0) break;
                    yield return row.GetBuffer().AsMemory(0, (int)row.Length);
                    row.SetLength(0);
                    start = end + 1;
                }
            }
            if (row.Length != 0) throw Invalid();
        }
    }

    private static CoHxCommitSummary ImportExternal(string stateRoot, string stage, string target, Checkpoint? saved,
        HashSet<string> files, Action<ProjectSession> register, CancellationToken token,
        Dictionary<string, FileProof>? expected = null)
    {
        CoCommitIo? io = null;
        CoHxCommitSummary? written = null;
        try
        {
            io = CoCommitIo.EnterExternal(stage, target, token);
            using var owner = ProjectMutationGate.Enter(target, token);
            if (expected == null)
            {
                expected = new(Names);
                foreach (string relative in files)
                {
                    token.ThrowIfCancellationRequested();
                    using var file = File.OpenRead(Child(stage, relative));
                    expected.Add(relative, new(relative, file.Length, SafeFiles.HashStream(file, token)));
                }
                CheckLegacy(stage, expected, token);
            }

            var admitted = new Dictionary<string, FileProof>(Names);
            foreach (var (name, proof) in expected)
            {
                token.ThrowIfCancellationRequested();
                if (!ExternalMediaProbe.IsExecutable(Child(stage, name), name)) admitted.Add(name, proof);
            }
            if (admitted.Count == 0) throw Invalid();
            var assets = admitted.Keys.Order(Names).Select(name => new ExternalAssetInput(name)).ToArray();
            var plan = new ExternalIngest.Plan(stage, target, null, null, null, "暂存外部恢复", "外部导入",
                null, assets, null, [], null, null, OrganizeRules.Load(stateRoot, target, null), false, false,
                [], DialogueChecks.Review(stage, assets, [], [], "", "", token));
            if (!plan.Review.CanProceed) throw Invalid();

            saved ??= new Checkpoint(1, Path.GetFileName(stage), "", "", [], null, CoWritePolicy.CreateProject,
                true, "", "", [], [], [], Evidence(stage, token), null);
            // An external import must never promote its self-computed hashes into host receipts.
            var publish = saved with { ExternalOnly = true, RegisterOnSuccess = true, PendingTarget = target };
            Save(stage, saved.Originals.Length > 0 ? saved with { PendingTarget = target } : publish);
            var result = ExternalIngest.Run(plan, null, token, strict: true, verifyExternal: project =>
            {
                // The disposable staging directory is not an original game or a library dependency.
                project.Document.SourceRoot = SafeFiles.Child(target, "资源");
                if (project.Assets.Count != admitted.Count || project.Lines.Count != 0 ||
                    !files.SetEquals(Inventory(stage, token)) ||
                    !saved.Evidence.SequenceEqual(Evidence(stage, token))) throw Invalid();
                var imported = project.Assets.ToDictionary(a => a.Name.Replace('\\', '/'), Names);
                foreach (var (name, proof) in admitted)
                    if (!imported.TryGetValue(name, out var asset) || proof.Bytes != asset.StoredSize ||
                        proof.Sha256 != asset.Sha256) throw Invalid();
            });
            written = new("verifying-publication", result.Project.Document.ProjectId, 0, 0, 0, null, true, false)
            {
                AddedAssets = admitted.Count, SkippedExecutableAssets = files.Count - admitted.Count,
                PreflightPassed = true, PreflightState = "passed", Volumes = io.Volumes, CleanupState = io.Cleanup
            };
            io.Phase("reopen-verify");
            var reopened = ProjectRepository.Open(target, token);
            if (reopened.Document.ProjectId != written.ProjectId || reopened.Assets.Count != admitted.Count ||
                reopened.Document.CoExtraction?.IntakeVerification != "external-unverified") throw Invalid();
            _ = AgentProjectDiagnostics.Diagnose(reopened, 3, token, stateRoot, summary: true);
            written = written with { Diagnosed = true, Assets = admitted.Count, Status = "registration-pending" };
            written = Published(stage, publish, target, written);
            if (written.Status == "checkpoint-failed") return written;
            io.Phase("register");
            register(reopened);
            written = written with { Registered = true, Status = "completed" };
            return Published(stage, publish, target, written);
        }
        catch (Exception ex) when (Recoverable(ex))
        {
            if (written == null || io == null) return CoCommitIo.FailedExternal(ex);
            return written.Failed(io.Step, CoCommitIo.Category(ex, io.Step), io);
        }
        finally { io?.Dispose(); }
    }
}

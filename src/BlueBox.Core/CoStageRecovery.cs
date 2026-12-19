using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace BlueBox.Core;

internal static partial class CoStageRecovery
{
    // Offline PNG previews only. CoCommitIo still charges each file and enforces the free-space reserve.
    internal static (long Bytes, int Files) HostPreviewBudget => (2L << 30, 10000);

    private static bool Recoverable(Exception ex) => ex is IOException or UnauthorizedAccessException or
        InvalidDataException or JsonException or ArgumentException or InvalidOperationException or FormatException or
        NotSupportedException or CryptographicException or OverflowException or TimeoutException or OperationCanceledException;

    private static CoHxCommitSummary Refuse(string status) => new(status, "", 0, 0, 0, null, false, false);

    internal static CoHxCommitSummary Restore(string stateRoot, string stage, string target, bool external,
        Action<ProjectSession> registerProject, CancellationToken token)
    {
        try
        {
            stage = Managed(stateRoot, stage);
            using var guard = ProjectMutationGate.Enter(stage, token);
            using var pins = new RecoveryPins();
            pins.Hold(stage);
            var saved = Read(stage);
            if (saved?.PublicationState == "published")
                return ResumePublished(stage, saved, registerProject, token);
            if (saved == null && !IsLegacy(stage)) throw Invalid();
            if (saved is { PendingTarget.Length: > 0 } &&
                File.Exists(Child(saved.PendingTarget, CoExtractionPatchSnapshots.ProjectIndex)))
                return Refuse("publication-needs-review");

            if (!Path.IsPathFullyQualified(target) || target.StartsWith(@"\\", StringComparison.Ordinal)) throw Invalid();
            target = AgentPaths.Output(target, true);
            AgentPaths.KeepDisjoint(target, Path.Combine(stateRoot, "Data"));
            if (saved != null)
            {
                if (saved.SourceRoot.Length != 0) AgentPaths.KeepDisjoint(target, saved.SourceRoot);
                if (saved.ProjectRoot.Length != 0) AgentPaths.KeepDisjoint(target, saved.ProjectRoot);
            }
            if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any()) throw Invalid();
            AgentPaths.CheckProjectTree(stage, token);
            var files = Inventory(stage, token);
            if (saved == null)
            {
                if (!external) return Refuse("external-required");
                return ImportExternal(stateRoot, stage, target, null, files, registerProject, token);
            }
            if (!saved.Evidence.SequenceEqual(Evidence(stage, token))) throw Invalid();
            if (saved.ExternalOnly && saved.Originals.Length == 0)
                return external ? ImportExternal(stateRoot, stage, target, saved, files, registerProject, token)
                    : Refuse("external-required");

            // The earlier batch is not proof of the bytes present now. Reopen all packages,
            // including authorized packages with no accepted member. Never execute the component.
            using var sources = new Sources();
            bool trusted = sources.Check(saved, token);
            var expected = new Dictionary<string, FileProof>(Names);
            foreach (var original in saved.Originals)
            {
                var row = original.Receipt;
                if (row.Status != "verified" || row.Identity.EditionId != saved.EditionId ||
                    row.ActualAdler32 != row.Identity.ExpectedAdler32) throw Invalid();
                string relative = "extract/" + row.RelativePath;
                expected.Add(relative, new(relative, row.Bytes, row.Sha256));
            }
            foreach (var image in saved.Images)
                expected.Add(image.RelativePath, new(image.RelativePath, image.Bytes, image.FileSha256));
            if (expected.Count == 0 || files.Count != expected.Count || !files.SetEquals(expected.Keys)) throw Invalid();
            foreach (var item in expected.Values)
            {
                token.ThrowIfCancellationRequested();
                // The fresh audit below independently opens and rehashes every extract/ member.
                if (trusted && !external && item.RelativePath.StartsWith("extract/", StringComparison.Ordinal)) continue;
                using var input = File.OpenRead(Child(stage, item.RelativePath));
                if (item.Bytes != input.Length || item.Sha256 != SafeFiles.HashStream(input, token)) throw Invalid();
            }
            if (!trusted && !external) return Refuse("external-required");
            if (external)
                return ImportExternal(stateRoot, stage, target, saved, files, registerProject, token, expected);

            var rows = saved.Originals.Select(o => o.Receipt).ToArray();
            // Rebuild only from signed physical rows and a freshly verified map. An alias is never a path grant.
            if (saved.Originals.FirstOrDefault(o => o.ResolvedAlias != null)?.ResolvedAlias is { } first)
            {
                var aliases = CoPimgStage.ResolveAliases(stage, rows, first.SourcePath, token);
                foreach (var original in saved.Originals)
                    if (original.ResolvedAlias != aliases.GetValueOrDefault(original.Receipt.Identity)) throw Invalid();
            }
            var names = CoScriptVoiceStage.VoiceNames.Rehydrate(saved.Originals, saved.AmbiguousVoices);
            // An earlier signed script audit commits to exact bindings (including unresolved ones).
            // Reconstruct aliases only for a checkpoint taken before a complete audit.
            if (saved.Scripts == null)
                foreach (var package in saved.PackageLedger ?? [])
                    if (package.VerifiedCount == package.TargetCount)
                        names.ObserveFull(package.Archive, package.ArchiveSha256, package.TargetCount);
            var audit = CoScriptVoiceStage.Audit(stage, rows, null, null, token, publish: false, voiceNames: names);
            if (audit.Summary.Status != "verified" || saved.Scripts != null && saved.Scripts != Summarize(audit))
                throw Invalid();
            var binding = new CoTaskBinding("scan", saved.TaskId, "", target, saved.SourceRoot, 0,
                "host-recovery", "", stage, saved.AllowedPackages.ToDictionary(p => p.PackageId, p => p.Path),
                [], new(TimeSpan.Zero, 0, 0, 0, 0));
            var bridge = new CoTaskCommitBridge(stateRoot, registerProject)
            {
                AfterPreflight = () =>
                {
                    if (!saved.Evidence.SequenceEqual(Evidence(stage, token)) ||
                        !files.SetEquals(Inventory(stage, token))) throw Invalid();
                }
            };
            // A confirmed new target never implicitly grants patch, session or game-code privileges.
            Save(stage, saved with { PendingTarget = target });
            var receipt = bridge.Finish(binding, CoWritePolicy.CreateProject, true,
                new(rows, saved.Images, audit) { PreviewAllowance = HostPreviewBudget, CgCoverage = saved.CgCoverage, PackageLedger = saved.PackageLedger ?? [] }, token);
            return Published(stage, saved with { RegisterOnSuccess = true }, target, receipt);
        }
        catch (Exception ex) when (Recoverable(ex))
        {
            string category = ex is CryptographicException or FormatException or DirectoryNotFoundException
                ? "verification-failed" : CoCommitIo.Category(ex, "preflight");
            return Refuse(category).Failed("preflight", category);
        }
    }

    // Only an explicitly requested recovery takes leases. Inspect remains a pure read.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare sharing,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    private sealed class RecoveryPins : IDisposable
    {
        private readonly List<IDisposable> held = [];

        internal void Hold(string stage)
        {
            if (!OperatingSystem.IsWindows()) throw Invalid();
            const uint backupSemantics = 0x02000000, openReparse = 0x00200000;
            var parents = new Stack<string>();
            for (string? path = stage; path != null && parents.Count < 4; path = Path.GetDirectoryName(path))
                parents.Push(path);
            foreach (string parent in parents)
            {
                var pin = CreateFileW(parent, 0x80, FileShare.ReadWrite, IntPtr.Zero, FileMode.Open,
                    backupSemantics | openReparse, IntPtr.Zero);
                held.Add(pin);
                if (pin.IsInvalid || (File.GetAttributes(parent) & (FileAttributes.Directory |
                    FileAttributes.ReparsePoint)) != FileAttributes.Directory) throw Invalid();
            }
            if (Directory.EnumerateFiles(stage, HostLease).Any()) throw Invalid();
            // Lock only evidence. The checkpoint itself must remain atomically replaceable.
            foreach (string path in Directory.EnumerateFiles(stage))
            {
                string name = Path.GetFileName(path);
                if (!IsEvidence(name)) continue;
                if (held.Count > 36) throw Invalid();
                held.Add(File.OpenRead(Child(stage, name)));
            }
        }

        public void Dispose()
        {
            for (int i = held.Count - 1; i >= 0; i--) held[i].Dispose();
        }
    }

    private static HashSet<string> Inventory(string stage, CancellationToken token)
    {
        var files = new HashSet<string>(Names);
        foreach (var name in new[] { "extract", "composed", "layers" })
        {
            string folder = Child(stage, name);
            if (!Directory.Exists(folder)) continue;
            foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                token.ThrowIfCancellationRequested();
                string relative = Path.GetRelativePath(stage, path).Replace('\\', '/');
                if (!Names.Equals(Child(stage, relative), path) || !files.Add(relative) ||
                    Path.GetFileName(path).Equals("bluebox.project.json", StringComparison.OrdinalIgnoreCase))
                    throw Invalid();
                CoIntakeLimits.CheckAssets(files.Count);
            }
        }
        if (files.Count == 0) throw Invalid();
        return files;
    }

    private sealed class Sources : IDisposable
    {
        private readonly List<FileStream> leases = [];
        internal bool Check(Checkpoint saved, CancellationToken token)
        {
            if (saved.Component == null || saved.AllowedPackages.Length == 0) throw Invalid();
            foreach (var package in saved.AllowedPackages.Append(saved.Component))
            {
                token.ThrowIfCancellationRequested();
                if (!SafeFiles.Within(package.Path, saved.SourceRoot)) throw Invalid();
                string path = AgentPaths.Output(package.Path, false);
                if (!File.Exists(path)) return false;
                var input = File.OpenRead(path);
                leases.Add(input);
                if (SafeFiles.HashStream(input, token) != package.Sha256) return false;
            }
            return true;
        }

        public void Dispose()
        {
            foreach (var input in leases) input.Dispose();
        }
    }

    private static CoHxCommitSummary ResumePublished(string stage, Checkpoint saved,
        Action<ProjectSession> register, CancellationToken token)
    {
        if (!saved.Diagnosed) return Refuse("publication-needs-review");
        if (saved.Registered || !saved.RegisterOnSuccess)
            return new("already-published", saved.PublishedProjectId, 0, 0, 0, null, true, saved.Registered);
        string path = AgentPaths.Input(saved.PublishedProjectPath, true);
        using var transaction = ProjectMutationGate.Enter(path, token);
        var project = ProjectRepository.Open(path, token);
        if (project.Document.ProjectId != saved.PublishedProjectId) throw Invalid();
        var result = new CoHxCommitSummary("registration-pending", saved.PublishedProjectId, project.Assets.Count,
            project.Lines.Count, project.Lines.Count(l => l.VoicePaths.Count != 0), null, true, false)
            { Diagnosed = true, PreflightPassed = true, PreflightState = "passed" };
        try { register(project); }
        catch (Exception ex) when (Recoverable(ex)) { return result.Failed("register", CoCommitIo.Category(ex, "register")); }
        result = result with { Registered = true, Status = "completed" };
        return Published(stage, saved, path, result);
    }
}

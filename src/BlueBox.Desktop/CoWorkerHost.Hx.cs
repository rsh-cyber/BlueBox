using System.IO;
using System.Security.Cryptography;
using BlueBox.Core;

namespace BlueBox.Desktop;

internal sealed partial class CoWorkerHost : ICoPimgExecutor
{
    private CoPimgStage pimgStage = new();
    internal CoPimgLimits? CompositionLimits { get; init; }
    internal static readonly CoWorkerLimits DeriveLimits = new(10000, 128L << 20, Xp3CoCompatProfile.MaxJsonBytes, 8);
    private readonly SemaphoreSlim deriveSlot = new(1, 1);
    private Xp3Hxv4CompatProfile? verifiedProfile;
    internal string? HxPreparationFailure { get; set; }
    internal CoWorkerResult? LastDerivation { get; private set; }

    private sealed class Derivation(CoHxPlan plan, Xp3BootstrapData data)
    {
        internal Xp3BootstrapData Data => data;
        internal byte[] Input { get; } = Encode(data);
        internal Xp3Hxv4CompatProfile? Profile { get; private set; }

        private static byte[] Encode(Xp3BootstrapData info)
        {
            if (info.Seed.Length != 8 || info.BootstrapBytes.Length is 0 or > 32768 || info.ArchiveText.Length is 0 or > 32768 ||
                (info.BootstrapBytes.Length | info.ArchiveText.Length) % 2 != 0 || info.Parameters.Length is 0 or > 65535 ||
                info.CtorRva <= 0 || info.BootstrapRva <= 0 || info.ArchiveRva <= 0)
                throw new InvalidDataException("unsupported-layout");
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(0x31444242);
            writer.Write(info.CtorRva);
            writer.Write(info.BootstrapRva);
            writer.Write(info.ArchiveRva);
            writer.Write(info.BootstrapBytes.Length);
            writer.Write(info.Parameters.Length);
            writer.Write(info.ArchiveText.Length);
            writer.Write(info.Seed);
            writer.Write(info.BootstrapBytes);
            writer.Write(info.Parameters);
            writer.Write(info.ArchiveText);
            return stream.ToArray();
        }

        internal void ReadProfile(string path, int bytes)
        {
            using var file = File.OpenRead(CoWorkerImage.LocalPath(path));
            if (file.Length != bytes || bytes is <= 0 or > Xp3CoCompatProfile.MaxJsonBytes)
                throw new InvalidDataException("invalid-output");
            byte[] json = new byte[bytes];
            file.ReadExactly(json);
            try { Profile = Xp3CoCompatProfile.Parse(json, plan.EditionId, plan.BootstrapSha256, Xp3CoCompatProfile.Worker); }
            finally { CryptographicOperations.ZeroMemory(json); }
        }
    }

    private static string KnownDeriveFailure(string code) => code is
        "derive-isolation" or "derive-path" or "derive-input" or "derive-component" or "derive-search" or
        "derive-load" or "derive-layout" or "derive-memory" or "derive-init" or "derive-table" or
        "derive-lanes" or "derive-opcode" or "derive-output" or "derive-exception" ? code : "invalid-reply";

    // Only the task scheduler supplies pinned inputs. Neither RunAsync nor the generic executor can dispatch this action.
    async Task<CoTaskOutput> ICoHxExecutor.ExecuteHxAsync(string callId, CoHxPlan plan, string source,
        string target, string targetSha256, CancellationToken token)
    {
        CancellationTokenSource cancellation;
        lock (consentGate)
        {
            if (disposed || fixture) return new(false, FailureCode: "out-of-scope");
            if (grant == null) return new(false, FailureCode: "profile-consent-required");
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, grant.Token);
        }
        using (cancellation)
        {
            await deriveSlot.WaitAsync(cancellation.Token).ConfigureAwait(false);
            try
            {
                return await Task.Run(() => VerifySingle(callId, plan, source, target, targetSha256, cancellation.Token),
                    cancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return new(false, FailureCode: "cancelled"); }
            finally { deriveSlot.Release(); }
        }
    }

    private CoTaskOutput VerifySingle(string id, CoHxPlan plan, string source, string target, string targetSha256,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var program = File.OpenRead(CoWorkerImage.LocalPath(source));
        using var archive = File.OpenRead(CoWorkerImage.LocalPath(target));
        if (SafeFiles.HashStream(program, token) != plan.SourceSha256 || SafeFiles.HashStream(archive, token) != targetSha256)
            return new(false, FailureCode: "input-changed");
        var ordinary = Xp3Archive.InspectEdition(target, token);
        if (ordinary.Family != "Hxv4" || ordinary.Stage is not ("name-index" or "profile-unverified"))
            return new(false, FailureCode: "out-of-scope");

        Xp3Hxv4CompatProfile profile;
        long bytes;
        try { profile = PrepareProfile(id, plan, source, token, out bytes); }
        catch (HxExtractionError e) { return new(false, FailureCode: e.Message); }
        var result = Xp3Hxv4Compat.Verify(target, profile, token: token);
        token.ThrowIfCancellationRequested();
        bool success = result.VerifiedBytes != null;
        if (success)
        {
            CryptographicOperations.ZeroMemory(result.VerifiedBytes!);
            lock (consentGate)
            {
                token.ThrowIfCancellationRequested();
                verifiedProfile = profile;
            }
        }
        return new(success, bytes, bytes > 0 ? 1 : 0, profile.JsonSha256,
            result.Evidence.MemberMap?.Index.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "",
            success ? null : result.Evidence.Code) { HxEvidence = result.Evidence };
    }

    // A prepared profile never proves a member. Every package must authenticate its own index,
    // every published member its own payload. Keep the parsed data only for this consent lifetime.
    private Xp3Hxv4CompatProfile? preparedProfile;
    internal int ProfileInitializations { get; private set; }
    internal HxExtractionLimits? ExtractionLimits { get; init; }

    private Xp3Hxv4CompatProfile PrepareProfile(string id, CoHxPlan plan, string source,
        CancellationToken token, out long bytes)
    {
        var profile = verifiedProfile ?? preparedProfile;
        bytes = 0;
        if (profile == null || profile.EditionId != plan.EditionId || profile.BootstrapSha256 != plan.BootstrapSha256)
        {
            // Only the fixed, task-local external document is eligible. An invalid document cannot enable native fallback.
            try
            {
                string json = CoWorkerImage.LocalPath(Path.Combine(root, "drip_program.json"));
                FileAttributes? attributes;
                try { attributes = File.GetAttributes(json); }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { attributes = null; }
                if (attributes != null)
                {
                    if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                        throw new HxExtractionError("invalid-profile");
                    profile = Xp3CoCompatProfile.ReadExternal(json, plan.EditionId, plan.BootstrapSha256);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            { throw new HxExtractionError("invalid-profile"); }
            if (profile == null || profile.EditionId != plan.EditionId || profile.BootstrapSha256 != plan.BootstrapSha256)
            {
                if (LastDerivation != null) throw new HxExtractionError("derive-already-attempted");
                var data = Xp3BresBootstrap.Read(source, token);
                if (data.DllSha256 != plan.BootstrapSha256) throw new HxExtractionError("input-changed");
                var request = new Derivation(plan, data);
                var worker = Run(id, CoHxPlan.Action, null, request.Input.Length, token, request);
                LastDerivation = worker;
                if (!worker.Ok || request.Profile == null) throw new HxExtractionError(worker.Code);
                profile = request.Profile;
                bytes = worker.Bytes;
            }
        }
        token.ThrowIfCancellationRequested();
        lock (consentGate)
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(preparedProfile, profile)) ProfileInitializations++;
            return preparedProfile = profile;
        }
    }

    async Task<CoTaskOutput> ICoHxExecutor.ExecuteExtractAsync(CoTaskCommand command, CoHxPlan plan,
        string source, CoHxTarget[] targets, long bytesLeft, int filesLeft, CancellationToken token)
    {
        CancellationTokenSource cancellation;
        lock (consentGate)
        {
            if (disposed || fixture || command.ToolId != CoHxPlan.Extract || !command.ValidExtractionOptions() ||
                targets.Length == 0 || targets.Any(t => !plan.Packages.Contains(t.PackageId)))
                return new(false, FailureCode: "out-of-scope");
            if (grant == null) return new(false, FailureCode: "profile-consent-required");
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, grant.Token);
        }
        using (cancellation)
        {
            await deriveSlot.WaitAsync(cancellation.Token).ConfigureAwait(false);
            try
            {
                return await Task.Run(() => Extract(command, plan, source, targets, bytesLeft, filesLeft,
                    cancellation.Token, standalone: true), cancellation.Token).ConfigureAwait(false);
            }
            finally { deriveSlot.Release(); }
        }
    }

    private CoTaskOutput Extract(CoTaskCommand command, CoHxPlan plan, string source, CoHxTarget[] targets,
        long bytesLeft, int filesLeft, CancellationToken token, string[]? voiceStems = null, bool standalone = false,
        bool completeScripts = true, string[]? voiceMounts = null)
    {
        using var program = File.OpenRead(CoWorkerImage.LocalPath(source));
        if (SafeFiles.HashStream(program, token) != plan.SourceSha256)
            return new(false, FailureCode: "input-changed");
        foreach (var target in targets) CoWorkerImage.LocalPath(target.Path);
        if (voiceStems == null && command.Scope == "package" && targets is [var single] &&
            (command.VoiceScope == "targeted" || command.VoiceScope == null && IsVoiceArchive(single)))
        {
            if (standalone && command.CandidateNames == null && command.UseHxNames != true &&
                pimgStage.CompletedVoices(root, command.TaskId!, plan.EditionId, single, token) is { } done)
                return new(true, 0, 0, command.CallId!) { HxExtract = done };
            try { voiceStems = pimgStage.VoiceStems(root, command.TaskId!, plan.EditionId, token, out voiceMounts, command.ReportProgress); }
            catch (InvalidDataException e) { return new(false, FailureCode: e.Message is "input-changed" or "voice-limit"
                ? e.Message : "script-audit-failed"); }
            if (voiceStems == null && command.VoiceScope == "targeted")
                return new(false, 0, 0, command.CallId!, FailureCode: "no-verified-script")
                {
                    HxExtract = new() { RequestedScope = "package", EffectiveScope = "targeted-voices", Status = "no-verified-script" }
                };
            if (voiceStems != null && command.MaxMembers == null && command.MaxVoices == null)
                command = command with { MaxMembers = CoTaskCommand.DefaultVoiceBatch };
        }
        Xp3Hxv4CompatProfile? profile = null;
        var extractor = new Xp3Hxv4Extractor(CoWorkerImage.LocalPath(root), plan.EditionId, command,
            bytesLeft, filesLeft, () => profile ??= PrepareProfile(command.CallId!, plan, source, token, out _),
            token, ExtractionLimits, pimgStage, voiceStems, voiceMounts);
        var summary = extractor.Run(targets, standalone);
        if (voiceStems != null && targets is [var voiceTarget])
            pimgStage.RememberVoiceScope(root, command.TaskId!, plan.EditionId, voiceTarget, summary, completeScripts, token);
        bool ok = summary.Status is "verified" or "partial";
        if (ok && profile != null && summary.Packages.Any(p => p.AuthenticatedRecords > 0 && p.ExtractedCount > 0))
        {
            lock (consentGate)
                if (!token.IsCancellationRequested) verifiedProfile = profile;
        }
        return new(ok, summary.BytesWritten, summary.ExtractedCount, command.CallId!,
            FailureCode: ok ? null : summary.Status) { HxExtract = summary };
    }

    // The scheduler holds the same writer slot as extraction. Composition receives no native inputs.
    Task<CoTaskOutput> ICoPimgExecutor.ComposeAsync(CoTaskCommand command, string editionId, CoHxTarget[] targets,
        long bytesLeft, int filesLeft, CancellationToken token)
    {
        lock (consentGate)
            if (disposed || fixture || command.ToolId != CoHxPlan.Compose || !command.ValidExtractionOptions())
                return Task.FromResult(new CoTaskOutput(false, FailureCode: "out-of-scope"));
        return Task.Run(() =>
        {
            var result = pimgStage.Compose(CoWorkerImage.LocalPath(root), editionId, targets, command,
                bytesLeft, filesLeft, token, CompositionLimits);
            bool ok = result.Status is "verified" or "partial";
            return new CoTaskOutput(ok, result.BytesWritten, result.ComposedCount + result.ExportedLayerCount,
                command.CallId!, FailureCode: ok ? null : result.Status) { HxCompose = result };
        }, token);
    }
}

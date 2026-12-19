using System.Buffers.Binary;
using System.Security.Cryptography;

namespace BlueBox.Core;

internal sealed class StaticScenarioEvidence
{
    private readonly ProjectSession project;
    private readonly CancellationToken token;
    private readonly StaticScenarioInventory inventory;
    private readonly ILookup<string, AssetRecord> byId;
    private readonly ILookup<string, ScriptResourceUse> uses;
    private readonly Dictionary<string, bool> checkedScripts = new(StaticScenarioFiles.Names);
    private readonly Dictionary<string, DiscVoiceEvidence?> discEvidence = new(StaticScenarioFiles.Names);
    internal bool IsCurrent { get; }
    internal StaticScenarioInventory Inventory => inventory;

    internal StaticScenarioEvidence(ProjectSession project, CancellationToken token, StaticScenarioInventory? scopedInventory = null)
    {
        this.project = project;
        this.token = token;
        inventory = scopedInventory ?? new(project, StaticScenarioFiles.Profile(project) ?? project.Document.Engine);
        byId = project.Assets.ToLookup(asset => asset.Id, StaticScenarioFiles.Names);
        uses = (project.Document.ScriptResourceUses ?? []).ToLookup(use => use.AssetId, StaticScenarioFiles.Names);
        IsCurrent = inventory.HasCompleteArchiveCoverage && project.Document.StaticScenarioInventorySha256 is { } digest &&
            StaticScenarioFiles.Names.Equals(digest, inventory.Fingerprint(token));
    }

    private StaticScenarioEvidence(StaticScenarioEvidence source, CancellationToken token)
    {
        project = source.project;
        this.token = token;
        inventory = source.inventory;
        byId = source.byId;
        uses = source.uses;
        IsCurrent = source.IsCurrent;
    }

    internal StaticScenarioEvidence WithFreshScripts(CancellationToken token) => new(this, token);

    internal StaticScenarioEvidence ForBrowseClassification(CancellationToken token) =>
        this.token == token ? this : WithFreshScripts(token);

    internal bool VerifyUse(ScriptResourceUse use, AssetRecord asset) =>
        IsCurrent && StaticScenarioFiles.Member(use.Reference) is { } reference &&
        inventory.Find(reference, use.Category) is [var unique] && ReferenceEquals(unique, asset) &&
        VerifyScript(use.ScriptId) && (use.SupportingScriptId is null || VerifyScript(use.SupportingScriptId)) &&
        use.AdditionalSupportingScriptIds?.All(VerifyScript) != false;

    internal bool VerifyVoice(DialogueLine line, AssetRecord asset)
    {
        if (asset.DiscEntrance is { } entrance)
        {
            if (!discEvidence.TryGetValue(entrance, out var evidence))
                discEvidence[entrance] = evidence = DiscVoiceEvidence.Open(project, entrance, token);
            return evidence?.Verify(line, asset) == true;
        }
        return VerifyNativeVoice(line, asset);
    }

    internal bool VerifyNativeVoice(DialogueLine line, AssetRecord asset)
    {
        if (line.VoiceCall is not { ByteOffset: int offset } call || !VerifyScript(line.SourceScript)) return false;
        var calls = uses[asset.Id];
        return calls.All(use => use.Category == "语音") && calls.Any(use => use.ByteOffset == offset &&
            use.ScriptId == call.Script && use.Operation == call.Operation && use.Reference == call.Reference && VerifyUse(use, asset));
    }

    internal void RecheckMessageNames()
    {
        if (project.Document.ScriptMessageSources is not { Count: > 0 } sources) return;
        var states = new Dictionary<string, bool>(StaticScenarioFiles.Names);
        foreach (var line in project.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (line.Kind is "dialogue" or "narration" && !Check(line.SourceScript))
            {
                if (line.RawText.Length > 0) line.Original = line.RawText;
                line.Speaker = "";
                line.Kind = "script-text";
                line.NativeSectionEvidence += " · 姓名窗来源指纹未通过重新核验";
            }
            if (line.PatchReadings is not { Count: > 0 } readings) continue;
            for (int index = 0; index < readings.Count; index++)
            {
                var reading = readings[index];
                if (!Check(reading.Script))
                    readings[index] = reading with { Text = reading.NativeRawText ?? reading.Text, Speaker = "" };
            }
        }

        bool Check(string id)
        {
            if (!sources.TryGetValue(id, out var support)) return true;
            if (!states.TryGetValue(id, out bool valid))
                states[id] = valid = IsCurrent && support is { Length: > 0 } &&
                    VerifyScript(id) && support.All(VerifyScript);
            return valid;
        }
    }

    internal void RecheckSiglusReadings(bool verifiedIndex)
    {
        foreach (var line in project.Lines)
        {
            token.ThrowIfCancellationRequested();
            line.PatchReadings?.RemoveAll(reading => !line.PatchOnly && (!verifiedIndex ||
                reading.Evidence == SiglusProjectScenario.PairEvidence &&
                (!IsCurrent || !VerifyScript(line.SourceScript) || !VerifyScript(reading.Script))));
            if (verifiedIndex || line.VoicePaths.Count == 0) continue;
            line.VoicePaths.Clear();
            line.VoiceStatus = "missing-reference";
            line.VoiceEvidence = "生成的 Siglus 台词索引指纹不符，逐句声轨待核。";
        }
        if (!verifiedIndex) project.Document.VoiceLinks = 0;
    }

    private bool VerifyScript(string id)
    {
        if (checkedScripts.TryGetValue(id, out bool verified)) return verified;
        token.ThrowIfCancellationRequested();
        if (byId[id].Take(2).ToArray() is not [var asset] ||
            inventory.LogicalName(asset) is not { } name ||
            !inventory.IsScriptAsset(asset, name))
            return checkedScripts[id] = false;
        try
        {
            ProjectOrganizer.CheckPath(project.Root, asset.RawPath);
            using var input = File.OpenRead(asset.RawPath);
            return checkedScripts[id] = asset.Error.Length == 0 && input.Length == asset.DecodedSize &&
                input.Length <= StaticScenarioContext.MaxScriptBytes &&
                StaticScenarioFiles.Names.Equals(ScriptAudioProof.Hash(input, token), asset.Sha256);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return checkedScripts[id] = false;
        }
    }

    internal static bool VerifyImage(ProjectSession project, AssetRecord asset, CancellationToken token,
        ArtemisScenarioPictures.TileProof? artemisTiles = null)
    {
        if (asset.Kind != "image" || asset.Error.Length != 0 || !asset.CanPreview || asset.Sha256.Length != 64) return false;
        if (artemisTiles?.Verify(asset) == false) return false;
        try
        {
            token.ThrowIfCancellationRequested();
            ProjectOrganizer.CheckPath(project.Root, asset.RawPath);
            bool converted = !StaticScenarioFiles.Names.Equals(asset.RawPath, asset.PreviewPath);
            byte[]? bytes;
            if (converted)
            {
                using var original = File.OpenRead(asset.RawPath);
                if (original.Length != asset.DecodedSize ||
                    !StaticScenarioFiles.Names.Equals(Convert.ToHexString(SHA256.HashData(original)), asset.Sha256)) return false;
                if (CatalogScenarioFrames.IsFrameContainer(asset.ImageVariant))
                    return VerifyFrames(project, asset, token);
                ProjectOrganizer.CheckPath(project.Root, asset.PreviewPath);
                bytes = ReadVerifiedImage(asset.PreviewPath, asset.PreviewByteLength, asset.PreviewSha256);
            }
            else bytes = ReadVerifiedImage(asset.RawPath, asset.DecodedSize, asset.Sha256);
            if (bytes is null) return false;
            return Path.GetExtension(asset.PreviewPath).ToLowerInvariant() switch
            {
                ".png" => MappedPngRepair.Validate(bytes, token),
                ".bmp" => IndependentResources.ValidBitmap(bytes),
                ".jpg" or ".jpeg" => HgJpeg.CheckStandalone(bytes),
                _ => false,
            };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or OverflowException)
        {
            return false;
        }
    }

    private static bool VerifyFrames(ProjectSession project, AssetRecord asset, CancellationToken token)
    {
        int maxFrames = asset.ImageVariant == SiglusImages.FrameFormat ? SiglusImages.MaxRegions : CatalogScenarioFrames.MaxFrames;
        if (asset.HgFrames is not { Count: > 0 } frames || frames.Count > maxFrames) return false;
        var first = frames[0];
        if (!StaticScenarioFiles.Names.Equals(SafeFiles.Child(project.Root, first.Path), asset.PreviewPath) ||
            !StaticScenarioFiles.Names.Equals(first.Sha256, asset.PreviewSha256) || first.Bytes != asset.PreviewByteLength)
            return false;
        var ids = new HashSet<int>();
        var paths = new HashSet<string>(StaticScenarioFiles.Names);
        long size = 0, pixels = 0;
        foreach (var frame in frames)
        {
            token.ThrowIfCancellationRequested();
            string path = SafeFiles.Child(project.Root, frame.Path);
            if (frame.Encoding != asset.ImageVariant || frame.Id < 0 || !ids.Add(frame.Id) || !paths.Add(path) ||
                !Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                frame.Bytes is <= 0 or > 64L * 1024 * 1024 || frame.Width <= 0 || frame.Height <= 0)
                return false;
            size += frame.Bytes;
            pixels += (long)frame.Width * frame.Height;
            if (size > 64L * 1024 * 1024 || pixels > 64L * 1024 * 1024) return false;
            ProjectOrganizer.CheckPath(project.Root, path);
            byte[]? image = ReadVerifiedImage(path, frame.Bytes, frame.Sha256);
            if (image == null || !MappedPngRepair.Validate(image, token) ||
                frame.Width != BinaryPrimitives.ReadInt32BigEndian(image.AsSpan(16)) ||
                frame.Height != BinaryPrimitives.ReadInt32BigEndian(image.AsSpan(20)))
                return false;
        }
        return true;
    }

    private static byte[]? ReadVerifiedImage(string path, long size, string expected)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length != size || stream.Length is < 12 or > 64L * 1024 * 1024 || expected.Length != 64) return null;
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return StaticScenarioFiles.Names.Equals(Convert.ToHexString(SHA256.HashData(bytes)), expected) ? bytes : null;
    }
}

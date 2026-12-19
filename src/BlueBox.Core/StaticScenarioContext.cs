using System.Globalization;
using System.Security.Cryptography;

namespace BlueBox.Core;

internal sealed record StaticScenarioSource(AssetRecord Asset, string Member, byte[] Data, string? Overlay = null);

internal sealed class StaticScenarioContext
{
    internal const string VoiceField = "native-static";
    internal const int MaxScriptBytes = 64 * 1024 * 1024;
    private const long MaxScriptSetBytes = 256L * 1024 * 1024;
    private const int MaxCatalogRecords = 200_000, MaxCatalogNotices = 8192;
    private readonly ProjectSession project;
    private readonly TextParsingReport report;
    private readonly StaticScenarioInventory inventory;
    private readonly ScriptAudioProof audio;
    private readonly ArtemisScenarioPictures.TileProof? artemisTiles;
    private readonly Dictionary<AssetRecord, bool> verifiedImages = new();
    private readonly Dictionary<AssetRecord, bool> verifiedVideos = new();
    private readonly HashSet<string> unavailable = new(StaticScenarioFiles.Names);
    private readonly HashSet<string> rejected = new(StaticScenarioFiles.Names);
    private readonly HashSet<string> pending = new(StringComparer.Ordinal);
    private readonly List<DialogueLine> lines = new();
    private readonly List<ScriptResourceUse> uses = new();
    private readonly Dictionary<string, string[]> messageSources = new(StaticScenarioFiles.Names);
    private readonly Dictionary<DialogueLine, AssetRecord?> bindings = new();
    private readonly Dictionary<string, string?> archiveFailures = new(StaticScenarioFiles.Names);
    private readonly bool limitCatalogRecords;
    private int resourceCalls;

    internal CancellationToken Token { get; }
    internal IReadOnlyList<StaticScenarioSource> Sources { get; }
    internal IReadOnlySet<string> UnavailableMembers => unavailable;
    internal List<ChinesePatchText.YurisOverlay> YurisOverlays { get; } = [];
    internal SiglusPairingReport? SiglusPairing { get; set; }

    private StaticScenarioContext(ProjectSession project, string profile, TextParsingReport report, CancellationToken token)
    {
        this.project = project;
        this.report = report;
        Token = token;
        inventory = new(project, profile);
        limitCatalogRecords = StaticScenarioFiles.RequiresCompleteArchiveCoverage(profile) || profile is SiglusGame.Engine or StaticScenarioFiles.Musica;
        audio = new(project.Root, token);
        if (profile == StaticScenarioFiles.Artemis) artemisTiles = new(project, token);
        Sources = LoadSources();
    }

    internal static void Run(ProjectSession project, string profile, TextParsingReport report, CancellationToken token)
    {
        report.Mode = profile + " 静态脚本与资源引用";
        StaticScenarioMigration.Backfill(project, profile, report, token);
        if ((profile == StaticScenarioFiles.Artemis && ArtemisScenarioPictures.Restore(project, token)) ||
            CatalogScenarioFrames.RestoreExisting(project, profile, token))
            ProjectRepository.WriteAssetIndex(project);
        var context = new StaticScenarioContext(project, profile, report, token);
        if (context.Sources.Count == 0)
            context.Pending("当前导出未包含通过核验的静态入口脚本。");
        else
        {
            switch (profile)
            {
                case StaticScenarioFiles.Renpy: RenpyScenario.Read(context); break;
                case StaticScenarioFiles.Nscripter: NscripterScenario.Read(context); break;
                case StaticScenarioFiles.Yuris: YurisScenario.Read(context); break;
                case StaticScenarioFiles.RpgMaker: RpgMakerScenario.Read(context); break;
                case StaticScenarioFiles.Artemis: ArtemisScenario.Read(context); break;
                case StaticScenarioFiles.Nitroplus: NitroplusScenario.Read(context); break;
                case StaticScenarioFiles.Entis: EntisScenario.Read(context); break;
                case StaticScenarioFiles.Qlie: QlieScenario.Read(context); break;
                case StaticScenarioFiles.Musica:
                    if (MusicaScenario.Read(context)) ProjectRepository.WriteAssetIndex(project);
                    break;
                case SiglusGame.Engine: SiglusProjectScenario.Read(context); break;
            }
        }
        context.Complete();
    }

    private List<StaticScenarioSource> LoadSources()
    {
        var sources = new List<StaticScenarioSource>();
        if (!inventory.HasCompleteArchiveCoverage)
        {
            Pending("主体封包仍有未验证或未导出条目，剧本路径和资源引用的唯一性待核。");
            foreach (var group in inventory.Assets)
            foreach (var asset in group.Where(asset => inventory.IsScriptAsset(asset, group.Key)))
            {
                Token.ThrowIfCancellationRequested();
                rejected.Add(asset.Id);
                report.ScriptFiles++;
                report.FailedScripts++;
            }
            return sources;
        }
        long remaining = MaxScriptSetBytes;
        var groups = inventory.Profile == StaticScenarioFiles.Renpy ? inventory.RenpyScripts() :
            inventory.Assets.Where(group => StaticScenarioFiles.IsScript(inventory.Profile, group.Key))
                .OrderBy(group => group.Key, StaticScenarioFiles.Names)
                .Select(group => (Member: group.Key, Candidates: group.Where(asset => inventory.IsScriptAsset(asset, group.Key) &&
                    (inventory.Profile != StaticScenarioFiles.Nscripter || asset.IsLooseScenario)).ToArray()));
        foreach (var (member, candidates) in groups)
        {
            Token.ThrowIfCancellationRequested();
            report.ScriptFiles += candidates.Length;
            foreach (var edition in candidates.GroupBy(asset => inventory.YurisOverlayPackage(asset) ??
                (inventory.Profile == SiglusGame.Engine && asset.ArchiveLayout == SiglusGame.ScenePatch ? asset.Package : ""), StaticScenarioFiles.Names))
            {
                var layer = edition.ToArray();
                if (layer is not [var asset])
                {
                    unavailable.Add(member);
                    rejected.UnionWith(layer.Select(candidate => candidate.Id));
                    report.FailedScripts += layer.Length;
                    Pending(member + (edition.Key.Length == 0 ? "" : " · " + edition.Key) + " · 多个脚本来源占用同一引擎路径。");
                    continue;
                }
                LoadSource(sources, asset, member, edition.Key.Length == 0 ? null : edition.Key, ref remaining);
            }
        }
        return sources;
    }

    private void LoadSource(List<StaticScenarioSource> sources, AssetRecord asset, string member, string? overlay, ref long remaining)
    {
        try
        {
            ProjectOrganizer.CheckPath(project.Root, asset.RawPath);
            using var input = File.OpenRead(asset.RawPath);
            if (input.Length > MaxScriptBytes || input.Length > remaining)
            {
                unavailable.Add(member);
                rejected.Add(asset.Id);
                report.FailedScripts++;
                Pending(asset.Id + " · 脚本超出静态核验大小范围。");
                return;
            }
            if (asset.Error.Length != 0 || input.Length != asset.DecodedSize)
                throw new IOException("脚本载荷未通过导出核验。");
            remaining -= input.Length;
            var bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            if (!StaticScenarioFiles.Names.Equals(asset.Sha256, Convert.ToHexString(SHA256.HashData(bytes))))
                throw new IOException("原件 SHA-256 已变化。");
            sources.Add(new(asset, member, bytes, overlay));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            unavailable.Add(member);
            rejected.Add(asset.Id);
            report.FailedScripts++;
            report.Errors.Add(asset.Id + " · " + error.Message);
        }
    }

    internal bool HasMountedYurisMember(string package, string member) => inventory.Assets[member]
        .Any(asset => StaticScenarioFiles.Names.Equals(inventory.YurisOverlayPackage(asset), package));

    internal bool HasUniqueYurisOverlay(string member) => inventory.Assets[member]
        .Where(asset => inventory.YurisOverlayPackage(asset) != null).Take(2).Count() == 1;

    internal string? YurisOverlayFailure(string package) => inventory.HasCompleteYurisOverlay(package)
        ? VerifyYurisArchive(package) : "EVB 目录覆盖不完整，无法核验虚拟覆盖层";

    internal string? YurisBaseFailure(StaticScenarioSource source, bool requireContractSource = false)
    {
        if (!inventory.HasCompleteYurisBase) return "主 YPF 目录覆盖不完整，无法证明底本唯一";
        if (!inventory.IsArchiveAsset(source.Asset) || StaticScenarioFiles.Member(source.Asset.Package) is not { } package)
            return "底本不属于已核验的 YPF 来源";
        var failure = VerifyYurisArchive(package);
        if (requireContractSource && failure != null)
        {
            string diagnostic = package + " · " + failure;
            if (!report.Errors.Contains(diagnostic)) report.Errors.Add(diagnostic);
        }
        return failure;
    }

    private string? VerifyYurisArchive(string package)
    {
        if (archiveFailures.TryGetValue(package, out var saved)) return saved;
        string? failure;
        try
        {
            if (!Path.IsPathFullyQualified(project.Document.SourceRoot))
                throw new InvalidDataException("缺少源游戏目录");
            string file = SafeFiles.Child(project.Document.SourceRoot, package);
            ProjectOrganizer.CheckPath(project.Document.SourceRoot, file);
            if (!project.Document.SourceFingerprints.TryGetValue(file, out var expected) || expected.Length != 64)
                throw new InvalidDataException("缺少提取时的原包 SHA-256");
            ExtractionService.Fingerprint(project.Document, file, Token);
            failure = null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        { failure = "原包 SHA-256 核验失败：" + error.Message; }
        return archiveFailures[package] = failure;
    }

    internal void Parsed(StaticScenarioSource source, int? codePage = null, string? evidence = null)
    {
        report.ParsedScripts++;
        if (codePage is null && evidence is null) report.Scripts.Add(new { source.Asset.Id, source.Member, source.Asset.Sha256 });
        else if (evidence is null) report.Scripts.Add(new { source.Asset.Id, source.Member, source.Asset.Sha256, source.Overlay, CodePage = codePage });
        else report.Scripts.Add(new { source.Asset.Id, source.Member, source.Asset.Sha256, source.Overlay, CodePage = codePage, Evidence = evidence });
        report.Progress?.Report(new() { Stage = "提取脚本文案", Message = source.Member,
            Current = report.ParsedScripts + report.FailedScripts, Total = report.ScriptFiles });
    }

    internal void Reject(StaticScenarioSource source, string reason)
    {
        if (rejected.Add(source.Asset.Id)) report.FailedScripts++;
        unavailable.Add(source.Member);
        Pending((source.Overlay == null ? source.Member : source.Asset.Id) + " · " + reason);
    }

    internal void Pending(string reason)
    {
        if (limitCatalogRecords && pending.Count >= MaxCatalogNotices)
        {
            if (pending.Count == MaxCatalogNotices && pending.Add("诊断条目超出记录预算，其余待核提示已合并。"))
                report.Pending.Add("诊断条目超出记录预算，其余待核提示已合并。");
            return;
        }
        if (pending.Add(reason)) report.Pending.Add(reason);
    }

    internal DialogueLine AddLine(StaticScenarioSource source, string text, string speaker, int offset, int sourceLine,
        string section, string sectionEvidence, string kind = "script-text")
    {
        if (limitCatalogRecords && lines.Count >= MaxCatalogRecords)
            throw new InvalidDataException("项目已达到静态台词记录预算。");
        var line = new DialogueLine
        {
            Id = source.Asset.Id + "#" + offset.ToString(CultureInfo.InvariantCulture),
            SourceScript = source.Asset.Id, ScriptOffset = offset, SourceLine = sourceLine, TextId = offset,
            Original = text, Speaker = speaker, Kind = kind, VoiceStatus = "not-parsed",
            NativeSection = section, NativeSectionEvidence = sectionEvidence,
        };
        lines.Add(line);
        return line;
    }

    internal string YurisSoundMember(string member)
    {
        // SOUND.FILE checks the extensionless member, then OGG, then WAV.
        // https://yu-ris.net/manual/yu-ris/html/sound/sound.html
        if (Path.HasExtension(member) || inventory.Assets.Contains(member)) return member;
        if (inventory.Assets.Contains(member + ".ogg")) return member + ".ogg";
        return inventory.Assets.Contains(member + ".wav") ? member + ".wav" : member;
    }

    internal string SiglusVoiceMember(int number) => inventory.SiglusVoiceMember(number);

    internal IEnumerable<string> MusicaFrames(string directory) => inventory.MusicaFrames(directory);

    internal bool HasCompleteSiglusSceneLayers(int original, int patch)
    {
        var layers = project.Document.PackageCoverage.Where(row => row.Format == SiglusGame.SceneFormat && !row.Temporary).ToArray();
        return original > 0 && original == patch && layers.Length == 2 &&
            layers.All(row => !row.Incomplete && row.DirectoryEntries == original);
    }

    internal void RecordMessageSources(StaticScenarioSource source, IReadOnlyList<StaticScenarioSource> support)
    {
        if (messageSources.ContainsKey(source.Asset.Id)) return;
        messageSources.Add(source.Asset.Id, support.Select(item => item.Asset.Id)
            .Where(id => !StaticScenarioFiles.Names.Equals(id, source.Asset.Id)).Distinct(StaticScenarioFiles.Names).ToArray());
    }

    internal void Use(StaticScenarioSource source, string path, string category, string operation, int offset,
        DialogueLine? dialogue = null, IReadOnlyList<StaticScenarioSource>? support = null, int? lineNumber = null,
        int? channel = null, string? rawId = null)
    {
        Token.ThrowIfCancellationRequested();
        if (offset < 0 || offset >= source.Data.Length || StaticScenarioFiles.Member(path) is not { } member) return;
        if (limitCatalogRecords && resourceCalls >= MaxCatalogRecords)
            throw new InvalidDataException("项目已达到静态资源引用预算。");
        if (limitCatalogRecords) resourceCalls++;
        var matches = inventory.Find(member, category);
        AssetRecord? asset = matches is [var candidate] && VerifyMedia(candidate, category)
            ? candidate : null;
        if (asset != null)
        {
            string[]? supporting = support?.Select(item => item.Asset.Id)
                .Where(id => !StaticScenarioFiles.Names.Equals(id, source.Asset.Id)).Distinct(StaticScenarioFiles.Names).ToArray();
            uses.Add(new(asset.Id, source.Asset.Id, category, operation, member, offset,
                supporting?.FirstOrDefault(), supporting is { Length: > 1 } ? supporting[1..] : null));
        }
        else
        {
            Pending(operation + " · " + member + (matches.Length > 1 ? " · 路径重名。" : matches.Length == 0
                ? " · 缺少原件。" : " · 载荷未通过核验。"));
        }
        if (dialogue is null || category != "语音") return;
        if (bindings.ContainsKey(dialogue))
        {
            bindings[dialogue] = null;
            dialogue.VoiceStatus = "ambiguous-reference";
            return;
        }
        bindings.Add(dialogue, asset);
        dialogue.VoiceCall = new(source.Asset.Id, operation, member, offset, lineNumber, VoiceField) { Channel = channel, RawId = rawId };
        dialogue.VoiceName = member;
        dialogue.VoiceStatus = matches.Length > 1 ? "ambiguous-reference" : "missing-reference";
        dialogue.VoiceEvidence = operation + " · " + member;
    }

    internal void VoiceCandidate(StaticScenarioSource source, string path, string operation, int offset,
        DialogueLine dialogue, int? lineNumber = null)
    {
        Token.ThrowIfCancellationRequested();
        if (offset < 0 || offset >= source.Data.Length || StaticScenarioFiles.Member(path) is not { } member) return;
        var matches = inventory.Find(member, "语音");
        string reason = matches switch
        {
            [var asset] when audio.IsVerified(asset) => "载荷已核验，逐句语音用途待核。",
            [var _] => "载荷未通过核验。",
            [] => "缺少原件。",
            _ => "路径重名。",
        };
        dialogue.VoiceCall = new(source.Asset.Id, operation, member, offset, lineNumber, VoiceField);
        dialogue.VoiceName = member;
        dialogue.VoiceStatus = "effect-candidate";
        dialogue.VoiceEvidence = operation + " · " + member + " · " + reason;
        Pending(dialogue.VoiceEvidence);
    }

    private bool VerifyMedia(AssetRecord asset, string category)
    {
        if (category is "音乐" or "音效" or "语音") return audio.IsVerified(asset);
        if (category == "视频")
        {
            if (verifiedVideos.TryGetValue(asset, out bool video)) return video;
            return verifiedVideos[asset] = VideoConversionService.VerifyScriptSource(project.Root, asset, Token);
        }
        if (verifiedImages.TryGetValue(asset, out bool value)) return value;
        return verifiedImages[asset] = StaticScenarioEvidence.VerifyImage(project, asset, Token, artemisTiles);
    }

    private void Complete()
    {
        var verified = uses.Where(use => !rejected.Contains(use.ScriptId) &&
            (use.SupportingScriptId == null || !rejected.Contains(use.SupportingScriptId)) &&
            use.AdditionalSupportingScriptIds?.Any(rejected.Contains) != true).ToList();
        var byAsset = verified.ToLookup(use => use.AssetId, StaticScenarioFiles.Names);
        var result = lines.Where(line => !rejected.Contains(line.SourceScript)).ToList();
        foreach (var line in result)
        {
            if (!bindings.TryGetValue(line, out var asset) || asset == null || line.VoiceCall is not { } call) continue;
            if (byAsset[asset.Id].Any(use => use.Category != "语音"))
            {
                line.VoiceStatus = "ambiguous-reference";
                line.VoiceEvidence += " · 同一音轨存在冲突用途";
            }
            else if (byAsset[asset.Id].Any(use => use.ScriptId == call.Script && use.ByteOffset == call.ByteOffset))
            {
                line.VoicePaths.Add(asset.RawPath);
                line.VoiceStatus = "script-path";
            }
        }
        bool yuris = inventory.Profile == StaticScenarioFiles.Yuris;
        var verifiedPatches = yuris ? YurisOverlays.Where(patch => patch.PairEvidence != null && patch.CodePage == 936 && patch.OriginalCodePage == 932)
            .Select(patch => patch.Script).ToHashSet(StaticScenarioFiles.Names) : null;
        if ((StaticScenarioFiles.NeedsOwnedSources(inventory.Profile) || yuris || inventory.Profile == SiglusGame.Engine) &&
            project.Lines.Any(line => rejected.Contains(line.SourceScript) || verifiedPatches != null &&
                line.PatchReadings?.Any(p => rejected.Contains(p.Script) || !line.PatchOnly &&
                    p.Evidence.StartsWith(ChinesePatchText.YurisMountEvidence, StringComparison.Ordinal) && !verifiedPatches.Contains(p.Script)) == true ||
                inventory.Profile == SiglusGame.Engine && line.PatchReadings?.Any(p => rejected.Contains(p.Script)) == true))
            report.Errors.Add("原有文案涉及待核脚本，已保留先前的台词与引用。");
        if (report.Errors.Count == 0 || project.Lines.Count == 0)
        {
            try
            {
                if (result.Count > 0 || File.Exists(Path.Combine(project.Root, "文本", "台词与原语音.jsonl")))
                {
                    if (yuris) ScenarioText.SaveParsed(project, result, report, Token, yuris: YurisOverlays);
                    else if (inventory.Profile == SiglusGame.Engine) ScenarioText.Save(project, result);
                    else ScenarioText.Save(project, result);
                }
                if (SiglusPairing is { } siglus)
                {
                    report.PatchCandidateScripts = siglus.PatchScenes;
                    DataJson.Save(Path.Combine(project.Root, "诊断", "Siglus 剧本核验.json"), siglus);
                }
                project.Document.ScriptResourceUses = verified.Count == 0 ? null : verified;
                project.Document.ScriptMessageSources = messageSources.Count == 0 ? null : messageSources;
                project.Document.StaticScenarioInventorySha256 = inventory.Fingerprint(Token);
            }
            catch (IOException error) { report.Errors.Add(error.Message); }
        }
        report.DisplayFragments = project.Lines.Count;
        report.VoiceBindings = project.Lines.Count(line => line.VoicePaths.Count > 0);
        report.UnresolvedReferences = project.Lines.Count(line => line.VoiceCall?.Field == VoiceField && line.VoicePaths.Count == 0);
        report.State = report.DisplayFragments == 0 ? "unavailable" : "partial";
        project.Document.TextSupport = report.State;
        project.Document.VoiceSupport = report.VoiceBindings == 0 ? "unavailable" : "partial";
        project.Document.TextStatus = $"{report.DisplayFragments:N0} 段 {inventory.Profile} 静态文案";
    }
}

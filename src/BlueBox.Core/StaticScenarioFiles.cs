using System.Security.Cryptography;
using System.Text.Json;
using System.Globalization;

namespace BlueBox.Core;

internal static class StaticScenarioFiles
{
    internal const string Renpy = "Ren'Py", Nscripter = "NScripter / ONScripter", Yuris = "YU-RIS / YPF";
    internal const string RpgMaker = "RPG Maker / RGSS", Artemis = "Artemis / PFS";
    internal const string Nitroplus = "Nitroplus", Qlie = "QLIE", Entis = "Entis / GLS", Musica = "Musica / PAZ";
    internal static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal static bool Supports(string engine) => engine is Renpy or Nscripter or Yuris or RpgMaker or SiglusGame.Engine ||
        IsCatalogProfile(engine);

    internal static string? Profile(GameCandidate game) => Profile(game.Engine, game.PackageCoverage);
    internal static string? Profile(ProjectSession project)
    {
        string? profile = Profile(project.Document.Engine, project.Document.PackageCoverage);
        return profile != null && LiveMakerScripts.HasCatalogScripts(project) ? null : profile;
    }

    private static string? Profile(string engine, IEnumerable<PackageCoverage> packages) =>
        Supports(engine) ? engine : engine == "独立格式读取器"
            ? CatalogProfile(packages.Where(row => !row.Temporary && row.DirectoryReadable).Select(row => row.Format))
            : null;

    internal static bool IsCatalogProfile(string profile) => profile is Artemis or Nitroplus or Qlie or Entis or Musica;
    internal static bool NeedsOwnedSources(string profile) => profile == RpgMaker || IsCatalogProfile(profile);
    internal static bool RequiresCompleteArchiveCoverage(string profile) => profile is Nitroplus or Qlie or Entis;

    internal static string? CatalogArchiveProfile(string format) => format switch
    {
        "PFS" => Artemis,
        "NPA" or "NPA-SG" or "NPK" or "PAK/NITRO+" => Nitroplus,
        "PACK/QLIE" => Qlie,
        "NOA" => Entis,
        "PAZ" => Musica,
        _ => null,
    };

    internal static string? CatalogProfile(IEnumerable<string> formats)
    {
        var profiles = formats.Select(CatalogArchiveProfile).OfType<string>().Distinct().ToArray();
        if (profiles.Contains(Artemis)) return Artemis;
        return profiles is [var unique] ? unique : null;
    }

    internal static bool IsStandaloneMedia(string format) =>
        format is "TGA" or "AIFF" || GameAudioPorts.Owner(format) != null ||
        LegacyAudio.Owner(format) != null || WrappedPictures.Owner(format) != null;

    internal static void RegisterLooseMediaRoots(ScanInventory scan)
    {
        var findings = scan.Findings.Where(finding => finding.Coverage is not { Temporary: true } &&
            (finding.NativeReadable || finding.EngineId == "rgss" && finding.Strong && finding.Role == "script")).ToList();
        var gameRoots = findings.Where(finding => finding.EngineId == "rgss" || CatalogArchiveProfile(finding.Format) != null)
            .Select(scan.RootFor).ToHashSet(Names);
        if (gameRoots.Count == 0) return;

        var standalone = findings.Where(finding => IsStandaloneMedia(finding.Format) ||
            finding.Format is "ABMP/QLIE" or "ERI/MULTI").ToList();
        var boundaries = findings.Except(standalone).Select(scan.RootFor)
            .Concat(scan.Executables.Where(exe => exe.ValidPe && exe.Role != "helper")
                .Select(exe => Path.GetDirectoryName(exe.Path)!)).ToHashSet(Names);
        // A whole-file reader may report one image or track as an archive of one.
        // The nearest independently identified game or archive owns that file.
        foreach (string folder in standalone.Select(scan.RootFor).Distinct(Names))
        {
            scan.Token.ThrowIfCancellationRequested();
            var current = new DirectoryInfo(folder);
            while (scan.Inside(current.FullName))
            {
                if (boundaries.Contains(current.FullName))
                {
                    if (!Names.Equals(folder, current.FullName) && gameRoots.Contains(current.FullName))
                        scan.AddContentRoot(folder, current.FullName);
                    break;
                }
                if (current.Parent is not { } parent) break;
                current = parent;
            }
        }
    }

    internal static bool IsArchive(string engine, string format) => engine switch
    {
        Renpy => format == "RPA",
        Nscripter => format is "NSA" or "SAR" or "NS2",
        Yuris => format == "YPF",
        SiglusGame.Engine => format == SiglusGame.SceneFormat,
        RpgMaker => format == "RGSSAD",
        _ => CatalogArchiveProfile(format) == engine,
    };

    internal static bool IsScript(string engine, string member) => engine switch
    {
        Renpy => member.EndsWith(".rpy", StringComparison.OrdinalIgnoreCase) || IsRenpyCompiled(member),
        Nscripter => NscripterScript(member),
        Yuris => Path.GetExtension(member).ToLowerInvariant() is ".ybn" or ".ystb",
        SiglusGame.Engine => member.EndsWith(".ss", StringComparison.OrdinalIgnoreCase),
        RpgMaker => RpgMakerFiles.IsDataMember(member),
        Artemis => member.EndsWith(".ast", StringComparison.OrdinalIgnoreCase),
        Nitroplus => member.EndsWith(".nss", StringComparison.OrdinalIgnoreCase),
        Qlie => member.EndsWith(".s", StringComparison.OrdinalIgnoreCase),
        Entis => Path.GetExtension(member).ToLowerInvariant() is ".srcxml" or ".xml" or ".csx",
        Musica => member.EndsWith(".sc", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private static bool NscripterScript(string member)
    {
        if (member.Contains('/')) return false;
        string name = member.ToLowerInvariant();
        if (name is "nscript.dat" or "nscript.___" or "nscr_sec.dat" or "onscript.nt2" or "onscript.nt3" or "pscript.dat") return true;
        return name.EndsWith(".txt", StringComparison.Ordinal) && name[..^4] is { Length: 1 or 2 } number &&
            number.All(char.IsAsciiDigit);
    }

    internal static string? LooseMember(string engine, string root, string relative)
    {
        if (Member(relative) is not { } name) return null;
        if (engine == Qlie && name.StartsWith("GameData/", StringComparison.OrdinalIgnoreCase) &&
            !Names.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(root)), "GameData"))
            return name[9..];
        if (engine != Renpy) return name;
        if (Names.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(root)), "game")) return name;
        if (name.StartsWith("game/", StringComparison.OrdinalIgnoreCase)) return name[5..];
        // Older projects can have their RPA and loose source directly at the selected root.
        return name.Contains('/') ? null : name;
    }

    internal static bool IsLooseScript(string engine, string root, string relative) =>
        engine != SiglusGame.Engine && LooseMember(engine, root, relative) is { } name && IsScript(engine, name);

    internal static bool IsRenpyCompiled(string member) => member.EndsWith(".rpyc", StringComparison.OrdinalIgnoreCase) ||
        member.EndsWith(".rpymc", StringComparison.OrdinalIgnoreCase);

    internal static bool IsLooseMedia(string engine, string root, string relative) =>
        Supports(engine) && LooseMember(engine, root, relative) is { } name &&
        (AssetKinds.Classify(name).Kind is "image" or "audio" ||
            engine == RpgMaker && Path.GetExtension(name).ToLowerInvariant() is ".mid" or ".midi");

    internal static string? Member(string? value)
    {
        if (value is not { Length: > 0 and <= 1024 } || value.Any(char.IsControl)) return null;
        string name = value.Replace('\\', '/');
        // Reject traversal, drive paths, aliasing Windows suffixes and unsupported expressions.
        foreach (string part in name.Split('/'))
            if (part is "" or "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        return name;
    }

    internal static string? YurisMountedMember(AssetRecord asset)
    {
        const string mount = "%DEFAULT FOLDER%/";
        if (asset.ParentResource != null || asset.EntranceEngine != null || asset.ArchiveIndex is not int index || index < 0 ||
            Member(asset.Package) is not { } package || Member(asset.ArchiveMember ?? asset.OriginalName ?? asset.Name) is not { } path)
            return null;
        string prefix = index.ToString("D6", CultureInfo.InvariantCulture) + "-";
        if (path.StartsWith(prefix, StringComparison.Ordinal)) path = path[prefix.Length..];
        if (!path.StartsWith(mount, StringComparison.OrdinalIgnoreCase) ||
            !Names.Equals(Member(asset.Id), package + "/" + prefix + path)) return null;
        string member = path[mount.Length..];
        return IsScript(Yuris, member) ? member : null;
    }

    internal static AssetRecord CopyLooseScript(ProjectSession project, string profile, string file, CancellationToken token)
    {
        string sourceRoot = project.Document.SourceRoot;
        ProjectOrganizer.CheckPath(sourceRoot, file);
        string relative = Path.GetRelativePath(sourceRoot, file).Replace('\\', '/');
        if (!IsLooseScript(profile, sourceRoot, relative))
            throw new InvalidDataException("散装脚本不属于当前引擎入口。");
        string target = SafeFiles.Child(project.Root, "散装剧本/" + relative);
        ProjectOrganizer.CheckPath(project.Root, target);
        using var original = File.OpenRead(file);
        ExtractionService.Fingerprint(project.Document, file, token);
        long size = original.Length;
        string digest = SafeFiles.CopyRange(file, 0, size, target, token);
        if (digest != project.Document.SourceFingerprints[file])
            throw new IOException("复制期间散装脚本发生变化：" + relative);
        return new()
        {
            Id = relative, Name = relative, Package = relative, Kind = "script", Category = "脚本与配置",
            IsLooseScenario = true, RawPath = target, StoredSize = size, DecodedSize = size, Sha256 = digest,
        };
    }
}

internal sealed class StaticScenarioInventory
{
    private static readonly string[] RgssImages = [".png", ".jpg", ".bmp"];
    private static readonly string[] RgssAudio = [".ogg", ".wav", ".mp3", ".mid", ".midi", ".wma"];
    private static readonly string[] ArtemisImages = [".png", ".webp", ".ipt", ".jpg", ".jpeg", ".bmp"];
    private static readonly string[] ArtemisAudio = [".ogg", ".wav", ".mp3"];
    private readonly ProjectSession project;
    private readonly HashSet<string> archives;
    private readonly HashSet<string> standalone;
    private readonly HashSet<string>? renpyBackupPackages;
    private readonly bool renpyGameRoot;
    private readonly Dictionary<string, PackageCoverage> yurisOverlays;
    private readonly HashSet<string>? siglusLooseVoiceSources;
    private readonly ILookup<string, string>? musicaFrames;
    internal string Profile { get; }
    internal bool HasCompleteArchiveCoverage { get; }
    internal bool HasCompleteYurisBase { get; }
    internal ILookup<string, AssetRecord> Assets { get; }

    internal StaticScenarioInventory(ProjectSession project, string profile)
    {
        this.project = project;
        Profile = profile;
        if (profile == SiglusGame.Engine)
            siglusLooseVoiceSources = (project.Document.SiglusLooseVoiceSources ?? []).ToHashSet(StaticScenarioFiles.Names);
        var scope = project.Document.PackageCoverage.Where(row => !row.Temporary &&
            StaticScenarioFiles.IsArchive(profile, row.Format)).ToArray();
        HasCompleteArchiveCoverage = !StaticScenarioFiles.RequiresCompleteArchiveCoverage(profile) ||
            scope.Length > 0 && scope.All(row => !row.Incomplete);
        HasCompleteYurisBase = profile == StaticScenarioFiles.Yuris && scope.Length > 0 &&
            scope.All(row => !row.Incomplete && StaticScenarioFiles.Member(row.Source) != null);
        archives = scope.Where(row => row.DirectoryReadable)
            .Select(row => StaticScenarioFiles.Member(row.Source)).OfType<string>().ToHashSet(StaticScenarioFiles.Names);
        if (profile == StaticScenarioFiles.Renpy)
        {
            renpyGameRoot = StaticScenarioFiles.Names.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(project.Document.SourceRoot)), "game");
            var activePackages = scope.Where(row => row.DirectoryReadable)
                .Select(row => StaticScenarioFiles.Member(row.Source)).OfType<string>()
                .Where(IsRenpyGamePath).ToHashSet(StaticScenarioFiles.Names);
            if (project.Assets.Any(asset => asset.ParentResource == null && asset.EntranceEngine == null &&
                asset.Error.Length == 0 && asset.DecodedSize > 0 && StaticScenarioFiles.Member(asset.Package) is { } package &&
                activePackages.Contains(package) && StaticScenarioFiles.Member(asset.ArchiveMember ?? asset.OriginalName ?? asset.Name) is { } name &&
                StaticScenarioFiles.IsScript(profile, name)))
                renpyBackupPackages = archives.Where(IsRenpyBackupPath).ToHashSet(StaticScenarioFiles.Names);
        }
        yurisOverlays = project.Document.PackageCoverage.Where(row => profile == StaticScenarioFiles.Yuris &&
                !row.Temporary && row.DirectoryReadable && row.Format == "EVB")
            .Select(row => (Name: StaticScenarioFiles.Member(row.Source), Row: row)).Where(item => item.Name != null)
            .GroupBy(item => item.Name!, StaticScenarioFiles.Names).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().Row, StaticScenarioFiles.Names);
        standalone = project.Document.PackageCoverage.Where(row => !row.Temporary && row.DirectoryReadable &&
                row.DirectoryEntries == 1 && StaticScenarioFiles.IsStandaloneMedia(row.Format))
            .Select(row => StaticScenarioFiles.Member(row.Source)).OfType<string>().ToHashSet(StaticScenarioFiles.Names);
        Assets = project.Assets.Select(asset => (Member: LogicalName(asset), Asset: asset))
            .Where(entry => entry.Member != null).ToLookup(entry => entry.Member!, entry => entry.Asset, StaticScenarioFiles.Names);
        if (profile == StaticScenarioFiles.Musica)
            musicaFrames = Assets.Where(group => group.Key.StartsWith("anim/", StringComparison.OrdinalIgnoreCase) &&
                    group.Key.LastIndexOf('/') > 4 && group.Any(asset => asset.Kind == "image" && IsArchiveAsset(asset)))
                .ToLookup(group => group.Key[..group.Key.LastIndexOf('/')], group => group.Key, StaticScenarioFiles.Names);
    }

    internal bool IsArchiveAsset(AssetRecord asset) =>
        StaticScenarioFiles.Member(asset.Package) is { } package && archives.Contains(package);

    internal string? YurisOverlayPackage(AssetRecord asset) => Profile == StaticScenarioFiles.Yuris &&
        StaticScenarioFiles.Member(asset.Package) is { } package && yurisOverlays.TryGetValue(package, out var coverage) &&
        asset.ArchiveIndex < coverage.DirectoryEntries && StaticScenarioFiles.YurisMountedMember(asset) != null ? package : null;

    internal bool HasCompleteYurisOverlay(string package) =>
        yurisOverlays.TryGetValue(package, out var coverage) && !coverage.Incomplete;

    internal string? LogicalName(AssetRecord asset)
    {
        if (asset.EntranceEngine != null || asset.ParentResource != null) return null;
        if (renpyBackupPackages != null && StaticScenarioFiles.Member(asset.Package) is { } backup &&
            renpyBackupPackages.Contains(backup)) return null;
        string? name = StaticScenarioFiles.Member(asset.ArchiveMember ?? asset.OriginalName ?? asset.Name);
        if (name is null) return null;
        if (Profile == SiglusGame.Engine && StaticScenarioFiles.Member(asset.Package) is { } siglusPath)
        {
            if (asset.ArchiveLayout == SiglusGame.Ovk && asset.ArchiveIndex is >= 0 &&
                siglusPath.StartsWith("koe/", StringComparison.OrdinalIgnoreCase) && !name.Contains('/')) return "koe/" + name;
            if (asset.ArchiveLayout == SiglusGame.Nwa && StaticScenarioFiles.Names.Equals(Path.GetFileName(siglusPath), name)) return siglusPath;
        }
        if (IsArchiveAsset(asset)) return name;
        if (YurisOverlayPackage(asset) != null) return StaticScenarioFiles.YurisMountedMember(asset);
        // Loose media exports retain their game-relative physical path in Package.
        string? relative = asset.IsLooseScenario ? name : StaticScenarioFiles.Member(asset.Package);
        if (relative is null || !asset.IsLooseScenario &&
            (!StaticScenarioFiles.Names.Equals(Path.GetFileName(relative), name) || asset.StoredSize != asset.DecodedSize))
            return null;
        if (StaticScenarioFiles.NeedsOwnedSources(Profile) && asset.ArchiveIndex.HasValue &&
            (asset.ArchiveIndex != 0 || asset.Offset != 0 || !standalone.Contains(relative))) return null;
        return StaticScenarioFiles.LooseMember(Profile, project.Document.SourceRoot, relative);
    }

    internal bool IsScriptAsset(AssetRecord asset, string name)
    {
        if (!StaticScenarioFiles.IsScript(Profile, name)) return false;
        if (Profile == SiglusGame.Engine)
            return IsArchiveAsset(asset) && asset.ArchiveIndex is >= 0 &&
                (StaticScenarioFiles.Names.Equals(asset.Package, "Scene.pck") && asset.ArchiveLayout == SiglusGame.SceneBase ||
                 StaticScenarioFiles.Names.Equals(asset.Package, "scene.chs") && asset.ArchiveLayout == SiglusGame.ScenePatch);
        return !StaticScenarioFiles.NeedsOwnedSources(Profile) || asset.IsLooseScenario || IsArchiveAsset(asset);
    }

    internal IEnumerable<(string Member, AssetRecord[] Candidates)> RenpyScripts()
    {
        var scriptAssets = Assets.Where(group => StaticScenarioFiles.IsScript(Profile, group.Key))
            .SelectMany(group => group.Select(asset => (Member: group.Key, Asset: asset)))
            .GroupBy(entry => StaticScenarioFiles.IsRenpyCompiled(entry.Member) ? entry.Member[..^1] : entry.Member, StaticScenarioFiles.Names);
        foreach (var group in scriptAssets.OrderBy(group => group.Key, StaticScenarioFiles.Names))
        {
            var candidates = group.ToArray();
            var mounted = candidates.Where(entry => StaticScenarioFiles.Member(entry.Asset.Package) is { } path && IsRenpyGamePath(path)).ToArray();
            if (mounted.Length != 0) candidates = mounted;
            var plaintext = candidates.Where(entry => !StaticScenarioFiles.IsRenpyCompiled(entry.Member)).ToArray();
            if (plaintext.Length != 0) candidates = plaintext;
            var loose = candidates.Where(entry => entry.Asset.IsLooseScenario).ToArray();
            if (loose.Length != 0) candidates = loose;
            yield return (candidates[0].Member, candidates.Select(entry => entry.Asset).ToArray());
        }
    }

    private bool IsRenpyGamePath(string path) => !IsRenpyBackupPath(path) &&
        (renpyGameRoot || path.StartsWith("game/", StringComparison.OrdinalIgnoreCase));

    private static bool IsRenpyBackupPath(string path) =>
        path.Split('/').SkipLast(1).Any(part => part.Equals("backup", StringComparison.OrdinalIgnoreCase) ||
            part.Equals("backups", StringComparison.OrdinalIgnoreCase) || part is "备份" or "備份" or "バックアップ");

    internal AssetRecord[] Find(string path, string category)
    {
        if (Profile == StaticScenarioFiles.Musica)
            return Assets[path].Where(asset => IsArchiveAsset(asset) && MusicaScenario.MatchesBank(asset, category)).Take(2).ToArray();
        var enginePaths = Profile switch
        {
            StaticScenarioFiles.Nitroplus => NitroplusScenario.ResourceNames(path, category),
            StaticScenarioFiles.Qlie => QlieScenario.ResourceNames(path, category),
            _ => null,
        };
        if (enginePaths != null)
            return enginePaths.Distinct(StaticScenarioFiles.Names)
                .SelectMany(name => Assets[name]).Take(2).ToArray();
        bool audio = category is "音乐" or "音效" or "语音";
        if (Profile is not (StaticScenarioFiles.RpgMaker or StaticScenarioFiles.Artemis))
        {
            var matches = Assets[path].Take(2).ToArray();
            return matches.Length == 0 && audio && Profile == StaticScenarioFiles.Renpy
                ? Assets["audio/" + path].Take(2).ToArray()
                : matches;
        }

        string[] suffixes = Profile == StaticScenarioFiles.RpgMaker
            ? audio ? RgssAudio : RgssImages
            : audio ? ArtemisAudio : ArtemisImages;
        var names = ResourceNames(path, suffixes);
        if (Profile == StaticScenarioFiles.Artemis && category == "语音" && !path.Contains('/'))
            names = names.Concat(ResourceNames("sound/vo/" + path, suffixes));
        return names.SelectMany(name => Assets[name]).Take(2).ToArray();
    }

    internal IEnumerable<string> MusicaFrames(string directory) => musicaFrames?[directory] ?? [];

    internal string SiglusVoiceMember(int number)
    {
        // https://github.com/N0zoM1z0/siglusengine-reverse-engineering/blob/main/docs/RE_NOTES.md#resource-name-resolution
        var paths = SiglusGame.VoiceMembers(number);
        return paths.FirstOrDefault(path => siglusLooseVoiceSources?.Contains(path) == true || Assets.Contains(path)) ?? paths[^1];
    }

    private static IEnumerable<string> ResourceNames(string path, string[] suffixes)
    {
        yield return path;
        if (Path.HasExtension(path)) yield break;
        foreach (string suffix in suffixes) yield return path + suffix;
    }

    internal string Fingerprint(CancellationToken token)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (siglusLooseVoiceSources != null)
            digest.AppendData(JsonSerializer.SerializeToUtf8Bytes(siglusLooseVoiceSources.Order(StaticScenarioFiles.Names), DataJson.LineOptions));
        foreach (var assets in Assets.OrderBy(group => group.Key, StaticScenarioFiles.Names))
        foreach (var asset in assets.OrderBy(item => item.Id, StaticScenarioFiles.Names))
        {
            token.ThrowIfCancellationRequested();
            digest.AppendData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                Member = LogicalName(asset), asset.Id, asset.Package, asset.Sha256, asset.Kind, asset.DecodedSize, asset.IsLooseScenario,
            }, DataJson.LineOptions));
            if (Profile == StaticScenarioFiles.Artemis && asset.ArtemisIptTiles is { Count: > 0 } tiles)
                digest.AppendData(JsonSerializer.SerializeToUtf8Bytes(tiles, DataJson.LineOptions));
            if (Profile is StaticScenarioFiles.Qlie or StaticScenarioFiles.Entis &&
                CatalogScenarioFrames.IsFrameContainer(asset.ImageVariant) && asset.HgFrames is { Count: > 0 } frames)
                digest.AppendData(JsonSerializer.SerializeToUtf8Bytes(frames, DataJson.LineOptions));
            if (Profile == SiglusGame.Engine)
                digest.AppendData(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    asset.ArchiveLayout, asset.ArchiveIndex, asset.Offset, asset.StoredSize,
                }, DataJson.LineOptions));
        }
        return Convert.ToHexString(digest.GetHashAndReset());
    }
}

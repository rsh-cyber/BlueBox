using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static class SiglusGame
{
    internal const string Id = "siglus", Engine = "SiglusEngine";
    internal const string SceneFormat = "Siglus Scene", ConfigFormat = "Siglus Gameexe";
    internal const string G00 = "Siglus G00", G01 = "Siglus G01", Ovk = "Siglus OVK", Nwa = "Siglus NWA";
    internal const string Audio = "Siglus 散装音频", Movie = "Siglus mov", Metadata = "Siglus 元数据";
    internal const string SceneBase = "siglus-scene", ScenePatch = "siglus-scene-patch", Retained = "siglus-unread-source";
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal static HashSet<string> Register(ScanInventory scan)
    {
        var owned = new HashSet<string>(Names);
        var roots = new HashSet<string>(Names);
        var ovkCompanions = new Dictionary<string, FormatFinding>(Names);
        foreach (var file in scan.Files.Where(file => Names.Equals(file.Name, "Scene.pck")))
        {
            scan.Token.ThrowIfCancellationRequested();
            byte[] header = scan.Read(file, 0, SiglusArchive.SceneHeaderSize);
            if (!SiglusArchive.TrySceneHeader(header, file.Length) ||
                !TrySceneDirectory(file, scan.Token, out int count, out bool keyed, out _) ||
                !HasCompanion(scan, file.Directory, ovkCompanions)) continue;
            roots.Add(file.Directory);
            owned.Add(file.Path);
            Add(scan, file, file.Directory, SceneFormat, "archive", count, keyed ? "92 字节场景目录通过，附加密钥在读取时核验" : "92 字节场景目录通过");
        }
        if (roots.Count == 0) return owned;

        var boundaries = scan.Executables.Where(exe => exe.ValidPe && exe.Role != "helper")
            .Select(exe => Path.GetDirectoryName(exe.Path)!).ToHashSet(Names);
        foreach (var file in scan.Files.Where(file => Names.Equals(file.Name, "SEEN.TXT")))
            if (file.Length >= 80_464 && scan.DirectFiles(file.Directory).Any(other => Names.Equals(other.Name, "GAMEEXE.INI")))
                boundaries.Add(file.Directory);
        foreach (var file in scan.Files.Where(file => Names.Equals(file.Name, "kineticdata.pak")))
            if (KineticArchive.LooksLike(scan.Read(file, 0, (int)Math.Min(64, file.Length)), file.Length))
                boundaries.Add(file.Directory);
        foreach (var file in scan.Files)
        {
            scan.Token.ThrowIfCancellationRequested();
            string? root = Root(file.Directory, roots, boundaries, scan);
            if (root == null || owned.Contains(file.Path) ||
                Reader(Path.GetRelativePath(root, file.Path)) is not { } type) continue;
            owned.Add(file.Path);
            if (type == SceneFormat)
            {
                bool valid = TrySceneDirectory(file, scan.Token, out int count, out _, out string issue);
                Add(scan, file, root, type, "archive", count, "同根汉化场景包", valid ? "" : issue, valid);
            }
            else if (type == ConfigFormat)
            {
                bool valid = SiglusArchive.TryGameexeHeader(scan.Read(file, 0, (int)Math.Min(16, file.Length)), file.Length);
                Add(scan, file, root, type, "archive", valid ? 1 : 0, "同根 Gameexe 配置",
                    valid ? "" : "Gameexe 头待核", valid);
            }
            else if (type == Ovk)
            {
                var known = ovkCompanions.GetValueOrDefault(file.Path);
                if (scan.ChooseReader != null && BatchProbe.Inspect(scan, file,
                    scan.Read(file, 0, (int)Math.Min(WrappedPictures.ProbeLength(file.Extension), file.Length)),
                    plannedOnly: true, siglusBank: known, siglusRoot: root)) continue;
                try { scan.Findings.Add(known ?? ProbeOvk(scan, file, root)); }
                catch (Exception error) when (error is InvalidDataException or OverflowException)
                { Add(scan, file, root, type, "archive", 0, "Siglus koe·OVK", error.Message, valid: false); }
            }
            else Add(scan, file, root, type, "resource", 1, "Siglus 同根资源目录 · 导出时核验载荷");
        }
        return owned;
    }

    private static string? Root(string directory, HashSet<string> roots, HashSet<string> boundaries, ScanInventory scan)
    {
        for (DirectoryInfo? folder = new(directory); folder != null && scan.Inside(folder.FullName); folder = folder.Parent)
        {
            if (roots.Contains(folder.FullName)) return folder.FullName;
            if (boundaries.Contains(folder.FullName)) break;
        }
        return null;
    }

    private static bool HasCompanion(ScanInventory scan, string root, Dictionary<string, FormatFinding> ovkCompanions)
    {
        if (scan.DirectFiles(root).Any(file => Names.Equals(file.Name, "Gameexe.dat") &&
            SiglusArchive.TryGameexeHeader(scan.Read(file, 0, (int)Math.Min(file.Length, 16)), file.Length))) return true;
        foreach (var file in scan.DirectFiles(Path.Combine(root, "g00")).Where(file => file.Extension is ".g00" or ".g01").Take(16))
            if (SiglusImages.HasHeader(scan.Read(file, 0, 9), file.Length)) return true;
        foreach (var file in scan.DirectFiles(Path.Combine(root, "koe")).Where(file => file.Extension == ".ovk").Take(8))
        {
            try { ovkCompanions[file.Path] = ProbeOvk(scan, file, root); return true; }
            catch (Exception error) when (error is InvalidDataException or OverflowException) { }
        }
        return false;
    }

    private static FormatFinding ProbeOvk(ScanInventory scan, ScanFile file, string root) =>
        IndexedAudioAndPack.Probe(scan, file, scan.Read(file, 0, 4), "ovk", Id, Ovk, root);

    private static bool TrySceneDirectory(ScanFile file, CancellationToken token, out int count, out bool keyed, out string issue)
    {
        count = 0;
        keyed = false;
        try
        {
            using var source = File.OpenRead(file.Path);
            if (source.Length != file.Length) { issue = "扫描期间来源长度变化"; return false; }
            if (!SiglusArchive.TryReadSceneDirectory(source, out var entries, out keyed, out issue, token)) return false;
            count = entries.Count;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { issue = error.Message; return false; }
    }

    private static void Add(ScanInventory scan, ScanFile file, string root, string format, string role, long entries,
        string evidence, string warning = "", bool valid = true)
    {
        scan.Findings.Add(new()
        {
            File = file, RecognitionRoot = root, EngineId = Id, Format = format, Role = role, Entries = entries, Strong = valid && format == SceneFormat,
            Description = evidence, Warning = warning, NativeReadable = true,
            Coverage = role != "archive" ? null : new()
            {
                DirectoryReadable = valid, DirectoryEntries = entries, ContentEntries = entries
            }
        });
    }

    private static string? Reader(string relative)
    {
        string[] parts = relative.Replace('\\', '/').ToLowerInvariant().Split('/');
        if (parts.Length == 1)
            return parts[0] switch
            {
                "scene.chs" => SceneFormat,
                "gameexe.dat" or "gameexe.chs" => ConfigFormat,
                _ => null
            };
        return (parts[0], Path.GetExtension(parts[^1])) switch
        {
            ("g00", ".g00") => G00,
            ("g00", ".g01") => G01,
            ("koe", ".ovk") when parts.Length == 2 => Ovk,
            ("koe" or "bgm" or "wav", ".nwa") => Nwa,
            ("koe" or "bgm" or "wav", ".ogg" or ".wav") => Audio,
            ("mov", ".omv" or ".mpg" or ".mpeg") => Movie,
            ("dat", ".cgm" or ".tcr") => Metadata,
            _ => null
        };
    }

    internal static IEnumerable<ResourceSlice> Read(GameCandidate game, List<string> warnings, CancellationToken token,
        Action<string, string, string>? reject)
    {
        var completedConfig = new HashSet<string>(Names);
        foreach (string path in game.Packages.Where(path => game.PackageReaders.GetValueOrDefault(path) == SceneFormat))
        {
            token.ThrowIfCancellationRequested();
            foreach (var slice in NativeArchives.ReadChecked(ReadScene(path, game, completedConfig, token, reject),
                path, warnings, reject, isolateSourceErrors: true))
                yield return slice;
        }
        foreach (string path in game.Packages)
        {
            token.ThrowIfCancellationRequested();
            string type = game.PackageReaders[path];
            if (type == SceneFormat || completedConfig.Contains(path)) continue;
            foreach (var slice in NativeArchives.ReadChecked(ReadFile(game.Root, path, type, token, reject),
                path, warnings, reject, isolateSourceErrors: true))
                yield return slice;
        }
    }

    private static IEnumerable<ResourceSlice> ReadScene(string path, GameCandidate game, HashSet<string> completedConfig,
        CancellationToken token, Action<string, string, string>? reject)
    {
        ProjectOrganizer.CheckPath(game.Root, path);
        bool patch = Names.Equals(Path.GetFileName(path), "scene.chs");
        string config = Path.Combine(game.Root, patch ? "gameexe.chs" : "Gameexe.dat");
        bool hasConfig = game.PackageReaders.GetValueOrDefault(config) == ConfigFormat;
        using var source = File.OpenRead(path);
        using var companion = hasConfig ? OpenConfiguration(game.Root, config, reject) : null;
        byte[] configBytes;
        try { configBytes = ReadConfiguration(companion); }
        catch (IOException error)
        {
            reject?.Invoke(config, Path.GetFileName(config), error.Message);
            configBytes = [];
        }
        if (!SiglusArchive.TryReadScenes(source, configBytes, out var files, out var configuration, out string issue,
            cancellationToken: token))
        {
            reject?.Invoke(path, Path.GetFileName(path), issue);
            yield return Retain(path, source.Length, issue);
            yield break;
        }
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            string name = file.Entry.Name + ".ss";
            yield return new(path, name, file.Entry.Offset, file.Entry.StoredSize, file.Data, SceneFormat)
            {
                ArchiveIndex = file.Entry.Index, ArchiveLayout = patch ? ScenePatch : SceneBase,
                ArchiveMember = name, OriginalName = name, RequiredSourcePaths = configuration?.UsesExtraKey == true ? [config] : null
            };
        }
        if (companion != null && configuration != null)
        {
            completedConfig.Add(config);
            yield return DecodedConfig(config, companion.Length, configuration, path);
        }
    }

    private static FileStream? OpenConfiguration(string root, string path, Action<string, string, string>? reject)
    {
        try
        {
            ProjectOrganizer.CheckPath(root, path);
            return File.OpenRead(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            reject?.Invoke(path, Path.GetFileName(path), error.Message);
            return null;
        }
    }

    private static IEnumerable<ResourceSlice> ReadFile(string root, string path, string type, CancellationToken token,
        Action<string, string, string>? reject)
    {
        ProjectOrganizer.CheckPath(root, path);
        string name = Path.GetFileName(path);
        using var stream = File.OpenRead(path);
        if (type == ConfigFormat)
        {
            if (SiglusArchive.TryReadGameexe(ReadConfiguration(stream), out var config, out string diagnostic,
                cancellationToken: token))
                yield return DecodedConfig(path, stream.Length, config, null);
            else
            {
                reject?.Invoke(path, name, diagnostic);
                yield return Retain(path, stream.Length, diagnostic);
            }
            yield break;
        }
        if (type == Ovk)
        {
            using var tracks = IndexedAudioAndPack.Read(path, true, token, reject, "OVK", distinctVoiceSlots: true).GetEnumerator();
            string failure = "没有音轨通过 OVK 载荷核验。";
            bool valid = false;
            try { valid = tracks.MoveNext(); }
            catch (Exception error) when (error is InvalidDataException or OverflowException or EndOfStreamException)
            { failure = error.Message; }
            if (valid)
            {
                do { yield return tracks.Current with { Decoder = Ovk, ArchiveLayout = Ovk }; }
                while (tracks.MoveNext());
            }
            else
            {
                reject?.Invoke(path, name, failure);
                yield return Retain(path, stream.Length, failure);
            }
            yield break;
        }
        if (type == Nwa)
        {
            byte[]? wave = null;
            string? failure = null;
            try
            {
                if (stream.Length is < 44 or > 64L * 1024 * 1024) throw new InvalidDataException("NWA 来源长度超出范围。");
                byte[] raw = new byte[(int)stream.Length];
                stream.ReadExactly(raw);
                if (!RealLiveNwa.AcceptsHeader(raw, raw.Length)) throw new InvalidDataException("NWA 头与文件范围不符。");
                wave = RealLiveNwa.Wave(raw, token);
            }
            catch (Exception error) when (error is InvalidDataException or OverflowException or EndOfStreamException)
            { failure = error.Message; }
            if (wave != null) yield return new(path, Path.ChangeExtension(name, ".wav"), 0, stream.Length, wave, Nwa)
                { ArchiveLayout = Nwa, OriginalName = name };
            else
            {
                reject?.Invoke(path, name, failure!);
                yield return Retain(path, stream.Length, failure!);
            }
            yield break;
        }
        yield return new(path, name, 0, stream.Length, Decoder: type);
    }

    private static byte[] ReadConfiguration(FileStream? input)
    {
        if (input == null || input.Length > SiglusArchive.MaximumGameexeBytes) return [];
        byte[] bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }

    private static ResourceSlice DecodedConfig(string path, long size, SiglusGameexe config, string? scene) =>
        new(path, Path.GetFileName(path) + ".ini", 0, size, Encoding.UTF8.GetBytes(config.Text), ConfigFormat)
        {
            OriginalName = Path.GetFileName(path),
            RequiredSourcePaths = config.UsesExtraKey && scene != null ? [scene] : null
        };

    private static ResourceSlice Retain(string path, long size, string reason) =>
        new(path, Path.GetFileName(path), 0, size, Decoder: Retained) { ArchiveLayout = Retained, Issue = reason };

    internal static void Prepare(ProjectSession project, AssetRecord asset, ResourceSlice slice, CancellationToken token)
    {
        string extension = Path.GetExtension(asset.Name);
        string group = asset.Package.Replace('\\', '/').Split('/')[0];
        switch (slice.Decoder)
        {
            case SceneFormat:
                asset.Kind = "script"; asset.Category = "剧情脚本";
                asset.State = slice.ArchiveLayout == ScenePatch ? "Siglus 汉化场景已核验" : "Siglus 原版场景已核验";
                break;
            case ConfigFormat:
                asset.Kind = "metadata"; asset.Category = "脚本与配置"; asset.State = "Siglus Gameexe 配置已核验";
                break;
            case G00 or G01:
                SiglusImages.Publish(project, asset, token);
                break;
            case Ovk or Nwa or Audio:
                asset.Kind = "audio";
                asset.Category = group.ToLowerInvariant() switch { "koe" => "语音", "bgm" => "音乐", _ => "音效" };
                if (slice.Decoder == Audio && !CheckAudio(project, asset, token))
                {
                    asset.Kind = "other"; asset.Category = "待解码资源";
                    asset.Error = "音频头、页序或载荷校验失败。"; asset.State = "原件已保留，音频待核";
                    break;
                }
                asset.State = slice.Decoder == Nwa ? "Siglus NWA 已转 PCM WAV" : slice.Decoder == Ovk ? "Siglus OVK 音轨已校验" : "Siglus 散装音频已核验";
                asset.EntranceCategoryEvidence = $"Siglus {group} 资源目录 · {asset.State}";
                break;
            case Movie:
                asset.Kind = "video"; asset.Category = "视频"; asset.State = "Siglus 视频源";
                asset.EntranceCategoryEvidence = $"Siglus mov 资源目录 · {extension}";
                break;
            case Metadata:
                asset.Kind = "metadata"; asset.Category = "索引与元数据"; asset.State = "Siglus 元数据原件";
                break;
            case Retained:
                asset.Kind = "other"; asset.Category = "待解码资源";
                asset.Error = slice.Issue; asset.State = "Siglus 原件已保留，载荷待核";
                break;
        }
    }

    private static bool CheckAudio(ProjectSession project, AssetRecord asset, CancellationToken token) =>
        new ScriptAudioProof(project.Root, token).IsVerified(asset);

    internal static string[] VoiceMembers(int number)
    {
        string group = (number / 100_000).ToString("D4", CultureInfo.InvariantCulture);
        string clip = number.ToString("D9", CultureInfo.InvariantCulture);
        string slot = (number % 100_000).ToString("D5", CultureInfo.InvariantCulture);
        return [$"koe/{group}/z{clip}.wav", $"koe/{group}/z{clip}.nwa", $"koe/z{group}#{slot}.ogg"];
    }

    internal static List<string> LooseVoiceSources(GameCandidate game) =>
        game.Packages.Where(path => game.PackageReaders.GetValueOrDefault(path) is Nwa or Audio)
            .Select(path => Path.GetRelativePath(game.Root, path).Replace('\\', '/'))
            .Where(path => path.StartsWith("koe/", StringComparison.OrdinalIgnoreCase) &&
                Path.GetExtension(path).ToLowerInvariant() is ".wav" or ".nwa")
            .Distinct(Names).Order(Names).ToList();
}

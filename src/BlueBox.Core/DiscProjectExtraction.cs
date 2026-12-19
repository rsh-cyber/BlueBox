using System.Security.Cryptography;
using System.Text;

namespace BlueBox.Core;

internal sealed class DiscProjectExtraction : IDisposable
{
    private const long MaxStagedBytes = 8L * 1024 * 1024 * 1024;
    private const int MaxStagedFiles = 50_000;
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly List<FileStream> imageHandles = [];
    private readonly Dictionary<string, HashSet<string>> expanded = new(Names);
    private readonly Dictionary<string, HashSet<string>> omitted = new(Names);
    private long stagedBytes;
    private int stagedFiles;

    internal List<PackageCoverage> Coverage { get; } = [];

    internal bool SkipDirectExport(ResourceSlice slice) => slice.Decoder == DiscImages.ReaderKey &&
        (expanded.TryGetValue(slice.Source, out var members) && members.Contains(slice.Name) ||
         omitted.TryGetValue(slice.Source, out var shellFiles) && shellFiles.Contains(slice.Name));

    internal int ExpandedMembers(string image) => expanded.TryGetValue(image, out var members) ? members.Count : 0;
    internal int OmittedMembers(string image) => omitted.TryGetValue(image, out var members) ? members.Count : 0;

    internal void Run(GameCandidate game, ProjectSession parent, IProgress<WorkProgress>? progress, CancellationToken token,
        bool enableSemantic, HashSet<string> checkedSources, Func<GameCandidate, string, MountedDiscInput, ProjectSession> extract,
        Action<AssetRecord> merge)
    {
        var packages = game.Packages.Concat(game.IndependentSources.Keys).ToHashSet(Names);
        foreach (var summary in game.OpticalDiscs)
        {
            token.ThrowIfCancellationRequested();
            if (summary.Installer != null || summary.Archives.Count == 0 || !packages.Contains(summary.Source)) continue;
            if (!game.DiscCompanions.TryGetValue(summary.Source, out var companions))
                throw new InvalidDataException("缺少扫描时的镜像来源清单，请重新扫描。");

            string image = SafeFiles.CheckProjectPath(game.Root, summary.Source);
            var imageHashes = new Dictionary<string, string>(Names);
            foreach (string path in companions.Prepend(image))
            {
                token.ThrowIfCancellationRequested();
                SafeFiles.CheckProjectPath(game.Root, path);
                imageHandles.Add(DiscPaths.Open(path));
                if (checkedSources.Add(path)) ExtractionService.Fingerprint(parent.Document, path, token);
                imageHashes[path] = parent.Document.SourceFingerprints[path];
            }
            var volume = DiscImages.OpenApproved(image, game.Root, token, companions);
            var verified = DiscContentProbe.Inspect(image, volume, token);
            if (verified.Installer != null || !summary.Archives.SequenceEqual(verified.Archives))
                throw new InvalidDataException("盘内封包与扫描结果不符，请重新扫描镜像。");

            string imageLabel = MountedDiscInput.Relative(game.Root, image);
            foreach (var data in volume.DataTracks)
            {
                var hints = verified.Archives.Where(hint => hint.Session == data.Track.Session && hint.Track == data.Track.Number).ToArray();
                if (hints.Length == 0) continue;
                string trackPrefix = DiscImages.DataPrefix(volume, data);
                var shellFiles = DiscContentProbe.InstallerShellFiles(data.Directory.Files, token);
                shellFiles.ExceptWith(hints.Select(hint => hint.Path));
                var selected = SelectFiles(data, hints, shellFiles, token);
                if (selected == null)
                {
                    parent.Document.Notes.Add(imageLabel + " · 盘内暂存超出预算，改为导出盘内可见文件和音轨。");
                    continue;
                }
                if (RunTrack(game, parent, progress, token, enableSemantic, extract, merge, data, hints, selected,
                    image, imageLabel, volume.Info.Format, trackPrefix, imageHashes) && shellFiles.Count > 0)
                {
                    if (!omitted.TryGetValue(image, out var files)) omitted[image] = files = new HashSet<string>(Names);
                    files.UnionWith(shellFiles.Select(file => trackPrefix + file));
                    parent.Document.Notes.Add(imageLabel + $" · 已跳过 {shellFiles.Count} 个系统驱动或安装壳文件。");
                }
            }
        }
    }

    private DiscFile[]? SelectFiles(DiscDataTrack data, IReadOnlyList<DiscArchiveHint> hints,
        HashSet<string> shellFiles, CancellationToken token)
    {
        var files = new List<DiscFile>();
        var archiveNames = hints.Select(hint => hint.Path).ToHashSet(Names);
        var programFolders = new HashSet<string>(Names);
        foreach (var file in data.Directory.Files)
        {
            token.ThrowIfCancellationRequested();
            if (shellFiles.Contains(file.Name)) continue;
            string leaf = Path.GetFileName(file.Name);
            if (Path.GetExtension(leaf).Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
                !Names.Equals(leaf, "install.exe") && !Names.Equals(leaf, "setup.exe")) programFolders.Add(DirectoryOf(file.Name));
        }
        var folders = hints.Select(hint => GameFolder(DirectoryOf(hint.Path), programFolders)).ToHashSet(Names);
        var ancestors = new HashSet<string>(Names);
        foreach (string folder in folders)
            for (string ancestor = folder; ancestor.Length > 0;)
            {
                ancestor = DirectoryOf(ancestor);
                ancestors.Add(ancestor);
            }

        long bytes = 0;
        foreach (var file in data.Directory.Files)
        {
            token.ThrowIfCancellationRequested();
            if (shellFiles.Contains(file.Name)) continue;
            string directory = DirectoryOf(file.Name);
            if (!archiveNames.Contains(file.Name) && (!PotentialSource(file.Name) ||
                (!ancestors.Contains(directory) && !folders.Contains("") && !InGameDirectory(directory, folders)))) continue;
            if (file.Length > MaxStagedBytes - stagedBytes - bytes || files.Count >= MaxStagedFiles - stagedFiles)
                return null;
            files.Add(file);
            bytes += file.Length;
        }
        stagedBytes += bytes;
        stagedFiles += files.Count;
        return files.ToArray();
    }

    private static string GameFolder(string archiveFolder, HashSet<string> programFolders)
    {
        string folder = archiveFolder;
        while (true)
        {
            if (programFolders.Contains(folder)) return folder;
            if (folder.Length == 0) break;
            folder = DirectoryOf(folder);
        }
        folder = archiveFolder;
        while (folder.Length > 0 && ScanInventory.IsResourceDirectory(Path.GetFileName(folder))) folder = DirectoryOf(folder);
        return folder;
    }

    private static bool InGameDirectory(string directory, HashSet<string> folders)
    {
        for (string current = directory; current.Length > 0; current = DirectoryOf(current))
            if (folders.Contains(current)) return true;
        return false;
    }

    private static string DirectoryOf(string path)
    {
        int lastSlash = path.LastIndexOf('/');
        return lastSlash < 0 ? "" : path[..lastSlash];
    }

    private static bool PotentialSource(string path)
    {
        if (DiscImages.IsImagePath(path)) return false;
        string extension = Path.GetExtension(path).ToLowerInvariant();
        return AgentFormatDb.HasExtractableExtension(extension) ||
            AssetKinds.Classify(path).Kind is "image" or "audio" or "script" or "video" ||
            extension is ".exe" or ".dll" or ".tpm" or ".chs" or ".omv" or ".cgm" or ".tcr" or ".pswj" or ".sign" or
                         ".___" or ".nt2" or ".nt3" or ".wdb" or ".lst" or ".hed" or ".sdt" or ".json" or ".xml" or ".lpk";
    }

    private bool RunTrack(GameCandidate game, ProjectSession parent, IProgress<WorkProgress>? progress, CancellationToken token,
        bool enableSemantic, Func<GameCandidate, string, MountedDiscInput, ProjectSession> extract, Action<AssetRecord> merge,
        DiscDataTrack data, DiscArchiveHint[] hints, DiscFile[] selected, string image, string imageLabel, string format,
        string trackPrefix, Dictionary<string, string> imageHashes)
    {
        string stage = SafeFiles.Child(parent.Root, ".bluebox-disc-staging-" + Guid.NewGuid().ToString("N"));
        SafeFiles.CheckProjectPath(parent.Root, stage);
        Directory.CreateDirectory(stage);
        try
        {
            var staged = new Dictionary<string, string>(Names);
            foreach (var file in selected)
            {
                token.ThrowIfCancellationRequested();
                string target = SafeFiles.CheckProjectPath(stage, SafeFiles.Child(stage, file.Name));
                if (!staged.TryAdd(target, SafeFiles.CopyPayload(() => data.OpenFile(file, token), file.Length, target, token)))
                    throw new InvalidDataException("盘内文件名在本机文件系统中冲突：" + file.Name);
                progress?.Report(new WorkProgress { Stage = "暂存盘内资源", Message = imageLabel + "!/" + trackPrefix + file.Name,
                    Current = staged.Count, Total = selected.Length });
            }
            token.ThrowIfCancellationRequested();
            var archivePaths = hints.Select(hint => SafeFiles.Child(stage, hint.Path)).ToHashSet(Names);
            var scanner = new GameScanner(null, null, game.LocalEnginePortableRoot);
            var scan = scanner.ScanDiscContents(stage, token);
            var mount = new MountedDiscInput(stage, image, format, data.Track.Session, data.Track.Number,
                imageLabel + "!/" + trackPrefix, staged, imageHashes);
            bool recognized = false;
            foreach (var entry in scan.Candidates)
            {
                token.ThrowIfCancellationRequested();
                if (!entry.CanStart || entry.CanTrial || !SharesArchive(entry, archivePaths)) continue;
                if (Names.Equals(entry.Title, Path.GetFileName(stage))) entry.Title = Path.GetFileNameWithoutExtension(image);
                // Separate immutable output namespaces for equal package names on different discs or tracks.
                string identity = imageLabel + "!/" + data.Track.Session + "/" + data.Track.Number + "/" +
                    MountedDiscInput.Relative(stage, entry.Root) + "/" + entry.EngineId;
                string entrance = "disc-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToUpperInvariant())))[..24].ToLowerInvariant();
                string output = GameEntrances.ChildFolder(parent.Root, entrance);
                var child = extract(entry, output, mount);
                ProjectTextService.Run(child, progress, token, buildVoiceIndex: false, enableSemantic: enableSemantic);
                PgdConversionService.Run(child, progress, token);
                ResourceGroups.Apply(child, token);
                MergeChild(parent, child, entrance, image, data, trackPrefix, stage, merge, token);
                recognized = true;
            }
            if (!recognized) parent.Document.Notes.Add(imageLabel + " · 盘内目录未通过原生入口验证，已保留可见文件。");
            return recognized;
        }
        finally { DeleteStage(parent.Root, stage); }
    }

    private static void DeleteStage(string root, string stage)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(SafeFiles.CheckProjectPath(root, stage), recursive: true);
                return;
            }
            catch (DirectoryNotFoundException) { return; }
            catch (IOException) when (attempt < 3) { Thread.Sleep(50 * (attempt + 1)); }
        }
    }

    private static bool SharesArchive(GameCandidate entry, HashSet<string> paths) =>
        entry.Packages.Any(paths.Contains) || entry.IndependentSources.Keys.Any(paths.Contains) ||
        entry.AdditionalEntrances.Any(other => SharesArchive(other, paths));

    private void MergeChild(ProjectSession parent, ProjectSession child, string entrance, string image,
        DiscDataTrack data, string trackPrefix, string stage, Action<AssetRecord> merge, CancellationToken token)
    {
        var project = new DiscProjectProjection(child, parent.Root, entrance);
        var visible = data.Directory.Files.Select(file => file.Name).ToHashSet(Names);
        foreach (var row in child.Document.PackageCoverage)
        {
            token.ThrowIfCancellationRequested();
            Coverage.Add(row.WithSource(project.Source(row.Source)));
            if (row.Incomplete || row.ExportedContent == 0 || row.Temporary) continue;
            string logical = MountedDiscInput.Relative(stage, SafeFiles.Child(child.Document.SourceRoot, row.Source));
            if (!visible.Contains(logical)) continue;
            if (!expanded.TryGetValue(image, out var members)) expanded[image] = members = new HashSet<string>(Names);
            members.Add(trackPrefix + logical);
        }
        foreach (var asset in child.Assets)
        {
            token.ThrowIfCancellationRequested();
            merge(project.Asset(asset));
        }
        if (!parent.Document.AdditionalEntrances.Contains(entrance, Names)) parent.Document.AdditionalEntrances.Add(entrance);
    }

    public void Dispose()
    {
        foreach (var handle in imageHandles) handle.Dispose();
    }
}

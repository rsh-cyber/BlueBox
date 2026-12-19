namespace BlueBox.Core;

internal sealed record DiscDataTrack(TrackInfo Track, DiscDirectory Directory)
{
    internal Stream OpenFile(DiscFile file, CancellationToken token) => DiscPayloads.OpenFile(Track, file, token);
}

internal sealed record DiscVolume(DiscInfo Info, IReadOnlyList<DiscDataTrack> DataTracks,
    IReadOnlyList<TrackInfo> AudioTracks, IReadOnlyList<string> Warnings)
{
    internal long Entries => DataTracks.Sum(track => (long)track.Directory.Files.Count) + AudioTracks.Count;
}

internal static class DiscImages
{
    internal const string ReaderKey = "OPTICAL/DISC";
    internal const string AudioLayout = "CD-DA";
    private const int MaxEntries = 200_000;

    private static bool IsDescriptor(string extension) => extension is ".cue" or ".mds" or ".ccd" or ".nrg" or ".cdi" or ".c2d";
    private static bool IsBare(string extension) => extension is ".iso" or ".udf" or ".mdf";
    internal static bool IsImagePath(string path)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        return IsDescriptor(extension) || IsBare(extension);
    }

    internal static HashSet<string> Register(ScanInventory scan)
    {
        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var companions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = scan.Files.Where(file => IsDescriptor(file.Extension) || IsBare(file.Extension))
            .OrderBy(file => IsBare(file.Extension)).ThenBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        if (candidates.Length == 0) return owned;
        var visible = scan.Files.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in candidates)
        {
            scan.Token.ThrowIfCancellationRequested();
            if (companions.Contains(file.Path)) continue;
            try
            {
                var volume = Open(file.Path, scan.Selected, scan.Token, companion =>
                {
                    if (companions.Contains(companion))
                        throw new InvalidDataException("伴随文件已由另一镜像描述文件认领：" + Path.GetFileName(companion));
                    return visible.Contains(companion) || scan.AcceptsDirectDiscCompanion(companion);
                });
                if (volume.Entries == 0) throw new InvalidDataException("镜像目录没有可导出的文件或音轨。");
                var inner = DiscContentProbe.Inspect(file.Path, volume, scan.Token);
                string warning = string.Join("；", volume.Warnings);
                scan.Findings.Add(new FormatFinding
                {
                    File = file, EngineId = "catalog-archives", ReaderKey = ReaderKey, Format = volume.Info.Format,
                    Role = "archive", NativeReadable = true, Strong = true, Entries = volume.Entries,
                    DiscCompanions = volume.Info.Companions.ToArray(),
                    OpticalDisc = inner,
                    Description = $"已验证 {volume.Info.Sessions.Count} 个会话、{volume.DataTracks.Count} 条数据轨及 {volume.AudioTracks.Count} 条 CD-DA 音轨。",
                    Warning = warning,
                    Coverage = new PackageCoverage
                    {
                        DirectoryReadable = true, DirectoryEntries = volume.Entries, ContentEntries = volume.Entries,
                        DirectoryIsPartial = volume.Warnings.Count > 0
                    }
                });
                owned.Add(file.Path);
                companions.UnionWith(volume.Info.Companions);
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                scan.Note("光盘镜像 " + file.Name + "：" + ex.Message);
            }
        }
        scan.RemoveDiscCompanions(companions);
        return owned;
    }

    internal static DiscVolume Open(string path, string root, CancellationToken token,
        Func<string, bool>? allowCompanion = null)
    {
        path = SafeFiles.CheckProjectPath(root, path);
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (IsBare(extension)) return OpenBare(path, root, token, extension);

        bool Allow(string companion) => !IsDescriptor(Path.GetExtension(companion).ToLowerInvariant()) &&
            (allowCompanion == null || allowCompanion(companion));
        var disc = extension == ".cue" ? CueDiscImage.Read(path, token, Allow) : DiscImageToc.Read(path, token, Allow);
        if (disc == null) throw new InvalidDataException("无法识别光盘镜像描述格式。");
        foreach (string companion in disc.Companions)
            SafeFiles.CheckProjectPath(root, companion);

        var data = new List<DiscDataTrack>();
        var audio = new List<TrackInfo>();
        var warnings = new List<string>();
        long entries = 0;
        foreach (var track in disc.Sessions.SelectMany(session => session.Tracks))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (track.Mode == TrackMode.Audio)
                {
                    using var reader = new DiscTrackReader(track);
                    DiscPayloads.WaveLength(track);
                    audio.Add(track);
                    entries++;
                }
                else
                {
                    var directory = ReadDirectory(track, root, token, out string? warning);
                    data.Add(new(track, directory));
                    entries += directory.Files.Count;
                    if (warning != null) warnings.Add(TrackWarning(track, warning));
                }
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                warnings.Add(TrackWarning(track, ex.Message));
            }
            if (entries > MaxEntries) throw new InvalidDataException("光盘镜像条目超过上限。");
        }
        if (data.Count == 0 && audio.Count == 0)
            throw new InvalidDataException(warnings.FirstOrDefault() ?? "镜像描述缺少可读的轨道。");
        string format = disc.Format switch { "MDS" => "MDF/MDS", "CCD" => "CCD/IMG", _ => disc.Format };
        return new(disc with { Format = format }, data, audio, warnings);
    }

    private static string TrackWarning(TrackInfo track, string message) => $"第 {track.Session} 会话第 {track.Number} 轨：{message}";

    private static DiscVolume OpenBare(string path, string root, CancellationToken token, string extension)
    {
        using var source = DiscPaths.Open(path);
        long length = source.Length;
        string? failure = null;
        foreach (int size in new[] { 2048, 2352, 2368, 2448, 2336, 2324 })
        {
            token.ThrowIfCancellationRequested();
            if (length % size != 0 || length / size < 17) continue;
            TrackMode? mode = size switch
            {
                2048 => TrackMode.Mode1, 2324 => TrackMode.Mode2Form2, 2336 => TrackMode.Mode2,
                _ => ProbeRawMode(source, size)
            };
            if (!mode.HasValue) continue;
            var track = new TrackInfo(1, path, 0, length / size, mode.Value, size);
            try
            {
                var directory = ReadDirectory(track, root, token, out string? warning);
                string format = extension == ".mdf" ? "MDF / " + directory.Format : directory.Format;
                return new(new DiscInfo(format, [new SessionInfo(1, [track])], []), [new(track, directory)], [],
                    warning == null ? [] : [warning]);
            }
            catch (InvalidDataException ex) { failure ??= ex.Message; }
        }
        throw new InvalidDataException(failure ?? "镜像未通过扇区布局与 ISO 9660/UDF 目录验证。");
    }

    private static TrackMode? ProbeRawMode(FileStream source, int size)
    {
        Span<byte> header = stackalloc byte[16];
        // The system area can be blank or damaged. Use the volume descriptor or UDF anchor first.
        foreach (int sector in new[] { 16, 256, 0 })
        {
            source.Position = (long)sector * size;
            if (source.Position > source.Length - header.Length) continue;
            source.ReadExactly(header);
            int mode = DiscSectorReader.RawMode(header);
            if (mode != 0) return mode == 1 ? TrackMode.Mode1 : TrackMode.Mode2;
        }
        return null;
    }

    private static DiscDirectory ReadDirectory(TrackInfo track, string root, CancellationToken token, out string? warning)
    {
        using var reader = new DiscSectorReader(track);
        DiscDirectory? iso = null, udf = null;
        string? isoError = null, udfError = null;
        try { iso = IsoDiscFileSystem.Read(reader, root, token); }
        catch (InvalidDataException ex) { isoError = ex.Message; }
        try { udf = UdfDiscFileSystem.Read(reader, root, token); }
        catch (InvalidDataException ex) { udfError = ex.Message; }
        warning = udf != null ? isoError : udfError;
        if (udf != null && iso != null)
            return (udf.Files.Count > 0 ? udf : iso) with { Format = "ISO/UDF" };
        return udf ?? iso ?? throw new InvalidDataException(udfError ?? isoError ?? "未找到有效的 ISO 9660/UDF 文件系统。");
    }

    internal static IEnumerable<ResourceSlice> Read(string path, string root, CancellationToken token,
        IReadOnlyList<string> approvedCompanions)
    {
        var volume = OpenApproved(path, root, token, approvedCompanions);
        int index = 0;
        string[] companions = volume.Info.Companions.ToArray();
        foreach (var data in volume.DataTracks)
        {
            string prefix = DataPrefix(volume, data);
            foreach (var file in data.Directory.Files)
            {
                token.ThrowIfCancellationRequested();
                yield return new ResourceSlice(path, prefix + file.Name, data.Track.Offset, file.Length, Decoder: ReaderKey)
                {
                    ArchiveIndex = index++, ArchiveLayout = data.Directory.Format, OriginalName = file.Name,
                    RequiredSourcePaths = companions, OpenPayload = () => data.OpenFile(file, token)
                };
            }
        }
        if (volume.AudioTracks.Count == 0) yield break;
        string tracks = AudioFolder(volume.DataTracks, token);
        foreach (var track in volume.AudioTracks)
        {
            token.ThrowIfCancellationRequested();
            string name = $"{tracks}/Track{track.Number:D2}.wav";
            yield return new ResourceSlice(path, name, track.Offset, DiscPayloads.WaveLength(track), Decoder: ReaderKey)
            {
                ArchiveIndex = index++, ArchiveLayout = AudioLayout, OriginalName = name,
                RequiredSourcePaths = companions, OpenPayload = () => DiscPayloads.OpenWave(track, token)
            };
        }
    }

    internal static bool IsAudioTrack(AssetRecord asset) => asset.Kind == "audio" && asset.ArchiveLayout == AudioLayout;

    internal static string DataPrefix(DiscVolume volume, DiscDataTrack data) =>
        volume.DataTracks.Count > 1 ? $"Session{data.Track.Session:D2}/Track{data.Track.Number:D2}/" : "";

    internal static DiscVolume OpenApproved(string path, string root, CancellationToken token,
        IReadOnlyList<string> approvedCompanions)
    {
        var approved = approvedCompanions.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var volume = Open(path, root, token, approved.Contains);
        if (!approved.SetEquals(volume.Info.Companions))
            throw new InvalidDataException("镜像描述文件的伴随来源已变化，请重新扫描。");
        return volume;
    }

    private static string AudioFolder(IReadOnlyList<DiscDataTrack> tracks, CancellationToken token)
    {
        if (tracks.Count != 1) return "Tracks";
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in tracks[0].Directory.Files)
        {
            token.ThrowIfCancellationRequested();
            int separator = file.Name.IndexOf('/');
            directories.Add(separator < 0 ? file.Name : file.Name[..separator]);
        }
        string name = "Tracks";
        for (int i = 2; directories.Contains(name); i++) name = "Tracks-" + i;
        return name;
    }

    private static bool IsReadFailure(Exception ex) => ex is InvalidDataException or IOException or UnauthorizedAccessException or OverflowException;
}

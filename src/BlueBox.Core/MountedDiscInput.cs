namespace BlueBox.Core;

/// <summary>The location of a native extraction inside a disc image.</summary>
public sealed record DiscProjectSource(string Image, string Format, int Session, int Track,
    string Directory, string Prefix, IReadOnlyDictionary<string, string> MemberFingerprints);

internal sealed class MountedDiscInput(string stagingRoot, string image, string format, int session, int track,
    string trackPrefix, IReadOnlyDictionary<string, string> stagedHashes, IReadOnlyDictionary<string, string> imageHashes)
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal DiscProjectSource Bind(ProjectDocument document, string root, bool existing)
    {
        SafeFiles.CheckProjectPath(stagingRoot, root);
        string relative = Relative(stagingRoot, root);
        string prefix = trackPrefix + (relative == "." ? "" : relative + "/");
        var hashes = stagedHashes.Where(item => SafeFiles.Within(item.Key, root))
            .ToDictionary(item => Relative(stagingRoot, item.Key), item => item.Value, Names);
        var source = new DiscProjectSource(image, format, session, track, relative, prefix, hashes);
        if (existing)
        {
            var previous = document.DiscSource;
            if (previous == null || !Names.Equals(previous.Image, image) || previous.Session != session || previous.Track != track ||
                !Names.Equals(previous.Directory, relative) || !Names.Equals(previous.Prefix, prefix) ||
                !SameFingerprints(document.SourceFingerprints, imageHashes))
                throw new IOException("盘内子项目的镜像来源已变化，请使用新输出目录。");
        }
        document.DiscSource = source;
        document.MountedDisc = this;
        document.SourceRoot = root;
        document.SourceFingerprints = stagedHashes.Where(item => SafeFiles.Within(item.Key, root))
            .ToDictionary(item => item.Key, item => item.Value, Names);
        return source;
    }

    internal ProjectDocument PersistedDocument(ProjectDocument document)
    {
        var copy = document.Copy();
        copy.MountedDisc = null;
        copy.SourceRoot = image;
        copy.SourceFingerprints = new(imageHashes, Names);
        copy.ArchiveCompanions = null; // The physical image and all of its companions are fingerprinted above.
        copy.Notes = document.Notes.Select(Clean).ToList();
        return copy;
    }

    internal string Clean(string message) => message.Replace(stagingRoot, trackPrefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
        .Replace(stagingRoot.Replace('\\', '/'), trackPrefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    internal static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static bool SameFingerprints(IReadOnlyDictionary<string, string> previous,
        IReadOnlyDictionary<string, string> current) => previous.Count == current.Count && previous.All(entry =>
        current.TryGetValue(entry.Key, out string? hash) && Names.Equals(entry.Value, hash));
}

using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record UnityVirtualPath(string Path, string Source);

    private sealed class UnityVirtualPaths
    {
        private readonly Dictionary<string, Dictionary<long, UnityVirtualPath>> members = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Dictionary<long, UnityVirtualPath>?> byLeaf = new(StringComparer.OrdinalIgnoreCase);

        internal UnityVirtualPaths(IEnumerable<string> names)
        {
            foreach (string name in names)
            {
                var paths = new Dictionary<long, UnityVirtualPath>();
                members.Add(name, paths);
                string leaf = Path.GetFileName(name);
                if (!byLeaf.TryAdd(leaf, paths)) byLeaf[leaf] = null; // An ambiguous leaf cannot resolve a pointer.
            }
        }

        internal UnityVirtualPath? Find(string member, long pathId) => members[member].GetValueOrDefault(pathId);

        internal void Add(string originalMember, long pathId, UnityVirtualPath virtualPath)
        {
            string member = originalMember.Replace('\\', '/');
            if (member.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)) member = member[9..].TrimStart('/');
            if (!members.TryGetValue(member, out var paths) && !byLeaf.TryGetValue(Path.GetFileName(member), out paths)) return;
            if (paths == null) return;
            paths.TryAdd(pathId, virtualPath);
        }
    }

    private static void AddUnityResourceManagerPaths(UnityAssetIndex target, UnityVirtualPaths paths)
    {
        string dir = Path.GetDirectoryName(target.Reader.PathName)!;
        foreach (string catalogName in new[] { "globalgamemanagers", "globalgamemanagers.assets" })
        {
            if (target.Name.Equals(catalogName, StringComparison.OrdinalIgnoreCase)) continue;
            string path = Path.Combine(dir, catalogName);
            if (!File.Exists(path)) continue;
            try
            {
                ProjectOrganizer.CheckPath(target.Reader.Root, path);
                using var file = File.OpenRead(path);
                var source = ReadUnityAssetIndex(new(file, target.Reader.Cancellation, target.Reader.Root));
                AddUnityContainerPaths(source, paths, resourceManagerOnly: true);
            }
            catch (Exception e) when (IsInvalidUnityObject(e))
            {
                // The sibling index is optional for decoding this file. Use local names if it cannot be read.
            }
        }
    }

    private static void AddUnityContainerPaths(UnityAssetIndex index, UnityVirtualPaths paths, bool resourceManagerOnly = false)
    {
        foreach (var obj in index.Objects)
        {
            if (obj.Type != 147 && (obj.Type != 142 || resourceManagerOnly)) continue;
            var fields = index.Fields(obj);
            bool bundle = obj.Type == 142;
            try
            {
                SkipUnityObjectPrefix(index, fields, named: bundle);
                int preloadCount = 0;
                if (bundle)
                {
                    fields.AlignedString();
                    preloadCount = UnityCount(fields.Int());
                    fields.Skip(preloadCount * (fields.Version >= 14 ? 12 : 8));
                }
                int count = UnityCount(fields.Int());
                var candidates = new List<(string Member, long Id, UnityVirtualPath Path)>(count);
                for (int i = 0; i < count; i++)
                {
                    index.Reader.Cancellation.ThrowIfCancellationRequested();
                    string? name = SafeUnityName(fields.AlignedString());
                    if (bundle)
                    {
                        int start = fields.Int(), length = fields.Int();
                        Check(length >= 0 && (length == 0 && start == -1 ||
                            start >= 0 && start <= preloadCount && length <= preloadCount - start));
                    }
                    int fileId = fields.Int();
                    long pathId = fields.Version >= 14 ? fields.Long() : fields.Int();
                    if (name == null || pathId == 0 || fileId < 0 || fileId > index.Externals.Length) continue;
                    string member = fileId == 0 ? index.Name : index.Externals[fileId - 1];
                    candidates.Add((member, pathId, new(name, bundle ? "AssetBundle (142)" : "ResourceManager (147)")));
                }
                foreach (var hint in candidates) paths.Add(hint.Member, hint.Id, hint.Path);
            }
            catch (Exception e) when (IsInvalidUnityObject(e))
            {
                // Preserve extraction and point to the malformed catalog if this is the file being exported.
                if (!resourceManagerOnly)
                    index.Reader.Add(obj.Type + "-container", obj.Offset, obj.Size, Storage.UnityObjectPending,
                        mask: Encoding.UTF8.GetBytes(e.Message));
            }
        }
    }
}

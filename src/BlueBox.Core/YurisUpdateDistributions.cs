namespace BlueBox.Core;

internal static class YurisUpdateDistributions
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal static HashSet<ScanFile> FindCopies(ScanInventory scan)
    {
        var copies = new HashSet<ScanFile>();
        var packageDirectories = scan.Files.Where(file => file.Extension == ".ypf" && Names.Equals(Path.GetFileName(file.Directory), "pac"))
            .GroupBy(file => file.Directory, Names);
        foreach (var archives in packageDirectories)
        {
            scan.Token.ThrowIfCancellationRequested();
            var payload = new DirectoryInfo(Path.GetDirectoryName(archives.Key)!);
            bool hasUpdater = Names.Equals(payload.Name, "data");
            var distribution = hasUpdater ? payload.Parent : payload;
            var update = distribution?.Parent;
            var patchFolder = update?.Parent;
            var installed = patchFolder?.Parent;
            if (distribution == null || update == null || patchFolder?.Name is not ("补丁" or "補丁") ||
                installed == null || !scan.Inside(installed.FullName) ||
                !Names.Equals(distribution.Name, update.Name + (hasUpdater ? "_for package" : "_for download"))) continue;

            var distributionFiles = scan.DirectFiles(distribution.FullName);
            if (!distributionFiles.Any(file => Names.Equals(file.Name, "readme.txt")) ||
                hasUpdater && !distributionFiles.Any(file => Names.Equals(file.Name, "Updater.exe"))) continue;

            var executables = scan.DirectFiles(payload.FullName).Where(file => file.Extension == ".exe").ToArray();
            if (executables is not [var launcher] || launcher.Length < 64) continue;
            var understood = archives.Append(launcher).Concat(distributionFiles.Where(file =>
                Names.Equals(file.Name, "readme.txt") || hasUpdater && Names.Equals(file.Name, "Updater.exe"))).ToHashSet();
            // An update can also carry distinct patches. Keep its ownership boundary when any such file is present.
            if (scan.Files.Any(file => !understood.Contains(file) && SafeFiles.Within(file.Path, distribution.FullName))) continue;
            var installedLaunchers = scan.DirectFiles(installed.FullName).Where(file => Names.Equals(file.Name, launcher.Name)).ToArray();
            if (installedLaunchers is not [var installedLauncher] || !EqualFiles(launcher, installedLauncher, scan.Token)) continue;

            var installedArchives = scan.DirectFiles(Path.Combine(installed.FullName, "pac"))
                .Where(file => file.Extension == ".ypf").ToLookup(file => file.Name, Names);
            if (!archives.All(archive => installedArchives[archive.Name].Take(2).ToArray() is [var active] &&
                archive.Length >= 32 && scan.Read(archive, 0, 4).AsSpan().SequenceEqual("YPF\0"u8) &&
                EqualFiles(archive, active, scan.Token))) continue;

            // These packages only distribute files that are already installed at the same relative paths.
            copies.Add(launcher);
            copies.UnionWith(archives);
        }
        return copies;
    }

    private static bool EqualFiles(ScanFile candidate, ScanFile installed, CancellationToken token)
    {
        if (candidate.Length != installed.Length) return false;
        try
        {
            using var copy = File.OpenRead(candidate.Path);
            using var original = File.OpenRead(installed.Path);
            if (copy.Length != candidate.Length || original.Length != installed.Length) return false;

            int capacity = (int)Math.Min(64 * 1024, candidate.Length);
            byte[] copyBuffer = new byte[capacity], originalBuffer = new byte[capacity];
            for (long remaining = candidate.Length; remaining > 0;)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(capacity, remaining);
                copy.ReadExactly(copyBuffer.AsSpan(0, count));
                original.ReadExactly(originalBuffer.AsSpan(0, count));
                if (!copyBuffer.AsSpan(0, count).SequenceEqual(originalBuffer.AsSpan(0, count))) return false;
                remaining -= count;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

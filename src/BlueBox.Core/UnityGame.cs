namespace BlueBox.Core;

internal static class UnityGame
{
    internal const string Id = "unity", Engine = "Unity";
    internal const string Bundle = "UNITY/FS", Serialized = "ASSETS/UNITY";

    internal static HashSet<string> Register(ScanInventory scan)
    {
        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var manager in scan.Files.Where(file => file.Name.Equals("globalgamemanagers", StringComparison.OrdinalIgnoreCase)))
        {
            var data = new DirectoryInfo(manager.Directory);
            if (!data.Name.EndsWith("_Data", StringComparison.OrdinalIgnoreCase) ||
                !LegacyArchives.UnityAssetsHeader(Prefix(scan, manager), manager.Length)) continue;
            string root = data.Parent is { } parent && scan.Inside(parent.FullName) ? parent.FullName : data.FullName;
            string streaming = Path.Combine(data.FullName, "StreamingAssets");
            foreach (var file in scan.Files.Where(file => SafeFiles.Within(file.Path, data.FullName)))
            {
                scan.Token.ThrowIfCancellationRequested();
                if (owned.Contains(file.Path)) continue;
                byte[] header = file == manager ? [] : Prefix(scan, file);
                string? format = file == manager || LegacyArchives.UnityAssetsHeader(header, file.Length) ? Serialized :
                    SafeFiles.Within(file.Path, streaming) && LegacyArchives.HasUnityFsSignature(header, out _) &&
                    LegacyArchives.ProbeUnityFs(file.Path, scan.Token) ? Bundle : null;
                if (format == null) continue;
                owned.Add(file.Path);
                int entries = 0;
                string issue = "";
                try
                {
                    using var source = File.OpenRead(file.Path);
                    if (source.Length != file.Length) throw new InvalidDataException("扫描期间来源长度变化。");
                    entries = LegacyArchives.Inspect(source, format, scan.Token, root);
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or OverflowException or ArgumentException)
                {
                    issue = error.Message;
                }
                scan.Findings.Add(new()
                {
                    File = file, RecognitionRoot = root, EngineId = Id, Format = format,
                    Role = "archive", ReaderKey = format, Entries = entries,
                    Strong = issue.Length == 0, NativeReadable = issue.Length == 0,
                    Description = format == Bundle ? "UnityFS 块与成员目录通过结构校验" : "Unity SerializedFile 对象目录",
                    Warning = issue
                });
            }
            scan.AddContentRoot(data.FullName, root);
        }
        return owned;
    }

    private static byte[] Prefix(ScanInventory scan, ScanFile file)
        => scan.Read(file, 0, (int)Math.Min(48, file.Length));
}

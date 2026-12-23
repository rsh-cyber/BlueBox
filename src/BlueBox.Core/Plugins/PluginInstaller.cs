using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace BlueBox.Core;

public sealed record PluginInstallResult(
    PluginPackageManifest Manifest,
    bool Enabled,
    bool ReplacedExisting,
    bool IsOfficial = true,
    PluginProbeResult? ProbeResult = null);

public sealed record PluginArchiveInspection(
    PluginPackageManifest Manifest,
    bool IsOfficial);

internal sealed record PluginTransactionState(
    string TransactionId,
    string PluginId,
    string Operation,
    string? StageDir,
    string? BackupDir,
    string? TargetDir);

public static class PluginInstaller
{
    private const string LockFileName = "plugin.lock";
    private const string TransactionFileName = "transaction.json";
    private static readonly JsonSerializerOptions TxJsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static string GetPluginsRoot(string installRoot) =>
        SafeFiles.Child(EnsurePlainDirectory(installRoot, mustExist: true), UpdateInstallPathPolicy.PluginsDirectory);

    public static string GetPluginDataRoot(string installRoot) =>
        SafeFiles.Child(EnsurePlainDirectory(installRoot, mustExist: true), "Data/plugins");

    public static void RecoverPendingTransaction(string installRoot)
    {
        string root = EnsurePlainDirectory(installRoot, mustExist: true);
        string dataRoot = GetPluginDataRoot(root);
        if (!Directory.Exists(dataRoot)) return;
        EnsurePlainDirectory(dataRoot, mustExist: true);

        using var fileLock = AcquirePluginLock(dataRoot);
        RecoverUnlocked(root, dataRoot);
    }

    public static string StageOfflineImport(string installRoot, string sourceArchivePath, CancellationToken cancellationToken = default)
    {
        if (BlindRoundPaths.Current != null)
            throw new InvalidOperationException("当前为盲测模式，已禁用插件导入。");
        string root = EnsurePlainDirectory(installRoot, mustExist: true);
        string stagingRoot = EnsurePlainDirectory(Path.Combine(GetPluginDataRoot(root), "staging"), mustExist: false);
        Directory.CreateDirectory(stagingRoot);
        string stagedPath = Path.Combine(stagingRoot, $".offline-{Guid.NewGuid():N}.zip");
        try
        {
            CopyBoundedArchive(sourceArchivePath, stagedPath, cancellationToken);
            return stagedPath;
        }
        catch
        {
            TryDeleteFile(stagedPath);
            throw;
        }
    }

    public static PluginArchiveInspection InspectArchive(string zipPath, string? publicKeyPem = null)
    {
        string key = publicKeyPem ?? AppUpdateService.PublicKeyPem;
        string plainZip = EnsurePlainFile(zipPath, mustExist: true);
        using var stream = new FileStream(plainZip, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
        if (stream.Length <= 0 || stream.Length > PluginPackageManifest.MaxArchiveBytes)
            throw new InvalidDataException("插件包体积无效或超过 256 MiB 上限。");
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        var (manifest, isOfficial, _, _) = ReadAndVerifyArchiveInventory(archive, key, expectedCatalog: null, CancellationToken.None);
        return new PluginArchiveInspection(manifest, isOfficial);
    }

    public static PluginInstallResult InstallFromArchive(
        string installRoot,
        string archivePath,
        UserSettingsStore settingsStore,
        PluginCatalogEntry? expectedCatalog = null,
        string? acceptedRiskVersion = null,
        bool enableAfterInstall = true,
        string? publicKeyPem = null,
        string? currentAppVersion = null,
        CancellationToken cancellationToken = default)
    {
        if (BlindRoundPaths.Current != null)
            throw new InvalidOperationException("当前为盲测模式，已禁用插件安装。");

        ArgumentNullException.ThrowIfNull(settingsStore);
        string key = publicKeyPem ?? AppUpdateService.PublicKeyPem;
        string root = EnsurePlainDirectory(installRoot, mustExist: true);
        string dataRoot = GetPluginDataRoot(root);
        Directory.CreateDirectory(EnsurePlainDirectory(dataRoot, mustExist: false));

        // Strict lock order: plugin.lock -> UserSettingsStore mutex (never reverse).
        using var fileLock = AcquirePluginLock(dataRoot);
        RecoverUnlocked(root, dataRoot);

        string stagingRoot = EnsurePlainDirectory(Path.Combine(dataRoot, "staging"), mustExist: false);
        string backupRoot = EnsurePlainDirectory(Path.Combine(dataRoot, "backup"), mustExist: false);
        Directory.CreateDirectory(stagingRoot);
        Directory.CreateDirectory(backupRoot);

        string txId = Guid.NewGuid().ToString("N");
        string copiedZip = Path.Combine(stagingRoot, $".import-{txId}.zip");
        string extractDir = Path.Combine(stagingRoot, $".extract-{txId}");
        try
        {
            CopyBoundedArchive(archivePath, copiedZip, cancellationToken);
            using var zipStream = new FileStream(copiedZip, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
            if (expectedCatalog is not null)
            {
                PluginMetadataValidator.ValidateCatalogEntry(expectedCatalog);
                if (zipStream.Length != expectedCatalog.Package.Bytes)
                    throw new InvalidDataException("插件包字节长度与目录声明不一致。");
                byte[] actualZipSha = SHA256.HashData(zipStream);
                if (!CryptographicOperations.FixedTimeEquals(actualZipSha, Convert.FromHexString(expectedCatalog.Package.Sha256)))
                    throw new InvalidDataException("插件包 SHA-256 与目录声明不一致。");
                zipStream.Position = 0;
            }

            using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
            var (manifest, isOfficial, manifestEntry, files) = ReadAndVerifyArchiveInventory(archive, key, expectedCatalog, cancellationToken);

            if (!PluginMetadataValidator.IsCompatibleWithApp(manifest.MinAppVersion, manifest.MaxAppVersion, currentAppVersion))
                throw new InvalidDataException($"该插件需要蓝匣版本 {manifest.MinAppVersion}" +
                    (manifest.MaxAppVersion is null ? " 及以上。" : $" – {manifest.MaxAppVersion}。"));

            if (PluginRiskLevels.RequiresRiskConsent(manifest.RiskLevel) &&
                !string.Equals(acceptedRiskVersion, manifest.Version, StringComparison.Ordinal))
                throw new InvalidDataException("安装高敏或实验性插件前必须由用户显式确认当前版本的风险声明。");

            Directory.CreateDirectory(EnsurePlainDirectory(extractDir, mustExist: false));
            ExtractAndVerifyFiles(manifestEntry, manifest, isOfficial, files, extractDir, cancellationToken);

            string pluginsRoot = EnsurePlainDirectory(SafeFiles.Child(root, UpdateInstallPathPolicy.PluginsDirectory), mustExist: false);
            Directory.CreateDirectory(pluginsRoot);
            string targetDir = EnsurePlainDirectory(SafeFiles.Child(pluginsRoot, manifest.Id), mustExist: false);
            string backupDir = Path.Combine(backupRoot, $"{manifest.Id}-{txId}");
            bool replaced = Directory.Exists(targetDir);

            WriteTransaction(dataRoot, new PluginTransactionState(txId, manifest.Id, "install", extractDir, replaced ? backupDir : null, targetDir));
            try
            {
                if (replaced)
                    Directory.Move(targetDir, backupDir);
                Directory.Move(extractDir, targetDir);
                ClearTransaction(dataRoot);
                if (replaced && Directory.Exists(backupDir))
                    SafeDeleteDirectory(backupDir);
            }
            catch
            {
                RecoverUnlocked(root, dataRoot);
                throw;
            }

            bool effectiveEnabled = false;
            PluginProbeResult? probeResult = null;
            PluginDiagnostic? failureDiag = null;
            if (enableAfterInstall)
            {
                probeResult = PluginProbeRunner.RunEnableProbe(root, targetDir, manifest, isOfficial, currentAppVersion, cancellationToken);
                effectiveEnabled = probeResult.Success;
                failureDiag = probeResult.Success ? null : probeResult.Diagnostic;
            }
            settingsStore.UpdatePluginPreference(
                manifest.Id,
                effectiveEnabled,
                PluginRiskLevels.RequiresRiskConsent(manifest.RiskLevel) ? manifest.Version : null,
                lastDiagnostic: failureDiag,
                clearDiagnostic: failureDiag is null);
            return new PluginInstallResult(manifest, effectiveEnabled, replaced, isOfficial, probeResult);
        }
        finally
        {
            TryDeleteFile(copiedZip);
            if (Directory.Exists(extractDir))
                SafeDeleteDirectory(extractDir);
        }
    }

    public static void Uninstall(string installRoot, string pluginId, UserSettingsStore settingsStore, string? directoryName = null)
    {
        if (BlindRoundPaths.Current != null)
            throw new InvalidOperationException("当前为盲测模式，已禁用插件卸载。");

        ArgumentNullException.ThrowIfNull(settingsStore);
        string dirKey = string.IsNullOrWhiteSpace(directoryName) ? pluginId : directoryName;
        if (string.IsNullOrWhiteSpace(dirKey) ||
            dirKey.Contains('/') || dirKey.Contains('\\') ||
            dirKey is "." or ".." ||
            dirKey.StartsWith('.'))
            throw new ArgumentException("无效的插件目录或 ID。", nameof(pluginId));
        if (string.IsNullOrWhiteSpace(directoryName) && !PluginMetadataValidator.IsValidPluginId(pluginId))
            throw new ArgumentException("无效的插件 ID。", nameof(pluginId));

        string root = EnsurePlainDirectory(installRoot, mustExist: true);
        string dataRoot = GetPluginDataRoot(root);
        Directory.CreateDirectory(EnsurePlainDirectory(dataRoot, mustExist: false));

        using var fileLock = AcquirePluginLock(dataRoot);
        RecoverUnlocked(root, dataRoot);

        string pluginsRoot = SafeFiles.Child(root, UpdateInstallPathPolicy.PluginsDirectory);
        if (Directory.Exists(pluginsRoot))
        {
            EnsurePlainDirectory(pluginsRoot, mustExist: true);
            string targetDir = SafeFiles.Child(pluginsRoot, dirKey);
            if (Directory.Exists(targetDir))
            {
                var attrs = File.GetAttributes(targetDir);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    Directory.Delete(targetDir, recursive: false);
                else
                    SafeDeleteDirectory(targetDir);
            }
        }
        if (PluginMetadataValidator.IsValidPluginId(pluginId))
            settingsStore.RemovePluginPreference(pluginId);
    }

    public static PluginProbeResult SetPluginEnabled(
        string installRoot,
        string pluginId,
        bool enabled,
        UserSettingsStore settingsStore,
        string? acceptedRiskVersion = null,
        string? publicKeyPem = null,
        string? currentAppVersion = null,
        CancellationToken cancellationToken = default)
    {
        if (BlindRoundPaths.Current != null)
            throw new InvalidOperationException("当前为盲测模式，已禁用插件开关调整。");

        ArgumentNullException.ThrowIfNull(settingsStore);
        if (!PluginMetadataValidator.IsValidPluginId(pluginId))
            throw new ArgumentException("无效的插件 ID。", nameof(pluginId));

        string root = EnsurePlainDirectory(installRoot, mustExist: true);
        string dataRoot = GetPluginDataRoot(root);
        Directory.CreateDirectory(EnsurePlainDirectory(dataRoot, mustExist: false));

        using var fileLock = AcquirePluginLock(dataRoot);
        RecoverUnlocked(root, dataRoot);

        string key = publicKeyPem ?? AppUpdateService.PublicKeyPem;
        var installed = ListInstalledUnlocked(root, settingsStore.Read(), key, currentAppVersion)
            .FirstOrDefault(p => p.Manifest.Id.Equals(pluginId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("未找到已安装的插件：" + pluginId);

        string? persistAccepted = acceptedRiskVersion ?? installed.AcceptedRiskVersion;
        if (!enabled)
        {
            settingsStore.UpdatePluginPreference(installed.Manifest.Id, false, persistAccepted, clearDiagnostic: true);
            return new PluginProbeResult(true, PluginReasonCodes.Ready, null, 0);
        }

        if (PluginRiskLevels.RequiresRiskConsent(installed.Manifest.RiskLevel))
        {
            string? consented = acceptedRiskVersion ?? installed.AcceptedRiskVersion;
            if (!string.Equals(consented, installed.Manifest.Version, StringComparison.Ordinal))
                throw new InvalidDataException("启用高敏或实验性插件前必须确认当前版本的风险声明。");
        }

        if (installed.ReasonCode is PluginReasonCodes.ManifestMissing or PluginReasonCodes.ManifestInvalid or PluginReasonCodes.IdMismatch or PluginReasonCodes.UnsafePath)
        {
            var diag = installed.Diagnostic ?? PluginDiagnosticsHelper.Create(installed.ReasonCode, "plugin.manifest");
            return new PluginProbeResult(false, diag.ReasonCode, diag, 0);
        }

        string pluginDir = SafeFiles.Child(SafeFiles.Child(root, UpdateInstallPathPolicy.PluginsDirectory), installed.DirectoryName);
        var probe = PluginProbeRunner.RunEnableProbe(root, pluginDir, installed.Manifest, installed.IsOfficial, currentAppVersion, cancellationToken);
        if (probe.Success)
        {
            settingsStore.UpdatePluginPreference(installed.Manifest.Id, true, persistAccepted, clearDiagnostic: true);
        }
        else
        {
            settingsStore.UpdatePluginPreference(installed.Manifest.Id, false, persistAccepted, lastDiagnostic: probe.Diagnostic);
        }
        return probe;
    }

    public static IReadOnlyList<InstalledPluginInfo> ListInstalled(
        string installRoot, UserSettings settings, string? publicKeyPem = null, string? currentAppVersion = null)
    {
        if (BlindRoundPaths.Current != null)
            return [];

        string root = EnsurePlainDirectory(installRoot, mustExist: true);
        string dataRoot = GetPluginDataRoot(root);
        if (Directory.Exists(dataRoot) && File.Exists(Path.Combine(dataRoot, TransactionFileName)))
        {
            try { RecoverPendingTransaction(root); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { }
        }
        return ListInstalledUnlocked(root, settings, publicKeyPem ?? AppUpdateService.PublicKeyPem, currentAppVersion);
    }

    public static PluginCapabilitySummary[] ReadCapabilitySummaries(
        string installRoot, string? publicKeyPem = null, string? currentAppVersion = null)
    {
        if (BlindRoundPaths.Current != null)
            return [];
        try
        {
            var settings = new UserSettingsStore(UserSettingsStore.GetDefaultPath(installRoot)).Read();
            return ReadCapabilitySummaries(installRoot, settings, publicKeyPem, currentAppVersion);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            return [];
        }
    }

    public static PluginCapabilitySummary[] ReadCapabilitySummaries(
        string installRoot, UserSettings settings, string? publicKeyPem = null, string? currentAppVersion = null)
    {
        if (BlindRoundPaths.Current != null)
            return [];
        try
        {
            var installed = ListInstalled(installRoot, settings, publicKeyPem, currentAppVersion);
            return installed
                .Where(item => item.IntegrityVerified)
                .OrderBy(item => item.Manifest.Id, StringComparer.Ordinal)
                .Select(item => new PluginCapabilitySummary(
                    item.Manifest.Id,
                    item.Manifest.Version,
                    item.Enabled,
                    item.Manifest.RiskLevel,
                    item.Manifest.Capabilities.ToArray(),
                    item.IsOfficial ? "official" : "third-party"))
                .ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            return [];
        }
    }

    private static IReadOnlyList<InstalledPluginInfo> ListInstalledUnlocked(
        string installRoot, UserSettings settings, string publicKeyPem, string? currentAppVersion = null)
    {
        string pluginsRoot = SafeFiles.Child(installRoot, UpdateInstallPathPolicy.PluginsDirectory);
        if (!Directory.Exists(pluginsRoot))
            return [];
        EnsurePlainDirectory(pluginsRoot, mustExist: true);

        var results = new List<InstalledPluginInfo>();
        foreach (var dir in new DirectoryInfo(pluginsRoot).EnumerateDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (dir.Name.StartsWith('.'))
                continue;

            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                var diag = PluginDiagnosticsHelper.Create(
                    PluginReasonCodes.UnsafePath,
                    "plugin.inventory",
                    "插件目录是符号链接或重解析点，无法加载。",
                    $"tools/plugins/{dir.Name}: 拒绝加载重解析点目录。");
                results.Add(BuildInvalidInfo(dir.Name, diag));
                continue;
            }

            string manifestPath = Path.Combine(dir.FullName, PluginPackageManifest.FileName);
            if (!File.Exists(manifestPath))
            {
                var diag = PluginDiagnosticsHelper.Create(
                    PluginReasonCodes.ManifestMissing,
                    "plugin.manifest",
                    "插件目录缺少清单文件 plugin.manifest.json。",
                    $"tools/plugins/{dir.Name}/{PluginPackageManifest.FileName}: 文件不存在。");
                results.Add(BuildInvalidInfo(dir.Name, diag));
                continue;
            }
            try
            {
                string plainManifest = EnsurePlainFile(manifestPath, mustExist: true);
                byte[] manifestBytes = File.ReadAllBytes(plainManifest);
                var manifest = PluginPackageManifest.Parse(manifestBytes);
                bool isOfficial = manifest.VerifySignature(publicKeyPem);

                if (!manifest.Id.Equals(dir.Name, StringComparison.Ordinal))
                {
                    var diag = PluginDiagnosticsHelper.Create(
                        PluginReasonCodes.IdMismatch,
                        "plugin.manifest",
                        $"插件目录名（{dir.Name}）与清单 id（{manifest.Id}）不一致。",
                        $"tools/plugins/{dir.Name}/{PluginPackageManifest.FileName}: manifest.id=\"{manifest.Id}\" 与目录名 \"{dir.Name}\" 不匹配。");
                    results.Add(new InstalledPluginInfo(
                        manifest, Enabled: false, IntegrityVerified: false, IntegrityError: diag.Summary,
                        AcceptedRiskVersion: null, IsOfficial: isOfficial, DirectoryName: dir.Name,
                        State: PluginStates.Failed, ReasonCode: diag.ReasonCode, Diagnostic: diag));
                    continue;
                }

                string? integrityError = VerifyInstalledFilesInternal(dir.FullName, manifest, isOfficial);
                bool verified = integrityError is null;
                PluginPreference? pref = null;
                settings.Plugins?.TryGetValue(manifest.Id, out pref);

                PluginDiagnostic? diagnostic = null;
                string reasonCode = PluginReasonCodes.Ready;

                if (!verified)
                {
                    reasonCode = PluginReasonCodes.IntegrityFailed;
                    diagnostic = PluginDiagnosticsHelper.Create(
                        PluginReasonCodes.IntegrityFailed,
                        "plugin.integrity",
                        "插件文件完整性校验未通过。",
                        integrityError);
                }
                else if (!PluginMetadataValidator.IsCompatibleWithApp(manifest.MinAppVersion, manifest.MaxAppVersion, currentAppVersion))
                {
                    verified = false;
                    reasonCode = PluginReasonCodes.AppVersionUnsupported;
                    string cur = currentAppVersion ?? AppUpdateService.CurrentVersion;
                    string req = manifest.MaxAppVersion is null
                        ? $"{manifest.MinAppVersion} 及以上"
                        : $"{manifest.MinAppVersion} – {manifest.MaxAppVersion}";
                    diagnostic = PluginDiagnosticsHelper.Create(
                        PluginReasonCodes.AppVersionUnsupported,
                        "plugin.compatibility",
                        $"需要蓝匣 {req}（当前版本 {cur}）。",
                        $"minAppVersion={manifest.MinAppVersion}, maxAppVersion={manifest.MaxAppVersion ?? "(none)"}, currentAppVersion={cur}");
                }
                else if (!string.IsNullOrWhiteSpace(manifest.Entry))
                {
                    string entryCandidate = SafeFiles.Child(dir.FullName, manifest.Entry);
                    if (!File.Exists(entryCandidate))
                    {
                        verified = false;
                        reasonCode = PluginReasonCodes.EntryMissing;
                        diagnostic = PluginDiagnosticsHelper.Create(
                            PluginReasonCodes.EntryMissing,
                            "plugin.entry",
                            $"找不到插件入口文件：{manifest.Entry}",
                            $"tools/plugins/{dir.Name}/{manifest.Entry}: 入口文件不存在。");
                    }
                }

                bool enabled = verified && pref?.Enabled == true;
                if (enabled && PluginRiskLevels.RequiresRiskConsent(manifest.RiskLevel) &&
                    !string.Equals(pref?.AcceptedRiskVersion, manifest.Version, StringComparison.Ordinal))
                {
                    enabled = false;
                }

                string state;
                if (diagnostic is not null)
                {
                    state = PluginStates.Failed;
                }
                else if (enabled)
                {
                    state = PluginStates.Active;
                }
                else if (pref?.LastDiagnostic is { } lastDiag)
                {
                    state = PluginStates.Failed;
                    reasonCode = lastDiag.ReasonCode;
                    diagnostic = lastDiag;
                }
                else
                {
                    state = PluginStates.Disabled;
                }

                results.Add(new InstalledPluginInfo(
                    manifest,
                    enabled,
                    verified,
                    integrityError ?? diagnostic?.Summary,
                    pref?.AcceptedRiskVersion,
                    isOfficial,
                    dir.Name,
                    state,
                    reasonCode,
                    diagnostic));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                var diag = PluginDiagnosticsHelper.FromException(
                    error,
                    PluginReasonCodes.ManifestInvalid,
                    "plugin.manifest",
                    "插件清单格式无效，无法解析 plugin.manifest.json。");
                results.Add(BuildInvalidInfo(dir.Name, diag));
            }
        }
        return results;
    }

    private static InstalledPluginInfo BuildInvalidInfo(string directoryName, PluginDiagnostic diagnostic) => new(
        new PluginPackageManifest
        {
            Id = directoryName,
            Name = directoryName,
            Version = "0.0.0",
            Summary = ""
        },
        Enabled: false,
        IntegrityVerified: false,
        IntegrityError: diagnostic.Summary,
        AcceptedRiskVersion: null,
        IsOfficial: false,
        DirectoryName: directoryName,
        State: PluginStates.Failed,
        ReasonCode: diagnostic.ReasonCode,
        Diagnostic: diagnostic);

    internal static string? VerifyInstalledFilesInternal(string pluginDir, PluginPackageManifest manifest, bool isOfficial)
    {
        bool verifyDeclaredFiles = isOfficial || manifest.Files.Count > 0;
        var expected = new Dictionary<string, PluginFileEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in manifest.Files)
            expected[f.Path] = f;

        var actual = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(pluginDir);
        while (pending.TryPop(out string? current))
        {
            var info = new DirectoryInfo(EnsurePlainDirectory(current, mustExist: true));
            foreach (var entry in info.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    return "插件目录包含重解析点。";
                if ((entry.Attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push(entry.FullName);
                    continue;
                }
                if (!verifyDeclaredFiles)
                    continue;
                string rel = Path.GetRelativePath(pluginDir, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if (rel.Equals(PluginPackageManifest.FileName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!actual.Add(rel))
                    return "插件目录存在路径冲突：" + rel;
                if (!expected.TryGetValue(rel, out var declared))
                    return "发现未登记的额外文件：" + rel;

                using var fs = new FileStream(entry.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (fs.Length != declared.Bytes)
                    return "文件长度与清单不符：" + rel;
                byte[] digest = SHA256.HashData(fs);
                if (!CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(declared.Sha256)))
                    return "文件哈希与清单不符：" + rel;
            }
        }
        if (verifyDeclaredFiles && actual.Count != expected.Count)
            return "插件目录缺少清单声明的文件。";
        return null;
    }

    private sealed record VerifiedZipEntry(string Path, ZipArchiveEntry Entry);

    private static (PluginPackageManifest Manifest, bool IsOfficial, ZipArchiveEntry ManifestEntry, List<VerifiedZipEntry> Files) ReadAndVerifyArchiveInventory(
        ZipArchive archive, string publicKeyPem, PluginCatalogEntry? expectedCatalog, CancellationToken cancellationToken)
    {
        if (archive.Entries.Count == 0 || archive.Entries.Count > PluginPackageManifest.MaxFileCount + 64)
            throw new InvalidDataException("插件 ZIP 条目数量无效或超过上限。");

        var nodeDirs = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var explicitPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allFiles = new List<VerifiedZipEntry>();
        long totalExpanded = 0;

        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string raw = entry.FullName.Replace('\\', '/');
            bool isDir = raw.EndsWith('/');
            string path = isDir ? raw[..^1] : raw;
            string[] parts = UpdateInstallPathPolicy.ValidateRelative(path);

            int unixType = entry.ExternalAttributes >> 16 & 0xf000;
            bool dirAttr = (entry.ExternalAttributes & (int)FileAttributes.Directory) != 0 || unixType == 0x4000;
            if ((entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                unixType is not (0 or 0x4000 or 0x8000) ||
                (!isDir && dirAttr) ||
                (isDir && (entry.Length != 0 || unixType == 0x8000)))
                throw new InvalidDataException("插件 ZIP 包含链接、特殊文件或无效目录条目：" + entry.FullName);

            if (!explicitPaths.Add(path))
                throw new InvalidDataException("插件 ZIP 包含重复或大小写冲突的路径：" + path);

            string cursor = "";
            for (int i = 0; i < parts.Length; i++)
            {
                bool nodeIsDir = i < parts.Length - 1 || isDir;
                cursor = i == 0 ? parts[i] : cursor + "/" + parts[i];
                if (nodeDirs.TryGetValue(cursor, out bool existingIsDir))
                {
                    if (existingIsDir != nodeIsDir)
                        throw new InvalidDataException("插件 ZIP 包含文件与目录碰撞路径：" + cursor);
                }
                else
                {
                    nodeDirs[cursor] = nodeIsDir;
                }
            }

            if (isDir) continue;
            if (entry.Length < 0 || entry.Length > PluginPackageManifest.MaxExpandedBytes - totalExpanded)
                throw new InvalidDataException("插件 ZIP 声明解压大小超过 512 MiB 上限。");
            totalExpanded += entry.Length;

            allFiles.Add(new VerifiedZipEntry(path, entry));
        }

        // Locate plugin.manifest.json at archive root, or inside a single top-level wrapper folder for local imports.
        string stripPrefix = "";
        ZipArchiveEntry? manifestEntry = null;
        var rootManifests = allFiles.Where(f => f.Path.Equals(PluginPackageManifest.FileName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (rootManifests.Count == 1)
        {
            manifestEntry = rootManifests[0].Entry;
        }
        else if (rootManifests.Count > 1)
        {
            throw new InvalidDataException("插件 ZIP 包含重复的 plugin.manifest.json。");
        }
        else if (expectedCatalog is null)
        {
            var topDirs = allFiles
                .Select(f =>
                {
                    int slash = f.Path.IndexOf('/');
                    return slash > 0 ? f.Path[..slash] : "";
                })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (topDirs.Count == 1 && !string.IsNullOrEmpty(topDirs[0]))
            {
                string prefix = topDirs[0] + "/";
                var nestedManifests = allFiles
                    .Where(f => f.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                                f.Path[prefix.Length..].Equals(PluginPackageManifest.FileName, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (nestedManifests.Count == 1)
                {
                    stripPrefix = prefix;
                    manifestEntry = nestedManifests[0].Entry;
                }
            }
        }

        if (manifestEntry is null)
            throw new InvalidDataException("插件 ZIP 缺少清单文件 plugin.manifest.json。");
        if (manifestEntry.Length is <= 0 or > PluginPackageManifest.MaxManifestBytes)
            throw new InvalidDataException("插件 ZIP 内 plugin.manifest.json 大小超出限制。");

        var files = new List<VerifiedZipEntry>();
        foreach (var file in allFiles)
        {
            if (ReferenceEquals(file.Entry, manifestEntry)) continue;
            string rel = stripPrefix.Length > 0 ? file.Path[stripPrefix.Length..] : file.Path;
            UpdateInstallPathPolicy.ValidateRelative(rel);
            files.Add(new VerifiedZipEntry(rel, file.Entry));
        }

        byte[] manifestBytes = ReadZipEntryExact(manifestEntry, PluginPackageManifest.MaxManifestBytes, cancellationToken);
        var manifest = PluginPackageManifest.Parse(manifestBytes);
        bool isOfficial = manifest.VerifySignature(publicKeyPem);
        if (expectedCatalog is not null)
        {
            if (!isOfficial)
                throw new InvalidDataException("官方插件包签名校验失败，已拒绝安装。");
            PluginMetadataValidator.AssertCatalogMatchesPackage(expectedCatalog, manifest);
        }

        if (isOfficial || manifest.Files.Count > 0)
        {
            var declaredMap = manifest.Files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
            if (files.Count != declaredMap.Count)
                throw new InvalidDataException("插件 ZIP 实际文件数量与清单不一致（存在多余或缺失文件）。");
            foreach (var file in files)
            {
                if (!declaredMap.TryGetValue(file.Path, out var declared) || !declared.Path.Equals(file.Path, StringComparison.Ordinal))
                    throw new InvalidDataException("插件 ZIP 包含未在清单中登记或大小写不符的文件：" + file.Path);
                if (file.Entry.Length != declared.Bytes)
                    throw new InvalidDataException("插件 ZIP 文件长度与清单不符：" + file.Path);
            }
        }
        return (manifest, isOfficial, manifestEntry, files);
    }

    private static void ExtractAndVerifyFiles(
        ZipArchiveEntry manifestEntry,
        PluginPackageManifest manifest,
        bool isOfficial,
        List<VerifiedZipEntry> files,
        string extractDir,
        CancellationToken cancellationToken)
    {
        byte[] manifestRaw = ReadZipEntryExact(manifestEntry, PluginPackageManifest.MaxManifestBytes, cancellationToken);
        File.WriteAllBytes(Path.Combine(extractDir, PluginPackageManifest.FileName), manifestRaw);

        bool verifyDeclaredFiles = isOfficial || manifest.Files.Count > 0;
        var declaredMap = verifyDeclaredFiles
            ? manifest.Files.ToDictionary(f => f.Path, StringComparer.Ordinal)
            : null;
        byte[] buffer = new byte[128 * 1024];
        long totalExtracted = manifestRaw.Length;
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PluginFileEntry? declared = declaredMap is not null ? declaredMap[file.Path] : null;
            long expectedBytes = declared?.Bytes ?? file.Entry.Length;
            string destination = EnsurePlainFile(SafeFiles.Child(extractDir, file.Path), mustExist: false);
            Directory.CreateDirectory(EnsurePlainDirectory(Path.GetDirectoryName(destination)!, mustExist: false));

            using var hash = declared is not null ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            using var input = file.Entry.Open();
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, FileOptions.SequentialScan);
            long remaining = expectedBytes;
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (read > remaining || totalExtracted > PluginPackageManifest.MaxExpandedBytes - read)
                    throw new InvalidDataException("插件文件实际解压字节超过声明长度（疑似压缩炸弹）：" + file.Path);
                output.Write(buffer, 0, read);
                hash?.AppendData(buffer, 0, read);
                remaining -= read;
                totalExtracted += read;
            }
            if (remaining != 0)
                throw new InvalidDataException("插件文件实际解压字节不足声明长度：" + file.Path);
            output.Flush(flushToDisk: true);
            if (declared is not null && hash is not null)
            {
                byte[] actualHash = hash.GetHashAndReset();
                if (!CryptographicOperations.FixedTimeEquals(actualHash, Convert.FromHexString(declared.Sha256)))
                    throw new InvalidDataException("插件文件内容 SHA-256 校验失败：" + file.Path);
            }
        }
    }

    private static byte[] ReadZipEntryExact(ZipArchiveEntry entry, int maxBytes, CancellationToken cancellationToken)
    {
        if (entry.Length < 0 || entry.Length > maxBytes)
            throw new InvalidDataException("ZIP 条目大小超过上限。");
        using var input = entry.Open();
        using var ms = new MemoryStream((int)entry.Length);
        byte[] buffer = new byte[16 * 1024];
        long remaining = entry.Length;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (read > remaining)
                throw new InvalidDataException("ZIP 条目解压长度超过声明。");
            ms.Write(buffer, 0, read);
            remaining -= read;
        }
        if (remaining != 0)
            throw new InvalidDataException("ZIP 条目解压长度不足声明。");
        return ms.ToArray();
    }

    private static void CopyBoundedArchive(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        string plainSource = EnsurePlainFile(sourcePath, mustExist: true);
        using var input = new FileStream(plainSource, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
        if (input.Length <= 0 || input.Length > PluginPackageManifest.MaxArchiveBytes)
            throw new InvalidDataException("插件包体积无效或超过 256 MiB 上限。");
        using var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.SequentialScan);
        byte[] buffer = new byte[128 * 1024];
        long copied = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (copied > PluginPackageManifest.MaxArchiveBytes - read)
                throw new InvalidDataException("插件包在读取过程中超出 256 MiB 上限。");
            output.Write(buffer, 0, read);
            copied += read;
        }
        output.Flush(flushToDisk: true);
    }

    private static FileStream AcquirePluginLock(string dataRoot)
    {
        string path = Path.Combine(dataRoot, LockFileName);
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error)
        {
            throw new IOException("已有另一个插件操作正在进行，请稍后重试。", error);
        }
    }

    private static void WriteTransaction(string dataRoot, PluginTransactionState state)
    {
        string txPath = Path.Combine(dataRoot, TransactionFileName);
        string tmp = txPath + ".tmp";
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(state, TxJsonOptions));
        File.Move(tmp, txPath, overwrite: true);
    }

    private static void ClearTransaction(string dataRoot)
    {
        TryDeleteFile(Path.Combine(dataRoot, TransactionFileName));
    }

    private static void RecoverUnlocked(string installRoot, string dataRoot)
    {
        string txPath = Path.Combine(dataRoot, TransactionFileName);
        if (!File.Exists(txPath)) return;

        var tx = JsonSerializer.Deserialize<PluginTransactionState>(File.ReadAllBytes(txPath), TxJsonOptions);
        if (tx is not null && PluginMetadataValidator.IsValidPluginId(tx.PluginId))
        {
            string expectedTarget = Path.GetFullPath(SafeFiles.Child(SafeFiles.Child(installRoot, UpdateInstallPathPolicy.PluginsDirectory), tx.PluginId));
            string? recordedTarget = string.IsNullOrWhiteSpace(tx.TargetDir) ? null : Path.GetFullPath(tx.TargetDir);
            if (!string.IsNullOrEmpty(tx.BackupDir) && !SafeFiles.Within(tx.BackupDir, dataRoot))
                throw new InvalidDataException("插件事务备份路径超出受控目录范围，已拒绝恢复。");
            if (!string.IsNullOrEmpty(tx.StageDir) && !SafeFiles.Within(tx.StageDir, dataRoot))
                throw new InvalidDataException("插件事务暂存路径超出受控目录范围，已拒绝恢复。");

            if (string.Equals(recordedTarget, expectedTarget, StringComparison.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(expectedTarget) && !string.IsNullOrEmpty(tx.BackupDir) && Directory.Exists(tx.BackupDir))
                {
                    EnsurePlainDirectory(tx.BackupDir, mustExist: true);
                    Directory.CreateDirectory(EnsurePlainDirectory(Path.GetDirectoryName(expectedTarget)!, mustExist: false));
                    Directory.Move(tx.BackupDir, expectedTarget);
                }
            }
            if (!string.IsNullOrEmpty(tx.StageDir) && Directory.Exists(tx.StageDir))
                SafeDeleteDirectory(tx.StageDir);
            if (!string.IsNullOrEmpty(tx.BackupDir) && Directory.Exists(tx.BackupDir))
                SafeDeleteDirectory(tx.BackupDir);
        }

        // Only clear transaction log after recovery and cleanup succeeded completely.
        ClearTransaction(dataRoot);
    }

    internal static string EnsurePlainDirectory(string path, bool mustExist) => EnsurePlainPath(path, directory: true, mustExist);
    internal static string EnsurePlainFile(string path, bool mustExist) => EnsurePlainPath(path, directory: false, mustExist);

    private static string EnsurePlainPath(string path, bool directory, bool mustExist)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new InvalidDataException("路径无效或包含设备命名空间。");
        string full = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root))
            throw new InvalidDataException("路径缺少盘符根。");

        string cursor = root;
        string[] parts = full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            cursor = Path.Combine(cursor, parts[i]);
            bool last = i == parts.Length - 1;
            if (!File.Exists(cursor) && !Directory.Exists(cursor))
            {
                if (mustExist)
                    throw new FileNotFoundException("路径不存在：" + cursor, cursor);
                return full;
            }
            var attr = File.GetAttributes(cursor);
            if ((attr & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("路径包含重解析点：" + cursor);
            bool isDir = (attr & FileAttributes.Directory) != 0;
            if (!last && !isDir)
                throw new InvalidDataException("文件阻挡了目录路径：" + cursor);
            if (last && isDir != directory)
                throw new InvalidDataException("路径类型不匹配：" + cursor);
        }
        return full;
    }

    internal static void SafeDeleteDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        EnsurePlainDirectory(path, mustExist: true);
        var stack = new Stack<string>();
        var order = new List<string>();
        stack.Push(path);
        while (stack.TryPop(out string? current))
        {
            var info = new DirectoryInfo(EnsurePlainDirectory(current, mustExist: true));
            order.Add(current);
            foreach (var entry in info.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("清理目录时发现重解析点，已中止：" + entry.FullName);
                if ((entry.Attributes & FileAttributes.Directory) != 0)
                    stack.Push(entry.FullName);
                else
                    File.Delete(entry.FullName);
            }
        }
        for (int i = order.Count - 1; i >= 0; i--)
            Directory.Delete(order[i], recursive: false);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }
}

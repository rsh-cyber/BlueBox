using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed class UserSettingsStore
{
    private static readonly JsonSerializerOptions ReadOptions = new(DataJson.Options) { RespectNullableAnnotations = true };
    private static readonly Encoding SettingsEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
    private readonly string _path;
    private readonly string _mutexName;

    public UserSettingsStore(string path)
    {
        _path = Path.GetFullPath(path);
        bool isWindows = OperatingSystem.IsWindows();
        string pathKey = isWindows ? _path.ToUpperInvariant() : _path;
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pathKey)));
        _mutexName = (isWindows ? @"Global\" : "") + "BlueBox.Settings." + hash;
    }

    public static string GetDefaultPath(string portableRoot) => Path.Combine(portableRoot, "Data", "settings.json");

    public static string ResolveOutputBase(string portableRoot, string? configured)
    {
        if (BlindRoundPaths.Current is { } blind && Path.TrimEndingDirectorySeparator(Path.GetFullPath(portableRoot))
                .Equals(blind.State, StringComparison.OrdinalIgnoreCase))
            return string.IsNullOrWhiteSpace(configured) || !blind.AllowsProjectFolder(configured) ? blind.Projects : configured;
        return string.IsNullOrWhiteSpace(configured) ? Path.GetFullPath(Path.Combine(portableRoot, "06_测试软件输出")) : configured;
    }

    public UserSettings Read() => ReadSnapshot().Settings;

    internal (UserSettings Settings, bool Exists) ReadSnapshot() => Access();

    public UserSettings Register(ProjectSession project) => Access(settings =>
    {
        settings.RememberProject(project);
        settings.Recent[0].RefreshFromDisk(project.Document);
        return true;
    }).Settings;

    // A receipt can open an unregistered project. This must not silently opt into registration.
    internal UserSettings RecordOpened(ProjectSession project, bool registerIfMissing) => Access(settings =>
    {
        if (!registerIfMissing && !settings.Recent.Any(item => RecentProject.SameRoot(item.Root, project.Root) &&
            item.ProjectId == project.Document.ProjectId)) return false;
        settings.RememberProject(project, opened: true);
        settings.Recent[0].RefreshFromDisk(project.Document);
        return true;
    }).Settings;

    public UserSettings Remove(string root) => Access(settings => settings.RemoveRecentProject(root)).Settings;

    internal bool RegisterExisting(ProjectSession project)
    {
        bool added = false;
        Access(settings =>
        {
            var previous = settings.Recent.FirstOrDefault(item => RecentProject.SameRoot(item.Root, project.Root));
            if (previous != null)
            {
                if (previous.ProjectId != null && previous.ProjectId != project.Document.ProjectId)
                    throw new InvalidDataException("该路径已登记其他项目，请先核对原记录。");
                return false;
            }
            settings.RememberProject(project);
            added = true;
            return true;
        });
        return added;
    }

    public UserSettings Relocate(RecentProject previous, string destination, string? confirmedProjectId = null,
        CancellationToken token = default)
    {
        string root = AgentPaths.Input(destination, directory: true);
        AgentPaths.KeepDisjoint(root, _path);
        if (RecentProject.SameRoot(previous.Root, root)) return Read();
        using var guard = ProjectMutationGate.Enter(root, token);
        string indexRoot = previous.IndexRoot ?? previous.Root;
        var expectedId = previous.ProjectId ?? confirmedProjectId;
        if (string.IsNullOrWhiteSpace(expectedId))
            throw new InvalidDataException("旧记录没有项目 ID，请先核对并确认目标项目。");
        var project = ProjectRepository.OpenLibraryProject(root, indexRoot, expectedId, token);
        token.ThrowIfCancellationRequested();
        return Access(settings =>
        {
            var current = settings.Recent.FirstOrDefault(item => RecentProject.SameRoot(previous.Root, item.Root));
            if (current == null || previous.ProjectId != current.ProjectId || previous.IndexRoot != current.IndexRoot ||
                current.RegisteredUtc != previous.RegisteredUtc || current.LastOpenedUtc != previous.LastOpenedUtc)
                throw new InvalidDataException("原记录已更新，请刷新列表并重新选择。");
            var existing = settings.Recent.FirstOrDefault(item => RecentProject.SameRoot(item.Root, root));
            if (existing != null)
            {
                if (existing.ProjectId != project.Document.ProjectId) throw new InvalidDataException("目标目录已登记，项目身份无法核对。");
                settings.Recent.Remove(existing);
                if (existing.ExtensionData != null)
                {
                    current.ExtensionData ??= [];
                    foreach (var entry in existing.ExtensionData) current.ExtensionData.TryAdd(entry.Key, entry.Value);
                }
            }
            current.Root = root;
            current.ProjectId = project.Document.ProjectId;
            current.IndexRoot = project.BrowseIndexRoot;
            current.LooseResult = false;
            current.Engine = project.Document.Engine;
            current.SourceRoot = project.Document.SourceRoot;
            current.Status = project.Document.Status;
            current.Coverage = ProjectTextService.Summary(project.Document);
            current.Title = project.Document.Title;
            current.AssetCount = project.Assets.Count;
            current.DialogueCount = project.Lines.Count;
            current.Subtitle = $"{current.AssetCount:N0} 个资源 · {project.Document.Engine}";
            current.UpdateCoExtraction(project.Document);
            token.ThrowIfCancellationRequested();
            return true;
        }).Settings;
    }

    public UserSettings SetOutputBase(string outputBase)
    {
        ArgumentNullException.ThrowIfNull(outputBase);
        return Access(settings =>
        {
            settings.OutputBase = outputBase;
            return true;
        }).Settings;
    }

    // The JSON preference alone does not grant rights. Bind the receipt to this Windows
    // user and installation, including the separate settings root of a blind round.
    private byte[] CoProfileEntropy() => SHA256.HashData(Encoding.UTF8.GetBytes(
        $"BlueBox.CoWorker.Profile.v1\0{Environment.MachineName}\0{AppContext.BaseDirectory}\0{_path}".ToUpperInvariant()));

    public UserSettings SetCoWorkerAppContainerProfile(bool allowed) => Access(settings =>
    {
        if (allowed)
        {
            if (!OperatingSystem.IsWindows()) throw new InvalidDataException("隔离辅助进程需要 Windows。");
            try
            {
                settings.CoWorkerProfileReceipt = Convert.ToBase64String(ProtectedData.Protect(
                    "echo"u8.ToArray(), CoProfileEntropy(), DataProtectionScope.CurrentUser));
            }
            catch (CryptographicException error)
            {
                throw new InvalidDataException("无法在当前 Windows 账户下保存授权。", error);
            }
        }
        else settings.CoWorkerProfileReceipt = null;
        settings.AllowCoWorkerAppContainerProfile = allowed;
        return true;
    }).Settings;

    private bool ValidCoProfileReceipt(string? receipt)
    {
        if (!OperatingSystem.IsWindows() || receipt is not { Length: > 0 and <= 2048 }) return false;
        Span<byte> buffer = stackalloc byte[1536];
        if (!Convert.TryFromBase64Chars(receipt, buffer, out int length) || length == 0) return false;
        try
        {
            return ProtectedData.Unprotect(buffer[..length], DataProtectionScope.CurrentUser, CoProfileEntropy())
                .AsSpan().SequenceEqual("echo"u8);
        }
        catch (CryptographicException) { return false; }
    }

    public UserSettings SetAutoCompose(bool autoCompose) => Access(settings =>
    {
        settings.AutoCompose = autoCompose;
        return true;
    }).Settings;

    public UserSettings UpdateAppUpdatePreferences(bool? autoCheckUpdates = null, bool? preferDomesticUpdateMirror = null,
        string? updateMirrorPrefix = null, string? skippedUpdateVersion = null, string? lastAnnouncedUpdateVersion = null,
        string? lastAnnouncedUpdateDate = null, bool? allowPrereleaseUpdates = null)
    {
        string? prefix = updateMirrorPrefix is null ? null : AppUpdateService.NormalizeMirrorPrefix(updateMirrorPrefix);
        return Access(settings =>
        {
            settings.AutoCheckUpdates = autoCheckUpdates ?? settings.AutoCheckUpdates;
            settings.PreferDomesticUpdateMirror = preferDomesticUpdateMirror ?? settings.PreferDomesticUpdateMirror;
            settings.AllowPrereleaseUpdates = allowPrereleaseUpdates ?? settings.AllowPrereleaseUpdates;
            settings.UpdateMirrorPrefix = prefix ?? settings.UpdateMirrorPrefix;
            settings.SkippedUpdateVersion = skippedUpdateVersion ?? settings.SkippedUpdateVersion;
            settings.LastAnnouncedUpdateVersion = lastAnnouncedUpdateVersion ?? settings.LastAnnouncedUpdateVersion;
            settings.LastAnnouncedUpdateDate = lastAnnouncedUpdateDate ?? settings.LastAnnouncedUpdateDate;
            return true;
        }).Settings;
    }

    public bool TryRecordAppUpdateAnnouncement(string version, DateOnly day)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        string date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        bool announce = false;
        Access(settings =>
        {
            if (!settings.AutoCheckUpdates || settings.SkippedUpdateVersion == version ||
                settings.LastAnnouncedUpdateVersion == version && settings.LastAnnouncedUpdateDate == date) return false;
            settings.LastAnnouncedUpdateVersion = version;
            settings.LastAnnouncedUpdateDate = date;
            announce = true;
            return true;
        });
        return announce;
    }

    public UserSettings UpdateTelemetryPreferences(bool? enabled = null, bool? collectUnknownEngines = null,
        bool? collectExtractFailures = null, string? endpointUrl = null, bool? promptDismissed = null)
    {
        if (endpointUrl != null) _ = TelemetryEndpoint.Resolve(endpointUrl);
        return Access(settings =>
        {
            settings.TelemetryEnabled = enabled ?? settings.TelemetryEnabled;
            settings.TelemetryCollectUnknownEngines = collectUnknownEngines ?? settings.TelemetryCollectUnknownEngines;
            settings.TelemetryCollectExtractFailures = collectExtractFailures ?? settings.TelemetryCollectExtractFailures;
            settings.TelemetryEndpointUrl = endpointUrl ?? settings.TelemetryEndpointUrl;
            settings.TelemetryPromptDismissed = promptDismissed ?? settings.TelemetryPromptDismissed;
            return true;
        }).Settings;
    }

    public UserSettings UpdateDesktopTelemetryConsent(bool enabled, bool includeUnknownEngines = false) =>
        Access(settings =>
        {
            if (!settings.TelemetryDesktopConsentInitialized)
            {
                if (!settings.TelemetryEnabled)
                    settings.TelemetryCollectUnknownEngines = settings.TelemetryCollectExtractFailures = false;
                settings.TelemetryDesktopConsentInitialized = true;
            }
            settings.TelemetryEnabled = enabled;
            if (includeUnknownEngines) settings.TelemetryCollectUnknownEngines = true;
            return true;
        }).Settings;

    public UserSettings UpdatePluginPreference(
        string pluginId,
        bool enabled,
        string? acceptedRiskVersion = null,
        PluginDiagnostic? lastDiagnostic = null,
        bool clearDiagnostic = false)
    {
        if (!PluginMetadataValidator.IsValidPluginId(pluginId))
            throw new ArgumentException("无效的插件 ID。", nameof(pluginId));
        if (acceptedRiskVersion is not null && !AppSemanticVersion.TryParse(acceptedRiskVersion, out _))
            throw new ArgumentException("无效的风险确认版本号。", nameof(acceptedRiskVersion));
        return Access(settings =>
        {
            settings.Plugins ??= new Dictionary<string, PluginPreference>(StringComparer.Ordinal);
            if (!settings.Plugins.TryGetValue(pluginId, out var pref) || pref is null)
                pref = new PluginPreference();
            pref.Enabled = enabled;
            if (acceptedRiskVersion is not null &&
                !string.Equals(pref.AcceptedRiskVersion, acceptedRiskVersion, StringComparison.Ordinal))
            {
                pref.AcceptedRiskVersion = acceptedRiskVersion;
                pref.AcceptedRiskUtc = DateTime.UtcNow;
            }
            if (clearDiagnostic)
                pref.LastDiagnostic = null;
            else if (lastDiagnostic is not null)
                pref.LastDiagnostic = lastDiagnostic;
            settings.Plugins[pluginId] = pref;
            return true;
        }).Settings;
    }

    public UserSettings RemovePluginPreference(string pluginId)
    {
        if (!PluginMetadataValidator.IsValidPluginId(pluginId))
            return Read();
        return Access(settings => settings.Plugins?.Remove(pluginId) == true).Settings;
    }

    private (UserSettings Settings, bool Exists) Access(Func<UserSettings, bool>? update = null)
    {
        using var mutex = new Mutex(false, _mutexName);
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(15)))
                throw new IOException("等待设置文件解锁超时。" + _path);
        }
        catch (AbandonedMutexException)
        {
            // WaitOne grants ownership when the preceding writer terminates.
        }

        try
        {
            // One contention budget for both operations. Never replay a settings mutation.
            var contention = new Stopwatch();
            var snapshot = ReadUnlocked(contention);
            if (update?.Invoke(snapshot.Settings) == true)
                SaveUnlocked(snapshot.Settings, contention);
            return snapshot;
        }
        finally { mutex.ReleaseMutex(); }
    }

    private T WithFileRetry<T>(Func<T> operation, Stopwatch contention, string action)
    {
        const int budgetMs = 1750;
        for (int delay = 10; ; delay = Math.Min(200, delay * 2))
        {
            try
            {
                T result = operation();
                contention.Stop();
                return result;
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() &&
                ex is IOException or UnauthorizedAccessException && (ex.HResult & 0xffff) is 5 or 32 or 33 &&
                File.Exists(_path) && !File.GetAttributes(_path).HasFlag(FileAttributes.ReadOnly))
            {
                contention.Start();
                long remaining = budgetMs - contention.ElapsedMilliseconds;
                if (remaining <= 0)
                    throw new IOException($"设置文件正被其他程序占用，无法{action}，请稍后重试。{_path}", ex);
                Thread.Sleep((int)Math.Min(remaining, delay));
            }
        }
    }

    private void SaveUnlocked(UserSettings settings, Stopwatch contention) =>
        WithFileRetry(() => { DataJson.Save(_path, settings); return true; }, contention, "写入");

    private (UserSettings Settings, bool Exists) ReadUnlocked(Stopwatch contention)
    {
        string json;
        try { json = WithFileRetry(() => File.ReadAllText(_path, SettingsEncoding), contention, "读取"); }
        catch (FileNotFoundException) { return (new(), false); }
        catch (DirectoryNotFoundException) { return (new(), false); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("无法读取设置文件。" + _path, error); }

        try
        {
            var settings = JsonSerializer.Deserialize<UserSettings>(json, ReadOptions);
            if (settings == null || settings.Recent.Any(record => record is null))
                throw new InvalidDataException("设置文件包含空记录。" + _path);
            if (!settings.AllowCoWorkerAppContainerProfile || !ValidCoProfileReceipt(settings.CoWorkerProfileReceipt))
            {
                settings.AllowCoWorkerAppContainerProfile = false;
                settings.CoWorkerProfileReceipt = null;
            }
            if (settings.Plugins is { Count: > 0 } loadedPlugins)
            {
                var cleaned = new Dictionary<string, PluginPreference>(StringComparer.Ordinal);
                foreach (var (key, value) in loadedPlugins)
                {
                    if (PluginMetadataValidator.IsValidPluginId(key) && value is not null)
                        cleaned[key] = value;
                }
                settings.Plugins = cleaned;
            }
            return (settings, true);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("无法读取设置文件。" + _path, error);
        }
    }
}

public sealed class UserSettings
{
    private string _outputBase = "";

    [AllowNull]
    public string OutputBase
    {
        get => _outputBase;
        set => _outputBase = value ?? "";
    }
    public bool AutoCompose { get; set; } = true;
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowCoWorkerAppContainerProfile { get; internal set; }
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? CoWorkerProfileReceipt { get; set; }
    public bool AutoCheckUpdates { get; set; }
    public bool PreferDomesticUpdateMirror { get; set; } = true;
    public bool AllowPrereleaseUpdates { get; set; }
    public string UpdateMirrorPrefix { get; set; } = "";
    public string SkippedUpdateVersion { get; set; } = "";
    public string LastAnnouncedUpdateVersion { get; set; } = "";
    public string LastAnnouncedUpdateDate { get; set; } = "";
    public bool TelemetryEnabled { get; set; }
    public bool TelemetryCollectUnknownEngines { get; set; } = true;
    public bool TelemetryCollectExtractFailures { get; set; } = true;
    public string TelemetryEndpointUrl { get; set; } = "";
    public bool TelemetryPromptDismissed { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TelemetryDesktopConsentInitialized { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, PluginPreference>? Plugins { get; set; }
    public List<RecentProject> Recent { get; set; } = [];
    [JsonExtensionData] public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    public void RememberProject(ProjectSession project, bool opened = false)
    {
        ArgumentNullException.ThrowIfNull(project);
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.Root));
        var document = project.Document;
        var previousRecord = Recent.FirstOrDefault(item => RecentProject.SameRoot(item.Root, root) &&
            (item.ProjectId == null || item.ProjectId == document.ProjectId));
        var now = DateTime.UtcNow;
        var record = new RecentProject
        {
            Root = root,
            ProjectId = project.Document.Imported && project.BrowseIndexRoot == null ? null : document.ProjectId,
            IndexRoot = project.BrowseIndexRoot,
            LooseResult = project.Document.Imported && project.BrowseIndexRoot == null,
            Title = document.Title ?? "",
            Subtitle = project.Assets.Count.ToString("N0") + " 个资源 · " + document.Engine,
            Engine = document.Engine ?? "",
            Status = document.Status ?? "",
            Coverage = ProjectTextService.Summary(document),
            ExtractionSource = document.ExtractionSource,
            AssetCount = project.Assets.Count,
            DialogueCount = project.Lines.Count,
            SourceRoot = document.SourceRoot ?? "",
            RegisteredUtc = opened && previousRecord != null ? previousRecord.RegisteredUtc : now,
            LastOpenedUtc = opened ? now : previousRecord?.LastOpenedUtc ?? default
        };
        record.UpdateCoExtraction(document);
        Recent.RemoveAll(previous =>
        {
            if (!RecentProject.SameRoot(previous.Root, root)) return false;
            if (previous.ExtensionData is { Count: > 0 } fields)
            {
                record.ExtensionData ??= new(StringComparer.Ordinal);
                foreach (var (name, value) in fields)
                    record.ExtensionData.TryAdd(name, value);
            }
            return true;
        });
        Recent.Insert(0, record);
    }

    public bool RemoveRecentProject(string root) => Recent.RemoveAll(record => RecentProject.SameRoot(record.Root, root)) > 0;
}

public sealed class RecentProject
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ProjectId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? IndexRoot { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool LooseResult { get; set; }
    [JsonIgnore] public string LibraryStatus { get; private set; } = "";
    [JsonIgnore] public bool Offline { get; private set; }

    internal string Availability(bool exists, ProjectDocument? current)
    {
        if (!exists) return "offline";
        if (current != null)
        {
            if (ProjectId != null && current.ProjectId != ProjectId) return "different-project";
            if (current.AssetCount > 0 && !File.Exists(Path.Combine(Root, "assets.jsonl")) ||
                current.DialogueCount > 0 && !File.Exists(Path.Combine(Root, "文本", "台词与原语音.jsonl")))
                return "missing-index";
            return IndexRoot == null ? "ready" : "relocated-read-only";
        }
        if (File.Exists(Path.Combine(Root, CoExtractionPatchSnapshots.ProjectIndex))) return "invalid-index";
        // Older loose-result cards used the import folder itself as the source.
        bool legacyLoose = ProjectId == null && (string.IsNullOrWhiteSpace(SourceRoot) ||
            Engine == "已有导出结果" && SameRoot(SourceRoot, Root));
        return LooseResult || legacyLoose ? "loose-results" : "missing-index";
    }

    public void RefreshAvailability()
    {
        bool exists = Directory.Exists(Root);
        var current = exists ? AgentCommands.TryReadWorkspaceProject(Root) : null;
        string state = Availability(exists, current);
        Offline = state == "offline";
        LibraryStatus = state switch
        {
            "offline" => "暂时离线 · 可重新定位",
            "invalid-index" => "项目索引无效",
            "missing-index" => "项目索引缺失",
            "different-project" => "目录中的项目已更换",
            "loose-results" => "已有散装结果",
            "relocated-read-only" => "已重新定位 · 只读浏览",
            _ => "就绪 · " + RecordStatus
        };
    }

    public string Root { get; set; } = "";
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string Engine { get; set; } = "";
    public string Status { get; set; } = "";
    public string Coverage { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExtractionSource? ExtractionSource { get; set; }
    public string SourceRoot { get; set; } = "";
    public int AssetCount { get; set; }
    public int DialogueCount { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public DateTime RegisteredUtc { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public DateTime LastOpenedUtc { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CoExtractionBadge { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int PatchCount { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? ExtensionData { get; set; }
    [JsonIgnore] public string RecordStatus => Status.Length > 0 ? Status : "已有项目";
    [JsonIgnore] public string RecordTime => LastOpenedUtc != default
        ? "最近打开：" + LastOpenedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
        : RegisteredUtc != default ? "已登记：" + RegisteredUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm") + " · 尚未打开"
        : "历史记录";

    public void RefreshFromDisk(ProjectDocument? registered = null)
    {
        try
        {
            if (!Path.IsPathFullyQualified(Root)) return;
            // Validate ancestors as well as the project directory before reading a historical library path.
            string path = AgentPaths.Output(Path.Combine(Root, CoExtractionPatchSnapshots.ProjectIndex), directory: false);
            var current = ProjectMutationGate.ReadCurrent(Root);
            if (current == null || current.SchemaVersion != 1 || current.TextStatus == null ||
                ProjectId != null && ProjectId != current.ProjectId) return;
            // Registration already holds the settings mutex. Reading the atomically replaced manifest
            // without acquiring the project mutex avoids reversing the project -> settings lock order.
            if (registered != null && (current.ProjectId != registered.ProjectId ||
                current.CoExtraction?.Origin == registered.CoExtraction?.Origin && ProjectMutationGate.SamePatchHistory(current, registered))) return;
            if (registered == null && current.CoExtraction == null && PatchCount == 0 &&
                File.GetLastWriteTimeUtc(path) <= LastOpenedUtc) return;
            Engine = current.Engine ?? "";
            Status = current.Status ?? "";
            Coverage = ProjectTextService.Summary(current);
            AssetCount = current.AssetCount;
            DialogueCount = current.DialogueCount;
            Subtitle = $"{AssetCount:N0} 个资源 · {Engine}";
            ExtractionSource = current.ExtractionSource;
            UpdateCoExtraction(current);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            // Missing, malformed and inaccessible project headers leave the saved library record usable.
        }
    }

    internal void UpdateCoExtraction(ProjectDocument document)
    {
        PatchCount = document.CoExtraction?.Patches?.Count ?? 0;
        bool ingested = document.CoExtraction?.Origin == "ingest";
        CoExtractionBadge = (ingested, PatchCount) switch
        {
            (true, > 0) => $"AI 共解 · AI 补丁 ×{PatchCount}",
            (false, > 0) => $"AI 补丁 ×{PatchCount}",
            (true, _) => "AI 共解",
            _ => ""
        };
    }

    public static bool SameRoot(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(second) &&
        GetRootKey(first).Equals(GetRootKey(second), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string GetRootKey(string root)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return root; }
    }
}

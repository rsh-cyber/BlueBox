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
        => string.IsNullOrWhiteSpace(configured)
            ? Path.GetFullPath(Path.Combine(portableRoot, "06_测试软件输出"))
            : configured;

    public UserSettings Read() => ReadSnapshot().Settings;

    internal (UserSettings Settings, bool Exists) ReadSnapshot() => Access();

    public UserSettings Register(ProjectSession project) => Access(settings =>
    {
        settings.RememberProject(project);
        settings.Recent[0].RefreshFromDisk(project.Document);
        return true;
    }).Settings;

    public UserSettings Remove(string root) => Access(settings => settings.RemoveRecentProject(root)).Settings;

    public UserSettings SetOutputBase(string outputBase)
    {
        ArgumentNullException.ThrowIfNull(outputBase);
        return Access(settings =>
        {
            settings.OutputBase = outputBase;
            return true;
        }).Settings;
    }

    public UserSettings SetAutoCompose(bool autoCompose) => Access(settings =>
    {
        settings.AutoCompose = autoCompose;
        return true;
    }).Settings;

    public UserSettings UpdateAppUpdatePreferences(bool? autoCheckUpdates = null, bool? preferDomesticUpdateMirror = null,
        string? updateMirrorPrefix = null, string? skippedUpdateVersion = null, string? lastAnnouncedUpdateVersion = null,
        string? lastAnnouncedUpdateDate = null)
    {
        string? prefix = updateMirrorPrefix is null ? null : AppUpdateService.NormalizeMirrorPrefix(updateMirrorPrefix);
        return Access(settings =>
        {
            settings.AutoCheckUpdates = autoCheckUpdates ?? settings.AutoCheckUpdates;
            settings.PreferDomesticUpdateMirror = preferDomesticUpdateMirror ?? settings.PreferDomesticUpdateMirror;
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
            var snapshot = ReadUnlocked();
            if (update?.Invoke(snapshot.Settings) == true)
                DataJson.Save(_path, snapshot.Settings);
            return snapshot;
        }
        finally { mutex.ReleaseMutex(); }
    }

    private (UserSettings Settings, bool Exists) ReadUnlocked()
    {
        string json;
        try { json = File.ReadAllText(_path, SettingsEncoding); }
        catch (FileNotFoundException) { return (new(), false); }
        catch (DirectoryNotFoundException) { return (new(), false); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("无法读取设置文件。" + _path, error); }

        try
        {
            var settings = JsonSerializer.Deserialize<UserSettings>(json, ReadOptions);
            if (settings == null || settings.Recent.Any(record => record is null))
                throw new InvalidDataException("设置文件包含空记录。" + _path);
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
    public bool AutoCheckUpdates { get; set; }
    public bool PreferDomesticUpdateMirror { get; set; } = true;
    public string UpdateMirrorPrefix { get; set; } = "";
    public string SkippedUpdateVersion { get; set; } = "";
    public string LastAnnouncedUpdateVersion { get; set; } = "";
    public string LastAnnouncedUpdateDate { get; set; } = "";
    public List<RecentProject> Recent { get; set; } = [];
    [JsonExtensionData] public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    public void RememberProject(ProjectSession project)
    {
        ArgumentNullException.ThrowIfNull(project);
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.Root));
        var document = project.Document;
        var record = new RecentProject
        {
            Root = root,
            Title = document.Title ?? "",
            Subtitle = project.Assets.Count.ToString("N0") + " 个资源 · " + document.Engine,
            Engine = document.Engine ?? "",
            Status = document.Status ?? "",
            Coverage = ProjectTextService.Summary(document),
            AssetCount = project.Assets.Count,
            DialogueCount = project.Lines.Count,
            SourceRoot = document.SourceRoot ?? "",
            LastOpenedUtc = DateTime.UtcNow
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
    public string Root { get; set; } = "";
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string Engine { get; set; } = "";
    public string Status { get; set; } = "";
    public string Coverage { get; set; } = "";
    public string SourceRoot { get; set; } = "";
    public int AssetCount { get; set; }
    public int DialogueCount { get; set; }
    public DateTime LastOpenedUtc { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CoExtractionBadge { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int PatchCount { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? ExtensionData { get; set; }
    [JsonIgnore] public string RecordStatus => Status.Length > 0 ? Status : "已有项目";
    [JsonIgnore] public string RecordTime => LastOpenedUtc == default
        ? "历史记录" : "最近打开：" + LastOpenedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    public void RefreshFromDisk(ProjectDocument? registered = null)
    {
        try
        {
            if (!Path.IsPathFullyQualified(Root)) return;
            // Validate ancestors as well as the project directory before reading a historical library path.
            string path = AgentPaths.Output(Path.Combine(Root, CoExtractionPatchSnapshots.ProjectIndex), directory: false);
            var current = ProjectMutationGate.ReadCurrent(Root);
            if (current == null || current.SchemaVersion != 1 || current.TextStatus == null) return;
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

using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static class UpdateInstallPathPolicy
{
    internal const int MaxDeletions = 4096;
    private const string WorkerDirectory = "tools/co-worker";
    private const string WorkerBinary = WorkerDirectory + "/BlueBox.CoWorker.x86.exe";
    private const string WorkerReceipt = WorkerDirectory + "/source.json";
    private const string TraceDirectory = "tools/co-trace";
    private const string TraceBinaryX86 = TraceDirectory + "/BlueBox.CoTrace.x86.exe";
    private const string TraceBinaryX64 = TraceDirectory + "/BlueBox.CoTrace.x64.exe";
    private const string TraceReceipt = TraceDirectory + "/source.json";
    internal const string PluginsDirectory = "tools/plugins";
    private const string EmuDirectory = "tools/co-emu";
    private const string EmuLicensesDirectory = EmuDirectory + "/licenses";
    internal static readonly string[] CoEmuFiles =
    [
        EmuDirectory + "/BlueBox.CoEmu.exe",
        EmuDirectory + "/source.json",
        EmuLicensesDirectory + "/AUTHORS.TXT",
        EmuLicensesDirectory + "/COPYING",
        EmuLicensesDirectory + "/COPYING.LGPL2",
        EmuLicensesDirectory + "/COPYING.LIB",
        EmuLicensesDirectory + "/COPYING_GLIB",
        EmuLicensesDirectory + "/CREDITS.TXT",
        EmuLicensesDirectory + "/LICENSE",
        EmuLicensesDirectory + "/QEMU-LICENSE",
        EmuLicensesDirectory + "/THIRD_PARTY_NOTICES.txt"
    ];
    private static readonly HashSet<string> CoEmuFileSet = new(CoEmuFiles, StringComparer.Ordinal);
    private const int MaxPathDepth = 32;
    private static readonly Regex ShortName = new(@"~[0-9]+(?:[.]|\z)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly HashSet<string> RequiredFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "BlueBox.exe", "BlueBox.dll", "BlueBox.Core.dll", "bluebox-cli.exe", "bluebox-cli.dll",
        "hostfxr.dll", "hostpolicy.dll", "coreclr.dll"
    };
    internal static IReadOnlyList<string> ManagedDirectories { get; } = Array.AsReadOnly(new[] { "引擎库", "工具库", "skill", "licenses" });

    internal static string[] NormalizeTools(IReadOnlyList<string>? values)
    {
        if (values is null)
            return [];

        var normalized = new List<string>(3);
        foreach (string? value in values)
        {
            string? tool = value?.ToLowerInvariant();
            if (tool is not ("llama" or "ffmpeg" or "e5"))
                throw new InvalidDataException("更新清单包含不支持的工具：" + value);
            if (!normalized.Contains(tool, StringComparer.Ordinal))
                normalized.Add(tool);
        }
        return normalized.ToArray();
    }

    internal static string[] ValidateRelative(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException("更新包含无效的相对路径。");

        string[] parts = path.Split('/');
        if (parts.Length > MaxPathDepth)
            throw new InvalidDataException("更新路径嵌套过深：" + path);
        foreach (string part in parts)
        {
            if (part.Length is 0 or > 255 || part[^1] is ' ' or '.' || ShortName.IsMatch(part) ||
                part.Any(character => character < ' ' || "\\:<>\"|?*".Contains(character)))
                throw new InvalidDataException("更新包含无效的相对路径：" + path);

            int extension = part.IndexOf('.');
            string stem = (extension < 0 ? part : part[..extension]).TrimEnd(' ').ToUpperInvariant();
            if (stem is "CONIN$" or "CONOUT$" or "CLOCK$" or "CON" or "PRN" or "AUX" or "NUL" ||
                (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                    (char.IsDigit(stem[3]) || stem[3] is '¹' or '²' or '³')))
                throw new InvalidDataException("更新路径含有 Windows 设备名称：" + path);
        }
        return parts;
    }

    // Protected roots may appear as directory nodes within a ZIP, but never as its wrapper.
    internal static bool IsKnownRoot(string path) =>
        path.Equals("Data", StringComparison.OrdinalIgnoreCase) || path.Equals("models", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("tools", StringComparison.OrdinalIgnoreCase) || ManagedDirectories.Contains(path, StringComparer.OrdinalIgnoreCase);

    // Validate immutable locations and return whether the entry requires an authorization it lacks.
    internal static bool IsToolExcluded(string path, bool directory, IReadOnlyList<string> allowedTools)
    {
        // This pair is shipped with the app. Existing clients only accept llama/ffmpeg/e5 tool flags.
        if (IsWithin(path, WorkerDirectory))
        {
            if (directory ? path != WorkerDirectory : path is not (WorkerBinary or WorkerReceipt))
                throw new InvalidDataException("共解辅助程序目录包含未知文件或路径：" + path);
            return false;
        }
        if (IsWithin(path, TraceDirectory))
        {
            if (directory ? path != TraceDirectory : path is not (TraceBinaryX86 or TraceBinaryX64 or TraceReceipt))
                throw new InvalidDataException("共解探针目录包含未知文件或路径：" + path);
            return false;
        }
        if (IsWithin(path, EmuDirectory))
        {
            if (directory ? path is not (EmuDirectory or EmuLicensesDirectory) : !CoEmuFileSet.Contains(path))
                throw new InvalidDataException("局部模拟组件目录包含未知文件或路径：" + path);
            return false;
        }
        if (IsWithin(path, PluginsDirectory))
            throw new InvalidDataException("更新不能包含或修改受永久保护的扩展插件目录：" + path);
        string? tool = IsWithin(path, "models/e5") ? "e5" : IsWithin(path, "tools/llama") ? "llama" :
            IsWithin(path, "tools/ffmpeg") ? "ffmpeg" : null;

        if (IsWithin(path, "Data") || (IsWithin(path, "models") && tool != "e5" &&
            !(directory && path.Equals("models", StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException("更新不能包含受永久保护的本地数据：" + path);

        if (!directory && (IsKnownRoot(path) || path.Equals("models/e5", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("tools/llama", StringComparison.OrdinalIgnoreCase) || path.Equals("tools/ffmpeg", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("更新不能以文件替换目录：" + path);

        return tool is not null && !allowedTools.Contains(tool, StringComparer.Ordinal);
    }

    internal static void ValidateWorkerPair(IReadOnlySet<string> paths)
    {
        if (paths.Contains(WorkerBinary) != paths.Contains(WorkerReceipt))
            throw new InvalidDataException("共解辅助程序与来源清单必须成对更新或删除。");
    }

    internal static void ValidateTraceTriplet(IReadOnlySet<string> paths)
    {
        int count = new[] { TraceBinaryX86, TraceBinaryX64, TraceReceipt }.Count(paths.Contains);
        if (count is not (0 or 3))
            throw new InvalidDataException("共解探针程序与来源清单必须成套更新或删除。");
    }

    internal static void ValidateEmuSet(IReadOnlySet<string> paths)
    {
        int count = CoEmuFiles.Count(paths.Contains);
        if (count != 0 && count != CoEmuFiles.Length)
            throw new InvalidDataException("局部模拟组件、来源清单与全部许可文件必须成套更新或删除。");
    }

    internal static void ValidateDeletion(string path, IReadOnlyList<string> allowedTools)
    {
        string[] parts = ValidateRelative(path);
        if (RequiredFiles.Contains(parts[0]))
            throw new InvalidDataException("更新不能删除核心程序文件：" + path);
        if (IsToolExcluded(path, directory: false, allowedTools))
            throw new InvalidDataException("更新不能删除未获放行的工具文件：" + path);
    }

    internal static void RejectFileAncestor(string path, IReadOnlySet<string> files)
    {
        for (int slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
        {
            if (files.Contains(path[..slash]))
                throw new InvalidDataException("更新包含相互重叠的文件路径：" + path);
        }
    }

    internal static bool IsWithin(string path, string directory) =>
        path.Equals(directory, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase);
}

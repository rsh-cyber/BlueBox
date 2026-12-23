using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using BlueBox.Core;
using BlueBox.Desktop;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

internal static partial class TopicCEmuRealSampleTests
{
    private static string workRoot = "";
    private static readonly string[] ProtectedProcessNames =
        ["BlueBox.CoEmu", "BlueBox.CoTrace.x86", "BlueBox.CoTrace.x64", "BlueBox.CoWorker.x86"];

    internal static string ValidateRoot(string value)
    {
        Require(Environment.GetEnvironmentVariable("BLUEBOX_RUN_M4_REAL") == "1", "M4 requires explicit opt-in.");
        string root = Path.GetFullPath(value);
        Require(Path.IsPathFullyQualified(value) && !Directory.Exists(root) && !File.Exists(root),
            "M4 requires a new isolated test directory.");
        string parent = CoTracePlanBuilder.Root(Path.GetDirectoryName(root)!);
        const string allowed = @"D:\gptxcodex\bluebox_120\artifacts\task131-verify";
        Require(parent.Equals(allowed, StringComparison.OrdinalIgnoreCase) ||
            SafeFiles.Within(parent, allowed), "M4 requires the dedicated artifacts root.");
        AgentPaths.KeepDisjoint(root, @"E:\gal");
        AgentPaths.KeepDisjoint(root, @"D:\gal解包");
        return root;
    }

    internal static void Run(string root, Action<string, Action> test)
    {
        workRoot = root;
        string artifacts = TopicCEmuTests.Artifacts(root);
        string emu = Environment.GetEnvironmentVariable("BLUEBOX_COEMU_DIR") ?? Path.Combine(artifacts, "co-emu");
        string trace = Environment.GetEnvironmentVariable("BLUEBOX_COTRACE_DIR") ?? Path.Combine(artifacts, "co-trace");
        string? Source(string env, string fallback)
        {
            string path = Environment.GetEnvironmentVariable(env) ?? fallback;
            if (!Directory.Exists(path)) return null;
            string resolved = CoTracePlanBuilder.Root(path);
            AgentPaths.KeepDisjoint(root, resolved);
            return resolved;
        }
        string? isaku = Source("BLUEBOX_M4_ISAKU_DIR", @"E:\gal\[990226][エルフ]_遺作_リニューアル\ISAKU");
        string? valkyria = Source("BLUEBOX_M4_VALKYRIA_DIR", @"E:\gal\[080812][わるきゅ～れ] 女体狂乱～これが私の望んだボディ～ DL版 (files)\VALKYRIA\女体狂乱～これが私の望んだボディ～(DL版)");
        string? qlie = Source("BLUEBOX_M4_QLIE_DIR", @"E:\gal\美少女万华镜1-被诅咒之传说少女\美少女万华镜1-被诅咒之传说少女");
        string? mashiro = Source("BLUEBOX_M4_MASHIRO_DIR", @"E:\gal\[091030][ぱれっと] ましろ色シンフォニー -Love is pure white-\纯白交响曲");
        RunIsaku(root, isaku, emu, trace, test);
        RunOther(root, valkyria, qlie, mashiro, emu, trace, test);
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        public long Creation, Access, Write, Change;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out BasicInfo info, uint size);

    private static Dictionary<string, string> Snapshot(string source)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(source));
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var item in dir.EnumerateFileSystemInfos())
            {
                string relative = Path.GetRelativePath(source, item.FullName);
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    result.Add(relative, $"link:{item.Attributes}:{item.LastWriteTimeUtc.Ticks}");
                    continue;
                }
                if (item is DirectoryInfo child)
                {
                    result.Add(relative, $"directory:{child.Attributes}:{child.LastWriteTimeUtc.Ticks}");
                    pending.Push(child);
                    continue;
                }
                using var file = new FileStream(item.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                Require(GetFileInformationByHandleEx(file.SafeFileHandle, 0, out var basic, (uint)Marshal.SizeOf<BasicInfo>()),
                    "Cannot capture source ChangeTime.");
                string fingerprint = $"{ProbeSource.WindowsIdentity(file.SafeFileHandle)}:{file.Length}:{basic.Write}:{basic.Change}:{basic.Attributes}";
                bool key = item.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                    new[] { "MUSIC.arc", "VOICE.ARC", "data06.odn" }.Contains(item.Name, StringComparer.OrdinalIgnoreCase);
                if (key) fingerprint += ":" + SafeFiles.HashStream(file, default);
                result.Add(relative, fingerprint);
            }
        }
        return result;
    }

    private static (HashSet<int> Processes, HashSet<string> Profiles, HashSet<string> Mappings) Residue()
    {
        var processes = new HashSet<int>();
        foreach (string name in ProtectedProcessNames)
        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process) if (!process.HasExited) processes.Add(process.Id);
        }
        static bool IsProfile(string? name) => name != null &&
            (name.StartsWith("BlueBox.CoEmu.", StringComparison.OrdinalIgnoreCase) ||
             name.StartsWith("BlueBox.CoTrace.", StringComparison.OrdinalIgnoreCase) ||
             name.StartsWith("BlueBox.CoWorker.", StringComparison.OrdinalIgnoreCase));
        string packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
        var profiles = Directory.Exists(packages) ? Directory.EnumerateDirectories(packages).Select(Path.GetFileName)
            .Where(IsProfile).Select(s => s!).ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
        var mappings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppContainer\Mappings");
        foreach (string id in key?.GetSubKeyNames() ?? [])
        {
            using var sub = key!.OpenSubKey(id);
            if (IsProfile(sub?.GetValue("Moniker") as string)) mappings.Add(id);
        }
        return (processes, profiles, mappings);
    }

    private static void Guarded(string? source, Action action)
    {
        var before = source == null ? null : Snapshot(source);
        var residue = Residue();
        try { action(); }
        finally
        {
            var after = Residue();
            Require(after.Processes.SetEquals(residue.Processes) && after.Profiles.SetEquals(residue.Profiles) &&
                after.Mappings.SetEquals(residue.Mappings), "M4 process/profile/mapping residue.");
            Require(!Directory.EnumerateFileSystemEntries(workRoot, "*.lease", SearchOption.AllDirectories).Any() &&
                !Directory.EnumerateDirectories(workRoot, ".emu-bin-*", SearchOption.AllDirectories).Any() &&
                !Directory.EnumerateDirectories(workRoot, "*-emu-sample", SearchOption.AllDirectories).Any() &&
                !Directory.EnumerateDirectories(workRoot, ".trace-bin-*", SearchOption.AllDirectories).Any(),
                "M4 isolated step residue.");
            if (source != null)
            {
                var final = Snapshot(source);
                Require(before!.Count == final.Count && before.All(p => final.TryGetValue(p.Key, out var current) && current == p.Value),
                    "M4 source tree changed.");
                Console.WriteLine($"M4 source guard: {final.Count} file/directory stamps identical; key hashes identical; zero new isolated processes/profiles/leases.");
            }
        }
    }
}

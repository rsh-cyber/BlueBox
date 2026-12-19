using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

/// <summary>One explicit binding per process. No current/last-round file is shared across launches.</summary>
public sealed class BlindRoundPaths
{
    public static BlindRoundPaths? Current { get; private set; } =
        BlindTestMode.IsActive ? new(AppContext.BaseDirectory) : null;
    public static string DefaultState => Current?.State ?? AppContext.BaseDirectory;

    public string Package { get; }
    public string Root { get; }
    public string State => Path.Combine(Root, "state");
    public string Projects => Path.Combine(Root, "project");
    public string Staging => Path.Combine(Root, "staging");
    public string Work => Path.Combine(Root, "work");
    public string Evidence => Path.Combine(Root, "evidence");
    public string Settings => UserSettingsStore.GetDefaultPath(State);
    public string? RoundId { get; }
    public string Isolation => "应用内隔离，宿主未隔离";
    public bool WriteVerified { get; private set; }
    public string? CoreSha256 { get; private set; }
    public string? CliSha256 { get; private set; }
    public string Guidance => RoundId == null ? NeedRound :
        "同轮命令在子命令前加 --round " + RoundId + "。可选 --receipts auto 在本轮 evidence/receipts 留存原始回执。";
    [JsonIgnore] public string CliPrefix => RoundId == null ? "" : " --round " + RoundId + " ";
    [JsonIgnore] public string Parent => Package + "-轮次";
    public const string NeedRound = "请先执行 workspace --new-round，或在子命令前传 --round <本轮编号> 明确续跑。";
    private sealed record Binding(int Version, string RoundId, string Package, string CoreSha256, string CliSha256);
    private static readonly StringComparison PathComparison = StringComparison.OrdinalIgnoreCase;
    private string Marker => Path.Combine(Root, "round.json");
    private IEnumerable<string> Folders => [State, Projects, Staging, Work, Evidence];

    internal BlindRoundPaths(string package, string? roundId = null)
    {
        Package = Path.TrimEndingDirectorySeparator(Path.GetFullPath(package));
        if (Directory.GetParent(Package) == null) throw new IOException("请将独立盲测包放在独立的子目录中。");
        if (roundId != null && (!Guid.TryParseExact(roundId, "N", out var id) || id.ToString("N") != roundId))
            throw new ArgumentException(NeedRound);
        RoundId = roundId;
        Root = Path.Combine(Parent, roundId ?? "未绑定");
    }

    // Called once at entry, never in an individual MCP request or via automatic discovery.
    public static BlindRoundPaths Activate(string? roundId, bool create)
    {
        if (!BlindTestMode.IsActive) throw new ArgumentException("当前构建不使用盲测轮次。");
        if (Current?.RoundId != null || create == (roundId != null)) throw new ArgumentException(NeedRound);
        var candidate = new BlindRoundPaths(AppContext.BaseDirectory, roundId ?? Guid.NewGuid().ToString("N"));
        if (create) candidate.Create();
        candidate.VerifyBinding();
        if (create) candidate.CheckAccess();
        return Current = candidate;
    }

    private Binding Fingerprint()
    {
        var runtime = ExtractionSource.CurrentRuntime;
        if (runtime.CoreSha256 is not { Length: 64 } digest || !runtime.BlindTest ||
            !string.Equals(Path.GetDirectoryName(runtime.CorePath), Package, PathComparison))
            throw new InvalidDataException("当前盲测构建无法核实。请检查安装目录。");
        string cli = AgentPaths.Input(Path.Combine(Package, "bluebox-cli.dll"), directory: false);
        using var input = File.OpenRead(cli);
        string cliHash = Convert.ToHexString(SHA256.HashData(input));
        if (string.Equals(runtime.EntryPath, cli, PathComparison) && runtime.EntrySha256 != cliHash)
            throw new InvalidDataException("已加载的 CLI 与安装目录不一致，请重新启动。");
        return new(1, RoundId!, Package, digest, cliHash);
    }

    private void Create()
    {
        var binding = Fingerprint();
        Directory.CreateDirectory(AgentPaths.Output(Parent, directory: true));
        var temporary = AgentPaths.Output(Root + ".creating", directory: true);
        if (Directory.Exists(temporary) || Directory.Exists(Root)) throw new IOException("轮次已占用。" + NeedRound);
        Directory.CreateDirectory(temporary);
        try
        {
            foreach (var folder in Folders) Directory.CreateDirectory(Path.Combine(temporary, Path.GetFileName(folder)));
            using (var file = new FileStream(Path.Combine(temporary, "round.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(file, binding, DataJson.Options);
            Directory.Move(temporary, Root); // exclusive publication, even if another process occupied Root
        }
        catch
        {
            // Avoid recursive cleanup of a path we can no longer prove is ours.
            throw new IOException("无法发布新轮次，目录可能已占用或不可写。" + NeedRound);
        }
    }

    public void VerifyBinding()
    {
        if (RoundId == null) throw new ArgumentException(NeedRound);
        try
        {
            var expected = Fingerprint();
            using var file = File.OpenRead(AgentPaths.Input(Marker, directory: false));
            if (file.Length > 4096 || JsonSerializer.Deserialize<Binding>(file, DataJson.Options) != expected)
                throw new ArgumentException("轮次与当前安装目录或构建指纹不一致。" + NeedRound);
            foreach (string child in Folders) AgentPaths.Input(child, directory: true);
            CoreSha256 = expected.CoreSha256;
            CliSha256 = expected.CliSha256;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new ArgumentException("轮次缺失、占用、不可读或与当前构建不一致。" + NeedRound, error);
        }
    }

    public void CheckAccess()
    {
        WriteVerified = false;
        VerifyBinding();
        foreach (string folder in Folders) VerifyWritable(folder);
        WriteVerified = true;
    }

    public IDisposable EnterWriter()
    {
        VerifyBinding();
        string lease = AgentPaths.Output(Path.Combine(Root, ".writer"), directory: false);
        try
        {
            return new FileStream(lease, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1,
                FileOptions.DeleteOnClose);
        }
        catch (IOException error)
        {
            throw new ArgumentException("本轮已有写入任务。请等待该任务结束或新建轮次。", error);
        }
    }

    public static void VerifyWritable(string folder)
    {
        string path = Path.Combine(AgentPaths.Input(folder, directory: true), ".access-" + Guid.NewGuid().ToString("N"));
        byte[] token = RandomNumberGenerator.GetBytes(32);
        bool owned = false;
        try
        {
            using (var probe = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = true;
                probe.Write(token);
                probe.Flush(flushToDisk: true);
            }
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(token)) throw new IOException("本轮工作目录写入后读回不一致。");
        }
        finally { if (owned) File.Delete(path); }
        if (File.Exists(path)) throw new IOException("无法清理本轮权限测试文件。");
    }

    public bool AllowsProjectFolder(string path) => In(path, Projects);

    private static bool In(string path, string directory) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).Equals(directory, PathComparison) || SafeFiles.Within(path, directory);

    public void CheckInput(string? path)
    {
        if (path == null) return;
        string full = AgentPaths.Output(path);
        if ((In(full, Parent) && (RoundId == null || !In(full, Root))) ||
            In(full, Package + "-运行") || In(Parent, full))
            throw new ArgumentException("请只使用原始样本与当前轮次目录，不读取其他轮次。" + NeedRound);
    }

    public void CheckOutput(string path, params string[] roots)
    {
        if (RoundId == null) throw new ArgumentException(NeedRound);
        string full = AgentPaths.Output(path);
        if (!roots.Any(root => In(full, root))) throw new ArgumentException("输出位置必须位于本轮对应目录。" + NeedRound);
    }

    // The desktop scan-only harness may be used without opening a round. Its single output must
    // be a fresh absolute report, outside the input, the installed application and all round state.
    public string NewScanReport(string source, string report)
    {
        if (string.IsNullOrWhiteSpace(report) || !Path.IsPathFullyQualified(report))
            throw new ArgumentException("请用 --report 显式指定一个绝对路径的新报告。");
        CheckInput(source);
        string full = AgentPaths.Output(report, directory: false);
        if (RoundId == null) CheckInput(full);
        else CheckOutput(full, Evidence);
        AgentPaths.KeepDisjoint(AgentPaths.Output(source), full);
        AgentPaths.KeepDisjoint(Package, full);
        if (File.Exists(full)) throw new IOException("扫描报告已存在，请指定新的文件名。");
        return full;
    }

    public void SaveScanReport<T>(string source, string report, T value)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(value, DataJson.Options);
        _ = SafeFiles.WriteNew(NewScanReport(source, report), data);
    }

    public string Describe() => string.Join(Environment.NewLine,
        "随包说明：" + Path.Combine(Package, "skill", "SKILL.md"),
        "随包 CLI：" + Path.Combine(Package, "bluebox-cli.exe"),
        "本轮状态：" + State, "登记设置：" + Settings,
        "项目父目录：" + Projects, "暂存目录：" + Staging,
        "脚本工作目录：" + Work, "证据目录：" + Evidence,
        RoundId == null ? NeedRound : $"盲测轮次 {RoundId} · {Isolation}。\n{Guidance}\n" +
        $"PowerShell：& '{Path.Combine(Package, "bluebox-cli.exe").Replace("'", "''")}' --round {RoundId} workspace --check-access\n" +
        "每个新终端都保留 --round 参数。先确认 writeVerified 为 true。只有宿主实际列出蓝匣工具时才用 MCP，否则使用随包 CLI。");
}

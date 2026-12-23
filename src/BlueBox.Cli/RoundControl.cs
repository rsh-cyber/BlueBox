using BlueBox.Core;

namespace BlueBox.Cli;

/// <summary>Process-level selectors are outside individual commands and MCP request arguments.</summary>
internal static class RoundControl
{
    internal static string? ExternalStatement { get; private set; }
    internal static string? ScriptFile { get; private set; }
    internal static string? ManifestFile { get; private set; }

    internal static void Configure(ref string[] args)
    {
        string? roundId = null, receipts = null, recheck = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int cursor = 0;
        while (cursor < args.Length && args[cursor] is "--round" or "--receipts" or "--recheck")
        {
            string key = args[cursor++];
            if (!seen.Add(key) || cursor == args.Length || string.IsNullOrWhiteSpace(args[cursor]) ||
                args[cursor].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException("重复或缺少启动参数值 " + key);
            if (key == "--round") roundId = args[cursor++];
            else if (key == "--receipts") receipts = args[cursor++];
            else recheck = args[cursor++];
        }
        args = args[cursor..];
        if (BlindTestMode.IsActive)
        {
            string? inherited = Environment.GetEnvironmentVariable("BLUEBOX_ROUND");
            if (roundId != null && inherited != null && inherited != roundId)
                throw new ArgumentException("启动参数与进程传入的轮次不一致。请清除旧 BLUEBOX_ROUND。");
            roundId ??= inherited;
        }
        receipts ??= Environment.GetEnvironmentVariable("BLUEBOX_RECEIPTS");
        if (args is ["workspace", "--record-external", ..])
        {
            if (receipts == null || args.Length < 3 || args[2].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException("登记外部回执请使用 --receipts <目录> workspace --record-external <JSON 文件路径>。");
            var rest = new List<string> { "workspace" };
            for (int i = 3; i < args.Length; i++)
            {
                string key = args[i];
                if (key is "--pretty" or "--quiet") { rest.Add(key); continue; }
                if (key is not ("--script-file" or "--manifest-file") || !seen.Add(key) ||
                    ++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException("外部留证的 --script-file 和 --manifest-file 各需一个文件路径。");
                if (key == "--script-file") ScriptFile = args[i];
                else ManifestFile = args[i];
            }
            if ((ScriptFile == null) != (ManifestFile == null))
                throw new ArgumentException("文件核对需要同时提供 --script-file 和 --manifest-file。");
            ExternalStatement = args[2];
            args = [..rest];
        }
        bool fresh = args.Contains("--new-round", StringComparer.Ordinal);
        bool check = args.Contains("--check-access", StringComparer.Ordinal);
        if (fresh || check)
        {
            if (args.FirstOrDefault() != "workspace" || fresh && check ||
                args.Distinct(StringComparer.Ordinal).Count() != args.Length ||
                args.Skip(1).Any(x => x is not ("--new-round" or "--check-access" or "--pretty" or "--quiet")))
                throw new ArgumentException("新建轮次与写入预检仅可单独用于 workspace。");
            args = args.Where(x => x is not ("--new-round" or "--check-access")).ToArray();
        }
        if (fresh || roundId != null) BlindRoundPaths.Activate(roundId, fresh);
        if (check)
        {
            if (BlindRoundPaths.Current?.RoundId == null) throw new ArgumentException(BlindRoundPaths.NeedRound);
            BlindRoundPaths.Current.CheckAccess();
        }
        InvocationRecord.Configure(receipts, recheck);
    }

    internal static void CheckPaths(CommandLine command)
    {
        if (BlindRoundPaths.Current is not { } round) return;
        var name = command.Name;
        bool bound = round.RoundId != null;
        if (!bound && name is not ("scan" or "probe" or "pe" or "inspect" or "kirikiri inspect" or "workspace" or "capabilities" or "db query" or
            "rules export" or "tool-library list" or "tool-library get" or "tool-library search"
            or "local-engine preflight" or "local-engine dry-run" or "local-engine verify-oracle"))
            throw new ArgumentException(BlindRoundPaths.NeedRound);
        if (bound) round.VerifyBinding();
        if (name == "pe")
        {
            string? sourceRoot = command.Get("--source-root");
            if (sourceRoot != null) round.CheckInput(sourceRoot);
            string file = PeStaticAnalyzer.ResolveInputPath(command.Input!, sourceRoot);
            round.CheckInput(file);
            return;
        }
        if (command.Get("--settings-path") is { } settings &&
            (!bound || !Path.GetFullPath(settings).Equals(round.Settings, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("仅允许本轮设置文件。" + BlindRoundPaths.NeedRound);
        if (command.Get("--portable-root") is { } root &&
            (!bound || !Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).Equals(round.State, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("仅允许本轮状态目录。" + BlindRoundPaths.NeedRound);
        if (command.Get("--output-json") is { } report) round.CheckOutput(report, round.Evidence);
        if (command.Get("--output") is { } output)
        {
            if (name == "decode") round.CheckOutput(output, round.Work, round.Staging);
            else round.CheckOutput(output, round.Projects, round.Work);
        }
        if (name is "diagnose" or "patch" or "organize" or "project register" or "rollback" or "voice-align")
            round.CheckOutput(command.Input!, round.Projects, round.Work);
        if (name == "ingest") round.CheckOutput(command.Input!, round.Staging);
        if (name == "telemetry export") round.CheckOutput(command.Input!, round.Evidence);
        if (command.Get("--project") is { } project) round.CheckOutput(project, round.Projects, round.Work);
        if (name is "inspect" or "kirikiri inspect" or "scan" or "probe" or "extract" or "decode" or "local-engine dry-run" or "local-engine verify-oracle" or "local-engine propose"
            or "issue-proposal prepare" or "issue-proposal submit" or "issue-proposal revise")
            round.CheckInput(command.Input);
        foreach (var key in new[] { "--reader-plan", "--rules", "--exclude-source-list", "--source-root",
                "--reference", "--manifest", "--proposal", "--request", "--patch" })
            round.CheckInput(command.Get(key));
    }

    internal static IDisposable? EnterOperation(CommandLine command)
    {
        if (BlindRoundPaths.Current is not { RoundId: not null } round) return null;
        if (command.Name is not ("extract" or "decode" or "ingest" or "patch" or "organize" or "rollback" or
                "project register" or "issue-proposal prepare" or "issue-proposal submit" or "issue-proposal revise" or "local-engine propose" or
                "local-engine withdraw" or "telemetry clear" or "telemetry flush" or "telemetry export")
            && !command.IsLocalEngineManagement && !command.Has("--apply")) return null;
        return round.EnterWriter();
    }
}

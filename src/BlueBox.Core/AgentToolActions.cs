using System.Globalization;

namespace BlueBox.Core;

// Recommendations are inert. Only commands with fixed options and validated input paths are rendered.
internal static partial class AgentToolGuidance
{
    internal sealed record ToolAction(string State, string Goal, string Requires, string Evidence, string Stop,
        string IfMissing, bool WritesFiles = false, string[]? Argv = null, string? Cli = null, object? Mcp = null);

    private static string Prefix => (BlindRoundPaths.Current?.CliPrefix ?? "").TrimEnd();
    private static string Quote(string s) => "'" + s.Replace("'", "''") + "'";

    private static ToolAction Ready(string goal, string needs, string evidence, string stop, string otherwise,
        string[] argv, object args, string? program = null)
    {
        program ??= Path.Combine(AppContext.BaseDirectory, AgentMcpCatalog.Executable);
        string line = "& " + Quote(program) + Prefix + " " + string.Join(" ", argv.Select(Quote));
        return new("ready", goal, needs, evidence, stop, otherwise, Argv:argv, Cli:line,
            Mcp:new { name=AgentMcpCatalog.ToolName(argv[0]), arguments=args });
    }

    private static string? Child(string? root, string? relative, bool projectAsset = false)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(relative) ||
            !Path.IsPathFullyQualified(root) || !projectAsset && Path.IsPathRooted(relative)) return null;
        try { return AgentPaths.SourceMember(root, relative, projectAsset); }
        catch (Exception e) when (e is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        { return null; }
    }

    internal static ToolAction Overlay(string path, string? program = null) =>
        Ready("确认附加区的资源候选", "inspect 已确认附加区，同一来源已有同范围回执时复用",
            "scanStart、scannedBytes、countsByType、scanComplete、detailsComplete 和绝对偏移",
            "仅在已扫范围内下结论。签名不能证明成员身份。",
            "有明确目标时用 --types OGG,WAV 等过滤。按 nextOffset 续扫，明细遗漏按 nextDetailSkip 续取。",
            ["probe",path,"--mode","signatures","--anchor","pe-overlay","--scan-bytes","65536"],
            new {path,mode="signatures",anchor="pe-overlay",scanBytes=65536},program);

    private static ToolAction Inspect(string path) =>
        Ready("核实来源与文件特征","本轮可读文件","头尾、长度和结构线索","已有同一来源检查时复用。",
            "路径缺失时先检查来源范围。",["inspect",path],new {path});

    internal static ToolAction? ScriptAction(ProjectSession project, ScriptRecoveryReport recovery)
    {
        foreach (var group in recovery.Groups)
        foreach (var sample in group.Samples)
        {
            var asset = project.Assets.FirstOrDefault(a=>a.Id==sample.AssetId && a.Sha256.Equals(sample.Sha256,StringComparison.OrdinalIgnoreCase));
            if (asset==null || Child(project.Root,asset.RawPath,true) is not string path) continue;
            var ext=Path.GetExtension(path);
            bool groupProbe=group.Originals>1 && ext.Length is >1 and <=16 &&
                ext.Skip(1).All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_');
            const string goal="试读疑似编译剧本";
            const string needs="本轮原件。先看代表样本和对照样本，再按结构试读一段。";
            const string evidence="按原件哈希、偏移和记录位置复核。标记不能计作剧情。";
            const string stop="证据冲突或达到预算时记录缺口。";
            const string missing="单份为空时换同组对照样本，不能把归档当作解析。";
            return groupProbe
                ? Ready(goal,needs,evidence,stop,missing,["probe",project.Root,"--mode","script","--select","*"+ext],
                    new {path=project.Root,mode="script",select="*"+ext})
                : Ready(goal,needs,evidence,stop,missing,["probe",path,"--mode","script"],new {path,mode="script"});
        }
        return null;
    }

    private static ToolAction? AssetAction(ProjectSession? project, string kind)
    {
        if (project == null) return null;
        foreach (var item in project.Assets.Where(a=>a.Kind==kind && a.Error.Length==0))
        {
            if (Child(project.Root,item.RawPath, projectAsset:true) is not string path) continue;
            if (kind == "script" && item.ExternalReview?.IsMetadata != true) return Inspect(path);
            if (kind == "image" && item.ExternalReview?.PixelStatus is "match" or "dimension-mismatch" or "mismatch") continue;
            if (kind == "audio" && item.ExternalReview?.RangeStatus is "match" or "mismatch" or "not-applicable") continue;
            if (kind == "image" && Path.GetExtension(path).Equals(".png",StringComparison.OrdinalIgnoreCase))
                return Ready("核对候选 PNG 尺寸","仅观察此文件，逐图核验另需可信独立参照",
                    "尺寸与 unverified 状态","无独立参照时保留待核，不能宣称颜色、透明度与合成正确。",
                    "检查宽高依据、行步长、调色板和透明度平面。",["probe",path,"--mode","pixels"],new {path,mode="pixels"});
            if (kind == "audio" && item.SourceBinding is {SourceOffset:long offset,SourceLength:long length} binding &&
                offset>=0 && length>0 && length==item.DecodedSize &&
                Child(project.Document.SourceRoot,binding.Source) is string reference)
                return Ready("抽查原样音频","核实是原样导出并确认源文件和绝对偏移",
                    "matches 与 firstMismatch，仅覆盖该区段","转码或来源改变时停止。通过后继续按清单批量核对。",
                    "对缺少区段的文件仅核对音轨结构，台词关联另验。",
                    ["probe",path,"--mode","range","--reference",reference,"--offset",offset.ToString(CultureInfo.InvariantCulture)],
                    new {path,mode="range",reference,offset});
        }
        return null;
    }

    private static Hint Bind(Hint h, string root)
    {
        if (Child(root,h.Source) is not string path) return h;
        return h with { Action = h.Anchor=="pe-overlay" ? Overlay(path) : Inspect(path) };
    }
}

namespace BlueBox.Core;

// Describe a single, optional search. Never open the model or library while scanning a game.
internal static partial class AgentToolGuidance
{
    internal sealed record Hint(string Source, string Stage, string Reason, string Tool, string Next,
        string Scope, string Cli, object Mcp, int? Entrance, string? Anchor, long? Offset, long? Bytes)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public object? ManifestExample { get; init; }
        public ToolAction? Action { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? Guide { get; init; }
    }

    private static Hint Suggest(string source, string reason, string tool, string next, string query,
        string stage = "inspect", string input = "file", int? entrance = null, ExecutableHint? overlay = null,
        bool? hasProject = null, bool? hasDialogue = null, bool? officialOnly = null)
    {
        // Only fixed task strings and a bounded extension enter the command. File names are data.
        string program = Path.Combine(AppContext.BaseDirectory, AgentMcpCatalog.Executable).Replace("'", "''");
        string cli = $"& '{program}'{Prefix} tool-library search --query '{query}' --stage {stage} --input-kind {input} --limit 3";
        var arguments = new Dictionary<string, object>
        {
            ["query"] = query, ["stage"] = stage, ["inputKind"] = input, ["limit"] = 3
        };
        var extension = Path.GetExtension(source);
        if (input == "file" && extension.Length is > 1 and <= 16 && extension.Skip(1).All(char.IsAsciiLetterOrDigit))
        {
            arguments["extension"] = extension;
            cli += " --extension " + extension;
        }
        bool blind = officialOnly ?? BlindTestMode.IsActive;
        if (blind)
        {
            arguments["source"] = "official";
            cli += " --source official";
        }
        if (hasProject is bool project)
        {
            arguments["hasProject"] = project;
            cli += project ? " --has-project true" : " --has-project false";
        }
        if (hasDialogue is bool dialogue)
        {
            arguments["hasDialogue"] = dialogue;
            cli += dialogue ? " --has-dialogue true" : " --has-dialogue false";
        }
        return new(source, stage, reason, tool, next, blind ? "official" : "available", cli,
            new { name = AgentMcpCatalog.ToolName("tool-library search"), arguments }, entrance,
            overlay == null ? null : "pe-overlay", overlay?.OverlayOffset, overlay?.OverlayBytes)
            { Guide = AgentGuideCatalog.ForHint(reason, tool) };
    }

    internal static Hint[] ForScan(ScanResult scan, IReadOnlyList<GameCandidate> games,
        AgentSourceRouting.Route[] routes, bool noOutput = false, bool scoped = false,
        int? selected = null, bool? officialOnly = null)
    {
        if (AgentSourceRouting.Limited(scan) || scan.FolderKind == "installer" || scoped ||
            (games.Count == 0 && noOutput))
            return [Suggest(".", "check-scan-scope", "scan", "先核对入口、访问权限和扫描范围，选择更具体的已安装目录补扫。暂不判断是否缺读取器。",
                "识别游戏入口", input: "directory", officialOnly: officialOnly)];

        var hints = new List<Hint>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const int limit = 24;
        var byEntrance = routes.ToLookup(r => r.Entrance);
        for (int index = 0; index < games.Count && hints.Count < limit; index++)
        {
            var game = games[index];
            var rows = byEntrance[selected.HasValue ? null : index];
            int entrance = selected ?? index;
            bool primary = rows.Any(r => r.Role == "primary" && r.ReaderKind != "unconfirmed");
            bool Record(string source) => seen.Add(Path.Combine(game.Root, source.Replace('/', '\\')));
            if (!primary)
            {
                foreach (var exe in AgentSourceRouting.PendingPrograms(game))
                {
                    if (hints.Count >= limit) break;
                    var source = Path.GetRelativePath(game.Root, exe.Path);
                    if (!Record(source)) continue;
                    hints.Add(Bind(Suggest(source, "unconfirmed-overlay", "probe",
                        "程序附带区待核，也可能是安装数据。先 inspect，再 probe --mode signatures --anchor pe-overlay --scan-bytes 65536。记录窗口与 truncated，签名不能证明成员或完整覆盖。",
                        "查找文件签名", entrance: entrance, overlay: exe, officialOnly: officialOnly),game.Root));
                }
            }
            foreach (var row in rows)
            {
                if (hints.Count >= limit) break;
                if (row.NextAction is not ("confirm-source-before-local-engine" or "issue-feedback") || !Record(row.Source)) continue;
                bool official = row.NextAction == "issue-feedback";
                hints.Add(Bind(Suggest(row.Source, row.NextAction, official ? "inspect" : "probe",
                    official ? "保留已命中的官方读取器及失败阶段，核对样本后准备问题反馈。" :
                    "先 inspect 核对来源用途，再按小窗口 probe。若无精确结果，可换一次任务表述。仅在获得新证据后重查。",
                    official ? "检查文件与目录" : "查找文件签名", entrance: entrance, officialOnly: officialOnly),game.Root));
            }
        }
        if (noOutput)
        {
            if (hints.Count == 0)
                hints.Add(Suggest(".", "no-usable-output", "inspect", "没有可用产物。先核对主体来源和目录分布，不登记空项目。",
                    "检查文件与目录", input: "directory", officialOnly: officialOnly));
            hints.Add(Suggest("staging", "only-if-staged", "ingest",
                "仅在已有暂存资源且没有可用项目时准备 ingest-manifest.json。替换示例路径，用 --source-root 绑定原目录。无基线时省略 nativeBaselineProject，未知区段时同时省略偏移和长度。按实际工具填写 provenance，成员未证实时勿声明 member。证据另存 evidence。只验收本批产物。" +
                DialogueKinds + Preflight + StrictIngest,
                "外部素材入库 逐包来源", "ingest", "staging", hasProject: false, officialOnly: officialOnly) with
            {
                ManifestExample = new
                {
                    schemaVersion = 1, sourceRoot = "D:/sample/Game", nativeBaselineProject = "D:/work/baseline",
                    provenance = new { tool = "sample extractor" },
                    assetHints = new Dictionary<string, object>
                    {
                        ["image/001.png"] = new { sourcePackage = "data.bin", sourceKind = "derived", sourceOffset = 4096, sourceLength = 1200 }
                    }
                }
            });
        }
        return hints.ToArray();
    }

    internal static Hint[] ForProject(bool unmapped, IEnumerable<string> actions, AgentSourceRouting.Route[] routes,
        bool missingDialogue = false, bool reviewPixels = false, ProjectSession? project = null, ToolAction? scriptAction = null)
    {
        var ids = actions.ToHashSet(StringComparer.Ordinal);
        var hints = new List<Hint>();
        if (unmapped || ids.Overlaps(["resolve-resource-dependencies", "resolve-speakers", "align-unpaired-translations"]))
            hints.Add(Suggest("project", unmapped ? "unmapped-external-assets" : "project-correction", "patch",
                "先核对来源。补全已有项目时保留快照及 snapshotId，重开核对并验证可回滚。无法增量修复时另建并列项目，保留旧项目。" + Patch,
                "补全已有项目", "project", "project", hasProject: true) with
                { Action = new("needs-input","补全已核对的增量","补丁清单和已核实的修正","快照与净增","无增量时保留原项目。","先核对缺项。",true) });
        if (scriptAction!=null)
            hints.Add(Suggest("project","script-evidence","probe-script","检查同组原件和对照，试读后保留见证，再按未核范围决定是否继续。","探测疑似编译剧本",
                input:scriptAction.Argv?.Contains("--select")==true?"project":"file",hasProject:true) with {Action=scriptAction});
        else if (missingDialogue || ids.Overlaps(["parse-unhandled-scripts", "review-script-witnesses"]))
            hints.Add(Suggest("project", "script-evidence", "inspect", "核对原始剧本、消息与选项。引用清单、帧描述和配置不能计为剧情。",
                "检查文件与目录", hasProject: true) with { Action = scriptAction ?? AssetAction(project,"script") ??
                    new("needs-input","核实剧本","原始脚本或消息见证","可复核台词及选项","缺证据保留未恢复。","查未导出的脚本来源。") });
        if (!missingDialogue && ids.Contains("link-dialogue-voices"))
            hints.Add(Suggest("project", "voice-evidence", "voice-align", "只用 --mode inspect 查实语音调用，核对台词与调用关系后再试配。",
                "语音对齐", "project", "project", hasProject: true, hasDialogue: true) with
                { Action = project == null ? null : Ready("核对语音调用","台词与音轨均存在","语音调用和未匹配项","仅观察，不自动应用。","回查剧本引用。",
                    ["voice-align",project.Root,"--mode","inspect"],new {project=project.Root,mode="inspect"}) });
        if (hints.Count < 3 && (reviewPixels || ids.Overlaps(["classify-uncategorized-images", "review-dynamic-portrait-preview"])))
            hints.Add(Suggest("project", "image-evidence", "verify-pixels", "先查图层与参照条件。有可信参照 PNG 时再用 probe <图像> --mode pixels --reference <参照> 核对颜色与透明度，未核对时保留待核。",
                "核对图像像素", "verify", "file", hasProject: true) with {Action=AssetAction(project,"image") ??
                    new("needs-input","像素对照","导出 PNG 与独立可信参照","尺寸、颜色与透明度","缺参照保留待核。","记录布局依据。")});
        if (AssetAction(project,"audio") is { } audio)
            hints.Add(Suggest("project","audio-range","verify-range","确认原样导出后核实来源字节。清单批量核验用 probe --mode ranges。","核对源区段","verify","file",hasProject:true) with { Action=audio });
        foreach (var row in routes.Where(r => r.NextAction == "confirm-source-before-local-engine")
                     .DistinctBy(r => r.Source, StringComparer.OrdinalIgnoreCase).Take(24))
        {
            var hint = Suggest(row.Source, row.NextAction, "probe", "先核对原包与用途，再做小窗口探测。补全时保留旧项目与快照。",
                "查找文件签名", hasProject: true);
            hints.Add(project == null ? hint : Bind(hint,project.Document.SourceRoot));
        }
        return hints.ToArray();
    }
}

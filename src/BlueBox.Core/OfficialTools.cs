using System.Text.Json;

namespace BlueBox.Core;

internal static class OfficialTools
{
    internal const string FileName = "官方工具库.sqlite3";
    private static LibraryTool Card(string id, string name, string category, string summary, string usage,
        string[] tags, string[]? extensions = null, string[]? magic = null, string[]? engines = null) =>
        new(id, name, category, summary, "bluebox", "bluebox-cli " + usage, tags, extensions ?? [], magic ?? [], engines ?? [], [])
        { Conditions = Describe(id) };

    private static ToolConditions Describe(string id) => id switch
    {
        "inspect" => new(["inspect"], ["file","directory"], "可读路径；仅文件可加 --hash", "不解析整个封包", false, "文件头、附加数据或目录分布", "针对单文件选窗口 probe"),
        "probe" => new(["inspect","verify"], ["file"], "单文件与有效锚点", "签名命中不代表实际成员", false, "偏移、窗口字节数、命中数和截断状态", "用 --mode slice --struct-hint 读前 4 KiB 内的指定切片。签名扫描 --scan-bytes 单窗上限 64 MiB。已确认附加区用 --anchor pe-overlay，可按 --types OGG,WAV 过滤。按 scanComplete 和 detailsComplete 分别续扫或取明细。"),
        "scan" => new(["inspect","extract"], ["file","directory"], "游戏目录或光盘镜像", "不能把散图识别当作主体可读", false, "入口、主体和待核来源", "对可读来源 extract，对待核来源 inspect"),
        "extract" => new(["extract"], ["file","directory"], "有可读入口与新项目路径", "不覆盖已有项目", true, "逐包来源和产物", "核对 outcome 和 sourceRoutes"),
        "decode" => new(["extract","verify"], ["file"], "独立媒体文件或压缩流。仅对已知签名尝试，格式支持依实际解码器", "不保证任意相似格式可解", true, "实际导出类型和警告", "原件保留不等于解码成功"),
        "diagnose" => new(["project","verify"], ["project"], "已有项目", "不修复资源", false, "缺口与未验证项", "按来源复核或补丁"),
        "local-engine-dry-run" => new(["inspect","verify"], ["file"], "机械规则及样本文件", "不支持 ai-recipe", false, "有限成员试读结果", "人工核对样本与声明"),
        "voice-align" => new(["project","verify"], ["project"], "项目含音轨与台词证据", "不凭音轨数判断已关联", false, "inspect 模式只返回引用证据", "试配并核对后才应用改动"),
        "organize" => new(["project"], ["project"], "已有项目和分类依据", "无法修复缺失来源", true, "分类汇总", "诊断剩余缺口"),
        "ingest" => new(["ingest"], ["staging"], "暂存资源、新项目和来源清单。示例 {\"schemaVersion\":1,\"assetHints\":{\"cg.png\":{\"sourcePackage\":\"data.bin\",\"sourceKind\":\"member\"}}}", "不得将证据报告当游戏素材", true, "来源、资产与未核项", "核对 sourceCoverage 和 completion"),
        "patch" => new(["project"], ["project"], "已有项目及补丁清单", "不支持的替换应另建项目并保留旧版", true, "补丁快照和净增资源", "保存 snapshotId，重开项目核对净增和缺口，必要时回滚"),
        "rollback" => new(["project"], ["project"], "已有项目与快照", "不能恢复已手动删除的项目", true, "回退后的项目记录", "重开核对"),
        "probe-script" => new(["inspect","verify","project"], ["file","staging","project","directory"], "本轮可读原件或包含候选的目录", "提供结构证据，不能证明已解出剧情", false, "样本、范围、标记和边界候选", "挑选有差异的两份原件试读一段。记录偏移和失败原因。有新证据再换样本复核。"),
        "verify-script-map" => new(["verify","ingest"], ["staging"], "暂存清单中的 scriptMaps、原件和逐行可读见证", "不独立证明语义、人物或剧情覆盖", false, "原件指纹、展开区段和可读见证", "核实冲突后再导入，已有项目用补丁保留快照。"),
        "verify-audio" => new(["verify"], ["file"], "独立 Ogg、WAV 或原文件与候选起点", "不从文件头推断脚本关联", false, "音轨结构与边界核验", "独立文件省略偏移。原包使用 --offset 指定候选的文件绝对偏移。"),
        "verify-ranges" => new(["verify"], ["staging"], "暂存清单、源根与原样区段", "不可将转码输出当作原件", false, "逐项比对及未核原因", "清单声明 byteExact，旧清单仅显式选择已知原样文件。"),
        "verify-pixels" => new(["verify"], ["file"], "PNG 与可信参照 PNG", "无参照不能断言颜色正确", false, "像素、通道及透明度差异", "差异未解释前标为待核"),
        "verify-range" => new(["verify"], ["file"], "原包、导出文件和来源偏移", "只适用于原样字节，不适用于转码结果", false, "区段比对", "逐项记录来源"),
        "verify-manifest" => new(["ingest"], ["staging"], "暂存区", "不能代替实际入库校验", false, "来源缺口和清单风险", "修正清单后再导入"),
        _ => throw new InvalidOperationException($"工具缺少适用性声明 {id}")
    };

    internal static readonly LibraryTool[] Cards =
    [
        Card("inspect", "检查文件与目录", "inspect", "只读查看文件头、分段熵、目录分布和程序元数据。",
            "inspect <path>", ["file header", "hash", "ファイル情報", "目录"], [".exe", ".dll"], ["4D5A"]),
        Card("probe", "查找文件签名", "inspect", "在限定范围检查字节片段、偏移和嵌套媒体标志。",
            "probe <file> --mode signatures", ["signature scan", "scan file signatures", "文件签名", "切片", "シグネチャ", "ファイル署名", "未知封包", "叠加层", "pe overlay", "嵌套媒体", "文件特征"]),
        Card("scan", "识别游戏入口", "inspect", "只读扫描游戏目录或光盘镜像，列出引擎、候选封包和读取器。",
            "scan <game-dir-or-disc-image>", ["game engine detection", "引擎", "ゲーム判定"], [".iso", ".xp3", ".pck"], ["585033", "47445043"], ["kirikiri", "godot"]),
        Card("extract", "提取游戏资源", "extract", "把所选游戏入口的资源提取到新项目，按包报告结果。",
            "extract <game-dir> --output <new-project>", ["extract archives", "资源提取", "展開"]),
        Card("decode", "单文件媒体解码", "decode", "解码支持的独立媒体文件或展开压缩流，写入指定输出。",
            "decode <file> --output <output>", ["image decode", "audio", "压缩", "画像変換"], AgentDecoder.MediaFormats.Select(format => "." + format).ToArray(), ["89504E47", "544C47"], ["kirikiri"]),
        Card("diagnose", "诊断项目缺口", "diagnose", "查找提取失败、资源缺失、脚本及语音关联异常，给出后续建议。",
            "diagnose <project>", ["diagnose missing assets", "部分成功", "缺口", "診断"]),
        Card("local-engine-dry-run", "试验本机引擎方案", "inspect", "只读试验 declarative-archive 或 reader-route 机械规则，核对成员样本。",
            "local-engine dry-run <file> --proposal <proposal.json>", ["dry run", "试跑", "规则", "事前確認", "declarative-archive", "reader-route"]),
        Card("voice-align", "语音与台词对齐", "audio", "检查台词引用的语音 ID 和音轨，支持映射规则试配。应用修改前先核对候选。",
            "voice-align <project> --mode inspect", ["voice alignment", "match dialogue to audio", "语音对齐", "台词匹配", "音声と台詞の対応"], [".ogg", ".wav", ".opus"]),
        Card("organize", "整理项目资源", "project", "按规则重新分类项目，按需重新解析台词。",
            "organize <project>", ["classification", "分类整理", "仕分け"]),
        Card("ingest", "创建共解项目", "project", "验证暂存区来源、清单和实际文件，新建项目。",
            "ingest <staged-dir> --output <new-project> --manifest <ingest-manifest.json> --source-root <game-dir>", ["import", "外部入库", "外部素材入库", "逐包来源", "取り込み"]),
        Card("patch", "补全已有项目", "project", "校验补充资产和台词，保存快照后写入项目。",
            "patch <project> --patch <manifest>", ["project patch", "增量补全", "追加"]),
        Card("probe-script", "探测疑似编译剧本", "inspect", "只读比较疑似编译脚本原件的头部、标记、记录长度、控制符和文本线索。仅供试读选样。",
            "probe <file-or-directory> --mode script", ["编译脚本","编译剧本","二进制剧本","台词读取","文本恢复","台词恢复","脚本文字","未知剧本","脚本结构","compiled script","scenario text","シナリオ解析"]),
        Card("verify-script-map", "核对文字来源", "verify", "预检 scriptMaps，核对展开原件与可读见证间的映射。",
            "probe <staged-dir> --mode script-map", ["文字来源","台词来源","映射预检","script map","scriptMaps","script witness","原文见证"]),
        Card("verify-audio", "核验音频结构", "verify", "只读核对独立 Ogg、WAV 或原文件指定位置的流边界。",
            "probe <file> --mode audio", ["Ogg EOS", "音频校验", "音轨完整性", "结束页", "音频边界"], [".ogg", ".wav", ".opus"], ["4F676753"]),
        Card("verify-ranges", "批量核对原样区段", "verify", "按暂存清单逐项核对原样文件，保留未知和不适用项。",
            "probe <staged-dir> --mode ranges --source-root <game-dir>", ["批量区段", "batch ranges", "原样资源清单"]),
        Card("verify-pixels", "核对图像像素", "verify", "使用可信参照 PNG 检查颜色、通道和透明度。",
            "probe <png> --mode pixels --reference <trusted-png>", ["pixel comparison", "透明度", "红蓝通道", "像素核验", "色差", "透過比較"], [".png"]),
        Card("verify-range", "核对源区段", "verify", "核对原始区段与原样导出文件是否逐字节一致。",
            "probe <exported-file> --mode range --reference <package> --offset <byte-offset>", ["byte comparison", "逐字节", "区段比对", "区間比較"]),
        Card("verify-manifest", "入库预检", "verify", "检查暂存目录中的清单与来源信息。",
            "probe <staged-dir> --mode manifest", ["manifest preflight", "清单预检", "入库前检查", "清单检查"]),
        Card("rollback", "回滚项目补丁", "project", "将项目恢复到所选快照的补丁之前。",
            "rollback <project>", ["rollback snapshot", "快照回滚", "復元"])
    ];

    internal static bool Reserved(string id) => Cards.Any(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
    internal static bool ReservedName(string name) => Cards.Any(c => c.Name == name.Trim() || c.Id.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    // Developer-only generation. Runtime code opens the published file read-only.
    internal static void Build(string output)
    {
        var vectors = ToolSearch.EncodeCards(Cards, CancellationToken.None)
            ?? throw new InvalidOperationException("构建官方工具库需要可校验的本机 E5 模型。");
        if (File.Exists(output)) throw new IOException("请先选择新的构建输出。");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        using var db = new ToolDatabase(output, false);
        db.Initialize(local: false);
        db.Execute("BEGIN IMMEDIATE");
        foreach (var card in Cards)
            db.Execute("INSERT INTO tools(id,revision,metadata,vector,model,pending) VALUES(?,1,?,?,?,0)",
                card.Id, JsonSerializer.Serialize(card, DataJson.LineOptions), vectors[card.Id], ToolSearch.Model);
        db.Execute("COMMIT");
    }
}

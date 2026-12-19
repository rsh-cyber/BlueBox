using System.Text;

namespace BlueBox.Core;

public sealed record CompatibilityEntry(string Title, string Vendor, string? Released, string Edition, string Engine,
    string Format, string Evidence, string Finding, string Limitation, string Source, string[] ToolIds,
    string[] Aliases, string? ReferenceTool = null, string? PostProcessing = null)
{
    public string? SampleManifestSha256 { get; init; }
    public string? TestVersion { get; init; }
    public string? TestedOn { get; init; }
    public string? Stage { get; init; }
    public string Scope { get; init; } = "historical";
    public string Match { get; init; } = "manual-search";
    public string Applicability => Match == "manifest-match"
        ? "封包清单摘要一致，仍需核对本轮内容和校验结果。"
        : "仅供线索检索，未确认与所选发行版相同。";
}

/// <summary>Local evidence only. No downloads, registration, execution or support-status changes.</summary>
public static class CompatibilityLibrary
{
    private const string Feedback = "用户实测反馈 2026-12-12";
    private const string Archive = "https://blog.ztjal.info/category/acg/acg-data";
    private static readonly CompatibilityEntry[] Entries =
    [
        new("天使☆騒々 RE-BOOT！", "ゆずソフト", "2023-04-28", "日版 13 包样本", "Kirikiri", "XP3 Hxv4",
            "蓝匣分阶段实测", "13 包均已尝试，58,959 项中 58,958 项通过成员校验，另行选源成图 24 张。",
            "data.xp3 有 1 项拒收、1 项安全排除。目录版本需选择，24 张为独立成图样本，未确认整作完成。",
            "TASK-109 双作实测", ["scan","diagnose"], ["天使纷扰","天使嚣嚣","柚子社","evimage.xp3"])
        {
            Scope = "tested-sample", TestedOn = "2026-12-17", TestVersion = "1.2.0-a+08128fe",
            Stage = "controlled-extraction / independent-cg",
            SampleManifestSha256 = "081A6E92AB186EE674D44EDB86803B7429F4997756EBCACED16D37D30F9408E8"
        },
        new("RIDDLE JOKER", "ゆずソフト", "2018-03-30", "日版 9 包样本", "Kirikiri", "XP3",
            "蓝匣分阶段实测", "9 包常规识别，8 包命中官方配置。video.xp3 提取时核验通过 12 项，含 11 个 WMV 和 1 个 MP4。",
            "扫描阶段大视频仅延后核验。用户旧报错无同版指纹，不能据此结案。",
            "TASK-109 常规扫描与视频复核", ["scan","diagnose"], ["RIDDLE_JOKER","柚子社"])
        {
            Scope = "tested-sample", TestedOn = "2026-12-17", TestVersion = "1.2.0-a+08128fe",
            Stage = "normal-scan / video-extraction",
            SampleManifestSha256 = "F3ACBD63E5E1C352108A5CB5EEDDF8957972EE07D1AD49830E0F075B7E312F7C"
        },
        new("魔女的夜宴", "ゆずソフト", null, "Steam 15 包样本", "Kirikiri", "XP3 Hxv4",
            "蓝匣分阶段实测", "15 包均已尝试，48,100 项中 48,099 项通过成员校验。独立选源两批成图 24 张。",
            "data.xp3 有 1 项拒收。审计超时后通过受信恢复建库。两版目录共用差分表，需选择来源。",
            "TASK-109 双作实测", ["scan","diagnose"], ["サノバウィッチ","柚子社"])
        {
            Scope = "tested-sample", TestedOn = "2026-12-17", TestVersion = "1.2.0-a+08128fe",
            Stage = "controlled-extraction / recovery / independent-cg",
            SampleManifestSha256 = "5F26FD8A43A3768D2B928E946C39C5FF74E4E70E437E7666F14ED0FDD3E7D378"
        },
        new("天使☆騒々 RE-BOOT！", "ゆずソフト", "2023-04-28", "日文 1.11", "Kirikiri", "XP3 Hxv4",
            "历史失败记录", "旧版扫描 13 包中 12 包索引未通过，未得到事件 CG。", "仅限当时的索引检查。后续日版受控提取已有独立实测。",
            "蓝匣实包复核 2026-12-11", ["scan","diagnose"], ["天使纷扰","天使嚣嚣","柚子社","evimage.xp3"])
        { TestedOn = "2026-12-11", Stage = "historical-index" },
        new("天使☆騒々 RE-BOOT！", "ゆずソフト", null, "KRKR 移植版", "Kirikiri", "XP3 PIMG PSB",
            "移植版历史实测", "主包保留 105 份原件、展开 3,634 个图层，嵌套拒绝为零。四包累计 138 份 PIMG、4,521 个图层。另有 4,194 项独立媒体被拒绝。",
            "旧记录含 PNG 863、TLG 3,324、WMV 7 项校验不符。逐成员原因与完整事件 CG 待复验，日文发行版另查。",
            "蓝匣 PIMG 复核 2026-12-12", ["diagnose","decode"], ["天使纷扰","天使嚣嚣","柚子社","evimage.xp3"], null, "底图与差分映射待核")
        { TestedOn = "2026-12-12", Stage = "historical-layers" },
        new("RIDDLE JOKER", "ゆずソフト", null, "未提供", "Kirikiri", "XP3",
            "用户自述", "12 项均未导出。", "缺原包，无法确认具体原因。", "蓝匣 1.1.2 反馈汇总 2026-12-11",
            ["scan","diagnose"], ["柚子社"])
        { TestedOn = "2026-12-11", TestVersion = "1.1.2", Stage = "user-report" },
        new("淫祠屋敷", "未知", null, "未提供", "Godot", "PCK",
            "用户自述", "用户报告无可用结果。", "需核实程序版本、原始输出和样本。", Feedback,
            ["scan","inspect"], ["InshiYashiki"]),
        new("放学后 3", "BISHOP", null, "用户反馈版", "BISHOP", "BSA",
            "用户自述", "相对路径出现大量只含单个文件的目录。", "旧项目可能已由用户手工调整目录。", Feedback,
            ["diagnose"], ["放学后","被狙击的彩虹"], null, "保留层级并核对重名项"),
        new("爆乳催○ナース", "未知", null, "用户反馈版", "Softpal", "待核",
            "用户自述", "有资源导出，静态台词为零。", "需核对编译态脚本与说话人数据。", Feedback,
            ["diagnose","inspect"], ["脚本","零台词"]),
        new("对魔忍阿莎姬 ZERO", "未知", null, "用户反馈版", "catalog-archives", "待核",
            "用户自述", "有导出记录，未获得静态对白。", "需独立核对该版脚本格式。", Feedback,
            ["diagnose"], ["対魔忍","阿莎姬"]),
        new("对魔忍红", "未知", null, "用户反馈版", "Kirikiri", "XP3",
            "用户自述", "反馈记录中静态台词为零。", "需区分台词、音轨与动态引用，其他版本结论不通用。", Feedback,
            ["voice-align","diagnose"], ["対魔忍","对魔忍"]),
        new("おっぱいスパイ学園", "未知", null, "HSPY 用户反馈版", "Kirikiri", "XP3 Hxv4",
            "用户自述", "报告称两个语音包共 19,039 项。", "封包数记录有差异，待实包播放核对。", Feedback,
            ["scan","diagnose"], ["HSPY"]),
        new("魔女的夜宴", "ゆずソフト", null, "第三方报告版", "Kirikiri", "XP3 Hxv4",
            "作者实测", "外部报告列出 10 包 35,281 项。", "随附证据不覆盖全部成员，蓝匣未独立验收该结论。",
            "cxdec-hxv4-static-analysis / docs/core/hxv4/10-validation-results.md", ["diagnose"], ["サノバウィッチ","柚子社"]),
        new("立绘差分合成", "跨作品", null, "资料线索", "多引擎", "图层与坐标",
            "待复现", "参考外部图层合成工具的用途。", "需逐作品核实坐标、透明度、图层顺序与鉴赏表。",
            "https://blog.ztjal.info/my-computer-using/hate-software/galphotoauto", ["inspect","decode"],
            ["立绘","差分","CG"], "GalPhotoAuto", "图层合成"),
        new("封包与后处理资料索引", "跨作品", null, "资料线索", "多引擎", "多格式",
            "待复现", "历史资料检索入口。", "外部工具和评论均需独立核实对应发行版。", Archive, [],
            ["BISHOP","Softpal","对魔忍","乜都讲D","立绘"])
    ];

    private static string Normalize(string text) => text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();

    public static IReadOnlyList<CompatibilityEntry> Search(string query, int limit = 5)
    {
        if (BlindTestMode.IsActive) throw new InvalidOperationException("独立盲测不查询历史兼容性资料。");
        if (string.IsNullOrWhiteSpace(query) || query.Length > 512 || limit is < 1 or > 100)
            throw new ArgumentException("请提供兼容性查询词（最多 512 字符）及 1 至 100 的结果上限。");
        var terms = Normalize(query).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return Entries.Where(e =>
        {
            string fields = Normalize(string.Join(' ', e.Title, e.Vendor, e.Released, e.Edition, e.Engine, e.Format,
                e.Evidence, e.Finding, e.ReferenceTool, e.PostProcessing, e.Stage, e.SampleManifestSha256, e.TestVersion,
                e.TestedOn, string.Join(' ', e.ToolIds), string.Join(' ', e.Aliases)));
            return terms.All(t => fields.Contains(t, StringComparison.Ordinal));
        }).OrderByDescending(e => terms.All(t => Normalize(e.Title).Contains(t, StringComparison.Ordinal)))
          .ThenByDescending(e => e.Scope == "tested-sample")
          .Take(limit).Select(e => e with { ToolIds = [..e.ToolIds], Aliases = [..e.Aliases] }).ToArray();
    }
}

namespace BlueBox.Core;

internal static class AgentRulesExport
{
    internal sealed record CategoryDirectory(string Category, string Path);
    private sealed record Rule(string Id, string Description);
    private sealed record ProjectEntry(string Id, string Path, string Format, bool Optional);

    private static readonly string[] StandardCategories =
    [
        "CG", "CG 缩略图", "CG候选", "LZ4 封装资源", MetaAssets.Image, MetaAssets.Document, MetaAssets.Audio,
        "PSB 对象", "SD", "SD图像", "其他", "其他图像", "其他版本脚本", "其他资源", "其他音频",
        "前景层候选", "制作名单", "剧情脚本", "分层图像", "动画与色调数据", KirikiriAssets.LipDataCategory,
        DynamicPortraitModels.Category, "图像", "图像用途待验证", "图像部件", "场景与角色索引", "场景图像",
        "备份版图像", "多用途图像", "封包原件", "引擎动画", "待支持的汉化资源", "待解码资源", "战斗演出",
        "文案", "本机覆盖图像", "汉化版文本", "测试脚本", "测试文案", "演出图像", "源文件留档",
        "界面", "界面文案", "界面脚本", "立绘", "立绘候选", "立绘合成", "索引与元数据", "系统语音", "翻译文本",
        "背景", "背景候选", "背景层候选", "脚本与文案", "脚本与配置", "脚本资料", "蒙版", "蒙版候选",
        "补丁剧本", "补丁脚本", "视频", "语音", "语音音量表", "资料", "音乐", "音效", "音频循环标记",
        "静态预览", "头像与表情"
    ];

    internal static CategoryDirectory[] Categories() => StandardCategories.Order(StringComparer.Ordinal)
        .Select(category => new CategoryDirectory(category, Organized(category == "其他" ? "其他资源" : category))).ToArray();

    private static string Organized(string relative) => ProjectOrganizer.Folder + "/" + relative;

    internal static AgentResult Export(OrganizeRules? rules = null) => ExportEffective(rules ?? OrganizeRules.Load(BlindRoundPaths.DefaultState));

    private static AgentResult ExportEffective(OrganizeRules rules) => new(new
    {
        OrganizerRevision = ProjectOrganizer.Revision,
        OrganizedRoot = ProjectOrganizer.Folder,
        Categories = StandardCategories.Concat(rules.CategoryFolders.Keys).Concat(rules.ClassificationRules.Select(rule => rule.TargetCategory))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal)
            .Select(category => new CategoryDirectory(category, Organized(rules.CategoryFolder(category) ??
                (category == "其他" ? "其他资源" : category)))).ToArray(),
        Priorities = new Rule[]
        {
            new("native-kind", "用读取器识别的媒体种类和来源登记资源。通用文件名和包名规则提供基础分类。"),
            new("initial-browse-role", "引擎专用的资源目录、鉴赏表、命名约定和经核验的台词配音链接细化浏览分类。"),
            new("review-evidence", "交叉核对图层、鉴赏记录、差分基底与音轨。证据冲突保留为候选、多用途或待核。"),
            new("member-directory", "对符合条件的资源，已读封包的成员目录可以补充用途证据。需要明确且不冲突的目录角色。"),
            new("verified-script-role", "已核验的静态调用和来源归属可以更新分类。LiveMaker 鉴赏与其他明确用途同时成立时保留为多用途。"),
            new("overlay", "YU-RIS 对应的同作外置脚本与媒体覆盖，按已核验的目录和资源成员整理。"),
            new("final-role", "按脚本投放 Meta、其他 Meta 证据、动态立绘成员、Unity 虚拟路径角色的先后顺序处理最终分类。"),
            new("declarative-rules", "保留 Meta 证据和已核验的动态立绘，按规则来源、priority 和数组顺序应用第一条匹配的规则。"),
            new("publication", "按最终分类和浏览组复制校验过的资源。完整模型引用保持相对位置，校验失败的图像容器保留可核验的原件。")
        },
        Layouts = new ProjectEntry[]
        {
            new("category-group", Organized("{category}/{group}/{name}"), "file", true),
            new("category-frames", Organized("{category}/{group}/{asset-stem}/{frame-name}"), "file", true),
            new("portrait-members", Organized(DynamicPortraitModels.Category + "/{group}/{model-relative-path}"), "file", true),
            new("composition", Organized("立绘合成/{name}"), "file", true),
            new("script-view", Organized("{text-category}/{script-stem}.txt"), "text", true),
            new("story-order", Organized("文案/按脚本顺序/全文.txt"), "text", true),
            new("by-speaker", Organized("文案/按说话人/{speaker}.txt"), "text", true),
            new("translation-paired", Organized("{translation-category}/逐句对照.txt"), "text", true),
            new("translation-unresolved", Organized("{translation-category}/待核对文本.txt"), "text", true),
            new("kinetic-navigation", Organized("文案/按章节阅读.html"), "html", true),
            new("scene-navigation", Organized("文案/剧情场景导航.html"), "html", true)
        },
        ProjectFiles = new ProjectEntry[]
        {
            new("project", "bluebox.project.json", "json", false),
            new("assets", "assets.jsonl", "jsonl", false),
            new("resources", "资源/", "directory", true),
            new("loose-scripts", "散装剧本/", "directory", true),
            new("loose-video", "散装视频/", "directory", true),
            new("image-previews", "PNG/", "directory", true),
            new("composition-outputs", "合成立绘/", "directory", true),
            new("composition-report", "合成立绘/合成报告.json", "json", true),
            new("dialogue", "文本/台词与原语音.jsonl", "jsonl", true),
            new("category-index", "分类索引.json", "json", true),
            new("project-rules", OrganizeRules.FileName, "json", true),
            new("extraction-report", "诊断/提取模块报告.json", "json", true),
            new("extraction-entrance", "诊断/提取入口.json", "json", true),
            new("reader-trials", "诊断/读取器试读记录.json", "json", true),
            new("text-report", "诊断/文案解析报告.json", "json", true),
            new("organized-assets", Organized("资源清单.jsonl"), "jsonl", true),
            new("organized-dialogue", Organized("文案/文案与配音.jsonl"), "jsonl", true),
            new("organization-report", Organized("整理报告.json"), "json", true),
            new("generated-checksums", Organized(".generated.json"), "json", true),
            new("pending-checksums", Organized(".generated.pending.json"), "json", true),
            new("pending-asset-checksums", Organized(".generated.assets.pending.jsonl"), "jsonl", true),
            new("ownership-marker", Organized(".bluebox-organizer"), "text", true),
            new("overview", "开始这里.txt", "text", true)
        },
        ProjectSchemaVersion = 1,
        OrganizeRules = new
        {
            OrganizeRules.SchemaVersion,
            PortablePath = "Data/" + OrganizeRules.FileName,
            ProjectPath = OrganizeRules.FileName,
            Precedence = new[] { "explicit", "project", "portable", "builtin" },
            MergeOrder = "同名分类路径和文本视图开关逐项覆盖，规则 ID 在高优先级来源中出现时取代低优先级定义。",
            EvaluationOrder = "高优先级来源优先，在同一来源内按 priority 升序及数组顺序应用第一条匹配规则。",
            Schema = new
            {
                CategoryFolders = "分类名到安全相对目录的对象。",
                RuleFields = new[] { "id", "enabled", "priority", "engines", "kinds", "extensions", "pathPrefixes", "pathSegments",
                    "fileNameGlobs", "minWidth", "maxWidth", "minHeight", "maxHeight", "minBytes", "maxBytes", "targetCategory",
                    "targetGroup", "evidence", "overrideBuiltin" },
                Kinds = new[] { "image", "audio", "video", "script", "other" },
                Globs = "支持 * 与 ?。含 / 时匹配归一化资源路径，否则匹配文件名，忽略大小写。",
                TextViews = new OrganizeRules.TextViewSettings(),
                Limits = new { OrganizeRules.MaxFileBytes, OrganizeRules.MaxRules, OrganizeRules.MaxListItems, OrganizeRules.MaxPathChars },
                ProtectedCategories = new[] { MetaAssets.Image, MetaAssets.Document, MetaAssets.Audio, DynamicPortraitModels.Category }
            },
            rules.Sources,
            rules.CategoryFolders,
            rules.ClassificationRules,
            rules.TextViews,
            Diagnostics = rules.Warnings
        }
    }, rules.Warnings.Count == 0 ? 0 : 2, rules.Warnings);
}

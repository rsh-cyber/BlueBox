namespace BlueBox.Core;

internal static partial class AgentToolGuidance
{
    // Separate the running version's field contract from the indexed metadata and its E5 vector.
    internal const string Capabilities =
        "跨版本先查 capabilities --summary。data.intake.schemaVersion=1 时按 strict、reviewId、summary、patchPreflight 等开关调用。" +
        "快览看 data.diagnostics.quick。字段缺失时按未知处理，勿猜测已支持或跳过核对。";
    internal const string DialogueKinds =
        "先区分 kind 的用途。scriptWitnesses.rules 与 scriptMaps 可以写 message。普通 dialogue 和 addDialogue 中，" +
        "有说话人的正文写 dialogue，旁白写 narration，选项写 choice，不能填 message。勿全局改写规则或二进制映射。";
    internal const string Preflight =
        "先用 probe <暂存目录> --mode manifest 查 data.dialogueReview。核对 total、accepted、rejected、issues 和 canProceed。" +
        "普通对白保留 scriptWitnesses，编译映射另用 scriptMaps，不共用见证。未提供映射就省略该字段。" +
        "比对 data.binaryMappings，遇到拒收或证据冲突先修正再复检。不得删规则求通过。字段通过后仍需核验原文、剧本覆盖和音轨。";
    internal const string StrictIngest =
        "新项目用 ingest --strict --summary。可用 --review-id 传回同一清单的 data.dialogueReview.reviewId。" +
        "即使 ok=true，也须核对 data.published。为 false 时没有新项目，按 data.state 和 issueSummary 修正后重新预检。";
    internal const string Patch =
        "补丁先用 patch <项目> --patch <清单> --preflight，只有 data.canProceed 为真才去掉 --preflight 写入，保留 data.snapshotId。" +
        "addDialogue 引用新旧音轨都用 voiceRelativePath。修改已有台词才用 dialoguePatches[].voiceAssetId。";
    internal const string Review =
        "看顶层 warningCount 和 issueSummary，正文、旁白和选项分别统计。核对 data.scriptAcceptance 的 missingEntries、" +
        "explicitVoiceReferences 与 verifiedVoiceBindings。普通规则看 ordinaryState，编译区段看 binaryMappings。" +
        "未知不能计为零，只有选项或 ok=true 均不能证明正文齐全。";
    internal const string Diagnostics =
        "diagnose <项目> --quick 仅作快览。正式复核用 diagnose <项目> --summary，可加 --timings 观察分段耗时。" +
        "speakerCandidates 仅为相邻姓名线索，用 --detail-skip 翻页。未经独立核对不得绑定人物或语音。";

    internal static string? ExecutionGuide(string id)
    {
        string? guide = id switch
    {
            "ingest" or "verify-manifest" => Capabilities + DialogueKinds + Preflight + StrictIngest + Review,
            "probe-script" or "verify-script-map" => DialogueKinds + "试读与映射只覆盖所查原件及区段。" + Preflight,
            "patch" => Capabilities + DialogueKinds + Patch + "核对 UTF-8 清单未超过 16 MiB。local-engine preflight 只检查本机引擎提案。" + Review,
            "diagnose" => Capabilities + Diagnostics + Review,
            _ => null
        };
        return guide == null ? null : guide + $"详规见 {AgentGuideCatalog.IssueAndIntakeUri}。";
    }
}

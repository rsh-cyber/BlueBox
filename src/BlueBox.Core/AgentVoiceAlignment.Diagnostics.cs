namespace BlueBox.Core;

internal static partial class AgentVoiceAlignment
{
    internal static object Capabilities() => new
    {
        since = "1.1.1", cliDefaultMode = "inspect", cliDefaultSince = "1.1.3", mcpModeRequired = true,
        modes = new[] { "inspect", "match" },
        cli = new[] { "--mode", "--rule", "--sample-limit", "--apply", "--register" },
        inspect = "voice-align <项目目录> --mode inspect",
        preview = "voice-align <项目目录> --mode match --rule <UTF-8 JSON 文件>",
        apply = "核对 samples、issues 和 summary 后显式加 --apply，保留 snapshotId。需要入库时加 --register。",
        rollback = "rollback <项目目录> --snapshot <snapshotId>",
        mcp = "bluebox_voice_align 须指定 mode。match 使用内联 rule，默认 dryRun=true，确认应用时设为 false。",
        rule = new
        {
            strategy = new[] { "mappings", "script-regex" }, overwriteExisting = false,
            provenance = new[] { "agent", "tool", "note" },
            mappings = new
            {
                entries = "1–100000 项。每项填写 voiceAssetId 和 lineId，或 voiceAssetId、sourceScript 与 sourceLine。",
                evidence = "可选，说明如何核对音轨归属。先用项目中的实际 ID 替换样例。"
            },
            scriptRegex = new
            {
                pattern = "1–512 字符，推荐命名捕获组 (?<id>...)。只匹配已核对的静态文件名。",
                assetPrefix = "可选，限定相对目录", assetTemplate = "可选，相对路径，须含 {id}",
                windowLines = 5, windowLinesRange = new[] { 0, MaxWindowLines }, stopAtPreviousDialogue = true
            }
        },
        examples = new Dictionary<string, object>
        {
            ["mappings"] = new { strategy = "mappings", entries = new[] { new { lineId = "line-1", voiceAssetId = "voice/a01.wav" } } },
            ["script-regex"] = new { strategy = "script-regex", pattern = @"snd\(""(?<id>[A-Za-z0-9_]+)""\)",
                assetPrefix = "voice/", assetTemplate = "voice/{id}.wav", windowLines = 5 }
        }
    };

    private sealed record AudioCall(string ScriptPath, int ScriptLine, string Kind);
    private sealed class VoiceInspection(int sampleLimit)
    {
        public int ScriptCandidates { get; set; }
        public int ReadScripts { get; set; }
        public int ScannedScripts => StemsSearched > 0 ? ReadScripts : 0;
        public int SkippedScripts => ScriptCandidates - ReadScripts;
        public Dictionary<string, int> SkippedByReason { get; } = [];
        public long BytesRead { get; set; }
        public int MaxBytesPerScript => MaxScriptBytes;
        public int ReadBudgetBytes => MaxScriptReadBytes;
        public int StemsSearched { get; set; }
        public bool StemLimitReached { get; set; }
        public int MaxStems => MaxProbeStems;
        // "scan" denotes the literal audio-name search. KAG tag inspection can run without an audio bank.
        public string ScanState => ScannedScripts == 0 ? "not-scanned" :
            SkippedScripts > 0 || StemLimitReached ? "partial" : "scanned";
        public string AudioCallScanState => ReadScripts == 0 ? "not-scanned" :
            SkippedScripts > 0 || SkippedLongLines > 0 ? "partial" : "scanned";
        public int SkippedLongLines { get; set; }
        public int AudioAssets { get; private set; }
        public int EligibleAudio { get; private set; }
        public int RoleVoiceAssets { get; private set; }
        public int ExistingBodyLinks { get; private set; }
        public int MissingReferences { get; private set; }
        public int AmbiguousReferences { get; private set; }
        public int DynamicReferences { get; private set; }
        public int StaticVoiceCalls { get; private set; }
        public int DynamicAudioCalls { get; private set; }
        public int ConditionalAudioCalls { get; private set; }
        public int EffectCalls { get; private set; }
        public int UnclassifiedAudioCalls { get; private set; }
        public List<AudioCall> CallSamples { get; } = [];
        public bool CallSamplesTruncated => StaticVoiceCalls + DynamicAudioCalls + ConditionalAudioCalls +
            EffectCalls + UnclassifiedAudioCalls > CallSamples.Count;
        public List<string> Reasons { get; } = [];
        public List<string> NextActions { get; } = [];

        internal void Skip(string reason) => SkippedByReason[reason] = SkippedByReason.GetValueOrDefault(reason) + 1;

        internal void Observe(string scriptId, int line, string kind)
        {
            switch (kind)
            {
                case "dynamic": DynamicAudioCalls++; break;
                case "conditional": ConditionalAudioCalls++; break;
                case "static-voice": StaticVoiceCalls++; break;
                case "effect": EffectCalls++; break;
                default: UnclassifiedAudioCalls++; break;
            }
            if (CallSamples.Count < sampleLimit) CallSamples.Add(new(ResponseText(scriptId), line, kind));
        }

        internal void Complete(Track[] tracks, DialogueLine[] story, DialogueLineCounts counts, int literalHits)
        {
            AudioAssets = tracks.Length;
            EligibleAudio = tracks.Count(t => AudioPriority(t.Category) < 2);
            RoleVoiceAssets = tracks.Count(t => AudioPriority(t.Category) == 0);
            ExistingBodyLinks = counts.BodyVoiceLinks;
            MissingReferences = story.Count(row => row.VoiceStatus == "missing-reference");
            AmbiguousReferences = story.Count(row => row.VoiceStatus == "ambiguous-reference");
            DynamicReferences = story.Count(row => row.VoiceStatus == "dynamic-reference");
            if (counts.BodyLines == 0) Note("no-body", "项目未见正文。请先用 diagnose 检查脚本和正文来源。");
            else if (ExistingBodyLinks == counts.BodyLines) Note("already-linked", "正文均已关联音轨，仍需另行验证播放。");
            if (AudioAssets == 0) Note("no-audio", "项目没有可用音轨。先检查音频包和提取结果。");
            else if (EligibleAudio == 0) Note("no-eligible-voice", "只有音乐或音效，未用其猜配角色语音。");
            else if (StemsSearched == 0) Note("no-searchable-stem", "音轨名不适合静态反查。核对音轨 ID 后可用 mappings 试配。");
            if (ScriptCandidates == 0) Note("no-script-candidates", "项目未见候选脚本。请先核对剧本导出和入库。");
            if (SkippedScripts > 0) Note("scripts-skipped", "有脚本未读取。请按 skippedByReason 复核原件、格式或读取预算。");
            if (StemLimitReached || SkippedLongLines > 0) Note("limited-scope", "音轨名抽查或脚本行超限，未命中不能证明没有调用。");
            if (DynamicAudioCalls > 0 || DynamicReferences > 0)
                Note("dynamic-audio-call", "发现动态音频引用。核对脚本位置和静态映射表，不执行表达式或按顺序猜配。");
            if (ConditionalAudioCalls > 0) Note("conditional-audio-call", "发现条件音频调用，须核对触发条件与音轨用途。");
            if (MissingReferences > 0) Note("missing-reference", "有引用缺少音轨。请复核音频包和文件名。");
            if (AmbiguousReferences > 0) Note("ambiguous-reference", "同名音轨有歧义。先核对来源与目录，再用唯一 ID 试配。");
            if (ScannedScripts > 0 && literalHits == 0 && counts.BodyLines > ExistingBodyLinks)
                Note("no-literal-hit", "抽查范围内未找到对应的音轨名。检查调用方式及脚本行号。");
            if (literalHits > 0 && counts.BodyLines > ExistingBodyLinks)
                NextActions.Add("核对调用与邻近正文，再用 --mode match --rule <文件> 只读试配。");
        }

        private void Note(string reason, string action)
        {
            Reasons.Add(reason);
            NextActions.Add(action);
        }
    }
}

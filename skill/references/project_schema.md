# 蓝匣项目文件与字段

蓝匣原生项目的根目录含 `bluebox.project.json`，当前项目 `schemaVersion` 为 `1`。JSON 属性使用 camelCase。JSONL 每行一个对象。读取旧项目时，预期部分字段缺失或为空。读取项目文件时，保留其来源路径、校验值和输出路径之间的关系。

| 路径 | 内容 |
| --- | --- |
| `bluebox.project.json` | 项目清单、输入根目录、封包覆盖和项目处理状态 |
| `assets.jsonl` | 提取、还原和归档的资产索引 |
| `资源/`、`散装剧本/`、`散装视频/` | 项目保存的原始或解包资源 |
| `PNG/`、`合成立绘/` | 解析和合成模块生成的图像 |
| `文本/台词与原语音.jsonl` | 可读脚本提供的结构化文案与声音证据 |
| `分类索引.json` | 按浏览分类分组的衍生索引 |
| `诊断/` | 试读、提取、文案解析和关联核验报告 |
| `organize-rules.json` | 可选项目级整理规则 |
| `诊断/外部共解入库.json` | 外部来源、入库文件指纹和待核事项 |
| `诊断/回滚快照/<snapshotId>/` | 补丁前的项目索引、校验过的新增文件清单和溯源 |
| `整理结果/资源清单.jsonl` | 每条整理结果与其来源、输出或失败信息的映射 |
| `整理结果/文案/文案与配音.jsonl` | 按整理后顺序列出正文台词和相对整理目录的语音路径 |
| `整理结果/整理报告.json` | 整理的计数、分类和待核问题 |

项目清单用 `projectId` 标识项目，`appVersion` 记录蓝匣版本，`title`、`engine`、`sourceRoot` 记录来源。用 `status`、`completionStages`、`organizerRevision` 和 `imported` 核对进度和项目类型。旧导出目录可能作为只读导入项目打开。

`packageCoverage` 记录每个封包的 `source`、`format`、`directoryReadable`、目录及载荷计数、校验状态、必要时的 `xp3Protection` 摘要。目录可读、抽样核验及实际导出是不同阶段。条目缺口优先看 `diagnose` 和 `诊断/提取模块报告.json`。历史 `studentReview` 是旧清单可能含有的兼容字段，当前推理模式见 `capabilities`。

1.1.3 的 `extract` 和 `diagnose` 返回 `data.coverageSummary`，`scan` 按 `data.entrances[].coverageSummary` 分入口给出。历史 `packages.mainPackages` 统计所有非临时封包行，其中可能含用途未判定的来源。判断主体缺口请看新汇总。

| 字段 | 读取口径 |
| --- | --- |
| `primary`、`unknown`、`auxiliary`、`temporary` | 分别为主体、用途待核、已确认辅助和临时来源数。明细看 `packages.coverage[].sourceRole` 及 `auxiliarySources` |
| `primaryGaps`、`unreadablePrimary`、`recognizedArchives`、`zeroExports` | 主体中有缺口、目录不可读、目录可读及触发零导出诊断的来源数。这几项有交叉 |
| `attempted`、`directoryEntries`、`exported`、`exportedContent` | 区分扫描与实际尝试，分别核对目录、总导出、内容导出。启动项可能计入总导出 |
| `unexported`、`rejectedEntries`、`existingNotVerified` | 未导出、已拒绝、已有但本次未复核。拒绝数可能包含在未导出内，不能相加推算总缺口 |
| `diagnosticCode` | `zero-export` 说明有目录项但本次试提取未产出，结合 `warning` 核对原因。`protected-members-unverified` 表示仍有成员未通过配置验证 |
| `fileSize`、`headerHex`、`isPe`、`looksLikeText` | 本机静态线索。缺值表示未知，保留明确的 0 和 false。PE 文件也可能内嵌主体封包 |

XP3 的 `xp3Protection.status`、`voteSamples`、`matchingSamples` 表示配置及抽样情况。未验证分布和样本见 `unverifiedByExtension` 与 `unverifiedSample`，样本最多 20 项。校验未通过时需核对文件完整性与发行版配置。缺少样本时保留未知，不能据此推断所有成员损坏。问题反馈只引用准备步骤返回的事实编号，原始路径、文件头和成员名留在本机。

`coExtraction` 保存暂存来源、外部代理与工具信息以及补丁历史。每次补丁记录快照 ID、操作数量和快照清单 SHA-256。原件和已导出的补丁新增文件各自保有索引与指纹，可在 `patch` 返回中取得 `snapshotId`。回滚恢复快照中的原生项目字段和索引，核验并清理指纹仍一致的新增文件。回滚前的索引保存在 `preservedMetadata` 指向的诊断目录。

## 资产索引

- `id` 是项目内的资产标识。用 `package`、`archiveIndex`、`archiveLayout`、`archiveMember`、`originalName` 和 `offset` 回溯封包或散装来源。部分来源只具有其中一组证据。
- `name`、`kind` 和 `category` 记录资产/提取分类。实际浏览类别和分组可从分类索引或整理清单读取。
- `rawPath` 和 `previewPath` 是项目索引保存的资源路径。使用前按项目根目录验证范围。原生索引可以存储绝对路径。`videoMp4` 为相对于项目根目录的转换结果路径。
- `storedSize`、`decodedSize`、`sha256`、`previewByteLength` 与 `previewSha256` 可核对来源和派生文件。 `width`、`height`、`imageVariant`、`hgFrames` 和 `dependencyAssetId` 说明图像、帧或差分依赖。 `state` 和 `error` 保留当前状态与错误信息。
- `meta`、`metaScriptDrops` 和 `dynamicPortraits` 随有证据的资产出现。动态立绘成员记录 `modelId`、`group`、`role`、`relativePath` 和 `evidence`，主记录可附带 `summary` 及预览结果。
- 外部入库用 `externalMediaFormat` 记录魔数或结构验证结果，用 `externalClassification` 记录外部分类与证据。补丁新增文件进入 `资源/ai_patch/<patchId>/`，生成的模型或图片预览位于 `PNG/ai_patch/<patchId>/`。原资产的 `category` 保留。

## 台词索引

- `id`、`sourceScript`、`sourceLine`、`scriptOffset` 和 `sourceScope` 用于定位源脚本。 `original`、`originalLanguage`、`kind` 和 `scriptVariants` 说明文本类型与版本。
- `speaker`、`speakerBindingStatus`、`speakerEvidence` 和 `declaredSpeaker` 表明说话人证据。用绑定状态区分明确旁白、已确认说话人和待核标签。
- `voicePaths` 为已关联的项目音轨。 `voiceStatus`、`voiceCall`、`voiceEvidence`、`indexedVoiceEntries` 和候选 ID 记录绑定、未导出或待核原因。整理后的配音路径可在 `文案与配音.jsonl` 的 `voice` 和 `candidate` 查看。
- `translation`、`patchOnly`、`patchReadings`、`patchSuggestion` 和 `psbReference` 记录译文、对齐及来源，使用前核查记录内的证据。
- 外部行用 `externalSource` 记录已验证脚本的 ID 和 SHA-256，用 `externalSpeaker` 保存外部说话人证据。`externalVoiceAssetId` 和 `externalVoiceSha256` 共同约束实际试听路径。缺失、无法验证或越界的音轨留为 `missing-reference`，无悬空路径。

## 入库与补全清单

两类清单为 UTF-8 JSON 对象，`schemaVersion` 为 `1`。入库路径来自暂存目录，补丁路径来自补丁清单所在目录。`provenance` 可填 `agent`、`tool`、`note`、`timestampUtc`。台词 `sourceLine` 从 1 开始，`original` 应出现在被验证的可读脚本对应行。编译脚本可以作为原件保留。只有在可读见证包含台词时才入库该条新文案。

入库清单的 `dialogue` 可为记录数组或暂存目录内的 JSONL 路径。示例见 [实战流程](../examples/workflows.md)。补丁的 `addAssets` 使用含 `path` 的对象数组。`assetOverrides` 支持 `assetId`、`browseCategory`、`browseGroup`、`categoryEvidence`，`dialoguePatches` 支持 `id`、`speaker`、`translation`、`voiceAssetId`、`evidence`。`addDialogue` 使用入库的台词字段并可带 `id` 和 `provenance`。`rulesFile` 指向本补丁目录内的规则文件。

### 台词类型与语音引用

| 对象 | 合法写法 | 容易写错的地方 |
|---|---|---|
| `scriptWitnesses[].rules[].kind` | 消息 `message`、选项 `choice`、独立调用 `voice-call` | 这里描述源剧本语法，不能直接复制为普通台词 |
| `scriptMaps[].entries[].kind` | 可以用 `message`、`choice` 等，详见下文编译脚本映射 | 只在区段对应的规则下还原，不能批量改成对白 |
| `dialogue[].kind` 和 `addDialogue[].kind` | `dialogue`、`narration`、`choice`、`script-text`、`system-text`、`test-text`、`credits-text`、`technical-text` | 普通正文禁用 `message`。明确写出类型，省略时按说话人推断对白或旁白，选项必须显式标出 |
| 新增台词 `addDialogue` | `voiceRelativePath` 指向唯一的音轨相对名 | 旧项目里已有音轨也用这个字段 |
| 修改台词 `dialoguePatches` | `id` 指定已登记台词，`voiceAssetId` 指定音轨 ID | 不要把它用作新增台词字段 |

一条有说话人的源消息在规则中用 `message`。提交普通台词时按说话人转为 `dialogue`，无说话人则写 `narration`。请对照原文、行号、选项顺序和音轨，勿从文件名推测说话人。`probe --mode manifest` 返回的 `data.dialogueReview.accepted` 只代表台词字段检查，最终核验看 `data.scriptAcceptance`。清单或引用的台词文件被改动后应更新预检编号。

### 外部剧本见证

导入的台词字段为 `sourceScript`、`sourceLine`、`original`，另可填 `rawOriginal`、`kind`、`speaker`、`translation`、`voiceRelativePath` 和 `evidence`。项目索引中的语言、指纹等字段由蓝匣生成。交互选项用 `kind: "choice"`，同一源行按选项显示顺序提交。若脚本以字面量 `\n` 表示换行，填 `rawOriginal` 保存源字段，`original` 保存解开换行后的显示文本。蓝匣从登记的脚本字节校验源行，两种文本仅允许这一种显式换行转换。

入库清单和补丁清单均可声明 `scriptWitnesses`。每项指定登记后的 `sourceScript` 资产 ID 及 `rules`。先独立清点原始剧本指令，写出可覆盖消息、选项与独立语音调用的规则，再与提交的台词清单交叉核验。示例使用一个虚构的制表符脚本。

```json
{
  "scriptWitnesses": [{
    "sourceScript": "story/chapter.txt",
    "rules": [
      {"kind":"message","linePattern":"^LINE\\t(?<speaker>[^\\t]*)\\t(?<voice>[^\\t]*)\\t(?<text>.+)$","escapedNewlines":true},
      {"kind":"choice","linePattern":"^MENU\\t","entriesPattern":"<(?<text>[^>]+)>"},
      {"kind":"voice-call","linePattern":"^PLAY\\t"}
    ]
  }]
}
```

`linePattern` 选择源行。给出 `entriesPattern` 时，在该行按顺序捕获多项。消息与选项都需要名为 `text` 的组。消息可额外捕获 `speaker`（空字段表示旁白）和 `voice`（与项目音轨路径/资产 ID 对照）。如果该字段相对于音轨目录，规则可声明 `voiceRoot` 作为项目内的相对前缀。`escapedNewlines` 决定显示文本的预期换行。规则使用 .NET 非回溯正则。最多 512 份脚本，每份至多 16 条规则。补丁里的 `scriptWitnesses` 按 `sourceScript` 合并，同源替换，未列出的沿用旧声明，可通过快照回滚。

`ingest`、`patch`、`diagnose` 的 `scriptAcceptance` 区分消息、选项、显式语音引用、已核对绑定和独立语音调用。后者只统计发现的调用。缺条目、错误的选项顺序、换行、说话人或音轨，以及不可重读的源脚本，会给出缺口计数和至多 32 处定位。诊断会从项目中的脚本重新验指纹。无规则的项目报告 `unrecorded`。通过为 `matched-declared-rules`，适用范围是列出的规则和脚本；未列入的脚本资产数量另列。验收编译脚本时，另需给出其与可读见证的来源关联。

整理报告和衍生索引由工作流生成。对整理结果的编辑由校验值约束，重跑整理时可能保留旧文件并在报告中标记。复查缺口时优先使用 `diagnose`，需要具体行或资产来源时再查相应索引。

### 编译脚本映射

混合入库时，先从 `capabilities --summary` 确认 `data.intake.mixedWitnessReview`。

- 普通文本继续使用 `dialogue` 和 `scriptWitnesses`。编译原件使用 `scriptMaps`，每组的 `witnessScript` 只能用于这一组映射。缺少某类数据时省略对应字段，避免空数组。
- `probe --mode manifest` 核对映射记录、哈希、原区段和见证。混合清单里普通来源缺少规则会产生 `missing-ordinary-witness`。字段统计 `accepted` 与混合清单能否继续分别判断。重新预检后使用新的 `reviewId`，写入时仍复查实际文件。
- `scriptAcceptance.ordinaryState` 仅指普通剧本，`mappedWitnessScripts` 是本次核对成功的编译见证文件数。`binaryMappings.byteDecoded` 还可能包含姓名标签，不能全部算作正文。`state=needs-review` 可以同时伴随 `ordinaryState=matched-declared-rules` 和 `binaryMappings.state=mapped`。角色、分支和整作覆盖仍应独立核实。
- `diagnose` 的 `speakerCandidates.items` 只列同组、相邻且通过区段复核的未署名候选。相邻姓名和正文在原件的间距上限为 256 字节。以 `sourceScript`、`witnessScript`、`labelLine`、`messageLine`、`labelOffset` 和 `messageOffset` 回查。置信等级只供复查排序，严禁直接写成角色或语音绑定。摘要最多 5 条，完整诊断用 `--sample-limit 100 --detail-skip <nextDetailSkip>`，MCP 对应 `sampleLimit` 和 `detailSkip`。

`scriptRecovery` 记录有限抽查结果。`candidates`、`unresolved`、`conflicts`、`mappedFiles`、`unmappedFiles` 和 `staticFragments` 分别核对候选、未解决、冲突、已映射文件、未映射文件和已按字节读回的消息及选项片段。查看 `inspected`、`sampledBytes`、`truncated` 和 `groups[].samples` 确认样本范围。未取样、无共同标记或归档完成均不能证明没有文字。

新项目把 `scriptMaps` 写进暂存根目录的 `ingest-manifest.json`。以下为字段模板，替换路径、哈希、文本及实际字节范围。原件需保留展开后的完整二进制，见证另存为受支持的可读纯文本，逐行对应记录。两者都应作为资产登记。

```json
{
  "schemaVersion": 1,
  "scriptMaps": [{
    "sourceScript": "original/part.bin",
    "sourceSha256": "<展开原件的 SHA-256>",
    "witnessScript": "text/part.txt",
    "witnessSha256": "<见证文件的 SHA-256>",
    "parserSha256": "<解析程序的 SHA-256>",
    "offsetBasis": "expanded",
    "encoding": "utf-8",
    "entries": [{
      "sourceLine": 1, "kind": "message", "text": "Hello",
      "spans": [{"offset": 32, "length": 5, "sha256": "<这 5 字节的 SHA-256>"}]
    }]
  }]
}
```

- 用暂存目录内的相对路径。每组见证独立，不能和原件同名、同内容，也不能兼作 `dialogue`、`addDialogue` 的来源。清单、报告、引用列表、帧描述和忽略项不能冒充编译原件或见证。
- `sourceLine` 从 1 起连续递增，`text` 须逐行完全一致，不得有空行、控制字符或多余行。`spans` 的偏移从展开原件第 0 字节算起，长度为正，按来源顺序给出。同一原件跨记录、跨批次都不能重叠、倒序或重放。同文异址分开保留。封包存储区段另填 `sourceOffset`、`sourceLength`，勿混入展开偏移。
- `spans[].swap16` 是可选布尔值，默认 `false`。仅在已证实该段每个 16 位单元的字节次序相反时填 `true`。先核对**原始区段**的 SHA-256，再交换每对字节，拼接后按声明编码读取。开启时拒绝奇数长度区段和 `encoding: "external"`。
- `kind` 可为 `message`、`choice`、`menu`、`system`、`page`、`variable` 或 `unsupported`。后三类保留记录但不生成文案。菜单、系统文字单列。对可显示记录，`utf-8`、`utf-16le` 或 `cp932` 按顺序拼接各段后严格解码并与原文比对。自定义字形转换用 `external`，只能核对区段和见证，消息及选项保留为技术文字。
- 已有项目的 `patch-manifest.json` 提交新增 `scriptMaps`。已登记的原件使用资产 ID，新文件通过 `addAssets` 加入并用其相对路径引用。只提交新增部分。映射保存于 `coExtraction.scriptMaps`，索引中的 `sourceScope` 对应原件，`scriptOffset` 为首段偏移，`sourceScript` 和 `sourceLine` 指向见证及行号。
- 预检看 `data.review`，重开后查 `scriptAcceptance.binaryMappings`。`byteDecoded` 表示区段可按声明编码读回，`externalOnly` 表示依赖外部转换，`otherRecords` 包含控制记录。`mapped` 只证明映射核对通过，`conflict` 须回查原件和见证。解码语义、剧情完整性及语音关联仍需独立核实。

### 来源覆盖与项目资产

`scan` 的 `entrances[].sourceInventory` 是扫描时的目录观察。导出后用 `extract`、`ingest`、`patch` 或 `diagnose` 返回的 `sourceCoverage` 查看逐包清单。每个 `packages[]` 按实际记录的相对源路径展示原生观察和外部来源；同名源包的不同指纹分开列出。`native.coveredExports` 是原生覆盖表的导出条目数，`native.projectAssets` 是该原生项目的全部登记资产数，`native.outsideSources` 列出覆盖表以外的来源。`projectAssets` 则是当前项目资产总数。外部条目单列成员、派生副本、媒体核验数和清单自报的工具名。

与原生提取基线相连时，可在入库清单设置 `nativeBaselineProject` 为本轮同一原始游戏目录的原生项目绝对路径，并通过 `--source-root` 绑定游戏目录。蓝匣保存的是基线覆盖快照，之后打开结果不依赖基线目录。盲测基线须位于本轮 work 或 project 子目录内，且实际执行入口及核心指纹均匹配当前包。原生项目和外部导入项目应使用单独输出目录。

在入库清单 `assetHints` 的单个提示或补丁 `addAssets` 条目中，`sourcePackage` 和 `sourceKind` 成对填写。例如 `{"sourcePackage":"data/resources.bin","sourceKind":"member"}` 指明本条是源包中的一个成员。规范化副本、转码视频和可读文本副本使用 `derived`。工具名称写入 `provenance.tool`。蓝匣核对源文件存在、计算 SHA-256，随资产保存来源声明；包头、目录与成员内容的解析验真仍由读取方提供。分类用的 `package` 单独保留，仅有分类标签的资产计入 `unmappedExternalAssets`。既有项目缺少逐包记录时，诊断显示“未记录”。

### 外部产物预检

把以下示例按实际路径改写为暂存根目录的 `ingest-manifest.json`。先执行 `probe <暂存目录> --mode manifest`，再用同一游戏目录执行 `ingest <暂存目录> --source-root <游戏目录> --output <新项目>`。只有同源原生基线存在时才填 `nativeBaselineProject`。若只有零产物的诊断项目且没有逐包清单，将保留原生尝试和程序指纹，`native.diagnosticOnly` 为真，整作覆盖未知。预检仅核对声明，入库才检查源文件、区段边界与基线。

```json
{
  "schemaVersion": 1,
  "sourceRoot": "D:/sample/game",
  "nativeBaselineProject": "D:/work/baseline",
  "provenance": {"tool":"sample extractor","note":"仅核实来源和区段，目录成员待核"},
  "assetHints": {
    "media/001.ogg":{"sourcePackage":"data.bin","sourceKind":"derived","sourceOffset":4096,"sourceLength":1200,"byteExact":true},
    "image/001.png":{"sourcePackage":"data.bin","sourceKind":"derived","byteExact":false,
      "imageEvidence":{"dimensionsSource":"inferred","stride":2400,"channels":"BGR","alphaSource":"unknown","planeRole":"color","composition":"unknown"}}
  }
}
```

`sourceOffset` 从源文件开头按字节计算，和正整数 `sourceLength` 成对填写。区段不明时同时省略两项，仅知区段时使用 `derived`。将工具生成的报告保存在 evidence，或用清单的 `ignore` 明确排除。预检区分原始未映射数量、候选数量和排除的报告，同名游戏 JSON 仍需核实。每次调用保存独立编号的证据，避免覆盖旧结果。

`sourceCoverage.quality` 分列本批媒体数、不同内容数、音频、图像、已声明区段和派生项。文件能打开仅说明本批可读。颜色与透明度需要可信参照，完整 CG 需要图层和合成证据，剧本需可读台词，语音需对应关系。没有可信总数时整作覆盖未知。AI 配方须另做独立复现。

### 外部证据与提案预检

以上数值仅举例。入库清单的 assetHints 和补丁的 addAssets 可填写以下证据，未掌握的值省略。

- 原样复制且已知源区段时填写 `byteExact=true`。入库和提案审核会按源文件绝对偏移、长度核对内容。转码时填 false，区段未知时省略。匹配只能证明对应区段字节一致。
- 图像证据 `imageEvidence` 可填宽高依据 `dimensionsSource`（header、metadata、inferred、unknown）、一对正整数 width 与 height、正整数行步长 stride、通道 channels、调色板 palette、透明度来源 alphaSource、平面角色 planeRole（color、alpha、mask、composite、unknown）、关联文件 relatedAsset 和合成状态 composition（complete、partial、unknown）。行相关性或字节数推测标为 inferred。平面及合成状态仍需独立审核。
- 如有独立原始 PNG 参照，成对填写同一图像证据下的 referencePath 和 referenceSource。前者为原游戏目录内相对路径，后者说明参考图由谁以何种方式独立取得。不可使用同一派生链、当前暂存目录、源包自身或其它受限构建的输出自证。蓝匣核对可访问范围和像素，不替用户认证来源独立性。无可信参照时省略两项。
- `imageEvidence.alphaSource` 可标明 `header-color-key`、`separate-alpha-plane` 或 `opaque`。已知色键时填 `colorKey`，形如 `#22AAFF`。多帧同时填写同一原件的 `frameGroup`、从 1 起的 `frameIndex` 和声明总帧数 `frameCount`。组名在同一来源内须唯一。重复帧号或总帧数冲突的组须复查。
- `sourceCoverage.quality.review.mediaEvidence` 有证据才出现。分列 `frameGroups`、`declaredFrames`、`exportedFrames`、`comparedFrames`、`uncomparedFrames`、`missingFrames`、`conflictingGroups`。无冲突组才参与声明总帧数和缺帧统计。`alphaOnly`、`colorOnly`、`colorAndAlpha`、`sizeMismatch` 区分差异。用 `externalReview.pixelComparison` 回查像素计数及首个透明度差异，像素坐标从 0 起。
- 文本可选 `textRole` 为 script、reference-list、frame-description 或 unknown。引用清单、帧描述单列，不能作为剧情台词来源。角色声明不能证明脚本已恢复。
- `sourceCoverage.quality.schemaVersion=2` 时，包级 mediaVerified 与总表 mediaFiles 只计通过格式检查的图像、音频和视频。textFiles 单列。sourceRanges 计声明区段，rangeVerified 和 rangeConflicted 按实际比对结果计。图像总数 images 分为 pixelsMatched、pixelsConflicted 和 review.pixelsUnchecked。review.conflicts 按文件去重。确认原始成员数未知时 confirmedMembers 为空。dialogueLines、voiceLinks 与 verifiedVoiceBindings 分别记录项目台词、链接及经剧本见证的绑定，最后一项未核时为空。
- 只读预检 `local-engine preflight --recipe-kind ai-recipe` 返回对应模板。追加 `--proposal <提案文件>` 校验正式草稿的结构、字段和证据编号格式。MCP 对应 `bluebox_local_engine_preflight`，传 executionKind 及可选 proposal 对象。检查 issues、valid、dryRunSupported 与 next，退出 2 表示仍需修订。ai-recipe 需要人工独立复现，只有 reader-route 和 declarative-archive 可机械试跑。预检不写入审核池，也不会执行提案。
- 正式 propose 才会核对项目与样本并进入本机待审。verification.validRate 表示本批产物基础检查通过率。对照不符时保留草稿，确认前修订或使用 evidenceAssetIds 缩小范围。历史签章不回填新口径。官方已命中识别器的异常或软件故障走问题反馈，盲测未命中仅代表本轮可见范围。

## 逐包缺口与重复提取

- 提取和诊断的 extractionGaps 按来源列出 role、readerKey、stage、state、reasons、details 和 nextAction。摘要截断时读完整 diagnose。未尝试阶段的数量可为空。同一成员的拒绝、未导出和派生结果有交集，分别列示。
- mediaReview.report 为项目内相对路径，指向诊断目录中的独立媒体记录。以 recorded、count、truncated 判断是否收全。observedAdler32 测量过滤前展开区段，标记 pixels 仅表示能解像素，header-only 仅为头部识别。失败项不能算作成功。反馈时不要上传本地明细、路径、正文或媒体。
- dialogue.bodyLines、choiceLines、otherTextLines、patchOnlyLines、unclassifiedLines 和 bodyVoiceLinks 分别核对。零正文查看 dialogueUnavailableReason 和 dialogueEvidence.nextAction。语音检查读取 voiceDiagnostics，动态调用或候选不算已绑定。
- CLI 只选 --skip-existing、--resume、--retry-failed 中的一种。核对 execution、outcome、registrationStatus 与实际执行阶段，跳过提取后仍可能补登记。项目根下的 .bluebox-resume.json 由本机维护，禁止手填或复制到另一项目。没有可复核记录的旧项目先独立保留。遇到内容变化、no-retryable 或 needs-resume 时保留原件和报告，禁止删掉记录后强行覆盖。

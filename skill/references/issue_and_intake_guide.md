# 外部入库、问题反馈及工具投稿详规

先查询 `workspace`，确认用户目标及写入授权。主入口 [SKILL.md](../SKILL.md) 的字段红线、登记和安全限制优先适用。

## 先看入库与补丁的字段约定

**混合剧本一起核对。** 同一项目有普通对白和编译映射时，保留普通来源的 `scriptWitnesses`，为 `scriptMaps` 单独生成见证。两边不可共用同一份见证文本。没有映射时省略 `scriptMaps`。先读 `data.dialogueReview.canProceed` 和 `data.binaryMappings`，再看入库的 `data.scriptAcceptance.ordinaryState`、`mappedWitnessScripts` 与 `binaryMappings`。遇到冲突保留原清单并报告阻断，不要删除规则或拆成两个项目凑通过。

**人物候选须另行验证。** 正式诊断的 `data.speakerCandidates` 提供姓名、见证行和展开偏移。按 `nextDetailSkip` 配合 `--detail-skip` 翻页。相邻标签不足以确认人物或配音，不得据此直接批量绑定。

生成或修改入库清单的外部脚本需要成对登记 `--script-file` 和 `--manifest-file`。在预检与入库回执中查看顶层 `receiptChain.state`。保留所有版本与失败记录，不能据摘要相符声称已验证脚本执行。

跨版本协作先查 `capabilities --summary`，或在 MCP 调用 `bluebox_capabilities` 并传 `summary: true`。核对实际程序的 `data.intake.schemaVersion` 为 1。这里的版本描述共解校验能力，与入库清单和返回信封各自的版本分开。

- `data.intake.dialogueReview` 表示预检提供台词字段结果。`data.intake.strict`、`data.intake.reviewId`、`data.intake.summary` 和 `data.intake.patchPreflight` 分别对应严格入库、预检绑定、短摘要和只读补丁检查。`ruleVersion` 标识台词规则版本。
- `data.diagnostics.quick` 和 `data.diagnostics.timings` 表示支持快览和分段计时。`quickRechecksFiles=false` 时，快览没有重新核对文件。
- 仅对明确支持的选项传参。字段缺失或版本不符时先看当前包说明，向用户报告能力缺口。不可把旧版零警告当成台词全检，也不要静默改用宽松入库。

查卡时看 `data.executionGuide`。生成台词前请先核对当前对象。普通 `dialogue` 和补丁 `addDialogue` 中，对白写 `kind: "dialogue"`，旁白写 `kind: "narration"`，选择项写 `kind: "choice"`。`message` 可以用于剧本见证规则和二进制映射，不能用作普通台词类型。新增台词引用项目已有或本次新增的音轨都用 `voiceRelativePath`。修改已有台词才用 `dialoguePatches[].voiceAssetId`。[三套字段对照](project_schema.md#台词类型与语音引用) · [预检和写入示例](../examples/workflows.md#入库补全与回滚)。

1. **小样和正式清单分开检查。** 从实有内容中各取一条对白、旁白、选项和带语音对白，先验证小样。不要为凑数虚构条目。对正式暂存目录执行 `probe <目录> --mode manifest`，读取 `data.dialogueReview` 的 `total`、`accepted`、`rejected`、`issues`、`canProceed` 和 `reviewId`。拒收、应有正文却只有选项、必要统计缺失或与源脚本不符时先定位修正，再预检。`accepted` 仅表示字段检查通过。`scriptRecovery.truncated` 是另一路原件抽查范围。
2. **严格新建，已有项目按增量修补。** 使用 `ingest <目录> --output <新项目> --strict --summary --review-id <本次预检编号>`，同时按任务填写 `--source-root` 和 `--register`。已有项目先执行 `patch <项目> --patch <补丁清单> --preflight`，核对 `data.canProceed`，再去掉 `--preflight` 正式写入并保存 `data.snapshotId`。补丁清单按 UTF-8 字节计算，上限 16 MiB。`local-engine preflight` 只检查提案。
3. **先看拒收与缺失。** 查顶层 `warningCount`、`issueSummary`、`partial` 和 `exitCode`。新建入库还要确认 `data.published`。若为假，按 `data.state` 和首个错误修正后复检，切勿对未创建的项目打补丁。项目写入后再看 `data.scriptAcceptance` 的 `messages`、`choices`、`missingEntries`、`explicitVoiceReferences` 和 `verifiedVoiceBindings`。`ok=true` 或 `lines>0` 都不足以证明正文完整。字段缺失时保留未知，不能推断为零。先按原因码和首个位置修复，不要只看前几条警告。

未获原生授权时，已有外部工具成果仍可独立走 `bluebox_probe`、`bluebox_ingest`、`bluebox_patch`、`bluebox_diagnose`、`bluebox_voice_align` 和回滚。严格 v1 不接受未知字段。外部入库至多 200,000 项（`asset-limit`），入库主清单和补丁主清单各 16 MiB（`ingest-size`、`patch-size`），外置台词 JSONL 至多 64 MiB（`dialogue-size`）。超限时按原件与证据边界拆分，禁止丢弃正文或跳过校验。

大项目用 `probe <项目> --mode script --select "*.scn"` 先筛选再分页。`scannedAssets` 为已扫描登记数，`matchedAssets` 为符合条件的原件数。`truncated` 也可能表示窗口采样不完整，只有 `nextDetailSkip` 非空时才用它和相同 `sourceId` 翻页。`mode=manifest` 仅传 `path` 和 `mode`，`sourceRoot` 仅用于 `ranges`。

外部入库与补全只读取暂存的原始字节和清单。蓝匣用文件结构及指纹核验媒体、用可读脚本见证文案、用项目内唯一且已核验的音轨建立关联。提供的文件名、分类和说明是待核提示。无法验证的媒体或音轨在 `warnings` 和项目诊断中体现。

`ingest` 和 `patch` 可绑定通过核验的 Ogg/Opus、Ogg/Vorbis、WAV 和 FLAC 音轨。FLAC 需通过 `STREAMINFO` 与完整解码采样数核验。Ogg/Opus 核验单个完整逻辑流的页结构、CRC、`OpusHead`、`OpusTags`、音频包和 SHA-256。入库清单的台词使用 `voiceRelativePath` 指向暂存音轨。新增台词用 `voiceRelativePath` 引用项目中已有或补丁新增的唯一相对音轨名。修改已有台词时才用 `voiceAssetId` 引用项目音轨 ID。试听和输出时重新核验关联的字节与指纹。

外部项目的视频按本地采样索引核验。分段容器、外部媒体引用及校验失败的文件保留原件和诊断。有效的编译态 PSB `.scn` 保留为剧本资产。提交外部台词清单时，提供能核对行号及原文的可读脚本。继续处理已入库或有活动补丁的项目时使用 `patch` 或 `organize`。需要原生提取时选择新项目目录。

### 遇到已归档却没有台词的项目

1. 先看 `scriptRecovery`、`scriptAcceptance` 和 `recommendedActions`。分别查原件、候选、实际试读、可回查片段和未核范围。归类完成、提案预检通过或已有一行文字，都不能证明剧情读全。
2. 分目标检索。没有专用解法时，查 `probe-script`，按提示用 `probe <项目或暂存目录> --mode script` 比较同组样本。先取信息多的一份和有差异的对照。单份只有控制记录就换样本。标记、可打印串、资源名、菜单和配置不计剧情。
3. 通用工具无法继续且已有可复查结构时，在授权范围内用本轮工作目录自写小程序，先读一个显示片段。记录原件哈希、偏移、字节范围、顺序及未识别指令。用未参与推断的样本复验，稳定后再扩大范围。检索为空仍可试读。缺原件、授权不足、证据冲突或预算耗尽时，报告部分结果及具体阻塞点，区分未试、试读失败和确无显示记录。
4. 有文字时保留二进制原件、可读见证和 `scriptMaps`。用 `probe <暂存目录> --mode script-map` 核对来源，再入库或追加补丁。重开诊断，按原件、图片、音频、静态文字、剧情验收和语音关联分项交付。详见[分组试读与回查](../examples/workflows.md#分组试读与回查)和[映射字段](project_schema.md#编译脚本映射)。

正文验收看 `dialogue.bodyLines`，另列 `choiceLines`、`otherTextLines`、`patchOnlyLines`、`unclassifiedLines`、说话人及 `bodyVoiceLinks`。正文为零时核对 `dialogueUnavailableReason` 和 `dialogueEvidence.nextAction`。仅选项、界面文字或补丁不可证明正文完成。查 `voice-align <项目> --mode inspect` 的 `voiceDiagnostics`，区分未扫描、预算、无音轨、动态或条件调用和歧义。动态音频只作线索，禁止执行表达式、按序猜配或据链接数承诺可播放。

补全脚本和台词时，优先保留完整解密脚本作为文案见证，保留语音调用以供反查。收到 `link-dialogue-voices` 时，先用 `voice-align <project-dir> --mode inspect` 核对调用和邻近台词。用 `voice-align --mode match` 试配，直接调用可用 `script-regex`，间接数字语音 ID 用 `mappings`。确认 `samples` 和 `issues` 后用 `--apply --register` 应用，保留 `snapshotId`。

检查译文覆盖时，读取 `data.dialogue.translatedLines` 和 `data.dialogue.translationLanguages`。前者统计带译文的条目，后者按规范语种分别计数。同一条目可计入多个语种，仍需核对原句的条目另见 `unalignedTranslations`。官方内嵌多语项目可在「翻译文本」切换语言，并在整理结果查看逐句对照。带外挂补丁的 Kirikiri 项目在「汉化版文本」查看对照和待核文本。界面译文归入「界面文案」。

桌面原文列表可使用辅助翻译。用户主动配置翻译接口并点击翻译时，蓝匣才会发出翻译请求。辅助译文另存到项目的 `文本/辅助翻译.jsonl`，供原文列表重开查看。

## 先判断目标来源，再选择提案

用 `scan` 或 `diagnose` 核对具体来源的识别结果、读取器、`packages.coverage` 和 `localEngineMatches`。项目级 `resolutionTier` 只提供线索。同一项目按目标封包分别判断，游戏名、扩展名相同或另一个包读取成功都不足以证明目标已命中。先排除空目录、参数错误、扫描受限、安装文件、存档和配置等辅助项。来源用途不明时先核实，避免重复提交。

| 核对结果 | 处理方式 |
|---|---|
| 官方识别器已命中该目标，但读取、校验、导出或结果报告异常 | 用「问题反馈」记录事实和复现条件。提取或诊断有逐包故障时，先核对预填的阶段、原因码、后缀、原件保留数及派生文件数。零导出且无具体原因时写明未知；有 XP3 校验记录时引用投票和匹配样本数。已支持格式在特定发行版失效、旧版可识别而新版漏识别时附同输入对照。 |
| 官方库未命中目标，确认是需要处理的陌生引擎或封包 | 优先走「本机引擎」。先查已确认的本机方案，已有方案需要更新时沿用原谱系。缺少方案时在授权范围内分析、试跑并验证产物，再提交本机方案。 |
| 软件本身误报成功、错误登记、界面异常或命令行为回退 | 用「问题反馈」反馈软件缺陷。即使输入碰巧来自陌生引擎，也把程序故障和新格式支持分开处理。 |
| 仅缺来源绑定、入库或补丁凭据 | 先按预检提示补齐真实凭据。满足条件仍被误拒时再报告软件故障。 |

## 问题反馈

官方识别器处理错误或通用软件故障选 `bug`。已支持的格式因版次不同表现异常可选 `compatibility`，说明核对过的版本与范围。新功能需求选 `feature`。单纯发现陌生格式时先走本机引擎。正常结果或同一问题没有新证据时停止重复上报，无需创建占位项目或伪造补丁。

1. 用 `issue-proposal prepare` 读取已保存的 CLI JSON 信封，或将 MCP 的 `structuredContent` 传给 `bluebox_issue_proposal_prepare`。支持 `scan`、`extract`、`diagnose`、`workspace`、`project register`、`local-engine propose`、`decode` 和 `voice-align`，包括只有错误的结果。导入数据标记为 `imported`，桌面本次观测为 `observed`。单文件解码先核对输入是否截断或格式不适用，原件完整且仍被拒绝时报告异常。缺失版本保留为未知，解析失败时重新取得原始信封。
2. 先看 `data.guidance`，确认应走问题反馈后复制 `data.template`，保留 `evidenceId`，参考 `data.writingGuide` 和下表填写 `data.required` 指定的字段。检查 `data.evidence.missing`。仅将填写完的模板作为草稿，填写说明和原始报告留在本机。
3. CLI 保存草稿对象为 UTF-8 JSON 后执行 `issue-proposal submit`。MCP 用 `bluebox_issue_proposal_submit` 传入 `draft`。检查 `proposalId`、`revision`、`status` 和 `reviewRequired`。相同内容重试返回原提案。修订待审稿须带当前 `revision`，同报告不同问题使用各自的类别和证据引用。冲突时先用 `issue-proposal show` 查看最新内容。通过蓝匣管理记录，禁止直接修改 `Data/issue-proposals`。
4. 告知用户 `pending-review` 仅表示已在本机保存。请用户在桌面「AI 共解 → 问题反馈」列表中审阅草稿，预览收件目标与最终正文。确认后直接进入问题反馈发件箱，由用户另行手动发送。修订后重新审核。普通 `telemetry flush` 跳过此类记录。服务不支持时可离线导出。只有 `delivered` 和有效 `issueNumber` 一起出现才确认收件，维护者随后决定是否采纳。

草稿 UTF-8 JSON 总量上限为 64 KiB。保留模板的 64 位小写十六进制 `evidenceId`。`evidenceRefs` 填 1 至 64 个本报告实际存在的事实编号（`E1` 至 `E64`）。新稿省略 `revision`；修改待审稿时填当前正整数修订号。只提交模板字段，文字按 UTF-16 计数，必填项须含非空白内容。所有九项正文字段的上限如下。

| 字段 | 最长字符数 |
| --- | ---: |
| `title` | 120 |
| `reproduction` | 2000 |
| `actual`、`expected`、`proposedChange` | 1200 |
| `impact`、可选的 `inference` / `missingEvidence` | 800 |
| `acceptance` | 1600 |

### 让维护者能按提案复现和验收

| 草稿字段 | 填写要点 |
|---|---|
| `category`、`title` | 一份提案聚焦一个问题。写清触发条件、出错环节和可观察的异常。 |
| `reproduction` | 写故障版本、平台、适用的发行版来源类别和补丁状态、最小输入特征、前置状态、脱敏命令与关键开关或界面步骤。标注最后正常版本和复现次数（已知时）。 |
| `actual`、`evidenceRefs` | 从 `data.evidence.facts` 引用相关编号，写退出码、错误码、界面提示要点和落盘、登记等副作用。区分 0、`null`、字段缺失与未验证。额外实测和用户自述分别注明来源，沿用各自的统计口径。 |
| `expected`、`impact` | 写正确行为及依据。同一输入用旧版本或其他工具对照时注明工具、版本、结果和验证程度。另列能正常工作的相近场景、受影响范围和受阻操作。 |
| `proposedChange`、`acceptance` | 写希望改变的行为。给出复测步骤、能判定通过或失败的数量或状态，并明确正常对照应保留的行为。 |
| `inference`、`missingEvidence` | 推断写依据。缺少的发行版信息、对照或验证另列为待核项，注明最小本地核查方法。没有实测时写“未验证”。 |

提取问题按主体、辅助、用途待核分组，记录格式、扩展名、大小、读取器、目录是否可读及是否尝试导出。分别列目录项、实际导出的内容、未导出、拒绝和诊断码。说明缺少哪类资源，按类型给出本机抽验方法、通过数、失败数及未验证范围。仅扫描、仅列出目录或仅导出启动文件时，主体可用性仍待验证。抽验结论只覆盖已检查的样本。

普通故障也要记录操作前后的状态。例如在隔离测试环境中用空目录运行 `extract 输入目录 --output 输出目录 --register --quiet`，逐项核对退出码、`ok`、资源数、项目清单是否生成和库记录是否新增。用含可识别入口的目录复测正常登记。仅当命令实际运行过时记录结果。


用“输入目录”“项目 A”“封包 1”等代称。若用户同意，可写公开作品名、渠道、版次、补丁版本和工具识别出的公开格式标识，便于区分同名变体。缺少授权时使用代称，写脱敏的类型、计数和验证结论。勿索取或附带游戏文件、原始字节、条目名、路径、用户名、联系方式、凭据、配置内容、私有地址、链接、原始日志或对话。

## 工具库的本机维护、私审投稿

工具搜索至少给一个查询或筛选项。仅限定来源或条数时改用 `bluebox_tool_list`。保存本机工具时，`id` 与 `tool.id` 相同，限 1 到 64 位小写字母、数字或短横线，首位不能是短横线，禁用设备名。`expectedRevision=0` 仅用于新建。更新、恢复和删除前重读当前修订，官方工具只读。遇同步冲突先保留本机源文件和备份，查看提示中的冲突副本，不能直接覆盖。

投稿由用户从「AI 共解 → 工具库」选中本机工具，点「预览投稿」审查说明和全部脚本，可直接取消。「确认加入发件箱」只保存当时的副本。到「工具投稿发件箱」点「发送选中投稿」才申请私审。缺少私审能力或回执不符时保留原稿供重试或「离线导出」。取消待发用「删除选中」。删除本机工具不撤回已确认的副本，已收件也不代表已收录。[完整操作示例](../examples/workflows.md#按需查工具与兼容性资料)

## 本机引擎提案的预检与反馈

`local-engine propose` 和 `bluebox_local_engine_propose` 通过 `warnings` 提示投稿格式问题，`data.submissionPreflight` 给出具体字段 `field`、规则 `rule` 及阶段 `stage`。例如，`magicHex` 触发 `signature-content` 时，说明公开指纹筛查拒绝了该内容。保持真实的本机识别依据，将这条提案留在本机待审；可单独在「问题反馈」中记录触发预警的字段和规则。说明文字有确实需要修正之处时，复用 `data.proposal.lineageId` 修订并交审。预检按当前草稿计算，接近 32 KiB 时给正式修订号和可选附言留出字节余量。正式投稿预览会重新校验。

反馈仅保留 `submissionPreflight.stage`、`.rule`、`.field` 的允许值。相对文件名、路径、凭据、配对码、脚本和原始消息留在本机。新能力未启用或配方未收到匹配事件编号的成功回执时，保留同一份批准内容，待服务可用后重试。禁止删减证据或另起重复投稿。

提案通过核验后，返回 `data.proposal` 和 `data.confirmationRequired: true`。新谱系省略 `lineageId`，蓝匣会分配 `LE-YYYYMMDD-XXXXXX`，末尾为六位大写十六进制字符。修订草稿时，在新的完整提案中复用相同 `lineageId`。验真通过后会替换旧草稿并返回新的提案 `id`。撤回时，将当前提案 `id` 传给 `local-engine withdraw <id>` 或 `bluebox_local_engine_withdraw`。撤回只作用于待确认提案。

升级已确认的引擎时，在新提案中复用其 `lineageId` 并提交已验真的项目与样本。用户确认后，蓝匣启用新修订、增加 `revision`，并保存前一版本和样本核验信息。用 `local-engine list` 查看待确认和已确认的业务记录，用 `scan`、`diagnose` 或 `db query` 核对命中的已确认谱系及修订号。

把当前提案 `id` 和核验摘要交给用户。用户可在「AI 共解 → 本机引擎」或「设置 → 使用说明 → 本机引擎」审阅，并点击「确认写入本机引擎库」或「忽略」。交互式终端的 `local-engine confirm <id>`、`local-engine reject <id>` 和 `local-engine delete <id>` 需要输入完整记录 ID。回退正式库单个谱系时，用户可在交互式终端运行 `local-engine rollback <lineageId>`，核对前一修订并输入完整谱系编号。项目的 `rollback` 恢复补全快照，也会停用与回退快照关联的引擎记录。

用户可对已确认的方案点击「提交到发件箱」，核对明文和可选附言后点击「移动到发件箱」。配方会先保存在本机。由用户在「设置 → 反馈与改进」点击「立即发送」，或手动运行 `bluebox-cli telemetry flush`，才会上传。

`Data/engine-library/` 是受保护目录。AI 通过 CLI 与 MCP 查看业务数据和提交草稿。严禁直接读取、写入或修改其中的 `pending.jsonl`、`local-engines.jsonl`、`history.jsonl` 和 `.seal.key`。正式记录和历史版本由蓝匣校验签章。

本机引擎提案被拒时看 `data.reasonCode` 和 `data.guidance`。`source-root-missing` 需要真实来源绑定，`evidence-missing` 表示还需要可核验的入库或补丁记录。省略 `boundSnapshotId` 会按入库核验。`snapshot-required`、`snapshot-invalid`、`snapshot-unknown` 时核对当前项目对应的成功补丁快照。条件满足后仍出现软件故障时使用问题反馈。

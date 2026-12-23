# Kirikiri / XP3 加密沙箱共解详规

仅限已由用户核准的桌面任务。先读主入口 [SKILL.md](../SKILL.md) 的授权、安全和成果策略。普通成功的扫描不需要进入本流程。

## 静态盘点与选源

`bluebox_kirikiri_inspect` 和 `kirikiri inspect` 只静态读取用户确认的游戏目录。核对 `selectedRoot` 与 `resolvedRoot`，将程序、补丁及 `packages[].stage` 与 `evidence` 一起判断。目录名、语言线索和 `compatibilityLeads` 不证明本版可读。兼容库查询被跳过时，`compatibilitySkipped` 为真。

先读 `trustedRoute`、`guidance` 和 `sandboxDiagnostic`。`staticCandidateCount` 包含受阻 `blockedPackages` 和待提取核验 `deferredPackages`，分别列数。只有 `sandbox-eligible` 才可说明 `approvablePackages` 中的 `approvableCount` 个包可以申请授权，`review-required` 需先核实。旧版仅提供 `recommendedRoute` 时按下列建议处理。

核对 `sampleManifestSha256` 与 `compatibilityLeads[]` 中的 `scope`、`match`、`stage`、`testVersion`、`testedOn`。`manifest-match` 仅说明包路径、大小和条目数等静态清单匹配，不证明内容相同或本次已验真。`title-lead` 只是标题线索。历史记录另列版本与测试阶段，以当前实测为准。

- `normal-readonly` 继续普通扫描和提取，无需扩展共解。
- `co-extract-candidate` 先核对 `blockedPackages` 和受阻原因。该建议不代表已获授权。
- `incomplete-or-ambiguous` 先复核目录、缺包或损坏情况。即使有异常包，桌面仍可对其余符合条件的包单独授权。

盘点不执行游戏代码，不触发授权弹窗，不替代提取或验真。默认仅输出结果，不写回执。CLI 不接受 `--receipts`、`--recheck` 或 `--output`。如需单独归档，只可显式指定样本目录外的 `--output-json`。

## 授权、跨观察窗口与分包进度

**先辨别实际授权。** 读 `effectiveMode`、`canCommit`、`allowedPackageCount`、`missingRequirements`。`pending` 只等待，`simulation-only` 仅测试连接，不得提取或写库。`stage-only` 只写本次暂存，`commit-ready` 还须检查正式策略、有效包数和 `canCommit`。`denied`、`expired` 或已终止任务不得派发新步骤。真实组件和隔离权限由用户手动确认。桌面按选中封包和卷空间推荐 16 GiB、32 GiB 或 64 GiB，批准前可手选档位。以用户实际批准的范围为准，首次授权后读 `data.task.bytesLeft` 和 `filesLeft`，执行后读剩余额度。另查缓存盘与项目盘可用空间，同盘要留出建库空间。不得自动加额、切换路径或发起第二次授权。配对码、传输凭据和管道秘密仅供连接使用，禁止回显、记录或放入报告、命令行、截图与日志。

按 `callId` 查看 `data.task.steps[].state` 和 `progress`。`queued` 看 `queuePosition`，`running` 看 `stage`、`currentPackageId`、`packageIndex`、`packageCount` 和 `processedMembers`，`verifying` 等待宿主验收。包序号从 1 开始，0 表示暂无包信息。已处理成员包含复用或拒收，仅作进度参考。先做单成员、小批语音和单图试跑，复核后再扩大范围。

`bluebox_co_status` 建议间隔 2 秒起步，无进展时退避至 5、10、20 秒。按 `stage` 读 `completedItems` / `totalItems`，CG 为计划数，`audio-verify` 为音轨数。另看 `newlyProduced`、`reusedItems`、`writtenBytes`。`finalizing` 时读 `task.finalizingProgress`，跟踪容量检查、准备、写入、整理、原子发布、重开和登记。已写入数仅作过程计数。长时间无变化先核对回执与剩余窗口，禁止用重复调用、Shell 探盘或翻查程序源码代替状态查询。

收尾复制完毕后，`media-probe` 单独报告媒体探测，按 `stageCompletedItems` / `stageTotalItems` 核对本阶段进度。`lastProgressAtUtc` 是最近心跳时间，含进度更新。`lastEffectiveProgressAtUtc` 是最近一次有效进展时间。只有心跳刷新时继续退避。

读取 `workspace` 返回的项目摘要时，用 `data.projects[i].root` 取得项目根目录，`sourceRoot` 是游戏来源。先核对项目身份。共解状态中的 `data.task.hxPackages` 是对象，键是逻辑包 ID，值是相对包名。用 `Object.entries(data.task.hxPackages ?? {})` 逐对读取，不能直接调用 `hxPackages.map`。缺少映射时先核对授权范围，不能猜 ID。

同一任务的轮询退避跨观察窗口延续，间隔为 2 → 5 → 10 → 20 秒，到顶保持 20 秒。记住上次进度和当前间隔。只有授权状态、步骤阶段、处理数量或写入字节等实际进度发生变化时才重置为 2 秒。新窗口、单独刷新心跳时间戳 `lastProgressAtUtc`或倒计时减少均不重置。进入终态后停止轮询。

遇到 Hxv4 时先用 `bluebox_kirikiri_inspect` 核对逐包证据。静态路由仅供参考。用户在桌面选定并批准一个解密主程序后，宿主锁定该来源。核对 `data.task.hxPackages` 中的封包 ID 与相对包名、`tools`、`bootstrap-source` 组件、`policy` 和 `registerOnSuccess`。临时系统容器许可默认关闭。宿主优先复用任务内配置，必要时在隔离进程中执行核准组件的原生函数。禁止向共解任务传入宿主路径、函数地址、配置、密钥或授权标志。

**按包自主选择工具。** 仅在 `authorized=true` 且 `effectiveMode` 为 `stage-only` 或 `commit-ready` 时，才可在核准的封包、工具、预算和保存策略内自由组合蓝匣常规 MCP / CLI 直解和沙箱解密。个别包损坏或无法读取时，记录原因并继续其余已批准的包，分包汇总成功、跳过和失败。遇到权限、隔离、预算或磁盘限制时按下文停止相应操作，禁止换工具绕过限制。

**连续执行或分步重试。** 已授权提取、合成、核验和 `run-pipeline` 时，可用后者执行一个连续步骤，不传 `scope`。优先用 `packageId` 指定一个非语音包，省略时会处理本次允许的非语音封包。可选 `maxMembers` 限制提取样本，`maxImages` 限制成图，`exportLayers` 控制是否导出原层。若有多份目录表，先提取并核对其来源，再显式给出 `cgListPath` 与 `diffMapPath`。剧本和语音参数见下文。用 `step.hxPipeline` 的 `stage`、`completedStages`、`status` 逐项核对，结合分步回执判断哪些阶段已完成。中断时只对未完成阶段使用相应单步工具及新的 `callId`，复用原任务和检查点，无需重新授权。

查看 `structuredContent.data.step.hxEvidence`。只有 `stage=verify`、`code=verified`、索引认证和 Adler-32 校验均通过时，才能报告该成员的格式及摘要。失败时记录实际停留阶段和原因码，没有证据时报告步骤状态。单成员验真不代表整包可用，不写入项目或登记规则。不要把外部或任务派生的配置写入全局配置、工具库、反馈或交接文档。

## 逐包提取与语音范围

要提取已批准的资源，可直接使用 `extract-hxv4`。按实际需要选择最小范围。

- `scope=member` 传 `packageId`，并且仅选一项定位成员，使用从 0 开始的外层 `memberIndex`、64 位十六进制名称哈希 `fileHash` 或原始 `storedName`。
- `scope=package` 传一个已批准的 `packageId`。`scope=edition` 遍历所有已批准封包，必须省略 `packageId`。这两种范围可用 `maxMembers` 限制本次抽样总数。
- 提取语音时，给 `extract-hxv4` 传 `scope=package` 和批准的语音包 `packageId`。剧情配音优先用 `voiceScope="targeted"`，按已验剧本引用提取，支持 `maxVoices`（默认 16，上限 10,000，勿与 `maxMembers` 同传）。先提剧本。全包留档用 `voiceScope="full"`，按差集补齐未引用音轨和其他成员。只用 `maxMembers` 限制新增，按 `hasMoreMembers` 和 `remainingMembers` 用新 `callId` 续页。两种模式都受原授权范围和任务预算限制。
- 可选 `useHxNames=true` 只查任务内固定的 `HxNames.lst`。`candidateNames` 可传 1 至 16 个相对候选名称，单项最多 255 个字符，连同 `storedName` 合计最多 480 个字符。文件名仅供精确匹配，禁止绝对路径和目录穿越。验真、提取、合成均禁止传 `limit`。

核对 `step.hxExtract` 的 `status`、`sampleLimited`、各包目录分母、已校验新文件、复核复用、失败和未映射数。单独报告匿名名称和未命中，不能将暂存成功当作 CG 合成、剧本解析、正式入库或整作验收。相对清单 `co-extract-manifest.jsonl` 与汇总 `co-extract-summary.json` 仅属于当前任务。相同调用号仅重放回执，续提要用新调用号，宿主重新核验已落盘文件。单步取消后可在原授权范围继续。遇到 `disk-space-low` 或 `budget-exceeded` 停止写出，报告已完成断点，不得扩大权限。

**语音范围核对。** 省略 `voiceScope` 时保留自动选择，已验剧本存在时语音包可能只取引用项。对照 `requestedScope` 与 `effectiveScope`，按 `packageTargetCount`、`referencedStemCount`、`unselectedMemberCount` 和 `guidance` 说明分母、引用和范围外成员。`targeted-voices` 的 `hasMoreVoices=false` 只表示匹配分页结束。`fastReturn=true` 表示同任务已经提齐引用，复用已验结果，不再重写清单。若用户要求全留档，仍须显式选择 `full` 补提，切勿重复定向空跑。

整包留档后，再用 `audit-scripts-voices` 复核已暂存音频与剧情引用。只有完整验真的语音包可据原件证据恢复匿名音轨的引用名。多包重名、缺页或校验拒收均须报告。`bindingWarning` 非空或有引用且 `boundLines=0` 时停止宣称配音已完成，分别交代整包覆盖、绑定行、可解码音轨和抽样实播。

正式入库后对照 `task.hxCommit.packageLedger` 与诊断中的 `packageLedger`。每包 `targetCount` 等于 `verifiedCount`、`unselectedCount`、`rejectedCount` 之和。`excludedExecutableCount` 是已验后过滤的子集，实际可入库原件数为 `admittedCount`。按 `reasons` 和 `details` 分列校验拒收与安全过滤，`detailsTruncated` 为真时查完整诊断。

## 成图、选源与增量分页

先确认本次任务卡已批准 `compose-pimg`。有已验真目录表时，可先用 `scope=catalog` 只读预览，无需 PIMG。仅传 `taskId`、新 `callId`、`toolId` 和 `scope`。查看 `step.hxCompose.catalogPreview` 的 `candidates`，核对来源包、相对路径、SHA-256、编码或扰码、行数和版本冲突。`recommendedPairs` 列同包推荐，`sharedMapPairs` 列共用差分表候选。列表只供选择，编码不证明语言，遇到 `versionConflict`、`truncated` 或 `rejectedCount` 要复查范围和版本。预览消耗一步，不生成图像或清单。

实际成图需要本任务已验真的 PSB/PIMG。以下两种操作均在宿主内完成，不额外启动游戏组件，不改写原始容器，不登记项目。

- `unknown-format` 且 `verify.matches=true` 表示单件文件头未知，按 `memberDisposition` 和 `guidance` 检查，单件探针不写文件，可用已授权提取保留原件。`adler-mismatch` 表示该成员校验拒收。分别查看 `unknownFormatRetainedCount` 和 `rejectedChecksumCount`，不要判定整包损坏。
- `compose-pimg` 或 `run-pipeline` 返回 `ambiguous-catalog` 时先读内嵌 `catalogPreview` 中的 `conflictReason`、`recommendedPairs` 和 `candidates`。结合 `completedStages` 和 `remainingStages`，核对同包来源与发行层，显式传 `cgListPath`、`diffMapPath` 续做缺项。不能凭文件名推断补丁优先级，候选不足时再用 `scope=catalog` 只读核查。先抽样后补目录也能按唯一双哈希映射逻辑别名，查看 `resolvedAliasCount`，不得改名或改收据。
- `selectionRequired=true` 时列出来源包、版本冲突、覆盖标签和未匹配项，同包 `recommendedPairs` 和共享 `sharedMapPairs` 均需用户明确选源后才能填 `cgListPath`、`diffMapPath`。共享候选的 `archive` 指差分表所在包，按 `candidates` 的相对路径核对目录表来源。若用户暂缓且已批准新建项目，核对 `data.task.pendingCgSelection` 与 `cgGuidance`，先保存已验资源。在正式项目页点击「选择 CG 来源」，明确目录后「继续合成剩余 CG」。仅暂存或追加补丁不会自动创建续合队列。`pageVerified` 只描述本页，`queueComplete` 只说明当前队列是否跑完，仍需列出不支持的表达式、失败和缺口。
- 按 `completedPlans`、`remainingPlans` 和 `estimatedRemainingBytes` 汇报进度与预估需求。遇 `quotaBlocked=true` 或 `canResume=false` 停止翻页，即使仍有剩余计划也不要空转。告知用户已完成范围、剩余需求及授权上限，保留现有成果。
- 先用 `scope=single` 指定一个 `containerPath`。可传 `diffName` 选目录标签或唯一图层名，重名时改用唯一的层 ID `layerId`，两者互斥。均省略时选首个可合成计划。遇到 `partial-layer-without-base` 时先核对差分映射表，孤立局部层不能算作完整 CG。
- 批量合成用 `scope=staged`，遍历当前任务已验真的容器。可传 `maxImages`（1 至 10,000）限制每批新增成图，不传单图选择参数。核对 `step.hxCompose` 的 `composedCount`、`skippedExistingCount`、`remainingPlans`。仅当 `hasMore=true`、`canResume=true`、`quotaBlocked=false` 且上页有进展时，保持同一任务和计划参数，换新 `callId` 续跑。已复用成图不占新增额度。分开报告不可合成计划、非 PIMG 容器和解码失败，剩余为零不等于全部成功。
- 两种范围均省略 `packageId`。可传 `exportLayers=true` 同时保留原始图层，可用 `cgListPath` 和 `diffMapPath` 指定已验真的两份 CSV（含已确认内容的匿名 `.txt` 或 `.bin`）。省略时由宿主在当前任务内查找已恢复文件名的表。路径均相对暂存区 `extract/`，不带该前缀，禁止绝对路径或目录穿越。路径及 `diffName` 单项最多 255 个字符，合计不超过 480 个字符。

核对 `step.hxCompose` 与任务内 `co-compose-manifest.jsonl`、`co-compose-summary.json`。分别报告容器数、差分计划数、原图层导出数、重开验证通过的新 PNG 数、复用数、抽样限制与 `unresolvedReasons`。另列 `catalogAudit` 中已匹配、缺容器、缺图层、未映射、歧义及额外差分统计。匿名容器可依自身图层合成，不得凭相似名称认定 CSV 命中。若未发现映射表，应说明缺失，禁止宣称全部事件 CG 已覆盖。

## 剧本与语音核验

**剧本和语音核验。** `audit-scripts-voices` 使用本次任务已验真原件，不传 `packageId`、`scope` 或文件目录。它与 `run-pipeline` 均可传 `maxScripts`（1 至 200,000）、`maxVoices`（1 至 10,000）和已批准的 `voicePackageId`。语音包 ID 须区别于提取包 ID。只需检查已暂存文件可省略语音包 ID。指定后宿主按已验真剧本引用做双哈希定向匹配，未给语音上限时抽取至多 16 个。不要用全包提取替代定向抽样。

每批 `maxVoices` 只限制定向新增，不限制已暂存音频的核验。检查 `step.hxScriptVoice` 或提取回执中的 `totalVoiceStems`、`extractedCount`、`reusedCount` 和 `remainingVoiceStems`。若 `hasMoreVoices=true`，请在同一任务下保留语音包和范围，用新 `callId` 续提。复用项不占新增配额，重复原 `callId` 只返回旧回执。未匹配词干 `unmatchedVoiceStems`、未找到引用 `missingReference` 和严格解码失败文件 `failedAudioFiles` 分列。续跑前检查剩余预算，遇到错误或连续无进展应停下核对。仅在完成所需分页后收尾。任务终止后由用户选择是否清理桌面显示的本次任务暂存，Agent 不得自动删除。

- 查看 `step.hxScriptVoice` 及任务内 `co-script-voice-manifest.jsonl`、`co-script-voice-summary.json`。分别报告 PSB 剧本、KAG、TJS、未知候选和抽样限制。核对 `mainDialogueCount`、`patchDialogueCount`、`choiceCount`、`systemOrTestCount`、`namedLineCount`、`speakerCount` 与 `locatedLines`。原件保留不代表正文已入库。已知应有正文时只取到选项，或有大量对白却无具名行，要核查编译态脚本和说话人来源后再收尾。
- 分列总引用 `voiceReferences`、通过校验的引用 `verifiedPlayable`、实际绑定路径轨次 `boundTracks`、绑定行 `boundLines`、去重路径 `distinctBoundTracks`、实播状态 `playbackVerification`（`not-measured` 表示未统计实播）、混有效果音而清空路径的行 `mixedCandidateLines` 与独立解码文件 `verifiedAudioFiles`。禁止把验证、绑定和实际播放混为一谈。`audioFailureReasons` 汇总失败原因，清单中按 `decodeStage`、`codec`、`declaredFrames`、`decodedFrames`、`failureReason` 核对。保持严格拒收，不用弱探测覆盖失败。`metrics` 记录耗时和缓存复用。解码文件可能包含背景音乐，需按来源单列实际核验的语音数。效果待核 `effectCandidate`、缺失 `missingReference`、同名歧义 `ambiguousReference`、动态调用 `dynamicCall`、解码失败 `audioDecodeFailed` 分列。抽样外尚未核实的引用不能认定为源包缺失。不得把扩展名、同名匹配或语音效果候选当作已证实可播。

独立运行 `extract-hxv4` 整版提取时，若 `step.hxExtract.status=partial`，列出 `partialPackages`、`rejectedChecksumCount` 及 `failedMembers` 的包名、成员序号和原因。截断时查本次清单。拒收项不得计入已提取数量。`verifiedScripts` 仅统计本次有实际解析见证的来源，重开后以 `scriptAcceptance.hostScripts` 的复验结果为准。

**剧本版本与人物。** 看 `scriptScope`、`totalBodyLines` 和 `narrativeEvidence`，零正文或有正文却无具名行时核对编译脚本、角色表及调用证据。重开后查 `diagnose` 的 `data.dialogue.undeterminedSpeakerLines`，无证据的说话人保留待核。仅同时识别两版来源时，`data.dialogue.storySources` 分列 `common`、`adult`、`allAge`、`unconfirmed`，计数含选项。公共表示来自 scn 包。两版相同文本、配音或连续八行重叠只供比对，不能相加当作单线剧情，不能据此删行或挪用译文。

若 `step.hxPipeline.status=partial`，请按 `completedStages` 核对已完成阶段，逐包报告 `partialPackages`、`failedCount` 与 `failedMembers`。明细截断时按本任务提取清单补核。若只有部分合成计划缺底图且已有合格成图，流程会继续审计剧本。此时成员失败数可为零，仍须列出 `step.hxCompose.uncomposableCount` 与 `unresolvedReasons`。不得宣称全部通过，也不得导入拒收成员。剧本统计分别列出原版、更新补丁和外置层（`externalDialogueCount`），按来源区分重复段落。语音链接统计按行计数，一行可能有多轨，保留引用名不代表音频已经验真。

同名候选按组处理。若 `minimumVoiceBatch` 高于当前 `maxVoices`，先确认授权预算充足，再将下一批新增上限提高到该值，切勿通过拆组消除歧义。

若 `data.task.hasCondensedHistory=true`，历史步骤列表已省略部分汇总。用 `bluebox_co_result` 指定原 `callId` 查看完整的 `data.step` 及其分步回执，无需重跑步骤。

## 隔离与提交恢复

为满足 Windows x64 上 WOW64 加载时读取 `HKLM\SOFTWARE\Microsoft\Wow64\x86` 的要求，x86 辅助进程使用零能力 AppContainer + Job Object（`appcontainer-zero-cap`）。Windows 向容器公开的系统资源仍可读取，无需申请 `registryRead`。蓝匣仅向该步开放核准输入的只读副本及可写暂存目录，禁止联网和派生子进程。辅助进程仅继承通信管道，使用独立的最小环境，不继承宿主密钥或其他句柄。

用户在一张卡上决定授权范围和成果策略，默认 `stage-only` 仅暂存并报告。新建或补全以及同时登记由桌面锁定。Agent 不得代选或扩大范围。只有 `data.task.state` 为 `active` 时才能派发新步骤。只用 `data.task.packages` 和 `data.task.tools` 返回的标识。切包、换工具和重连共享预算，严禁换号反复申请或绕过蓝匣执行被拒绝的原生操作。

**提交失败先保护成果。** 按 `task.hxCommit` 的 `preflightState`、`failedStage`、`errorCategory`、`cleanupState`、`retryClass` 和 `nextAction` 处理。`disk-space-low` 时逐卷核对 `volumes` 中的 `volumeFreeBytes`、`estimatedPeakBytes`、`reserveFloorBytes`、`shortfallBytes`。报告已验原件、成图和剧本数。保留唯一未建库成果，禁止当缓存清理。检查通过后才在原窗口按可重试类别重试，已发布项目不得重复写入。任务结束后，由用户在桌面选择「恢复并保存本次成果」或通过「从历史临时缓存恢复项目」选择受管缓存，指定独立空目录重新验真。已保存而登记未完成时只补登记。恢复不重新执行游戏组件。缺少检查点或原始包变化时只能经用户确认降级外部导入，不能恢复受信台词与绑定，不能伪造签章。发现篡改立即停止。

**交付与登记。** 阶段验收通过后才调用 `bluebox_co_finish`。单独的验真、模拟和回显不能写入项目。对实际提取成果，`create-project` 按已批准位置严格入库、重开并诊断，`patch-project` 预检、建快照并追加。用 `task.hxCommit` 的 `written`、`projectId`、`assets`、`dialogue`、`voiceLinks` 和 `registered` 核实交付与登记，保存 `snapshotId` 供用户需要时执行 `bluebox_rollback`。若 `registration-pending`，项目已写入，停止派发步骤，用同一任务重试收尾即可。禁止重复新建或追加。成功后重复收尾只读回执。

宿主首次进入写入收尾时启动独立 30 分钟窗口，重试不会重置。`hostSecondsLeft` 表示该窗口的剩余时间，`secondsLeft` 表示工具许可时间。`publicationState=published-pending-registration` 时只重试登记。项目写入后可从桌面「打开此项目」。宿主或外部合成图数量、项目内立绘合成、语音关联与实际播放分开报告。

外部工具救援只限用户许可的普通路径。使用 `bluebox_ingest` 或 `bluebox_patch` 独立预检外部成果，保留来源和校验范围，不冒用 `host-verified`，不因配对或授权失败绕行加载游戏组件。

写入任务须在工具授权到期前启动收尾。出现非空 `task.hostSecondsLeft` 后，宿主已冻结输入，即使任务回到 `active` 也禁止再次调用工具步骤。断线后先查 `task.publicationState` 和 `task.hxCommit`。若仍在收尾请等待，若返回 `reopen-failed` 或暂时受阻，在宿主剩余时间内用原任务重试收尾。报告安全跳过数 `skippedExecutableAssets` 及原因 `exclusionReason`。普通外部导入的 `intakeVerification=external-unverified` 不代表宿主已验真，禁止沿用暂存清单自行宣称验真。

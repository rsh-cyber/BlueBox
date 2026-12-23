# 实战流程

新任务先查 `workspace` 或 `bluebox_workspace`。没有明确的游戏目录或已有项目时，必须先询问用户要处理哪部作品，可用返回的 `data.projects` 提供候选。等到目标明确后再扫描它。正式项目默认使用 `data.outputBase` 下的独立子目录，需要登记到资源库时显式传 `--register` 或 `register: true`。

## 主体未命中或没有可用产物

先确认指定包、实际运行版本及 Core 指纹一致。扫描范围不完整先补扫。已安装资源仍待核时，在编写探测脚本前查询工具。宿主若已挂载该包的 MCP，调用 `bluebox_tool_search` 并传 `{"query":"查找文件签名","source":"official","limit":3}`，选中后调用 `bluebox_tool_get` 并传 `{"id":"probe"}`。没有 MCP 或接入失败时，在 PowerShell 中让 `$BlueBox` 指向同一包的 bluebox-cli.exe。

```powershell
& $BlueBox tool-library search --source official --query '查找文件签名' --limit 3
& $BlueBox tool-library get probe
```

检索和取详情都不会执行工具。盲测仅查官方通用工具，禁止查看本机工具和兼容性历史。无命中可按目的换一次措辞，记录采用或跳过原因。核对输入后先试小窗口，记录范围、截断与耗时。相同输入、阶段、查询和库版本避免重复请求，连续两次无新证据就换方法。已有项目需补全时查 `补全已有项目`，保留快照并复查。不得删除旧项目来复用路径。

`inspect --hash` 只接收文件。隔离验收时 `ingest` 用 `--settings-path` 指定设置文件，不传 `--portable-root`。机械规则的 `local-engine dry-run` 指向单个源文件并传 `--proposal`，不传 `--settings-path`。AI 配方需人工独立复现。工具、本机引擎和问题反馈均须分开审核，不自动运行或发送。

## 通过 MCP 与桌面端共解

在桌面「AI 共解」页选择「复制 MCP 配置 JSON」，把 `mcpServers.bluebox` 配置合入客户端。`command` 指向和桌面端同一发行目录里的 `bluebox-cli.exe`，`args` 为 `["--mcp"]`。客户端发送 `initialize`，再发送 `notifications/initialized`。`tools/list` 列出 38 个工具，`resources/read` 可读取 11 个只读资源，包括 `bluebox://workspace`。需要简短能力清单时，用 `bluebox_capabilities` 传 `summary: true`。[MCP 接入](../SKILL.md#mcp-接入)

在游戏目录或暂存目录已获确认后，用第一条响应的 `result.structuredContent.data.outputBase` 组合新项目路径。以下示例假定该字段为 `D:\BlueBox\Projects`，且已在暂存目录准备入库清单。逐行传输时每个 JSON 报文独占一行。

```jsonl
{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"bluebox_workspace","arguments":{}}}
{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"bluebox_probe","arguments":{"path":"D:\\Work\\BlueBox\\staged","mode":"manifest"}}}
```

核对 `data.dialogueReview`，确保 `canProceed` 为真且数量与源脚本对应。使用返回的 `reviewId` 替换占位值后再调用。

```jsonl
{"jsonrpc":"2.0","id":20,"method":"tools/call","params":{"name":"bluebox_ingest","arguments":{"stagedDir":"D:\\Work\\BlueBox\\staged","sourceRoot":"D:\\Games\\VisualNovel","output":"D:\\BlueBox\\Projects\\VisualNovel.project","register":true,"summary":true,"strict":true,"reviewId":"<本次预检编号>"}}}
```

读取 `result.structuredContent`。如果 `bluebox_diagnose` 返回可分派缺口，按 `recommendedActions` 与 `classification.clusters` 抽样核对用途、文件头和脚本引用。将已证实的改动及 `provenance` 写入独立补丁目录中的清单，再调用 `bluebox_patch`。处理完后重新诊断并确认登记。

```jsonl
{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"bluebox_diagnose","arguments":{"project":"D:\\BlueBox\\Projects\\VisualNovel.project"}}}
{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"bluebox_patch","arguments":{"project":"D:\\BlueBox\\Projects\\VisualNovel.project","patch":"D:\\Work\\BlueBox\\patch-input","preflight":true}}}
```

仅当 `data.canProceed` 为真、核对实际增量无误后才正式应用。

```jsonl
{"jsonrpc":"2.0","id":40,"method":"tools/call","params":{"name":"bluebox_patch","arguments":{"project":"D:\\BlueBox\\Projects\\VisualNovel.project","patch":"D:\\Work\\BlueBox\\patch-input","register":true,"summary":true}}}
```

`register: true` 默认登记到同一便携发行目录的资源库。用户可点击「刷新列表」找到结果。隔离验收才给工作区查询和写入命令传同一临时 `settingsPath`。用户需要回滚时，MCP 可调用 `bluebox_rollback`，传 `project`、`snapshot` 和 `register: true`。回滚到较早快照也会回退之后的补丁。出现取消或中断时，先重新诊断和核对快照再继续写入。

## 一次授权任务

先在「提取资源」选择游戏文件夹。进入「AI 共解」核对目标。使用「复制给 AI（常规共解）」时只走普通 MCP 或 CLI，不需配对。遇到符合条件的受保护包，再由用户选择「加密沙箱共解」，核对范围、预算和保存方式，点击「授权并开始共解」。

首次配对优先让用户点击「复制发给 AI（含启动引导）」，已有上下文可选「仅复制配对码」。剪贴板被占用时可手动复制。将 32 位十六进制一次性配对码原样填入 `pairingCode`，不附加空格或换行。配对后同一会话可省略此参数。请勿将配对码写入命令行、留证文件或聊天报告。下表中的 `T`、`P` 代表此次响应中的真实逻辑 ID，不能传路径。

| 工具 | 调用和判断 |
|---|---|
| `bluebox_co_request` | 记住 `data.task.taskId` 为 T。`pending-decision` 返回 `paired=true`、`authorized=false`、`retryable=true` 表示配对成功。等待用户在桌面勾选范围并点击「授权并开始共解」，不要重复索取配对码 |
| `bluebox_co_status` | 在原会话传 `taskId=T` 轮询。确认 `authorized=true`、`task.state=active` 且 `hostSecondsLeft` 为空，再从 `data.task.packages` 选 P，核对可用工具、预算和策略 |
| `bluebox_co_invoke` | 模拟任务可传 `taskId=T`、`callId=check-01`、`packageId=P`、`toolId=mock-inspect`、`limit=8`。`limit` 仅适用于模拟和 `echo`。Hxv4 实际验真见下例。新步骤使用新的调用号 |
| `bluebox_co_result` | 先按 `taskId=T`、`callId=check-01` 查步骤回执。断线重连后先查回执。原参数同号重放不会重复执行。`call-id-conflict` 需核对旧参数，禁止换包复用同号 |
| `bluebox_co_cancel` | 取消步骤时同时带 `taskId=T` 与 `callId=check-01`。单步取消保留其他步骤及授权。仅当需要停止整项任务时省略 `callId`。取消 MCP 传输请求后应核查实际步骤状态 |
| `bluebox_co_finish` | 核对本批结果后仅传 `taskId=T`。`task-busy` 时先查状态。默认仅暂存。用户批准的实际提取成果可在收尾时新建项目或追加补丁，登记由首张任务卡单独决定 |

配对后核对 `effectiveMode`、`canCommit`、`allowedPackageCount`、`missingRequirements`。仅演练 `simulation-only` 不能写项目，`stage-only` 只暂存。正式写入须已批准 `commit-ready` 策略且有真实范围。用户在授权卡手选组件、包和隔离权限。桌面根据选包与可用空间推荐 16 GiB、32 GiB 或 64 GiB，用户可手动调整。以本次实际批准值为准，授权后查 `data.task.bytesLeft`、`filesLeft`，另核对缓存盘和项目盘。同盘还要给建库留空间。Agent 不得扩大或重开授权。严禁将配对码、会话凭据或管道秘密写入日志、终端、报告、示例或截图。

在 `data.task.steps` 按 `callId` 找本次步骤。`queued` 看 `progress.queuePosition`，`running` 看 `progress.stage`、`currentPackageId`、`packageIndex`、`packageCount`、`processedMembers`。包序号从 1 起，0 表示当前无包进度。`verifying` 需要等待验收。轮询无需新步骤，不要用重复的提取命令探测状态。

先间隔 2 秒查 `bluebox_co_status`。无进展时逐次退避到 5、10、20 秒。CG 与 `audio-verify` 分别报告计划和核验音轨的 `completedItems` / `totalItems`，同时看 `newlyProduced`、`reusedItems`、`writtenBytes`。收尾改读 `task.finalizingProgress`。不要用 Shell 探盘、查源码或重新派发来判断进度。

复制完成后会进入独立的 `media-probe` 媒体探测阶段。读 `stageCompletedItems` / `stageTotalItems` 查看本阶段已处理数和总数。`lastProgressAtUtc` 为最近心跳时间，包含进度更新。`lastEffectiveProgressAtUtc` 为最近有效进展时间。仅心跳刷新时保持当前退避策略。

读取 `workspace` 返回的项目摘要时，用 `data.projects[i].root` 取得项目根目录，`sourceRoot` 是游戏来源。先核对项目身份。共解状态中的 `data.task.hxPackages` 是对象，键是逻辑包 ID，值是相对包名。用 `Object.entries(data.task.hxPackages ?? {})` 逐对读取，不能直接调用 `hxPackages.map`。缺少映射时先核对授权范围，不能猜 ID。

同一任务的轮询退避跨观察窗口延续，间隔为 2 → 5 → 10 → 20 秒，到顶保持 20 秒。记住上次进度和当前间隔。只有授权状态、步骤阶段、处理数量或写入字节等实际进度发生变化时才重置为 2 秒。新窗口、单独刷新心跳时间戳 `lastProgressAtUtc`或倒计时减少均不重置。进入终态后停止轮询。

`step-cancelled` 或 `execution-failed` 仅影响该步骤。确需重试时核对剩余预算，使用新 `callId`。`out-of-scope` 立即停止越界步骤。`rejected`、`budget-exhausted`、`expired`、`session-denied`、`invalidated` 或任务结束时停止派发并汇报，禁止反复申请、通过终端绕行执行原生代码或借用其他项目、轮次、客户端的权限。`desktop-offline` 或没有 MCP 时仅继续普通只读诊断。已有外部成果仍可按原流程单独验收，勿用模拟回执替代实际文件校验。

### 陌生引擎的只读沙箱探测

仅当 `bluebox_co_status` 返回 `authorized=true`、`effectiveMode="trace-only"`、`canCommit=false`，且 `task.tools` 含 `sandbox-io-trace` 时执行。把 T 替换为当前任务号。下面示例使用桌面批准的默认上限。

```json
{"jsonrpc":"2.0","id":781,"method":"tools/call","params":{"name":"bluebox_co_invoke","arguments":{"taskId":"T","callId":"observe-01","toolId":"sandbox-io-trace"}}}
{"jsonrpc":"2.0","id":782,"method":"tools/call","params":{"name":"bluebox_co_result","arguments":{"taskId":"T","callId":"observe-01"}}}
```

- 只可选填 `traceTimeoutMs`（500–15000 毫秒）和 `traceMaxEvents`（16–8192），均不能高于批准值。不要传路径、`packageId`、`limit`、`scope` 或任何提取参数。每次新探测使用新调用号，默认最多 3 次。遇到 `out-of-scope` 停止，禁止自动扩大权限。
- 从 `data.step.traceReport` 先看 `stopReason`、`diagnostics`、`missingFiles` 与 `warnings`。超时或事件截断时只报告已观测部分。失败也可按原调用号查诊断。历史压缩时按上例取回完整单步结果。
- 对照 `archiveReads[].clusters[]`，用 `inspect` 和只读 `probe` 核对首部、尾部、随机读取与映射范围，检查各偏移的 `filePrefixHex`。只依据已验证结构拟定静态读取方案，用 `local-engine dry-run` 复核目录和样本。核对结束后仅用 T 调用 `bluebox_co_finish`，不写项目。没有独立提取授权就停在这里。

### Hxv4 单成员验真与任务内暂存

先用 `bluebox_kirikiri_inspect` 核实发行版和逐包证据。`normal-readonly` 继续普通读取，目录不完整先排查缺包。已有可复用静态资料时优先使用只读路径。静态路由仅供参考。沙箱已获授权时，在核准范围和预算内按包组合常规 MCP / CLI 与沙箱工具，记录异常包并继续其余已批准的包。用户须在桌面任务卡选择一个或多个适用封包、`bootstrap-source`、目标工具和成果策略，原生派生须获临时系统容器许可。宿主按需派生一次，其余封包复用本次任务配置。

本例只验真一个成员。先核对 `bluebox_co_status` 中的 `data.task.state=active`、`policy=stage-only`、`registerOnSuccess=false`，并确认 `packages`、`tools`、`components` 含本步所需的标识。将下例的 T 和 P 替换为本会话返回的逻辑 ID。不要传 `limit`、DLL 路径、密钥、配置、输出位置、RVA 或授权标志。

```json
{"jsonrpc":"2.0","id":83,"method":"tools/call","params":{"name":"bluebox_co_invoke","arguments":{"taskId":"T","callId":"hx-01","packageId":"P","toolId":"derive-hxv4-drip"}}}
```

用相同任务和调用号查询 `bluebox_co_result`。先查 `structuredContent.data.code` 和 `step.reason`。若返回 `step.hxEvidence`，核对发行版和组件摘要，依次检查 `index.authenticated`、`memberMap`、`payload`、`verify.matches`。只有 `hxEvidence.stage=verify`、`hxEvidence.code=verified` 且认证和校验通过，才可报告该成员的格式签名和 SHA-256。失败时记录最先受阻的阶段与原因码。缺少授权、返回 `profile-consent-required` 或隔离不可用时停止该路径。单步验真不导出整包、不写项目、不登记规则。勿在回执外传播原生组件或任务密钥。

如需暂存，先核对 `data.task.hxPackages` 中的逻辑 ID 和相对包名。以下三例按需要择一，前两个例子的 P 必须替换为已授权封包 ID。第三例遍历本次批准的全部封包，只允许在确需该范围时调用。

```json
{"jsonrpc":"2.0","id":84,"method":"tools/call","params":{"name":"bluebox_co_invoke","arguments":{"taskId":"T","callId":"member-01","packageId":"P","toolId":"extract-hxv4","scope":"member","memberIndex":1}}}
```

```json
{"jsonrpc":"2.0","id":85,"method":"tools/call","params":{"name":"bluebox_co_invoke","arguments":{"taskId":"T","callId":"package-01","packageId":"P","toolId":"extract-hxv4","scope":"package","useHxNames":true,"candidateNames":["startup.tjs","cglist.csv"]}}}
```

```json
{"jsonrpc":"2.0","id":86,"method":"tools/call","params":{"name":"bluebox_co_invoke","arguments":{"taskId":"T","callId":"sample-01","toolId":"extract-hxv4","scope":"edition","maxMembers":10}}}
```

核对 `step.hxExtract.packages` 逐包目录分母、跳过的引导项、提取数、复用数、未映射数、失败数、魔数和名称来源。抽样须标明上限。使用相同参数和新调用号可复核断点。旧调用号仅返回已有回执。触发空间或预算门槛时停止，保留宿主清单和阶段报告。禁止把匿名文件名写成已恢复原名。写入策略以桌面授权为准。

### 从已验真容器合成事件 CG

先预览同一任务中已验真的 CSV。此时可以还没有 PIMG。预览只消耗一步，不写成图，不传路径、包 ID 或其他合成参数。

```json
{"jsonrpc":"2.0","id":186,"method":"tools/call","params":{"name":"bluebox_co_invoke","arguments":{"taskId":"T","callId":"catalog-01","toolId":"compose-pimg","scope":"catalog"}}}
```

若单件 `unknown-format` 且 `verify.matches=true`，按 `memberDisposition`、`guidance` 记录已验但格式未知，可授权提取保留原件。`adler-mismatch` 只拒收该成员。分列 `unknownFormatRetainedCount` 与 `rejectedChecksumCount`。先抽样后补 CSV，以唯一匹配为限更新逻辑别名，检查 `resolvedAliasCount`，不改动原件。

若 `ambiguous-catalog`，优先查看 `step.hxPipeline.catalogPreview` 或合成回执内嵌候选和 `conflictReason`，核对 `completedStages` 与 `remainingStages`。显式提供同包的 `cgListPath` 和 `diffMapPath` 后只续跑缺项。不能按文件名猜测补丁优先级。

查看 `step.hxCompose.catalogPreview.candidates` 中的 `archive`、`relativePath`、`sha256`、`encoding`、`rowCount` 和 `versionConflict`。同包唯一且标签有交集的表才会进入 `recommendedPairs`。若版本冲突、列表截断或存在拒收，核对所需发行层，避免把原版与补丁表混用。确定后把对应路径填入合成请求。

出现 `selectionRequired=true` 时将 `catalogPreview.recommendedPairs` 的同包候选与 `sharedMapPairs` 的共用表候选分列，附来源包、相对路径、覆盖标签数和冲突。编码不能证明语言。共享候选的 `archive` 指差分表所在包，按 `candidates` 中的相对路径回查目录表来源。两种候选都等用户选定再传 `cgListPath`、`diffMapPath`。暂缓时仅已批准新建项目的任务可先保存待办，核查 `data.task.pendingCgSelection` 和 `cgGuidance`。正式项目内可点「选择 CG 来源」，确认后「继续合成剩余 CG」。暂存与补丁都不自动建立该队列。

若已确认补丁表是本次目标的更新版本，首张和批量合成都优先直接指定这份补丁包的 `cgListPath` 和 `diffMapPath`，避免先跑主表再切表消耗授权时间。重名容器须有已核验的逻辑原名、明确的来源包及完整匹配的层栈。仍有歧义、跨容器组合或缺底图时保留未完成项，不按碰撞后缀推断版本。

确认上一步的 `extract-hxv4` 已产出 PSB/PIMG，且同一桌面任务允许 `compose-pimg`。下面的容器名、表名和图层 ID 都是示例，请替换为本次任务清单中的实际值。所有路径均相对暂存区的 `extract/`，不传包 ID 或输出路径。

先验证一张。重名图层可用 `layerId` 精确定位，已知唯一图层名时可改传 `diffName`。首个可用计划无需选择参数。

```json
{"jsonrpc":"2.0","id":87,"method":"tools/call","params":{"name":"bluebox_co_invoke","arguments":{"taskId":"T","callId":"cg-01","toolId":"compose-pimg","scope":"single","containerPath":"evimage/scene01.psb","layerId":4,"exportLayers":true}}}
```

先查看 `step.hxCompose` 中的 `composedCount`、`skippedExistingCount` 和 `unresolvedReasons`，核对 PNG 重开验证结果，再按剩余预算扩大抽样。有已验真的 CSV 时可指定映射表，未确认路径时省略这两个参数。

```json
{"jsonrpc":"2.0","id":88,"method":"tools/call","params":{"name":"bluebox_co_invoke","arguments":{"taskId":"T","callId":"cg-batch-01","toolId":"compose-pimg","scope":"staged","maxImages":24,"cgListPath":"data/cglist.csv","diffMapPath":"data/imagediffmap.csv"}}}
```

从回执分别记录原始容器、抽样上限、实际成图和复用数量。另查 `step.hxCompose.catalogAudit` 并报告未找到的容器或差分层、歧义和未映射项。匿名容器可按自身差分链成图，不能据此推断原始文件名。复核已有 PNG 时用新调用号重跑相同参数。若所有目标均通过重开复用，应看到新增字节和新成图数均为 0。

`uniqueImages` 是当前任务跨表唯一成图数，`skippedExistingCount` 是本次复用数，`crossCatalogReused` 是其中由其他目录版本生成的数量。换表后不要累加每页的复用数。核对 `catalogSha256`、`remainingPlans` 和 `estimatedRemainingBytes` 后决定是否继续翻页，预计体积在尚无实测样本时可能为 0。

`maxImages` 只限制新增，复用项不占配额。核对 `composedCount`、`skippedExistingCount`、`remainingPlans`。报告 `completedPlans` 和 `estimatedRemainingBytes`。仅当 `hasMore=true`、`canResume=true`、`quotaBlocked=false` 且本页有进展时保留参数，改用新 `callId` 继续。若 `quotaBlocked=true` 或 `canResume=false`，即使尚有计划也要停页并保留已验成果。分列 `uncomposableCount`、`nonPimgContainerCount`、`decodeFailed`。有成功输出但仍缺底图时，`partial` 不代表所有计划成功。 `pageVerified` 只描述当前页，`queueComplete` 只说明当前队列是否跑完，需同时报告拒收和未解项。

### 连续执行与分步续跑

核对 `data.task.hxPackages`、`tools`、`policy` 和剩余预算。以下 S 和 V 分别代表已经批准的剧本包和语音包 ID。脚本与语音均需处理时可直接使用 `run-pipeline`。示例仅提取 S，并按脚本引用定向抽取至多 16 条语音。如果此前有已验真 PIMG，还会尝试合成至多 8 张。省略 `packageId` 会扩大到本次批准的非语音封包，只有确需这一范围时才省略。两个动作都不传 `scope`。

```json
{"jsonrpc":"2.0","id":89,"method":"tools/call","params":{"name":"bluebox_co_invoke","arguments":{"taskId":"T","callId":"flow-01","toolId":"run-pipeline","packageId":"S","voicePackageId":"V","maxImages":8,"maxScripts":120,"maxVoices":16}}}
```

核对 `step.hxPipeline.stage`、`completedStages` 和 `status`，再查看 `step.hxExtract`、`step.hxCompose` 与 `step.hxScriptVoice`。若中断发生在提取或合成阶段，按上面的分步示例续跑。若只需要重新核验已提取的剧本与语音，请改用新的 `callId` 和下列动作。已暂存的音频无需再次提取时可省略 `voicePackageId`。

```json
{"jsonrpc":"2.0","id":90,"method":"tools/call","params":{"name":"bluebox_co_invoke","arguments":{"taskId":"T","callId":"voice-02","toolId":"audit-scripts-voices","voicePackageId":"V","maxVoices":16}}}
```

小样通过后再续提。`hasMoreVoices=true` 时，沿用同一语音包 ID，换新 `callId`。`maxVoices` 只计新增，不截断已暂存文件的音频审计。分列 `extractedCount`、`reusedCount`、`remainingVoiceStems`、`unmatchedVoiceStems`、`missingReference` 与 `failedAudioFiles`。同名组需要的 `minimumVoiceBatch` 过大或连续没有进展时先停下核对预算和歧义。

若只需剧情配音，剧本提取后可用下例定向续提。其 `packageId` 是已批准的语音包 V。在 `step.hxExtract` 核对 `requestedScope` 和 `effectiveScope`。省略 `voiceScope` 时按旧规则自动选择，不要仅凭 `scope=package` 宣称整包齐备。

```json
{"jsonrpc":"2.0","id":920,"method":"tools/call","params":{"name":"bluebox_co_invoke","arguments":{"taskId":"T","callId":"voice-ref-03","toolId":"extract-hxv4","scope":"package","packageId":"V","voiceScope":"targeted","maxVoices":1000}}}
```

若有效范围为 `targeted-voices`，请同时汇报 `packageTargetCount`、`referencedStemCount`、`unselectedMemberCount`。`fastReturn=true` 表示引用已经提齐，零新增。全留档需求请按 `guidance` 换成下例显式补提剩余成员。复用既有成员不占新增字节或文件配额。

```json
{"jsonrpc":"2.0","id":921,"method":"tools/call","params":{"name":"bluebox_co_invoke","arguments":{"taskId":"T","callId":"voice-full-01","toolId":"extract-hxv4","scope":"package","packageId":"V","voiceScope":"full","maxMembers":1000}}}
```

整包按 `hasMoreMembers` 与 `remainingMembers` 换新 `callId` 续页。预算不足时停止并报告已验数。最后用不带 `voicePackageId` 的 `audit-scripts-voices` 核验已有音频。收尾后核对 `task.hxCommit.packageLedger` 和诊断 `packageLedger`。按包分列已验、未选、拒收，已验中再扣除 `excludedExecutableCount` 得到可入库原件。按 `details` 的外层序号和原因区分校验拒收与可执行过滤。

把「整包已留存」和「剧情已关联」分开验收。完整验真的语音包可按完整目录复核匿名音轨，分页未齐或多包同名歧义需保留说明。审计出现 `bindingWarning`，或有语音引用而 `boundLines=0`，查剧本范围、已验包数和未匹配引用。重开项目，抽查有配音的对白并记录实播范围，未实播则如实说明。

独立运行 `extract-hxv4` 整版提取时，若 `step.hxExtract.status=partial`，列出 `partialPackages`、`rejectedChecksumCount` 及 `failedMembers` 的包名、成员序号和原因。截断时查本次清单。拒收项不得计入已提取数量。`verifiedScripts` 仅统计本次有实际解析见证的来源，重开后以 `scriptAcceptance.hostScripts` 的复验结果为准。

`step.hxPipeline.status=partial` 时按 `completedStages` 逐步核对，列出 `partialPackages`、`failedCount`、`failedMembers`，再查 `hxCompose.unresolvedReasons`。不导入拒收成员。中断后只续做缺失阶段。按 `main`、`patch`、`external` 分列原版、补丁与外置来源，保留多轨顺序和未绑定原引用。关联、严格解码和实际播放需分别说明。

分别核对正文、补丁、选项、系统文本、具名行、说话人和定位数量。有剧本却只剩选项时先查原件和类型过滤。可核验 Ogg/Opus、Ogg/Vorbis、WAV 和 FLAC 音轨。分列总引用 `voiceReferences`、通过校验引用 `verifiedPlayable`、实际路径轨次 `boundTracks`、绑定行 `boundLines`、去重路径 `distinctBoundTracks`、实播状态 `playbackVerification`（`not-measured` 表示未统计实播）、保守清空的混合行 `mixedCandidateLines` 和独立解码文件 `verifiedAudioFiles`。用 `metrics` 观察复用与耗时。查 `audioFailureReasons` 与音频记录的 `decodeStage`、`codec`、`declaredFrames`、`decodedFrames`、`failureReason`，任何严格拒收都不能用弱探测覆盖。若暂存区中还有背景音乐，请按来源区分语音样本和其他已解码音频。报告效果候选、动态、歧义、缺失及解码失败，保留抽样上限。若历史摘要已压缩，用原 `callId` 请求 `bluebox_co_result`。

核对 `scriptScope`、`totalBodyLines`、`narrativeEvidence`。正文为零时检查编译态脚本，具名行或说话人为零时检查角色表与调用证据。重开后运行 `diagnose` 查看 `data.dialogue.undeterminedSpeakerLines`。在同时识别两版的项目里，`data.dialogue.storySources` 按 `common`、`adult`、`allAge`、`unconfirmed` 统计来源行，包含选项。公共只指 scn 包。`allAgeTextMatches`、`allAgeMatchingVoices`、`allAgeMatchingEightLineWindows` 用于评估重叠，不能直接相减推断路线长度。导出台词和翻译模板前确认用户想保留的来源。

### 收尾、登记重试与补丁回滚

收尾前确认样本范围符合用户的交付要求。仅暂存的任务不会修改项目。对 `create-project` 或 `patch-project`，此次收尾会实际写入首张卡锁定的位置，不能再传输出路径、登记选项或写入模式。

```json
{"jsonrpc":"2.0","id":91,"method":"tools/call","params":{"name":"bluebox_co_finish","arguments":{"taskId":"T"}}}
```

工具授权到期前启动收尾。首次写入收尾冻结范围并启动独立 30 分钟窗口。用 `bluebox_co_status` 查看 `publicationState`、`hostSecondsLeft` 和 `hxCommit`。`finalizing` 时等待。中断后若返回 `reopen-failed` 或 `published-pending-registration`，在宿主窗口内使用同一任务重试 `bluebox_co_finish`。重试不会延时，进入收尾后不得再派发工具步骤。

失败时核对 `preflightState`、`failedStage`、`errorCategory`、`cleanupState`、`retryClass` 和 `nextAction`。若 `disk-space-low`，按 `volumes` 分列 `volumeFreeBytes`、`estimatedPeakBytes`、`reserveFloorBytes`、`shortfallBytes`，让用户先释放空间。未发布的唯一成果严禁按缓存清除。当前任务完全结束后，由用户在桌面点「恢复并保存本次成果」。重开蓝匣时从「AI 共解 → 高级与维护工具 → 从历史临时缓存恢复项目」选择受管缓存，在可用卷上新建独立目录，交宿主复验。已保存但未登记的项目只补登记。恢复不会执行游戏组件。缺少检查点或原包变化时，明确同意后只能按外部来源导入素材和剧本原件，不恢复受信台词及语音绑定。证据被改立即停止。

由用户在桌面打开已写项目并决定是否清理本次暂存。区分宿主或外部合成与项目内合成。外部救援结果应保留 `external-unverified` 和来源证据，不冒用 `host-verified`。

查看 `task.hxCommit` 的 `status`、`written`、`projectId`、数量与 `registered`。若为 `registration-pending`，保留已写项目，停止调用提取动作，只重发相同任务的收尾请求。成功后重复收尾不会再次写盘或建快照。补丁还要记录 `snapshotId`，用户需要回滚时核对项目身份后使用 `bluebox_rollback`。临时容器许可未开启时，外部已准备好的成果仍可单独走 `bluebox_ingest` 严格入库，或 `bluebox_patch` 预检、追加和快照回滚，不借用任何被拒绝的原生动作。

## 静态 PE 检查

对用户确认的本地 PE 模块先核对指纹、节表与导入导出，再按同一模块的 RVA 检查局部指令。只读取文件，常规静态检查不加载或执行它。

- CLI：`pe <绝对文件路径> --mode info`；`pe <相对模块路径> --source-root <确认目录> --mode disasm --rva 0x1000 --count 80`。
- MCP：`bluebox_pe` 传 `path`、`sourceRoot`、`mode="slice"`、`rva="0x1000"`、`length=256`，可选 `structHint=true`。RVA 只能是十进制或 0x 前缀十六进制。检查 rawBytesRead、zeroFilledBytes、endOfSection 及 nextRva（反汇编）。

## 检查已确认的目录并提取

```powershell
$skillDirectory = 'D:\Apps\BlueBox\skill'
$BlueBox = Join-Path (Split-Path -Parent $skillDirectory) 'bluebox-cli.exe'
$context = & $BlueBox workspace --quiet | ConvertFrom-Json
if (-not $context.ok) { throw $context.error.message }

# 用户已明确确认目录，换成该路径。
$gameRoot = 'D:\Games\VisualNovel'
$projectRoot = Join-Path $context.data.outputBase 'VisualNovel.project'
if (Test-Path -LiteralPath $projectRoot) { throw '请确认是继续已有项目还是另建独立目录。' }

$scan = & $BlueBox scan $gameRoot --quiet | ConvertFrom-Json
if (-not $scan.ok) { throw $scan.error.message }
$entrances = @($scan.data.entrances | Where-Object { $_.canStart -and $null -eq $_.duplicateOf })
$entrances | Format-Table index, title, engineId, estimatedEntries
if ($entrances.Count -ne 1) { throw '请确认所选作品的可用入口后再提取。' }
$result = & $BlueBox extract $gameRoot --entrance $entrances[0].index --output $projectRoot --register --quiet | ConvertFrom-Json
$result.data | Select-Object outcome, reasonCode, diagnosticOnly, coverageSummary, registrationStatus, extractionGapCount
$result.data.extractionGaps | Select-Object source, readerKey, stage, state, reasons, unexported, nextAction
if ($result.data.outcome -eq 'no-result') {
    $result.warnings
    if ($result.data.diagnosticOnly) { $result.data.project }
    throw '本次没有可用成果。请根据原因检查输入或保留诊断。'
}
if (-not $result.ok) { throw $result.error.message }
$result.data.registration

$diagnosis = & $BlueBox diagnose $projectRoot --sample-limit 8 --quiet | ConvertFrom-Json
if (-not $diagnosis.ok) { throw $diagnosis.error.message }
$diagnosis.data.recommendedActions
$diagnosis.data.classification.clusters
```

对退出码 `2`，从 JSON 读取待核项和证据。先用群组的代表路径抽样。可复核的目录规则写入项目级 `organize-rules.json` 并重整。具体资产、台词或配音补全写入带来源的补丁清单。再次诊断后交代已解决的项目和仍缺的依据。整个过程可直接用 stdout JSON，无需为诊断创建报告文件或重复扫描索引。

做可重复的纯规则对照时，在 `extract` 上追加 `--no-semantic`，用返回的 `data.semanticMatching` 确认本次跳过 E5 候选检索。

## 补登已有原生项目

只对用户确认过的原生项目目录补登。先看 `workspace` 中的 `availability`。离线或搬盘的旧记录应从桌面找回并核对项目身份，旧散装目录需先单独核实。

```powershell
$existing = 'D:\BlueBox\Projects\Existing.project'
$added = & $BlueBox project register $existing --quiet | ConvertFrom-Json
if (-not $added.ok) { throw $added.error.message }
$added.data.registration | Select-Object registered, alreadyRegistered
(& $BlueBox workspace --quiet | ConvertFrom-Json).data.projects | Where-Object root -eq $existing
```

## 解码已获取的专用文件

先从 `inspect` 读取 64 字节头尾、分段熵和适用时的静态 PE 画像。遇到未识别的封包，选已确认的样本窗口调用 `probe`，用 `absoluteOffset` 和 `readBytes` 核对切片范围。同样的切片可用 MCP `bluebox_probe`，传 `path`、`mode: "slice"`、`anchor: "tail"` 和 `length: 64`。

```powershell
$payload = 'D:\Work\BlueBox\staged\portrait.psb'
$decoded = 'D:\Work\BlueBox\decoded\portrait'
& $BlueBox --pretty inspect $payload --hash
& $BlueBox probe $payload --mode slice --anchor tail --length 64 --struct-hint --quiet
& $BlueBox --pretty db query --ext psb --magic '50 53 42 00'
& $BlueBox --pretty decode $payload --format auto --output $decoded
```

PSB 产物包括已提取的图集，可能还包括模型元数据、可视化模型文件和默认姿态预览。逐项核对返回的相对路径、字节数和 SHA-256。对扫描识别为 LZ4 帧的 PSB，改用 `db query --ext psb --magic 04224D18` 核对外包，再保留同一条 `decode` 命令。

独立图像可用 `db query --ext gal` 查到 `legacy:GAL` 并作为 `--format`。单条压缩载荷可以先解压，再读取 `detectedFormat` 决定下一步。示例使用目录表已核实的 4096 字节展开长度。

```powershell
$blob = 'D:\Work\BlueBox\staged\entry.lzss'
$out = 'D:\Work\BlueBox\decoded\entry.bin'
$expanded = & $BlueBox decode $blob --format lzss --expected-size 4096 --output $out --quiet | ConvertFrom-Json
if (-not $expanded.ok) { throw $expanded.error.message }
$expanded.data.outputs | Select-Object relativePath, bytes, headHex, detectedFormat
```

六种流解压都可选 `--xor-hex`，MCP 用 `bluebox_decode` 的 `xorHex` 和 `expectedSize`。同一份目录表可用 `declarativeSpec.compression` 指定 `lzss` 或 `crilayla`，并给出条目的展开长度字段。

项目整理完成后可以再次生成诊断。需要重跑文本解析时使用 `organize` 的 `--parse-text`。

```powershell
& $BlueBox organize $projectRoot --parse-text --register --quiet | ConvertFrom-Json
& $BlueBox diagnose $projectRoot --quiet | ConvertFrom-Json
```

## 入库、补全与回滚

调用 `tool-library get ingest` 或 `tool-library get patch` 时，先看 `data.executionGuide`。示例源脚本 `story/sample.txt` 的四行依次为对白、旁白、选项、带语音的对白。对应的 `dialogue` 数组如下。

```json
[
  {"sourceScript":"story/sample.txt","sourceLine":1,"original":"你好。","speaker":"甲","kind":"dialogue"},
  {"sourceScript":"story/sample.txt","sourceLine":2,"original":"门开了。","kind":"narration"},
  {"sourceScript":"story/sample.txt","sourceLine":3,"original":"进门","kind":"choice"},
  {"sourceScript":"story/sample.txt","sourceLine":4,"original":"请进。","speaker":"乙","kind":"dialogue","voiceRelativePath":"voice/welcome.ogg"}
]
```

第 1、2、4 行如果由源剧本的 `message` 规则匹配，转换到 `dialogue[]` 时按说话人区分对白与旁白。`scriptMaps` 中的指令仍用映射规则，不批量替换。补丁的 `addDialogue` 使用上面同一组字段，`voiceRelativePath` 可指向已有的 `voice/welcome.ogg`，也可指向本次 `addAssets` 新增的音轨。要求音轨唯一。修改已存在的台词才用 `dialoguePatches` 中的 `voiceAssetId`。

暂存文件示例为 `gallery/title.png`、`story/scene.ks` 和 `voice/hello.wav`。对应的 `ingest-manifest.json` 可以写在暂存目录根部。把示例中的原文替换为源脚本第 3 行实际可核对的文本。

```json
{
  "schemaVersion": 1,
  "title": "作品示例",
  "engine": "AI 共解",
  "provenance": { "agent": "local", "tool": "manual-review", "note": "公开格式散装资源", "timestampUtc": "2026-01-01T00:00:00Z" },
  "ignore": ["diagnostic-logs"],
  "assetHints": {
    "gallery/title.png": { "category": "界面", "group": "封面", "evidence": "来源目录记录", "package": "散装" }
  },
  "dialogue": [
    {
      "sourceScript": "story/scene.ks", "sourceLine": 3, "speaker": "甲",
      "original": "来たね。", "translation": "你来了。", "kind": "dialogue",
      "voiceRelativePath": "voice/hello.wav", "evidence": "脚本与暂存轨道已核对"
    }
  ]
}
```

补丁目录的 `patch-manifest.json` 可以包含下列内容。`addAssets` 中的文件放在补丁清单旁的对应相对位置。已有资产和台词 ID 从当前项目的 JSONL 获取。

```json
{
  "schemaVersion": 1,
  "provenance": { "agent": "local", "tool": "manual-review", "note": "补充已核实的资源" },
  "addAssets": [{ "path": "gallery/extra.png", "category": "CG", "group": "补充" }],
  "assetOverrides": [{ "assetId": "gallery/title.png", "browseGroup": "标题页", "categoryEvidence": "封面已核对" }],
  "dialoguePatches": [{ "id": "ingest:1", "translation": "你来啦。", "voiceAssetId": "voice/hello.wav", "evidence": "首句试听" }]
}
```

### 同批加入可读脚本和台词

在独立的补丁目录中创建 `story/scene-extra.ks`。将下列文本保存为 UTF-8 脚本的第 1 行。

```text
来たね。
```

在同一补丁目录保存以下 `patch-manifest.json`。`addAssets` 登记脚本，`addDialogue` 的 `sourceScript` 使用相同的暂存相对路径。蓝匣核对脚本字节、行号与原文，按 `speaker` 登记说话人。

```json
{
  "schemaVersion": 1,
  "addAssets": [{ "path": "story/scene-extra.ks" }],
  "addDialogue": [
    { "sourceScript": "story/scene-extra.ks", "sourceLine": 1, "speaker": "甲", "original": "来たね。", "kind": "dialogue" }
  ]
}
```

```powershell
$context = & $BlueBox workspace --quiet | ConvertFrom-Json
if (-not $context.ok) { throw $context.error.message }
$staged = 'D:\Work\BlueBox\staged' # 已确认的只读暂存目录
$gameRoot = 'D:\Games\VisualNovel' # 已确认的只读游戏目录
$patchInput = 'D:\Work\BlueBox\patch-input'
$project = Join-Path $context.data.outputBase 'VisualNovel-coex.project'

$caps = & $BlueBox capabilities --summary --quiet | ConvertFrom-Json
$intake = $caps.data.intake
if (-not $caps.ok -or $intake.schemaVersion -ne 1 -or -not $intake.dialogueReview -or
    -not $intake.strict -or -not $intake.reviewId -or -not $intake.summary -or -not $intake.patchPreflight) {
    throw '当前包没有提供这套完整的入库和补丁检查，请核对版本与实际能力'
}
$probe = & $BlueBox probe $staged --mode manifest --quiet | ConvertFrom-Json
$review = $probe.data.dialogueReview
$review | Select-Object total, accepted, rejected, canProceed, issues
if (-not $probe.ok -or $review.canProceed -ne $true -or $review.rejected -ne 0 -or
    $null -eq $review.total -or $review.total -ne $review.accepted -or -not $review.reviewId) {
    $probe.issueSummary
    throw '预检未放行，先修正来源与台词，再复检'
}
# 另将 total 与源脚本独立计数对照，内容未核实前不要写入。
$import = & $BlueBox ingest $staged --strict --summary --review-id $review.reviewId --source-root $gameRoot --output $project --register --quiet | ConvertFrom-Json
$import | Select-Object ok, exitCode, warningCount, issueSummary
if (-not $import.ok) { throw $import.error.message }
if ($import.data.published -ne $true) {
    $import.data.state
    throw '没有确认新项目已写入，先核对接收情况和拒收原因'
}
$import.data.scriptAcceptance
if ($import.exitCode -ne 0 -or $import.data.scriptAcceptance.missingEntries -gt 0) {
    throw '保留已有项目，核对正文、旁白、选项和已绑定语音的缺口'
}
$diagnosis = & $BlueBox diagnose $project --quiet | ConvertFrom-Json
$diagnosis.data.recommendedActions

# 仅在完成抽样核对且补丁清单已备好后执行。
$check = & $BlueBox patch $project --patch $patchInput --preflight --quiet | ConvertFrom-Json
if (-not $check.ok -or $check.data.canProceed -ne $true) {
    $check.issueSummary
    throw '检查补丁字段、来源与 UTF-8 字节数后重试'
}
$patch = & $BlueBox patch $project --patch $patchInput --summary --register --quiet | ConvertFrom-Json
if (-not $patch.ok) { throw $patch.error.message }
$patch.data | Select-Object addedAssets, addedDialogue, snapshotId
$patch.warnings
& $BlueBox diagnose $project --quiet | ConvertFrom-Json
```

核对 `addedAssets` 与 `addedDialogue`。台词未加入时，查看 `warnings` 中的脚本登记、可读性、行号或原文核验原因。漏传入库源目录时，项目仍可浏览整理，入库会提示缺少提案所需的来源绑定。

确认需要回滚时使用保存的 `snapshotId`。

```powershell
& $BlueBox rollback $project --snapshot $patch.data.snapshotId --register --quiet | ConvertFrom-Json
```

用诊断信封核实可读文件、有效分类和模型，按需要查看台词索引对应的原文、说话人和 `voiceStatus`。回滚保存的编辑或索引可从 `warnings` 与 `preservedMetadata` 查到。

## 分组试读与回查

沿用用户指定的 `$BlueBox`、工作目录与轮次。以下命令按需选择，盲测保留本轮启动前缀。`$project` 是已有项目，`$stage` 是独立暂存目录。先看摘要的 `recommendedActions`。用户明确只需要媒体时才加 `--media-only`。需要代表路径、样本或详细缺口时重读常规诊断。

```powershell
& $BlueBox diagnose $project --summary --quiet
& $BlueBox tool-library search --source official --query '编译剧本' --quiet
& $BlueBox tool-library get probe-script --quiet
$trial = & $BlueBox probe $project --mode script --sample-bytes 4096 --total-bytes 1048576 --quiet | ConvertFrom-Json
if (-not $trial.ok) { throw $trial.error.message }
$trial.data | Select-Object selectedFiles, sampledFiles, readBytes, truncated, sourceId, nextDetailSkip
$trial.data.groups | Select-Object commonMarker, markerFiles, representatives
```

也可给 `bluebox_probe` 传 `path` 和 `mode: "script"`。目录可用 `--select "*.bin"` 或项目资产 ID 收窄。核对 `items` 中的实际读取范围。续查文件列表时保持原条件，传 `--detail-skip <nextDetailSkip> --source-id <sourceId>`。只有单文件能用 `--offset <nextOffset>` 继续读字节。来源改变时重新取样。

大项目先试 `probe <项目> --mode script --select "*.scn"`。`assets.jsonl` 逐行筛选后再分页。`scannedAssets` 是扫描数，`matchedAssets` 是命中数。若 `truncated=true`，检查 `nextDetailSkip`。它非空才有后续文件页，空值可能仅表示单文件采样窗口未读完。`mode=manifest` 仅传 `path` 与 `mode`，需要 `sourceRoot` 关联来源时选 `mode=ranges`。

1. 先选一份含较多记录的样本，和一份同组、结构有差异的对照。核验标记偏移、长度、字形或控制边界。只有路径、资源名或控制指令就换样本。`verifiedDialogue=false` 时不能把提示串交作台词。
2. 检索无专用结果但有可复查的新结构时，在授权的本轮工作目录写独立小程序，先读一段。记录原件指纹、范围、顺序、未支持指令和失败位置。首轮限 1 MiB 或 15 秒，先到即复盘。每 5 秒记录进度，30 秒无进展时先查状态，按权限只取消本轮任务。用未参与推断的样本复验后再批量跑。缺少前提、证据矛盾或预算耗尽时保留部分成果和停止原因。
3. 按[编译脚本映射](../references/project_schema.md#编译脚本映射)保存展开原件、独立见证和 `ingest-manifest.json`。`probe --mode script-map` 只接收暂存目录。MCP 对应 `bluebox_probe` 的 `path` 和 `mode: "script-map"`。核对 `review` 的来源数、记录数、可解码区段和外部自报数。

```powershell
$proof = & $BlueBox probe $stage --mode script-map --quiet | ConvertFrom-Json
if (-not $proof.ok) { throw $proof.error.message }
$proof.data.review
```

新项目用 `ingest <暂存目录> --output <新项目目录> --source-root <游戏目录> --strict --summary --register`。已有项目先用原件副本和新增见证做上面的暂存预检，再在独立补丁目录准备 `patch-manifest.json`。保留 `schemaVersion: 1` 和新增 `scriptMaps`，将已登记原件路径换为项目资产 ID，只把新见证等新增文件列入 `addAssets`。避免在 `addDialogue` 重复登记。补丁目录自身不能替代暂存预检输入。

```powershell
$check = & $BlueBox patch $project --patch $patchDir --preflight --quiet | ConvertFrom-Json
if (-not $check.ok -or $check.data.canProceed -ne $true) {
    $check.issueSummary
    throw '检查补丁字段、来源与 UTF-8 字节数后重试'
}
$change = & $BlueBox patch $project --patch $patchDir --summary --register --quiet | ConvertFrom-Json
if (-not $change.ok) { throw $change.error.message }
$change.data | Select-Object addedAssets, addedDialogue, snapshotId
$audit = & $BlueBox diagnose $project --quiet | ConvertFrom-Json
if (-not $audit.ok) { throw $audit.error.message }
$audit.data.scriptAcceptance.binaryMappings
$audit.data.scriptRecovery
```

重开后抽查首尾和跨段记录。从项目文案的 `sourceScript`、`sourceLine` 找见证，再按 `sourceScope`、`scriptOffset` 和映射区段回读原件。文字可定位、剧情读全、说话人与语音各自核验。经确认需撤销时执行 `rollback <项目> --snapshot <snapshotId> --register`，再诊断核对旧见证、文案及整理结果。验证回滚和重做时先用项目副本。

## 媒体抽查与缺口

记录原件数量、生成帧数、对照帧数和缺帧。逐帧写入 [imageEvidence](../references/project_schema.md#外部证据与提案预检)，保留色键、独立透明度平面、调色板、通道和帧序号。只有可信独立参照才传 `--reference`。同源重导和改名副本不能自证。

```powershell
& $BlueBox probe $frame --mode pixels --reference $trustedPng --quiet
```

`difference` 为 `alpha-only` 时回查透明度来源及 `firstAlphaMismatch`。`color-only`、`color-and-alpha` 或 `dimensions` 分别检查调色板、通道、合成和尺寸。无参照时省略 `--reference` 做单图观察，保持 `unverified`。首帧通过不能代替后续帧。

音频签名、流结构、原样区段与人物语音分别核实。同指纹、同范围已有有效证据就复用。仍缺边界时才用 `probe <文件> --mode audio`。纯音乐或音效无需对齐。

## 外部程序留证

按一次执行写一份不超过 8 KiB 的 JSON 文件。目录试读、批量导出、独立核验分别记录。`scriptSha256` 是实际入口程序或本次交互代码的 SHA-256，库文件填 `dependencySha256`。所有指纹为 64 位十六进制。以下模板的占位符换成实际值。禁止内联 JSON、脚本正文或凭据。

```json
{
  "scriptSha256": "<入口指纹>", "executionKind": "file", "purpose": "decode",
  "dependencySha256": ["<依赖指纹>"], "inputSha256": ["<原件指纹>"],
  "outputsSha256": ["<产物指纹>"], "status": "completed",
  "elapsedMs": 840, "hostExitCode": 0, "observations": 1
}
```

```powershell
& $BlueBox --receipts $receipts workspace --record-external $statementPath --quiet
```

若脚本生成或改写了最终清单，使用下方命令替代上方的单文件登记。声明填入实际脚本指纹、`status=completed`、`hostExitCode=0`，并在 `outputsSha256` 保留本次清单指纹。失败的执行单独如实登记。保留改写前的清单和脚本版本，不得事后用新内容补写旧执行。

```powershell
& $BlueBox --receipts $receipts workspace --record-external $statementPath --script-file $scriptPath --manifest-file $manifestPath --quiet
& $BlueBox --receipts $receipts probe $stage --mode manifest --quiet
```

盲测时把这两处 `--receipts $receipts` 换成同一轮的 `--round <轮次> --receipts auto`，脚本在 work 内，清单在 staging 内。脚本上限 8 MiB，清单上限 16 MiB。预检与写入时查看 `receiptChain`，该字段在启用回执并有清单摘要时提供。最近 256 号回执中，同程序、同轮次、同路径最后一次可用登记与当前清单相符为 `matched`，内容改变为 `changed`，没有登记为 `unrecorded`，记录损坏或超出检索范围为 `incomplete`。仅摘要相符不能证明脚本确实执行或内容正确。

普通版 `$receipts` 为独立绝对目录。盲测用 `--round <本轮ID> --receipts auto`，`$statementPath` 指向本轮 work 下的 JSON 文件。失败也保留现场。核对原始回执和摘要中的 `externalRun`，宿主自报的 `independentlyVerified` 始终为 false。

- 必填 `scriptSha256`、`elapsedMs` 和 `status`。状态可选 `completed`、`failed`、`cancelled`、`running`、`unknown`。完成需 `hostExitCode=0` 且没有停止原因。取消需 `terminationConfirmed=true`。缺确认的完成或取消按未知处理。
- `executionKind` 可选 `file` 或 `interactive`，`purpose` 可选 `inspect`、`extract`、`decode`、`verify`、`ingest`、`other`。每组指纹数组最多 16 个不同值，批量结果可保留清单指纹。兼容单项 `outputSha256`。
- 可附 `approvalWaitMs`、`processedBytes`、`observations`。未完成按实际情况填 `stopReason`，可选 `timeout`、`permission`、`unsupported`、`cancelled`、`error`、`no-progress`、`other`。锁冲突先等同轮写操作结束，参数错误先查调用格式。缺失终止回执不能宣称任务已经停止。

## 为现有台词关联配音

先运行只读 `voice-align <项目> --mode inspect`。检查 `voiceDiagnostics.scanState`、`reasons`、`skippedByReason`、`callSamples`、`nextActions` 及现有绑定。CLI 默认 inspect，MCP 需要 mode。音效和动态调用不能当成已确认的角色语音。

从 `capabilities --summary` 的 `data.voiceAlignment.rule` 和 `examples` 读取本版本格式。静态调用如 `snd("a01")` 且下一行确有对应台词时，可用下面的 script-regex 试配。pattern 的 id 捕获组提供文件名，assetPrefix 和 assetTemplate 限定项目内的相对资源，windowLines 范围 0 到 20。

```json
{"strategy":"script-regex","pattern":"snd\\(\"(?<id>[A-Za-z0-9_]+)\"\\)","assetPrefix":"voice/","assetTemplate":"voice/{id}.wav","windowLines":5}
```

逐条确认时采用 mappings，每条提供 voiceAssetId 和 lineId，或用 sourceScript 与 sourceLine 代替 lineId。替换样例 ID 后保存为 UTF-8 JSON。

```json
{
  "strategy": "mappings",
  "entries": [{ "lineId": "ingest:1", "voiceAssetId": "voice/hello.wav", "evidence": "核对脚本首句调用" }]
}
```

将规则保存为 UTF-8 文件。试配后先核对 `summary`、`samples` 和 `issues`，再执行最后一行。

```powershell
$ruleFile = 'D:\Work\BlueBox\voice-rule.json'
& $BlueBox voice-align $project --mode inspect --quiet | ConvertFrom-Json
& $BlueBox voice-align $project --mode match --rule $ruleFile --quiet | ConvertFrom-Json
$aligned = & $BlueBox voice-align $project --mode match --rule $ruleFile --apply --register --quiet | ConvertFrom-Json
```

MCP 使用 `bluebox_voice_align`，给 `mode: "match"` 传内联 `rule`。核对预览后传 `dryRun: false` 和 `register: true` 应用。记下返回的 `snapshotId`，需要撤销时用 `rollback`。

## 批量跳过、续提和重试

将下段保存为 `批量提取.ps1`。CSV 采用 UTF-8，首行为 `source,output`，后续每行填写一部作品的游戏绝对路径和独立项目绝对路径。运行 `./批量提取.ps1 -BlueBox $BlueBox -List ./games.csv -Mode skip-existing`，需要登记时另加 `-Register`。按逐作结果挑选需要续提或可重试的记录，将模式换为 `resume` 或 `retry-failed`。摘要含本地路径，不应原样发送。

```powershell
#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BlueBox,
    [Parameter(Mandatory)][string]$List,
    [ValidateSet('skip-existing','resume','retry-failed')][string]$Mode='skip-existing',
    [switch]$Register,
    [switch]$NoSemantic
)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$false
$cli=(Get-Item -LiteralPath $BlueBox -ErrorAction Stop).FullName
$jobs=@(Import-Csv -LiteralPath $List -Encoding utf8)
$seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($job in $jobs) {
    if (![IO.Path]::IsPathFullyQualified($job.source) -or ![IO.Path]::IsPathFullyQualified($job.output)) {throw 'source 和 output 均需绝对路径。'}
    if (!$seen.Add([IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($job.output)))) {throw '每个项目需独立的输出目录。'}
}
$rows=foreach ($job in $jobs) {
    $cmd=@('extract',$job.source,'--output',$job.output,"--$Mode",'--quiet')
    if ($Register) {$cmd+='--register'}
    if ($NoSemantic) {$cmd+='--no-semantic'}
    $watch=[Diagnostics.Stopwatch]::StartNew()
    $code=$null
    try {
        $json=& $cli @cmd
        $code=$LASTEXITCODE
        $reply=($json -join [Environment]::NewLine)|ConvertFrom-Json -Depth 100
        if ($reply.command -ne 'extract' -or $reply.exitCode -ne $code) { throw '无法核对进程和 JSON 结果。' }
        $data=$reply.data
        $outcome=if($data.outcome){$data.outcome}else{'error'}
        [pscustomobject]@{source=$job.source;output=$job.output;exitCode=$code;action=$data.action;outcome=$outcome
            reason=$data.reasonCode;reused=$data.execution.reusedAssets;retried=$data.execution.retriedPackages
            gaps=$data.extractionGapCount;pending=$data.execution.pendingStages;registered=$data.registrationStatus.registered
            error=$reply.error.message;elapsedMs=$watch.ElapsedMilliseconds}
    } catch {
        [pscustomobject]@{source=$job.source;output=$job.output;outcome='error';exitCode=$code;error=$_.Exception.Message;elapsedMs=$watch.ElapsedMilliseconds}
    }
}
[pscustomobject]@{mode=$Mode;total=$jobs.Count;completed=@($rows|Where-Object outcome -eq 'completed').Count
    partial=@($rows|Where-Object outcome -eq 'partial').Count;noResult=@($rows|Where-Object outcome -eq 'no-result').Count
    errors=@($rows|Where-Object outcome -eq 'error').Count;projects=@($rows)}|ConvertTo-Json -Depth 8
```

## 同一项目按来源选择提案

例如同一游戏有三个来源。先查看各自的扫描、诊断与验证结果。

- 来源 A 已由官方识别器列出目录，尝试导出后仍为 0 项且没有解释。为 A 留下条目数、尝试状态、错误码和对照结果，提交问题反馈。
- 来源 B 与 A 扩展名相同，但官方库并未命中。确认它属于主体资源后，先查已有本机方案。若为陌生变体，完成本机核验后提交本机引擎提案。
- 来源 C 已确认为配置文件，无需提案。若整个项目的状态却因此误报主体缺失，单独反馈这个状态判断问题。

## 提交本机引擎提案

对机械规则，先执行 `local-engine dry-run <source-package> --proposal <rule.json> --sample-limit 10`，或给 `bluebox_local_engine_dry_run` 传 `sourcePackage`、`proposal`、`sampleLimit`。用 `schemaError.field`、`magicCheck.actualHex` 和 `samples[].error` 调整草稿。`summary.readyForProposal` 为 `true` 后再准备入库或补丁证据。

在 `scan` 或 `diagnose` 读到 `independent-explore` 后，对用户已授权的真实封包做离线格式分析。用 `ingest --strict --summary --source-root <game-dir> --register` 验真已提取的产物，或通过 `patch --register` 补全已有项目。下例假定已入库项目结合 `.bbp` 样本验证了识别线索。把 `proposal` 中的值替换为实际观察到的字节和算法证据。若证据来自补全，在 `proposal.boundSnapshotId` 中加上 `patch.data.snapshotId`。

```jsonl
{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"bluebox_local_engine_propose","arguments":{"sourcePackage":"D:\\Games\\VisualNovel\\images.bbp","project":"D:\\BlueBox\\Projects\\VisualNovel-coex.project","proposal":{"name":"示例图像封包","engineId":"sample-bbp","executionKind":"ai-recipe","extensions":[".bbp"],"magicOffset":0,"magicHex":"4242504B","companionHints":["sample.dll","*.bbp"],"summary":"图像封包的识别线索","algorithmNotes":"按封包目录中的偏移和长度逐条核对 PNG 片段，入库前确认尺寸和可解码性。"}}}}
{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"bluebox_local_engine_list","arguments":{}}}
```

CLI 接收同一个 `proposal` 对象，先将该对象保存为 UTF-8 JSON 文件。

```powershell
$archive = Join-Path $gameRoot 'images.bbp'
$proposed = & $BlueBox local-engine propose $archive --project $project --proposal 'D:\Work\BlueBox\proposal.json' --quiet | ConvertFrom-Json
if (-not $proposed.ok) { throw $proposed.error.message }
$proposed.warnings
$proposed.data.proposal | Select-Object id, lineageId, revision, executionKind, verification
```

为后续「投稿给蓝匣」准备配方时，说明字段禁止本地路径、用户名、凭据和脚本代码块。`companionHints` 仅填单段标识，整条脱敏配方 JSON 控制在 32 KiB 内。提交后检查 CLI 的 `warnings` 或 MCP 的 `result.structuredContent.warnings`。按 `data.submissionPreflight` 的字段、规则和阶段定位预警。有实测依据的更正可复用返回的 `lineageId` 修订草稿；真实识别依据触发公开筛查时保留本机记录。[投稿脱敏格式要求](../SKILL.md#投稿脱敏格式要求)

再次提交同一谱系的草稿时，将返回的 `lineageId` 填入新的 `proposal` 对象。使用返回的最新 `id` 审阅或撤回。CLI 撤回示例为 `local-engine withdraw <id>`。MCP 的 `bluebox_local_engine_withdraw` 接受 `{"id":"待确认提案 ID"}`。已确认谱系的升级也复用其 `lineageId`，由用户确认后启用新修订。

把提案 `id` 和证据交给用户。用户可在「AI 共解 → 本机引擎」或「设置 → 使用说明 → 本机引擎」审阅并点击「确认写入本机引擎库」，也可在交互式终端使用 `local-engine confirm <id>` 启用。随后可在桌面的已收录列表搜索，或用 `local-engine list`、`db query --ext bbp` 核对谱系及修订号。PE 样本的签名锚点和受保护目录边界见 [本机引擎提案](../SKILL.md#本机引擎提案)。

用户希望分享已收录的方案时，点击「提交到发件箱」，审阅明文后点击「移动到发件箱」。此操作只入本地队列，由用户在「设置 → 反馈与改进」查看并点击「立即发送」，或手动运行 `bluebox-cli telemetry flush`。 若服务尚未支持配方回执，或事件编号与成功回执不匹配，原稿继续留在发件箱。确认服务升级后重试同一件，勿再起草。

## 从零产物误登记的报告起草问题反馈

本例反馈零产物仍被登记的软件故障。对未知封包的读取支持另走本机引擎。此问题曾在空设置、独立输出目录及单个 2 MiB 零填充未知封包上复现。使用已保存的真实报告，在报告所在的独立工作目录下新建草稿。先逐项确认事实，缺少依据则停止。若当前版本已返回 `no-result` 并跳过登记，告知用户该次重试已正常处理。

```powershell
$report = 'D:\Work\BlueBox\extract-result.json'
$prepared = & $BlueBox issue-proposal prepare $report --quiet | ConvertFrom-Json
if (-not $prepared.ok) { throw $prepared.error.message }
$facts = $prepared.data.evidence.facts
$facts | Format-Table id, name, value
$expected = @{ assets = '0'; lines = '0'; 'registration.registered' = 'true'; ok = 'true'; exitCode = '2' }
$refs = @($facts | Where-Object { $expected.ContainsKey($_.name) -and $expected[$_.name] -eq $_.value })
if ($prepared.data.evidence.command -ne 'extract' -or $refs.Count -ne $expected.Count) {
    throw '这份报告无法证明本例的误登记，请重新核对事实。'
}
$draft = $prepared.data.template
$draft.title = '未知封包试提取零产物仍登记到资源库'
$draft.category = 'bug'
$draft.reproduction = '使用空设置，对只含一个 2 MiB 零填充未知封包的目录执行提取并请求登记。'
$draft.actual = '资产和台词均为零，命令返回成功并登记，退出码为 2。'
$draft.expected = '保留诊断，跳过普通成果登记。'
$draft.impact = '批处理将诊断误当成可浏览的项目。'
$draft.proposedChange = '根据实际可用产物决定返回状态和登记。'
$draft.acceptance = '零产物时退出 1，资源库无新增。改用可导出一项的 ZIP 时登记一次，重复登记后仍为一项。'
$draft.missingEvidence = '真实作品读取失败的原因需另外核实。'
$draft.evidenceRefs = @($refs.id)
$draftFile = Join-Path (Split-Path -Parent $report) ('issue-' + [guid]::NewGuid().ToString('N') + '.json')
$draft | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $draftFile -Encoding utf8
$saved = & $BlueBox issue-proposal submit $draftFile --quiet | ConvertFrom-Json
if (-not $saved.ok) { throw $saved.error.message }
$saved.data | Select-Object proposalId, revision, status, reviewRequired, sent
& $BlueBox issue-proposal show $saved.data.proposalId --quiet | ConvertFrom-Json
```

仅使用 MCP 时，调用 `bluebox_issue_proposal_prepare`，把报告的 `structuredContent` 整体放入参数 `report`。读取 `result.structuredContent.data.template`，照上例核实并填写字段，再调用 `bluebox_issue_proposal_submit`，参数 `draft` 传填写后的对象。不要传本机文件路径或自行添加审核、投递字段。

通知用户在桌面「AI 共解 → 问题反馈」列表中选择待审稿。用户可修改、延期或驳回。审核时预览收件地址和完整正文，确认后提案直接进入问题反馈发件箱。用户也可离线导出 Markdown 或 JSON。只有用户手动选择发送该提案才会联网。旧收件服务、超时和回执不完整时先核对状态，避免重复起草。问题反馈不随 `telemetry flush` 自动投递。 对本机引擎预检异常，导入 `local-engine propose` 报告，只引用 `submissionPreflight.stage`、`.rule`、`.field` 的安全代码。描述中删除配对码、相对文件路径和其他凭据。

重开会话后先调用 `bluebox_issue_proposal_list`，将选中的 `proposalId` 作为 `id` 传入 `bluebox_issue_proposal_show`。确认状态为 `pending-review`，修改返回的 `data.draft`。调用 `bluebox_issue_proposal_revise` 传入 `id`、刚读到的 `revision` 和完整 `draft`。若修订冲突，先重读，不覆盖用户改动。

## Kirikiri / XP3 发行版只读盘点

先通过 `workspace` 确认工作区，并将 `$gameRoot` 设为用户确认的游戏目录。需要区分发行版或排查 XP3 受阻时，任选 CLI 或 MCP。默认使用包的快速指纹，仅在需要全包 SHA-256 时加 `--hash` 或传 `"hash":true`。

```powershell
$inventory = & $BlueBox kirikiri inspect $gameRoot --quiet --pretty | ConvertFrom-Json
if (-not $inventory.ok) { throw $inventory.error.message }
$inventory.data | Select-Object selectedRoot, resolvedRoot, editionId, sampleManifestSha256, recommendedRoute, trustedRoute, staticCandidateCount, blockedPackages, deferredPackages, approvablePackages, approvableCount, sandboxDiagnostic, guidance
$inventory.data.compatibilityLeads | Select-Object scope, match, stage, testVersion, testedOn, sampleManifestSha256
$inventory.data.packages | Select-Object relativePath, family, directoryReadable, officialProfile, stage, evidence
```

```json
{"jsonrpc":"2.0","id":82,"method":"tools/call","params":{"name":"bluebox_kirikiri_inspect","arguments":{"sourceRoot":"D:\\Games\\VisualNovel","hash":false}}}
```

先以 `trustedRoute` 区分 `normal-readonly`、`sandbox-eligible` 和 `review-required`。`staticCandidateCount` 合计受阻和待核项。`deferredPackages` 在提取时核验，不因大文件推断加密。`approvableCount` 与 `approvablePackages` 只列可申请的范围，还要等桌面确认与授权。缺少新字段时再看旧版 `recommendedRoute`。`normal-readonly` 继续普通扫描与提取。`co-extract-candidate` 先核对受阻包和阶段证据。`incomplete-or-ambiguous` 先查入口、缺包及损坏。盘点不执行游戏代码，不触发授权弹窗，不替代提取或验真。兼容性资料只提供线索，盲测时跳过。盘点不生成回执，如确需归档，可在 CLI 显式指定样本目录外的 `--output-json`。

将 `sampleManifestSha256` 同 `compatibilityLeads[]` 的清单摘要对照，标注 `scope`、`match`、`stage`、`testVersion` 和 `testedOn`。即使 `manifest-match` 也只证明静态清单匹配，未验证文件内容。`title-lead` 仅供定位可核对的历史记录。同名不同发行版各自核验，使用本次扫描与提取结果。

## 按需查工具与兼容性资料

```powershell
$hits = & $BlueBox tool-library search --query '语音对齐' --limit 5 --quiet | ConvertFrom-Json
$hits.data.items | Select-Object id, source, summary, revision, reasons
& $BlueBox tool-library get voice-align --quiet | ConvertFrom-Json
& $BlueBox compatibility search --query 'BISHOP' --quiet | ConvertFrom-Json
```

仅获取必要的单项详情。下面展示 MCP 的查询和本机保存参数，第二条会新建示例记录，未获准写入时仅查阅示例。

```jsonl
{"jsonrpc":"2.0","id":501,"method":"tools/call","params":{"name":"bluebox_tool_search","arguments":{"query":"语音对齐","limit":5},"_meta":{"progressToken":"audio-lookup"}}}
{"jsonrpc":"2.0","id":502,"method":"tools/call","params":{"name":"bluebox_tool_manage","arguments":{"action":"save","id":"sample-audio-notes","expectedRevision":0,"tool":{"id":"sample-audio-notes","name":"语音标识示例","category":"audio","summary":"展示字段用的空白模板","runtime":"python","usage":"仅供查阅","tags":["语音"],"extensions":[".ogg"],"magicHints":[],"engineHints":[],"dependencies":[]},"script":"# Example only"}}}
```

保存真实工具时记录实际用途、依赖和验真范围。`bluebox_tool_search` 至少传一项查询或筛选条件。仅想按来源浏览时使用 `bluebox_tool_list`。新建时 `expectedRevision=0`，`id` 与 `tool.id` 一致，限 1 到 64 位小写字母、数字或短横线，不能以短横线开头或使用设备名。更新先读最新修订号。删除或恢复只传 `id`、正整数 `expectedRevision` 和 `action`（`delete` 或 `restore-backup`）。遇到并发修订或磁盘副本冲突，先读取当前修订，核对保留的冲突副本，不强制覆盖。

以已保存的 `sample-audio-notes` 为例，确认实际脚本可公开后再走私审。上面的占位示例只展示字段，不要提交给审核方。

1. 在「AI 共解 → 工具库」打开本机工具，核对名称、修订、用途、依赖与源码。「导出工具」可先保存本机副本，官方条目只供查看。
2. 点「预览投稿」，逐行确认发出内容，不得包含凭据、个人路径或游戏数据。取消则不入队。整件超过 32 KiB 时可离线导出，精简后需要重新审阅。
3. 用户点击「确认加入发件箱」，仅保存这一修订的副本。打开「工具投稿发件箱」，选择该记录，核对预览后点「发送选中投稿」。自动投递、批量发送与导出线索包均不会包含工具源码。
4. 收件端没有私审能力、网络中断或回执不匹配时保留原件，允许「离线导出」。核对服务状态后重试同一条。收到私审回执只表示已收件。
5. 放弃待发副本时点击「删除选中」。修订本机工具后请先删除过期投稿，重新预览和确认新版本。「删除工具」只影响本机工具和备份，不能撤回已发内容。

提交任务结果时逐项写明实际程序和版本、样本范围、配对与授权状态、所选包和预算、关键步骤与进度、终态回执、建库与登记结果。重开项目复核 CG 来源与剩余队列、剧本来源与说话人、语音覆盖与实播样本。未实测项列为待核，不写配对码。

### 按任务选择探测范围

下面的示例假定已经通过 inspect 确认程序附加区，并且目标是核实音频。改用自己的文件路径。普通数据包使用 head。不要对无关项目机械运行整套命令。

```powershell
$scan = & $BlueBox probe $payload --mode signatures --anchor pe-overlay --types 'OGG,WAV' --total-bytes 134217728 --max-hits 256 --quiet | ConvertFrom-Json
if ($scan.ok -and $scan.data.totalHits -gt 0) {
    & $BlueBox probe $payload --mode audio --offset $scan.data.hits[0].offset --source-id $scan.data.sourceId --quiet
}
```

单个起点通过只证明该样本。已有原样文件和清单时，再用 `probe <staging> --mode ranges --source-root <game>` 批量对照，核对不同、未声明、不适用与缺失项。将第一份执行回执保留到独立证据目录，复测另存。若需要提交 AI 配方，使用 `local-engine preflight --recipe-kind ai-recipe` 获取模板，加 `--proposal <file>` 核对字段和缺口，保留独立复现状态。

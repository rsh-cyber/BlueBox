# 实战流程

新任务先查 `workspace` 或 `bluebox_workspace`。没有明确的游戏目录或已有项目时，必须先询问用户要处理哪部作品，可用返回的 `data.projects` 提供候选。等到目标明确后再扫描它。正式项目默认使用 `data.outputBase` 下的独立子目录，写入类操作带 `--register` 或 `register: true`。

## 通过 MCP 与桌面端共解

在桌面「AI 共解」页选择「复制 MCP 配置 JSON」，把 `mcpServers.bluebox` 配置合入客户端。`command` 指向和桌面端同一发行目录里的 `bluebox-cli.exe`，`args` 为 `["--mcp"]`。客户端发送 `initialize`，再发送 `notifications/initialized`。`tools/list` 列出 13 个工具，`resources/read` 可读取 [7 个只读资源](../SKILL.md#mcp-接入)，包括 `bluebox://workspace`。

在游戏目录或暂存目录已获确认后，用第一条响应的 `result.structuredContent.data.outputBase` 组合新项目路径。以下示例假定该字段为 `D:\BlueBox\Projects`，且已在暂存目录准备入库清单。逐行传输时每个 JSON 报文独占一行。

```json
{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"bluebox_workspace","arguments":{}}}
{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"bluebox_ingest","arguments":{"stagedDir":"D:\\Work\\BlueBox\\staged","output":"D:\\BlueBox\\Projects\\VisualNovel.project","register":true}}}
```

读取 `result.structuredContent`。如果 `bluebox_diagnose` 返回可分派缺口，按 `recommendedActions` 与 `classification.clusters` 抽样核对用途、文件头和脚本引用。将已证实的改动及 `provenance` 写入独立补丁目录中的清单，再调用 `bluebox_patch`。处理完后重新诊断并确认登记。

```json
{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"bluebox_diagnose","arguments":{"project":"D:\\BlueBox\\Projects\\VisualNovel.project"}}}
{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"bluebox_patch","arguments":{"project":"D:\\BlueBox\\Projects\\VisualNovel.project","patch":"D:\\Work\\BlueBox\\patch-input","register":true}}}
```

`register: true` 默认登记到同一便携发行目录的资源库。用户可点击「刷新列表」找到结果。隔离验收才给工作区查询和写入命令传同一临时 `settingsPath`。用户需要回滚时，MCP 可调用 `bluebox_rollback`，传 `project`、`snapshot` 和 `register: true`。回滚到较早快照也会回退之后的补丁。出现取消或中断时，先重新诊断和核对快照再继续写入。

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
$entrances = @($scan.data.entrances | Where-Object canStart)
$entrances | Format-Table index, title, engineId, estimatedEntries
if ($entrances.Count -ne 1) { throw '请确认所选作品的可用入口后再提取。' }
$result = & $BlueBox extract $gameRoot --entrance $entrances[0].index --output $projectRoot --register --quiet | ConvertFrom-Json
if (-not $result.ok) { throw $result.error.message }
$result.data.registration

$diagnosis = & $BlueBox diagnose $projectRoot --sample-limit 8 --quiet | ConvertFrom-Json
if (-not $diagnosis.ok) { throw $diagnosis.error.message }
$diagnosis.data.recommendedActions
$diagnosis.data.classification.clusters
```

对退出码 `2`，从 JSON 读取待核项和证据。先用群组的代表路径抽样。可复核的目录规则写入项目级 `organize-rules.json` 并重整。具体资产、台词或配音补全写入带来源的补丁清单。再次诊断后交代已解决的项目和仍缺的依据。整个过程可直接用 stdout JSON，无需为诊断创建报告文件或重复扫描索引。

做可重复的纯规则对照时，在 `extract` 上追加 `--no-semantic`，用返回的 `data.semanticMatching` 确认本次跳过 E5 候选检索。

## 解码已获取的专用文件

```powershell
$payload = 'D:\Work\BlueBox\staged\portrait.psb'
$decoded = 'D:\Work\BlueBox\decoded\portrait'
& $BlueBox --pretty inspect $payload --hash
& $BlueBox --pretty db query --ext psb --magic '50 53 42 00'
& $BlueBox --pretty decode $payload --format auto --output $decoded
```

PSB 产物包括已提取的图集，可能还包括模型元数据、可视化模型文件和默认姿态预览。逐项核对返回的相对路径、字节数和 SHA-256。对扫描识别为 LZ4 帧的 PSB，改用 `db query --ext psb --magic 04224D18` 核对外包，再保留同一条 `decode` 命令。

项目整理完成后可以再次生成诊断。需要重跑文本解析时使用 `organize` 的 `--parse-text`。

```powershell
& $BlueBox organize $projectRoot --parse-text --register --quiet | ConvertFrom-Json
& $BlueBox diagnose $projectRoot --quiet | ConvertFrom-Json
```

## 入库、补全与回滚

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

```powershell
$context = & $BlueBox workspace --quiet | ConvertFrom-Json
if (-not $context.ok) { throw $context.error.message }
$staged = 'D:\Work\BlueBox\staged' # 已确认的只读暂存目录
$patchInput = 'D:\Work\BlueBox\patch-input'
$project = Join-Path $context.data.outputBase 'VisualNovel-coex.project'

$import = & $BlueBox ingest $staged --output $project --register --quiet | ConvertFrom-Json
if (-not $import.ok) { throw $import.error.message }
$diagnosis = & $BlueBox diagnose $project --quiet | ConvertFrom-Json
$diagnosis.data.recommendedActions

# 仅在完成抽样核对且补丁清单已备好后执行。
$patch = & $BlueBox patch $project --patch $patchInput --register --quiet | ConvertFrom-Json
if (-not $patch.ok) { throw $patch.error.message }
& $BlueBox diagnose $project --quiet | ConvertFrom-Json
```

确认需要回滚时使用保存的 `snapshotId`。

```powershell
& $BlueBox rollback $project --snapshot $patch.data.snapshotId --register --quiet | ConvertFrom-Json
```

用诊断信封核实可读文件、有效分类和模型，按需要查看台词索引对应的原文、说话人和 `voiceStatus`。回滚保存的编辑或索引可从 `warnings` 与 `preservedMetadata` 查到。

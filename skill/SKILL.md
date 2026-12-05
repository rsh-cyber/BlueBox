---
name: bluebox
description: Use for BlueBox visual novel archive identification, extraction, decoding, layered organization rules, and verified ingest, patch, or rollback of co-extracted material. 用于蓝匣共解、Galgame 封包和媒体识别、解包整理、外部资源验真入库、补全和回滚。
---

# 蓝匣共解 BlueBox

在发布包内，`bluebox-cli.exe` 位于本技能目录的上一级，与 `BlueBox.exe` 同级。PowerShell 中把 `$skillDirectory` 设为本文件所在目录，再运行 `$BlueBox = Join-Path (Split-Path -Parent $skillDirectory) 'bluebox-cli.exe'`。调用带空格的路径时使用 `& $BlueBox`。

## 开工与交付

1. **先查工作区。** 调用 `workspace` 或 `bluebox_workspace`，从 `data.outputBase` 和 `data.projects` 取得输出位置和已有项目。`outputBaseConfigured` 为 `false` 时，返回的是便携建议目录。工作区查询只读取设置和登记项目。
2. **确认唯一目标。** 用户未明确指定游戏目录或已有项目时，必须先询问用户要处理哪部作品。可列出工作区中与请求有关的已有项目。收到明确目标前，禁止遍历磁盘、扫描游戏根目录或自行挑选作品。用户从 WPF 分享了明确的当前作品路径时，按该路径处理。
3. **把结果登记进用户的库。** 对新项目，默认在 `data.outputBase` 下为作品创建独立子目录，避免占用其他项目。已有项目的补全和重整直接作用于已确认的项目。正式的 `extract`、`ingest`、`patch`、`rollback`、`organize` 默认带 `--register`，MCP 传 `register: true`。仅隔离验收使用临时路径和 `--settings-path`。核对 `data.registration.registered`，用户可在桌面资源库点「刷新列表」。
4. **把有证据的缺口处理完。** 读取 `diagnose` 的 `recommendedActions` 和 `classification.clusters`，针对选定项目抽样确认目录用途、文件头、脚本指令和角色声明。对可证的个别资产或文案用带 `provenance` 的 `patch`，反复出现的项目内分类用项目级 `organize-rules.json` 后执行 `organize --register`。再诊断，交代已补齐的项目和仍缺的证据。缺乏可靠依据或涉及商业保护的内容保留待核。
5. **直接读取 stdout JSON。** 先消费 CLI 信封或 MCP 的 `structuredContent`，只为具体缺口读取代表文件或对应索引行。常规一次性提取无需重型计划文档、重复扫描 JSONL 的自写脚本或额外诊断报告。确需 `--output-json` 时，选择输入与项目目录之外的路径。

## MCP 接入

在桌面端「AI 共解」页复制 MCP 配置 JSON，或在支持 MCP 的客户端填写同样的本地进程配置。使用实际发行目录的绝对路径。

```json
{
  "mcpServers": {
    "bluebox": {
      "command": "D:\\Apps\\BlueBox\\BlueBox-0.5.27-win-x64\\bluebox-cli.exe",
      "args": ["--mcp"]
    }
  }
}
```

客户端通过 stdin/stdout 启动和调用蓝匣。推荐逐行 UTF-8 JSON-RPC，兼容 `Content-Length` 帧。连接和调用均使用本地进程，不需要监听端口。服务端支持协商 `2024-11-05`、`2025-06-18`、`2025-11-25`，收到其他版本时返回 `2025-11-25`。以 `tools/list` 列出的参数类型为准。`tools/call` 返回的 `structuredContent` 是蓝匣 JSON 信封，`content` 同时提供其 JSON 文本。`exitCode: 2` 表示完成并有待核项，仍为 `ok: true`。先检查 `warnings`，再决定后续操作。

`tools/list` 提供 13 个工具。

| MCP 工具 | 用途 |
| --- | --- |
| `bluebox_capabilities` | 查询版本、读取和整理能力、E5 状态及 MCP 自描述 |
| `bluebox_workspace` | 只读查询输出位置、整理规则位置和已登记项目。可选 `settingsPath` 供隔离验收使用 |
| `bluebox_db_query` | 按引擎、扩展名、魔数查询公开格式库 |
| `bluebox_rules_export` | 导出规则契约及指定项目的生效规则 |
| `bluebox_inspect` | 只读体检文件或目录 |
| `bluebox_scan` | 扫描项目入口和封包 |
| `bluebox_extract` | 按入口提取并整理到独立项目目录 |
| `bluebox_decode` | 解码一个已获授权的专用格式文件 |
| `bluebox_diagnose` | 查询当前项目、缺口及建议后续动作 |
| `bluebox_organize` | 重跑指定项目整理 |
| `bluebox_ingest` | 校验暂存媒体、文案见证和音轨，生成原生项目 |
| `bluebox_patch` | 按清单增量补全，记录快照 |
| `bluebox_rollback` | 通过校验后的快照恢复项目 |

`resources/list` 提供以下 7 个只读资源。

- `bluebox://skill/SKILL.md` 蓝匣共解指引。
- `bluebox://skill/references/organize_rules.md` 声明式整理规则。
- `bluebox://skill/references/project_schema.md` 项目结构和字段。
- `bluebox://skill/examples/workflows.md` CLI 与 MCP 操作示例。
- `bluebox://capabilities` 当前版本能力和工具列表。
- `bluebox://rules/effective` 便携级与内置规则的有效契约。如果需要项目级规则，使用 `bluebox_rules_export` 的 `project` 参数。
- `bluebox://workspace` 当前发行目录默认设置的工作区上下文。

## 共解流程

新作品用 `scan` 的 `data.entrances` 核对可启动入口，再向上述独立目录执行 `extract --register`。如需进一步辨认某个格式，再用 `inspect` 和 `db query` 按文件头与引擎缩小范围。带源排除或读取器计划时，在扫描与提取使用同一份参数。

已有项目从 `diagnose` 开始。封包可读而文案缺失时，核对编译态脚本与实际解析入口。具名覆盖不足时，核对角色声明、独立名单和脚本引用。对已授权的外部暂存素材可用 `ingest --register` 创建新项目。补全后保存快照 ID，供用户需要时回滚。

检查译文覆盖时，读取 `data.dialogue.translatedLines` 和 `data.dialogue.translationLanguages`。前者统计带译文的条目，后者按规范语种分别计数。同一条目可计入多个语种，仍需核对原句的条目另见 `unalignedTranslations`。官方内嵌多语项目可在「翻译文本」切换语言，并在整理结果查看逐句对照。带外挂补丁的 Kirikiri 项目在「汉化版文本」查看对照和待核文本。界面译文归入「界面文案」。

桌面原文列表可使用辅助翻译。用户主动配置翻译接口并点击翻译时，蓝匣才会发出翻译请求。辅助译文另存到项目的 `文本/辅助翻译.jsonl`，供原文列表重开查看。

调用示例见 [实战流程](examples/workflows.md)。读项目清单、索引或原始台词前查看 [项目文件与字段](references/project_schema.md)。使用 `rules export` 对照 [整理规则与目录](references/organize_rules.md)。

## 命令

| 命令 | 参数与用途 |
| --- | --- |
| `capabilities` | 版本、读取器、原子解码器、剧本解析器、Meta、动态立绘、分类、策略链状态、E5 嵌入及外置配置加载计数 |
| `workspace [--settings-path <path>]` | 只读查询 `outputBase`、配置状态、便携规则和已有资源库。临时设置路径供隔离验收 |
| `db query [--engine <id>] [--ext <.ext>] [--magic <hex>] [--stats]` | 过滤公开格式知识。引擎 ID 与扩展名忽略大小写，扩展名前的点可省略。魔数为文件头的 1–16 字节，可带 `0x`，字节之间可以有空格。多个过滤条件取交集 |
| `inspect <path> [--max-files <n>] [--depth <d>] [--hash]` | 只读检查文件或目录。`--hash` 为单文件计算 SHA-256。目录默认上限 20,000 个文件、深度 10，文件数最多 200,000，深度范围为 0–10 |
| `scan <game-dir> [--exclude-source-list <json>] [--reader-plan <json>]` | 检查候选入口、封包结构与可读条目 |
| `extract <game-dir> --output <proj-dir> [--no-compose] [--no-semantic] [--entrance <index>] [--exclude-source-list <json>] [--reader-plan <json>] [--rules <path>]` | 向项目目录提取并整理。用 `scan` 的入口索引指定入口。`--no-compose` 跳过项目立绘合成。`--no-semantic` 跳过 E5 候选检索 |
| `decode <input-file> --output <out-dir-or-file> [--format auto\|png\|tlg\|pgd\|g00\|psb\|nwa\|fsb5\|webp]` | 按文件头或显式格式验证与解码。PNG 保留原件字节，含有效的 8 字节对齐零填充。PSB 输出需要目录。已验证的场景含 MDF 包装时也以 `.scn` 原件输出，E-mote 可输出多个文件 |
| `diagnose <project-dir> [--sample-limit <n>]` | 输出缺口汇总、各组代表路径和后续处理动作。每组样本默认为 5，范围为 0–100 |
| `organize <project-dir> [--parse-text] [--rules <path>]` | 用生效规则重跑整理。`--parse-text` 适用于可由原生脚本重新生成台词的项目。含外部补全文案的项目保留已登记的行并报告待核提示 |
| `rules export [--rules <path>] [--project <dir>]` | 导出内置规则、有效分类、规则格式、来源和诊断 |
| `ingest <staged-dir> --output <project-dir> [--manifest <path>] [--title <name>] [--engine <name>] [--source-root <dir>] [--rules <path>] [--save-rules] [--no-decode]` | 读取外部暂存文件并生成原生项目。自动探测暂存根目录的 `ingest-manifest.json`。保存项目规则需要显式 `--rules` |
| `patch <project-dir> --patch <manifest-or-dir> [--rules <path>] [--no-decode]` | 校验、快照并增量加入新资产、分类和台词。目录参数读取其 `patch-manifest.json` |
| `rollback <project-dir> [--snapshot <id>]` | 恢复最近一次快照。给出旧 ID 时恢复到该补丁之前，包含其后应用的补丁。保留经编辑的文件 |

`db query` 在 `data.formats` 返回格式 ID、归属引擎、扩展名提示、可用操作和已知魔数。`signatures[].parts` 中的 `offset` 与 `hex` 标出签名的各固定字节区间。短前缀可能匹配多个格式。没有固定魔数的格式可由引擎、扩展名或实际结构核验。 `--stats` 提供结果计数与 XP3 配置加载统计。

提取与整理策略按规则运行。`capabilities.data.strategyModel` 报告 Qwen3.5-2B 策略链移除状态，`capabilities.data.embedding` 报告 E5 模型文件状态。提取默认可用 E5 为待核中日译文检索候选原句，候选仍须人工核对。用 `extract --no-semantic` 禁用这一步。进程首次使用 E5 时核对模型文件指纹。

`--exclude-source-list` 指向 UTF-8 JSON 路径数组，例如 `["data/patch.ypf"]`。路径应严格位于选定的输入根目录下。`--reader-plan` 指向 JSON 对象，例如 `{"data.xp3":"xp3"}`，键为相对来源路径，值取对应试读记录的 `reader` 或已支持的读取器标识。已登记的试读标签见 `capabilities.data.readerPlanIds`。带排除项的提取适用于可验证清单的 YU-RIS 来源，输出目录须为空。其他引擎可先做带排除项的扫描。

`--register` 默认登记到发布包的 `Data/settings.json`，登记与桌面的库写入共享跨进程锁。隔离验收给出独立的临时 `--settings-path`，并让 `workspace` 查询同一路径。查看 `data.registration` 和 `warnings` 确认登记结果。

`--pretty` 缩进 JSON。`--quiet` 关闭标准错误上的进度和辅助日志。`--output-json <file>` 另将 JSON 写入指定路径。已有内容不同的报告保留原样。单次 CLI 命令输出一个无 BOM 的 UTF-8 JSON 信封。MCP 模式的 stdout 只承载 JSON-RPC 报文。

```json
{
  "schemaVersion": 1,
  "command": "diagnose",
  "ok": true,
  "exitCode": 0,
  "data": {},
  "warnings": [],
  "error": null
}
```

| 退出码 | 含义 |
| --- | --- |
| `0` | 完全成功 |
| `1` | 参数或输入路径错误，`ok` 为 `false` |
| `2` | 已完成并有待核项，`ok` 为 `true`。先读取 `data` 和 `warnings` |
| `3` | 运行时、I/O 或格式异常，`ok` 为 `false`。查看 `error` |

## 来源与输出

仅处理有权限读取的内容。游戏目录作为只读输入，游戏 EXE、DLL 仅用于读取相关的文件结构或元数据。解码范围为公开格式与现有读取器支持的结构。保留商业保护或未知变体的诊断证据，跳过需要绕过保护或提取密钥的操作。

把新项目、解码结果和命令报告放在独立的输出位置。路径须留在对应的授权目录范围内，重解析点、路径穿越或越界的引用会被拒绝。将封包目录可读、载荷导出与文本解析作为独立验收项。编译态脚本、说话人和已核验配音均需用各自的证据确认。

外部入库与补全只读取暂存的原始字节和清单。蓝匣用文件结构及指纹核验媒体、用可读脚本见证文案、用项目内唯一且已核验的音轨建立关联。提供的文件名、分类和说明是待核提示。无法验证的媒体或音轨在 `warnings` 和项目诊断中体现。

`ingest` 和 `patch` 可绑定通过核验的 Ogg/Opus、Ogg/Vorbis 和 WAV 音轨。Ogg/Opus 核验单个完整逻辑流的页结构、CRC、`OpusHead`、`OpusTags`、音频包和 SHA-256。入库清单的台词使用 `voiceRelativePath` 指向暂存音轨。补丁可用 `voiceAssetId` 关联项目音轨，或在新增台词中用 `voiceRelativePath` 引用同次补丁新增的音轨。试听和输出时重新核验关联的字节与指纹。

外部项目的视频按本地采样索引核验。分段容器、外部媒体引用及校验失败的文件保留原件和诊断。有效的编译态 PSB `.scn` 保留为剧本资产。提交外部台词清单时，提供能核对行号及原文的可读脚本。继续处理已入库或有活动补丁的项目时使用 `patch` 或 `organize`。需要原生提取时选择新项目目录。

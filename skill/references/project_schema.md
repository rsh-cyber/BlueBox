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

整理报告和衍生索引由工作流生成。对整理结果的编辑由校验值约束，重跑整理时可能保留旧文件并在报告中标记。复查缺口时优先使用 `diagnose`，需要具体行或资产来源时再查相应索引。

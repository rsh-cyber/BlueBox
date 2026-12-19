# BlueBox Telemetry Relay (Cloudflare Worker)

中转服务用于接收蓝匣（BlueBox）客户端经用户同意后匿名发送的脱敏技术线索、手动投稿的本机引擎方案及问题提案，在服务端做体积、Schema、二次脱敏、匿名 IP 限流与同指纹去重聚合后，使用最小权限服务端 Secret `GITHUB_TOKEN` 自动写入私有收集仓 `rsh-cyber/BlueBox-Telemetry` 的 Issues。

## 端点与契约

- `GET /health` 返回服务状态、`schemaVersion`、`supportedKinds`、`repo`、`githubConfigured` 和 `kvConfigured`，不返回密钥。只有仓库、密钥和 KV 绑定都已配置时才返回 `ok=true`。该检查不写入 GitHub，也无法证明令牌仍有写权限。
- `POST /v1/events`：接收单条脱敏事件 JSON（上限 32 KiB，UTF-8，`Content-Type: application/json`）：
  - `schemaVersion`: `1`
  - `eventId` 为 32 位 hex 或 UUID，旧四类事件 7 天幂等去重。工具投稿使用内容指纹前 32 位 hex。
  - `kind`: `"unknown-engine"` | `"extract-failure"` | `"local-engine-recipe"` | `"issue-proposal"` | `"community-tool"`
  - `submissionMode` 可取 `"auto"` 或 `"manual"`。旧三类事件兼容省略此字段的客户端，问题提案和工具投稿强制 `"manual"`。
  - `appVersion`: SemVer 字符串（如 `"1.1.0"`）
  - `osVersion`: 操作系统主版本（如 `"Windows 10.0.22631"`）
  - `createdUtc`: ISO-8601 UTC 时间戳
  - `fingerprintHash`: 64 位 SHA-256 hex（同指纹合并到同一条 Issue，里程碑次数 `5/10/25/50/100/...` 或新版本首次出现时补汇总评论）
  - `payload`: 脱敏技术数据对象
  - `userNote`: 可选用户手动附言（≤ 500 字符，同样受敏感路径与密钥过滤）

## 本机工具私密投稿

工具投稿单独进入现有 KV 的 `review:community-tool:v1:` 前缀，由具备该命名空间读取权限的维护者在私有控制台按键名审核。默认保留 30 天。此通道不向 GitHub 创建 Issue 或评论，不发送邮件，不提供公共下载接口，不执行脚本，不自动收入官方工具库。禁止将该 KV 绑定到对外提供原始值查询的服务。请按不可信纯文本检查投稿来源、内容、许可与验证记录，再单独决定是否收录。

1. 用户先在工具库核对当前修订和全部明文。变更后需重新预览。工具正文包含 ID、修订号、名称、分类、用途、运行环境、用法、测试说明、脚本和依赖。服务端与客户端都禁止额外附件，拒绝常见本机路径、令牌和二进制特征。自动筛查无法识别所有私有文本，发送前需核查脚本内容。超过 32 KiB 的完整信封仅支持离线导出。
2. 用户确认后本机保存在 `Data/community-tool-posts`，与普通线索的目录和状态隔离。启动、自动收集、普通批量发送及诊断包导出均不包含脚本。发件箱中逐条确认地址与正文并手动发送。客户端首先检查同源 `GET /health`，只有声明 `privateToolReview=true` 且 `supportedKinds` 包含 `community-tool` 才会提交正文。支持 `/v1/events`，不接受查询参数。旧收件端不会收到脚本。
3. 服务端只接受 `submissionMode=manual`。对种类、固定顺序的字段及依赖列表以 NUL 分隔的 UTF-8 文本重新计算 SHA-256，要求指纹和取其前 32 位的事件 ID 均匹配。指纹直接作为审核记录键名后缀。重复重试指向同一条记录。KV 跨实例可见性有延迟，两个并发请求可能都返回首次受理，但存储键相同。
4. 客户端仅接受 `ok=true`、`review=private`、匹配的事件 ID 及 `accepted` 或 `deduplicated` 回执。故障或不兼容时保留本地内容，等待用户手动重试、单独离线导出或删除。回执仅表示已送达，删除本地记录不会撤回服务端已接收的副本。

## 问题提案

桌面端在本地展示收件地址和完整正文，用户确认审核后提案直接进入发件箱，全程离线。提案单独保存在 `Data/issue-proposals/outbox`，常规遥测发送不会读取它。用户选择发送某条提案后，客户端先在预览所示的 HTTPS 目标检查 `/health`。旧服务没有声明 `issue-proposal` 或尚未配置收件仓时，客户端保留本地稿件，可离线导出。发送前后均不跟随重定向。

`payload` 只接受 `schemaVersion=1`、`proposalId`、`revision`、`evidence` 和 `draft`。`evidence` 保存故障版本、命令、来源、事实编号及缺失项。`draft` 记录类别、简述、复现步骤、实际结果、预期结果、影响、整改目标、验收、推断、待验证项和引用编号。顶层 `appVersion` 表示发送版本。提案不接受额外附言、原始日志、文件内容或路径。服务端核对字段白名单、敏感文本和证据引用。整个 UTF-8 信封最多 32 KiB、8 层、500 个节点。

新指纹创建私有 Issue，同一指纹下不同投递追加完整的纯文本补充评论。只有 `ok=true`、`status` 为 `created`、`aggregated` 或 `deduplicated` 且 `issueNumber` 为正整数才确认收件。确认只表示送达。建单未返回有效编号、评论失败或缺少有效评论编号均返回 502，限流返回 429 和 `Retry-After`，客户端保留原始字节供手动重试。缺失回执时请沿用原 `eventId`。已有回执对应的内容发生变化时返回 409。

同一 Worker 实例按事件编号及指纹串行处理，KV 的事件回执保留 7 天。跨实例并发、GitHub 已写入而 KV 保存失败或超过去重期的重试仍可能产生重复记录。维护者可按正文中的事件编号核对。测试只使用本地 KV 与模拟 GitHub，正式部署和真实收件需要单独验收。

## 问题提案的收件格式

新建 Issue 的标题包含类别、操作、故障版本、问题简述和短指纹。同一指纹的补充评论使用同一套正文，旧 Issue 的标题保持原样。邮件通知的外层主题、发件人和样式由 GitHub 决定。

- 先列实际结果与影响，再列提取报告或常规命令的诊断事实。保留 `E1` 等编号以核对原始字段。扫描未尝试导出时，摘要隐藏导出计数，索引仍保留原值。
- 分开描述主体缺口、辅助来源、未知来源、归档缺口、受保护条目分布、资源分类和抽验。资源记录数、目录项、抽验通过数及实际可用的产物各自独立。没有报告的分类不按零计。明细截断时不从保留行反推总计。
- 填写复现条件、同输入对照、建议改动和通过条件。单列未证实推断和待补证据。故障版本来自报告，发送端版本、系统与预览时间只反映创建信封的环境。
- 仍采用 `schemaVersion=1`。新版 `GET /health` 声明 `issueEvidenceVersion=2`。新增固定分类计数、抽验和警告状态，按容器与受保护资源各保留至多三组白名单扩展名。每份投递最多 64 条事实，正文不包含原始警告、条目名称、文件头或自定义分类名。
- 先更新 Worker，再更新客户端与 Skill。旧客户端原稿仍可投递。扩展事实遇旧服务时客户端只发健康检查并保留原稿，可离线导出或升级服务后手动重试。审核、发件箱签章和回执规则保持不变。

## 生产更新与回滚

1. 用 `wrangler deployments status --json` 记录当前版本和流量分配。用 `wrangler versions view <版本号> --json` 核对收件仓、密钥名称和 KV 命名空间。保留旧版本用于回滚。
2. 单测通过后运行 `wrangler versions upload --no-bundle --keep-vars --dry-run`。移除 `--dry-run` 上传候选版本，核对新旧绑定并再次确认生产版本未变化。此流程沿用原有域名和路由。
3. 用 `wrangler versions deploy <新版本号>@100% -y` 切换流量。检查自定义域名和 workers.dev 的 `/health`、五种事件能力和绑定状态。若检查失败，按原流量分配重新部署旧版本。真实提案由用户手动发送，问题提案检查正整数 Issue 编号，工具投稿检查私密审核回执。

## 本地单元测试

```powershell
& "D:\New Folder\node.exe" --test infra\telemetry-worker\test\*.mjs
```

## Secret 配置（仅需一次性在 Cloudflare 控制台操作）

1. 打开 Cloudflare Dashboard → **Workers & Pages** → **`bluebox-telemetry`** → **Settings** → **Variables and Secrets**；
2. 点击 **Add** → Type 选 **`Secret`**；
3. Name 填 **`GITHUB_TOKEN`**，Value 粘贴仅授权给私有仓 `rsh-cyber/BlueBox-Telemetry`（`Issues: Read and write`）的 Fine-grained PAT，点击 **Deploy / Save**；
4. 访问 `https://bluebox-telemetry.bluebox-rsh.workers.dev/health`，确认返回 `"githubConfigured": true`。

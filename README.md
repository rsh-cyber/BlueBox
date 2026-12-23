<div align="center">

# 蓝匣 · BlueBox

**开源 Galgame 解包、AI 共解、自动整理、剧情配音预览与离线翻译工具箱**

[![Release](https://img.shields.io/github/v/release/rsh-cyber/BlueBox?label=最新版本&color=2563EB)](https://github.com/rsh-cyber/BlueBox/releases/latest)
[![CI](https://github.com/rsh-cyber/BlueBox/actions/workflows/ci.yml/badge.svg)](https://github.com/rsh-cyber/BlueBox/actions/workflows/ci.yml)
[![Plugins](https://img.shields.io/badge/插件仓库-BlueBox--Plugins-0EA5E9)](https://github.com/rsh-cyber/BlueBox-Plugins)
[![License: MIT](https://img.shields.io/badge/License-MIT-16A34A.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/平台-Windows%2010%2F11%20x64-0078D6)](#3-分钟快速上手)
[![.NET 10](https://img.shields.io/badge/.NET-10.0%20WPF-512BD4)](#从源码构建)

[立即下载](https://github.com/rsh-cyber/BlueBox/releases/latest) · [AI 共解（核心）](#核心能力ai-共解工作台) · [主要功能](#其他主要功能) · [插件市场](#3-插件市场与自制插件) · [3 分钟上手](#3-分钟快速上手) · [常见问题](#常见问题) · [从源码构建](#从源码构建)

<br />

<img src="docs/screenshots/01-library-preview.jpg" alt="蓝匣资源库与图片预览界面" width="900" />

</div>

---

## 为什么做「蓝匣」？

说起来，之前做这玩意的理由是嫌找配音资源太麻烦了来着。想找几句角色语音或者存几张 CG，每次都要折腾不同的解包工具，解出来还得自己一个个整理，后来干脆自己做了这个工具。

自己用ai做的解包工具，里头包含了 AI 辅助的解包模式，应该面对目前市面上的大众一些的 gal 都没啥问题了（含商业加密且没有流传加密方法的可能需要暴力解包），对一些小众猎奇魔器（比如《女体狂乱》（狗头））也做了适配。

平时用起来主要包含这几块功能：

- **AI 共解与加密沙箱（核心能力）**：把你手头在用的 AI 助手（Codex、Claude Code、Antigravity、Cursor 等）通过内置 CLI / MCP 接进蓝匣。遇到内置解析器读不出的封包时，可以走常规 AI 共解让 AI 分析文件头、探测结构、编写解包方案并入库；遇到带商业保护的特殊封包，可以在桌面勾选封包和空间上限、授权开启隔离沙箱，让 AI 在授权范围内跑完提取、语音绑定和 CG 合成。沉淀出来的新引擎规则和脚本还能存到本机引擎库与工具库里反复用。
- **资源提取与自动整理**：选好游戏目录后自动识别封包并提取，按 CG、背景、BGM、语音、视频、剧本分好类，直接在软件里看图、听歌、播视频、转 MP4。
- **剧情台词、配音关联与翻译**：提取出的剧本会自动关联对应角色配音，点台词即可试听；有汉化补丁时可以用内置离线语义模型对齐双语，支持在线翻译接口和本地 GGUF 模型离线翻译。
- **立绘工作台与本地开源**：附带立绘合成工作台，支持部分游戏的立绘图层预览与导出。软件绿色便携、默认离线运行，全部源码按 [MIT 协议](LICENSE) 开源。

目前 bug 还有不少，随时恭候各位大佬的指正。

---

## 核心能力：AI 共解工作台

蓝匣的核心思路是把解包工具做成 **AI 可以直接协作的工作台**：常见引擎用内置解析器直接提取，遇到冷门引擎、改版封包或商业加密时，可以把你手头正在用的 AI 助手接进来一起解。

### 三种共解模式，按需切换
- **常规 AI 共解（速度快、免配对）**：适合未知引擎、自定义封包或常规提取有漏项的情况。在桌面点「复制给 AI（常规共解）」把引导发给 AI 助手，AI 会通过只读探测查看文件头、分段熵、PE 结构与反汇编（`pe` / `bluebox_pe`）、目录结构与封包线索，协助验证解码方案、对齐台词配音、打补丁入库（支持无损回滚）。
- **只读沙箱探测与局部算法模拟（针对陌生非 DRM 加密封包）**：当常规静态分析缺少线索时，可授权在 Windows 零能力 AppContainer 隔离环境中进行短时只读 I/O 观测（`sandbox-io-trace`）查看实际读取的封包与偏移，或用内置 x86 局部 CPU 模拟器（`sandbox-cpu-emu`）单独试跑 32 位解密函数并配合 `local-engine verify-oracle` 逐字节对拍验证；全程只读、不改原目录、不联网。
- **加密沙箱共解（针对内置受保护封包）**：适合常规静态读取打不开、且已有内置沙箱方案的新版商业加密封包（例如受保护的 Hxv4 / XP3 等）。你在桌面核对目标游戏、封包范围、保存方式和临时空间上限（16 / 32 / 64 GiB），点击 **「授权并开始共解」** 后再把配对引导发给 AI，AI 会在隔离进程和授权范围内完成封包提取、剧本配音绑定与差分 CG 合成。

### 可控、可恢复、可沉淀
- **桌面明确授权**：沙箱运行范围、目标封包与产物去向均由用户在桌面显式确认，配对码仅对当次会话生效，界面实时显示提取与合成进度。
- **断点续合与缓存恢复**：大作 CG 数量多时支持按目录来源分批继续合成；中途意外中断后，可从历史临时缓存继续恢复并保存项目，保留已验真的台词与语音关联。
- **本机引擎库与工具库**：AI 共解跑通的新引擎规则通过校验后可收录进 **「本机引擎库」**，下次遇到同引擎作品直接自动识别提取；通用小脚本可存入 **「工具库」** 随时调用，也支持人工核对源码后手动私密投稿分享。

<p align="center">
  <img src="docs/screenshots/02-ai-coextract.png" alt="蓝匣 AI 共解工作台" width="880" />
</p>

<details>
<summary><strong>🔧 AI 助手接入方式（CLI &amp; MCP Server）</strong></summary>

蓝匣同目录自带命令行程序 `bluebox-cli.exe`，支持标准 **MCP (Model Context Protocol) stdio** 协议，可直接配置到支持 MCP 的 AI 客户端（如 Codex、Claude Desktop / Claude Code、Cursor、Antigravity 等）：

```powershell
# 查看 CLI 能力与版本信息
.\bluebox-cli.exe capabilities

# 启动标准 MCP stdio 服务
.\bluebox-cli.exe --mcp
```

完整的协作协议、工具清单与工作流指引请查阅 [skill/SKILL.md](skill/SKILL.md)。

</details>

---

## 其他主要功能

### 1. 资源提取与自动整理
拖入或选择游戏文件夹、光盘镜像后，蓝匣会自动识别封包结构并提取资源，再按实际内容整理到对应栏目：
- **内置常见视觉小说与独立引擎**：吉里吉里 KiriKiri（XP3 / Cx / NekoWorks / 新版受保护封包）、Softpal（PAC / PGD / GE2 / GE3）、BGI / Ethornell、CatSystem2（KIF / HG-3）、AVG32、YU-RIS、FVP、Musica、WillPlus / AdvHD、Ren'Py、RPG Maker、NScripter、UnityFS、Godot、Unreal、GameMaker 及常见光盘镜像等；
- **内置预览与导出**：支持图片浏览、音频试听、视频转码另存 MP4，以及 CG 多版本来源选择与断点续合；
- **随包引擎兼容库**：解包前可直接检索已支持的引擎与格式列表。

<p align="center">
  <img src="docs/screenshots/03-extract.jpg" alt="蓝匣提取资源界面" width="880" />
</p>

---

### 2. 剧情台词、配音联动与辅助翻译
支持按路线和说话人筛选浏览提取后的剧本内容：
- **台词配音联动**：自动关联剧本台词与对应语音文件，点击句子即可原地试听原语音并定位音频文件；
- **汉化补丁双语对照**：内置离线语义模型，可将日文原版与汉化补丁逐句对齐；
- **在线与离线辅助翻译**：支持配置 OpenAI 兼容接口、DeepL、百度 / 腾讯翻译（密钥经 Windows DPAPI 本机加密保存），也内置离线 `llama-server` 引擎，导入本地 GGUF 模型即可离线翻译，支持单句流式、批量勾选与术语表。

<p align="center">
  <img src="docs/screenshots/04-story-voice.jpg" alt="蓝匣剧情台词、配音联动与翻译界面" width="880" />
</p>

---

### 3. 插件市场与自制插件
在「设置 → 插件市场」中管理官方扩展与本地导入的第三方插件：
- **独立官方目录**：官方扩展通过独立仓库 [rsh-cyber/BlueBox-Plugins](https://github.com/rsh-cyber/BlueBox-Plugins) 分发并校验 ECDSA P-256 签名，自动复用软件更新的国内加速镜像，且不与主程序发版互相干扰；
- **开放本地第三方插件**：直接点「本地导入插件…」即可安装 `.zip` 插件包（支持根目录清单与单层文件夹压缩包，也支持直接放入 `tools/plugins/` 目录识别），非官方插件自动标注 **「第三方」**；
- **启用前试跑与清晰报错**：带运行入口（`.exe` / `.cmd` / `.bat` / `.ps1`）的插件在启用前会在隔离进程树内先试跑一次；清单损坏、版本不兼容、启动失败或超时会自动回滚保持停用，卡片内直接展示原因码、退出码、脱敏诊断详情并支持一键复制报错与重试；
- **升级无损保留**：后续蓝匣在线增量更新会自动保护 `tools/plugins/` 目录，不会覆盖或删除已安装的插件。

<p align="center">
  <img src="docs/screenshots/06-plugin-marketplace.png" alt="蓝匣插件市场界面" width="880" />
</p>

<details>
<summary><strong>🧩 极简第三方插件清单示例（<code>plugin.manifest.json</code>）</strong></summary>

只需 `id`、`name`、`version` 三个必填字段即可导入，更多写法详见 [BlueBox-Plugins](https://github.com/rsh-cyber/BlueBox-Plugins)：

```json
{
  "id": "my-demo-plugin",
  "name": "我的自制插件",
  "author": "作者名",
  "summary": "一句话简介",
  "version": "0.1.0",
  "entry": "check.cmd",
  "probeArgs": ["--probe"]
}
```

</details>

---

### 4. 立绘工作台、本机库与脱敏反馈
- **本游戏立绘工作台**（附赠功能）：自动识别部分游戏的立绘图层与坐标配方，支持差分表情拼接、动态立绘预览与批量导出；
- **本机引擎库与工具库**：管理本地沉淀的新引擎规则和常用解包脚本，支持版本升级、回退与离线导出；
- **透明的脱敏问题反馈**：遇到已识别引擎提取报错或软件故障时，可在「AI 共解 → 问题反馈」生成不含隐私的诊断草稿，先在本地发件箱逐条预览明文，确认后再手动发送或离线导出。

<p align="center">
  <img src="docs/screenshots/05-feedback.png" alt="蓝匣脱敏问题反馈与发件箱界面" width="880" />
</p>

---

## 3 分钟快速上手

### 第一步：下载便携版
1. 打开 [GitHub Releases 最新版本页](https://github.com/rsh-cyber/BlueBox/releases/latest)；
2. 下载完整压缩包：**`BlueBox-<版本号>-win-x64-full.zip`**（已内置运行环境，无需单独安装 .NET）；
3. 解压到任意你有读写权限的文件夹（中英文路径均可），双击 **`BlueBox.exe`** 启动。

> 💡 **关于发布页里的其他文件**  
> Release 页面里的 `*-patch.zip` 和 `latest.json` 是给软件内置的 **「设置 → 软件更新」** 自动增量升级用的，**首次下载只需要下 `*-full.zip`**。

### 第二步：开始提取或进入 AI 共解
1. 在左侧栏点 **「提取资源」**，拖入或选择你的游戏安装目录（或光盘镜像）；
2. 蓝匣会自动扫描并显示识别结果：
   - **可直接提取**：选好保存位置，点击 **「开始提取并整理」**，完成后前往 **「资源库」** 浏览图片、剧情配音、视频与立绘；
   - **检测到受保护封包或未知引擎**：点击 **「前往 AI 共解」**，按页面引导选择常规共解或授权加密沙箱，把启动引导复制发给你正在用的 AI 助手即可。

### 第三步：后续升级
以后有新版本时，打开软件内 **「设置 → 软件更新」** 点击检查更新，软件会自动下载轻量增量包、校验 ECDSA 数字签名并完成升级，本地设置、项目记录、已安装插件（`tools/plugins/`）、本机引擎库与 GGUF 模型都会保留。如想提前体验快照/预发布版，可在更新页按需勾选 **「接收快照与预发布版本更新」**。

---

## 常见问题

<details>
<summary><strong>1. 下载或启动时 Windows 弹出 SmartScreen 提示怎么办？</strong></summary>

个人开源软件没有购买商业 EV 代码签名证书，首次运行可能会看到 Windows SmartScreen 的「Windows 已保护你的电脑」提示。确认下载来源为本仓库官方 [Releases](https://github.com/rsh-cyber/BlueBox/releases) 后，点击「更多信息 → 仍要运行」即可。你也可以拉取本仓库源码自行编译验证。

</details>

<details>
<summary><strong>2. 蓝匣会上传我的游戏文件、本机路径或 API 密钥吗？</strong></summary>

**不会。** 蓝匣默认本地离线运行：
- 所有提取、预览、离线翻译均在本地完成；
- 翻译 API 密钥使用 Windows DPAPI 绑定本机加密保存；
- 问题反馈、引擎配方投稿与工具投稿**均需手动预览全部脱敏明文并二次确认**后才会发送，系统会自动拦截本机路径、用户名、游戏素材与密钥；
- 中转服务源码公开在本仓库的 [infra/telemetry-worker](infra/telemetry-worker) 目录中，可直接审查。

</details>

<details>
<summary><strong>3. 为什么有的大作在「加密沙箱共解」里建议选 32 GiB 暂存上限？会影响画质吗？</strong></summary>

暂存上限**不影响单张图片画质、音质或文本精度**，只限制单次任务临时工作区的最大磁盘占用。部分体量较大的作品展开全量差分 CG 后可达 20~30 GiB，默认 16 GiB 达到上限后会平滑暂停剩余 CG 合成；按界面推荐值选择 `32 GiB`（并在建库完成后清理本次暂存）即可一次性合成全部 CG。

</details>

<details>
<summary><strong>4. 遇到读不出的游戏或者软件 Bug，怎么反馈最有效？</strong></summary>

有两种方式：
- **推荐（一键带诊断）**：在扫描结果页或「AI 共解」中点击 **「反馈此问题」**，软件会自动整理不含隐私的封包诊断事实，预览确认后可直接发送，或导出 Markdown 发到 [GitHub Issues](https://github.com/rsh-cyber/BlueBox/issues)；
- **手动提 Issue**：直接在 [Issues](https://github.com/rsh-cyber/BlueBox/issues/new/choose) 选择对应模板反馈。

</details>

---

## 从源码构建

### 环境要求
- Windows 10 / 11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（具体版本见 [global.json](global.json)）

### 编译与运行

```powershell
# 克隆仓库
git clone https://github.com/rsh-cyber/BlueBox.git
cd BlueBox

# 编译 Release（开启警告即错误）
dotnet build BlueBox.slnx -c Release -p:TreatWarningsAsErrors=true

# 启动桌面端
dotnet run --project src/BlueBox.Desktop/BlueBox.Desktop.csproj -c Release

# 运行命令行工具
dotnet run --project src/BlueBox.Cli/BlueBox.Cli.csproj -c Release -- capabilities
```

也可以使用根目录脚本 `.\build.ps1` 一键编译、测试并组装本地便携目录（支持通过 `-DotnetExe`、`-FFmpegDir` 或环境变量 `BLUEBOX_DOTNET_EXE` / `BLUEBOX_FFMPEG_DIR` 指定工具路径）。

<details>
<summary><strong>📁 仓库目录结构与可选大体积外部资源</strong></summary>

```text
├── LICENSE                      # MIT 开源协议
├── Directory.Build.props        # 统一版本号与编译属性
├── BlueBox.slnx                 # .NET 10 解决方案
├── build.ps1                    # 本地一键构建与便携打包脚本
├── src/
│   ├── BlueBox.Core/            # 引擎识别、封包/图像/音频/脚本解码、项目整理、翻译与更新核心
│   ├── BlueBox.Desktop/         # WPF 桌面端界面、预览工作台与 AI 共解工作台
│   ├── BlueBox.Cli/             # 命令行工具、MCP Server (--mcp) 与发布签名器
│   ├── BlueBox.CoWorker/        # 加密沙箱隔离辅助进程（C++）
│   ├── BlueBox.CoTrace/         # 层次一只读 I/O 沙箱探针（C++）
│   └── BlueBox.CoEmu/           # 层次二 x86 局部 CPU 模拟侧车（C++ / Unicorn GPLv2）
├── tests/
│   └── BlueBox.Tests/           # 核心、CLI、MCP、更新器与 WPF 自动化回归测试套件
├── infra/
│   └── telemetry-worker/        # 脱敏反馈与私密投稿中转服务（Cloudflare Workers）
├── skill/                       # AI 共解 Skill 说明与工作流指南
├── docs/
│   ├── engine-library/          # 引擎库网页、签名与格式兼容清单
│   ├── screenshots/             # README 实机截图
│   ├── user-guide.txt           # 随包附带使用说明
│   └── 更新记录.md               # 正式版本更新日志
├── vendor/                      # 随包轻量第三方组件与许可声明
└── scripts/                     # 正式发布、双包合并与冒烟验证脚本
```

由于 GitHub 单文件 100 MB 体积限制，以下大体积离线文件未直接提交到 Git 仓库，均已预置在 [Releases 完整便携包](https://github.com/rsh-cyber/BlueBox/releases/latest) 中。缺省时核心编译与运行不受影响；如需本地打包完整便携版，可从完整包中取出放到对应位置：

| 资源 | 用途 | 放置位置 / 构建参数 |
| :--- | :--- | :--- |
| `model_int8.onnx` (~112 MB) | 离线 E5 语义对照模型（缺失时自动降级规则模式） | `vendor/multilingual-e5-small-int8/model_int8.onnx` |
| `引擎库.sqlite3` (~186 MB) | 引擎库离线数据库（网页版 `引擎库.html` 可独立查看） | `docs/engine-library/引擎库.sqlite3` |
| `FFmpeg` (`ffmpeg.exe` / `ffprobe.exe`) | 视频转码与时长探测 | 放到 `vendor/ffmpeg/` 或传 `-p:BlueBoxFFmpegDir=<目录>` |
| `llama-server` (Windows x64) | 本地离线 GGUF 翻译推理引擎 | 放到 `vendor/llama-win-x64/` 或传 `PublishRelease.ps1 -LlamaDir <目录>` |

</details>

---

## 致谢、开源协议与免责声明

- **开源协议**：蓝匣主程序（`BlueBox.Core`、`BlueBox.Desktop`、`BlueBox.Cli` 等）基于 [MIT License](LICENSE) 开源发布；可选的局部 CPU 模拟侧车组件 `BlueBox.CoEmu`（基于 Unicorn 2.1.4，以独立外部进程通信、不静态链接进主程序）遵循 `GPL-2.0-only` 协议，正式带侧车发行版均随附完整 9 份许可文本与对应的 GPLv2 源码归档（`BlueBox-CoEmu-*-src.zip`）。
- **插件市场与第三方扩展**：在「设置 → 插件市场」中对接独立官方插件仓库 [BlueBox-Plugins](https://github.com/rsh-cyber/BlueBox-Plugins)（强制 ECDSA P-256 验签与逐文件哈希校验），同时支持用户直接导入本地/第三方 `.zip` 插件包（自动标注「第三方」），并在启用前通过隔离进程树试跑与结构化诊断降低故障排查成本。
- **第三方致谢**：本项目在开发与分发中参考或使用了多个优秀的开源项目，包括 .NET Runtime、GARbro / GARbro2、Iced.Intel、Unicorn / QEMU（仅用于独立 GPLv2 侧车 `BlueBox.CoEmu`）、bcdec、NVorbis、ZstdSharp、libwebp、FFmpeg、ONNX Runtime、llama.cpp、multilingual-e5-small 等；各组件完整的版权与许可文本均保留在 `docs/`、`src/BlueBox.Core/Licenses/`、`vendor/` 与发行版的 `licenses/` 目录中。
- **免责声明**：本工具仅用于个人已合法拥有的游戏资源备份、格式研究与本地化学习辅助，请尊重游戏版权与相关法律法规，切勿用于未经授权的传播、分发或商业用途。

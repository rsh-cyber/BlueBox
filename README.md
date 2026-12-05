# 蓝匣 · BlueBox

> Galgame 资源提取、整理、剧情语音关联、立绘查看与离线辅助翻译工坊（Windows x64 / .NET 10 WPF）

[![Release](https://img.shields.io/github/v/release/rsh-cyber/BlueBox?label=Release)](https://github.com/rsh-cyber/BlueBox/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%20x64-0078D6)](#下载与使用)
[![Runtime](https://img.shields.io/badge/.NET-10.0-512BD4)](#从源码构建)

---

## 功能简介

**蓝匣（BlueBox）** 是一款面向 Windows 的便携式视觉小说 / Galgame 资源解包与整理工具。软件内置原生格式解析器与本地推理能力，默认**本地离线处理、不主动联网**，开箱即用。

### 核心能力

- **自动检索与独立提取**：选择游戏目录后自动识别引擎入口、子目录封包与伴随索引，生成项目记录与逐包覆盖报告（`诊断/封包覆盖报告.json`）。
  - 支持常见视觉小说引擎与容器格式，包括吉里吉里 XP3（含 Cx / NekoWorks 参数配置）、Softpal PAC / PGD / GE2 / GE3、BGI / Ethornell ARC20、System-NNN、CatSystem2 KIF / HG-3、AVG32 PACL / PDT、Bruns、YU-RIS YPF、FVP v2 BIN、Ren'Py RPA、RPG Maker RGSSAD、NScripter、UnityFS / AssetBundle 等，以及未知引擎 PNG / WAV 试提取。
  - 随包提供可检索的 **引擎库（`引擎库.html`）** 与 **格式兼容清单**。
- **自动分类整理与多媒体预览**：
  - 将提取出的图像、音频、脚本、视频自动按用途整理至 `整理结果/`，内置图片预览、音频播放与基于 FFmpeg 的视频转码 / 另存 MP4。
  - 支持对旧原生项目执行「复查并补提」和「重新整理」。
- **剧情文案、配音关联与汉化补丁对照**：
  - 解析脚本中的原文台词、发言人与配音引用，支持原地试听对应语音。
  - 内置离线 E5 INT8 语义模型，辅助完成汉化补丁双来源正文与原句对齐（可通过 `--no-semantic` 切换纯规则模式）。
- **本游戏立绘工作台（附赠实验功能）**：
  - 支持双层立绘偏移合成、已识别坐标配方自动合成与动态立绘预览/批量导出。
- **本地离线引擎与辅助翻译**：
  - 集成 OpenAI 兼容接口、DeepL、百度/腾讯翻译及内置离线 `llama-server` 引擎（支持自动检测 GPU / CPU 加速与 GGUF 模型管理）。
  - 支持单句流式翻译、批量勾选翻译、断点续翻及全局/项目级术语表，API 密钥通过 Windows DPAPI 加密存储。
- **AI 共解（CLI & MCP Server）**：
  - 同目录提供 `bluebox-cli.exe`（含标准 MCP stdio 服务 `--mcp`）与配套 `skill/` 指南，支持外部 AI Agent 辅助探测、规则导出、外部资源入库、项目补丁与无损回滚。
- **签名校验在线更新与单实例保护**：
  - 在「设置 → 软件更新」中支持 GitHub Releases 检查与下载，内置国内加速镜像与官方直连自动回退、ECDSA P-256 签名验签及事务级安全安装/回滚（升级过程保护 `Data/` 用户配置与本地 GGUF 模型）。
  - 全局单实例保护（跨目录、跨版本生效），避免同时打开多个实例产生配置或项目写入冲突。

---

## 下载与使用

1. 前往 [GitHub Releases](https://github.com/rsh-cyber/BlueBox/releases/latest) 下载最新的完整便携包：
   - **`BlueBox-<版本>-win-x64-full.zip`**（独立运行，无需预先安装 .NET 运行时）
2. 解压到任意具有普通读写权限的英文或中文文件夹。
3. 双击 **`BlueBox.exe`** 启动即可使用。

> **提示**：Release 页中的 `*-patch.zip` 与 `latest.json` 仅供软件内置的「设置 → 软件更新」自动增量更新使用，首次安装下载 `*-full.zip` 即可。

---

## 项目结构

```text
├── Directory.Build.props        # 统一版本号与编译属性
├── BlueBox.slnx                 # .NET 10 解决方案
├── src/
│   ├── BlueBox.Core/            # 引擎扫描、封包/图像/音频/脚本解码、项目整理、翻译与在线更新核心
│   ├── BlueBox.Desktop/         # WPF 桌面端界面、预览工作台、设置中心与单实例保护
│   └── BlueBox.Cli/             # 命令行工具、MCP Server (--mcp) 与发布清单签名器
├── tests/
│   └── BlueBox.Tests/           # 核心、CLI、MCP、更新器与 WPF 自动化回归测试套件（1,400+ 用例）
├── skill/                       # AI 共解 Skill 说明文档
├── docs/                        # 随包使用说明、格式兼容清单、引擎库网页与第三方许可说明
├── vendor/                      # 随包轻量第三方组件及许可文件（WebP、FSB5 预设、VC 运行时等）
└── scripts/
    ├── PublishRelease.ps1       # 正式版双包构建与 ECDSA 签名发布脚本
    ├── SmokeRelease.ps1         # 便携发布版端到端冒烟门禁脚本
    └── JoinPortablePublish.ps1  # Desktop 与 CLI 自包含发布产物合并校验脚本
```

---

## 从源码构建

### 环境要求

- Windows 10 / 11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（版本要求见 `global.json`）

### 编译与测试

```powershell
# 还原并编译 Release（开启警告即错误）
dotnet build BlueBox.slnx -c Release -p:TreatWarningsAsErrors=true

# 运行桌面端或命令行
dotnet run --project src/BlueBox.Desktop/BlueBox.Desktop.csproj -c Release
dotnet run --project src/BlueBox.Cli/BlueBox.Cli.csproj -c Release -- capabilities
```

### 可选大体积外部资源说明

由于 GitHub 单文件 100 MB 体积限制，以下大体积二进制/离线模型文件未直接提交到 Git 仓库，均已预置在 [Releases 完整便携包](https://github.com/rsh-cyber/BlueBox/releases/latest) 中；如需本地从源码打包完整便携版，可从完整版中提取并放到对应位置：

| 资源 | 用途 | 放置位置 / 构建参数 |
| :--- | :--- | :--- |
| `model_int8.onnx` (~112 MB) | 离线 E5 语义对照模型（缺失时自动降级规则模式） | `vendor/multilingual-e5-small-int8/model_int8.onnx` |
| `引擎库.sqlite3` (~186 MB) | 引擎库离线数据库（网页版 `引擎库.html` 可独立查看） | `docs/0.5.27_引擎库/引擎库.sqlite3` |
| `FFmpeg` (`ffmpeg.exe` / `ffprobe.exe`) | 视频转码与时长探测 | 通过 `-p:BlueBoxFFmpegDir=<目录>` 指定 |
| `llama-server` (Windows x64) | 本地离线 GGUF 翻译推理引擎 | 通过 `PublishRelease.ps1 -LlamaDir <目录>` 指定 |

---

## CLI 与 MCP 示例

```powershell
# 查看 CLI 能力与版本信息
.\bluebox-cli.exe capabilities

# 启动标准 MCP stdio 服务（供外部 AI 编程助手接入）
.\bluebox-cli.exe --mcp
```

详细协议与工具说明见 [skill/SKILL.md](skill/SKILL.md)。

---

## 致谢与第三方许可

本项目在开发与分发中参考或使用了多个优秀的开源组件（包括 .NET Runtime、NVorbis、ZstdSharp、libwebp、FFmpeg、ONNX Runtime、llama.cpp、multilingual-e5-small 等），各组件的完整许可证与来源说明均保留在 `docs/`、`vendor/` 与发行版的 `licenses/` 目录中。

---

## 免责声明

本工具仅用于个人已合法拥有的游戏资源备份、格式研究与本地化学习辅助，请尊重游戏版权与相关法律法规，切勿用于未经授权的分发或商业用途。

<p align="center">
  <img src="Assets/app.png" alt="EasyGet Logo" width="120"/>
</p>

<h1 align="center">EasyGet</h1>

<p align="center">
  <strong>一个下载引擎，两个 Windows 入口</strong>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet" alt=".NET 8"/>
  <img src="https://img.shields.io/badge/WPF-Desktop-0078D4?logo=windows" alt="WPF"/>
  <img src="https://img.shields.io/badge/Agent-CLI%20%2B%20MCP-167D65" alt="Agent CLI and MCP"/>
  <img src="https://img.shields.io/github/v/release/zzf-857/EasyGet?label=Version" alt="Version"/>
  <img src="https://img.shields.io/badge/License-MIT-yellow" alt="License"/>
</p>

[已发布版本](https://github.com/zzf-857/EasyGet/releases/latest) · [桌面端手册](docs/desktop.md) · [Agent 快速开始](agent/README.md) · [架构](docs/architecture.md) · [参与开发](CONTRIBUTING.md)

EasyGet 可以作为 Windows 桌面应用使用，也可以作为独立的下载工具交给 Agent。两端共用站点解析、下载、重试和文件校验逻辑。**只使用 Agent 时，无需安装或启动桌面应用。**

| 你想做什么 | 从这里开始 |
|---|---|
| 手动选择画质、管理队列、整理媒体 | 打开桌面版 `EasyGet.exe`，见[桌面端手册](docs/desktop.md) |
| 让 Agent 按自然语言指令下载 | 安装 [easyget-download Skill](agent/skills/easyget-download/SKILL.md)，或接入[本地 MCP](agent/README.md#可选-mcp) |
| 从脚本调用或集成到其他工具 | 使用 `easyget-agent.exe`、JSON 标准输入或 [Python 工具库](agent/README.md#python-工具库) |
| 在其他项目中独立开发 Agent | 运行 [export-source.ps1](agent/export-source.ps1)，导出可独立编译的源码 |

两个入口支持 [yt-dlp](https://github.com/yt-dlp/yt-dlp) 网站解析、HLS、HTTP 附件、Telegram 消息、央视频和小红书图集等通道。实际可用性取决于平台规则、登录权限和下载组件版本。请只保存有权访问和下载的内容。

## 独立 Agent

### 已有运行包

拿到独立便携包后完整解压，或从包含新版 Agent 的桌面安装目录中直接复制整个 `agent/` 文件夹。在该目录执行以下 PowerShell 命令。下面的示例只检查环境和下载通道，不下载媒体。

```powershell
.\runtime\easyget-agent.exe doctor
.\runtime\easyget-agent.exe plan "https://www.bilibili.com/video/BVdemo"
'{"command":"plan","urls":["https://example.org/video.m3u8"],"anonymous":true}' | .\runtime\easyget-agent.exe json
```

原生 CLI 自带 .NET 运行时。Python 工具库和 Skill 需要 Python 3.10+，MCP 需要额外安装 SDK。下载视频时若缺少 yt-dlp 或 ffmpeg，可执行 `.\runtime\easyget-agent.exe setup` 补装。普通 HTTP 附件可直接下载。

### 从 Git 仓库构建

在仓库根目录执行以下命令，使用 .NET 8 SDK 或兼容版本。只构建 Agent 会跳过桌面项目。

```powershell
# 直接构建独立 CLI 并检查运行环境
dotnet build agent/src/EasyGet.Agent.Cli/EasyGet.Agent.Cli.csproj -c Release
.\agent\src\EasyGet.Agent.Cli\bin\Release\net8.0-windows\easyget-agent.exe doctor

# 按需生成可直接运行的便携包或可独立开发的源码包
.\agent\publish.ps1 -Zip
.\agent\export-source.ps1 -Zip
```

| 文件 | 用途 |
|---|---|
| `agent/artifacts/EasyGet.Agent-win-x64.zip` | 独立运行。包含 CLI、Skill、Python 工具库、MCP 适配器和使用说明 |
| `agent/artifacts/source/EasyGet.Agent.zip` | 独立编译。包含 Agent 源码、共享引擎源码、构建脚本与测试 |

仓库中的 [agent/](agent) 与 [src/](src) 一起由 Git 管理。开发时共享引擎仅维护一份，独立源码包会自动带上这份引擎。构建产物、Cookie、个人配置和会话无需提交。已发布的旧版可能不含独立 Agent，请以包内目录为准。

### 让 Agent 执行下载

安装 Skill 后可直接使用以下指令。

> 用 $easyget-download 下载我提供的三个链接，画质上限 1080p，保存到 D:\Media。列出每个文件的实际路径和大小，单独说明失败项。

Agent 可调用 `doctor`、`plan`、`inspect`、`playlist` 和 `download`。下载完成后返回逐项结果，部分失败也能保留已完成的文件。默认配置位于 `%LOCALAPPDATA%\EasyGet`，可通过 `EASYGET_AGENT_HOME` 指定独立目录。支持匿名模式和受本机设置约束的平台登录复用。首次 Telegram 授权、登录过期和人机验证仍需本人操作。详见 [Agent 配置、Skill 与 MCP](agent/README.md)。

## 桌面端

在 Windows 10 或 11 上运行安装包，或将便携包完整解压后打开 `EasyGet.exe`。初次启动会检查 yt-dlp 和 ffmpeg。可在“设置 → 更新与环境”中检查组件状态。

| 想做什么 | 怎么操作 |
|---|---|
| 下载单条媒体 | 粘贴分享文本，按 Enter 预览，确认格式、画质、字幕和目录后再按 Enter 开始 |
| 批量下载 | 一次粘贴多条链接或导入播放列表，查看重复项和无效行，按 Ctrl+Enter 解析名称 |
| 管理任务 | 在队列中查看速度和进度，暂停、继续、取消或重试失败项 |
| 整理媒体 | 在媒体库中按标题检索、分组、移动到整理文件夹或管理合集 |
| 使用已有登录 | 在“账号与 Cookie”中检查平台状态。Telegram 需单独授权 |

更多细节见[登录与 Cookie](docs/guides/cookies.md)、[央视频支持范围](docs/yangshipin-integration.md)和 [Telegram 传输策略](docs/telegram-download-performance.md)。只下载你有权访问和保存的内容。

<details>
<summary>查看桌面截图（v2.0.0，2026-10-13）</summary>

| 单个下载 | 批量队列 |
|---|---|
| ![单个下载页](Designer/v2.0/2026-10-13-readme-screenshots/download-view.png) | ![批量队列页](Designer/v2.0/2026-10-13-readme-screenshots/batch-download-view.png) |

| 媒体库 | 设置 |
|---|---|
| ![媒体库页](Designer/v2.0/2026-10-13-readme-screenshots/history-view.png) | ![设置页](Designer/v2.0/2026-10-13-readme-screenshots/settings-view.png) |

历史设计与过程图保留在 [Designer 归档](Designer/README.md)。

</details>

## 开发与测试

Windows 10/11 上可以用 Visual Studio 打开 [EasyGet.sln](EasyGet.sln)，或在仓库根目录运行以下命令。

```powershell
dotnet restore EasyGet.sln
dotnet build EasyGet.sln -c Release --no-restore
dotnet test EasyGet.Tests/EasyGet.Tests.csproj -c Release --no-build
dotnet run --project EasyGet.csproj -c Release --no-build
```

Agent 的独立验收命令为 `python -B agent/tests/test-agent.py`。它使用临时配置和本地 HTTP 服务。完整媒体测试需要 PATH 中能找到 yt-dlp 与 ffmpeg。

修改链接解析、下载路由、批量输入或历史查重时，可按[本地性能基准](docs/performance.md)复测相同输入的耗时和分配量。模块边界和扩展入口见[架构与扩展指南](docs/architecture.md)。

## 项目结构

| 目录 | 职责 |
|---|---|
| [agent/](agent) | 独立 CLI、JSON 协议、Skill、Python、MCP、验收测试与导出工具 |
| [src/EasyGet.Desktop/](src/EasyGet.Desktop) | WPF 页面、视图模型、主题、窗口与依赖注入 |
| [src/EasyGet.Core/](src/EasyGet.Core) | 媒体模型、路由、文件命名、配置规则与合集快照 |
| [src/EasyGet.Application/](src/EasyGet.Application) | 下载执行、回退策略、队列、定时任务、合集刷新与接口 |
| [src/EasyGet.Infrastructure/](src/EasyGet.Infrastructure) | 下载器、外部进程、平台登录、网络、SQLite 和配置存储 |
| [EasyGet.Tests/](EasyGet.Tests) | 分层测试、依赖约束和打包检查 |
| [scripts/](scripts) | 桌面版构建、安装程序和正式发布脚本 |

更多信息见[贡献指南](CONTRIBUTING.md)、[本地打包指南](docs/guides/packaging.md)和[更新日志](CHANGELOG.md)。

## 许可证

项目沿用 MIT 许可声明。第三方依赖和可选组件适用各自的许可，详见[抖音辅助组件声明](tools/douyin-sidecar/THIRD_PARTY_NOTICES.md)。

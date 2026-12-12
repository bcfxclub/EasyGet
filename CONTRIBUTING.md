# 参与 EasyGet 开发

## 本地开发

桌面程序面向 Windows 10/11 x64。使用 .NET 8 SDK 或兼容版本，在仓库根目录执行以下命令。

```powershell
dotnet restore EasyGet.sln
dotnet build EasyGet.sln -c Release --no-restore
dotnet test EasyGet.Tests/EasyGet.Tests.csproj -c Release --no-build
dotnet run --project EasyGet.csproj -c Release --no-build
```

也可以用 Visual Studio 打开 [EasyGet.sln](EasyGet.sln)，将 EasyGet 设为启动项目。只改协议、队列或核心规则时，可以单独构建不依赖 WPF 的项目。

```powershell
dotnet build agent/src/EasyGet.Agent.Cli/EasyGet.Agent.Cli.csproj -c Release
dotnet build src/EasyGet.Application/EasyGet.Application.csproj -c Release
```

## 提交改动

- 先阅读[架构与扩展指南](docs/architecture.md)。业务规则放在 Core，跨引擎流程放在 Application，系统和网络操作放在 Infrastructure。桌面和 Agent 各自负责输入、交互和输出。
- 遵循 [.editorconfig](.editorconfig)。让文件名反映主要职责，在同一目录集中相关实现。新增依赖时固定版本并放在实际使用它的项目。
- 为修复补充能复现故障的测试。优先断言可观察行为、返回值和磁盘结果。使用临时目录、内存替身或回环服务，避免依赖个人下载目录、平台账号和网络状态。
- 修改配置或数据库时，覆盖旧数据迁移和失败恢复。修改下载流程时，覆盖超时、取消和不完整输出。修改桌面交互时，说明键盘操作与空状态的验证结果。
- Issue 或 PR 请说明原始问题、复现方式、改动范围、测试结果和仍需手工验证的部分。分享日志前移除带签名的链接、代理密码、平台会话、Cookie 和完整个人路径。

## 定向验证

```powershell
dotnet test EasyGet.Tests/EasyGet.Tests.csproj -c Release --filter "FullyQualifiedName~ArchitectureTests"
dotnet test EasyGet.Tests/EasyGet.Tests.csproj -c Release --filter "FullyQualifiedName~DownloadManager|FullyQualifiedName~AgentTools"
python -B agent/tests/test-agent.py
```

最后一项需要 Python 3.10+、独立 Agent 的 Release 构建，以及 PATH 中的 yt-dlp 和 ffmpeg。它生成短测试媒体并通过回环 HTTP 服务验证下载、转码、重名与清理。真实平台测试单独进行，仅使用有权访问的资源。

## Agent 独立交付

Agent 专有代码、Skill、MCP 和工具测试都在 [agent/](agent/README.md) 中，下载引擎仍由两端共享。请同步提交 Agent 与其依赖的共享源码变更。不要提交生成的 `agent/artifacts/` 或本地配置。修改共享接口后，请检查 `agent/export-source.ps1 -Zip` 导出的源码能独立编译。

## 构建与发布

[本地打包指南](docs/guides/packaging.md) 说明如何生成便携包及安装程序。日常开发无需改动项目版本或创建标签。正式发布由 [scripts/release.ps1](scripts/release.ps1) 负责，请遵循 [AGENTS.md](AGENTS.md) 和[发布手册](docs/release_and_updater_manual.md)。

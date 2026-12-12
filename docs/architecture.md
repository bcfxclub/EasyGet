# 架构与扩展指南

[EasyGet.sln](../EasyGet.sln) 包含六个产品项目和一个测试项目。仓库根目录的 [EasyGet.csproj](../EasyGet.csproj) 继续生成 `EasyGet.exe`，同时也是安装器和更新流程使用的版本入口。它显式编译 `src/EasyGet.Desktop` 下的源码和 XAML，避免误编译测试、交接材料和本地构建产物。

## 依赖方向

箭头从引用方指向被引用的项目。编译期的项目引用和运行时的程序集依赖由[架构测试](../EasyGet.Tests/Architecture/ArchitectureTests.cs)同时检查。

```mermaid
flowchart TD
  Desktop["EasyGet · WPF 宿主"] --> Agent["EasyGet.Agent"]
  Desktop --> Infra["EasyGet.Infrastructure"]
  CLI["easyget-agent · 独立宿主"] --> Agent
  CLI --> Infra
  Desktop --> App["EasyGet.Application"]
  Desktop --> Core["EasyGet.Core"]
  Agent --> App
  Agent --> Core
  Infra --> App
  Infra --> Core
  App --> Core
```

| 项目 | 目标框架 | 主要职责 |
|---|---|---|
| [Core](../src/EasyGet.Core) | net8.0 | 下载与媒体模型、链接路由、选项校验、合集快照比较和状态规则 |
| [Application](../src/EasyGet.Application) | net8.0 | 队列生命周期、下载策略、合集刷新、环境就绪检查和对外接口 |
| [Infrastructure](../src/EasyGet.Infrastructure) | net8.0-windows | 具体下载器、Windows 登录态、外部进程、网络、SQLite 和本地配置 |
| [Agent CLI](../agent/src/EasyGet.Agent.Cli) | net8.0-windows | 独立进程、标准输入输出、退出码和下载会话装配 |
| [Agent](../agent/src/EasyGet.Agent) | net8.0 | 校验 JSON 请求、执行工具、返回逐项错误和实际文件 |
| [Desktop](../src/EasyGet.Desktop) | net8.0-windows | 进程入口、WPF 页面、线程调度、依赖注入、托盘和应用更新 |

为了保持 XAML、现有调用方与测试兼容，保留了 `EasyGet.Models`、`EasyGet.Services` 和 `EasyGet.ViewModels` 等命名空间。各层的职责由项目引用限定。Core 中的可观察模型仍使用 CommunityToolkit.Mvvm，模型可被 WPF 绑定，程序集本身不引用 WPF。Windows 专用下载器和凭据库由宿主提供。

## 代码放在哪里

按职责确定归属。同一条规则在各入口共享，桌面和 CLI 各自负责组装依赖、接收输入与展示结果。

| 关注点 | 归属与边界 |
|---|---|
| 平台、目录与文件名 | Core 的 [平台识别](../src/EasyGet.Core/Authentication/MediaPlatformResolver.cs)、[目录规则](../src/EasyGet.Core/Library/PlatformDirectoryPolicy.cs)和[文件命名](../src/EasyGet.Core/Downloads/DownloadFileNameBuilder.cs)只做计算。目录别名不授予登录权限。 |
| 下载和任务生命周期 | Application 的 [Downloads](../src/EasyGet.Application/Downloads) 定义执行契约、预检和回退策略，[Queue](../src/EasyGet.Application/Queue) 决定任务何时开始、取消、重试或保存。独立 Agent 直接使用执行契约。 |
| 跨模块协作 | Application 的 [Coordination](../src/EasyGet.Application/Coordination) 负责同键请求合并、批量替换、订阅清理和事件分发。[Collections](../src/EasyGet.Application/Collections) 只管理内容合集的刷新与订阅。 |
| 传输 | Infrastructure 的 [Http](../src/EasyGet.Infrastructure/Engines/Http) 负责流复制、读超时和重试。平台引擎决定请求、分片范围、校验和文件发布方式。 |
| 持久化 | Infrastructure 的 [Persistence](../src/EasyGet.Infrastructure/Persistence) 管理数据库、队列快照与文件原子替换。[Configuration](../src/EasyGet.Infrastructure/Configuration) 管理用户设置和跨文件备份恢复。 |
| 桌面展示 | Desktop 的 [Controls](../src/EasyGet.Desktop/Controls) 封装布局、命令和按需创建的设置分区。[ViewModels](../src/EasyGet.Desktop/ViewModels) 保存页面状态并调用应用层。 |

依赖约束可单独运行 `dotnet test EasyGet.Tests/EasyGet.Tests.csproj -c Release --filter FullyQualifiedName~ArchitectureTests` 检查。性能对比与复测命令见[本地性能基准](performance.md)。

## 从输入到文件

### 桌面

1. [Program](../src/EasyGet.Desktop/Program.cs) 选择启动模式。普通启动由 [App](../src/EasyGet.Desktop/App.xaml.cs) 先处理单实例激活，再通过 [DesktopServices](../src/EasyGet.Desktop/Composition/DesktopServices.cs) 装配依赖。配置加载后才恢复队列并显示主窗口。
2. [ViewModels](../src/EasyGet.Desktop/ViewModels) 按下载、批量、媒体库、设置、合集、窗口和共享组件划分。输入拆分、任务构建、历史分组和限速换算由独立对象承担。与同一页面状态紧密关联的命令保留在对应的分部类。
3. [DownloadQueue](../src/EasyGet.Application/Queue/DownloadQueue.cs) 接收任务，`MetadataQueue` 控制元数据并发，`DynamicConcurrencyGate` 控制下载并发。`DownloadAttempt` 隔离每次尝试，`QueueSession` 处理恢复与保存，`QueueSubscriptions` 协调订阅状态。
4. [DownloadManager](../src/EasyGet.Desktop/Composition/DownloadManager.cs) 保留桌面装配入口。`IQueueDispatcher` 将队列更新交给 WPF 线程。单元测试可直接注入内存实现，无需窗口、SQLite 或真实网站。

### Agent

[独立 CLI](../agent/src/EasyGet.Agent.Cli/Program.cs) 直接启动 `easyget-agent.exe`，无需引用 EasyGet 桌面项目。原有 `EasyGet.exe --agent` 继续作为兼容入口。两者使用同一份协议实现。[AgentHost](../agent/src/EasyGet.Agent/Protocol/AgentHost.cs) 从调用方提供的流读取请求，校验通过后才打开一次 [IUnattendedSession](../src/EasyGet.Application/Downloads/IUnattendedSession.cs)。[LocalDownloadSession](../src/EasyGet.Infrastructure/Engines/LocalDownloadSession.cs) 读取配置快照，向工具层提供下载默认值、引擎和能力状态。它没有桌面队列、历史数据库或交互式登录窗口。

[AgentTools](../agent/src/EasyGet.Agent/Tools/AgentTools.cs) 保留输入顺序和部分成功结果。[AgentOutputVerifier](../agent/src/EasyGet.Agent/Tools/AgentOutputVerifier.cs) 检查输出路径、文件大小及显式要求的 HLS 封装。Python 和 MCP 适配器使用同一套请求协议，见 [Agent 工具文档](../agent/README.md)。

[Agent 构建配置](../agent/src/Directory.Build.props) 在仓库中定位 `src/` 下的共享引擎。运行 [export-source.ps1](../agent/export-source.ps1) 后，相同项目优先从导出目录中的 `shared/` 构建。导出脚本只复制列出的公共项目与 Agent 文件。[publish.ps1](../agent/publish.ps1) 生成自包含的命令行程序，桌面打包脚本将运行包放入可直接移走的 `agent/` 子目录。

### 共用下载流程

[DownloadRouteResolver](../src/EasyGet.Core/Media/DownloadRouteResolver.cs) 识别 HLS、Telegram、普通附件与默认媒体通道。[DownloadExecutionService](../src/EasyGet.Application/Downloads/DownloadExecutionService.cs) 决定调用哪个传输实现、何时回退，以及输出名预留的生命周期。[DownloadPipelineFactory](../src/EasyGet.Infrastructure/Engines/DownloadPipelineFactory.cs) 接入实际实现。桌面端和 Agent 都使用这条执行路径。

- [yt-dlp](../src/EasyGet.Infrastructure/Engines/YtDlp) 分离参数构建、元数据解析、进度解析、输出定位、诊断和平台回退。央视频页面由专用服务处理，小红书可回退到图集。
- [HLS](../src/EasyGet.Infrastructure/Engines/Hls) 将清单解析、分片调度、传输、拼接和临时文件回收分开。与 yt-dlp 共用 [MediaProcessRunner](../src/EasyGet.Infrastructure/Engines/Processes/MediaProcessRunner.cs)。
- [持久化](../src/EasyGet.Infrastructure/Persistence) 负责 SQLite 迁移、映射和事务。合集差异计算位于 [CollectionSnapshot](../src/EasyGet.Core/Library/CollectionSnapshot.cs)。刷新失败时应保留上次成功快照。
- [认证](../src/EasyGet.Infrastructure/Authentication) 在本机选择登录来源。工具层只声明请求允许使用登录态的目标范围。用户在设置中禁用 Agent 登录后，基础设施层也会拒绝复用。

## 修改时从哪里入手

| 需求 | 首先修改 | 验证重点 |
|---|---|---|
| 新增网站识别 | Core 的平台与链接规则，再接入 Infrastructure 对应引擎 | 域名边界、匿名访问、普通链接不误判 |
| 新增下载通道 | 扩展路由和执行策略，在工厂装配传输实现，并同步 Agent 的通道描述 | 单条与批量、取消、回退、重名、实际文件 |
| 修改队列状态 | Application/Queue 与相应的持久化契约 | 并发重试、旧回调隔离、重启恢复、非可靠快照 |
| 扩展 Agent 参数 | Agent/Protocol、Python 命令行、MCP 参数和 Skill | 未知参数拒绝、逐项错误、敏感信息保护 |
| 修改 UI | 对应 View 和 ViewModel，公共主题在 Desktop/Themes | 键盘操作、空数据、资源路径和绑定 |

代码与验证流程见[贡献指南](../CONTRIBUTING.md)。旧设计与迭代记录保存在 [docs/archive](archive)，其中的路径和版本代表当时的实现。

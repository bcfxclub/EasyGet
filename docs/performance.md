# 本地性能基准

2026-12-13 在同一台 Windows x64 机器上对比 [`c019e52`](https://github.com/zzf-857/EasyGet/commit/c019e52dae9ef011119cf021042cc05ed42a5043) 和本轮重构。使用 Release 构建、固定输入和临时数据。结果反映本地计算、布局和存储开销。实际下载速率还取决于来源服务器、网络和外部工具。

## 复测方法

[WorkloadTests](../EasyGet.Tests/Performance/WorkloadTests.cs) 在日常测试中只断言结果。需要测量时，在仓库根目录的独立 PowerShell 会话运行以下命令。对比旧版时，把同一份测试文件放进旧版副本的 `EasyGet.Tests/Performance/`，保留原产品代码。

```powershell
dotnet build EasyGet.sln -c Release
$env:EASYGET_BENCHMARK = '1'
$env:DOTNET_TieredCompilation = '0'
dotnet test EasyGet.Tests/EasyGet.Tests.csproj -c Release --no-build `
  --filter 'FullyQualifiedName~WorkloadTests' --logger 'console;verbosity=detailed'
```

每项先校验一次，再取 9 组样本，每组运行 10 次。每组换算成单次完整处理一批输入的耗时和当前线程托管分配量，分别取中位数。下表为两个版本各跑三轮、交替先后顺序后，各轮中位数的中位数。耗时会受机器负载影响，测试没有固定耗时门槛。

| 工作负载 | 原耗时 ms | 新耗时 ms | 原分配 B | 新分配 B |
|---|---:|---:|---:|---:|
| 识别 1,000 个链接的平台 | 0.791 | 0.435 | 1,052,832 | 320,032 |
| 选择 1,000 个链接的下载通道 | 1.427 | 0.357 | 1,675,856 | 300,496 |
| 清洗 1,000 个文件名 | 0.686 | 0.126 | 1,481,872 | 72,032 |
| 解析 2,000 行输入，保留 1,000 个链接 | 1.761 | 0.729 | 2,021,032 | 575,560 |
| 历史查重，100 个目标都在前 100 条 | 2.689 | 0.154 | 3,340,880 | 250,504 |
| 历史查重，扫描 1,000 条均未命中 | 2.515 | 0.802 | 3,181,024 | 1,232,296 |
| 分组 1,000 条历史记录 | 0.940 | 0.617 | 946,080 | 623,272 |
| 构造 Agent 请求并判断 500 个链接的登录态适用范围 | 1.181 | 0.618 | 1,080,648 | 319,864 |

历史查重只建立待查链接的索引。全部命中后即可停止，全部未命中仍须看完历史。平台识别和下载路由复用解析结果，Agent 在每次请求内复用允许的范围。

## 桌面和存储专项检查

下列结果来自单独的本地诊断，未包含在上述八项测试中。

- 离屏创建页面并在 1120 × 740 下完成首次布局。24 次取样中，设置页 UI 线程的托管分配从 14,215,272 B 降至 1,508,168 B。设置页只创建当前分区，切换到其他分区时才会创建相应控件。这个指标只覆盖首次布局，不代表进程的常驻内存。
- 用 2,000 条合成任务测量队列持久化。快照从 1,821,879 B 降至 281,858 B，保存中位数从 25.55 ms 降至 4.72 ms，恢复从 37.03 ms 降至 8.65 ms。快照省略可恢复的默认值，写入超限时保留上一份有效文件。大小和耗时取决于实际字段内容。

## 生产源码规模

| 范围 | 重构前行数 | 重构后行数 |
|---|---:|---:|
| Desktop | 22,299 | 19,043 |
| Infrastructure | 18,141 | 14,882 |
| Application | 4,177 | 3,396 |
| Core | 4,180 | 3,420 |
| Agent 与 Skill | 773 | 786 |
| 辅助工具 | 2,078 | 1,743 |
| **合计** | **51,648** | **43,270** |

在 `src`、`agent/src`、`agent/skills`、`tools` 内统计 C#、XAML 和 Python 的物理行，含注释和空行。排除测试、依赖缓存和构建目录。生产代码减少 8,378 行（16.2%），未达到 50% 的目标。统一为 UTF-8、LF 且不计 BOM 后，源文件从 2,152,737 B 降至 1,893,907 B。

```powershell
$files = Get-ChildItem -LiteralPath src,agent/src,agent/skills,tools -File -Recurse |
  Where-Object { $_.Extension -in '.cs','.xaml','.py' -and
    $_.FullName -notmatch '[\\/](bin|obj|artifacts|tests?|__pycache__|build|dist|node_modules)[\\/]' }
$files | ForEach-Object { [IO.File]::ReadAllLines($_.FullName).Length } | Measure-Object -Sum
```

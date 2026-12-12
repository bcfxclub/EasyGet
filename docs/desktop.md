# 桌面端使用说明

## 下载与任务管理
- **单视频下载** — 粘贴链接后按 Enter 解析，确认后再按 Enter 开始下载。主按钮随状态切换，下载中可查看已下载字节、暂停和继续。多条链接可直接转到批量页
- **批量下载** — 多 URL 去重后立即全部入队，后台有界并发解析元数据，同平台任务共享认证结果；支持播放列表导入、总进度/完成数量/总速度/ETA 展示、队列筛选和批量控制
- **智能登录与 Cookie** — 按平台选择本机浏览器配置；YouTube 优先复用健康的成功记录或已检测到的登录状态，减少匿名请求触发验证；没有可用登录证据时仍先尝试匿名访问
- **任务控制** — 支持单项停止、暂停、恢复、失败或取消后重试、停止全部未完成任务与清理已结束任务
- **下载历史资料库** — SQLite 持久化存储，支持搜索、合集折叠、自定义整理文件夹、整组/全选、批量移动或删除以及拖拽整理；整理操作不会移动已经下载的本地文件
- **m3u8 视频流下载** — 自动识别 `.m3u8` 或 `.m3n8`，按配置并发下载并校验分片范围，使用 ffmpeg 封装为 MP4。封装失败时保留原始流并按容器命名
- **普通附件下载** — 同一任务内遇到断线时，仅在强 ETag、资源地址、字节范围和总长度一致时续传。遇到不匹配的响应重新获取，避免拼接两版文件
- **央视频专用下载** — 识别 `yangshipin.cn/video/home?vid=...` 页面，使用本机 Edge/Chrome 在隐藏模式下获取当次有效的公开 MP4 地址，支持文件大小预览、进度显示、失败重试与断点续传；不绕过会员、地区或受保护媒体限制。实现与限制见 [央视频识别与下载说明](yangshipin-integration.md)
- **Telegram 媒体下载** — 基于 WTelegramClient 下载已登录账号有权访问的公开或私有频道、群组消息；支持普通消息、话题消息、消息范围与 `tg://privatepost` 深链接，分页查找会话（含归档），支持 HTTP / SOCKS5 代理，下载完成后校验文件大小再保存正式文件；视频／文档最多四块并发，服务器限流时共享等待并降低并发，详情见 [免费账号下载优化](telegram-download-performance.md)
- **智能环境检测** — 启动时自动检测 yt-dlp / ffmpeg，缺失则从官方发布源自动下载安装，并支持在设置页手动重试与更新 yt-dlp
- **应用版本更新** — 设置页可检查 GitHub Release 最新版本，下载 `EasyGet-Setup-vX.Y.Z.exe` 并启动安装器覆盖升级

## 设置
- 默认下载路径、格式、画质设置
- HTTP / SOCKS5 代理支持
- 并发分片数与同时下载数调节，批量下载并发上限可动态更新
- aria2c 外部下载器开关
- 智能 Cookie 默认开启，支持 Chrome、Edge、Firefox、Brave、Chromium、Vivaldi、Opera 和 Opera GX 的多个配置
- 高级手动 Cookie 导入必须绑定平台；Header、JSON 和 Netscape 格式按目标域隔离并使用 Windows DPAPI 加密保存
- 旧版本遗留但尚未归属平台的 Header Cookie 会先进入 DPAPI 加密隔离区，重新打开应用后仍可选择平台完成迁移，不会在退出时静默丢失
- 关闭智能 Cookie 自动探测后，用户主动保存的加密手动 Cookie 仍可使用；可从高级区域按平台独立清除
- JSON 配置自动持久化

## 登录策略

1. EasyGet 按平台和可用登录证据选择凭据，解析与下载共用同一选择策略。
2. YouTube 会先尝试仍健康的历史成功浏览器，再尝试本地检测到登录的浏览器；无此类证据时先匿名访问。其他平台按各自策略处理；遇到明确的登录、年龄、机器人验证或 Cookie 失效错误时自动尝试后续来源。HTTP 429 会停止切换 Cookie，避免继续触发限速。
3. 如果需要本人登录，请在设置的“账号与 Cookie”中选择对应平台并点击“登录并检测”。在平台页面完成登录后重试。
4. 同一平台的批量任务共享一次认证请求，不重复弹窗；不同平台可并行处理。

“智能登录”不会绕过平台登录、验证码、地区限制、付费权限或服务条款。用户从未登录、会话过期或平台要求验证时，仍需在平台官网完成一次正常登录。详细说明见 [Cookie 获取与使用操作手册](guides/cookies.md)。

YouTube 解析失败时，单个下载、批量名称解析及队列任务会展示已脱敏的具体原因，并提示登录验证、Cookie 读取或代理出口的处理方式。解析请求使用有限重试，失败日志不会包含 Cookie 值、浏览器配置路径或代理密码。

## 本机数据

| 数据 | 位置 |
|---|---|
| 配置文件 | `%LocalAppData%/EasyGet/config.json` (包含 Telegram 绑定凭证，独立于项目，防推送泄露) |
| 配置备份 | `%LocalAppData%/EasyGet/config.backup.json` |
| 下载历史 | `%LocalAppData%/EasyGet/history.db` (SQLite) |
| Telegram 登录会话 | `%LocalAppData%/EasyGet/tools/telegram.session` (本地登录凭据，独立于项目，防推送泄露) |
| 手动 Cookie 加密仓库 | `%LocalAppData%/EasyGet/manual-cookies/`（按平台隔离；未归属的旧版内容暂存为加密隔离项；均使用 Windows DPAPI） |
| EasyGet 托管登录会话 | `%LocalAppData%/EasyGet/sessions/<platform>/`（各平台独立 WebView2 用户目录） |
| Cookie 健康元数据 | `%LocalAppData%/EasyGet/cookie-health.json`（仅策略与成功/失败类别，不含 Cookie 值或完整配置路径） |
| Cookie 临时租约 | `%LocalAppData%/EasyGet/temp/cookies/`（仅当前 Windows 用户可访问，进程结束即删除，启动时清理崩溃遗留） |
| 应用更新包 | `%LocalAppData%/EasyGet/updates/` |
| 应用更新日志 | `%LocalAppData%/EasyGet/logs/update.log` |
| 崩溃日志 | `%LocalAppData%/EasyGet/logs/crash_*.txt` |
| yt-dlp | `%LocalAppData%/EasyGet/tools/yt-dlp.exe` |
| ffmpeg | `%LocalAppData%/EasyGet/tools/ffmpeg.exe` |

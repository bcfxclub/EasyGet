using System.ComponentModel;
using System.Net;
using System.Net.Sockets;

namespace EasyGet.Services;

public enum FailureCategory
{
    Authentication,
    Network,
    Proxy,
    Tooling,
    Storage,
    Access,
    RateLimit,
    Unsupported,
    Unknown,
    Unavailable,
    InvalidLink
}

public static class FailureRecoveryActionKeys
{
    public const string OpenAccountSettings = "open_account_settings";
    public const string Retry = "retry";
    public const string OpenProxySettings = "open_proxy_settings";
    public const string RepairTools = "repair_tools";
    public const string ChooseOutputFolder = "choose_output_folder";
    public const string OpenAccessHelp = "open_access_help";
    public const string RetryLater = "retry_later";
    public const string OpenSupport = "open_support";
    public const string OpenDiagnostics = "open_diagnostics";
    public const string CheckLink = "check_link";
}

public sealed record FailureRecoveryAdvice(
    FailureCategory Category,
    string UserMessage,
    string SuggestedActionKey);

/// <summary>
/// Converts raw failures into stable, non-sensitive recovery guidance for the UI.
/// </summary>
public sealed class FailureRecoveryAdvisor
{
    private static readonly FailureRecoveryAdvice Unknown = new(FailureCategory.Unknown,
        "操作未能完成，可导出诊断信息后重试或寻求支持。", FailureRecoveryActionKeys.OpenDiagnostics);
    private static readonly TextRule<FailureCategory> Tools = new(FailureCategory.Tooling,
        ["yt-dlp", "youtube-dl", "ffmpeg", "ffprobe", "aria2"]);

    private static readonly TextRule<FailureRecoveryAdvice>[] Rules =
    [
        new(new(FailureCategory.RateLimit, "平台暂时限制了请求频率，请稍后再试。", FailureRecoveryActionKeys.RetryLater),
            ["http 429", "http error 429", "status code 429", "too many requests", "rate limit", "rate-limit",
             "请求过于频繁", "请求太频繁", "访问频率", "限流", "请求过多", "限制当前 ip"]),
        new(new(FailureCategory.Unavailable, "资源不存在或链接已过期，请重新获取有效链接。", FailureRecoveryActionKeys.CheckLink),
            ["http 404", "http error 404", "http 410", "http error 410"]),
        new(new(FailureCategory.InvalidLink, "服务器拒绝了请求，请核对链接和参数。", FailureRecoveryActionKeys.CheckLink),
            ["http 400", "http error 400"]),
        new(new(FailureCategory.Proxy, "代理连接不可用，请检查代理地址和认证信息。", FailureRecoveryActionKeys.OpenProxySettings),
            ["proxy", "socks", "代理服务器", "代理连接", "代理认证", "代理配置"]),
        new(new(FailureCategory.Authentication, "登录状态不可用或已过期，请重新登录后重试。", FailureRecoveryActionKeys.OpenAccountSettings),
            ["login required", "sign in", "not logged", "authentication required", "authentication failed",
             "invalid credential", "cookie", "http 401", "http 403", "status code 401", "status code 403",
             "unauthorized request", "forbidden", "需要登录", "请登录", "登录状态", "身份验证", "认证失败", "确认不是机器人", "登录验证",
             "需要有效登录", "http error 401", "http error 403", "captcha", "verify you are human", "private video"]),
        new(new(FailureCategory.Tooling, "下载组件缺失或无法运行，请检查并修复运行环境。", FailureRecoveryActionKeys.RepairTools),
            ["yt-dlp", "youtube-dl", "ffmpeg", "ffprobe", "aria2", "executable not found", "tool was not found",
             "missing executable", "找不到可执行", "工具未安装", "组件未安装", "运行环境缺失"]),
        new(new(FailureCategory.Storage, "保存位置不可用或空间不足，请选择其他目录。", FailureRecoveryActionKeys.ChooseOutputFolder),
            ["disk full", "no space left", "insufficient disk", "not enough space", "enospc", "drive not found",
             "directory not found", "path not found", "磁盘空间不足", "磁盘已满", "存储空间不足", "找不到目录", "路径不存在"]),
        new(new(FailureCategory.Access, "文件或目录无法访问，请检查权限及文件占用情况。", FailureRecoveryActionKeys.OpenAccessHelp),
            ["access denied", "permission denied", "unauthorized access", "sharing violation",
             "file is being used", "file is in use", "拒绝访问", "没有权限", "权限不足", "文件被占用", "正在被另一进程使用"]),
        new(new(FailureCategory.Unsupported, "当前链接或媒体类型暂不受支持。", FailureRecoveryActionKeys.OpenSupport),
            ["unsupported url", "unsupported site", "unsupported format", "not supported",
             "no video formats found", "drm protected", "encrypted media", "不支持的链接", "暂不支持", "不受支持", "受 drm 保护"]),
        new(new(FailureCategory.Network, "网络连接失败，请检查网络后重试。", FailureRecoveryActionKeys.Retry),
            ["timed out", "timeout", "name or service not known", "dns", "socket", "connection refused",
             "connection reset", "connection aborted", "network is unreachable", "tls", "ssl", "certificate",
             "http request", "无法连接", "连接超时", "网络不可用", "网络错误", "域名解析", "连接被重置"]),
    ];

    public FailureRecoveryAdvice Advise(Exception? exception)
    {
        if (exception == null)
            return Unknown;

        var exceptions = EnumerateExceptions(exception).ToArray();
        foreach (var ex in exceptions)
        {
            if (ex is not HttpRequestException http)
                continue;
            var status = http.StatusCode switch
            {
                HttpStatusCode.BadRequest => FailureCategory.InvalidLink,
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => FailureCategory.Authentication,
                HttpStatusCode.NotFound or HttpStatusCode.Gone => FailureCategory.Unavailable,
                HttpStatusCode.ProxyAuthenticationRequired => FailureCategory.Proxy,
                HttpStatusCode.TooManyRequests => FailureCategory.RateLimit,
                _ => FailureCategory.Unknown
            };
            if (status != FailureCategory.Unknown)
                return For(status);
        }
        foreach (var rule in Rules)
            foreach (var ex in exceptions)
                if (rule.Matches(ex.Message))
                    return rule.Result;
        foreach (var ex in exceptions)
            if (ClassifyByType(ex) is var kind && kind != FailureCategory.Unknown)
                return For(kind);
        return Unknown;
    }

    public FailureRecoveryAdvice Advise(string? errorMessage)
    {
        if (!string.IsNullOrWhiteSpace(errorMessage))
            foreach (var rule in Rules)
                if (rule.Matches(errorMessage))
                    return rule.Result;
        return Unknown;
    }

    public FailureCategory Classify(string? errorMessage) => Advise(errorMessage).Category;

    private static FailureRecoveryAdvice For(FailureCategory kind)
    {
        foreach (var rule in Rules)
            if (rule.Result.Category == kind)
                return rule.Result;
        return Unknown;
    }

    private static FailureCategory ClassifyByType(Exception exception) => exception switch
    {
        UnauthorizedAccessException => FailureCategory.Access,
        DirectoryNotFoundException or DriveNotFoundException => FailureCategory.Storage,
        FileNotFoundException { FileName: { } path } when Tools.Matches(path) => FailureCategory.Tooling,
        TimeoutException or HttpRequestException or SocketException => FailureCategory.Network,
        NotSupportedException => FailureCategory.Unsupported,
        Win32Exception win32 when win32.NativeErrorCode is 2 or 3 => FailureCategory.Tooling,
        _ => FailureCategory.Unknown
    };

    private static IEnumerable<Exception> EnumerateExceptions(Exception exception)
    {
        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.Flatten().InnerExceptions)
            {
                foreach (var candidate in EnumerateExceptions(inner))
                    yield return candidate;
            }
            yield break;
        }

        for (var current = exception; current is not null; current = current.InnerException)
            yield return current;
    }
}

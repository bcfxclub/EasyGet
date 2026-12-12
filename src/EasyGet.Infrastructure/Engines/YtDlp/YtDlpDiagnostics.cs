using EasyGet.Services.Cookies;

namespace EasyGet.Services;

/// <summary>Redacts process output and translates classified failures into display messages.</summary>
internal static class YtDlpDiagnostics
{
    internal static string RedactCookieArgumentValues(
        string text,
        IReadOnlyList<string> cookieArguments)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(cookieArguments);

        var redacted = text;
        for (var index = 0; index + 1 < cookieArguments.Count; index++)
        {
            var option = cookieArguments[index];
            if (option is not "--cookies" and not "--cookies-from-browser")
                continue;

            var sensitiveValue = cookieArguments[index + 1];
            if (!string.IsNullOrWhiteSpace(sensitiveValue))
            {
                redacted = redacted.Replace(
                    sensitiveValue,
                    "[已隐藏]",
                    StringComparison.OrdinalIgnoreCase);
                if (option == "--cookies-from-browser")
                {
                    var separatorIndex = sensitiveValue.IndexOf(':');
                    if (separatorIndex >= 0 && separatorIndex < sensitiveValue.Length - 1)
                    {
                        var profilePath = sensitiveValue[(separatorIndex + 1)..];
                        redacted = redacted.Replace(
                            profilePath,
                            "[已隐藏]",
                            StringComparison.OrdinalIgnoreCase);
                    }
                }
            }

            index++;
        }

        return SensitiveText.Redact(redacted);
    }

    internal static string BuildDownloadFailureMessage(string url, IEnumerable<string> stderrLines, int exitCode)
    {
        var platform = MediaPlatformResolver.Resolve(url);
        var missingJavaScriptRuntime = false;
        string? lastDiagnosticLine = null;
        var failure = CookieFailureClassifier.Classify(platform.Id, stderrLines.Select(line =>
        {
            if (!string.IsNullOrWhiteSpace(line))
                lastDiagnosticLine = line;
            missingJavaScriptRuntime |= line.Contains("No supported JavaScript runtime", StringComparison.OrdinalIgnoreCase)
                                        || line.Contains("No JavaScript runtime", StringComparison.OrdinalIgnoreCase)
                                        || line.Contains("JavaScript runtime is not available", StringComparison.OrdinalIgnoreCase);
            return line;
        }));
        var lastErrorLine = failure.LastErrorLine;

        if (platform.Id == "douyin" && lastErrorLine?.Contains("Unsupported URL", StringComparison.OrdinalIgnoreCase) == true)
            return "当前下载器未能识别这个抖音地址。请复制具体视频的分享链接或 www.douyin.com/video/视频编号 地址；图文、主页和直播地址不能作为普通视频下载。\n"
                + SensitiveText.Redact(lastErrorLine);

        if (platform.Id == "douyin"
            && failure.Category == CookieFailureCategory.CookieExpired)
        {
            return "抖音要求使用刚刷新的网站 Cookie（不一定需要登录）。请先在浏览器中打开并刷新抖音页面，并确认 yt-dlp 已更新后重试；如仍失败，请在智能登录设置中重新检测抖音。";
        }

        if (platform.Id == "douyin"
            && failure.Category is CookieFailureCategory.AuthenticationRequired
                or CookieFailureCategory.CookieStoreLocked
                or CookieFailureCategory.CookieDecryptFailed
                or CookieFailureCategory.CookieExpired
                or CookieFailureCategory.BotChallenge)
        {
            return "抖音需要有效登录状态，但本机浏览器 Cookie 不可用或已失效。EasyGet 会继续尝试其他浏览器；如仍失败，请在智能登录设置中重新登录抖音。";
        }

        if (platform.Id == "tiktok"
            && failure.Category == CookieFailureCategory.RateLimited)
        {
            return "TikTok 已限制当前 IP 或访问频率。请稍后重试，或检查代理节点、网络出口与内容所在地区是否匹配。";
        }

        if (platform.Id == "tiktok"
            && failure.Category is CookieFailureCategory.AuthenticationRequired
                or CookieFailureCategory.CookieStoreLocked
                or CookieFailureCategory.CookieDecryptFailed
                or CookieFailureCategory.CookieExpired
                or CookieFailureCategory.BotChallenge)
        {
            return "TikTok 需要有效登录状态，或当前访问触发了平台验证。EasyGet 已尝试可用 Cookie；如仍失败，请在智能登录设置中重新登录 TikTok。";
        }

        if (platform.Id == "youtube" && failure.Category == CookieFailureCategory.RateLimited)
            return "YouTube 返回 HTTP 429（请求过多），当前网络出口已被限制。请暂停重试、稍后再试，或更换可正常访问 YouTube 的代理节点。";

        if (platform.Id == "youtube" && failure.Category == CookieFailureCategory.BotChallenge)
            return "YouTube 下载被风控拦截，要求登录并确认不是机器人。请先在浏览器打开视频并完成验证，再到设置的账号与 Cookie 中检测 YouTube 登录状态；如仍失败，请检查代理节点。";

        if (platform.Id == "youtube"
            && failure.Category is CookieFailureCategory.CookieStoreLocked
                or CookieFailureCategory.CookieDecryptFailed)
        {
            return "YouTube 的浏览器 Cookie 无法读取或解密。请关闭占用 Cookie 数据库的浏览器后重试；如仍失败，请在设置的账号与 Cookie 中重新登录 YouTube，或导入有效 Cookie。";
        }

        if (platform.Id == "youtube"
            && failure.Category is CookieFailureCategory.AuthenticationRequired or CookieFailureCategory.CookieExpired)
            return "YouTube 需要有效登录状态，当前 Cookie 不可用或已过期。请在浏览器确认账号能播放此视频，再到设置的账号与 Cookie 中重新检测 YouTube。";

        if (platform.Id == "youtube" && failure.Category == CookieFailureCategory.NetworkFailure)
            return "无法连接 YouTube。请检查代理、网络连接和节点是否能打开这个视频。";

        if (platform.Id == "youtube" && missingJavaScriptRuntime)
            return "YouTube 解析缺少可用的 JavaScript 运行时。请安装 Deno 并加入 PATH，更新 yt-dlp 后重新启动 EasyGet。";

        if (platform.Id == "bilibili"
            && failure.Category == CookieFailureCategory.BotChallenge)
        {
            return "B 站返回 412 Precondition Failed，通常是请求头或站点风控校验导致。EasyGet 已自动补充 B 站请求头；如果仍失败，请稍后重试或更新 yt-dlp。";
        }

        return (lastErrorLine ?? lastDiagnosticLine) is not { } errorLine
            ? $"yt-dlp exit code: {exitCode}"
            : SensitiveText.Redact(errorLine);
    }

    internal static string BuildDownloadFailureMessageForAttempts(
        string url,
        IReadOnlyList<string> allStderr,
        IReadOnlyList<string> lastStderr,
        int exitCode)
    {
        ArgumentNullException.ThrowIfNull(allStderr);
        ArgumentNullException.ThrowIfNull(lastStderr);

        var platform = MediaPlatformResolver.Resolve(url);
        var terminalFailure = CookieFailureClassifier.Classify(platform.Id, lastStderr);
        var terminalErrorIsDefinitive = terminalFailure.Category is
            CookieFailureCategory.NetworkFailure
            or CookieFailureCategory.RateLimited
            or CookieFailureCategory.UnrelatedFailure;
        var diagnosticLines = terminalErrorIsDefinitive || allStderr.Count == 0
            ? lastStderr
            : allStderr;

        return BuildDownloadFailureMessage(url, diagnosticLines, exitCode);
    }

}

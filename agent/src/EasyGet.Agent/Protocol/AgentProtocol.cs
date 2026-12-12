using EasyGet.Services.Cookies;

namespace EasyGet.Services.Agent;

internal sealed record AgentRequest(string Command)
{
    private readonly string[] _urls = [];
    private readonly HashSet<string> _platforms = [];

    // A record copy that replaces URLs must also replace the allowed origin set.
    public string[] Urls
    {
        get => _urls;
        init
        {
            _urls = value!;
            _platforms = value is { Length: <= 500 }
                ? value.Select(CredentialPlatform).OfType<string>().ToHashSet(StringComparer.Ordinal) : [];
        }
    }
    public bool Anonymous { get; init; }
    public string? OutputDirectory { get; init; }
    public string? Format { get; init; }
    public string? Quality { get; init; }
    public string? FormatId { get; init; }
    public string? Subtitle { get; init; }
    public int TimeoutSeconds { get; init; } = 3600;
    public bool Playlist { get; init; }
    public int[]? Indices { get; init; }
    public bool IncludeAttachments { get; init; }

    internal bool IsValid()
    {
        if (Urls is null || TimeoutSeconds is < 1 or > 86400)
            return false;
        if (Command != "download" && (OutputDirectory != null || Format != null || Quality != null
            || FormatId != null || Subtitle != null || Playlist || Indices != null || IncludeAttachments))
            return false;
        if (Command is "doctor" or "setup")
            return Urls.Length == 0;
        if (Command is not ("plan" or "inspect" or "playlist" or "download")
            || Urls.Length is < 1 or > 500 || !Urls.All(IsMediaUrl))
            return false;
        if ((Playlist || Command == "playlist") && Urls.Length != 1)
            return false;
        if (!Playlist && (Indices != null || IncludeAttachments))
            return false;
        if (Indices is { Length: 0 } || Indices?.Any(index => index <= 0) == true)
            return false;
        if (OutputDirectory != null && !IsLocalDirectory(OutputDirectory))
            return false;
        if (FormatId != null && (FormatId.Length is < 1 or > 80 || Quality != null || Playlist
            || Urls.Length != 1 || FormatId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'))))
            return false;
        return (Format == null || MediaOptions.SupportedFormats.Contains(Format))
            && (Quality == null || MediaOptions.SupportedQualities.Contains(Quality))
            && (Subtitle == null || MediaOptions.SupportedSubtitles.Contains(Subtitle));
    }

    internal static bool IsLocalDirectory(string? path)
        => path is { Length: >= 3 } && char.IsAsciiLetter(path[0]) && path[1] == ':'
            && path[2] is '\\' or '/' && !path[2..].Contains(':') && !path.Contains('\0');

    internal static bool IsMediaUrl(string? url)
        => !string.IsNullOrWhiteSpace(url) && url.Length <= 16384
            && !url.Contains('\\') && !url.Any(char.IsControl)
            && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.UserInfo.Length == 0 && uri.Host.Length > 0
            && (uri.Scheme is "http" or "https" || TelegramLinkParser.Parse(url) is not null);

    internal bool CanUseCredentials(string url)
        => !Anonymous && CredentialPlatform(url) is { } id && _platforms.Contains(id);

    private static string? CredentialPlatform(string? url)
        => url is { Length: <= 16384 } && !url.Contains('\\') && !url.Any(char.IsControl)
            && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https"
            && uri.IsDefaultPort && uri.UserInfo.Length == 0 && !DownloadRouteResolver.IsStreamPath(uri.AbsolutePath)
            ? MediaPlatformResolver.FindByHost(uri.Host)?.Id : null;
}

internal sealed record AgentResponse(bool Ok, AgentError? Error = null,
    IReadOnlyList<AgentItem>? Items = null, object? Tools = null)
{
    public int Protocol => 1;
    internal static AgentResponse Failed(AgentError error) => new(false, error);
}

internal sealed record AgentItem(int Index, string Engine, string Platform, string Access)
{
    public bool Ok => Error == null;
    public AgentError? Error { get; init; }
    public string? Title { get; init; }
    public double? DurationSeconds { get; init; }
    public long? Bytes { get; init; }
    public object? Formats { get; init; }
    public int? AttachmentCount { get; init; }
    public string[]? Files { get; init; }
}

internal sealed record AgentError(string Code, string Message, string NextAction)
{
    public static AgentError Invalid { get; } = new("invalid_request",
        "请检查命令、链接、绝对保存目录和下载选项。", "check_request");
    public static AgentError Timeout { get; } = new("timeout",
        "已达到请求时限，未完成的任务已停止。", "check_files");
    public static AgentError Login { get; } = new("authentication_required",
        "请在本机浏览器或 EasyGet 的账号设置中完成登录与验证。", "sign_in");
    public static AgentError TelegramLogin { get; } = new("telegram_login_required",
        "请先在 EasyGet 设置中完成 Telegram 授权，匿名模式不可使用该会话。", "sign_in");
    public static AgentError MissingTool { get; } = new("missing_tool",
        "缺少本次下载需要的本机组件，请运行 doctor 检查。", "setup");

    // Only return fixed messages. Exceptions can contain signed URLs, headers, local paths or proxy credentials.
    internal static AgentError From(Exception error)
    {
        if (error is OperationCanceledException)
            return Timeout;
        var message = error.Message;
        if (message.Contains("Telegram") && (message.Contains("授权") || message.Contains("登录")))
            return TelegramLogin;
        var advice = new FailureRecoveryAdvisor().Advise(error);
        return advice.Category switch
        {
            FailureCategory.Authentication => Login,
            FailureCategory.RateLimit => new("rate_limited", advice.UserMessage, advice.SuggestedActionKey),
            FailureCategory.InvalidLink => new("invalid_link", advice.UserMessage, advice.SuggestedActionKey),
            _ => new(advice.Category.ToString().ToLowerInvariant(), advice.UserMessage, advice.SuggestedActionKey)
        };
    }
}

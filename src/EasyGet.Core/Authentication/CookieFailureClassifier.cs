namespace EasyGet.Services.Cookies;

public enum CookieFailureCategory
{
    None,
    AuthenticationRequired,
    CookieStoreLocked,
    CookieDecryptFailed,
    CookieExpired,
    BotChallenge,
    RateLimited,
    NetworkFailure,
    UnrelatedFailure
}

public sealed record CookieFailure(
    CookieFailureCategory Category,
    bool ShouldTryNextCookieSource,
    string? LastErrorLine);

public static class CookieFailureClassifier
{
    public static CookieFailure Classify(string platformId, IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(platformId);
        ArgumentNullException.ThrowIfNull(lines);

        var normalizedPlatformId = platformId.Trim().ToLowerInvariant();
        var category = CookieFailureCategory.None;
        string? lastErrorLine = null;

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            if (line.Contains("ERROR", StringComparison.OrdinalIgnoreCase))
                lastErrorLine = line;

            category = ChooseHigherPriority(category, Match(normalizedPlatformId, line));
        }

        var shouldRetry = category is CookieFailureCategory.AuthenticationRequired
            or CookieFailureCategory.CookieStoreLocked
            or CookieFailureCategory.CookieDecryptFailed
            or CookieFailureCategory.CookieExpired
            or CookieFailureCategory.BotChallenge;

        return new CookieFailure(category, shouldRetry, lastErrorLine);
    }

    // Match order within a single line differs from precedence across several diagnostics.
    private static readonly TextRule<CookieFailureCategory>[] Common =
    [
        new(CookieFailureCategory.RateLimited, ["HTTP Error 429", "Too Many Requests", "rate limit", "ratelimit"]),
        new(CookieFailureCategory.NetworkFailure, [
            "timed out", "Temporary failure in name resolution", "Name or service not known", "No such host",
            "DNS", "Connection refused", "Network is unreachable", "Unable to connect", "Proxy Error",
            "Proxy Authentication Required", "HTTP Error 407", "could not be resolved", "certificate verify failed"]),
        new(CookieFailureCategory.CookieDecryptFailed, [
            "Failed to decrypt with DPAPI", "Unable to decrypt cookie", "Could not decrypt cookie",
            "cookie decryption failed", "Key not valid for use in specified state",
            "指定状态下使用的密钥无效", "数据无效", "The data is invalid"]),
        new(CookieFailureCategory.CookieStoreLocked, [
            "Could not copy Chrome cookie database", "Could not copy cookie database",
            "cookie database is locked", "database is locked while reading cookies", "failed to access cookie database"]),
        new(CookieFailureCategory.CookieExpired, ["Fresh cookies", "cookies have expired",
            "cookies are no longer valid", "cookie has expired", "cookie is expired"])
    ];

    private static readonly TextRule<CookieFailureCategory>[] Login =
    [
        new(CookieFailureCategory.AuthenticationRequired, ["login required", "authentication required",
            "without authentication", "sign in to view", "please log in", "please login", "login to continue",
            "cookies are required", "Private video", "members-only", "HTTP Error 401", "Unauthorized"]),
        new(CookieFailureCategory.BotChallenge, ["captcha", "verify you are human", "verify that you are human"])
    ];

    private static CookieFailureCategory Match(string platform, string line)
    {
        bool Has(string part) => line.Contains(part, StringComparison.OrdinalIgnoreCase);
        if (platform == "tiktok" && Has("IP address is blocked"))
            return CookieFailureCategory.RateLimited;
        foreach (var rule in Common)
            if (rule.Matches(line))
                return rule.Result;

        // A bare YouTube 403 is not evidence of a challenge. Avoid matching a locale-specific apostrophe.
        switch (platform)
        {
            case "youtube" when Has("Sign in to confirm") && Has("not a bot"):
            case "bilibili" when Has("HTTP Error 412") || Has("Precondition Failed"):
            case "douyin" or "tiktok" when Has("HTTP Error 403"):
                return CookieFailureCategory.BotChallenge;
            case "youtube" when Has("Sign in to confirm your age") || Has("age-restricted")
                || Has("This video may be inappropriate for some users"):
            case "tiktok" when Has("TikTok is requiring login") || Has("log in for access") || Has("log into an account"):
                return CookieFailureCategory.AuthenticationRequired;
        }
        foreach (var rule in Login)
            if (rule.Matches(line))
                return rule.Result;
        return CookieFailureCategory.UnrelatedFailure;
    }

    private static CookieFailureCategory ChooseHigherPriority(
        CookieFailureCategory current,
        CookieFailureCategory candidate)
        => GetPriority(candidate) > GetPriority(current) ? candidate : current;

    private static int GetPriority(CookieFailureCategory category)
        => category switch
        {
            CookieFailureCategory.None => 0,
            CookieFailureCategory.UnrelatedFailure => 10,
            CookieFailureCategory.CookieStoreLocked => 30,
            CookieFailureCategory.CookieDecryptFailed => 35,
            CookieFailureCategory.NetworkFailure => 40,
            CookieFailureCategory.AuthenticationRequired => 70,
            CookieFailureCategory.CookieExpired => 80,
            CookieFailureCategory.BotChallenge => 90,
            CookieFailureCategory.RateLimited => 100,
            _ => 0
        };
}

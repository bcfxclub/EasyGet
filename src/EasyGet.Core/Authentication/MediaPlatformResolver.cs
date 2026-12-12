using System.Security.Cryptography;
using System.Text;

namespace EasyGet.Services.Cookies;

public sealed record MediaPlatformDefinition(
    string Id,
    string DisplayName,
    Uri LoginUri,
    IReadOnlyList<string> CookieDomains,
    bool AnonymousFirst = true)
{
    public string StorageKey
    {
        get
        {
            if (!string.Equals(Id, "generic", StringComparison.Ordinal))
                return Id;

            var scope = CookieDomains.FirstOrDefault()?.Trim().TrimStart('.').ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(scope))
                return "generic-invalid";

            var hash = Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(scope)))
                .ToLowerInvariant();
            return $"generic-{hash[..32]}";
        }
    }
}

public static class MediaPlatformResolver
{
    private static readonly MediaPlatformDefinition Invalid = new("generic", "通用网站", new("about:blank"), []);

    // A redirect host may identify the service without being a cookie domain.
    // Keep those two allowlists separate from display-only directory aliases.
    private static readonly Registration[] Platforms =
    [
        Register("youtube", "YouTube", "https://accounts.google.com/ServiceLogin?service=youtube",
            ["youtube.com", "youtu.be"], cookies: ["youtube.com", "google.com"]),
        Register("bilibili", "哔哩哔哩", "https://passport.bilibili.com/login",
            ["bilibili.com", "b23.tv"], cookies: ["bilibili.com"], anonymousFirst: false),
        Register("douyin", "抖音", "https://www.douyin.com/", ["douyin.com", "iesdouyin.com"]),
        Register("tiktok", "TikTok", "https://www.tiktok.com/login", ["tiktok.com"]),
        Register("twitter", "X / Twitter", "https://x.com/i/flow/login", ["x.com", "twitter.com"]),
        Register("instagram", "Instagram", "https://www.instagram.com/accounts/login/", ["instagram.com"]),
        Register("facebook", "Facebook", "https://www.facebook.com/login", ["facebook.com"]),
        Register("kuaishou", "快手", "https://www.kuaishou.com/", ["kuaishou.com"]),
        Register("xiaohongshu", "小红书", "https://www.xiaohongshu.com/", ["xiaohongshu.com", "xhslink.com"]),
        Register("weibo", "微博", "https://weibo.com/login.php", ["weibo.com"]),
        Register("twitch", "Twitch", "https://www.twitch.tv/login", ["twitch.tv"])
    ];

    private sealed record Registration(MediaPlatformDefinition Definition, string[] Hosts);

    private static Registration Register(string id, string name, string login, string[] hosts,
        string[]? cookies = null, bool anonymousFirst = true)
        => new(new(id, name, new Uri(login), Array.AsReadOnly(cookies ?? hosts), anonymousFirst), hosts);

    public static IReadOnlyList<MediaPlatformDefinition> KnownPlatforms { get; } =
        Array.AsReadOnly(Platforms.Select(p => p.Definition).ToArray());

    internal static MediaPlatformDefinition? FindByHost(string host)
    {
        foreach (var platform in Platforms)
            foreach (var domain in platform.Hosts)
                if (HostMatches(host, domain))
                    return platform.Definition;
        return null;
    }

    public static MediaPlatformDefinition Resolve(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0)
            return Invalid;

        return FindByHost(uri.Host) ?? new MediaPlatformDefinition("generic", uri.Host,
            new Uri(uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped) + "/"), Array.AsReadOnly([uri.Host]));
    }

    public static bool HostMatches(string host, string domain)
        => host.EndsWith(domain, StringComparison.OrdinalIgnoreCase)
            && (host.Length == domain.Length || host[host.Length - domain.Length - 1] == '.');
}

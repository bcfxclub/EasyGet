using EasyGet.Services.Cookies;

namespace EasyGet.Services;

internal static class PlatformDirectoryPolicy
{
    // Folder aliases never grant access to a login session.
    private static readonly Dictionary<string, string> Folders = BuildFolders();
    private static readonly Dictionary<string, string> Aliases = BuildAliases();
    private static readonly (string Host, string Id)[] ExtraHosts =
    [
        ("youtube-nocookie.com", "youtube"), ("tiktokv.com", "tiktok"), ("t.co", "twitter"),
        ("instagr.am", "instagram"), ("fb.watch", "facebook"), ("weibo.cn", "weibo"),
        ("gifshow.com", "kuaishou"), ("iqiyi.com", "iqiyi"), ("youku.com", "youku"),
        ("v.qq.com", "tencent"), ("video.qq.com", "tencent"), ("wetv.vip", "tencent"),
        ("nicovideo.jp", "niconico"), ("nico.ms", "niconico"), ("vimeo.com", "vimeo"),
        ("yangshipin.cn", "yangshipin"), ("t.me", "telegram"), ("telegram.me", "telegram"),
        ("telegram.org", "telegram")
    ];

    private static Dictionary<string, string> BuildFolders()
    {
        var map = MediaPlatformResolver.KnownPlatforms.ToDictionary(p => p.Id, p => p.DisplayName);
        map["twitter"] = "Twitter(X)";
        map["iqiyi"] = "爱奇艺";
        map["youku"] = "优酷";
        map["tencent"] = "腾讯视频";
        map["niconico"] = "NicoNico";
        map["vimeo"] = "Vimeo";
        map["yangshipin"] = "央视频";
        map["telegram"] = "Telegram";
        map["m3u8"] = "M3U8";
        return map;
    }

    private static Dictionary<string, string> BuildAliases()
    {
        var map = Folders.Values.ToDictionary(name => name, StringComparer.OrdinalIgnoreCase);
        map["抖音视频下载"] = Folders["douyin"];
        map["Youtube视频下载"] = Folders["youtube"];
        map["X"] = Folders["twitter"];
        return map;
    }

    internal static bool TryResolveCanonicalFolder(string? platform, string? url, out string folder)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            var id = MediaPlatformResolver.FindByHost(uri.Host)?.Id;
            if (id != null && Folders.TryGetValue(id, out folder!))
                return true;
            foreach (var alias in ExtraHosts)
                if (MediaPlatformResolver.HostMatches(uri.Host, alias.Host))
                    return Folders.TryGetValue(alias.Id, out folder!);
        }

        var extractor = new string([.. (platform ?? "").Where(char.IsLetterOrDigit)]).ToLowerInvariant();
        folder = extractor switch
        {
            "x" or "space" => Folders["twitter"],
            "qq" => Folders["tencent"],
            _ => Folders.FirstOrDefault(pair => extractor.StartsWith(pair.Key, StringComparison.Ordinal)).Value ?? ""
        };
        return folder.Length > 0;
    }

    internal static bool TryCanonicalizeDirectoryName(string? name, out string folder)
    {
        folder = Aliases.GetValueOrDefault(name ?? "", "");
        return folder.Length > 0;
    }

    internal static string ResolveCategorizedDirectory(string basePath, string canonicalFolder)
    {
        if (string.IsNullOrWhiteSpace(basePath))
            throw new ArgumentException("下载根目录不能为空。", nameof(basePath));
        if (!TryCanonicalizeDirectoryName(canonicalFolder, out var folder))
            throw new ArgumentException("目录名称不是受支持的平台规范目录。", nameof(canonicalFolder));

        var path = Path.TrimEndingDirectorySeparator(basePath.Trim());
        if (TryCanonicalizeDirectoryName(Path.GetFileName(path), out _))
            path = Path.GetDirectoryName(path) ?? "";
        return Path.Combine(path, folder);
    }
}

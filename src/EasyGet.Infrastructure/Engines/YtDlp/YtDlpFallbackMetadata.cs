using EasyGet.Services.Cookies;

namespace EasyGet.Services;

/// <summary>Derives a stable media title when a supported short-video site has no preview.</summary>
internal static class YtDlpFallbackMetadata
{
    internal static VideoInfo? BuildPlatformFallbackVideoInfo(string url)
        => MediaPlatformResolver.Resolve(url).Id switch
        {
            "douyin" => BuildDouyinFallbackVideoInfo(url),
            "tiktok" => BuildTikTokFallbackVideoInfo(url),
            _ => null
        };

    internal static VideoInfo BuildDouyinFallbackVideoInfo(string url)
    {
        var id = SanitizeFallbackStableId(DouyinUrlParser.Parse(url).Id);
        return new VideoInfo
        {
            Title = string.IsNullOrWhiteSpace(id) ? "Douyin_Video" : $"Douyin_{id}",
            Platform = "Douyin",
            Duration = 0,
            Thumbnail = "",
            FileSize = 0,
            Url = url
        };
    }

    internal static VideoInfo BuildTikTokFallbackVideoInfo(string url)
    {
        var id = ExtractTikTokStableId(url);
        return new VideoInfo
        {
            Title = string.IsNullOrWhiteSpace(id) ? "TikTok_Video" : $"TikTok_{id}",
            Platform = "TikTok",
            Duration = 0,
            Thumbnail = "",
            FileSize = 0,
            Url = url
        };
    }

    private static string ExtractTikTokStableId(string url)
    {
        if (MediaPlatformResolver.Resolve(url).Id != "tiktok"
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "";
        }

        var segments = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index + 1 < segments.Length; index++)
        {
            if ((segments[index].Equals("video", StringComparison.OrdinalIgnoreCase)
                    || segments[index].Equals("embed", StringComparison.OrdinalIgnoreCase))
                && segments[index + 1].All(char.IsDigit))
            {
                return segments[index + 1];
            }
        }

        string? token = null;
        if (uri.Host.Equals("vm.tiktok.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("vt.tiktok.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("t.tiktok.com", StringComparison.OrdinalIgnoreCase))
        {
            token = segments.FirstOrDefault();
        }
        else if (segments.Length > 1
                 && segments[0].Equals("t", StringComparison.OrdinalIgnoreCase))
        {
            token = segments[1];
        }

        return SanitizeFallbackStableId(token);
    }

    private static string SanitizeFallbackStableId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";

        var chars = value
            .Where(c => char.IsLetterOrDigit(c) || c is '-' or '_')
            .ToArray();

        return new string(chars);
    }
}

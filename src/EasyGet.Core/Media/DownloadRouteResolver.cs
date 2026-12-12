namespace EasyGet.Services;

internal enum DownloadEngine
{
    YtDlp,
    M3u8,
    Telegram,
    Resource
}

internal static class DownloadRouteResolver
{
    public static bool IsM3u8Url(string? url)
        => !string.IsNullOrWhiteSpace(url) && IsStreamPath(
            Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : RawPath(url));

    private static ReadOnlySpan<char> RawPath(string? url)
    {
        var path = url.AsSpan().Trim();
        var end = path.IndexOfAny('?', '#');
        return end < 0 ? path : path[..end];
    }

    internal static bool IsStreamPath(ReadOnlySpan<char> path)
        => path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".m3n8", StringComparison.OrdinalIgnoreCase);

    internal static DownloadEngine Resolve(string? url, bool resourceHint = false)
        => Classify(url, resourceHint, out _, out _);

    private static DownloadEngine Classify(string? url, bool resourceHint, out Uri? uri,
        out (string target, int start, int? end) telegram)
    {
        telegram = default;
        Uri.TryCreate(url, UriKind.Absolute, out uri);
        if (IsStreamPath(uri == null ? RawPath(url) : uri.AbsolutePath))
            return DownloadEngine.M3u8;

        if (uri != null)
        {
            var message = TelegramLinkParser.ParseMessage(uri, out var comment);
            if (comment)
                throw new NotSupportedException("暂不支持 Telegram 评论链接，请复制讨论组内具体消息链接后重试。");
            if (message is { } link)
            {
                telegram = link;
                return DownloadEngine.Telegram;
            }
        }
        return resourceHint || HttpResourceType.IsResource(uri) ? DownloadEngine.Resource : DownloadEngine.YtDlp;
    }

    internal static bool TryCreateLocalVideoInfo(string url, out VideoInfo info, DateTime? now = null,
        bool resourceHint = false, string? resourceExtensionHint = null, string? resourceMimeType = null)
    {
        var engine = Classify(url, resourceHint, out var uri, out var message);
        info = engine switch
        {
            DownloadEngine.M3u8 => new VideoInfo
            {
                Url = url, Platform = "M3U8", Title = StreamTitle(uri, now ?? DateTime.Now)
            },
            DownloadEngine.Telegram => new VideoInfo
            {
                Url = url, Platform = "Telegram",
                Title = $"TG_{message.target}_{message.start}" + (message.end is int end ? $"-{end}" : "")
            },
            DownloadEngine.Resource => new VideoInfo
            {
                Url = url, Platform = "HTTP资源", IsResource = true,
                Title = ResourceTitle(uri), MimeType = resourceMimeType?.Trim() ?? "",
                Extension = HttpResourceType.GetExtension(uri, resourceExtensionHint, resourceMimeType)
            },
            _ => null!
        };
        return info != null;
    }

    private static string ResourceTitle(Uri? uri)
    {
        var name = Path.GetFileName(Uri.UnescapeDataString(uri?.AbsolutePath ?? ""));
        if (string.IsNullOrWhiteSpace(name))
            return "课程资源";
        var title = Path.GetFileNameWithoutExtension(name);
        return string.IsNullOrWhiteSpace(title) ? name : title;
    }

    private static string StreamTitle(Uri? uri, DateTime now)
    {
        var title = Path.GetFileNameWithoutExtension(uri?.AbsolutePath);
        return string.IsNullOrWhiteSpace(title) || title.Equals("index", StringComparison.OrdinalIgnoreCase)
            || title.Equals("playlist", StringComparison.OrdinalIgnoreCase) ? $"M3U8_{now:yyyyMMdd_HHmmss}" : title;
    }
}

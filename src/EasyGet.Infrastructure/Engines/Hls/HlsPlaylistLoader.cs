namespace EasyGet.Services;

/// <summary>加载媒体清单，按最终响应 URL 解析重定向并在有限嵌套内选择码率最高的变体。</summary>
internal static class HlsPlaylistLoader
{
    private const int MaxPlaylistNestingDepth = 4;

    internal static async Task<M3u8MediaPlaylist> LoadAsync(
        HttpClient httpClient, string initialUrl, Action<string>? logCallback, CancellationToken ct)
    {
        logCallback?.Invoke("[m3u8] 正在获取 m3u8 文件清单...");
        string content;
        string url;
        try
        {
            (content, url) = await GetPlaylistContentWithRetryAsync(httpClient, initialUrl, logCallback, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new Exception($"无法获取 m3u8 文件: {ex.Message}", ex);
        }

        for (var depth = 0; depth < MaxPlaylistNestingDepth; depth++)
        {
            if (!HlsPlaylistParser.TryParseMasterPlaylist(content, url, out var variants))
                return HlsPlaylistParser.ParseMediaPlaylist(content, url);

            var selected = variants
                .OrderByDescending(variant => variant.Bandwidth)
                .ThenByDescending(variant => variant.Height)
                .FirstOrDefault() ?? throw new NotSupportedException("M3U8 主播放列表没有可用的媒体变体。");
            logCallback?.Invoke(
                $"[m3u8] 检测到主播放列表，选择最高码率变体: {selected.Bandwidth} bps"
                + (selected.Height > 0 ? $" ({selected.Height}p)" : ""));
            (content, url) = await GetPlaylistContentWithRetryAsync(httpClient, selected.Url, logCallback, ct);
        }

        throw new NotSupportedException("M3U8 子播放列表嵌套层级过深，已停止解析。");
    }

    private static Task<(string Content, string Url)> GetPlaylistContentWithRetryAsync(
        HttpClient client, string url, Action<string>? log, CancellationToken ct)
        // 使用最终响应地址解析相对分片路径，包含清单的重定向。
        => HttpTransferRetry.GetBufferedAsync(client, url, "清单", async response =>
            (await response.Content.ReadAsStringAsync(ct), response.RequestMessage?.RequestUri?.AbsoluteUri ?? url), log, ct);
}

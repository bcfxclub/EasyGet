using System.IO;
using System.Net.Http;

namespace EasyGet.Services;

/// <summary>加载媒体清单，按最终响应 URL 解析重定向并在有限嵌套内选择码率最高的变体。</summary>
internal static class HlsPlaylistLoader
{
    private const int ManifestMaxRetries = 3;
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
                .FirstOrDefault();
            if (selected is null)
                throw new NotSupportedException("M3U8 主播放列表没有可用的媒体变体。");

            logCallback?.Invoke(
                $"[m3u8] 检测到主播放列表，选择最高码率变体: {selected.Bandwidth} bps"
                + (selected.Height > 0 ? $" ({selected.Height}p)" : ""));
            (content, url) = await GetPlaylistContentWithRetryAsync(httpClient, selected.Url, logCallback, ct);
        }

        throw new NotSupportedException("M3U8 子播放列表嵌套层级过深，已停止解析。");
    }

    private static async Task<(string Content, string Url)> GetPlaylistContentWithRetryAsync(
        HttpClient httpClient,
        string url,
        Action<string>? logCallback,
        CancellationToken ct)
    {
        Exception? lastException = null;
        for (var attempt = 1; attempt <= ManifestMaxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // 使用最终响应地址解析相对分片路径，包含清单的重定向。
                using var response = await httpClient.GetAsync(url, ct);
                HttpTransferRetry.EnsureSuccess(response);
                return (await response.Content.ReadAsStringAsync(ct), response.RequestMessage?.RequestUri?.AbsoluteUri ?? url);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                lastException = ex;
                if (attempt == ManifestMaxRetries || HttpTransferRetry.Delay(ex, attempt) is not { } delay)
                    break;

                logCallback?.Invoke($"[m3u8] 清单请求失败，将在第 {attempt} 次重试: {ex.Message}");
                await Task.Delay(delay, ct);
            }
        }

        throw new IOException($"无法获取 M3U8 清单: {lastException?.Message}", lastException);
    }
}

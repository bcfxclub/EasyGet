using System.Net;
using System.Net.Sockets;

namespace EasyGet.Services;

/// <summary>只重试暂时性网络故障，不重试权限、内容校验和本地写入错误。</summary>
internal static class HttpTransferRetry
{
    internal static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
            && response.Headers.RetryAfter is { } retryAfter)
        {
            var delay = retryAfter.Delta ?? retryAfter.Date.GetValueOrDefault() - DateTimeOffset.UtcNow;
            throw new ServerBusyException(response.StatusCode, delay);
        }

        response.EnsureSuccessStatusCode();
    }

    // 超出自动等待上限时停止，避免在服务器指定的时间前重试。
    internal static TimeSpan? Delay(Exception error, int attempt)
    {
        if (error is ServerBusyException busy)
        {
            if (busy.Delay > TimeSpan.FromMinutes(1))
                return null;
            if (busy.Delay > TimeSpan.Zero)
                return busy.Delay;
        }
        else if (error is not (
                     HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout
                         or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
                         or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout }
                     or HttpIOException or EndOfStreamException or IOException { InnerException: SocketException }
                     or TimeoutException or TaskCanceledException))
        {
            return null;
        }

        // 并发的 HLS 分片不要在同一时刻再次打满连接。
        return TimeSpan.FromMilliseconds(350 * attempt + Random.Shared.Next(150));
    }

    internal static async Task<T> GetBufferedAsync<T>(HttpClient client, string url, string part,
        Func<HttpResponseMessage, Task<T>> read, Action<string>? log, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var response = await client.GetAsync(url, ct);
                EnsureSuccess(response);
                return await read(response);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException
                                       or System.Security.Cryptography.CryptographicException)
            {
                ct.ThrowIfCancellationRequested();
                if (attempt >= 3 || Delay(ex, attempt) is not { } delay)
                    throw new IOException($"无法获取 M3U8 {part}: {ex.Message}", ex);

                log?.Invoke($"[m3u8] {part}请求失败，将在第 {attempt} 次重试: {ex.Message}");
                await Task.Delay(delay, ct);
            }
        }
    }

    private sealed class ServerBusyException(HttpStatusCode status, TimeSpan delay)
        : HttpRequestException($"服务器繁忙（HTTP {(int)status}），请稍后重试。", null, status)
    {
        internal TimeSpan Delay { get; } = delay;
    }
}

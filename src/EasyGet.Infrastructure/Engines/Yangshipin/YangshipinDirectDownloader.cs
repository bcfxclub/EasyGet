using System.Net;
using System.Net.Http.Headers;

namespace EasyGet.Services;

internal sealed class YangshipinDirectDownloader : IYangshipinDirectDownloader
{
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
        + "(KHTML, like Gecko) Chrome/147.0.0.0 Safari/537.36";
    private const int DownloadBufferSize = 128 * 1024;
    private const int MaxInterruptedResumeAttempts = 3;
    private const int MaxRedirects = 5;
    private readonly ConfigService _configService;

    public YangshipinDirectDownloader(ConfigService configService)
    {
        ArgumentNullException.ThrowIfNull(configService);
        _configService = configService;
    }

    public async Task<long> GetContentLengthAsync(
        string mediaUrl,
        string referer,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = CreateHttpClient();
            using var headResponse = await SendAsync(
                client,
                HttpMethod.Head,
                mediaUrl,
                referer,
                null,
                null,
                cancellationToken);
            if (headResponse.IsSuccessStatusCode
                && headResponse.Content.Headers.ContentLength is > 0)
            {
                return headResponse.Content.Headers.ContentLength.Value;
            }

            using var rangeResponse = await SendAsync(
                client,
                HttpMethod.Get,
                mediaUrl,
                referer,
                0,
                0,
                cancellationToken);
            if (!rangeResponse.IsSuccessStatusCode)
                return 0;

            return rangeResponse.Content.Headers.ContentRange?.Length
                   ?? rangeResponse.Content.Headers.ContentLength
                   ?? 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException)
        {
            // Metadata is best effort. Keep the preview even if the server rejects a length probe.
            System.Diagnostics.Debug.WriteLine($"Yangshipin length probe unavailable: {ex.GetType().Name}");
            return 0;
        }
    }

    public async Task<long> DownloadAsync(
        string mediaUrl,
        string referer,
        string temporaryPath,
        string outputPath,
        string videoId,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoId);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)
                                  ?? throw new IOException("输出目录无效。"));
        var originalLength = YangshipinPartIdentity.PreparePartFile(temporaryPath, videoId);
        var meter = new TransferProgress(originalLength, progress, intervalMs: 250, byteInterval: 512 * 1024);
        var interruptedResumeAttempts = 0;

        using var client = CreateHttpClient();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attemptStartDownloaded = meter.Downloaded;
            using var response = await SendAsync(
                client,
                HttpMethod.Get,
                mediaUrl,
                referer,
                meter.Downloaded > 0 ? meter.Downloaded : null,
                null,
                cancellationToken);
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable
                && meter.Downloaded > 0
                && response.Content.Headers.ContentRange?.Length == meter.Downloaded)
            {
                meter.Total = meter.Downloaded;
                break;
            }

            response.EnsureSuccessStatusCode();
            var fileMode = meter.Downloaded > 0 ? FileMode.Append : FileMode.Create;
            if (meter.Downloaded > 0 && response.StatusCode == HttpStatusCode.OK)
            {
                meter.Restart();
                fileMode = FileMode.Create;
            }

            meter.Total = response.Content.Headers.ContentRange?.Length
                    ?? Math.Max(meter.Total, response.Content.Headers.ContentLength ?? 0);
            if (response.StatusCode == HttpStatusCode.PartialContent
                && response.Content.Headers.ContentRange?.From is long rangeStart
                && rangeStart != meter.Downloaded)
            {
                throw new IOException("央视频服务器返回了不匹配的续传范围。");
            }

            YangshipinPartIdentity.WriteMeta(
                temporaryPath,
                videoId,
                meter.Total > 0 ? meter.Total : null);

            try
            {
                await using var source = await response.Content.ReadAsStreamAsync(
                    cancellationToken);
                await using var target = new FileStream(
                    temporaryPath,
                    fileMode,
                    FileAccess.Write,
                    FileShare.Read,
                    DownloadBufferSize,
                    useAsync: true);
                await HttpTransferStream.CopyAsync(source, target, DownloadBufferSize, cancellationToken, meter.Add,
                    maxBytes: meter.Total > 0 ? meter.Total - meter.Downloaded : null);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException
                && meter.Downloaded > attemptStartDownloaded
                && meter.Total > 0
                && meter.Downloaded < meter.Total
                && interruptedResumeAttempts < MaxInterruptedResumeAttempts
                && !cancellationToken.IsCancellationRequested)
            {
                interruptedResumeAttempts++;
                continue;
            }

            if (meter.Total <= 0 || meter.Downloaded >= meter.Total)
                break;

            if (interruptedResumeAttempts >= MaxInterruptedResumeAttempts)
                throw new IOException("央视频下载多次中断。");

            interruptedResumeAttempts++;
        }

        if (meter.Downloaded <= 0 || (meter.Total > 0 && meter.Downloaded != meter.Total))
            throw new IOException($"央视频下载不完整：{meter.Downloaded} / {meter.Total} 字节。");

        meter.Report();

        File.Move(temporaryPath, outputPath, overwrite: false);
        YangshipinPartIdentity.DeleteMeta(temporaryPath);
        return meter.Downloaded;
    }

    private HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None
        };
        var config = _configService.Config;
        if (config.UseProxy && !string.IsNullOrWhiteSpace(config.ProxyAddress))
        {
            handler.UseProxy = true;
            handler.Proxy = new WebProxy(config.ProxyAddress.Trim());
        }

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string mediaUrl,
        string referer,
        long? rangeStart,
        long? rangeEnd,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(mediaUrl, UriKind.Absolute, out var currentUri))
            throw new HttpRequestException("央视频媒体地址无效。");

        for (var redirectCount = 0; ; redirectCount++)
        {
            using var request = CreateRequest(method, currentUri.AbsoluteUri, referer);
            if (rangeStart.HasValue || rangeEnd.HasValue)
                request.Headers.Range = new RangeHeaderValue(rangeStart, rangeEnd);

            var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            if (!IsRedirect(response.StatusCode))
                return response;

            if (redirectCount >= MaxRedirects)
            {
                response.Dispose();
                throw new HttpRequestException("央视频媒体地址重定向次数过多。");
            }

            var location = response.Headers.Location;
            response.Dispose();
            if (location is null
                || !Uri.TryCreate(currentUri, location, out var redirectUri)
                || !IsAllowedRedirectTarget(redirectUri))
            {
                throw new HttpRequestException("央视频媒体地址重定向到了不受信任的目标。");
            }

            currentUri = redirectUri;
        }
    }

    private static bool IsRedirect(HttpStatusCode statusCode)
        => (int)statusCode is 301 or 302 or 303 or 307 or 308;

    private static bool IsAllowedRedirectTarget(Uri uri)
        => uri.Scheme == Uri.UriSchemeHttps
           && string.IsNullOrEmpty(uri.UserInfo)
           && uri.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
           && (HostMatches(uri.Host, "ysp.cctv.cn")
               || HostMatches(uri.Host, "yangshipin.cn"));

    private static bool HostMatches(string host, string domain)
        => host.Equals(domain, StringComparison.OrdinalIgnoreCase)
           || host.EndsWith($".{domain}", StringComparison.OrdinalIgnoreCase);

    private static HttpRequestMessage CreateRequest(
        HttpMethod method,
        string mediaUrl,
        string referer)
    {
        var request = new HttpRequestMessage(method, mediaUrl);
        request.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        request.Headers.TryAddWithoutValidation("Origin", "https://www.yangshipin.cn");
        request.Headers.TryAddWithoutValidation("Accept", "video/mp4,*/*;q=0.8");
        if (Uri.TryCreate(referer, UriKind.Absolute, out var refererUri))
            request.Headers.Referrer = refererUri;
        return request;
    }
}

using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using static EasyGet.Services.HlsWorkingFiles;

namespace EasyGet.Services;

/// <summary>下载和校验单个分片。每次下载任务内的分片共享密钥请求，失败的传输会回退字节计数。</summary>
internal sealed class HlsSegmentTransfer(HttpClient httpClient, Action<string>? logCallback)
{
    private readonly ConcurrentDictionary<string, Lazy<Task<byte[]>>> _keyCache = new(StringComparer.Ordinal);

    /// <summary>
    /// 带有重试、字节范围和 AES-128 解密能力的单分片下载。
    /// </summary>
    internal async Task<bool> DownloadAsync(
        M3u8SegmentRequest request,
        string filePath,
        Action<long> onBytesRead,
        CancellationToken ct)
    {
        // 多个并发分片共享同一密钥请求和重试预算。路径和签名区分大小写。
        byte[]? key = null;
        if (request.KeyUrl is { } keyUrl)
        {
            key = await _keyCache.GetOrAdd(keyUrl, url => new Lazy<Task<byte[]>>(
                () => GetKeyBytesAsync(url, ct))).Value;
        }

        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            long received = 0;
            void CountBytes(int count)
            {
                received += count;
                onBytesRead(count);
            }

            try
            {
                using var httpRequest = new HttpRequestMessage(HttpMethod.Get, request.Url);
                if (request.RangeLength is { } rangeLength && request.RangeOffset is { } rangeOffset)
                {
                    httpRequest.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(
                        rangeOffset,
                        checked(rangeOffset + rangeLength - 1));
                }

                using var response = await httpClient.SendAsync(
                    httpRequest, HttpCompletionOption.ResponseHeadersRead, ct);
                HttpTransferRetry.EnsureSuccess(response);
                var skip = ValidateSegmentResponse(response, request);
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var output = new FileStream(
                    filePath, FileMode.Create, FileAccess.Write, FileShare.None, SegmentIoBufferSize, useAsync: true);
                if (key is null)
                {
                    await HttpTransferStream.CopyAsync(source, output, SegmentIoBufferSize, ct, CountBytes, skip, request.RangeLength);
                }
                else
                {
                    using var aes = HlsSegmentCrypto.CreateAes(
                        key, request.InitializationVector ?? HlsSegmentCrypto.CreateInitializationVector(request.SequenceNumber));
                    using var decryptor = aes.CreateDecryptor();
                    var decrypted = new CryptoStream(output, decryptor, CryptoStreamMode.Write, leaveOpen: true);
                    try
                    {
                        await HttpTransferStream.CopyAsync(source, decrypted, SegmentIoBufferSize, ct, CountBytes, skip, request.RangeLength);
                        await decrypted.FlushFinalBlockAsync(ct);
                    }
                    finally
                    {
                        // 若传输中断，Dispose 刷新残缺块时的填充错误不应覆盖原始异常。
                        try { await decrypted.DisposeAsync(); }
                        catch (CryptographicException) { }
                    }
                }

                if (output.Position == 0)
                    throw new EndOfStreamException("服务器返回了空的 M3U8 分片。");
                return true;
            }
            catch (Exception ex)
            {
                onBytesRead(-received);
                StorageFiles.TryDeleteFile(filePath);
                ct.ThrowIfCancellationRequested();
                if (HttpTransferRetry.Delay(ex, attempt) is not { } delay)
                    throw;
                if (attempt == maxAttempts)
                {
                    // 最后一轮遇到限流时，不要在第二批重试中立即重发。
                    if (ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable })
                        throw;
                    logCallback?.Invoke($"[m3u8] 分片下载失败 (尝试了 {maxAttempts} 次): {ex.Message}");
                    return false;
                }

                await Task.Delay(delay, ct);
            }
        }

        return false;
    }

    private static long ValidateSegmentResponse(HttpResponseMessage response, M3u8SegmentRequest request)
    {
        var headers = response.Content.Headers;
        if (string.Equals(headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("服务器返回了网页，已停止保存 M3U8 分片。");

        var offset = request.RangeOffset ?? 0;
        if (response.StatusCode == HttpStatusCode.OK && headers.ContentRange is null)
        {
            // 某些 CDN 忽略 Range。流式跳过前缀，取够指定的字节就停止。
            if (request.RangeLength is { } length && headers.ContentLength is { } total && length > total - offset)
                throw new InvalidDataException("M3U8 分片超出服务器返回的文件长度。");
            return offset;
        }

        if (response.StatusCode != HttpStatusCode.PartialContent || request.RangeLength is not { } expected
            || headers.ContentRange is not { } range || !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase)
            || range.From != offset || range.To != checked(offset + expected - 1)
            || (headers.ContentLength is not null && headers.ContentLength != expected))
            throw new InvalidDataException("服务器返回的 M3U8 分片字节范围与请求不匹配。");

        return 0;
    }

    private Task<byte[]> GetKeyBytesAsync(string keyUrl, CancellationToken ct)
        => HttpTransferRetry.GetBufferedAsync(httpClient, keyUrl, "AES-128 密钥", async response =>
        {
            var key = await response.Content.ReadAsByteArrayAsync(ct);
            if (key.Length != 16)
                throw new CryptographicException($"AES-128 密钥长度无效（实际 {key.Length} 字节）。");
            return key;
        }, logCallback, ct);
}

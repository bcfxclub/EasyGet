using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using EasyGet.Models;

namespace EasyGet.Services;

/// <summary>
/// 下载课程附件和普通 HTTP 资源，不经过 yt-dlp 的视频格式选择逻辑。
/// </summary>
public sealed class HttpResourceDownloadService
{
    private const int MaxRetries = 5;
    private const int BufferSize = 81920;

    private readonly ConfigService _configService;

    public HttpResourceDownloadService(ConfigService configService)
    {
        _configService = configService;
    }

    public static bool IsResourceUrl(string? url) => HttpResourceType.IsResourceUrl(url);

    public static string ResolveExtension(string? url, string? extensionHint = null, string? mimeType = null)
        => HttpResourceType.ResolveExtension(url, extensionHint, mimeType);

    public async Task DownloadAsync(
        DownloadTask task,
        IProgress<DownloadProgress>? progress = null,
        Action<string>? logCallback = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        task.Status = DownloadStatus.Downloading;

        var extension = ResolveExtension(task.Url, task.ResourceExtension, task.ResourceMimeType);
        task.ResourceExtension = extension;
        task.IsNonVideoResource = true;
        task.Format = extension;
        var title = DownloadFileNameBuilder.SanitizeResolvedTitle(
            string.IsNullOrWhiteSpace(task.Title) ? "课程资源" : task.Title);
        var titleExtension = HttpResourceType.NormalizeExtension(Path.GetExtension(title));
        if (!string.Equals(titleExtension, extension, StringComparison.OrdinalIgnoreCase))
        {
            title += $".{extension}";
        }

        using var reservation = DownloadOutputPathReservation.Reserve(task.OutputDirectory, title);
        var temporaryPath = Path.Combine(
            task.OutputDirectory,
            $".easyget-resource-{Guid.NewGuid():N}.part");

        using var handler = new HttpClientHandler();
        if (_configService.Config.UseProxy
            && !string.IsNullOrWhiteSpace(_configService.Config.ProxyAddress))
        {
            handler.Proxy = new WebProxy(_configService.Config.ProxyAddress);
            handler.UseProxy = true;
            logCallback?.Invoke("[resource] 已启用代理");
        }

        using var httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(60)
        };
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
            + "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");

        try
        {
            Directory.CreateDirectory(task.OutputDirectory);
            ResumePoint? resume = null;
            Exception? lastException = null;
            long downloaded = 0;
            for (var attempt = 1; attempt <= MaxRetries; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, task.Url);
                    var offset = resume is not null && File.Exists(temporaryPath)
                        ? new FileInfo(temporaryPath).Length
                        : 0;
                    if (offset > 0 && resume is not null && offset < resume.Total)
                    {
                        request.Headers.Range = new RangeHeaderValue(offset, null);
                        request.Headers.IfRange = new RangeConditionHeaderValue(resume.Tag);
                    }

                    using var response = await httpClient.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        ct);
                    var append = response.StatusCode == HttpStatusCode.PartialContent;
                    if (request.Headers.Range is not null
                        && (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable
                            || (append && !resume!.Matches(response, offset))))
                    {
                        resume = null;
                        if (attempt == MaxRetries)
                            throw new InvalidDataException("服务器返回了不匹配的续传范围或资源版本。");
                        logCallback?.Invoke("[resource] 续传校验失败，将从头下载。");
                        continue;
                    }

                    HttpTransferRetry.EnsureSuccess(response);
                    var full = response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentRange is null;
                    if (!full && !(append && request.Headers.Range is not null))
                        throw new InvalidDataException("服务器未返回完整的资源。");

                    var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
                    if (LooksLikeHtml(contentType, extension))
                    {
                        throw new InvalidDataException(
                            "服务器返回了网页而不是课程资源，已停止保存 HTML 页面。");
                    }

                    // If-Range 失败或服务器不支持续传时返回 200，必须覆盖旧内容。
                    var total = append ? resume!.Total : response.Content.Headers.ContentLength ?? 0;
                    if (!append)
                        resume = ResumePoint.Create(response, total);
                    downloaded = await SaveBodyAsync(
                        response, temporaryPath, append ? offset : 0, total, progress, ct);

                    if (downloaded <= 0)
                        throw new InvalidDataException("服务器返回了空的课程资源。");
                    if (total > 0 && downloaded != total)
                        throw new EndOfStreamException($"资源下载不完整（{downloaded}/{total} 字节）。");
                    lastException = null;
                    break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    ct.ThrowIfCancellationRequested();
                    lastException = ex;
                    if (attempt == MaxRetries || HttpTransferRetry.Delay(ex, attempt) is not { } delay)
                        break;
                    logCallback?.Invoke($"[resource] 下载失败，将在第 {attempt} 次重试: {ex.Message}");
                    await Task.Delay(delay, ct);
                }
            }

            if (lastException is not null)
                throw new IOException($"普通资源下载失败: {lastException.Message}", lastException);

            ct.ThrowIfCancellationRequested();
            File.Move(temporaryPath, reservation.Path, overwrite: false);
            task.OutputFilePath = reservation.Path;
            task.OutputFilePaths = [reservation.Path];
            task.FileSize = downloaded;
            task.Progress = 100;
            task.Status = DownloadStatus.Completed;
            logCallback?.Invoke($"[resource] 下载完成: {reservation.Path}");
        }
        catch (OperationCanceledException)
        {
            task.MarkCancelledUnlessPaused();
            throw;
        }
        catch (Exception ex)
        {
            task.Status = DownloadStatus.Failed;
            task.ErrorMessage = ex.Message;
            logCallback?.Invoke($"[resource] 任务失败: {ex.Message}");
            throw;
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    // 只在当前任务内复用已落盘数据，不持久化 URL 或验证标识。
    private sealed record ResumePoint(Uri Uri, EntityTagHeaderValue Tag, long Total)
    {
        internal static ResumePoint? Create(HttpResponseMessage response, long total)
            => total > 0 && response.RequestMessage?.RequestUri is { } uri
                && response.Headers.ETag is { IsWeak: false, Tag: not "*" } tag
                && response.Content.Headers.ContentEncoding.Count == 0
                ? new ResumePoint(uri, tag, total)
                : null;

        internal bool Matches(HttpResponseMessage response, long offset)
        {
            var headers = response.Content.Headers;
            var range = headers.ContentRange;
            return response.RequestMessage?.RequestUri == Uri
                && Tag.Equals(response.Headers.ETag)
                && headers.ContentEncoding.Count == 0
                && range is not null && range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase)
                && range.From == offset && range.To == Total - 1 && range.Length == Total
                && (headers.ContentLength is null || headers.ContentLength == Total - offset);
        }
    }

    private static async Task<long> SaveBodyAsync(
        HttpResponseMessage response, string path, long offset, long total,
        IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        await using var output = new FileStream(
            path, offset == 0 ? FileMode.Create : FileMode.Append, FileAccess.Write,
            FileShare.None, BufferSize, FileOptions.Asynchronous);
        if (output.Length != offset)
            throw new InvalidDataException("资源临时文件长度已改变。");
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new HttpIdleRead.Session(input, ct);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        var downloaded = offset;
        var timer = Stopwatch.StartNew();
        var lastReport = TimeSpan.Zero;
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory(0, BufferSize)).ConfigureAwait(false)) > 0)
            {
                if (total > 0 && read > total - downloaded)
                    throw new InvalidDataException("服务器返回的资源长度超过预期。");
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                downloaded += read;
                var elapsed = timer.Elapsed;
                if (progress is null || (downloaded != total && elapsed - lastReport < TimeSpan.FromMilliseconds(150)))
                    continue;
                ReportProgress(elapsed);
            }
            if (progress is not null && total == 0)
                ReportProgress(timer.Elapsed);
            return downloaded;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        void ReportProgress(TimeSpan elapsed)
        {
            lastReport = elapsed;
            var speed = (downloaded - offset) / Math.Max(0.001, elapsed.TotalSeconds);
            progress!.Report(new DownloadProgress
            {
                Percent = total > 0 ? Math.Min(99.9, (double)downloaded / total * 100) : 0,
                Downloaded = downloaded,
                Total = total,
                Speed = speed,
                Eta = speed > 0 && total > downloaded ? (total - downloaded) / speed : 0
            });
        }
    }

    private static bool LooksLikeHtml(string contentType, string extension)
        => contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase)
           && !string.Equals(extension, "html", StringComparison.OrdinalIgnoreCase)
           && !string.Equals(extension, "htm", StringComparison.OrdinalIgnoreCase);

}

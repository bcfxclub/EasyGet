using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static EasyGet.Services.MediaJson;

namespace EasyGet.Services;

public class XiaohongshuImageDownloadService(ConfigService configService, Action<Action>? dispatch = null)
{
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
    private const int ImageDownloadBufferSize = 64 * 1024;
    private const int MaxConcurrentImageDownloads = 4;

    private readonly ConfigService _configService = configService;

    private readonly Action<Action> _dispatch = dispatch ?? (action => action());

    private HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = true };
        if (_configService.Config.UseProxy && !string.IsNullOrWhiteSpace(_configService.Config.ProxyAddress))
        {
            try
            {
                handler.Proxy = new WebProxy(_configService.Config.ProxyAddress);
                handler.UseProxy = true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[XhsImageDownload] Failed to configure proxy: {ex.Message}");
            }
        }

        var client = new HttpClient(handler);
        client.DefaultRequestHeaders.Add("User-Agent", BrowserUserAgent);
        client.DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/webp,image/apng,*/*;q=0.8");
        client.DefaultRequestHeaders.Add("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
        return client;
    }

    private sealed record ImageNote(string Id, string Url, string Title, List<string> Images);

    private static async Task<ImageNote> LoadNoteAsync(HttpClient client, string url, CancellationToken ct)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var finalUrl = response.RequestMessage?.RequestUri?.AbsoluteUri ?? url;
        var id = ExtractNoteId(finalUrl);
        if (id.Length == 0)
            throw new InvalidDataException("无法从链接中提取有效的笔记 ID。");

        var note = ExtractNoteDataFromJson(await response.Content.ReadAsStringAsync(ct), id)
            ?? throw new InvalidDataException("未能在页面 HTML 中提取到合法的 window.__INITIAL_STATE__。");
        var title = GetOptionalString(note, "title").Trim();
        if (title.Length == 0)
        {
            var description = GetOptionalString(note, "desc");
            title = description.Split('\n', '\r').FirstOrDefault(line => !string.IsNullOrWhiteSpace(line))
                ?? $"小红书图文笔记_{id}";
            if (title.Length > 60)
                title = title[..60] + "...";
        }

        var images = new List<string>();
        foreach (var image in note.Objects("imageList"))
        {
            var imageUrl = GetOptionalString(image, "urlDefault");
            if (string.IsNullOrWhiteSpace(imageUrl))
            {
                var preferred = image.Objects("infoList").FirstOrDefault(item => GetOptionalString(item, "imageScene") == "WB_DFT");
                imageUrl = GetOptionalString(preferred, "url");
                if (imageUrl.Length == 0)
                    imageUrl = GetOptionalString(image.Objects("infoList").FirstOrDefault(), "url");
            }
            if (string.IsNullOrWhiteSpace(imageUrl))
                continue;
            imageUrl = imageUrl.Replace("\\u002F", "/").Replace("&amp;", "&");
            images.Add(imageUrl.StartsWith("//", StringComparison.Ordinal) ? "https:" + imageUrl : imageUrl);
        }
        return new ImageNote(id, finalUrl, title.Trim(), images);
    }

    public async Task<VideoInfo?> GetImageNoteInfoAsync(string url, CancellationToken ct = default)
    {
        try
        {
            using var client = CreateHttpClient();
            var note = await LoadNoteAsync(client, url, ct);
            return new VideoInfo
            {
                Title = note.Title,
                Platform = "XiaoHongShu",
                Thumbnail = note.Images.FirstOrDefault() ?? "",
                Url = note.Url
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[XhsImageDownload] GetImageNoteInfoAsync failed: {ex.Message}");
            return null;
        }
    }

    public async Task<bool> TryDownloadAsync(
        DownloadTask task,
        IProgress<DownloadProgress>? progress = null,
        Action<string>? logCallback = null,
        CancellationToken ct = default)
    {
        string? staging = null;
        try
        {
            logCallback?.Invoke("[xhs-image] 开始小红书图片提取与下载...");
            progress?.Report(new DownloadProgress { Percent = 5, RawLine = "[xhs-image] 正在解析链接..." });

            using var client = CreateHttpClient();
            var note = await LoadNoteAsync(client, task.Url, ct);
            var imageUrls = note.Images;
            if (string.IsNullOrWhiteSpace(task.Title))
                _dispatch(() => task.Title = note.Title);

            if (imageUrls.Count == 0)
            {
                logCallback?.Invoke("[xhs-image] 错误：该笔记未包含任何图片。");
                return false;
            }

            logCallback?.Invoke($"[xhs-image] 找到 {imageUrls.Count} 张图片。正在准备下载目录...");

            var title = DownloadFileNameBuilder.SanitizeResolvedTitle(
                string.IsNullOrWhiteSpace(task.Title) ? note.Title : task.Title);
            var folder = ResolveImageSubfolderName(title, note.Id, task.OutputDirectory, task.Url);
            // A sibling staging directory lets one rename publish the entire note, in order.
            staging = Directory.CreateDirectory(Path.Combine(task.OutputDirectory, $".xhs-{Guid.NewGuid():N}.part")).FullName;

            var names = new string[imageUrls.Count];
            long totalBytes = 0;
            var completed = 0;
            var options = new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentImageDownloads, CancellationToken = ct };
            await Parallel.ForEachAsync(Enumerable.Range(0, imageUrls.Count), options, async (index, token) =>
            {
                var url = imageUrls[index];
                names[index] = $"{index + 1}{GetImageExtension(url)}";
                logCallback?.Invoke($"[xhs-image] 正在下载第 {index + 1}/{imageUrls.Count} 张图片...");
                var bytes = await DownloadFileAsync(client, url, Path.Combine(staging, names[index]), note.Url, token);
                Interlocked.Add(ref totalBytes, bytes);
                var count = Interlocked.Increment(ref completed);
                progress?.Report(new DownloadProgress
                {
                    Percent = 5 + 90.0 * count / imageUrls.Count,
                    Downloaded = Interlocked.Read(ref totalBytes),
                    RawLine = $"[xhs-image] 已下载图片 {count}/{imageUrls.Count}"
                });
            });

            using var reservation = DownloadOutputPathReservation.Reserve(task.OutputDirectory, folder);
            var paths = names.Select(name => Path.Combine(reservation.Path, name)).ToList();
            logCallback?.Invoke($"[xhs-image] 正在保存至文件夹：{reservation.Path}");
            ct.ThrowIfCancellationRequested();
            Directory.Move(staging, reservation.Path);
            staging = null;
            task.OutputFilePaths = paths;
            task.OutputFilePath = paths[0];
            task.Format = Path.GetExtension(paths[0]).TrimStart('.').ToLowerInvariant();
            task.DownloadedSize = task.FileSize = totalBytes;
            task.Progress = 100;
            task.Status = DownloadStatus.Completed;

            progress?.Report(new DownloadProgress
            {
                Percent = 100,
                Downloaded = totalBytes,
                Total = totalBytes,
                RawLine = "[xhs-image] 所有图片下载完成。"
            });

            logCallback?.Invoke($"[xhs-image] 图片下载成功！总大小：{ByteSizeFormatter.FormatClampZero(totalBytes)}");
            return true;
        }
        catch (OperationCanceledException)
        {
            logCallback?.Invoke("[xhs-image] 下载已取消。");
            throw;
        }
        catch (Exception ex)
        {
            logCallback?.Invoke($"[xhs-image] 下载过程中发生异常：{ex.Message}");
            return false;
        }
        finally
        {
            if (staging is not null)
                StorageFiles.TryDeleteDirectory(staging);
        }
    }

    internal static string ResolveImageSubfolderName(
        string sanitizedTitle,
        string? noteId,
        string outputDirectory,
        string? taskUrl = null)
    {
        if (string.IsNullOrWhiteSpace(sanitizedTitle))
            sanitizedTitle = "video";

        if (!string.IsNullOrWhiteSpace(noteId))
            return $"{sanitizedTitle}-{noteId}";

        if (string.IsNullOrWhiteSpace(outputDirectory)
            || !Directory.Exists(Path.Combine(outputDirectory, sanitizedTitle)))
        {
            return sanitizedTitle;
        }

        if (!string.IsNullOrWhiteSpace(taskUrl))
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(taskUrl)))
                [..8]
                .ToLowerInvariant();
            var hashedName = $"{sanitizedTitle}-{hash}";
            if (!Directory.Exists(Path.Combine(outputDirectory, hashedName)))
                return hashedName;
        }

        for (var index = 2; index < 10_000; index++)
        {
            var numbered = $"{sanitizedTitle} ({index})";
            if (!Directory.Exists(Path.Combine(outputDirectory, numbered)))
                return numbered;
        }

        return $"{sanitizedTitle} ({Guid.NewGuid():N})";
    }

    internal static string ExtractNoteId(string url)
    {
        var match = Regex.Match(url, @"/(?:discovery/item|explore)/([a-zA-Z0-9]+)");
        return match.Success ? match.Groups[1].Value : "";
    }

    internal static JsonElement? ExtractNoteDataFromJson(string html, string noteId)
    {
        var match = Regex.Match(html, @"window\.__INITIAL_STATE__\s*=\s*(.+?)</script>", RegexOptions.Singleline);
        if (!match.Success)
        {
            match = Regex.Match(html, @"window\.__INITIAL_SSR_STATE__\s*=\s*(.+?)</script>", RegexOptions.Singleline);
        }

        if (!match.Success)
            return null;

        var jsonStr = match.Groups[1].Value.Trim();
        if (jsonStr.EndsWith(";"))
            jsonStr = jsonStr[..^1].Trim();

        // Replace undefined with null
        jsonStr = Regex.Replace(jsonStr, @":\s*undefined", ":null");

        try
        {
            using var doc = JsonDocument.Parse(jsonStr);
            var note = doc.RootElement.Field("note").Field("noteDetailMap").Field(noteId).Field("note");
            if (note.ValueKind == JsonValueKind.Object)
                return note.Clone();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[XhsImageDownload] Failed to parse initial state JSON: {ex.Message}");
        }

        return null;
    }

    private static string GetImageExtension(string imageUrl)
    {
        if (imageUrl.Contains(".png", StringComparison.OrdinalIgnoreCase))
            return ".png";
        if (imageUrl.Contains(".webp", StringComparison.OrdinalIgnoreCase))
            return ".webp";
        if (imageUrl.Contains(".gif", StringComparison.OrdinalIgnoreCase))
            return ".gif";
        return ".jpg";
    }

    private static async Task<long> DownloadFileAsync(HttpClient client, string url, string outputPath, string referer, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Referrer = new Uri(referer);

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        var length = response.Content.Headers.ContentLength;
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        await using var target = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, ImageDownloadBufferSize, useAsync: true);
        var bytes = await HttpTransferStream.CopyAsync(source, target, ImageDownloadBufferSize, ct, maxBytes: length);
        if (bytes == 0 || (length.HasValue && length != bytes))
            throw new EndOfStreamException("图片下载不完整。");
        return bytes;
    }
}

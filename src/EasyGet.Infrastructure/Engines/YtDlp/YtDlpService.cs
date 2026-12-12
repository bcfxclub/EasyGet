using System.Diagnostics;
using System.IO;
using EasyGet.Models;
using EasyGet.Services.Cookies;

namespace EasyGet.Services;

/// <summary>Coordinates metadata, playlist and download attempts with the same platform login policy.</summary>
public class YtDlpService : ICollectionPlaylistClient, IMediaDownloadProvider
{
    private readonly ConfigService _configService;
    private readonly EnvironmentService _envService;
    private readonly CookieAcquisitionCoordinator _cookieCoordinator;
    private readonly IYangshipinDownloadService _yangshipinDownloadService;
    private readonly DouyinUrlResolver _douyinUrlResolver;
    private readonly XiaohongshuImageDownloadService _imageNotes;
    internal bool StopOnAccessFailure { get; init; }

    public YtDlpService(ConfigService configService, EnvironmentService envService)
        : this(
            configService,
            envService,
            CreateDefaultCookieCoordinator(configService),
            new YangshipinDownloadService(configService))
    {
    }

    public YtDlpService(
        ConfigService configService,
        EnvironmentService envService,
        CookieAcquisitionCoordinator cookieCoordinator)
        : this(
            configService,
            envService,
            cookieCoordinator,
            new YangshipinDownloadService(configService))
    {
    }

    public YtDlpService(
        ConfigService configService,
        EnvironmentService envService,
        CookieAcquisitionCoordinator cookieCoordinator,
        IYangshipinDownloadService yangshipinDownloadService,
        XiaohongshuImageDownloadService? imageNotes = null)
    {
        ArgumentNullException.ThrowIfNull(configService);
        ArgumentNullException.ThrowIfNull(envService);
        ArgumentNullException.ThrowIfNull(cookieCoordinator);
        ArgumentNullException.ThrowIfNull(yangshipinDownloadService);
        _configService = configService;
        _envService = envService;
        _cookieCoordinator = cookieCoordinator;
        _yangshipinDownloadService = yangshipinDownloadService;
        _douyinUrlResolver = new DouyinUrlResolver(configService);
        _imageNotes = imageNotes ?? new XiaohongshuImageDownloadService(configService);
    }

    private static CookieAcquisitionCoordinator CreateDefaultCookieCoordinator(ConfigService configService)
    {
        ArgumentNullException.ThrowIfNull(configService);
        return new CookieAcquisitionCoordinator(
            configService,
            new PlatformCookieVault(configService.ConfigDirectory),
            new BrowserProfileDiscoveryService(),
            new CookieHealthStore(configService.ConfigDirectory),
            new EmptyManagedLoginSessionService(),
            CookieFileLease.DefaultTemporaryDirectory);
    }

    private string GetYtDlpPath()
    {
        return !string.IsNullOrWhiteSpace(_envService.Status.YtDlpPath)
            ? _envService.Status.YtDlpPath
            : "yt-dlp";
    }

    public async Task<VideoInfo?> GetVideoInfoAsync(string url, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (YangshipinUrlParser.IsYangshipinVideoUrl(url))
            return await _yangshipinDownloadService.GetVideoInfoAsync(url, ct);

        if (DownloadRouteResolver.TryCreateLocalVideoInfo(url, out var localInfo))
            return localInfo;

        var allStderr = new List<string>();
        IReadOnlyList<string> lastStderr = [];
        var attemptDiagnostics = new List<string>();
        var lastExitCode = -1;
        var attemptNumber = 0;

        try
        {
            url = await _douyinUrlResolver.ResolveAsync(url, ct);
            var attempts = await _cookieCoordinator.BuildAttemptsAsync(url, ct);
            foreach (var attempt in attempts)
            {
                ct.ThrowIfCancellationRequested();
                attemptNumber++;
                CookieArgumentLease cookieArguments;
                try
                {
                    cookieArguments = await _cookieCoordinator.AcquireArgumentsAsync(
                        attempt,
                        url,
                        ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastStderr = [SensitiveText.Redact($"ERROR: 无法获取站点凭据：{ex.Message}")];
                    allStderr.AddRange(lastStderr);
                    attemptDiagnostics.Add($"尝试 {attemptNumber}（{attempt.Source}）：凭据获取失败");
                    attemptDiagnostics.AddRange(lastStderr);
                    var acquisitionFailure = await _cookieCoordinator.ClassifyAndRecordFailureAsync(
                        attempt,
                        lastStderr,
                        ct);
                    if (acquisitionFailure.ShouldTryNextCookieSource)
                        continue;
                    break;
                }

                await using var cookieArgumentLease = cookieArguments;
                var args = new YtDlpArgumentBuilder(_configService.Config)
                    .BuildVideoInfoArgs(url, cookieArguments.Arguments);

                var result = await MediaProcessRunner.RunProcessAsync(GetYtDlpPath(), args, ct: ct);
                ct.ThrowIfCancellationRequested();
                lastExitCode = result.ExitCode;
                var stderr = YtDlpMetadataParser.EnumerateProcessLines(result.StandardError)
                    .Select(line => YtDlpDiagnostics.RedactCookieArgumentValues(line, cookieArguments.Arguments))
                    .ToList();
                if (result.ExitCode == 0
                    && YtDlpMetadataParser.ParseVideoInfoOutput(result.StandardOutput, url) is { } info)
                {
                    await _cookieCoordinator.RecordSuccessAsync(attempt, ct);
                    return info;
                }

                if (result.ExitCode == 0)
                    stderr.Add("ERROR: yt-dlp 未返回完整、有效的视频信息。");
                else if (stderr.Count == 0)
                    stderr.Add($"ERROR: yt-dlp 解析失败（退出码 {result.ExitCode}）。");

                lastStderr = stderr;
                allStderr.AddRange(stderr);
                attemptDiagnostics.Add($"尝试 {attemptNumber}（{attempt.Source}）：yt-dlp 退出码 {result.ExitCode}");
                attemptDiagnostics.AddRange(stderr);
                var failure = await _cookieCoordinator.ClassifyAndRecordFailureAsync(
                    attempt,
                    stderr,
                    ct);
                if (!failure.ShouldTryNextCookieSource)
                    break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            lastStderr = [SensitiveText.Redact($"ERROR: {ex.Message}")];
            allStderr.AddRange(lastStderr);
            attemptDiagnostics.AddRange(lastStderr);
            Debug.WriteLine($"[YtDlpService] GetVideoInfo failed: {lastStderr[0]}");
        }

        // A second unattended request must not repeat a rate limit or a login challenge.
        if (StopOnAccessFailure)
        {
            var failure = CookieFailureClassifier.Classify(MediaPlatformResolver.Resolve(url).Id, lastStderr);
            if (failure.Category == CookieFailureCategory.RateLimited || failure.ShouldTryNextCookieSource)
                throw new VideoInfoFetchException(
                    failure.Category == CookieFailureCategory.RateLimited ? "HTTP 429" : "需要登录");
        }

        var platformFallback = YtDlpFallbackMetadata.BuildPlatformFallbackVideoInfo(url);
        if (platformFallback is not null)
            return platformFallback;

        if (IsXiaohongshuUrl(url))
        {
            try
            {
                var fallback = _imageNotes;
                var info = await fallback.GetImageNoteInfoAsync(url, ct);
                if (info != null)
                    return info;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var message = SensitiveText.Redact($"ERROR: 图文解析失败：{ex.Message}");
                allStderr.Add(message);
                lastStderr = [message];
                attemptDiagnostics.Add(message);
                Debug.WriteLine($"[YtDlpService] Xiaohongshu image fallback failed: {message}");
            }
        }

        ct.ThrowIfCancellationRequested();
        // Other routes may still be downloadable without a metadata preview.
        // Keep that contract while YouTube surfaces the cause needed for recovery.
        if (MediaPlatformResolver.Resolve(url).Id != "youtube")
            return null;

        var reason = YtDlpDiagnostics.BuildDownloadFailureMessageForAttempts(url, allStderr, lastStderr, lastExitCode);
        throw new VideoInfoFetchException(reason, attemptDiagnostics);
    }

    public async Task<List<string>> GetPlaylistUrlsAsync(string url, CancellationToken ct = default)
        => (await GetPlaylistInfoAsync(url, ct)).Urls;

    public async Task<PlaylistInfo> GetPlaylistInfoAsync(string url, CancellationToken ct = default)
    {
        var result = await FetchPlaylistInfoAsync(url, ct);

        // 保持旧调用方行为：只要 yt-dlp 已经返回可导入条目，即使最终退出码非零也继续导入；
        // 结构化刷新调用方则只应在 IsSuccess 时更新持久化快照。
        return result.Info.Urls.Count > 0
            ? result.Info
            : new PlaylistInfo { SourceUrl = url };
    }

    public async Task<PlaylistFetchResult> FetchPlaylistInfoAsync(
        string url,
        CancellationToken ct = default)
    {
        var empty = new PlaylistInfo { SourceUrl = url };
        if (string.IsNullOrWhiteSpace(url))
            return PlaylistFetchResult.Failure(empty, "合集链接不能为空。");

        PlaylistFetchResult? lastFailure = null;
        PlaylistFetchResult? bestParsedFailure = null;

        try
        {
            var attempts = await _cookieCoordinator.BuildAttemptsAsync(url, ct);
            foreach (var attempt in attempts)
            {
                CookieArgumentLease cookieArguments;
                try
                {
                    cookieArguments = await _cookieCoordinator.AcquireArgumentsAsync(
                        attempt,
                        url,
                        ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastFailure = PlaylistFetchResult.Failure(
                        empty,
                        SensitiveText.Redact($"无法获取站点凭据：{ex.Message}"));
                    var acquisitionFailure = await _cookieCoordinator.ClassifyAndRecordFailureAsync(
                        attempt,
                        [$"ERROR: {ex.Message}"],
                        ct);
                    if (acquisitionFailure.ShouldTryNextCookieSource)
                        continue;
                    break;
                }

                await using var cookieArgumentLease = cookieArguments;
                var args = new YtDlpArgumentBuilder(_configService.Config)
                    .BuildPlaylistInfoArgs(url, cookieArguments.Arguments);

                var result = await MediaProcessRunner.RunProcessAsync(GetYtDlpPath(), args, ct: ct);
                var fetchResult = YtDlpMetadataParser.ParsePlaylistFetchOutput(
                    result.StandardOutput,
                    YtDlpDiagnostics.RedactCookieArgumentValues(result.StandardError, cookieArguments.Arguments),
                    result.ExitCode,
                    url);
                if (fetchResult.IsSuccess)
                {
                    await _cookieCoordinator.RecordSuccessAsync(attempt, ct);
                    return fetchResult;
                }

                lastFailure = fetchResult;
                if (fetchResult.Info.Urls.Count > (bestParsedFailure?.Info.Urls.Count ?? 0))
                    bestParsedFailure = fetchResult;

                var failure = await _cookieCoordinator.ClassifyAndRecordFailureAsync(
                    attempt,
                    YtDlpMetadataParser.EnumerateProcessLines(result.StandardError),
                    ct);
                if (!failure.ShouldTryNextCookieSource)
                    break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var message = SensitiveText.Redact(ex.Message);
            Debug.WriteLine($"[YtDlpService] FetchPlaylistInfo failed: {message}");
            return bestParsedFailure
                ?? PlaylistFetchResult.Failure(empty, message);
        }

        return bestParsedFailure
            ?? lastFailure
            ?? PlaylistFetchResult.Failure(empty, "未能获取合集信息。");
    }

    public async Task DownloadAsync(
        DownloadTask task,
        IProgress<DownloadProgress>? progress = null,
        Action<string>? logCallback = null,
        CancellationToken ct = default)
    {
        if (YangshipinUrlParser.IsYangshipinVideoUrl(task.Url))
        {
            await _yangshipinDownloadService.DownloadAsync(
                task,
                progress,
                logCallback,
                ct);
            return;
        }

        task.Status = DownloadStatus.Downloading;

        IReadOnlyList<CookieAttempt> attempts;
        var downloadUrl = task.Url;
        try
        {
            if (DouyinUrlParser.Parse(task.Url).RequiresExpansion)
                logCallback?.Invoke("[yt-dlp] 正在解析抖音分享链接...");
            downloadUrl = await _douyinUrlResolver.ResolveAsync(task.Url, ct);
            attempts = await _cookieCoordinator.BuildAttemptsAsync(downloadUrl, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            task.MarkCancelledUnlessPaused();
            throw;
        }
        catch (Exception ex)
        {
            task.Status = DownloadStatus.Failed;
            task.ErrorMessage = SensitiveText.Redact(ex.Message);
            logCallback?.Invoke($"[yt-dlp] 下载链接或 Cookie 策略初始化失败: {task.ErrorMessage}");
            return;
        }

        List<string> lastStderr = [];
        var allStderr = new List<string>();
        int lastExitCode = -1;

        for (var i = 0; i < attempts.Count; i++)
        {
            var attempt = attempts[i];
            CookieArgumentLease cookieArguments;
            try
            {
                cookieArguments = await _cookieCoordinator.AcquireArgumentsAsync(
                    attempt,
                    downloadUrl,
                    ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                task.MarkCancelledUnlessPaused();
                throw;
            }
            catch (Exception ex)
            {
                var errorLine = $"ERROR: {ex.Message}";
                lastStderr = [errorLine];
                allStderr.Add(errorLine);
                var acquisitionFailure = await _cookieCoordinator.ClassifyAndRecordFailureAsync(
                    attempt,
                    lastStderr,
                    ct);
                if (i < attempts.Count - 1 && acquisitionFailure.ShouldTryNextCookieSource)
                    continue;
                break;
            }

            await using var cookieArgumentLease = cookieArguments;
            var aria2cPath = _configService.Config.UseAria2c ? _envService.GetAria2cPath() : null;
            if (_configService.Config.UseAria2c && string.IsNullOrWhiteSpace(aria2cPath))
                logCallback?.Invoke("[yt-dlp] aria2c 已启用但未找到 aria2c.exe，已回退到 yt-dlp 内置下载器。");

            var args = new YtDlpArgumentBuilder(_configService.Config)
                .BuildDownloadArgs(task, cookieArguments.Arguments, aria2cPath, downloadUrl, _envService.Status.FfmpegPath);
            var strategyTag = attempt.Source switch
            {
                CookieSourceKind.Anonymous => "匿名访问",
                CookieSourceKind.LegacyScoped => "平台手动 Cookie",
                CookieSourceKind.Browser => $"浏览器 {attempt.BrowserProfile?.BrowserName}",
                CookieSourceKind.ManagedSession => "托管登录",
                _ => "未知策略"
            };

            logCallback?.Invoke($"[yt-dlp] start ({strategyTag}): {SensitiveText.Redact(task.Url)}");

            var stderrLines = new List<string>();
            string? capturedOutputPath = null;
            var finalPathReported = false;
            ProcessOutput processOutput;

            try
            {
                processOutput = await MediaProcessRunner.RunDownloadProcessAsync(
                    GetYtDlpPath(),
                    args,
                    noOutputTimeout: null,
                    line =>
                    {
                        var handling = YtDlpOutputParser.ClassifyDownloadOutputLine(line);
                        if (handling.IsFinalPath)
                        {
                            finalPathReported = true;
                            capturedOutputPath = handling.OutputPath;
                        }
                        else if (!finalPathReported && !string.IsNullOrWhiteSpace(handling.OutputPath))
                            capturedOutputPath = handling.OutputPath;

                        if (handling.Progress is not null)
                            progress?.Report(handling.Progress);

                        if (handling.ShouldLog)
                            logCallback?.Invoke(YtDlpDiagnostics.RedactCookieArgumentValues(
                                line,
                                cookieArguments.Arguments));
                    },
                    line =>
                    {
                        stderrLines.Add(YtDlpDiagnostics.RedactCookieArgumentValues(line, cookieArguments.Arguments));
                        logCallback?.Invoke($"[stderr] {stderrLines[^1]}");
                    },
                    ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                task.MarkCancelledUnlessPaused();
                throw;
            }
            catch (TimeoutException ex)
            {
                var message = SensitiveText.Redact($"ERROR: {ex.Message}");
                stderrLines.Add(message);
                lastStderr = stderrLines;
                allStderr.AddRange(stderrLines);
                lastExitCode = -1;
                logCallback?.Invoke($"[yt-dlp] {ex.Message}");
                break;
            }

            ct.ThrowIfCancellationRequested();
            if (processOutput.ExitCode == 0)
            {
                var outputFile = YtDlpOutputResolver.ResolveOutputFile(capturedOutputPath, task, finalPathReported);
                var fileSize = File.Exists(outputFile) ? new FileInfo(outputFile).Length : 0;
                if (fileSize == 0)
                {
                    const string missingOutput = "ERROR: 未找到输出文件或输出文件为空";
                    stderrLines.Add(missingOutput);
                    lastStderr = stderrLines;
                    allStderr.AddRange(stderrLines);
                    lastExitCode = processOutput.ExitCode;
                    logCallback?.Invoke($"[yt-dlp] {missingOutput}");
                    break;
                }

                await _cookieCoordinator.RecordSuccessAsync(attempt, ct);
                task.OutputFilePath = outputFile!;
                task.FileSize = fileSize;
                task.DownloadedSize = fileSize;
                task.Progress = 100;
                task.Status = DownloadStatus.Completed;
                logCallback?.Invoke($"[yt-dlp] completed: {task.Title}");
                return;
            }

            lastStderr = stderrLines;
            allStderr.AddRange(stderrLines);
            lastExitCode = processOutput.ExitCode;

            var failure = await _cookieCoordinator.ClassifyAndRecordFailureAsync(
                attempt,
                stderrLines,
                ct);
            var canRetryWithNextCookieStrategy =
                i < attempts.Count - 1
                && failure.ShouldTryNextCookieSource;

            if (canRetryWithNextCookieStrategy)
            {
                logCallback?.Invoke("[yt-dlp] retrying with next cookie strategy...");
                continue;
            }

            break;
        }

        if (IsXiaohongshuUrl(task.Url))
        {
            logCallback?.Invoke("[yt-dlp] Xiaohongshu extractor failed; trying image fallback...");
            var fallback = _imageNotes;
            if (await fallback.TryDownloadAsync(task, progress, logCallback, ct))
                return;
        }

        task.Status = DownloadStatus.Failed;
        task.ErrorMessage = YtDlpDiagnostics.BuildDownloadFailureMessageForAttempts(
            task.Url,
            allStderr,
            lastStderr,
            lastExitCode);

        logCallback?.Invoke($"[yt-dlp] failed (exit code: {lastExitCode})");
    }

    public static bool IsXiaohongshuUrl(string url)
        => MediaPlatformResolver.Resolve(url).Id == "xiaohongshu";
}
